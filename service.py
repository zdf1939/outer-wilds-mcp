"""Launch and verify the local service, dedicated tunnel and optional Steam game."""

import argparse
import getpass
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import time
import urllib.request

import psutil

from endpoint import KEY_FILE, PRIVATE, URL, local_key
import tunnel

BASE = PRIVATE.parent
VERSION = json.loads((BASE / "mod/manifest.json").read_text(encoding="utf-8"))["version"]
TOOLS = {"status", "observe", "view_screen", "get_action", "get_ship_log", "get_changes",
         "get_achievements", "replay_recent", "get_last_moments", "get_recording", "read_recording", "recent_actions", "resume_context", "get_memory", "list_memories", "start_expedition", "dialogue", "look_at", "explore", "pilot", "scout",
         "sequence", "advance_until", "pause_game", "listen", "dialogue_until_choice", "start_recording", "stop_recording", "save_memory"}


def request(method, params):
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": method, "params": params}).encode()
    req = urllib.request.Request(URL, data=body, headers={
        "Content-Type": "application/json", "Accept": "application/json, text/event-stream",
        "Authorization": "Bearer " + local_key(),
    })
    with tunnel.LOCAL.open(req, timeout=4) as response:
        return json.load(response)["result"]


def server_ready():
    try:
        if not tunnel.process_for("server"):
            return False
        tools = request("tools/list", {})["tools"]
        return len(tools) == len(TOOLS) and {t["name"] for t in tools} == TOOLS
    except (OSError, ValueError, KeyError, TypeError):
        return False


def waiting_for_profile(info):
    if info.get("game_scene") != "loading" or info.get("bridge_version") != VERSION:
        return False
    saves = Path.home() / "AppData/LocalLow/Mobius Digital/Outer Wilds/SteamSaves"
    if not saves.is_dir() or any(saves.glob("*.owprofile")):
        return False
    observation = request("tools/call", {"name": "observe", "arguments": {}})["structuredContent"]
    return observation.get("status") == "title" and observation.get("expedition") is None


def game_status():
    try:
        if tunnel.process_for("server"):
            info = request("tools/call", {"name": "status", "arguments": {}})["structuredContent"]
            if waiting_for_profile(info):
                info = dict(info, game_scene="profile_setup", game_ready=False)
        else:
            import asyncio
            from server import status
            info = asyncio.run(status())
        return {k: info[k] for k in ("server_version", "game_ready", "game_scene", "bridge_status",
                                      "bridge_version", "tool_count")}
    except (OSError, ValueError, KeyError, TypeError):
        return {"game_ready": False, "bridge_status": "unavailable"}


def local_tunnel_ready():
    client = tunnel.process_for("tunnel")
    if not client or not tunnel.ready():
        return False
    sample = tunnel.guard.snapshot(client.create_time(), tunnel.HEALTH, tunnel.LOCAL)
    return bool(sample and sample.age is not None and not sample.reason)


def inspect():
    process = tunnel.process_for("server")
    client = tunnel.process_for("tunnel")
    sample = tunnel.guard.snapshot(client.create_time(), tunnel.HEALTH, tunnel.LOCAL) if client else None
    return {
        "server_ready": server_ready(),
        "server_running": bool(process),
        "started_ms": int(process.create_time() * 1000) if process else None,
        "tunnel_configured": tunnel.IDENTITY.is_file(),
        "supervisor_running": bool(tunnel.process_for("watch")),
        "tunnel_ready": bool(client and tunnel.ready() and sample and sample.age is not None and not sample.reason),
        "tunnel_poll_age_seconds": sample.age if sample else None,
        "tunnel_warning": sample.reason if sample else ("health_unknown" if client else None),
        **game_status(),
    }


