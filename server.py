"""Outer Wilds MCP. Both transports use the same local game and intent journal."""

import argparse
import asyncio
import hmac
import json
import re
import secrets
import socket
from pathlib import Path
from typing import Annotated, Any, Literal, get_args
from uuid import UUID

from jsonschema import Draft202012Validator
from mcp.server.fastmcp import FastMCP
from mcp.server.fastmcp.server import Settings
from mcp.server.transport_security import TransportSecuritySettings
from mcp.types import BlobResourceContents, EmbeddedResource, AudioContent, CallToolResult, ImageContent, TextContent, ToolAnnotations
from pydantic import BaseModel, ConfigDict, Field
from endpoint import AUTHORITY, HOST, PORT, LocalEndpoint, local_key
import receipts

KEY = Path(__file__).resolve().parent / ".runtime/owml/Mods/OuterWildsMCP.Bridge/bridge.key"
ADDRESS = ("127.0.0.1", 18720)
VERSION = json.loads((Path(__file__).resolve().parent / "mod/manifest.json").read_text(encoding="utf-8"))["version"]
READ = ToolAnnotations(readOnlyHint=True, destructiveHint=False, idempotentHint=True, openWorldHint=False)
WRITE = ToolAnnotations(readOnlyHint=False, destructiveHint=True, idempotentHint=False, openWorldHint=False)
Token = Annotated[str, Field(pattern="^[0-9a-f]{32}$")]
Axis = Annotated[float, Field(ge=-1, le=1, allow_inf_nan=False)]
Fraction = Annotated[float, Field(ge=0, le=1, allow_inf_nan=False)]
Heading = Annotated[float, Field(ge=-180, le=180, allow_inf_nan=False)]
Elevation = Annotated[float, Field(ge=-90, le=90, allow_inf_nan=False)]
Duration = Annotated[int, Field(ge=50, le=7000)]
Frames = Literal[1, 3, 4, 5]
Width = Annotated[int, Field(ge=320, le=1440)]
Explore = Literal[
    "wake", "wait", "hold", "release", "move", "jump", "boost", "roll", "interact", "secondary",
    "cancel", "flashlight", "scope", "primary", "alternate", "tool_left", "tool_right", "tool_up",
    "tool_down", "map", "zoom_in", "zoom_out", "lock", "match", "log_mode", "mark", "select",
    "up", "down", "left", "right", "extend", "retract", "scroll_up", "scroll_down",
]


Pilot = Literal["steer", "lock", "autopilot", "abort", "match", "landing_camera", "leave_seat", "roll"]
Scout = Literal["equip", "launch", "photo", "recall", "tool_left", "tool_right",
                "tool_up", "tool_down", "alternate", "cancel", "burst"]
Action = Literal[Explore, Pilot, Scout, "unequip"]
Equipment = Literal["signalscope", "probe"]
StepAction = Literal["move", "jump", "boost", "roll", "steer", "match", "wait", "scope", "unequip", "flashlight"]
# Preserve the transport and digest of pre-0.15 calls, including old default durations.
LEGACY = {"explore", "pilot", "scout", "view_screen", "pause_game", "start_expedition",
          "dialogue_until_choice", "advance_until", "listen", "replay_recent", "get_last_moments"}
PILOT_ONLY = set(get_args(Pilot)) - set(get_args(Explore))
SCOUT_ONLY = set(get_args(Scout)) - set(get_args(Explore))
NO_AXES = (PILOT_ONLY | SCOUT_ONLY | {"wait", "hold", "release", "wake", "match", "lock",
                                     "scope", "flashlight", "unequip"}) - {"steer"}


def action_group(action):
    return "pilot" if action in PILOT_ONLY else "scout" if action in SCOUT_ONLY else "explore"


def check_input(action, axes, expect_tool=None):
    if action in NO_AXES and any(axes):
        raise ValueError("此动作不接受方向轴，请另用 move、steer 或 roll。")
    if (action == "unequip") != (expect_tool is not None):
        raise ValueError("仅 unequip 需要 expect_tool，指定 signalscope 或 probe。")


def check_frames(frames, width):
    if frames > 1 and width is None:
        raise ValueError("连续画面需要 width。")


class OuterWildsServer(FastMCP):
    async def list_tools(self):
        tools = await super().list_tools()
        for tool in tools:
            tool.inputSchema["additionalProperties"] = False
        return [tool for tool in tools if tool.name not in LEGACY]

    async def call_tool(self, name, arguments):
        for tool in await super().list_tools():
            if tool.name != name:
                continue
            # FastMCP normally coerces booleans and numeric strings before dispatch.
            # Validate the raw JSON, including nested steps, for both tool surfaces.
            schema = {**tool.inputSchema, "additionalProperties": False}
            error = next(Draft202012Validator(schema).iter_errors(arguments), None)
            if error:
                raise ValueError(f"参数格式无效，请核对 {error.json_path} 的类型、取值和必填字段。")
            break
        return await super().call_tool(name, arguments)


