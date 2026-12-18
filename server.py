"""Outer Wilds MCP. Both transports use the same local game and intent journal."""

import argparse
import asyncio
import hmac
import json
import secrets
import socket
from pathlib import Path
from typing import Annotated, Any, Literal
from uuid import UUID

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


class OuterWildsServer(FastMCP):
    async def list_tools(self):
        tools = await super().list_tools()
        for tool in tools:
            tool.inputSchema["additionalProperties"] = False
        return tools

    async def call_tool(self, name, arguments):
        for tool in await self.list_tools():
            if tool.name == name and arguments.keys() - tool.inputSchema["properties"].keys():
                raise ValueError("包含未定义的参数。")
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
    instructions="中断或换窗口先 resume_context，不知道请求号时用 recent_actions。相册用 list_memories、get_memory、save_memory。先 observe，需要辨认环境时用 view_screen。只用当前画面、已揭晓的日志和玩家给出的经历推理，避免剧透。"
    "仅在受托游玩时操作。主菜单用 expedition 提供的动作和 token，对话用 dialogue 内的 token，其余用最新现场 token。"
    "操作后看 after 或重新观察，传 width=720 可在动作结束时附带游戏画面。用 look_at 瞄准画面。track_signals=true 可记录信号镜沿途可见标签。位移看 movement，角度看 turn。input_sent 只表示完成输入。"
    "held 表示连接器暂时停住世界，下一步行动会恢复，交还玩家用 explore release。"
    "使用 sequence 组合动作，advance_until 等游戏事件。listen 听游戏混音，耗时操作可加 audio=true。"
    "对话可用 dialogue_until_choice 连读，选项自行选择。scout burst 连拍。replay_recent 回看，last_moments_available 时用 get_last_moments。需要长时间离开用 pause_game。"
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


async def write(op: str, request_id: UUID | None, **args) -> dict[str, Any]:
    return await asyncio.to_thread(receipts.run, request_id, {"op": op, **args}, exchange)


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
async def observe() -> dict[str, Any]:
    """body_motion 给出前后左右升降速度（m/s）、参照面、受力加速度、身体坐标下的下方、腾空时长及近期落地速度。查看游戏阶段、令牌、HUD、对话、翻译和页码、手中物品 equipment.held_item、信号镜、飞船电脑和飞行状态。held 时世界暂歇，prompts_before_hold 为停住前的提示，waking 时用 explore wake。"""
    return await call("observe")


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
    result = await call("screen", width=width)
    image = result.pop("jpeg", None)
    if image:
        state = result.pop("state")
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
    """用请求 UUID 查动作回执。uncertain 表示仍在执行或结果待核实。回执是历史摘要，当前情况请重新 observe。"""
    return await asyncio.to_thread(receipts.lookup, request_id)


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
async def dialogue(action: Literal["talk", "advance", "choose"], token: Token,
                   option: Annotated[int, Field(ge=1, le=100)] | None = None,
                   request_id: UUID | None = None, hold_after: bool = True) -> dict[str, Any]:
    """talk 与当前聚焦且有交谈提示的角色交谈，advance 继续无选项的页面，choose 用 option 选择画面上的编号（从 1 开始）。每次使用最新 token。看 after 确认。默认对话结束后在能操作时暂歇。"""
    if (action == "choose") != (option is not None):
        raise ValueError("仅 choose 需要 option。")
    return await write("dialogue", request_id, action=action, token=token, option=option, hold_after=hold_after)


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


async def replay(source: str, seconds: int, frames: int, audio: bool, end_offset_ms: int) -> CallToolResult:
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
    if frames > 1 and width is None:
        raise ValueError("连续画面需要 width。")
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
    if action in {"hold", "release"} and audio:
        raise ValueError("即时暂歇或释放不能附带声音。")
    if action in {"wait", "hold", "release", "wake"} and any((forward, right, up, turn, pitch)):
        raise ValueError("时间和醒来操作不接受方向输入。")
    return await control(request_id, width, group="explore", action=action, token=token,
                         duration_ms=duration_ms, forward=forward, right=right, up=up, turn=turn,
                         pitch=pitch, hold_after=hold_after, audio=audio, track_signals=track_signals)


