"""Compile real log/achievement filters with an in-memory test game on PowerShell 7."""
import json
from pathlib import Path
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = r"""
$ErrorActionPreference='Stop'
$refs=@((Get-ChildItem "$PSHOME/ref/*.dll").FullName) + "$PSHOME/Newtonsoft.Json.dll"
Add-Type -Path './mod/ShipLog.cs','./mod/AchievementLog.cs','./tests/ObservationFixture.cs' `
    -ReferencedAssemblies $refs -CompilerOptions '/nowarn:1701,1702'
[ObservationFixture]::Records().ToString([Newtonsoft.Json.Formatting]::None)
[ObservationFixture]::Platform().ToString([Newtonsoft.Json.Formatting]::None)
"""


class GameFilterTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        output = subprocess.check_output(
            ["pwsh", "-NoProfile", "-NonInteractive", "-Command", SCRIPT], cwd=ROOT, timeout=30, encoding="utf-8"
        )
        cls.log, cls.ach = map(json.loads, output.splitlines())

    def test_only_displayable_records_with_revealed_links(self):
        page = self.log["log"]
        self.assertEqual(len(page["entries"]), 2)
        self.assertNotIn("secret", json.dumps(page))
        home, clue = page["entries"]
        self.assertTrue(home["more_to_explore"])
        self.assertTrue(clue["rumored"])
        self.assertFalse(clue["more_to_explore"])
        self.assertEqual(clue["facts"], ["text-hint"])
        self.assertEqual(clue["links_from"], [{"source": "entry-A", "clue": "text-hint"}])
        self.assertEqual(self.log["firstPage"]["next_offset"], 1)
        self.assertIsNone(page["next_offset"])

    def test_incremental_reads_are_ordered_independent_and_filtered(self):
        self.assertEqual(self.log["log"]["cursor"], self.log["same"]["cursor"])
        self.assertEqual(self.log["same"]["changes"], [])
        self.assertEqual(self.log["added"], self.log["addedAgain"])
        facts = self.log["added"]["changes"]
        self.assertEqual([f["text"] for f in facts], ["text-earlier", "text-later"])
        self.assertEqual([f["source"] for f in facts], ["entry-A", None])
        self.assertNotIn("secret", json.dumps(facts))

    def test_old_cursor_and_profile_boundary(self):
        for key in ("old", "other"):
            self.assertEqual(self.log[key]["status"], "cursor_expired")
            self.assertNotIn("changes", self.log[key])

    def test_log_hidden_while_unloading_or_without_profile(self):
        for key in ("unloading", "missing"):
            self.assertEqual(self.log[key], {"status": "log_unavailable"})

    def test_initial_unlocks_are_not_new_notifications(self):
        self.assertEqual(self.ach["empty"], {})
        self.assertEqual(self.ach["initial"]["unknown"], 1)
        self.assertEqual(self.ach["initial"]["count"], 1)
        self.assertEqual(self.ach["visible"]["count"], 2)
        self.assertEqual(self.ach["offline"]["status"], "steam_unavailable")

    def test_batching_and_history_never_name_unconfirmed_triggers(self):
        first, second = self.ach["batch"], self.ach["again"]
        self.assertEqual((len(first["notifications"]), first["notifications_pending"]), (3, 2))
        self.assertEqual((len(second["notifications"]), second["notifications_pending"]), (2, 0))
        self.assertEqual(self.ach["done"], {})
        entries = self.ach["history"]["entries"]
        self.assertEqual(entries, first["notifications"] + second["notifications"])
        self.assertEqual([e["sequence"] for e in entries], [1, 2, 3, 4, 5])
        self.assertEqual([e["name"] for e in entries], [None, "name:key2", None, None, None])
        self.assertEqual(entries[1]["source"], "observed_unlock")
        self.assertTrue(all(e["source"] == "game_trigger" for e in entries if not e["steam_confirmed"]))

    def test_history_clears_even_during_profile_switch(self):
        self.assertEqual(self.ach["switching"]["entries"], [])
        self.assertEqual(self.ach["next"]["entries"], [])