# Resolve the SDK's forward reference to FastMCP before Pydantic loads settings.
Settings.model_rebuild()
mcp = OuterWildsServer(
    "Outer Wilds",
    log_level="WARNING",
    host=HOST, port=PORT, stateless_http=True, json_response=True,
    transport_security=TransportSecuritySettings(
        enable_dns_rebinding_protection=True, allowed_hosts=[AUTHORITY], allowed_origins=[]
    ),
    instructions="中断换窗口先 resume_context，未知请求号查 recent_actions。先 observe，附图传 width=720。只依据玩家经历、当前可见信息和已揭晓日志，避免剧透。"
    "仅受托时操作。menu 用主菜单 expedition 或暂停菜单提供的令牌，dialogue 用 dialogue.token。其余用最新现场 token。"
    "act 单步，参考现场 available_actions，look_at 瞄准。sequence 选 steps 连续操作、event 等事件或 listen_ms 听声音。track_signals 追踪信号镜可见标签。"
    "操作后看 after。input_sent 仅表示输入完成，位移看 movement，角度看 turn。held 暂歇，下次行动恢复，交还用 act release。"
    "长时间离开用 menu pause。冥想会结束本轮，暂停后核实 can_meditate，明确决定后才用 pause_token 冥想。"
    "对话用 read 连读，选项自行选择。act burst 连拍。replay 回放，last_moments_available 时可选 last。相册用 list_memories、get_memory、save_memory。"
    "录像需明确调用 start_recording，再正常游玩，stop_recording 后用 get_recording 取回 MP4。手动接管会终止录像。"
    "stale 查看 token_reason 和 after，先重新判断再决定。重复请求保留所有原参数。回执不明时查 get_action 和现场，勿换请求号重试。get_changes 传上次 cursor。",
)


def exchange(request: dict) -> dict:
    try:
        key = KEY.read_bytes()
    except OSError:
        return {"status": "not_installed", "message": "请先运行 outer-wilds-mcp/install.ps1。"}
    if len(key) != 32:
        return {"status": "invalid_key"}
    body = json.dumps({**request, "client_version": VERSION, "nonce": secrets.token_hex(16)}, separators=(",", ":")).encode()
    sent = False
    try:
        with socket.create_connection(ADDRESS, timeout=2) as conn:
            # Other transports may already be executing a ten-second listening session.
            conn.settimeout(16)
            with conn.makefile("rb") as reader:
                challenge = reader.read(32)
                if len(challenge) != 32:
                    return {"status": "wrong_endpoint"}
                signature = hmac.digest(key, challenge + body, "sha256")
                conn.settimeout(16 if request["op"] in {"input", "dialogue", "save"} else 5)
                sent = True
                conn.sendall(signature + body)
                conn.shutdown(socket.SHUT_WR)
                response = reader.read(2_097_153)
        if len(response) > 2_097_152 or not hmac.compare_digest(
            response[:32], hmac.digest(key, signature + response[32:], "sha256")
        ):
            return {"status": "unverified_reply", "outcome": "unknown"}
        result = json.loads(response[32:])
        if not isinstance(result, dict) or "status" not in result:
            return {"status": "invalid_reply", "outcome": "unknown"}
        return result
    except (OSError, ValueError):
        if sent and request["op"] in {"dialogue", "expedition", "input", "record", "save"}:
            return {"status": "unknown", "message": "未收到可靠回执，请先 observe 核实。"}
        return {"status": "offline", "message": "未连接到模组，请通过 play.ps1 启动游戏并等待加载。"}


async def call(op: str, **args) -> dict[str, Any]:
    return await asyncio.to_thread(exchange, {"op": op, **args})


async def receipt_scope() -> str | dict:
    result = await call("receipt_scope")
    scope = result.get("scope")
    if result.get("bridge_version", VERSION) != VERSION:
        return {"status": "version_mismatch"}
    if result.get("status") == "ok" and isinstance(scope, str) and re.fullmatch("[0-9a-f]{64}", scope):
        return scope
    return {"status": result["status"] if result.get("status") not in (None, "ok") else "profile_unavailable"}


async def write(op: str, request_id: UUID | None, **args) -> dict[str, Any]:
    scope = await receipt_scope()
    if isinstance(scope, dict):
        return {**scope, "dispatched": False}
    return await asyncio.to_thread(receipts.run, request_id, {"op": op, **args}, exchange, scope=scope)


@mcp.tool(annotations=READ)
async def status() -> dict[str, Any]:
    """检查此连接器、模组版本、游戏是否在线和所在阶段。不会消耗成就提示，也不产生操作令牌。"""
    health = await call("health")
    version = health.get("bridge_version")
    stage = health.get("stage")
    return {"server_version": VERSION, "tool_count": len(await mcp.list_tools()),
            "game_ready": health.get("status") == "ok" and version == VERSION and stage in {"title", "playing", "credits"},
            "game_scene": stage, "bridge_status": health.get("status"), "bridge_version": version}


@mcp.tool(annotations=READ)
async def observe(width: Width | None = None) -> CallToolResult:
    """观察现场、令牌、可用动作提示、装备、HUD、仪表和对话。可传 width 同帧附图，view_status=no_game_view 时仍按顶层 status 和令牌判断。waking 时 act wake。held 暂歇时 prompts_before_hold 是先前提示。body_motion 提供速度、受力和落地信息。"""
    if width is None:
        return present(await call("observe"), None)
    return await screen_result(width, legacy=False)


