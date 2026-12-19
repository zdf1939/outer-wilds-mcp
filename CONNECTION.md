# Connections and troubleshooting

[English quick start](README.md) · [中文安装与工具说明](README.zh-CN.md)

## Local first

The default Python entry point speaks MCP over stdio. It can discover tools while the game is closed. Use the launcher to start the modded game. It also starts a separate HTTP listener on `127.0.0.1:18721`. The game bridge uses `127.0.0.1:18720`. Do not forward these ports. Keep the runtime directory private, including backups and logs.

The stdio child belongs to your MCP client. The commands below operate on this installation's managed HTTP service and, if configured, its dedicated tunnel. In PowerShell at the project root, after installation:

```powershell
$python = '.\.runtime\venv\Scripts\python.exe'
& $python service.py status
& $python service.py start
& $python service.py play
```

Use `service.py stop` to stop managed processes. This leaves the game open. After a source update, stop the managed service, exit the game and run the installer again before restarting. If the game and dependencies are unchanged, use `pwsh -NoProfile -File .\install.ps1 -BuildOnly` for C# changes.

## Optional remote access

Only configure remote access if you intend to allow a remote client to see and control your game, including access to saved captures. Follow the [Secure MCP Tunnel guide](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels) in your own workspace. Create a dedicated tunnel and restrict access to the intended users. The local server authenticates the tunnel client. It does not separate remote users into different players.

1. Provide your own `CONTROL_PLANE_API_KEY` to the launcher via a protected environment. Do not put secrets in the repository, command arguments, chat or app descriptions.
2. In a local PowerShell session, run the commands below. Enter your dedicated tunnel ID at the hidden prompt. The client download is pinned and verified by [tunnel.py](tunnel.py).
3. Select that tunnel in the remote MCP host and refresh its tools. Verify by calling `status` **from the remote host**. The tunnel client adds the local authentication header for discovery and calls. A local readiness check cannot verify delivery to the remote host.

```powershell
$python = '.\.runtime\venv\Scripts\python.exe'
& $python service.py configure
& $python service.py start
& $python service.py status
```

## What the status means

| Signal | Next check |
| --- | --- |
| Versions differ | Restart the managed service and reconnect any long-running stdio clients. Check that the game has loaded the rebuilt mod. |
| `server_ready=false` | Verify the managed HTTP process, version and 21-tool discovery. Check for a conflicting installation. |
| `tunnel_configured=false` | Expected for a local-only setup. |
| `tunnel_ready=false` | Check `tunnel_warning` and `tunnel_poll_age_seconds`. Confirm that the proxy and credentials are available to the launcher. |
| `bridge_status=offline` | Launch the modded game. Check the install path and version if it is already running. |
| `game_ready=false` during setup | Complete profile selection and wait for loading. Resolve any Steam Cloud conflict before retrying. |
| Remote host lists an older tool set | Refresh the tools for that connection and test from a new session. |

After a local HTTPS proxy restart or a prolonged gap in successful control-plane polls, the watchdog waits for three consistent samples eight seconds apart with no active, queued or pending deliveries. It restarts only the tunnel client and observes a three-minute cooldown. Lack of player actions alone does not trigger recovery. If the control plane still reports healthy polls but remote calls fail, wait for actions to finish and run `& $python service.py reconnect`. Then check `status` remotely again.

## 中文速查

本机使用 stdio 无须配置隧道。远程游玩会向受信任的客户端提供游戏画面、操作和收藏访问权。请在自己的工作区创建专用隧道，限制访问范围，使用自己的凭据。不要共享 `.runtime`、密钥、隧道标识或认证头。

按上面的命令先配置再启动。`server_ready` 表示本机 HTTP 工具发现正常，`tunnel_ready` 表示客户端本地检查正常，`game_ready` 表示模组版本和游戏阶段符合要求。最终以远程客户端实际调用 `status` 为准。远程请求持续失败时，等操作结束后用 `service.py reconnect` 单独重连隧道。
