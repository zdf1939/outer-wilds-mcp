"""Apply controlled inputs to the compiled mod's real motion detector."""
import json
from pathlib import Path
import subprocess
import unittest

SCRIPT = """
$ErrorActionPreference='Stop'
$refs=@((Get-ChildItem "$PSHOME/ref/*.dll").FullName) + "$PSHOME/Newtonsoft.Json.dll"
Add-Type -Path './mod/BodyMotion.cs','./tests/MotionFixture.cs' -ReferencedAssemblies $refs -CompilerOptions '/nowarn:1701,1702'
[MotionFixture]::Play().ToString([Newtonsoft.Json.Formatting]::None)
"""


class MotionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.state = json.loads(subprocess.check_output(
            ["pwsh", "-NoProfile", "-NonInteractive", "-Command", SCRIPT],
            cwd=Path(__file__).resolve().parents[1], timeout=30, encoding="utf-8"))

    def test_short_step_jump_and_fall(self):
        s = self.state
        self.assertIsNone(s["step"])
        self.assertEqual(s["fall"], "airborne")
        self.assertIsNone(s["jump"])
        self.assertTrue(s["intent"])
        self.assertEqual(s["air"]["velocity_mps"]["up"], -5)
        self.assertEqual(s["landing"]["last_landing_down_mps"], 5)
        self.assertIsNone(s["lost"]["velocity_mps"])

    def test_zoom_detects_obstacles_and_falls_and_fails_closed_on_lost_mode(self):
        s = self.state
        self.assertEqual(s["zoomWall"], "blocked")
        self.assertEqual(s["zoomFall"], "airborne")
        self.assertEqual(s["lostMode"], "body_motion_unavailable")
        self.assertEqual(s["missing"], "body_motion_unavailable")
        self.assertIsNone(s["ship"])

    def test_health_field_and_blockage(self):
        s = self.state
        self.assertEqual([s["hit"], s["gravity"], s["wall"]], ["damaged", "gravity_changed", "blocked"])
        self.assertEqual([e["kind"] for e in s["events"]],
                         ["airborne", "grounded", "damaged", "gravity_changed", "blocked"])
        self.assertEqual(s["events"][2]["detail"]["lost_fraction"], .15)
        self.assertEqual(s["events"][3]["detail"]["degrees"], 90)