def present(state: dict, image: str | None) -> CallToolResult:
    frames = state.pop("frames") if isinstance(state.get("frames"), list) else []
    audio = state.pop("wav", None)
    if frames:
        state["frame_ms"] = [frame["ms"] for frame in frames]
    if not state.get("audio_status"):
        state.pop("audio_status", None)
        state.pop("audio_ms", None)
    content = [TextContent(type="text", text=json.dumps(state, ensure_ascii=False))]
    if image:
        content.append(ImageContent(type="image", mimeType="image/jpeg", data=image))
    for frame in frames:
        content.append(ImageContent(type="image", mimeType="image/jpeg", data=frame["jpeg"]))
    if audio:
        content.append(AudioContent(type="audio", mimeType="audio/wav", data=audio))
    return CallToolResult(content=content, structuredContent=state)


async def control(request_id: UUID | None, width: int | None, **fields) -> CallToolResult:
    if width is not None:
        fields["width"] = width
    result = await write("input", request_id, **fields)
    image = result.pop("jpeg", None)
    return present(result, image)


@mcp.tool(annotations=READ)
async def view_screen(width: Width = 960) -> CallToolResult:
    """查看当前游戏画面和同一帧的现场数据。保持比例，宽度最多 1440 像素。不拍桌面、档案菜单或设置。"""
    return await screen_result(width, legacy=True)


async def screen_result(width: int, *, legacy: bool) -> CallToolResult:
    result = await call("screen", width=width)
    image = result.pop("jpeg", None)
    if isinstance(result.get("state"), dict) and (image or not legacy):
        state = result.pop("state")
        if not legacy:
            result["view_status"] = result.pop("status")
        return present({**state, **result}, image)
    return present(result, None)


@mcp.tool(annotations=READ)
async def recent_actions(limit: Annotated[int, Field(ge=1, le=30)] = 20,
                         before: Token | None = None, session: Token | None = None) -> dict[str, Any]:
    """查看当前档案的游玩记录，按从新到旧排列。用 next_before 翻页，session 可限定某次游玩。包含实际步骤、停止原因、接管和媒体编号。仅作历史参考，不重放操作。"""
    return await call("history", limit=limit, before=before, session=session)


@mcp.tool(annotations=READ)
async def resume_context(limit: Annotated[int, Field(ge=1, le=30)] = 10) -> dict[str, Any]:
    """换窗口或断线后来此。live 是重新观察的现场，只有其中的令牌可操作。另附近期动作、控制权变化和媒体；无自动继续、补发或解除暂停。"""
    return await call("resume", limit=limit)


@mcp.tool(annotations=READ)
async def get_action(request_id: UUID) -> dict[str, Any]:
    """游戏在线时用请求 UUID 查当前账号及档案的动作回执。uncertain 表示仍在执行或结果待核实。回执是历史摘要，当前情况请重新 observe。"""
    scope = await receipt_scope()
    if isinstance(scope, dict):
        return scope
    return await asyncio.to_thread(receipts.lookup, request_id, scope=scope)


@mcp.tool(annotations=WRITE)
async def start_expedition(action: Literal["start", "resume", "acknowledge"], token: Token,
                           request_id: UUID | None = None) -> dict[str, Any]:
    """仅用主菜单 expedition 内提供的 action 和 token。空档 start，有进度时 resume。acknowledge 只关闭已显示的 DLC 介绍。不会确认重置。"""
    return await write("expedition", request_id, action=action, token=token)


@mcp.tool(annotations=READ)
async def get_ship_log(offset: Annotated[int, Field(ge=0, le=10000)] = 0,
                       limit: Annotated[int, Field(ge=1, le=50)] = 15) -> dict[str, Any]:
    """按游戏语言读取已揭晓的飞船日志、传闻来源和继续探索标记。按条目分页，next_offset 为空时到达末页。"""
    return await call("log", offset=offset, limit=limit)


@mcp.tool(annotations=READ)
async def get_achievements(view: Literal["earned", "history"] = "earned",
                           offset: Annotated[int, Field(ge=0, le=10000)] = 0,
                           limit: Annotated[int, Field(ge=1, le=50)] = 20) -> dict[str, Any]:
    """earned 只列当前 Steam 已获得的成就，unknown 为查询失败数。history 回看本次游戏、本档案内观察到的成就事件。game_trigger 仅表示游戏触发，observed_unlock 表示确认从未获得变为已获得。"""
    return await call("achievements", view=view, offset=offset, limit=limit)


@mcp.tool(annotations=READ)
async def get_changes(cursor: Token) -> dict[str, Any]:
    """列出从先前 observe 或日志返回的 cursor 至今，新揭晓且仍可见的日志线索。游标过期时重新读取日志。"""
    return await call("changes", cursor=cursor)


@mcp.tool(annotations=WRITE)
async def dialogue(action: Literal["talk", "advance", "choose", "read"], token: Token,
                   option: Annotated[int, Field(ge=1, le=100)] | None = None,
                   request_id: UUID | None = None, hold_after: bool = True,
                   max_pages: Annotated[int, Field(ge=1, le=20)] | None = None, audio: bool = False) -> CallToolResult:
    """用 dialogue.token。talk 交谈，advance 翻一页，choose 用 option 选编号（从 1 开始）。read 连续翻页，最多 max_pages 页或 9.5 秒，遇到任何选项即停。查看 after.dialogue 续读。audio 可附原声。"""
    if (action == "choose") != (option is not None):
        raise ValueError("仅 choose 需要 option。")
    if action == "read":
        return await dialogue_until_choice(token, max_pages or 20, hold_after, audio, request_id)
    if max_pages is not None:
        raise ValueError("仅 read 可限制页数。")
    return present(await write("dialogue", request_id, action=action, token=token, option=option,
                               hold_after=hold_after, **({"audio": True} if audio else {})), None)


