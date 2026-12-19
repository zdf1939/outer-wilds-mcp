"""Transport, input and failure contracts. Does not contact a running game."""

import hmac
import json
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import unittest
from uuid import UUID, uuid4
from unittest.mock import Mock, patch

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import server
import receipts

READ_TOOLS = {"status", "observe", "get_changes", "get_ship_log", "get_action", "get_achievements",
              "replay", "get_recording", "read_recording", "recent_actions", "resume_context", "get_memory", "list_memories"}
WRITE_TOOLS = {"menu", "dialogue", "act", "look_at", "sequence", "start_recording", "stop_recording", "save_memory"}


class ActionTests(unittest.IsolatedAsyncioTestCase):
    token = "a" * 32

    async def test_discovery_and_dispatch(self):
        import service
        tools = {t.name: t for t in await server.mcp.list_tools()}
        self.assertEqual(set(tools), service.TOOLS)
        self.assertTrue(set(tools).isdisjoint(server.LEGACY))
        self.assertEqual(len(tools), 21)
        expected = set(server.get_args(server.Explore) + server.get_args(server.Pilot) + server.get_args(server.Scout))
        self.assertEqual(set(tools["act"].inputSchema["properties"]["action"]["enum"]), expected | {"unequip"})
        for tool in tools.values():
            self.assertFalse(tool.inputSchema["additionalProperties"])
            self.assertEqual(tool.annotations.readOnlyHint, tool.name in READ_TOOLS)

    async def test_aliases_preserve_wire_intents(self):
        for name, args, old, original in [
            ("act", dict(action="move", forward=.6), "explore", dict(action="move", forward=.6)),
            ("act", dict(action="steer", up=1), "pilot", dict(action="steer", up=1)),
            ("act", dict(action="burst", burst={"launch": True}), "scout", dict(action="burst", launch=True)),
            ("sequence", dict(listen_ms=4000), "listen", dict(duration_ms=4000)),
            ("sequence", dict(event="matched"), "advance_until", dict(event="matched")),
            ("dialogue", dict(action="read", audio=True), "dialogue_until_choice", dict(audio=True)),
            ("menu", dict(screen="title", action="resume"), "start_expedition", dict(action="resume")),
            ("menu", dict(screen="pause", action="meditate"), "pause_game", dict(action="meditate")),
        ]:
            with self.subTest(name=name, old=old), patch.object(server, "write", return_value={"status":"ok"}) as send:
                await server.mcp.call_tool(name, dict(token=self.token, **args))
                await server.mcp.call_tool(old, dict(token=self.token, **original))
                a, b = send.await_args_list
                self.assertEqual(a, b)

    async def test_reject_before_dispatch(self):
        with patch.object(server, "write") as send:
            for name, args in [
                *((name, dict(action="match", forward=.5)) for name in ("act", "pilot", "explore")),
                ("act", dict(action="photo", burst={"launch": True})),
                ("act", dict(action="unequip")), ("act", dict(action="cancel", expect_tool="probe")),
                ("act", dict(action="burst", burst={"max_photos": 9})),
                ("sequence", dict(steps=[dict(action="match", duration_ms=300, turn=.4)])),
                ("sequence", dict(steps=[dict(action="move")])),
                ("sequence", dict(steps=[dict(action="wait", duration_ms=5900), dict(action="scope")])),
                ("sequence", dict(steps=[dict(action="unequip", expect_tool="translator")])),
                ("sequence", dict(steps=[dict(action="meditate", duration_ms=100)])),
                ("sequence", dict(event="grounded", listen_ms=2200)), ("sequence", {}),
                ("sequence", dict(event="blocked")), ("sequence", dict(event="landed", stop_on="dialogue")),
                ("sequence", dict(listen_ms=3000, timeout_ms=4000)), ("sequence", dict(listen_ms=3000, frames=3)),
                ("menu", dict(screen="title", action="meditate")), ("menu", dict(screen="pause", action="start")),
                ("dialogue", dict(action="read", option=1)), ("dialogue", dict(action="advance", max_pages=4))
            ]:
                with self.subTest(name=name, args=args), self.assertRaises(Exception):
                    await server.mcp.call_tool(name, dict(token=self.token, **args))
            send.assert_not_called()

    async def test_mixed_steps_share_capture(self):
        steps = [dict(action="move", duration_ms=2000, forward=.6),
                 dict(action="unequip", expect_tool="signalscope"),
                 dict(action="move", duration_ms=3000, forward=.6)]
        with patch.object(server, "write", return_value=dict(status="ok")) as send:
            await server.mcp.call_tool("sequence", dict(token=self.token, steps=steps, frames=5, audio=True))
            send.assert_awaited_once()
            args = send.await_args.kwargs
            self.assertEqual(args["steps"][1], dict(group="explore", duration_ms=350, **steps[1]))
            self.assertEqual(args["frames"], 5)
            self.assertTrue(args["audio"])

    def test_native_plan_parity_and_guards(self):
        # Compile the actual C# plan validator without game or test-specific stubs.
        script = """
$ErrorActionPreference='Stop'
$refs=@((Get-ChildItem "$PSHOME/ref/*.dll").FullName) + "$PSHOME/Newtonsoft.Json.dll"
$src=(Get-Content -Raw mod/InputPlan.cs).Replace('internal ', 'public ')
Add-Type -TypeDefinition $src -ReferencedAssemblies $refs -CompilerOptions '/nowarn:1701,1702'
foreach($line in [Console]::In.ReadToEnd().Split([char]10)){
 if(!$line.Trim()){continue}
 $r=[Newtonsoft.Json.Linq.JObject]::Parse($line)
 $steps=[OuterWildsMCP.InputPlan]::Prepare($r,$r['steps'],1)
 if($null -eq $steps){"rejected";continue}
 if($r['steps'][0]['token']){throw 'source mutated'}
 if($steps[0]['hold_after'].Value -or !$steps[1]['hold_after'].Value -or !$steps[0]['strict'].Value){throw 'step flags'}
 "ok"
}
"""
        step = dict(group="explore", action="wait", duration_ms=300)
        def plan(steps, **kw):
            return json.dumps(dict({"action": "sequence", "hold_after": True, "token": self.token,
                                    "steps": steps}, **kw))
        valid = [plan([server.Step(action=a, duration_ms=300, expect_tool="probe" if a == "unequip" else None).command(),
                       step]) for a in server.get_args(server.StepAction)]
        invalid = [plan([step, dict(step, action=a)]) for a in ("meditate_menu", "cancel", "primary", "unequip")]
        invalid += [plan([dict(step, action="move", forward=True)]), plan([dict(step, duration_ms="300")]),
                    plan([dict(step, action="match", forward=1)]), plan([step]*9),
                    plan([dict(step, duration_ms=6001)]), plan([step], action="listen", audio=True)]
        rows = subprocess.check_output(["pwsh", "-NoProfile", "-NonInteractive", "-Command", script],
            cwd=ROOT, input="\n".join(valid + invalid), timeout=30, encoding="utf-8").splitlines()
        self.assertEqual(rows, ["ok"]*len(valid) + ["rejected"]*len(invalid))