def wait_for(name, test, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if not tunnel.process_for(name):
            raise RuntimeError(f"{name} exited before readiness.")
        if test():
            return
        time.sleep(0.35)
    raise RuntimeError(f"{name} has not reported ready. Use service.py status.")


def start():
    if not KEY_FILE.exists():
        with KEY_FILE.open("x", encoding="ascii") as f:
            f.write(secrets.token_hex(32))
    local_key()
    if not tunnel.process_for("server"):
        tunnel.spawn("server", [sys.executable, tunnel.SERVER, "--http"], tunnel.environment())
    wait_for("server", server_ready, 20)
    if not tunnel.IDENTITY.exists():
        return
    if not tunnel.process_for("watch"):
        tunnel.verified_client()
        tunnel.identity(tunnel.IDENTITY.read_text(encoding="ascii").strip())
        env = tunnel.environment()
        env["CONTROL_PLANE_API_KEY"] = tunnel.api_key()
        if "HTTPS_PROXY" in os.environ:
            env["HTTPS_PROXY"] = os.environ["HTTPS_PROXY"]
        tunnel.STOP.unlink(missing_ok=True)
        tunnel.spawn("watch", [sys.executable, tunnel.SERVICE, "watch"], env)
    wait_for("watch", local_tunnel_ready, 60)


def stop():
    tunnel.atomic(tunnel.STOP, "stop")
    watcher = tunnel.process_for("watch")
    if watcher:
        try:
            watcher.wait(8)
        except psutil.TimeoutExpired:
            tunnel.terminate("watch")
    tunnel.terminate("tunnel")
    tunnel.terminate("server")


def configure(value):
    validated = tunnel.identity(value.strip())
    if tunnel.IDENTITY.exists():
        if tunnel.IDENTITY.read_text(encoding="ascii").strip() != validated:
            raise ValueError("Different Tunnel already configured.")
        return
    with tunnel.IDENTITY.open("x", encoding="ascii") as f:
        f.write(validated)


def play():
    expected = PRIVATE / "game" / "OuterWilds.exe"
    running = [p.info for p in psutil.process_iter(["name", "exe"])
               if (p.info["name"] or "").lower() == "outerwilds.exe"]
    if any(Path(p["exe"] or "") != expected for p in running):
        raise RuntimeError("A different Outer Wilds installation is open. It has been left running.")
    if not running:
        shell = Path(os.environ["SYSTEMROOT"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
        proc = subprocess.run([str(shell), "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(BASE / "play.ps1")],
                              cwd=BASE, env=tunnel.environment(), creationflags=subprocess.CREATE_NO_WINDOW)
        if proc.returncode:
            raise RuntimeError("Game launch failed. Check Steam and installation.")
    deadline = time.monotonic() + 100
    while time.monotonic() < deadline:
        current = game_status()
        if current.get("server_version") not in (None, VERSION):
            raise RuntimeError("MCP server version changed. Run service.py stop and start again.")
        if current.get("bridge_version") not in (None, VERSION):
            raise RuntimeError("Game mod version changed. Close the game and run install.ps1 -BuildOnly.")
        if ((current["game_ready"] or current.get("game_scene") == "profile_setup")
                and current["bridge_version"] == VERSION and current["server_version"] == VERSION):
            if current.get("game_scene") == "profile_setup":
                print("首次登录，请在游戏内创建档案。启动器不会代为建档。")
            return
        time.sleep(1)
    raise RuntimeError("No matching bridge reached the title, game or credits. Check service.py status.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["start", "play", "stop", "reconnect", "status", "watch", "configure"])
    action = parser.parse_args().action
    if action == "watch":
        tunnel.supervise()
        return
    if action == "status":
        print(json.dumps(inspect()))
        return
    with tunnel.exclusive(PRIVATE / "service.lock"):
        if action == "configure":
            configure(getpass.getpass("Dedicated Tunnel ID: "))
            print("Dedicated Tunnel configured.")
            return
        if action == "stop":
            stop()
        elif action == "reconnect":
            if not (server_ready() and tunnel.process_for("watch") and not tunnel.STOP.exists()):
                raise RuntimeError("Start the local service and supervisor first.")
            tunnel.terminate("tunnel")
            wait_for("watch", local_tunnel_ready, 60)
        else:
            start()
            if action == "play":
                play()
        state = inspect()
        print(json.dumps(state))
        if action in {"start", "play"} and (not state["server_ready"] or
                state.get("server_version") != VERSION or
                state["tunnel_configured"] and not (state["supervisor_running"] and state["tunnel_ready"]) or
                action == "play" and not state["game_ready"] and state.get("game_scene") != "profile_setup"):
            raise RuntimeError("Readiness check failed. Stop and restart this service after an update.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, psutil.Error) as exc:
        sys.exit("Service configuration or process check failed: " + type(exc).__name__)
    except RuntimeError as exc:
        sys.exit(str(exc))