@mcp.tool(annotations=WRITE)
async def dialogue_until_choice(token: Token, max_pages: Annotated[int, Field(ge=1, le=20)] = 20,
                                hold_after: bool = True, audio: bool = False,
                                request_id: UUID | None = None) -> CallToolResult:
    """用当前 dialogue.token 连续读完已显示的无选项台词，按序返回翻过的 pages。任何选项（即使只有一个）都停下交给你选。最多 9.5 秒，查看 after.dialogue 续读或选择。默认对话结束时暂歇。audio 可附游戏原声。"""
    return present(await write("dialogue", request_id, action="read", token=token, max_pages=max_pages,
                               hold_after=hold_after, audio=audio), None)


ReplaySeconds = Annotated[int, Field(ge=1, le=10)]
ReplayFrames = Annotated[int, Field(ge=1, le=8)]
ReplayOffset = Annotated[int, Field(ge=0, le=9999)]


@mcp.tool(annotations=READ)
async def replay(source: Literal["recent", "last"] = "recent", seconds: ReplaySeconds | None = None,
                 frames: ReplayFrames | None = None, audio: bool = True, end_offset_ms: ReplayOffset = 0) -> CallToolResult:
    """recent 回看最近 5 秒，last 回看上次死亡前后 10 秒，可跨轮查看。end_offset_ms 向前偏移，frame_ms 标出各帧时间，death_ms 是死亡时刻。暂歇不计时，不推进游戏。"""
    seconds = seconds or (10 if source == "last" else 5)
    frames = frames or (6 if source == "last" else 5)
    return present(await call("replay", source=source, seconds=seconds, frames=frames, audio=audio,
                              end_offset_ms=end_offset_ms), None)


@mcp.tool(annotations=READ)
async def replay_recent(seconds: ReplaySeconds = 5, frames: ReplayFrames = 5, audio: bool = True,
                        end_offset_ms: ReplayOffset = 0) -> CallToolResult:
    """回看 MCP 游玩最近 1–10 秒的画面和立体声，不推进游戏。暂歇不占时长。end_offset_ms 可回看更早一段。frame_ms 是各图在片段内的毫秒数。"""
    return await replay("recent", seconds, frames, audio, end_offset_ms)


@mcp.tool(annotations=READ)
async def get_last_moments(seconds: ReplaySeconds = 10, frames: ReplayFrames = 6, audio: bool = True,
                           end_offset_ms: ReplayOffset = 0) -> CallToolResult:
    """回看上次死亡前后的真实画面和声音，可在下一轮查看。death_ms 是片段内死亡时刻，finalizing 表示仍在收尾。不揭示死因，不推进游戏。"""
    return await replay("last", seconds, frames, audio, end_offset_ms)


@mcp.tool(annotations=WRITE)
async def look_at(token: Token, x: Fraction | None = None, y: Fraction | None = None,
                  right_deg: Heading | None = None, up_deg: Elevation | None = None,
                  hold_after: bool = True, request_id: UUID | None = None, width: Width | None = 720,
                  motion: Literal["fast", "smooth"] = "fast",
                  duration_ms: Annotated[int, Field(ge=500, le=7000)] | None = None,
                  frames: Frames = 1, audio: bool = False, track_signals: bool = False) -> CallToolResult:
    """步行、游泳、飞行或驾驶时转向。用上一帧的 x、y（左上为 0,0，右下为 1,1），或给相对角度 right_deg、up_deg（正值向右、抬头）。两种方式选一种。飞行有惯性，只转向，不刹车或跟踪。检查实际画面和 aim_error_deg。motion=smooth 指定慢转时长 duration_ms，搭配 frames=5、audio=true 边转边听。实际转角看 turn.actual_right_deg、turn.actual_up_deg，位移单位为米。装备信号镜时加 track_signals=true 记录途中屏幕标签、相对转角和时间。"""
    pixel = x is not None and y is not None
    angles = right_deg is not None or up_deg is not None
    if (x is None) != (y is None) or pixel == angles:
        raise ValueError("请给出一对画面坐标，或至少一个相对角度。")
    aim = {"x": x, "y": y} if pixel else {"right_deg": right_deg or 0, "up_deg": up_deg or 0}
    if motion == "fast" and duration_ms is not None:
        raise ValueError("仅慢转接受 duration_ms。")
    check_frames(frames, width)
    if track_signals:
        aim["track_signals"] = True
    if motion == "smooth" or frames > 1 or audio:
        aim.update(motion=motion, frames=frames, audio=audio)
    return await control(request_id, width, group="explore", action="aim", token=token, **aim,
                         duration_ms=duration_ms or (3000 if motion == "smooth" else 4200), hold_after=hold_after)


