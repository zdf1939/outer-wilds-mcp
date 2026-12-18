"""Dedicated, checksum-pinned Secure MCP Tunnel and loopback-only probes."""

from contextlib import contextmanager
import hashlib
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import urllib.request
import zipfile

import msvcrt
import psutil
import guard
import winreg

from endpoint import PRIVATE, URL, local_key

BASE = PRIVATE.parent
EXE = PRIVATE / "tunnel-client.exe"
IDENTITY = PRIVATE / "tunnel-identity"
HEALTH = PRIVATE / "health.url"
STOP = PRIVATE / "tunnel.stop"
ASSET = "tunnel-client-v0.0.23-windows-amd64.zip"
SHA = "9a6916c05318ec1eca4caeb2b1706e6f888560476633784aa93b887519bc5e36"
EXE_SHA = "c1a06b0ee0f6f5c50eef66069d97a1936188420717f20f9461e39d5f127932a4"
SERVER = str(BASE / "server.py")
SERVICE = str(BASE / "service.py")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


LOCAL = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())


@contextmanager
def exclusive(file, wait=True):
    with file.open("a+b") as lock:
        if not lock.tell():
            lock.write(b"0")
            lock.flush()
        lock.seek(0)
        msvcrt.locking(lock.fileno(), msvcrt.LK_LOCK if wait else msvcrt.LK_NBLCK, 1)
        try:
            yield
        finally:
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)


def atomic(path, text):
    temp = path.with_suffix(f".{os.getpid()}.new")
    temp.write_text(text, encoding="ascii")
    temp.replace(path)


def verified_client():
    if not EXE.exists():
        url = f"https://github.com/openai/tunnel-client/releases/download/v0.0.23/{ASSET}"
        with urllib.request.urlopen(url, timeout=90) as response:
            data = response.read(40_000_001)
        if hashlib.sha256(data).hexdigest() != SHA:
            raise ValueError("Tunnel archive check failed.")
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            item, = [p for p in archive.namelist() if Path(p).name == EXE.name]
            blob = archive.read(item)
        if hashlib.sha256(blob).hexdigest() != EXE_SHA:
            raise ValueError("Tunnel executable check failed.")
        temp = EXE.with_suffix(".download")
        temp.write_bytes(blob)
        temp.rename(EXE)
    if EXE.is_symlink() or hashlib.sha256(EXE.read_bytes()).hexdigest() != EXE_SHA:
        raise ValueError("Unexpected Tunnel executable.")


def identity(value):
    if not re.fullmatch(r"tunnel_[A-Za-z0-9]{32}", value):
        raise ValueError("Invalid Tunnel identifier.")
    return value


def api_key():
    key = os.environ.get("CONTROL_PLANE_API_KEY")
    if not key:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, "Environment") as registry:
            key = winreg.QueryValueEx(registry, "CONTROL_PLANE_API_KEY")[0]
    if not key or not key.strip():
        raise ValueError("Missing control-plane credential.")
    return key.strip()


def environment():
    # Pass neither unrelated service credentials nor inherited Tunnel settings.
    allowed = {"SYSTEMROOT", "WINDIR", "PATH", "PATHEXT", "TEMP", "TMP", "USERPROFILE", "APPDATA",
               "LOCALAPPDATA", "PROGRAMDATA", "PROGRAMFILES", "COMSPEC", "SYSTEMDRIVE", "SSL_CERT_FILE",
               "PROCESSOR_ARCHITECTURE", "HOMEDRIVE", "HOMEPATH", "USERNAME", "PROGRAMFILES(X86)"}
    return {k: v for k, v in os.environ.items() if k.upper() in allowed}


def tunnel_command():
    env = environment()
    env["CONTROL_PLANE_TUNNEL_ID"] = identity(IDENTITY.read_text(encoding="ascii").strip())
    env["CONTROL_PLANE_API_KEY"] = api_key()
    env["OUTER_WILDS_AUTH"] = "Bearer " + local_key()
    header = "Authorization:env:OUTER_WILDS_AUTH"
    args = [str(EXE), "run", "--mcp.server-url", URL, "--mcp.extra-headers", header,
            "--mcp.discovery-extra-headers", header, "--health.listen-addr", "127.0.0.1:0",
            "--health.url-file", str(HEALTH), "--log.format", "json", "--log.level", "warn"]
    proxy = urllib.request.getproxies().get("https")
    if proxy:
        env["OUTER_WILDS_PROXY"] = proxy
        args += ["--control-plane.http-proxy", "env:OUTER_WILDS_PROXY"]
    return args, env