class BridgeTests(unittest.TestCase):
    def setUp(self):
        self.key = b"k" * 32
        self.challenge = b"b" * 32
        key = Mock()
        key.read_bytes.return_value = self.key
        self.enterContext(patch.object(server, "KEY", key))
        self.connect = self.enterContext(patch.object(socket, "create_connection"))
        self.conn = self.connect.return_value.__enter__.return_value
        self.reader = self.conn.makefile.return_value.__enter__.return_value

    def test_signed_utf8_request_and_response(self):
        def reply(size):
            if size == 32:
                return self.challenge
            packet = self.conn.sendall.call_args.args[0]
            signature, data = packet[:32], packet[32:]
            self.assertEqual(hmac.digest(self.key, self.challenge + data, "sha256"), signature)
            self.assertEqual(json.loads(data)["op"], "log")
            body = json.dumps({"status": "ok", "name": "线索"}, ensure_ascii=False).encode()
            return hmac.digest(self.key, signature + body, "sha256") + body

        self.reader.read.side_effect = reply
        self.assertEqual(server.exchange({"op": "log"})["name"], "线索")
        self.assertEqual(self.connect.call_args.args[0], ("127.0.0.1", 18720))

    def test_invalid_signature_never_returns_data(self):
        self.reader.read.side_effect = [self.challenge, b"0" * 32 + b'{"status":"ok"}']
        response = server.exchange({"op": "dialogue"})
        self.assertEqual(response["status"], "unverified_reply")
        self.assertEqual(response["outcome"], "unknown")

    def test_lost_reply_is_not_retried(self):
        for op in ("dialogue", "input", "expedition"):
            self.conn.sendall.reset_mock()
            self.reader.read.side_effect = [self.challenge, TimeoutError()]
            self.assertEqual(server.exchange({"op": op})["status"], "unknown")
            self.conn.sendall.assert_called_once()

    def test_game_closed(self):
        self.connect.side_effect = ConnectionRefusedError()
        self.assertEqual(server.exchange({"op": "observe"})["status"], "offline")


