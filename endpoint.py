"""Loopback-only boundary for the ChatGPT transport."""

import hmac
from pathlib import Path
import re

HOST = "127.0.0.1"
PORT = 18721
AUTHORITY = f"{HOST}:{PORT}"
URL = f"http://{AUTHORITY}/mcp"
PRIVATE = Path(__file__).resolve().parent / ".runtime"
KEY_FILE = PRIVATE / "mcp.key"


def local_key() -> str:
    key = KEY_FILE.read_text(encoding="ascii").strip()
    if not re.fullmatch(r"[0-9a-f]{64}", key):
        raise ValueError("Invalid local authentication configuration.")
    return key


class LocalEndpoint:
    """Authenticate each request, including reused connections and discovery."""

    def __init__(self, app, key):
        self.app = app
        self.expected = ("Bearer " + key).encode("ascii")

    async def __call__(self, scope, receive, send):
        if scope["type"] == "websocket":
            await send({"type": "websocket.close", "code": 1008})
            return
        if scope["type"] == "http":
            def values(name):
                return [v for k, v in scope["headers"] if k.lower() == name]

            code = 0
            headers = []
            auth = values(b"authorization")
            if values(b"host") != [AUTHORITY.encode("ascii")]:
                code = 421
            elif values(b"origin"):
                code = 403
            elif len(auth) != 1 or not hmac.compare_digest(self.expected, auth[0]):
                headers = [(b"www-authenticate", b"Bearer")]
                code = 401
            elif scope["path"] != "/mcp":
                code = 404
            elif scope["method"] == "POST":
                media = values(b"content-type")
                if len(media) != 1 or media[0].split(b";")[0].strip().lower() != b"application/json":
                    code = 415
            if code:
                await send({"type": "http.response.start", "status": code, "headers": headers})
                await send({"type": "http.response.body", "body": b""})
                return
        await self.app(scope, receive, send)