@mcp.tool(annotations=WRITE)
async def explore(action: Explore, token: Token, duration_ms: Duration = 250, forward: Axis = 0,
                  right: Axis = 0, up: Axis = 0, turn: Axis = 0, pitch: Axis = 0,
                  hold_after: bool = True, request_id: UUID | None = None, width: Width | None = None,
                  audio: bool = False, track_signals: bool = False) -> CallToolResult:
    """有限时长的玩家操作。move 移动或转头，forward 前、right 右、up 喷气向上、turn 右转、pitch 抬头，各 -1 至 1。
    步行微调 150–400 ms，开阔地 1–2 秒。普通步行满幅转向约 160 度/秒。jump 蓄力约 350 ms 后松开起跳，随后 move 继续向前。
    interact 交互，secondary 次要交互（如篝火打盹），primary 主操作（瞄准后按住约 2 秒翻译），alternate 副操作，scope 信号镜，tool_left/right 翻译翻页或更改频率，cancel 收起。width 可附图。
    飞船电脑用 log_mode 切换视图，传闻视图用 move 平移，地图视图用 up/down/left/right，interact 查看，scroll_up/down 滚动，mark 标记。喷气背包 boost 需同时传 up=1。失重时用 roll 搭配 turn 翻滚，can_match 时用 match 匹配速度。
    wait 让时间流逝，hold 暂停思考，release 恢复。默认操作后尽量暂停，连续游玩可设 hold_after=false。displacement_m 是相对同一地面的净位移。"""
    return await single("explore", action, token, duration_ms, forward, right, up, turn, pitch,
                        hold_after, request_id, width, audio, track_signals)


@mcp.tool(annotations=WRITE)
async def scout(action: Scout, token: Token,
                duration_ms: Duration | None = None, hold_after: bool = True,
                request_id: UUID | None = None, width: Width | None = None, audio: bool = False,
                launch: bool = False, interval_ms: Annotated[int, Field(ge=150, le=2000)] = 350,
                max_photos: Annotated[int, Field(ge=1, le=8)] = 8,
                stop_on: Literal["anchored", "duration"] = "anchored",
                camera: Literal["forward", "reverse"] = "forward") -> CallToolResult:
    """装备、发射小侦察兵，按提示旋转相机、拍照或召回。装备后 burst 可连拍，launch=true 先发射，否则使用已发射的侦察兵。默认 4 秒，附着或达到张数即停。stop_on=duration 可在附着后继续拍。launch_failed 表示没发射成功，camera_unavailable 表示该相机不可用。原版相机限制照常，按 frame_ms 返回实拍照片，width 最大 640。"""
    options = {}
    if action == "burst":
        if width and width > 640:
            raise ValueError("连拍宽度上限为 640。")
        width = width or 512
        options.update(launch=launch, interval_ms=interval_ms, max_photos=max_photos,
                       stop_on=stop_on, camera=camera)
    elif launch or interval_ms != 350 or max_photos != 8 or stop_on != "anchored" or camera != "forward":
        raise ValueError("仅 burst 接受连拍参数。")
    return await control(request_id, width, group="scout", action=action, token=token, audio=audio,
                         duration_ms=duration_ms or (4000 if action == "burst" else 650),
                         hold_after=hold_after, **options)


@mcp.tool(annotations=WRITE)
async def pilot(action: Pilot, token: Token, duration_ms: Duration = 500,
                forward: Axis = 0, right: Axis = 0, up: Axis = 0, turn: Axis = 0, pitch: Axis = 0,
                hold_after: bool = True, request_id: UUID | None = None, width: Width | None = None,
                audio: bool = False, track_signals: bool = False) -> CallToolResult:
    """驾驶席操作。降落视角下 leave_seat 会先等驾驶舱回正再离座。只想退出降落视角用 landing_camera。steer 的 forward 前、right 右、up 上、turn 右转、pitch 抬头均为 -1 至 1。起飞需持续上推。
    lock 锁定准星目标，can_autopilot 时才可启用自动驾驶，abort 取消，can_match 时用 match 按住匹配速度。自动驾驶不避障。用 look_at 转向，explore wait 推进并检查 ship 和 target，可传 width 附图。
    target.meters 为锁定目标距离，closing_mps 正数为接近。ship.instruments 的 clearance_m 为原生地形高度计读数，锁定当地天体时另有估算的 climb_mps（上升为正）和 lateral_mps。match 成功即停，重力照常。着陆以 landed 为准，damaged 显示受损部件。"""
    return await single("pilot", action, token, duration_ms, forward, right, up, turn, pitch,
                        hold_after, request_id, width, audio, track_signals)


async def single(group, action, token, duration_ms, forward, right, up, turn, pitch,
                 hold_after, request_id, width, audio, track_signals, expect_tool=None):
    check_input(action, (forward, right, up, turn, pitch), expect_tool)
    if action in {"hold", "release"} and audio:
        raise ValueError("即时暂歇或释放不能附带声音。")
    return await control(request_id, width, group=group, action=action, token=token,
                         duration_ms=duration_ms, forward=forward, right=right, up=up, turn=turn,
                         pitch=pitch, hold_after=hold_after, audio=audio, track_signals=track_signals,
                         **({"expect_tool": expect_tool} if expect_tool else {}))


class Burst(BaseModel):
    model_config = ConfigDict(extra="forbid")
    launch: bool = False
    interval_ms: int = Field(default=350, ge=150, le=2000)
    max_photos: int = Field(default=8, ge=1, le=8)
    stop_on: Literal["anchored", "duration"] = "anchored"
    camera: Literal["forward", "reverse"] = "forward"


