using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    // A passive tap on this player's Unity mix. Never modifies samples or accesses a device.
    public sealed class GameSound : MonoBehaviour
    {
        private const int Rate = 16000;
        private readonly object gate = new object();
        internal const int PerMs = Rate * 2 / 1000;
        private readonly short[] samples = new short[12000 * PerMs];
        private int sourceRate, phase, window;
        private long count;
        private float left, right;
        private AudioListener listener;
        private bool enabledTap;
        internal bool Available => listener && listener.isActiveAndEnabled;
        internal long Cursor { get { lock (gate) return count; } }
        internal void Record(bool active)
        {
            lock (gate)
            {
                enabledTap = active;
                if (!active) { left = right = 0; phase = window = 0; }
            }
        }

        internal static GameSound StartTap()
        {
            var source = FindObjectsOfType<AudioListener>().FirstOrDefault(item => item.isActiveAndEnabled);
            if (!source || AudioSettings.outputSampleRate < Rate) return null;
            var tap = source.gameObject.AddComponent<GameSound>();
            tap.listener = source;
            tap.sourceRate = AudioSettings.outputSampleRate;
            return tap;
        }

        // Unity audio thread. No Unity API, allocations or file I/O.
        private void OnAudioFilterRead(float[] data, int channels)
        {
            if (channels != 2) return;
            lock (gate)
            {
                if (!enabledTap) return;
                for (int i = 0; i + 1 < data.Length; i += 2)
                {
                    left += data[i];
                    right += data[i+1];
                    window++;
                    phase += Rate;
                    if (phase < sourceRate) continue;
                    phase -= sourceRate;
                    Emit(left / window);
                    Emit(right / window);
                    left = right = 0;
                    window = 0;
                }
            }
        }

        private void Emit(float sample)
        {
            int value = (int)(Math.Max(-1f, Math.Min(1f, sample)) * 32767);
            samples[count++ % samples.Length] = (short)value;
        }

        internal short[] Copy(long from, long end)
        {
            lock (gate)
            {
                from = Math.Max(Math.Max(0, count - samples.Length), from);
                int length = (int)Math.Max(0, Math.Min(end, count) - from);
                int offset = (int)(from % samples.Length);
                int first = Math.Min(length, samples.Length - offset);
                var data = new short[length];
                Array.Copy(samples, offset, data, 0, first);
                Array.Copy(samples, 0, data, first, length - first);
                return data;
            }
        }

        internal static string Encode(short[] data, out int ms, out string status)
        {
            int count = data?.Length ?? 0;
            ms = count / PerMs;
            status = data == null ? "unavailable" : count == 0 ? "no_samples" :
                data.Any(sample => sample != 0) ? "ok" : "silence";
            if (count == 0) return null;
            using (var buffer = new MemoryStream())
            using (var output = new BinaryWriter(buffer))
            {
                output.Write(0x46464952); // RIFF
                output.Write(36 + count * 2);
                output.Write(0x45564157); // WAVE
                output.Write(0x20746d66); // fmt
                output.Write(16);
                output.Write((short)1);
                output.Write((short)2);
                output.Write(Rate);
                output.Write(Rate * 4);
                output.Write((short)4);
                output.Write((short)16);
                output.Write(0x61746164); // data
                output.Write(count * 2);
                var raw = new byte[count * 2];
                Buffer.BlockCopy(data, 0, raw, 0, raw.Length);
                output.Write(raw);
                return Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length);
            }
        }
    }
}
