using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace OuterWildsMCP
{
    // No Unity calls on the writer thread. Only files created in a fresh private
    // directory for this take are eligible for cleanup.
    internal sealed class VideoFile
    {
        private sealed class Packet
        {
            internal byte[] Picture;
            internal short[] Samples;
            internal int Index, Ms;
        }

        private readonly Queue<Packet> queue = new Queue<Packet>();
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly int Width, Fps, Limit;
        private readonly string folder, encoder;
        internal volatile string State = "recording";
        internal string Reason { get; private set; }
        private string hash;
        private long bytes;
        private int frames, repeated, sampleCount;
        private const int PartSize = 384 * 1024;
        private const int Rate = GameSound.PerMs;
        internal int Elapsed { get; private set; }
        internal int Scheduled { get; private set; }
        internal bool Busy => State == "recording" || State == "encoding";

        internal VideoFile(string root, string program, int width, int fps, int seconds)
        {
            encoder = program;
            Width = width;
            Fps = fps;
            Limit = seconds * 1000;
            if (!File.Exists(program)) throw new FileNotFoundException();
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
                new DriveInfo(Path.GetPathRoot(root)).AvailableFreeSpace < 768L * 1024 * 1024) throw new IOException();
            folder = Path.Combine(root, Id);
            if (Directory.Exists(folder)) throw new IOException();
            Directory.CreateDirectory(folder);
            new Thread(WriteLoop) { IsBackground = true, Name = "Outer Wilds video writer" }.Start();
        }

        internal void Push(int ms, byte[] jpeg, short[] samples, string end = null)
        {
            if (State != "recording") return;
            ms = Math.Min(Limit, Math.Max(0, ms));
            lock (queue)
            {
                if (queue.Count >= 24) { end = "writer_overrun"; jpeg = null; }
                int index = Math.Min(ms * Fps / 1000, Limit * Fps / 1000 - 1);
                queue.Enqueue(new Packet { Picture = jpeg, Samples = samples, Index = index, Ms = ms });
                if (jpeg != null) Scheduled = index + 1;
                Elapsed = ms;
                if (end != null)
                {
                    Reason = end;
                    State = "encoding";
                }
                Monitor.Pulse(queue);
            }
        }

        private void Picture(Stream file, byte[] jpeg, bool repeat)
        {
            if (file.Length + jpeg.Length > 384L * 1024 * 1024) throw new IOException();
            file.Write(jpeg, 0, jpeg.Length);
            frames++;
            if (repeat) repeated++;
        }

        private void WriteLoop()
        {
            string picture = Path.Combine(folder, "input.mjpg");
            string sound = Path.Combine(folder, "input.pcm");
            byte[] last = null;
            bool ownPicture = false, ownSound = false;
            try
            {
                using (var video = new FileStream(picture, FileMode.CreateNew, FileAccess.Write))
                {
                    ownPicture = true;
                    using (var pcm = new FileStream(sound, FileMode.CreateNew, FileAccess.Write))
                    {
                        ownSound = true;
                        while (true)
                        {
                            Packet part;
                            lock (queue)
                            {
                                while (queue.Count == 0 && State == "recording") Monitor.Wait(queue);
                                if (queue.Count == 0) break;
                                part = queue.Dequeue();
                            }
                            if (part.Picture != null)
                            {
                                while (frames < part.Index) Picture(video, last ?? part.Picture, true);
                                if (frames == part.Index) Picture(video, part.Picture, false);
                                last = part.Picture;
                            }
                            if (part.Samples != null && part.Samples.Length > 0)
                            {
                                var raw = new byte[part.Samples.Length * 2];
                                Buffer.BlockCopy(part.Samples, 0, raw, 0, raw.Length);
                                pcm.Write(raw, 0, raw.Length);
                                sampleCount += part.Samples.Length;
                            }
                            // A lost listener or large drift must not shift all subsequent sound.
                            long expected = part.Ms * Rate * 2L;
                            if (Math.Abs(pcm.Position - expected) > 100 * Rate * 2)
                            {
                                pcm.SetLength(expected);
                                pcm.Position = expected;
                            }
                        }
                        if (last != null)
                            while (frames < (Elapsed * Fps + 999) / 1000) Picture(video, last, true);
                        pcm.SetLength((long)frames * Rate * 2 * 1000 / Fps / 4 * 4);
                    }
                }
                if (frames == 0) { State = "empty"; return; }
                if (!Encode()) { State = "encoder_error"; return; }
                var output = Path.Combine(folder, "recording.mp4");
                using (var file = File.OpenRead(output))
                using (var sha = SHA256.Create())
                {
                    bytes = file.Length;
                    hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
                }
                if (bytes == 0) { State = "encoder_error"; return; }
                var manifest = Describe(null, true);
                manifest["created_utc"] = DateTime.UtcNow.ToString("o");
                File.WriteAllText(Path.Combine(folder,"video.json"),manifest.ToString(Newtonsoft.Json.Formatting.None));
                State = "ready";
            }
            catch (Exception) { State = "storage_error"; }
            finally
            {
                lock (queue) queue.Clear();
                try
                {
                    if (ownPicture) File.Delete(picture);
                    if (ownSound) File.Delete(sound);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private bool Encode()
        {
            var start = new ProcessStartInfo {
                FileName = encoder, WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                Arguments = "-nostdin -hide_banner -loglevel error -n -f mjpeg -framerate " + Fps +
                    " -i input.mjpg -f s16le -ar 16000 -ac 2 -i input.pcm -map_metadata -1" +
                    " -vf pad=ceil(iw/2)*2:ceil(ih/2)*2 -pix_fmt yuv420p -c:v libx264 -threads 3" +
                    " -preset veryfast -crf 19 -c:a aac -b:a 96k -movflags +faststart recording.mp4"
            };
            using (var process = Process.Start(start))
            {
                if (process == null) return false;
                if (process.WaitForExit(180000)) return process.ExitCode == 0;
                process.Kill();
                return false;
            }
        }

        internal JObject Describe(int? part = null, bool final = false)
        {
            var status = final ? "ready" : State;
            var value = JObject.FromObject(new { status, recording_id = Id, fps = Fps, width = Width,
                elapsed_ms = Elapsed, limit_ms = Limit, reason = Reason });
            if (status != "ready") return value;
            int count = (int)((bytes + PartSize - 1) / PartSize);
            value["size_bytes"] = bytes;
            value["parts"] = count;
            value["sha256"] = hash;
            value["frames"] = frames;
            value["repeated_frames"] = repeated;
            value["audio_ms"] = Math.Min(sampleCount / Rate, frames * 1000 / Fps);
            value["duration_ms"] = frames * 1000 / Fps;
            return ReadPart(folder, value, part);
        }

        internal static JObject ReadPart(string folder, JObject value, int? part)
        {
            if (!part.HasValue) return value;
            int count = (int)value["parts"];
            if (part < 0 || part >= count) return new JObject { ["status"] = "invalid_part" };
            long offset = part.Value * (long)PartSize;
            using (var file = File.OpenRead(Path.Combine(folder, "recording.mp4")))
            using (var reader = new BinaryReader(file))
            {
                file.Position = offset;
                var chunk = reader.ReadBytes(PartSize);
                value["part"] = part.Value;
                value["blob"] = Convert.ToBase64String(chunk);
            }
            return value;
        }
    }
}