class ReceiptTests(unittest.TestCase):
    scope = 'a' * 64

    def setUp(self):
        temp = self.enterContext(tempfile.TemporaryDirectory())
        self.db = Path(temp) / "receipts.db"
        self.enterContext(patch.object(receipts, "DB", self.db))
        self.request = dict(op="input", action="jump", token="b" * 32)

    def test_replay_and_conflict(self):
        send = Mock(return_value={"status": "input_sent", "after": {"held": True, "dialogue": "private text"}})
        result = receipts.run(None, self.request, send, scope=self.scope)
        self.assertFalse(result["replayed"])
        rid = UUID(result["request_id"])
        for request_id in (None, rid):
            replay = receipts.run(request_id, self.request, send, scope=self.scope)
            self.assertTrue(replay["replayed"])
            self.assertEqual(replay, receipts.lookup(rid, scope=self.scope))
            self.assertEqual(replay["observed"], {"held": True})
        other = receipts.run(rid, dict(self.request, action="move"), send, scope=self.scope)
        self.assertEqual(other["status"], "request_id_conflict")
        self.assertNotIn(b"private text", self.db.read_bytes())
        self.assertNotIn(b"b" * 32, self.db.read_bytes())
        send.assert_called_once()

    def test_series_replay_gives_only_safe_step_summaries(self):
        req = dict(self.request, action="sequence", steps=[dict(action="move", duration_ms=250)])
        send = Mock(return_value={
            "status": "event_reached", "stopped_on": "prompt", "audio_ms": 231,
            "steps": [{"action": "move", "status": "event_reached", "elapsed_ms": 231, "token": "private"}],
            "after": {"pause_token": "private", "translation": "private", "held": True},
            "frames": [{"ms": 10, "jpeg": "private"}], "wav": "private"
        })
        first = receipts.run(None, req, send, scope=self.scope)
        replay = receipts.run(None, req, send, scope=self.scope)
        self.assertEqual(first["request_id"], replay["request_id"])
        self.assertEqual(replay["stopped_on"], "prompt")
        self.assertEqual(replay["steps"], [dict(action="move", status="event_reached", elapsed_ms=231)])
        self.assertNotIn(b"private", self.db.read_bytes())
        send.assert_called_once()

    def test_new_media_receipts_keep_counts_and_never_repeat_a_press(self):
        for action, field in (("read", "page_count"), ("burst", "photos_taken")):
            req = dict(op="dialogue" if action == "read" else "input", action=action, token="c" * 32)
            send = Mock(return_value={
                "action": action, "status": "choice", field: 2, "pages": [{"text": "private"}],
                "after": {"dialogue": {"token": "private"}}, "frames": [{"jpeg": "private"}], "wav": "private",
            })
            receipts.run(None, req, send, scope=self.scope)
            duplicate = receipts.run(None, req, send, scope=self.scope)
            send.assert_called_once()
            self.assertTrue(duplicate["replayed"])
            self.assertEqual(duplicate[field], 2)
            self.assertNotIn(b"private", self.db.read_bytes())

    def test_album_receipt_correlates_without_saving_content(self):
        rid = uuid4()
        photo = "f" * 32
        req = dict(op="save", memory_id=photo, title="private title", note="private note")
        send = Mock(return_value=dict(status="saved", memory_id=photo, note="private note", jpeg="private image"))
        receipts.run(rid, req, send, scope=self.scope)
        send.assert_called_once_with({**req, "intent_id": str(rid), "receipt_scope": self.scope})
        self.assertNotIn("intent_id", req)
        self.assertEqual(receipts.run(rid, req, self.fail, scope=self.scope)["memory_id"], photo)
        self.assertNotIn(b"private", self.db.read_bytes())

    def test_intent_survives_crash_and_concurrent_call(self):
        rid = uuid4()
        def crash(request):
            self.assertEqual(receipts.lookup(rid, scope=self.scope)["status"], "uncertain")
            self.assertEqual(receipts.run(rid, request, self.fail, scope=self.scope)["status"], "uncertain")
            raise KeyboardInterrupt()
        with self.assertRaises(KeyboardInterrupt):
            receipts.run(rid, self.request, crash, scope=self.scope)
        self.assertEqual(receipts.run(rid, self.request, self.fail, scope=self.scope)["status"], "uncertain")
        self.assertEqual(receipts.lookup(uuid4(), scope=self.scope)["status"], "not_found")

    def test_profile_scope_is_checked_on_lookup_and_replay(self):
        rid = uuid4()
        other = "f" * 64
        send = Mock(side_effect=[{"status": "submitted", "option": 2}, {"status": "stale"}])
        receipts.run(rid, self.request, send, scope=self.scope)
        self.assertEqual(receipts.lookup(rid, scope=other)["status"], "not_found")
        self.assertEqual(receipts.run(rid, self.request, send, scope=other)["status"], "stale")
        self.assertEqual(receipts.lookup(rid, scope=self.scope)["option"], 2)
        self.assertNotIn("option", receipts.lookup(rid, scope=other))

    def test_legacy_unattributed_reservation_is_not_disclosed_or_resent(self):
        rid = uuid4()
        db = receipts.connect()
        db.execute("INSERT INTO actions VALUES (?,?,?)", (str(rid), "old", '{"status":"submitted","option":2}'))
        db.close()
        self.assertEqual(receipts.lookup(rid, scope=self.scope)["status"], "not_found")
        self.assertEqual(receipts.run(rid, self.request, self.fail, scope=self.scope),
                         {"status": "legacy_request", "request_id": str(rid), "dispatched": False})

    def test_only_definitely_unsent_attempts_can_retry(self):
        req = {"op": "record", "action": "stop", "recording_id": "c"*32}
        for status in ("offline", "version_mismatch", "profile_changed", "game_unresponsive",
                       "unknown", "unverified_reply", "game_error", "encoding"):
            rid = uuid4()
            send = Mock(side_effect=[dict(status=status), dict(status="encoding")])
            first = receipts.run(rid, req, send, scope=self.scope)
            second = receipts.run(rid, req, send, scope=self.scope)
            retryable = status in ("offline", "version_mismatch", "profile_changed", "game_unresponsive")
            self.assertEqual(first.get("dispatched") is False, retryable)
            self.assertEqual(second["status"], "encoding" if retryable else status)
            self.assertEqual(send.call_count, 2 if retryable else 1)

    def test_album_edits_can_revert_without_duplicating_frames(self):
        req = dict(op="save", memory_id="a"*32, frame_ms=None)
        send = Mock(return_value={"status": "saved"})
        edits = [receipts.run(None, dict(req, title=title), send, scope=self.scope)
                 for title in ("A", "B", "A", "A")]
        self.assertEqual([c.args[0]["title"] for c in send.call_args_list], ["A", "B", "A"])
        self.assertNotEqual(edits[0]["request_id"], edits[2]["request_id"])
        self.assertTrue(edits[-1]["replayed"])
        for title in ("A", "B", "A"):
            last = receipts.run(None, dict(req, frame_ms=100, title=title), send, scope=self.scope)
        self.assertTrue(last["replayed"])
        self.assertEqual(send.call_count, 5)

    def test_frame_requested_before_encoding_can_be_saved_once_ready(self):
        req = dict(op="save", memory_id="a"*32, frame_ms=10)
        send = Mock(side_effect=[{"status": "not_found"}, {"status": "saved", "memory_id": "b"*32}])
        first, saved, replay = [receipts.run(None, req, send, scope=self.scope) for _ in range(3)]
        self.assertFalse(first["dispatched"])
        self.assertEqual(first["request_id"], saved["request_id"])
        self.assertTrue(replay["replayed"])
        self.assertEqual(replay["memory_id"], "b"*32)
        self.assertEqual(send.call_count, 2)


