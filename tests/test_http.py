"""Exercise the real Streamable HTTP application and shared action journal."""

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from uuid import uuid4

import httpx

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from endpoint import AUTHORITY, LocalEndpoint
import receipts
import server


class TransportTests(unittest.IsolatedAsyncioTestCase):
    async def test_http_contract(self):
        app = server.mcp.streamable_http_app()
        key = "e" * 64
        wrapped = LocalEndpoint(app, key)
        headers = {"Authorization": "Bearer " + key, "Accept": "application/json, text/event-stream"}
        init = {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
            "protocolVersion": "2025-06-18", "capabilities": {},
            "clientInfo": {"name": "contract", "version": "1.0"},
        }}
        async with app.router.lifespan_context(app), httpx.AsyncClient(
                transport=httpx.ASGITransport(app=wrapped), base_url="http://" + AUTHORITY) as client:
            for extra, code in (
                ({}, 401),
                ({"Authorization": "Bearer wrong"}, 401),
                (list(headers.items()) + [("authorization", "Bearer " + key)], 401),
                (dict(headers, Origin="https://example.invalid"), 403),
                (dict(headers, Origin="null"), 403),
                (dict(headers, Origin=""), 403),
                (dict(headers, Host="example.invalid"), 421),
                (dict(headers, **{"Content-Type": "text/plain"}), 415),
            ):
                with self.subTest(code=code):
                    response = await client.post("/mcp", json=init, headers=extra)
                    self.assertEqual(response.status_code, code)
                    self.assertEqual(response.content, b"")
            self.assertEqual((await client.get("/mcp")).status_code, 401)
            self.assertEqual((await client.get("/nonexistent", headers=headers)).status_code, 404)
            response = await client.post("/mcp", json=init, headers=headers)
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.json()["result"]["serverInfo"]["name"], "Outer Wilds")
            notice = {"jsonrpc": "2.0", "method": "notifications/initialized"}
            self.assertEqual((await client.post("/mcp", json=notice, headers=headers)).status_code, 202)

            async def rpc(method, **params):
                body = {"jsonrpc": "2.0", "id": 2, "method": method, "params": params}
                r = await client.post("/mcp", json=body, headers=headers)
                self.assertEqual(r.status_code, 200)
                return r.json()["result"]

            listed = (await rpc("tools/list"))["tools"]
            self.assertEqual([t["name"] for t in listed], [t.name for t in await server.mcp.list_tools()])
            self.assertEqual(len(listed), 21)
            info = {tool["name"]: tool for tool in listed}
            menu = info["menu"]
            self.assertEqual(menu["inputSchema"]["properties"]["action"]["enum"], ["start", "resume", "acknowledge", "pause", "meditate"])
            self.assertTrue(menu["annotations"]["destructiveHint"])
            self.assertIn("token", menu["inputSchema"]["required"])
            self.assertEqual(info["get_recording"]["_meta"]["ui"]["resourceUri"], server.PLAYER)
            view = (await rpc("resources/read", uri=server.PLAYER))["contents"][0]
            self.assertEqual(view["mimeType"], "text/html;profile=mcp-app")
            self.assertIn('request("ui/initialize"', view["text"])
            self.assertIn('crypto.subtle.digest("SHA-256"', view["text"])
            # A prior authorized request must not authenticate another.
            self.assertEqual((await client.post("/mcp", json=init)).status_code, 401)
            with tempfile.TemporaryDirectory() as tmp, patch.object(receipts, "DB", Path(tmp) / "test.db"), \
                    patch.object(server, "receipt_scope", return_value="a"*64), patch.object(server, "exchange") as game:
                game.return_value = dict(status="ok", stage="title", bridge_version=server.VERSION)
                s = (await rpc("tools/call", name="status", arguments={}))["structuredContent"]
                self.assertTrue(s["game_ready"])
                self.assertEqual(s["tool_count"], len(listed))
                game.assert_called_once_with({"op": "health"})
                game.reset_mock()
                args = dict(recording_id="c" * 32, part=0)
                game.return_value = dict(status="ready", parts=2, blob="AAEC", **args)
                chunk = await rpc("tools/call", name="read_recording", arguments=args)
                self.assertEqual(chunk["content"][1]["resource"]["blob"], "AAEC")
                self.assertNotIn("blob", chunk["structuredContent"])
                self.assertNotIn("AAEC", chunk["content"][0]["text"])
                game.assert_called_once_with({"op": "movie", **args})
                game.reset_mock()
                bad = await rpc("tools/call", name="observe", arguments={"hidden": True})
                self.assertTrue(bad["isError"])
                for name, fields in [
                    ("act", dict(action="move", forward=True)),
                    ("act", dict(action="move", forward="1")),
                    ("act", dict(action="burst", burst={"launch": 1})),
                    ("act", dict(action="wait", hold_after="false")),
                    ("dialogue", dict(action="choose", option=True)),
                    ("sequence", dict(steps=[dict(action="move", duration_ms=200, forward=True)])),
                    ("sequence", dict(steps=[dict(action="move", duration_ms="200")])),
                    ("explore", dict(action="move", forward=True)),
                ]:
                    with self.subTest(name=name, fields=fields):
                        bad = await rpc("tools/call", name=name, arguments=dict(token="a"*32, **fields))
                        self.assertTrue(bad["isError"])
                game.assert_not_called()
                game.return_value = dict(status="input_sent", action="move", jpeg="AAEC",
                                         displacement_m=1.5, after={"status": "ok", "token": "c" * 32})
                args = dict(action="move", token="b" * 32, forward=1.0, width=640, request_id=str(uuid4()))
                r = await rpc("tools/call", name="act", arguments=args)
                self.assertFalse(r["isError"])
                self.assertEqual(r["content"][1]["mimeType"], "image/jpeg")
                self.assertNotIn("jpeg", r["structuredContent"])
                self.assertIn("token", r["structuredContent"]["after"])
                # Old hosts can still use cached names, with schema and idempotency intact.
                old = await rpc("tools/call", name="explore", arguments=args)
                self.assertTrue(old["structuredContent"]["replayed"])
                for extra in ({"forward": "1"}, {"force": True}, {"action": "match"}):
                    bad = await rpc("tools/call", name="explore", arguments={**args, **extra})
                    self.assertTrue(bad["isError"])
                # One intent across HTTP, direct tool dispatch and receipt lookup.
                replay = await server.explore(**args)
                self.assertTrue(replay.structuredContent["replayed"])
                self.assertEqual(len(replay.content), 1)
                self.assertNotIn("after", replay.structuredContent)
                self.assertEqual(replay.structuredContent["displacement_m"], 1.5)
                row = await rpc("tools/call", name="get_action", arguments={"request_id": args["request_id"]})
                self.assertEqual(row["structuredContent"], replay.structuredContent)
                game.assert_called_once()

                game.reset_mock()
                game.return_value = dict(status="input_sent", frames=[dict(ms=i, jpeg="aW1n") for i in (0, 1000, 2000)],
                                         wav="d2F2", audio_ms=2000, audio_status="ok", after={"held": True})
                args = dict(token="e"*32, steps=[dict(action="move", forward=1, duration_ms=2000)],
                            frames=3, audio=True)
                r = await rpc("tools/call", name="sequence", arguments=args)
                self.assertFalse(r["isError"])
                self.assertEqual([x["type"] for x in r["content"]], ["text", "image", "image", "image", "audio"])
                self.assertEqual(r["content"][-1]["mimeType"], "audio/wav")
                self.assertEqual(r["structuredContent"]["frame_ms"], [0, 1000, 2000])
                for payload in ("aW1n", "d2F2"):
                    self.assertNotIn(payload, r["content"][0]["text"])
                    self.assertNotIn(payload, str(r["structuredContent"]))
                replay = await rpc("tools/call", name="sequence", arguments=args)
                self.assertTrue(replay["structuredContent"]["replayed"])
                self.assertEqual(len(replay["content"]), 1)
                game.assert_called_once()


