"""Exercise the real C# replay window and the Unity audio callback with deterministic samples."""
import base64
import io
import json
from pathlib import Path
import struct
import subprocess
import unittest
import wave

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = """
$ErrorActionPreference='Stop'
$refs=@((Get-ChildItem "$PSHOME/ref/*.dll").FullName) + "$PSHOME/Newtonsoft.Json.dll"
Add-Type -Path './mod/Replay.cs','./mod/GameSound.cs','./tests/ReplayFixture.cs' -ReferencedAssemblies $refs -CompilerOptions '/nowarn:1701,1702'
[ReplayFixture]::Audio().ToString([Newtonsoft.Json.Formatting]::None)
[ReplayFixture]::Play().ToString([Newtonsoft.Json.Formatting]::None)
"""


class ReplayTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        output = subprocess.check_output(
            ["pwsh", "-NoProfile", "-NonInteractive", "-Command", SCRIPT], cwd=ROOT, timeout=30, encoding="utf-8"
        )
        cls.audio, cls.play = map(json.loads, output.splitlines())

    def test_wrap_downmix_and_passive_capture(self):
        a = self.audio
        self.assertTrue(a["untouched"])
        self.assertEqual(a["Cursor"], 14 * 32000)
        self.assertEqual(a["Length"], 12 * 32000)
        self.assertEqual([a["first"], a["last"]], [int(32767*3/16), -int(32767*14/16)])
        with wave.open(io.BytesIO(base64.b64decode(a["data"]))) as clip:
            self.assertEqual((clip.getframerate(), clip.getnchannels(), clip.getnframes()), (16000, 2, 16000))
            self.assertEqual(struct.unpack("<hh", clip.readframes(1)), (-a["last"], a["last"]))

    def test_held_time_and_slice(self):
        self.assertEqual(self.play["before"], self.play["held"])
        self.assertEqual(self.play["held"]["duration_ms"], 10000)
        self.assertEqual(self.play["earlier"]["duration_ms"], 2200)
        frames = [f["ms"] for f in self.play["earlier"]["frames"]]
        self.assertEqual(len(frames), 8)
        self.assertEqual(frames, sorted(set(frames)))
        self.assertLessEqual(frames[-1], 2200)

    def test_death_finalizes_at_one_second_and_is_profile_scoped(self):
        self.assertTrue(self.play["pending"]["finalizing"])
        last = self.play["last"]
        self.assertFalse(last["finalizing"])
        self.assertEqual(last["death_ms"], 9000)
        self.assertNotIn("cause", last)
        for key in ("released", "other", "title"):
            self.assertEqual(self.play[key]["status"], "no_replay")
