# 星际拓荒 MCP

[English](README.md) · [MIT 许可证](LICENSE) · Windows · Steam · v0.16.0

让支持 MCP 的客户端通过游戏里的眼睛和耳朵探索《星际拓荒》。它能观察现场、阅读已揭晓的飞船日志、听信号镜，也能接管步行、对话、翻译、驾驶和侦察兵拍照。换到新对话后，还能查看上一次的操作和自己的旅行相册。

第一次游玩可以这样开始。

> 看看眼前的环境和已经读过的飞船日志，告诉我你想去哪里调查。先别剧透，等我说接管后再操作。我说交还时，请立即恢复游戏。

**这是在玩你的正式存档。** 安装器会单独复制游戏文件，存档和成就仍属于当前 Steam 账号。探索、对话、时间推进和死亡都可能改变进度。安装前请备份存档，第一次使用时建议在场观察。

## 安装

1. 准备 Windows、Steam 版原版游戏、PowerShell 7.4 或以上版本、Python 3.11 或以上版本。确保 `python` 可从命令行调用。先从 Steam 启动一次游戏，退出并等待云同步完成。
2. 下载 [v0.16.0 源码 ZIP](https://github.com/zdf1939/outer-wilds-mcp/archive/refs/tags/v0.16.0.zip) 并解压，或克隆此仓库。请为游戏副本和录像预留空间。
3. 阅读 [install.ps1](install.ps1)，在游戏已关闭时，从解压后的项目根目录运行下列命令。脚本会校验 OWML 2.16.3，安装 Python 依赖，把游戏复制到 `.runtime/game`，并使用本机游戏程序集编译模组。

```powershell
pwsh -NoProfile -File .\install.ps1
```

自动查找失败时，可追加 `-GameDir 'D:\SteamLibrary\steamapps\common\Outer Wilds'`，替换为实际安装目录。游戏更新后请重跑完整安装。升级连接器时保留原有的 `.runtime` 与密钥。

## 连接客户端

登录 Steam，双击 [start-outer-wilds-mcp.cmd](start-outer-wilds-mcp.cmd)。首次启动请在游戏中完成亮度设置和档案选择。启动器会检查当前账号、启动本机 HTTP 服务，并打开加载模组的游戏副本。

本机默认使用 stdio，无需远程凭据。使用 Codex 时在项目根目录执行下列命令。其他客户端可参考 [JSON 示例](README.md#connect-a-local-client)。

```powershell
codex mcp add outer-wilds -- "$PWD\.runtime\venv\Scripts\python.exe" "$PWD\server.py"
```

刷新客户端后调用 `status`，核对 `server_version="0.16.0"` 和 `tool_count=21`。正常进入主菜单或游玩场景后应有 `game_ready=true`。关闭游戏后仍能发现工具，此时 `bridge_status=offline`。需要远程使用时，请参考[专用隧道配置与排障](CONNECTION.md)。

双击 [stop-outer-wilds-mcp.cmd](stop-outer-wilds-mcp.cmd) 停止本组件的 HTTP 和专用隧道。游戏由玩家自行退出。

## 存档和隐私

只连接可信客户端。客户端能够接收游戏内的画面、声音、文字和收藏，也能执行会影响游戏进度的动作。保管好 `.runtime`，不要上传其中的游戏文件、密钥、录像和历史记录。同一台电脑一次只运行一个版本。

共享电脑换号时，先退出游戏并等 Steam 云同步结束，切到目标账号后再用上述入口。直接从 Steam 库、OWML 或游戏程序启动会绕过本地隔离。已经有游戏进程时，启动器只连接原进程，不会在运行中切换档案。

- [启动检查](ow_profiles.py) 先核对 Steam 登录、云存档标记以及档案索引、进度和云端设置的路径与摘要。标记未更新时会尝试打开 Steam 游戏详情等待同步。云文件缺失、冲突或登录发生变化时停止启动，请先在 Steam 核实同步状态。
- Steam 负责切换云文件。启动器单独切换 `Backup`、`Temp` 和未随 Steam 切换的图形、按键设置。请保留游戏存档目录旁的 `Outer Wilds MCP Profiles`。首次无法确定归属的旧文件单独保存在其中的 `unassigned`，不会自动导入。
- 没有档案的账号到达标题场景后，一键入口可显示 `game_scene=profile_setup` 和 `game_ready=false`。等游戏提示后自行建档或取消退出。启动器不会替你创建档案、开始探险或改变 Steam 成就。

## 游玩手册

### 接管与交还

- 先用 `status` 核对版本和游戏阶段，再用 `observe` 读取现场。需要判断空间位置时用 `observe(width=720)`。游戏画面来自 Unity，排除桌面、标题档案页和设置页。图像状态单列为 `view_status`。主菜单、暂停或转场时即使 `view_status=no_game_view`，仍按顶层 `status`、`expedition` 或 `pause_token` 判断。录制期间有图和无图的观察都会显示 `recording`。
- 主菜单只用 `expedition` 给出的动作及令牌。对话只用 `dialogue` 里的动作及令牌。其余操作使用最新现场的 `token`。令牌在使用、到期、场景或交互变化后失效。遇到 `stale` 时查看 `token_reason` 和 `after`，用最新提示重新判断。没有新现场时再调用 `observe`。`token_seconds_left` 以秒为单位，自动暂停时与剩余暂停时间一致。
- 普通行动结束时默认尝试暂停世界。看 `held` 和 `hold_seconds_left` 确认，最长 300 秒。继续输入会自动解除本连接器的暂停。玩家可用移动、转向等常规输入接回控制。交还时调用 `act(action="release")` 并带现场令牌。连续游玩可传 `hold_after=false`。剧情、读字、转场等会由游戏自行决定能否暂停。
- 操作可传 `width` 在回执中附上画面。返回 `input_sent` 只确认发送了输入。应核对 `after`、截图、日志增量和原生提示。进入另一交互模式可能产生 `context_changed`。地面稳定行走时 `displacement_m` 表示相对同一地面的净位移，无法比较时留空。
- 数字、布尔值、字符串严格区分，嵌套步骤和旧工具也遵循相同规则。例如 `forward=1` 表示全速前进，传 `true` 会被拒绝。
- 写操作可指定 UUID 作为 `request_id`。同一次重试保留原工具、请求号和全部参数。仅当明确收到 `dispatched=false` 且已经排除离线、版本或档案问题时，才用原请求重试。遇到超时、`uncertain`、`unknown` 或验证失败，先查 `get_action` 与现场，避免重复执行。旧库中无法确定归属的请求返回 `legacy_request` 时停止重发。
- 回执按 Steam 账号和当前游戏档案隔离。游戏离线或还没有选定档案时无法查回执。历史摘要没有画面、音频、剧情文字或令牌。操作回执不保证游戏已经写入存档。
- 未指定请求号时，普通操作按请求内容去重。同一照片或录像改名 A→B→A 会写入三次，连续提交相同编辑只返回最近回执。录像截帧仍按完整参数去重。明确指定过的请求号始终表示原来那次操作。

### 工具

| 工具 | 用途 |
| --- | --- |
| `status` | 版本、工具数量、模组可达性和游戏阶段，不消耗通知。 |
| `observe` | 现场、令牌、装备、提示、对话、译文、仪表。传 `width=320..1440` 附同一帧 JPEG。暂歇时 `prompts_before_hold` 是先前的提示。 |
| `menu` | `screen="title"` 使用 `expedition.action` 和 `expedition.token`。仅空档可开始，已有进度只可继续，告知只允许已显示的 DLC 提示。`screen="pause"` 可暂停、恢复或冥想。 |
| `act` | 单步输入。步行用 `move`，驾驶用 `steer`，交互用 `interact` 和 `secondary`，信号镜用 `scope`。侦察兵用 `equip`、`launch`、`photo`、`burst`、`recall`。 |
| `look_at` | 步行、游泳、飞行或驾驶时按画面点或相对角度转向。看 `aim_error_deg` 和现场再交互。 |
| `dialogue` | `talk` 交谈，`advance` 翻页，`choose` 按编号选择。`read` 连读无选项页面，遇到任何选项即停。 |
| `sequence` | 三选一。`steps` 连续操作，`event` 等待指定事件，`listen_ms` 单独听 2 至 10 秒的游戏原声。 |
| `replay` | `source="recent"` 回看最近的游戏音画，`source="last"` 查看同一档案本次游戏最近一次死亡前后，可跨轮。 |
| `start_recording` | 用当前现场令牌开始录制游戏画面和声音。默认每秒 10 帧，最长 180 秒。 |
| `stop_recording` | 结束指定录像，后台合成 MP4，维持原暂停状态。 |
| `get_recording` | 获取当前档案的录像状态，支持的宿主会显示播放器。 |
| `read_recording` | 按编号分块取回已合成的 MP4，用于播放器或支持二进制的客户端。 |
| `get_ship_log` | 原生已揭晓的条目、传闻来源和探索标记。用 `next_offset` 翻页。读取不会标记为已读。 |
| `get_changes` | 传先前的 `cursor`，查看此后出现且仍显示的线索。进程内保留 64 个不同日志状态，过期、切档或重启后重读。 |
| `get_achievements` | `earned` 查询当前 Steam 已获成就。未取得的名称和说明不会导出。用 `history` 回看本次游戏当前档案中的触发记录。 |
| `resume_context` | 对话中断后查看当前现场、最近动作、最近一次接管或交还以及可用的照片和录像。 |
| `recent_actions` | 按新到旧查看请求号、动作参数、实际步骤、结果和接管事件。 |
| `list_memories` | 查看当前档案的临时照片、收藏和正式录像。可选缩略图。 |
| `get_memory` | 取回指定照片原图或录像信息。 |
| `save_memory` | 收藏已有画面或录像、写标题和备注，也可从正式录像中取一帧。 |
| `get_action` | 游戏在线时查询当前账号和档案的持久回执摘要，两个入口共用。 |

`available_actions` 给出当前模式下的常用动作提示，并非完整菜单。交互以画面和 `prompts` 为准，主菜单、暂停和对话各用自己的令牌。驾驶时可用 `lock` 锁定，`autopilot` 开始自动驾驶，`abort` 中止。

普通单次输入时长为 50 至 7000 毫秒。正向轴 `forward` 向前、`right` 向右、`up` 向上、`turn` 右转、`pitch` 抬头，范围均为 -1 至 1。步行微调约 150 至 400 毫秒，跳跃可蓄力约 350 毫秒后继续前进。瞄准文字后按住 `primary` 等待翻译。多页记录用 `tool_left` 和 `tool_right` 翻页，配合 `translation_page` 核对当前页。

用 `look_at` 时，画面坐标 `x, y` 左上为 (0,0)，右下为 (1,1)。也可以只传相对角度 `right_deg`（右转为正）和 / 或 `up_deg`（抬头为正）。飞行时转向跟随按下当刻的方向，不会追踪移动目标，也不会消除平移速度。查看 `aim_error_deg` 并重新观察，需要时再微调。

驾驶时 `target.meters` 表示与锁定目标的距离，不能当作距地高度。`closing_mps` 为正表示正在接近，零速不保证已经着陆。用 `ship.landed` 核对。自动驾驶不会自动避障。当 `can_match` 为真时可用 `act(action="match")`，驾驶席和失重步行都适用。匹配速度时不能同时传方向输入。游戏允许匹配速度的范围比手动锁定更广。只有锁定功能可用时才返回手动锁定目标。

出舱后可用 `jump` 蓄力、`boost` 配合 `up=1` 助推和 `move` 控制漂移。失重时用 `roll` 配合 `turn` 翻滚，松开后仍有惯性。注意检查燃料、助推余量、氧气和生命值。用 `interact` 按可见提示拾取、插入或移除物品。通过 `equipment.held_item` 和后续交互提示核对，物品名称沿用游戏的显示文字。

信号镜用 `tool_left` 或 `tool_right` 切换频率。飞船电脑用 `log_mode` 切换视图，在传闻视图用 `move` 平移，在地图视图用 `up/down/left/right` 选择，`interact` 查看，`mark` 切换标记。通过 `computer.marked` 和实际 HUD 核对。信号名称和标记距离只取游戏显示的文字。当前可见画面和已发现日志可能包含玩家已经遇到的剧情，连接器本身无法约束模型先前知道的内容。

成就来自游戏进程中的 Steam 只读接口，`unknown` 计入平台查询失败数。观察到游戏请求授予成就记作 `game_trigger`，只有确认从未获得变为已获得才记作 `observed_unlock`。同一游戏进程内，各入口共用通知记录，每批最多三条。首次读取建立基线。历史随游戏进程或档案变化而重置。

### 冥想直到下一个循环

1. 用最新现场令牌调用 `menu(screen="pause", action="pause", token=…)`。如果连接器已打开暂停菜单，直接用 `observe` 查看。
2. 查看 `after.can_meditate` 和 `after.pause_token`，或观察结果中的同名字段。只有本连接器打开的顶层菜单里，原生冥想按钮可见且可用时才返回真。游玩中返回假不代表尚未学会。玩家自行打开菜单、在菜单中按方向键或进入子菜单后，控制权交回玩家。此前的暂停令牌即使松开按键也会失效。
3. 决定结束本轮时，调用 `menu(screen="pause", action="meditate", token=上一步的暂停令牌)`。此操作会同时确认原生冥想提示。若只想继续当前循环，请用 `resume`。
4. `meditating` 表示冥想已经触发。转场期间可能短暂显示 `dead` 或 `loading`。新一轮重新 `observe`。若已回到 `Character` 模式且 `waking=false`，可以直接操作。只有 `waking=true` 才用新令牌执行 `act(action="wake")`。若菜单改变、玩家接管或回执不确定，重新观察并核对原请求，避免重复提交。

### 连续阅读、侦察与回看

- `dialogue(action="talk")` 发起交谈。出现 `dialogue.action=advance` 后，传当页 `dialogue.token` 给 `dialogue(action="read")`。`pages` 只包含实际翻过的页面，`speaker` 仅取画面上可见的姓名，未显示时为空。`choice` 时查看 `after.dialogue.options`，即使只有一个也要自己调用 `dialogue(action="choose", option=1)` 选择。`revealing` 时等文字显完，再观察。
- 连读每次最多 20 页、约 9.5 秒。`page_limit` 或 `time_limit` 时先检查 `after.dialogue`。自然结束后默认等角色能操作时暂歇，在 `after.held`、`after.equipment.oxygen_fraction` 核对。读字和等待选择期间游戏时间是否流动取决于原版设置和当前事件。手动接管时停止翻页和后续输入，再接手前先观察。
- `act(action="burst", burst={"launch":true,"interval_ms":350,"max_photos":8}, audio=true)` 在装备好发射器后发射并连拍。连拍的 `launch`、`interval_ms`、`max_photos`、`camera`、`stop_on` 都放在 `burst` 内。已发射时省略 `launch`。默认最多 4 秒，`duration_ms` 可调至 7000 毫秒。`interval_ms` 为 150 至 2000 毫秒，`width` 为 320 至 640 像素。`camera="reverse"` 使用原版反向镜头。默认附着后停止，`stop_on="duration"` 允许在附着后继续。`photos_taken` 统计实际拍照回调，`frame_ms` 对应成功回传的照片。`launch_failed`、`camera_unavailable` 和 `no_photos` 分别表示发射未成功、相机不可用和没有拍到照片。
- 信号镜慢转示例为 `look_at(right_deg=90, motion="smooth", duration_ms=6000, frames=5, audio=true)`。慢转时间为 500 至 7000 毫秒，可能另需短暂稳定。`turned_right_deg`、`turned_up_deg` 按前后视线测量。受惯性和俯仰限制影响，实际方向可能有偏差。
- `recent_ms` 为可回看的时长。`last_moments_available` 表示有死亡片段。`replay(source="last")` 默认返回 6 帧及最长 10 秒的声音，包含最多约 1 秒的死亡转场。`death_ms` 标出片段内的死亡时刻，`finalizing` 表示尚在收尾。回放不提供死因，不倒带，不改变暂停状态。
- 两种回放均接受 `seconds=1..10`、`frames=1..8`、`audio`、`end_offset_ms=0..9999`。例如 `replay(seconds=2, end_offset_ms=3000, frames=8)` 查看约 5 秒前至 3 秒前的片段。`frame_ms` 为相对本段起点的毫秒数。片段不足时截短，`no_replay` 表示该时间段没有缓存。超出传输预算会减少帧数并标记 `frames_trimmed`。
- 仅在连接器接手后的游戏过程中，以约每秒 4 帧、最宽 640 像素在游戏进程内滚动保留画面和声音。自动暂歇不会覆盖片段。手动接管、交还、打开菜单会停止采集并清掉近期片段。死亡片段最多保留一份，返回主菜单、切档或退出游戏时清空。回执库仅存摘要，不存台词、照片或声音。

### 在新对话中接着玩

进入游戏后调用 `resume_context(limit=10)`。先看 `live`，确认现在的位置、装备、暂停和控制状态，再对照 `events`。只用现场新令牌，不重发上一轮动作。真人接管后先确认用户希望继续。历史只记录接管事件，不跟踪接管后的个人操作。

- `recent_actions` 默认返回 20 条，单页最多 30 条。用 `before=next_before` 向前翻，传 `session` 可只看某次游玩。记录保留最近 2,000 项，包含执行过的步骤和停止读数，不存台词、图像、音频和操作令牌。存储异常时注意 `storage_warning`。
- 动作附图、`observe(width=720)`、侦察兵单拍和连拍的 `media_ids` 与返回图像顺序相同。历史中的 `available_ids` 标出当前仍能取回的图。临时照片在游戏内存中至多 64 张，编码后合计上限 24 MiB，超过任一上限淘汰最早的照片。返回标题、换档或退出前先收藏。
- `list_memories(kind="temporary", thumbnails=true)` 列出临时照片，缩略图按 `thumbnail_ids` 排列。`get_memory(memory_id=…)` 查看原图。`save_memory(memory_id=…, title="…", note="…")` 收藏，`kind="saved"` 可找回。对已合成的正式录像传 `frame_ms` 可单独留下一张照片。十秒回放和死亡片段不入相册，不能事后补录。
- 记录与收藏位于 `.runtime/voyages/<scope>/`。范围由本机桥接密钥、Steam 账号和游戏档案名共同确定。初始菜单或无法识别账号、档案时返回 `profile_unavailable`。换号后使用启动器进入相应存档。换密钥或改档案名会影响旧记录的查找，同一账号重建同名档案会沿用这些记录。此隔离不限制同一 Windows 用户直接访问本地文件。

### 录制一段旅程

1. 先 `observe`，用当前令牌调用 `start_recording`，记住 `recording_id`。默认 `width=960` 并保持游戏窗口比例，可选 320 至 960 像素。`fps` 可选 5、10 或 15，`seconds` 可设 1 至 180 秒。启动不会解除暂歇，第一步游玩用 `after.token`。
2. 正常操作即可。暂歇期间不计时，保持游戏运行的等待则会录进去。只采集游戏画面与游戏内混音，不采集桌面或麦克风。想留下真实的脚步声，收起工具后用移动或等待保留周围声音。手动接管、交还控制、打开菜单、窗口尺寸变化或达到上限会结束录制。死亡时尽可能保留随后约一秒。
3. 调用 `stop_recording(recording_id=…)`，等 `get_recording` 从 `encoding` 变成 `ready`。省略 ID 查询最近一段。`duration_ms` 是成片时长，`audio_ms` 是实际收到的混音时长上限，`repeated_frames` 是补帧数。`empty` 表示没录到实际画面。合成前保持游戏运行。
4. 支持应用界面的宿主可点“取回并播放”，校验通过后可保存。其他客户端可按 `part=0` 到 `parts-1` 逐块调用 `read_recording`，逐块解码 `resource.blob` 后按顺序拼接，核对 `size_bytes` 和 `sha256`。每块最多 384 KiB，不要把编码内容写进聊天。
5. 0.13.0 起，成片可在重启后进入同一账号和档案，通过 `list_memories(kind="recording")` 找回。旧版成片保留在原目录，因缺少归属信息不自动导入。新版成片在 `.runtime/recordings/<scope>/<recording_id>/recording.mp4`，保存在当前 Windows 用户的私有运行目录，切换 Steam 账号不会删除或加密这份文件。请按需自行留存。录制前至少保留 768 MiB 可用空间，临时图像数据上限为 384 MiB。异常退出可能留下未合成的素材。

### 连续操作与感知

一次 `sequence` 只能选一种模式。下列示例省略当前现场的 `token`。

- `event="landed"` 等待着陆，`timeout_ms` 默认 6000，最多 7000。看 `event_reached` 或 `timeout`。`blocked` 需要主动移动，仅用于 `steps`。
- `listen_ms=3000` 单独听游戏，不附图。边走边听时用 `steps` 加 `audio=true`。
- `steps` 可含 1 至 8 步，合计至多 6000 毫秒。`move`、`jump`、`boost`、`roll`、`steer`、`match`、`wait` 需要 `duration_ms`，每步至少 50 毫秒。步行模式还可使用 `scope`、`unequip`、`flashlight`，默认各 350 毫秒。`scope` 在序列里要求空手。`unequip` 要求 `expect_tool` 为 `signalscope` 或 `probe`，对应现场的 `SignalScope`、`Probe`。装备不符或切换未完成会停止。对话、离座、菜单和冥想不能加入序列。

拿着信号镜走一段，收起后继续走。一次请求包含全程录音和按时间排列的画面。遇到玩家接管时丢弃本次采集。

```json
{
  "steps": [
    {"action": "move", "forward": 0.6, "duration_ms": 2000},
    {"action": "unequip", "expect_tool": "signalscope"},
    {"action": "move", "forward": 0.6, "duration_ms": 3000}
  ],
  "audio": true,
  "frames": 5,
  "track_signals": true
}
```

`sequence` 在外层接受 `stop_when`，例如 `{"distance_traveled_m":2,"down_speed_gte":3}`。与 `stop_on` 合用时，任一条件先满足就释放输入，查看 `stopped_on` 与 `limits`。游戏逐帧采样，松开后可能仍有惯性，无法保证精确停在指定点。起步前已经满足时用时为零。

- `distance_traveled_m` 累加人物相对脚下物体的实际路程，跨步骤累计，折返也计入。移动参照改变或消失时停止。
- `down_speed_gte` 和 `lateral_speed_lte` 分别表示沿重力方向的下落速度下限和横向速度上限，单位为米每秒。驾驶时需已有地表仪表读数。
- `target_distance_lte` 读取手动锁定目标的可见 HUD 距离，包括屏幕边缘指示。按屏显精度换算到米，不提供隐藏位置或自动导航。丢失锁定、目标变化或读数不可见时返回 `target_hud_unavailable`。

`sequence` 的 `steps` 可写成下例。把当前现场令牌传给外层请求，整个序列共用一个请求号。每步保留实际状态、用时和可用的地面位移。切换场景、手动接管、切换模式、动作不可用或达到停止条件时，剩余步骤不执行。需要交互或查看新界面时，下一次请求再决定。

```json
[
  {"action":"move","forward":1,"duration_ms":650},
  {"action":"jump","forward":1,"duration_ms":410},
  {"action":"move","forward":1,"duration_ms":1580}
]
```

- `sequence.stop_on` 和 `sequence.event` 都可选用 `prompt`、`dialogue`、`grounded`、`landed`、`braking`、`arrived`、`matched`、`translated`。序列从地面起步时，先离地再检测返回。`landed` 要求着陆架连续接地 0.4 秒，`ship.landed` 仍是原版即时读数。`prompt` 检测新的中心提示。
- `sequence.stop_on` 支持单项或 1 至 8 个不重复条件组成的数组，例如 `["airborne","blocked","damaged","gravity_changed"]`。`sequence.event` 只接受一项。人物条件支持步行和信号镜放大（`ScopeZoom`）。缺少必要的监测数据时会以 `unavailable` 停下，具体原因见 `stopped_on`。意外离地约 90 毫秒触发 `airborne`，主动跳跃、喷气起步会标明 `intentional`，不触发该中断。持续推行约 450 毫秒而相对地面移动不足 0.12 米触发 `blocked`。生命值下降触发 `damaged`。短时间内重力加速度方向变化至少 30° 触发 `gravity_changed`。这些条件只观察已经发生的事件，无法预判前方地形。
- `body_motion` 显示相对脚下物体的三轴速度、加速度场方向和强度。离地后短时使用最后接触面，标为 `last_ground`，超过 8 秒、失去参照或进入零重力时速度留空。`movement.events` 按时间记录离地、落地、受伤、受阻与重力变化，最多 24 条。`peak_down_mps` 是可测的最大下行速度，`last_landing_down_mps` 是最近落地前采到的下行速度。
- `look_at` 的 `turn` 将请求角度、实际转角和误差与米制位移分开。普通视角触及俯仰限制时标明 `pitch_limited`，在高仰角下也检查实际左右转角。装备信号镜后，可给 `look_at`、`sequence` 或 `act` 加 `track_signals=true`。`signal_track` 按时间记录相对角度与当时屏幕显示的原文，未知信号不揭名。持续不变的标签约每 250 毫秒记一次，只有数字变化时最多每 100 毫秒一次，最多 128 条。截断时 `signals_truncated=true`。
- 降落视角下 `act(action="leave_seat")` 先回前视，等待镜头稳定且完成渲染后再解除安全带。`cockpit_ready_ms` 给出等待时间。切回前视的过程中玩家接管或飞行状态变化会中止后续按键。只想回前视可用 `act(action="landing_camera")` 或 `act(action="cancel")`。
- `sequence(event=…)` 等待 `matched` 时按住匹配，等待 `translated` 时仅在已装备翻译器的情况下按住主操作，等当前可见译文变化。匹配成功即结束本次输入，恢复时间后仍受重力影响。其余事件只推进时间。`stopped_on` 给出实际触发条件。
- 降落相机、星图和驾驶席转场完成后返回 `transition_complete`。遇到 `transition_timeout` 先重新观察，此次回执不附未稳定画面。
- 高度计工作时，`ship.instruments.clearance_m` 给出离地高度估计。手动锁定当地天体时才给出相对旋转地表的 `climb_mps`（上升为正）与 `lateral_mps`（横移速率）。无读数时保留空值。结合着陆架和画面判断。
- `sequence` 的 `steps` 和 `event` 模式默认附一张图。用 `frames=3`、`4` 或 `5` 按时间顺序返回宽度不超过 640 的小图，`frame_ms` 是实际采样时刻。提前停止可能少于设定帧数。只需文字时设 `width=null` 并保持默认帧数。
- `look_at`、`act`（除立即暂歇和释放）、`dialogue`、`sequence(event=…)` 和总输入至少 2 秒的 `sequence(steps=…)` 可加 `audio=true` 同步收音。`sequence(listen_ms=3000)` 可以单独听游戏，使用信号镜时先装备并对准方向。音频为 16 kHz 双声道 16 位 PCM，`audio_ms` 给出实际长度，`audio_status` 标记静音、不可用或中断。只取当前 Unity 监听器输出，无麦克风、桌面录音或资源读取，普通动作和短回放不单独保存音频。宿主需要支持 MCP 音频内容。
- 长时间离开时用 `menu(screen="pause", action="pause")`，核对 `after.pause_token`。玩家自行打开菜单或进入子菜单后由玩家恢复。原生暂停不提供存档功能。普通 `hold` 至多五分钟，想直接交还控制用 `release`。

### 升级到 0.16.0

先关游戏和托管服务，按安装步骤更新依赖与模组，重开服务并重新连接客户端的 stdio 会话。核对 `status` 的 `server_version`、`bridge_version` 均为 `0.16.0`。仅刷新工具列表可能仍会使用原进程。旧回执没有账号和档案标记，保留在原库中，不自动归入当前档案。

工具列表从 29 项合并到 21 项。刷新工具后优先使用上面的入口。缓存旧工具名的客户端仍可调用原入口，重试时保持原工具、参数和请求号不变。旧的 `explore`、`pilot` 和单步操作共用方向校验，`match`、`lock`、`scope`、`flashlight` 等独立按键不接受方向输入。单独的侦察兵操作默认 650 毫秒，驾驶专用操作默认 500 毫秒，其他普通操作默认 250 毫秒。需要精确控制时显式给出 `duration_ms`。

## 验证和致谢

安装后可在项目根目录运行以下测试。播放器测试需要 Node.js。

```powershell
.\.runtime\venv\Scripts\python.exe -B -X utf8 -m unittest discover -s tests -v
node --test tests/player.test.mjs
```

本项目由社区独立开发。游戏、图标、程序集和第三方依赖由各自权利人保留相应权利，仓库不包含游戏发行文件。参考项目和第三方组件见 [NOTICE.md](NOTICE.md)。