class ReadTests(unittest.IsolatedAsyncioTestCase):
    async def test_observe_preserves_scene_when_capture_is_forbidden(self):
        for state in (dict(status="title", expedition={"action": "resume"}),
                      dict(status="ok", pause_token="x", can_meditate=True), dict(status="loading")):
            with patch.object(server, "exchange", side_effect=lambda req: dict(status="no_game_view", state=state)):
                r = await server.observe(width=720)
                self.assertEqual(r.structuredContent, dict(state, view_status="no_game_view"))
                self.assertEqual(len(r.content), 1)
                old = await server.view_screen()
                self.assertEqual(old.structuredContent, dict(status="no_game_view", state=state))

    async def test_view_preserves_notices_but_never_duplicates_image(self):
        value = dict(status="ok", jpeg="AAEC", state={"status": "ok", "mode": "Character"},
                     notifications=[{"source": "game_trigger"}])
        with patch.object(server, "exchange", return_value=value):
            frame = await server.observe(width=960)
        self.assertEqual(len(frame.content), 2)
        self.assertEqual(frame.structuredContent["mode"], "Character")
        self.assertEqual(frame.structuredContent["view_status"], "ok")
        self.assertEqual(frame.structuredContent["notifications"][0]["source"], "game_trigger")
        self.assertNotIn("AAEC", frame.content[0].text)

    async def test_status_needs_matching_version_and_playable_stage(self):
        for health in ({"status": "offline"}, {"status": "ok", "stage": "title", "bridge_version": "0"},
                       {"status": "ok", "stage": "loading", "bridge_version": server.VERSION}):
            with patch.object(server, "exchange", return_value=health):
                self.assertFalse((await server.status())["game_ready"])

    async def test_lookup_without_authentication_material(self):
        with patch.object(server, "KEY", Path(__file__).with_suffix(".missing")):
            self.assertEqual((await server.observe()).structuredContent["status"], "not_installed")