@mcp.tool(annotations=WRITE)
async def act(action: Action, token: Token, duration_ms: Duration | None = None,
              forward: Axis = 0, right: Axis = 0, up: Axis = 0, turn: Axis = 0, pitch: Axis = 0,
              hold_after: bool = True, request_id: UUID | None = None, width: Width | None = None,
              audio: bool = False, track_signals: bool = False, expect_tool: Equipment | None = None,
              burst: Burst | None = None) -> CallToolResult:
    """单步玩家输入，默认结束后暂歇。move 步行，steer 驾驶，roll 翻滚。forward 前、right 右、up 上推、turn 右转、pitch 抬头，各 -1 至 1。jump 蓄力约 350 ms，boost 配 up=1。lock 锁定，match 匹配速度（不带方向），autopilot 不避障，abort 取消，landing_camera 切视角，leave_seat 等镜头回正离座。
    interact 交互，secondary 次要交互，primary 主操作或按住翻译，scope 信号镜，tool_left/right 切频或翻页，cancel 返回。unequip 仅收起指定 expect_tool。侦察兵 equip 装备、launch 发射、photo 拍摄、recall 召回、burst 连拍（可传 burst={launch:true}，宽度≤640，默认 4 秒）。飞船电脑用 log_mode、move、方向键、interact、scroll_up/down 和 mark。wait 推进时间，hold 暂歇，release 交还。"""
    group = action_group(action)
    if burst is not None and action != "burst":
        raise ValueError("仅连拍可传 burst 参数。")
    if group == "scout":
        check_input(action, (forward, right, up, turn, pitch), expect_tool)
        if track_signals:
            raise ValueError("操作侦察兵时无法追踪信号镜。")
        return await scout(action, token, duration_ms, hold_after, request_id, width, audio,
                           **(burst.model_dump() if burst else {}))
    return await single(group, action, token, duration_ms or (500 if group == "pilot" else 250),
                        forward, right, up, turn, pitch, hold_after, request_id, width, audio,
                        track_signals, expect_tool)


Event = Literal["landed", "grounded", "braking", "arrived", "matched", "prompt", "translated", "dialogue",
                "airborne", "gravity_changed", "damaged", "blocked"]
Conditions = Annotated[list[Event], Field(min_length=1, max_length=8)]


class StopWhen(BaseModel):
    model_config = ConfigDict(extra="forbid", allow_inf_nan=False, strict=True)
    distance_traveled_m: float | None = Field(default=None, gt=0, le=10000)
    down_speed_gte: float | None = Field(default=None, gt=0, le=1000)
    lateral_speed_lte: float | None = Field(default=None, ge=0, le=1000)
    target_distance_lte: float | None = Field(default=None, ge=0, le=1000000)


class Step(BaseModel):
    model_config = ConfigDict(extra="forbid")
    action: StepAction
    duration_ms: Annotated[int, Field(ge=50, le=6000)] | None = None
    expect_tool: Equipment | None = None
    forward: Axis = 0
    right: Axis = 0
    up: Axis = 0
    turn: Axis = 0
    pitch: Axis = 0

    def command(self):
        check_input(self.action, (self.forward, self.right, self.up, self.turn, self.pitch), self.expect_tool)
        if self.duration_ms is None and self.action not in {"scope", "unequip", "flashlight"}:
            raise ValueError("移动、等待或匹配需要 duration_ms。")
        return {**self.model_dump(exclude_defaults=True), "group": action_group(self.action),
                "duration_ms": self.duration_ms or 350}


ListenMs = Annotated[int, Field(ge=2000, le=10000)]


async def run_series(kind, token, commands, stop_on, hold_after, width, frames, audio,
                     request_id, track_signals, limits=None):
    check_frames(frames, width)
    options = {} if kind == "listen" else {"stop_on": stop_on, "frames": frames}
    if limits:
        options["stop_when"] = limits
    return await control(request_id, width, group="series", action=kind, token=token, steps=commands,
                         hold_after=hold_after, audio=audio, track_signals=track_signals, **options)