class StdioTests(unittest.IsolatedAsyncioTestCase):
    async def test_scope_comes_only_from_live_bridge(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(receipts, "DB", Path(tmp) / "qa.db"), \
                patch.object(server, "exchange") as game:
            rid = uuid4()
            game.side_effect = [dict(status="offline"), dict(status="ok", scope="a"*64),
                                dict(status="encoding"), dict(status="ok", scope="b"*64),
                                dict(status="ok", scope="a"*64), dict(status="ok", scope="bad")]
            self.assertFalse((await server.stop_recording("c"*32, rid))["dispatched"])
            result = await server.stop_recording("c"*32, rid)
            self.assertEqual(result["status"], "encoding")
            self.assertNotIn("scope", str(result))
            self.assertEqual(game.call_args_list[2].args[0]["receipt_scope"], "a"*64)
            self.assertEqual((await server.get_action(rid))["status"], "not_found")
            self.assertEqual((await server.get_action(rid))["status"], "encoding")
            self.assertEqual((await server.get_action(rid))["status"], "profile_unavailable")

    async def test_aim_pixel_or_relative_angles_never_mix(self):
        with patch.object(server, "write", return_value={"status": "aligned", "aim_error_deg": 0.2}) as send:
            for args, expected in (
                ({"x": 0, "y": 1}, {"x": 0, "y": 1}),
                ({"right_deg": -180}, {"right_deg": -180, "up_deg": 0}),
                ({"up_deg": 0}, {"right_deg": 0, "up_deg": 0}),
                ({"up_deg": -90, "right_deg": 15.5}, {"up_deg": -90, "right_deg": 15.5}),
            ):
                result = await server.look_at(token="a" * 32, width=None, **args)
                send.assert_awaited_once_with("input", None, group="explore", action="aim",
                    token="a" * 32, duration_ms=4200, hold_after=True, **expected)
                self.assertEqual(result.structuredContent["aim_error_deg"], 0.2)
                send.reset_mock()

    async def test_read_stops_at_one_option_and_preserves_after(self):
        token = "d" * 32
        after = {"dialogue": {"token": "e"*32, "options": [{"option": 1, "text": "A"}]}}
        with patch.object(server, "write", return_value=dict(status="choice", after=after,
                          page_count=1, pages=[{"speaker": "S", "text": "line 1\nline 2"}])) as send:
            r = await server.dialogue_until_choice(token, audio=True)
            send.assert_awaited_once_with("dialogue", None, action="read", token=token,
                                         max_pages=20, hold_after=True, audio=True)
            self.assertEqual(r.structuredContent["after"], after)
            self.assertEqual(r.structuredContent["pages"][0]["text"], "line 1\nline 2")

    async def test_replay_reads_only_and_separates_media(self):
        for read, source in [(server.get_last_moments, "last"), (server.replay_recent, "recent")]:
            with patch.object(server, "call", return_value=dict(status="ok", frames=[
                    {"ms": 120, "jpeg": "AQ=="}, {"ms": 918, "jpeg": "Ag=="}],
                    audio_status="ok", audio_ms=1000, wav="Aw==")) as call, patch.object(server, "write") as write:
                r = await read(seconds=1, frames=2, end_offset_ms=1200)
                write.assert_not_called()
                call.assert_awaited_once_with("replay", source=source, seconds=1, frames=2,
                                             audio=True, end_offset_ms=1200)
                self.assertEqual(r.structuredContent["frame_ms"], [120, 918])
                self.assertEqual([c.type for c in r.content], ["text", "image", "image", "audio"])
                self.assertFalse({"wav", "frames"} & r.structuredContent.keys())
                self.assertNotIn("AQ==", r.content[0].text)

    async def test_burst_requires_explicit_launch(self):
        with patch.object(server, "write", return_value=dict(status="event_reached", photos_taken=1)) as send:
            await server.scout("burst", "a"*32)
            args = send.await_args.kwargs
            self.assertFalse(args["launch"])
            self.assertEqual((args["max_photos"], args["width"], args["duration_ms"]), (8, 512, 4000))
            await server.scout("burst", "a"*32, launch=True, interval_ms=220, camera="reverse", audio=True)
            args = send.await_args.kwargs
            self.assertTrue(args["launch"] and args["audio"])
            self.assertEqual((args["camera"], args["interval_ms"]), ("reverse", 220))

    async def test_timed_actions_forward_audio_and_smooth_pan(self):
        token = "c" * 32
        with patch.object(server, "write", return_value={"status": "input_sent"}) as send:
            await server.look_at(token, right_deg=90, motion="smooth", duration_ms=6000, frames=5, audio=True)
            args = send.await_args.kwargs
            self.assertEqual((args["motion"], args["duration_ms"], args["frames"]), ("smooth", 6000, 5))
            await server.explore("move", token, audio=True)
            await server.pilot("steer", token, audio=True)
            await server.advance_until(token, "landed", audio=True)
            self.assertEqual([args.kwargs["audio"] for args in send.await_args_list], [True] * 4)

    async def test_instrument_readout_does_not_override_matching_authority(self):
        with patch.object(server, "write", return_value={"status": "unavailable"}) as send:
            result = await server.pilot(action="match", token="b" * 32, duration_ms=2100)
            self.assertEqual(result.structuredContent["status"], "unavailable")
            self.assertEqual(send.await_args.kwargs["action"], "match")
            self.assertEqual(send.await_count, 1)

    async def test_sequence_expands_only_the_supplied_controls(self):
        with patch.object(server, "write", return_value={"status": "input_sent"}) as send:
            steps = [dict(action="steer", up=1, duration_ms=750)] * 8
            await server.mcp.call_tool("sequence", dict(token="a"*32, steps=steps, stop_on="landed", audio=True))
            self.assertEqual(send.await_count, 1)
            args = send.await_args.kwargs
            self.assertEqual(args["steps"], [dict(group="pilot", **step) for step in steps])
            self.assertEqual(args["stop_on"], "landed")
            self.assertTrue(args["hold_after"])
            self.assertTrue(args["audio"])

    async def test_motion_events_and_hud_opt_in(self):
        with patch.object(server, "write", return_value={"status": "airborne"}) as send:
            events = ["airborne", "blocked", "gravity_changed", "damaged"]
            await server.sequence("a" * 32, [server.Step(action="move", duration_ms=800, forward=1)],
                                  stop_on=events, track_signals=True)
            self.assertEqual(send.call_args.kwargs["stop_on"], events)
            self.assertTrue(send.call_args.kwargs["track_signals"])
            await server.look_at("a" * 32, right_deg=70, motion="smooth", duration_ms=2000, track_signals=True)
            self.assertTrue(send.call_args.kwargs["track_signals"])

    async def test_thresholds_remain_on_the_whole_sequence(self):
        steps = [server.Step(action="move", duration_ms=300, forward=1), server.Step(action="wait", duration_ms=200)]
        with patch.object(server, "write", return_value={"status": "event_reached"}) as send:
            await server.sequence("b"*32, steps, stop_on="blocked",
                                  stop_when=server.StopWhen(distance_traveled_m=1.5, lateral_speed_lte=0))
            self.assertEqual(send.call_args.kwargs["stop_when"], {"distance_traveled_m": 1.5, "lateral_speed_lte": 0})
            self.assertEqual(send.call_args.kwargs["stop_on"], "blocked")
            self.assertNotIn("stop_when", send.call_args.kwargs["steps"][0])

    async def test_movie_count_and_thumbnail_order(self):
        with patch.object(server, "call", return_value={"kind":"recording", "frames": 110}):
            r = await server.get_memory("a"*32)
            self.assertEqual(r.structuredContent["frames"], 110)
            self.assertEqual(len(r.content), 1)
        with patch.object(server, "call", return_value={"thumbnail_ids":["a","b"], "thumbnails":["YQ==","Yg=="]}):
            r = await server.list_memories(thumbnails=True)
            self.assertEqual([b.data for b in r.content[1:]], ["YQ==","Yg=="])
            self.assertNotIn("thumbnails", r.structuredContent)

    async def test_recording_retries_keep_id_without_live_token(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(receipts, "DB", Path(tmp) / "rec.db"), \
                patch.object(server, "receipt_scope", return_value="a"*64), patch.object(server, "exchange") as game:
            take = "c" * 32
            game.return_value = dict(status="recording", recording_id=take, after={"token":"b"*32})
            request = uuid4()
            await server.start_recording("a" * 32, request_id=request)
            retry = await server.start_recording("a" * 32, request_id=request)
            self.assertTrue(retry["replayed"])
            self.assertEqual(retry["recording_id"], take)
            self.assertNotIn("after", retry)
            game.assert_called_once()
            game.return_value = dict(status="encoding", recording_id=take)
            request = uuid4()
            await server.stop_recording(take, request)
            self.assertTrue((await server.stop_recording(take, request))["replayed"])
            self.assertEqual(game.call_count, 2)

    async def test_event_controls_and_menu_are_explicit(self):
        for event, action in [("arrived", "wait"), ("matched", "match"), ("translated", "primary")]:
            with patch.object(server, "write", return_value={"status": "timeout"}) as send:
                await server.advance_until(token="c"*32, event=event)
                self.assertEqual(send.await_args.kwargs["steps"][0]["action"], action)
                self.assertEqual(send.await_args.kwargs["stop_on"], event)
        with patch.object(server, "write", return_value={"status": "stale", "token_reason": "menu_changed",
                                                       "after": {"held": False}}) as send:
            result = await server.pause_game(token="d"*32, action="resume")
            self.assertEqual(send.await_args.kwargs["action"], "resume_menu")
            self.assertEqual(result.structuredContent["token_reason"], "menu_changed")
            self.assertFalse(result.structuredContent["after"]["held"])

    async def test_meditation_is_a_single_menu_intent(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(receipts, "DB", Path(tmp) / "qa.db"), \
                patch.object(server, "receipt_scope", return_value="a"*64), patch.object(server, "exchange") as game:
            rid = uuid4()
            game.return_value = dict(status="meditating", action="meditate", after={"status": "dead"})
            result = await server.pause_game("meditate", "d"*32, rid)
            self.assertEqual(result.structuredContent["status"], "meditating")
            self.assertEqual(game.call_args.args[0], dict(op="input", action="meditate_menu",
                group="menu", token="d"*32, intent_id=str(rid), receipt_scope="a"*64))
            again = await server.pause_game("meditate", "d"*32, rid)
            self.assertTrue(again.structuredContent["replayed"])
            self.assertNotIn("after", again.structuredContent)
            conflict = await server.pause_game("resume", "d"*32, rid)
            self.assertEqual(conflict.structuredContent["status"], "request_id_conflict")
            game.assert_called_once()

    async def test_tool_contract_and_invalid_calls(self):
        params = StdioServerParameters(command=sys.executable, args=[str(ROOT / "server.py")])
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as session:
                await session.initialize()
                tools = (await session.list_tools()).tools
                self.assertEqual({tool.name for tool in tools}, READ_TOOLS | WRITE_TOOLS)
                for tool in tools:
                    self.assertIs(tool.annotations.readOnlyHint, tool.name in READ_TOOLS)
                    self.assertFalse(tool.inputSchema["additionalProperties"])
                for name, args in (
                    ("recent_actions", {"limit": 31}),
                    ("resume_context", {"before": "b"*32}),
                    ("save_memory", {"memory_id": "a"*32, "frame_ms": -1}),
                    ("get_memory", {"memory_id": "../media"}),
                    ("list_memories", {"kind": "all_profiles"}),
                    *(("sequence", {"token": "a"*32, "steps": [dict(action="wait", duration_ms=50)], "stop_when": sw})
                      for sw in ({}, {"distance_traveled_m": 0}, {"lateral_speed_lte": -1}, {"down_speed_gte": True},
                                 {"target_distance_lte": "42"}, {"destination": "hidden"})),
                    ("get_changes", {"cursor": "bad"}),
                    ("get_ship_log", {"limit": 0}),
                    ("get_achievements", {"view": "all"}),
                    ("look_at", {"token": "a" * 32, "x": 1.2, "y": 0.5}),
                    ("look_at", {"token": "a" * 32, "x": 0.5, "y": -0.1}),
                    ("look_at", {"token": "a" * 32}),
                    ("look_at", {"token": "a" * 32, "x": 0.5}),
                    ("look_at", {"token": "a" * 32, "x": 0.5, "y": 0.5, "right_deg": 0}),
                    ("look_at", {"token": "a" * 32, "x": 0.5, "up_deg": 5}),
                    ("look_at", {"token": "a" * 32, "right_deg": 181}),
                    ("look_at", {"token": "a" * 32, "up_deg": -91}),
                    ("observe", {"show_hidden": True}),
                    ("explore", {"token": "a" * 32, "action": "move", "duration_ms": 7001}),
                    ("explore", {"token": "a" * 32, "action": "wait", "right": 1}),
                    ("pilot", {"token": "a" * 32, "action": "autopilot", "forward": 1}),
                    ("sequence", {"token": "a"*32, "steps": []}),
                    ("sequence", {"token": "a"*32, "steps": [dict(action="wait", duration_ms=50)]*9}),
                    ("sequence", {"token": "a"*32, "steps": [dict(action="steer", duration_ms=3001)]*2}),
                    ("sequence", {"token": "a"*32, "steps": [dict(action="interact", duration_ms=100)]}),
                    ("sequence", {"token": "a"*32, "steps": [dict(action="wait", duration_ms=100, up=1)]}),
                    ("sequence", {"token": "a"*32, "steps": [dict(action="move", duration_ms=80, extra=True)]}),
                    ("sequence", {"token": "a"*32, "steps": [dict(action="boost", duration_ms=55, up=1.1)]}),
                    ("sequence", {"token": "a"*32, "steps": [dict(action="wait", duration_ms=500)], "audio": True}),
                    *(("sequence", {"token": "a"*32, "steps": [dict(action="wait", duration_ms=500)],
                                    "stop_on": events}) for events in ([], ["blocked", "blocked"], ["damaged","secret"])),
                    ("start_recording", {"token": "a"*32, "fps": 60}),
                    ("start_recording", {"token": "a"*32, "width": 961}),
                    ("start_recording", {"token": "a"*32, "seconds": 181}),
                    ("stop_recording", {"recording_id": "../other"}),
                    ("read_recording", {"recording_id": "c"*32, "part": -1}),
                    ("advance_until", {"token": "a"*32, "event": "hidden"}),
                    ("advance_until", {"token": "a"*32, "event": "landed", "frames": 2}),
                    ("advance_until", {"token": "a"*32, "event": "landed", "frames": 4, "width": None}),
                    ("listen", {"token": "a"*32, "duration_ms": 1999}),
                    ("listen", {"token": "a"*32, "duration_ms": 10001}),
                    ("dialogue_until_choice", {"token": "a"*32, "max_pages": 21}),
                    ("dialogue_until_choice", {"token": "a"*32, "max_pages": 0}),
                    ("replay_recent", {"seconds": 11}),
                    ("replay_recent", {"frames": 9}),
                    ("get_last_moments", {"end_offset_ms": 10000}),
                    ("get_last_moments", {"end_offset_ms": -1}),
                    ("scout", {"token": "a"*32, "action": "burst", "interval_ms": 149}),
                    ("scout", {"token": "a"*32, "action": "burst", "max_photos": 9}),
                    ("scout", {"token": "a"*32, "action": "burst", "width": 720}),
                    ("scout", {"token": "a"*32, "action": "photo", "launch": True}),
                    ("explore", {"token": "a"*32, "action": "hold", "audio": True}),
                    ("look_at", {"token": "a"*32, "right_deg": 50, "duration_ms": 2000}),
                    ("look_at", {"token": "a"*32, "up_deg": 5, "motion": "smooth", "duration_ms": 499}),
                    ("look_at", {"token": "a"*32, "up_deg": 5, "frames": 3, "width": None}),
                    ("pause_game", {"token": "a"*32, "action": "quit"}),
                    ("pause_game", {"action": "meditate"}),
                    ("pause_game", {"token": "a"*32, "action": "meditate", "force": True}),
                    ("explore", {"token": "a"*32, "action": "meditate"}),
                    ("scout", {"token": "a" * 32, "action": "warp"}),
                    ("start_expedition", {"token": "a" * 32, "action": "reset"}),
                    ("view_screen", {"width": 5000}),
                    ("dialogue", {"action": "choose", "token": "a" * 32}),
                    ("dialogue", {"action": "advance", "token": "b" * 32, "option": 1}),
                    ("dialogue", {"action": "choose", "token": "b" * 32, "option": 0}),
                ):
                    with self.subTest(tool=name, parameters=args):
                        self.assertTrue((await session.call_tool(name, args)).isError)
