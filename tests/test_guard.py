from datetime import datetime, timezone
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import guard


class GuardTests(unittest.TestCase):
    def sample(self, age, proxy=None, active=0, queue=0, sending=0, deadline=10):
        def stamp(n):
            return datetime.fromtimestamp(n, timezone.utc).isoformat()
        payload = dict(ready=True, snapshot_at=stamp(1000), components={
            "control-plane": {"details": {"last_success": stamp(1000-age), "deadline_seconds": deadline}},
            "dispatcher": {"details": {"active": active}}, "queue": {"details": {"depth": queue}},
            "response-delivery": {"details": {"in_progress": sending}},
        })
        health, opener = Mock(), Mock()
        health.read_text.return_value = "http://127.0.0.1:1234"
        opener.open.return_value.__enter__ = Mock(return_value=Mock(read=Mock(return_value=json.dumps(payload))))
        opener.open.return_value.__exit__ = Mock(return_value=False)
        with patch.object(guard, "proxy_started", return_value=proxy), patch.object(guard.time, "time", return_value=1000):
            return guard.snapshot(100, health, opener)

    def test_ready_but_stalled_and_proxy_rotation(self):
        self.assertIsNone(self.sample(4, 90).reason)
        self.assertIsNone(self.sample(68, deadline=35).reason)
        self.assertEqual(self.sample(68).reason, "poll_stalled")
        self.assertEqual(self.sample(4, 800).reason, "proxy_restarted")

    def test_confirm_idle_and_cooldown_between_children(self):
        g = guard.TunnelGuard()
        idle = self.sample(4, 900)
        for i, sample in enumerate([idle, idle, self.sample(4, 900, active=1), idle,
                                    self.sample(4, 900, queue=1), idle, self.sample(4, 900, sending=1),
                                    idle, None, idle, idle]):
            self.assertIsNone(g.check(16 + i*8, sample))
        self.assertEqual(g.check(104, idle), "proxy_restarted")
        g.reset(110)
        for now in range(126, 284, 8):
            self.assertIsNone(g.check(now, idle))
        for now in (285, 293):
            self.assertIsNone(g.check(now, idle))
        self.assertEqual(g.check(301, idle), "proxy_restarted")

    def test_invalid_health_url_never_fetched(self):
        health, opener = Mock(), Mock()
        health.read_text.return_value = "http://example.com:1234"
        self.assertIsNone(guard.snapshot(100, health, opener))
        opener.open.assert_not_called()