@mcp.tool(annotations=WRITE)
async def sequence(token: Token, steps: Annotated[list[Step], Field(min_length=1, max_length=8)] | None = None,
                   stop_on: Event | Conditions | None = None, hold_after: bool = True, width: Width | None = 720,
                   frames: Frames = 1, audio: bool = False, request_id: UUID | None = None,
                   track_signals: bool = False, stop_when: StopWhen | None = None,
                   event: Event | None = None, timeout_ms: Duration | None = None,
                   listen_ms: ListenMs | None = None) -> CallToolResult:
    """三选一。steps 连续 1–8 步，共≤6000 ms，方向同 act。每步给 duration_ms，scope 从空手拿出信号镜、unequip 收起 expect_tool 指定的 signalscope 或 probe、flashlight 切灯默认 350 ms。装备不符或未完成就停。
    event 单独等待事件（grounded 站稳、landed 着陆、prompt 新提示、dialogue 对话），timeout_ms 默认 6000，最多 7000。matched 主动匹配，translated 用已装备翻译器，其他事件等待，blocked 要用 steps。listen_ms 单独听 2000–10000 ms 游戏混音，不附图。
    以下停止条件仅用于 steps。
    stop_when 可按累计移动米数 distance_traveled_m、下行速度≥down_speed_gte、水平速度≤lateral_speed_lte（米/秒）、手动锁定且 HUD 显示距离≤target_distance_lte（米）停下。累计路程限人物，速度也可使用驾驶舱现有仪表读数。不能确定参照或目标时停止。任一触发即停，松开输入后惯性仍在。
    stop_on 可给一个或多个条件，任一满足即停。airborne 意外离地、gravity_changed 重力方向突变、damaged 人物受伤、blocked 持续推动受阻。movement.events 是实际经过，track_signals=true 附信号镜沿途读数。手动接管、模式切换、匹配成功或事件触发会提前结束。steps 为实际执行记录。frames=3–5 按 frame_ms 顺序附小图，audio=true 录制同步游戏声音（动作至少 2 秒）。"""
    if sum(x is not None for x in (steps, event, listen_ms)) != 1:
        raise ValueError("steps、event、listen_ms 必须且只能选一种。")
    if steps is None and (stop_on is not None or stop_when is not None):
        raise ValueError("只有 steps 接受 stop_on 和 stop_when。")
    if event is not None:
        return await advance_until(token, event, timeout_ms or 6000, hold_after, width, frames,
                                   request_id, audio, track_signals)
    if timeout_ms is not None:
        raise ValueError("只有 event 接受 timeout_ms。")
    if listen_ms is not None:
        if frames != 1 or width not in (None, 720):
            raise ValueError("单独听声音不附图，边听边看请用 steps。")
        return await listen(token, listen_ms, hold_after, request_id, track_signals)
    if isinstance(stop_on, list) and len(set(stop_on)) != len(stop_on):
        raise ValueError("停止条件不能重复。")
    limits = stop_when.model_dump(exclude_none=True) if stop_when is not None else None
    if limits == {}:
        raise ValueError("至少给出一个有效阈值。")
    commands = [step.command() for step in steps]
    total = sum(step["duration_ms"] for step in commands)
    if total > 6000 or audio and total < 2000:
        raise ValueError("总时长最多 6000 ms，录音时至少 2000 ms。")
    return await run_series("sequence", token, commands, stop_on, hold_after, width, frames, audio,
                            request_id, track_signals, limits)


@mcp.tool(annotations=WRITE)
async def advance_until(token: Token, event: Event, timeout_ms: Duration = 6000,
                        hold_after: bool = True, width: Width | None = 720, frames: Frames = 1,
                        request_id: UUID | None = None, audio: bool = False,
                        track_signals: bool = False) -> CallToolResult:
    """推进至 landed 飞船落地、grounded 人物站稳、braking 自动驾驶制动、arrived 到达、prompt 新中心提示或 dialogue 对话。matched 按住匹配速度，translated 在已装备翻译器时按住主操作等待新译文。
    最多 7000 ms。event_reached 表示满足条件，timeout 表示等待结束，均需看 after。frames=3–5 按 frame_ms 顺序附小图，提前结束可能较少。"""
    if event == "blocked":
        raise ValueError("受阻需要主动移动，请用 sequence。")
    action = {"matched": "match", "translated": "primary"}.get(event, "wait")
    return await run_series("advance_until", token, [dict(action=action, group="explore", duration_ms=timeout_ms)],
                            event, hold_after, width, frames, audio, request_id, track_signals)


@mcp.tool(annotations=WRITE)
async def menu(screen: Literal["title", "pause"], action: Literal["start", "resume", "acknowledge", "pause", "meditate"],
               token: Token, request_id: UUID | None = None) -> CallToolResult:
    """title 只能用 expedition 给出的 action 和 token 继续或开始探险、关闭 DLC 告知。pause 用现场 token 执行 pause，恢复 resume 或冥想 meditate 要用本连接器打开菜单后的 pause_token。仅 can_meditate=true 且确定结束本轮时才冥想。meditating 后等待醒来，不重发。"""
    if screen == "title" and action in {"start", "resume", "acknowledge"}:
        return present(await start_expedition(action, token, request_id), None)
    if screen == "pause" and action in {"pause", "resume", "meditate"}:
        return await pause_game(action, token, request_id)
    raise ValueError("操作不属于指定菜单。")


@mcp.tool(annotations=WRITE)
async def pause_game(action: Literal["pause", "resume", "meditate"], token: Token,
                     request_id: UUID | None = None) -> CallToolResult:
    """pause 使用现场 token 打开原生暂停菜单。resume 和 meditate 只接受本连接器打开的顶层菜单的 pause_token，取自 after 或 observe。
    resume 恢复后尽量暂歇，交还玩家用 explore release。meditate 仅当 can_meditate=true 且决定结束本轮时使用，会确认原生“冥想直到下一个循环”。meditating 表示已触发，短暂的 dead 或 loading 是正常转场。重新 observe，只有 waking=true 才需 wake，不要重发冥想。"""
    return await control(request_id, None, group="menu", action=action + "_menu", token=token)


@mcp.tool(annotations=WRITE)
async def listen(token: Token, duration_ms: ListenMs = 3000,
                 hold_after: bool = True, request_id: UUID | None = None,
                 track_signals: bool = False) -> CallToolResult:
    """让游戏运行 2–10 秒并听当前方向的游戏立体声，结束后默认暂歇。只返回本次游戏混音 WAV，检查 audio_status 和 audio_ms。需要边走边听用 sequence 的 audio。"""
    return await run_series("listen", token, [dict(action="wait", group="explore", duration_ms=duration_ms)],
                            None, hold_after, None, 1, True, request_id, track_signals)


