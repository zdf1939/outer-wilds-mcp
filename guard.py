"""Read-only checks for the pinned tunnel client's loopback health snapshot."""
from dataclasses import dataclass
from datetime import datetime
import json
import re
import time
from urllib.parse import urlsplit
import urllib.request

import psutil


def proxy_started():
    """Only the local HTTPS proxy used by tunnel_command can signal a restart."""
    try:
        proxy = urlsplit(urllib.request.getproxies().get("https", ""))
        if proxy.hostname not in ("localhost", "127.0.0.1") or not proxy.port:
            return None
        for sock in psutil.net_connections("tcp4"):
            if (sock.status == psutil.CONN_LISTEN and sock.pid and sock.laddr.port == proxy.port
                    and sock.laddr.ip in ("127.0.0.1", "0.0.0.0")):
                return psutil.Process(sock.pid).create_time()
    except (psutil.Error, OSError, ValueError):
        pass
    return None


@dataclass(frozen=True)
class Sample:
    age: float | None
    stale: bool
    busy: bool
    proxy_changed: bool

    @property
    def reason(self):
        if self.proxy_changed:
            return "proxy_restarted"
        if self.stale:
            return "poll_stalled"
        return None


def snapshot(client_created, health, opener):
    try:
        url = health.read_text(encoding="ascii").strip().rstrip("/")
        if not re.fullmatch(r"http://127\.0\.0\.1:[1-9][0-9]{0,4}", url):
            return None
        with opener.open(url + "/health?details=true", timeout=1.5) as response:
            data = json.loads(response.read(65536))
        components = data["components"]
        control = components["control-plane"]["details"]
        now = time.time()
        stamp = datetime.fromisoformat(data["snapshot_at"].replace("Z", "+00:00")).timestamp()
        if abs(now - stamp) > 10:
            return None
        success = control.get("last_success")
        age = now - datetime.fromisoformat(success.replace("Z", "+00:00")).timestamp() if success else None
        threshold = max(60, 3 * float(control["deadline_seconds"]) + 10)
        stale = (age if age is not None else now - client_created) > threshold
        busy = any(components[k]["details"][field] != 0 for k, field in (
            ("dispatcher", "active"), ("queue", "depth"), ("response-delivery", "in_progress")))
        changed = (proxy_started() or 0) > client_created
        return Sample(round(max(age, 0), 1) if age is not None else None, stale, busy, changed)
    except (OSError, ValueError, TypeError, AttributeError, KeyError, OverflowError):
        return None


class TunnelGuard:
    """Require three idle samples over 16 s. Don't use time since last player action."""
    def __init__(self):
        self.cooldown = 0
        self.reset(0)

    def reset(self, now):
        self.next_check = now + 16
        self.reason = None
        self.count = 0

    def check(self, now, sample):
        self.next_check = now + 8
        reason = sample.reason if sample and not sample.busy and now >= self.cooldown else None
        self.count = self.count + 1 if reason and reason == self.reason else int(bool(reason))
        self.reason = reason
        if self.count >= 3:
            self.cooldown = now + 180
            self.reset(now)
            return reason
        return None
