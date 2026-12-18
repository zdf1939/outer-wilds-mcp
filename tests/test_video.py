"""Run the actual private video writer and encoder on synthetic media."""
import base64
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import imageio_ffmpeg

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = r"""
$ErrorActionPreference='Stop'
$refs=@((Get-ChildItem "$PSHOME/ref/*.dll").FullName) + "$PSHOME/Newtonsoft.Json.dll"
$fixture = @"
namespace OuterWildsMCP {
    internal static class GameSound { internal const int PerMs = 32; }
    public static class VideoTest {
        public static string Run(string root, string program) {
            var v = new VideoFile(root, program, 320, 10, 1);
            var image = File.ReadAllBytes(Path.Combine(root, "test.jpg"));
            v.Push(0, image, null);
            v.Push(400, image, new short[12800]);
            v.Push(1000, null, new short[19200], "limit");
            var folder = Path.Combine(root, v.Id);
            if (!SpinWait.SpinUntil(() => !v.Busy && !File.Exists(Path.Combine(folder, "input.pcm")) &&
                !File.Exists(Path.Combine(folder, "input.mjpg")), 15000)) throw new TimeoutException();
            return new JArray(v.Describe(), v.Describe(0), v.Describe(1)).ToString(Newtonsoft.Json.Formatting.None);
        }
    }
}
"@
Add-Type -TypeDefinition ((Get-Content -Raw ./mod/VideoFile.cs) + $fixture) -ReferencedAssemblies $refs -CompilerOptions '/nowarn:1701,1702'
[OuterWildsMCP.VideoTest]::Run($env:OW_VIDEO_TEST, $env:OW_ENCODER_TEST)
"""


class VideoTests(unittest.TestCase):
    def test_frame_padding_private_files_and_chunk_digest(self):
        encoder = imageio_ffmpeg.get_ffmpeg_exe()
        with tempfile.TemporaryDirectory() as tmp:
            subprocess.run([encoder, "-loglevel", "error", "-f", "lavfi", "-i", "color=size=320x200",
                            "-frames:v", "1", str(Path(tmp) / "test.jpg")], check=True, timeout=10)
            output = subprocess.check_output(
                ["pwsh", "-NoProfile", "-NonInteractive", "-Command", SCRIPT], cwd=ROOT,
                env=dict(os.environ, OW_VIDEO_TEST=tmp, OW_ENCODER_TEST=encoder), timeout=30, encoding="utf-8")
            meta, chunk, invalid = json.loads(output)
            self.assertEqual(meta["status"], "ready")
            self.assertEqual((meta["frames"], meta["repeated_frames"]), (10, 8))
            self.assertEqual((meta["duration_ms"], meta["audio_ms"]), (1000, 1000))
            self.assertEqual(invalid["status"], "invalid_part")
            folder = Path(tmp) / meta["recording_id"]
            self.assertEqual({p.name for p in folder.iterdir()}, {"recording.mp4", "video.json"})
            movie = folder / "recording.mp4"
            data = base64.b64decode(chunk["blob"], validate=True)
            self.assertEqual(movie.read_bytes(), data)
            self.assertEqual(len(data), meta["size_bytes"])
            self.assertEqual(hashlib.sha256(data).hexdigest(), meta["sha256"])
            subprocess.run([encoder, "-loglevel", "error", "-xerror", "-i", str(movie),
                            "-f", "null", "-"], check=True, timeout=10)