def matches(name, proc, created, child=False):
    """Never adopt or stop a process solely because the PID is in a file."""
    if proc.create_time() != created or not proc.is_running():
        return False
    args = proc.cmdline()
    if name == "tunnel":
        return Path(proc.exe()) == EXE and args[1:4] == ["run", "--mcp.server-url", URL] and \
            any(args[i:i+2] == ["--health.url-file", str(HEALTH)] for i in range(len(args)))
    executable = Path(sys._base_executable if child else sys.executable)
    suffix = [SERVER, "--http"] if name == "server" else [SERVICE, "watch"]
    return Path(proc.exe()) == executable and args[1:] == suffix


def process_for(name):
    try:
        info = json.loads((PRIVATE / f"{name}.json").read_text(encoding="ascii"))
        p = psutil.Process(info["pid"])
        if matches(name, p, info["created"]):
            return p
    except (FileNotFoundError, psutil.NoSuchProcess):
        pass
    return None


def spawn(name, args, env):
    proc = subprocess.Popen(args, cwd=BASE, env=env, stdin=subprocess.DEVNULL,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            creationflags=subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP)
    try:
        created = psutil.Process(proc.pid).create_time()
        atomic(PRIVATE / f"{name}.json", json.dumps({"pid": proc.pid, "created": created}))
        return proc
    except Exception:
        if proc.poll() is None:
            proc.terminate()
        raise


def terminate(name):
    p = process_for(name)
    if not p:
        return
    try:
        if name != "tunnel":
            # Windows venv launchers retain a child running the base interpreter.
            for child in p.children():
                if matches(name, child, child.create_time(), child=True) and child.ppid() == p.pid:
                    child.terminate()
                    child.wait(6)
        if p.is_running():
            p.terminate()
            p.wait(6)
    except psutil.NoSuchProcess:
        pass


def ready():
    try:
        url = HEALTH.read_text(encoding="ascii").strip().rstrip("/")
        if not re.fullmatch(r"http://127\.0\.0\.1:[1-9][0-9]{0,4}", url):
            return False
        with LOCAL.open(url + "/readyz", timeout=1.5) as response:
            text = response.read(2048).decode().strip()
        return text.lower() == "ready" or json.loads(text).get("ready") is True
    except (OSError, ValueError, AttributeError):
        return False


def wait_or_stop(seconds):
    end = time.monotonic() + seconds
    while not STOP.exists():
        remaining = end - time.monotonic()
        if remaining <= 0:
            return False
        time.sleep(min(0.25, remaining))
    return True


def backoff(failures, seconds_running):
    if seconds_running >= 60:
        failures = 0
    failures += 1
    return failures, (min(30, 2 ** (failures - 1)) if failures <= 6 else None)


def supervise():
    monitor = guard.TunnelGuard()
    with exclusive(PRIVATE / "watch.lock", wait=False):
        path = PRIVATE / f"watch-{time.time_ns()}.jsonl"
        def note(event, **numeric):
            with path.open("a", encoding="ascii") as out:
                out.write(json.dumps(dict(at=int(time.time()), event=event, **numeric)) + "\n")

        failures = 0
        while not STOP.exists():
            old = process_for("tunnel")
            started = time.monotonic()
            client = None
            if not old:
                verified_client()
                args, env = tunnel_command()
                if STOP.exists():
                    break
                atomic(HEALTH, "")
                client = spawn("tunnel", args, env)
                note("started")
            else:
                note("adopted")
            monitor.reset(started)
            expected_pid = client.pid if client else old.pid
            while (client.poll() is None if client else old.is_running()):
                if wait_or_stop(0.5):
                    terminate("tunnel")
                    note("stopped")
                    return
                now = time.monotonic()
                if now < monitor.next_check:
                    continue
                current = process_for("tunnel")
                if not current or current.pid != expected_pid:
                    break
                sample = guard.snapshot(current.create_time(), HEALTH, LOCAL)
                reason = monitor.check(now, sample)
                if reason and not STOP.exists() and process_for("tunnel") == current:
                    note(reason)
                    terminate("tunnel")
            if STOP.exists():
                break
            failures, delay = backoff(failures, time.monotonic() - started)
            note("exited", failures=failures, code=client.returncode if client else None)
            if delay is None:
                note("budget_exhausted")
                break
            if wait_or_stop(delay):
                break
        if STOP.exists():
            terminate("tunnel")
            note("stopped")
