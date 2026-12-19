# Outer Wilds MCP

[简体中文](README.zh-CN.md) · [MIT](LICENSE) · Windows · Steam · v0.16.0

Explore **Outer Wilds** with an MCP client. An agent can look through the player's camera, listen to the game, work the signalscope, pilot the ship and take photos with the Little Scout. It can use the entries you have uncovered in the ship log to decide where to look next.

Try a first session with a narrow request.

> Look at the current scene and read the ship log. Tell me what question you would like to investigate next. Wait for me before moving or advancing dialogue.

**This plays your real save.** Walking, starting an expedition, advancing time and talking to characters can change progress and unlock achievements. The installer makes a separate copy of the game files. Steam saves and achievements still belong to the active account. Back up your saves before using mods and supervise the first session.

## Install on Windows

1. Install the Steam edition of Outer Wilds, launch it once, quit and let Steam Cloud finish. Use an unmodified game installation. Allow space for another copy of the game plus recordings.
2. Install PowerShell 7.4+ and Python 3.11+ with `python` on PATH. Download the [source ZIP](https://github.com/zdf1939/outer-wilds-mcp/archive/refs/tags/v0.16.0.zip) or clone the repository into a writable local folder.
3. Review [install.ps1](install.ps1). From the extracted folder, with the game closed, run the installer. It downloads and verifies OWML 2.16.3, creates a virtual environment, copies the game into `.runtime/game` and compiles the C# bridge against your local assemblies.

```powershell
pwsh -NoProfile -File .\install.ps1
```

If auto-detection fails, append `-GameDir 'D:\SteamLibrary\steamapps\common\Outer Wilds'`, substituting your actual installation path. Rerun the full installer after a game update. Keep the existing `.runtime` folder and its local keys when updating this connector.

## Connect a local client

Sign in to Steam and run [start-outer-wilds-mcp.cmd](start-outer-wilds-mcp.cmd). Complete any first-run prompts in the game. The launcher checks the current Steam profile, starts authenticated loopback HTTP and launches the modded copy. You can use stdio without creating a tunnel or providing any remote service credentials.

For Codex, run this from the repository root in PowerShell.

```powershell
codex mcp add outer-wilds -- "$PWD\.runtime\venv\Scripts\python.exe" "$PWD\server.py"
```

For other clients, substitute your absolute installation path in both places.

```json
{
  "mcpServers": {
    "outer-wilds": {
      "command": "C:\\Games\\outer-wilds-mcp\\.runtime\\venv\\Scripts\\python.exe",
      "args": ["C:\\Games\\outer-wilds-mcp\\server.py"]
    }
  }
}
```

Restart or refresh the client. Call `status` and check for `server_version="0.16.0"`, `tool_count=21` and `game_ready=true` at the title screen or in play. If the game is closed, tool discovery still works and the bridge reports `offline`. Use [stop-outer-wilds-mcp.cmd](stop-outer-wilds-mcp.cmd) to stop the managed server and tunnel. Close the game yourself.

## Take a turn

| Goal | Tools |
| --- | --- |
| Check the game and view the scene | `status`, `observe` |
| Start an expedition, pause, resume or meditate | `menu` |
| Walk, fly, take scout photos or aim | `act`, `look_at` |
| Talk or read up to the next choice | `dialogue` |
| Combine steps, wait for an event or listen | `sequence` |
| Read discoveries and earned achievements | `get_ship_log`, `get_changes`, `get_achievements` |
| Recover context and check receipts | `resume_context`, `recent_actions`, `get_action` |
| Review recent or last moments | `replay` |
| Record and retrieve an MP4 | `start_recording`, `stop_recording`, `get_recording`, `read_recording` |
| Keep a photo or a frame from a recording | `list_memories`, `save_memory`, `get_memory` |

- Start with `observe`. Add `width=720` for an image. When the game cannot be photographed, `view_status=no_game_view` leaves the scene and its tokens at the top level.
- Use the current token from `expedition` at the title screen, `dialogue` during conversations or the latest action token during play. For example, use `act(action="move", forward=0.5, duration_ms=250, token=…)` for a small step. Pass actual JSON numbers and booleans. Check `after` before the next action.
- A sequence can run up to eight steps over six seconds. Include `stop_when={"distance_traveled_m":2,"down_speed_gte":3}` to stop on either threshold. Use `stop_on=["airborne","blocked"]` while walking. This also works in signalscope zoom. Inertia still applies. For a single event or listening session, pass `event="landed"` or `listen_ms=3000` and omit `steps`.
- Most actions try to hold the game for up to five minutes. Check `held`. Move or look manually to take control, or call `act` with `action="release"` and a fresh token. For longer breaks use `menu(screen="pause", action="pause", token=…)`. Manual menu input revokes the pause token. Use `resume` to continue the loop. **Meditation ends the current loop and confirms the game's prompt.** Only use `meditate` with a fresh `pause_token` after checking `can_meditate` and deciding to end the loop.
- In a new chat, call `resume_context`. Save photos before changing profiles or leaving the game. Start recording **before** a moment you want to keep. Short rolling replays cannot be turned into permanent recordings.

## Upgrading to 0.16.0

Close the game and stop the managed service. Run the installer again to update dependencies and the mod, then restart the service and reconnect your stdio client. Check both version fields in `status`. Clients now discover 21 tools. The server still accepts the previous names for older clients.

Receipts are shared by HTTP and stdio within the active Steam account and game profile. To check a lost reply, connect to the same profile and call `get_action` with the original UUID. Preserve the original request and parameters on retries. Unknown outcomes remain reserved. Unattributed receipts from older versions are kept private. A `legacy_request` should be checked against the game before taking further action. Repeated album edits can restore an earlier title or note. Use a fresh request ID for a new edit or omit it.

## Saves and privacy

Always exit the game and wait for Steam Cloud before switching accounts. Use the launcher on each switch. The [profile check](ow_profiles.py) can move local backups, temporary files and settings into `Outer Wilds MCP Profiles` next to the save directory. Keep that folder, including `unassigned`. Starting directly from Steam or OWML bypasses this check. Stop and resolve any Steam Cloud conflict before continuing.

The bridge and HTTP service bind to loopback ports 18720 and 18721. Run only one installation at a time. Keep `.runtime` private. It contains credentials, your game copy, local history, photos and recordings. Album access depends on the bridge key, Steam account and profile name. Anyone with file access under the same Windows account may still read local media. A connected client can receive game content and control play. Only connect trusted clients. Images, audio and the video player need compatible client support.

[Optional remote setup and troubleshooting](CONNECTION.md) · [Detailed tool guide in Chinese](README.zh-CN.md) · [Credits and third-party components](NOTICE.md)

## Tests

After installation, run these from the repository root. Player tests also require Node.js.

```powershell
.\.runtime\venv\Scripts\python.exe -B -X utf8 -m unittest discover -s tests -v
node --test tests/player.test.mjs
```
