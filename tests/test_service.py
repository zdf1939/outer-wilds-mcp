"""Service ownership, secret boundaries and restart behaviour without external access."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, call, patch
import venv

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import endpoint
import service
import tunnel


class ServiceTests(unittest.TestCase):
    def setUp(self):
        self.base = Path(self.enterContext(tempfile.TemporaryDirectory()))
        for module, key, filename in (
                (service, "KEY_FILE", "mcp.key"), (endpoint, "KEY_FILE", "mcp.key"),
                (tunnel, "IDENTITY", "identity"), (tunnel, "HEALTH", "health.url"),
                (tunnel, "STOP", "tunnel.stop"),
        ):
            self.enterContext(patch.object(module, key, self.base / filename))
        self.enterContext(patch.object(tunnel, "PRIVATE", self.base))

    def test_configure_once_and_no_replacement(self):
        one = "tunnel_" + "x" * 32
        with self.assertRaises(ValueError):
            service.configure("bad")
        self.assertFalse(tunnel.IDENTITY.exists())
        service.configure(one)
        service.configure(one)
        with self.assertRaises(ValueError):
            service.configure("tunnel_" + "z" * 32)
        self.assertEqual(tunnel.IDENTITY.read_text(), one)

    def test_start_reuses_server_and_credential(self):
        with patch.object(tunnel, "process_for", return_value=True), patch.object(tunnel, "spawn") as spawn, \
                patch.object(service, "server_ready", return_value=True):
            service.start()
            key = service.local_key()
            self.assertEqual(len(key), 64)
            service.start()
            self.assertEqual(service.local_key(), key)
            spawn.assert_not_called()

    def test_secrets_not_in_arguments_or_server_environment(self):
        ident = "tunnel_" + "x" * 32
        service.configure(ident)
        service.KEY_FILE.write_text("a" * 64)
        with patch.dict(tunnel.os.environ, {"CONTROL_PLANE_API_KEY": "test-only-secret", "MCP_EXTRA_HEADERS": "ignored",
                                            "CONTROL_PLANE_TUNNEL_ID": "unrelated"}):
            args, env = tunnel.tunnel_command()
            for value in (ident, "test-only-secret", service.local_key()):
                self.assertNotIn(value, " ".join(args))
                self.assertNotIn(value, str(tunnel.environment()))
            self.assertNotIn("MCP_EXTRA_HEADERS", env)
            self.assertEqual(env["CONTROL_PLANE_TUNNEL_ID"], ident)
            self.assertEqual(env["OUTER_WILDS_AUTH"], "Bearer " + service.local_key())
            self.assertEqual(args.count("Authorization:env:OUTER_WILDS_AUTH"), 2)
            self.assertIn("127.0.0.1:0", args)
            # In v0.0.23 --log.level requires an explicit structured format.
            self.assertEqual(args[args.index("--log.format") + 1], "json")
            self.assertEqual(args[args.index("--log.level") + 1], "warn")

    def test_no_proxy_no_redirect_and_restricted_health(self):
        self.assertIsNone(tunnel.NoRedirect().redirect_request("http://example.invalid"))
        with patch.object(tunnel.LOCAL, "open") as opened:
            for text in ("http://localhost:1", "http://example.invalid", "http://127.0.0.1:9/private", "file:///tmp"):
                tunnel.HEALTH.write_text(text)
                self.assertFalse(tunnel.ready())
            opened.assert_not_called()
            tunnel.HEALTH.write_text("http://127.0.0.1:12345/")
            response = opened.return_value.__enter__.return_value
            response.read.return_value = b'{"ready":true}'
            self.assertTrue(tunnel.ready())
            response.read.return_value = b'{"ready":false}'
            self.assertFalse(tunnel.ready())

    def test_process_must_match_identity_path_endpoint_and_profile(self):
        p = Mock()
        p.is_running.return_value = True
        p.create_time.return_value = 100
        p.exe.return_value = str(tunnel.EXE)
        p.cmdline.return_value = [str(tunnel.EXE), "run", "--mcp.server-url", endpoint.URL, "--health.url-file",
                                  str(tunnel.HEALTH)]
        self.assertTrue(tunnel.matches("tunnel", p, 100))
        self.assertFalse(tunnel.matches("tunnel", p, 200))
        p.cmdline.return_value[-1] = "somewhere-else"
        self.assertFalse(tunnel.matches("tunnel", p, 100))
        p.cmdline.return_value = [sys.executable, tunnel.SERVER, "--http"]
        self.assertFalse(tunnel.matches("server", p, 100))
        p.exe.return_value = sys.executable
        self.assertTrue(tunnel.matches("server", p, 100))
        self.assertFalse(tunnel.matches("watch", p, 100))
        p.cmdline.return_value = [sys.executable, tunnel.SERVICE, "watch"]
        self.assertTrue(tunnel.matches("watch", p, 100))

    def test_client_backoff_budget_and_reset(self):
        self.assertEqual([tunnel.backoff(i, 2)[1] for i in range(7)], [1, 2, 4, 8, 16, 30, None])
        self.assertEqual(tunnel.backoff(5, 60), (1, 1))

    def test_manual_stop_prevents_supervisor_start(self):
        tunnel.STOP.write_text("stop")
        with patch.object(tunnel, "spawn") as spawn, patch.object(tunnel, "terminate") as terminate:
            tunnel.supervise()
            spawn.assert_not_called()
            terminate.assert_called_once_with("tunnel")

    def test_reconnect_is_left_to_live_process(self):
        with patch.object(tunnel, "process_for", return_value=Mock()), \
                patch.object(tunnel, "wait_or_stop", return_value=True), \
                patch.object(tunnel, "terminate") as terminate, patch.object(tunnel, "spawn") as spawn:
            tunnel.supervise()
            spawn.assert_not_called()
            terminate.assert_called_once_with("tunnel")

    def test_stalled_idle_client_replaced_by_supervisor(self):
        live = Mock(pid=1)
        live.is_running.side_effect = [True, True, True, False]
        replacement = Mock(pid=2)
        replacement.poll.return_value = None
        def current(_):
            return live if live.is_running.call_count < 4 else None
        stale = tunnel.guard.Sample(180, True, False, False)
        with patch.object(tunnel, "verified_client"), patch.object(tunnel, "process_for", side_effect=current), \
                patch.object(tunnel, "tunnel_command", return_value=([], {})), \
                patch.object(tunnel, "spawn", return_value=replacement) as spawn, \
                patch.object(tunnel, "terminate") as terminate, \
                patch.object(tunnel.guard, "snapshot", return_value=stale), \
                patch.object(tunnel.time, "monotonic", side_effect=[0,16,24,32,33,34]), \
                patch.object(tunnel, "wait_or_stop", side_effect=[False,False,False,False,True]):
            tunnel.supervise()
        spawn.assert_called_once_with("tunnel", [], {})
        self.assertEqual(terminate.call_args_list, [call("tunnel"), call("tunnel")])
        journal, = self.base.glob("watch-*.jsonl")
        self.assertEqual([json.loads(s)["event"] for s in journal.read_text().splitlines()],
                         ["adopted","poll_stalled","exited","started","stopped"])

    def test_repeated_exits_are_bounded_and_stale_health_is_discarded(self):
        tunnel.HEALTH.write_text("http://127.0.0.1:12345")

        def launch(name, args, env):
            self.assertEqual(name, "tunnel")
            self.assertEqual(tunnel.HEALTH.read_bytes(), b"")
            tunnel.HEALTH.write_text("http://127.0.0.1:45678")
            process = Mock(returncode=1)
            process.poll.return_value = 1
            return process

        with patch.object(tunnel, "verified_client"), patch.object(tunnel, "process_for", return_value=None), \
                patch.object(tunnel, "tunnel_command", return_value=([], {"token": "never-log-this"})), \
                patch.object(tunnel, "spawn", side_effect=launch) as spawn, \
                patch.object(tunnel, "wait_or_stop", return_value=False) as wait:
            tunnel.supervise()
        self.assertEqual(spawn.call_count, 7)
        self.assertEqual(wait.call_args_list, [call(delay) for delay in (1, 2, 4, 8, 16, 30)])
        journal, = self.base.glob("watch-*.jsonl")
        events = journal.read_text(encoding="ascii")
        self.assertNotIn("never-log-this", events)
        self.assertEqual(json.loads(events.splitlines()[-1])["event"], "budget_exhausted")

    def test_manual_stop_while_backing_off_cannot_spawn_again(self):
        client = Mock(returncode=1)
        client.poll.return_value = 1

        def stop(delay):
            self.assertEqual(delay, 1)
            tunnel.STOP.write_text("stop")
            return True

        with patch.object(tunnel, "verified_client"), patch.object(tunnel, "process_for", return_value=None), \
                patch.object(tunnel, "tunnel_command", return_value=([], {})), \
                patch.object(tunnel, "spawn", return_value=client) as spawn, \
                patch.object(tunnel, "wait_or_stop", side_effect=stop), \
                patch.object(tunnel, "terminate") as terminate:
            tunnel.supervise()
        spawn.assert_called_once()
        terminate.assert_called_once_with("tunnel")

    def test_stop_marks_disabled_before_wait_and_leaves_game_open(self):
        watcher = Mock()
        watcher.wait.side_effect = lambda timeout: self.assertTrue(tunnel.STOP.exists())
        with patch.object(tunnel, "process_for", return_value=watcher), \
                patch.object(tunnel, "terminate") as terminate:
            service.stop()
        watcher.wait.assert_called_once()
        self.assertEqual(terminate.call_args_list, [call("tunnel"), call("server")])

    def test_ready_requires_managed_process_and_exact_tool_set(self):
        with patch.object(tunnel, "process_for", return_value=None) as owned, \
                patch.object(service, "request") as request:
            self.assertFalse(service.server_ready())
            request.assert_not_called()
            owned.return_value = Mock()
            tools = [{"name": name} for name in service.TOOLS]
            for bad in (tools[:-1], tools + tools[:1], tools[:-1] + tools[:1], [{"name": "other"}]):
                request.return_value = {"tools": bad}
                self.assertFalse(service.server_ready())
            request.return_value = {"tools": tools}
            self.assertTrue(service.server_ready())
            request.assert_called_with("tools/list", {})

    def test_command_line_starts_managed_stack_and_propagates_failure(self):
        # Run the real launcher in a path with spaces, from a different cwd.
        # Stub only the backend so a regression cannot launch a game or tunnel.
        home = self.base / "Outer Wilds"
        home.mkdir()
        exe = home / "start-outer-wilds-mcp.cmd"
        shutil.copyfile(service.BASE / exe.name, exe)
        venv.EnvBuilder(with_pip=False).create(home / ".runtime" / "venv")
        (home / "service.py").write_text(
            'import os, sys\nfrom pathlib import Path\n'
            'Path(__file__).with_suffix(".seen").write_text(" ".join(sys.argv[1:]))\n'
            'sys.exit(int(os.environ["TEST_RC"]))\n', encoding="ascii"
        )
        for code, expected in ((0, 0), (12, 1)):
            completed = subprocess.run(
                [os.environ["COMSPEC"], "/d", "/c", str(exe)], cwd=self.base, input=b"\r\n",
                capture_output=True, timeout=15, env={**tunnel.environment(), "TEST_RC": str(code)}
            )
            self.assertEqual(completed.returncode, expected, completed.stderr)
            marker = home / "service.seen"
            self.assertEqual(marker.read_text(), "play")
            marker.unlink()

    def test_already_running_game_requires_a_matching_version(self):
        app = Mock(info={"name": "OuterWilds.exe", "exe": str(self.base / "game/OuterWilds.exe")})
        ready = dict(server_version=service.VERSION, bridge_version=service.VERSION, game_ready=True)
        with patch.object(service, "PRIVATE", self.base), \
                patch.object(service.psutil, "process_iter", return_value=[app]), \
                patch.object(service, "game_status", return_value=ready) as status, \
                patch.object(service.time, "sleep", side_effect=AssertionError("unexpected restart wait")), \
                patch.object(service.subprocess, "run") as run:
            service.play()
            for field in ("server_version", "bridge_version"):
                status.return_value = {**ready, field: "old", "game_ready": False}
                with self.assertRaisesRegex(RuntimeError, "version"):
                    service.play()
            run.assert_not_called()

    def test_transient_load_and_play_failure(self):
        with patch.object(service.psutil, "process_iter", return_value=[]), \
                patch.object(service.subprocess, "run") as run, patch.object(service.time, "sleep"), \
                patch.object(service, "game_status") as status:
            run.return_value.returncode = 1
            with self.assertRaisesRegex(RuntimeError, "launch failed"):
                service.play()
            status.assert_not_called()
            run.return_value.returncode = 0
            status.side_effect = [{"game_ready": False}, dict(server_version=service.VERSION,
                                  bridge_version=service.VERSION, game_ready=True)]
            service.play()
            self.assertEqual(status.call_count, 2)
            self.assertEqual(run.call_args.args[0][-1], str(service.BASE / "play.ps1"))
            self.assertNotIn("CONTROL_PLANE_API_KEY", run.call_args.kwargs["env"])

    def test_foreign_game_is_never_restarted(self):
        app = Mock(info={"name": "OuterWilds.exe", "exe": "D:/other/OuterWilds.exe"})
        with patch.object(service.psutil, "process_iter", return_value=[app]), \
                patch.object(service.subprocess, "run") as run:
            with self.assertRaises(RuntimeError):
                service.play()
            run.assert_not_called()