@mcp.tool(annotations=WRITE)
async def scout(action: Literal["equip", "launch", "photo", "recall", "tool_left", "tool_right",
                                "tool_up", "tool_down", "alternate", "cancel", "burst"], token: Token,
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
async def pilot(action: Literal["steer", "lock", "autopilot", "abort", "match", "landing_camera",
                                "leave_seat", "roll"], token: Token, duration_ms: Duration = 500,
                forward: Axis = 0, right: Axis = 0, up: Axis = 0, turn: Axis = 0, pitch: Axis = 0,
                hold_after: bool = True, request_id: UUID | None = None, width: Width | None = None,
                audio: bool = False, track_signals: bool = False) -> CallToolResult:
    """驾驶席操作。降落视角下 leave_seat 会先等驾驶舱回正再离座。只想退出降落视角用 landing_camera。steer 的 forward 前、right 右、up 上、turn 右转、pitch 抬头均为 -1 至 1。起飞需持续上推。
    lock 锁定准星目标，can_autopilot 时才可启用自动驾驶，abort 取消，can_match 时用 match 按住匹配速度。自动驾驶不避障。用 look_at 转向，explore wait 推进并检查 ship 和 target，可传 width 附图。
    target.meters 为锁定目标距离，closing_mps 正数为接近。ship.instruments 的 clearance_m 为原生地形高度计读数，锁定当地天体时另有估算的 climb_mps（上升为正）和 lateral_mps。match 成功即停，重力照常。着陆以 landed 为准，damaged 显示受损部件。"""
    if action not in {"steer", "roll"} and any((forward, right, up, turn, pitch)):
        raise ValueError("手动驾驶或翻滚时才可传方向轴。")
    return await control(request_id, width, group="pilot", action=action, token=token,
                         duration_ms=duration_ms, forward=forward, right=right, up=up, turn=turn,
                         pitch=pitch, hold_after=hold_after, audio=audio, track_signals=track_signals)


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
    action: Literal["move", "jump", "boost", "roll", "steer", "match", "wait"]
    duration_ms: Annotated[int, Field(ge=50, le=6000)]
    forward: Axis = 0
    right: Axis = 0
    up: Axis = 0
    turn: Axis = 0
    pitch: Axis = 0

    def command(self):
        if self.action in {"wait", "match"} and any((self.forward, self.right, self.up, self.turn, self.pitch)):
            raise ValueError("等待和匹配速度不接受方向轴。")
        return {**self.model_dump(exclude_defaults=True), "group": "pilot" if self.action == "steer" else "explore"}


@mcp.tool(annotations=WRITE)
async def sequence(token: Token, steps: Annotated[list[Step], Field(min_length=1, max_length=8)],
                   stop_on: Event | Conditions | None = None, hold_after: bool = True, width: Width | None = 720,
                   frames: Frames = 1, audio: bool = False, request_id: UUID | None = None,
                   track_signals: bool = False, stop_when: StopWhen | None = None) -> CallToolResult:
    """按顺序连续执行 1–8 段手动输入，总时长最多 6000 ms，仅在结束时暂歇。步行 move、跳跃 jump、喷气 boost、翻滚 roll、驾驶 steer、匹配 match 或等待 wait。方向轴与 explore、pilot 相同。
    stop_when 可按累计移动米数 distance_traveled_m、下行速度≥down_speed_gte、水平速度≤lateral_speed_lte（米/秒）、手动锁定且 HUD 显示距离≤target_distance_lte（米）停下。累计路程限人物，速度也可使用驾驶舱现有仪表读数。不能确定参照或目标时停止。任一触发即停，松开输入后惯性仍在。
    stop_on 可给一个或多个条件，任一满足即停。airborne 意外离地、gravity_changed 重力方向突变、damaged 人物受伤、blocked 持续推动受阻。movement.events 是实际经过，track_signals=true 附信号镜沿途读数。手动接管、模式切换、匹配成功或事件触发会提前结束。steps 为实际执行记录。frames=3–5 按 frame_ms 顺序附小图，audio=true 录制同步游戏声音（动作至少 2 秒）。"""
    if isinstance(stop_on, list) and len(set(stop_on)) != len(stop_on):
        raise ValueError("停止条件不能重复。")
    limits = stop_when.model_dump(exclude_none=True) if stop_when is not None else None
    if limits == {}:
        raise ValueError("至少给出一个有效阈值。")
    total = sum(step.duration_ms for step in steps)
    if total > 6000 or audio and total < 2000:
        raise ValueError("总时长最多 6000 ms，录音时至少 2000 ms。")
    if frames > 1 and width is None:
        raise ValueError("连续画面需要 width。")
    return await control(request_id, width, group="series", action="sequence", token=token,
                         steps=[step.command() for step in steps], stop_on=stop_on,
                         **({"stop_when": limits} if limits else {}),
                         hold_after=hold_after, frames=frames, audio=audio, track_signals=track_signals)


@mcp.tool(annotations=WRITE)
async def advance_until(token: Token, event: Event, timeout_ms: Duration = 6000,
                        hold_after: bool = True, width: Width | None = 720, frames: Frames = 1,
                        request_id: UUID | None = None, audio: bool = False,
                        track_signals: bool = False) -> CallToolResult:
    """推进至 landed 飞船落地、grounded 人物站稳、braking 自动驾驶制动、arrived 到达、prompt 新中心提示或 dialogue 对话。matched 按住匹配速度，translated 在已装备翻译器时按住主操作等待新译文。
    最多 7000 ms。event_reached 表示满足条件，timeout 表示等待结束，均需看 after。frames=3–5 按 frame_ms 顺序附小图，提前结束可能较少。"""
    if frames > 1 and width is None:
        raise ValueError("连续画面需要 width。")
    if event == "blocked":
        raise ValueError("受阻需要主动移动，请用 sequence。")
    action = {"matched": "match", "translated": "primary"}.get(event, "wait")
    return await control(request_id, width, group="series", action="advance_until", token=token,
                         steps=[dict(action=action, group="explore", duration_ms=timeout_ms)],
                         stop_on=event, hold_after=hold_after, frames=frames, audio=audio, track_signals=track_signals)


@mcp.tool(annotations=WRITE)
async def pause_game(action: Literal["pause", "resume"], token: Token,
                     request_id: UUID | None = None) -> CallToolResult:
    """长时间离开时用现场 token 打开游戏原生暂停菜单。仅可用 after.pause_token 或 observe.pause_token 恢复本连接器打开的顶层菜单。恢复后尽量暂歇，交还玩家用 explore release。"""
    return await control(request_id, None, group="menu", action=action + "_menu", token=token)


@mcp.tool(annotations=WRITE)
async def listen(token: Token, duration_ms: Annotated[int, Field(ge=2000, le=10000)] = 3000,
                 hold_after: bool = True, request_id: UUID | None = None,
                 track_signals: bool = False) -> CallToolResult:
    """让游戏运行 2–10 秒并听当前方向的游戏立体声，结束后默认暂歇。只返回本次游戏混音 WAV，检查 audio_status 和 audio_ms。需要边走边听用 sequence 的 audio。"""
    return await control(request_id, None, group="series", action="listen", token=token, audio=True, track_signals=track_signals,
                         steps=[dict(action="wait", group="explore", duration_ms=duration_ms)],
                         hold_after=hold_after)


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
    """收藏现有画面或录像，可自行填写标题、备注。传正式录像编号及 frame_ms 可单独收藏该帧。不支持从十秒回放补拍。"""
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