PLAYER = "ui://outer-wilds/recording-v1.html"


@mcp.resource(PLAYER, mime_type="text/html;profile=mcp-app",
              meta={"ui": {"prefersBorder": True, "csp": {"connectDomains": [], "resourceDomains": []}}})
def recording_player() -> str:
    """本次游玩的本地录像播放器。"""
    return Path(__file__).with_name("player.html").read_text(encoding="utf-8")


@mcp.tool(annotations=WRITE)
async def start_recording(token: Token, fps: Literal[5, 10, 15] = 10,
                          width: Annotated[int, Field(ge=320, le=960)] = 960,
                          seconds: Annotated[int, Field(ge=1, le=180)] = 180,
                          request_id: UUID | None = None) -> dict[str, Any]:
    """用现场 token 开始录制游戏画面和立体声到本机私人目录。只在需要留念时用。不会解除暂歇，用 after 的新令牌正常游玩，自动跳过暂歇。最多 180 秒，死亡转场、手动接管或进入菜单自动收尾。记下 recording_id。"""
    return await write("record", request_id, action="start", token=token, fps=fps, width=width, seconds=seconds)


@mcp.tool(annotations=WRITE)
async def stop_recording(recording_id: Token, request_id: UUID | None = None) -> dict[str, Any]:
    """结束指定录像，保留现有游戏暂停状态。encoding 表示本机正在编码，请稍后用 get_recording 查看结果，无需反复停止。"""
    return await write("record", request_id, action="stop", recording_id=recording_id)


@mcp.tool(annotations=READ, meta={"ui": {"resourceUri": PLAYER}, "openai/outputTemplate": PLAYER})
async def get_recording(recording_id: Token | None = None) -> dict[str, Any]:
    """查看本次游戏当前档案的指定录像或最近一段。ready 时可在支持播放器的宿主加载和保存。完整 MP4 在本机保留，本版新录像可在同一账号和档案中跨启动取回。"""
    return await call("movie", recording_id=recording_id)


@mcp.tool(annotations=READ, meta={"ui": {"visibility": ["app", "model"]}, "openai/widgetAccessible": True})
async def read_recording(recording_id: Token, part: Annotated[int, Field(ge=0, le=4095)]) -> CallToolResult:
    """读取已完成录像的指定二进制分块。part 从 0 起，按序拼接全部 parts 后校验 size_bytes 及 sha256。只在宿主支持二进制文件拼接时使用，不把二进制内容写进对话。"""
    result = await call("movie", recording_id=recording_id, part=part)
    blob = result.pop("blob", None)
    blocks = [TextContent(type="text", text=json.dumps(result, ensure_ascii=False))]
    if blob:
        blocks.append(EmbeddedResource(type="resource", resource=BlobResourceContents(
            uri=f"recording://local/{recording_id}/part/{part}",
            mimeType="video/mp4" if result.get("parts") == 1 else "application/octet-stream", blob=blob)))
    return CallToolResult(content=blocks, structuredContent=result)


@mcp.tool(annotations=WRITE)
async def save_memory(memory_id: Token, title: Annotated[str, Field(max_length=80)] = "",
                      note: Annotated[str, Field(max_length=600)] = "",
                      frame_ms: Annotated[int, Field(ge=0, lt=180000)] | None = None,
                      request_id: UUID | None = None) -> dict[str, Any]:
    """收藏现有画面或录像，可修改标题、备注。新编辑可省略 request_id，重试同一次操作保留原参数。传正式录像编号及 frame_ms 可单独收藏该帧。不支持从十秒回放补拍。"""
    return await write("save", request_id, memory_id=memory_id, title=title, note=note, frame_ms=frame_ms)


@mcp.tool(annotations=READ)
async def list_memories(kind: Literal["all", "saved", "temporary", "recording"] = "all",
                        limit: Annotated[int, Field(ge=1, le=20)] = 10,
                        before: Token | None = None, thumbnails: bool = False) -> CallToolResult:
    """查看当前档案的相册，按新到旧排列。before 传 next_before。thumbnails=true 返回本页照片小图，按 thumbnail_ids 顺序。"""
    data = await call("album", kind=kind, limit=limit, before=before, thumbnails=thumbnails)
    images = data.pop("thumbnails", [])
    return CallToolResult(content=[TextContent(type="text", text=json.dumps(data, ensure_ascii=False)),
                                   *(ImageContent(type="image", mimeType="image/jpeg", data=x) for x in images)],
                          structuredContent=data)


@mcp.tool(annotations=READ)
async def get_memory(memory_id: Token) -> CallToolResult:
    """取回原图或正式录像信息。影片用返回的 recording_id 调用 get_recording 播放或 read_recording 取回。"""
    data = await call("memory", memory_id=memory_id)
    return present(data, data.pop("jpeg", None))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--http", action="store_true")
    if parser.parse_args().http:
        import uvicorn

        uvicorn.run(LocalEndpoint(mcp.streamable_http_app(), local_key()), host=HOST, port=PORT,
                    access_log=False, proxy_headers=False, ws="none", log_level="warning")
    else:
        mcp.run(transport="stdio")
