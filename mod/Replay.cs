using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace OuterWildsMCP
{
    // Session-local only. A hold compresses the timeline. A human takeover
    // invalidates the rolling recording, and a title/profile change clears both.
    internal sealed class Replay
    {
        private const int Window = 10000;
        private sealed class Frame
        {
            public int Time;
            public string Jpeg;
        }
        private readonly List<Frame> frames = new List<Frame>();
        private Frame[] previous;
        private short[] previousSound;
        private int previousEnd, previousEvent;
        private GameSound tap;
        private object profile;
        private bool active, dead;
        private int deathAt = -1;
        private float tick, retryAt;
        private double elapsed;
        internal int Now => (int)elapsed;
        internal bool Recording => active;
        internal GameSound Mixer => Ready ? tap : null;
        internal event Action<string> BeforeReset;
        private bool HasLast => previous != null || deathAt >= 0;
        private bool Ready => tap && tap.Available;

        public void Clear()
        {
            Reset();
            previous = null;
            previousSound = null;
            dead = false;
        }

        public void Reset()
        {
            BeforeReset?.Invoke(deathAt >= 0 ? "death" : "interrupted");
            if (deathAt >= 0) Seal();
            active = false;
            if (tap) { tap.Record(false); Object.Destroy(tap); }
            tap = null;
            retryAt = 0;
            frames.Clear();
            elapsed = 0;
        }

        public void Death(DeathType ignored)
        {
            if (dead) return;
            dead = true;
            if (active && Now > 0) deathAt = Now;
        }

        private short[] Tail(int ms)
        {
            if (!Ready) return null;
            var end = tap.Cursor;
            return tap.Copy(end - (long)ms * GameSound.PerMs, end);
        }

        private void Seal()
        {
            previousEnd = Now;
            previousEvent = deathAt;
            previous = frames.ToArray();
            previousSound = Tail(Math.Min(Window, Now));
            deathAt = -1;
        }

        public long BeginSound(Controls pad)
        {
            try
            {
                Tick(pad);
                return active && Ready ? tap.Cursor : -1;
            }
            catch (Exception) { Reset(); return -1; }
        }

        public string Sound(long start, int limit, out int ms, out string status)
        {
            var data = start >= 0 && Ready ? tap.Copy(start, start + limit * GameSound.PerMs) : null;
            return GameSound.Encode(data, out ms, out status);
        }

        public void Tick(Controls pad)
        {
            var scene = LoadManager.GetCurrentScene();
            var manager = StandaloneProfileManager.SharedInstance;
            var current = manager != null && manager.isInitialized ? manager.currentProfile : null;
            if (scene == OWScene.TitleScreen || (current != null && !ReferenceEquals(current, profile)))
            {
                if (active || tap || HasLast || frames.Count > 0) Clear();
                profile = current;
            }
            bool playing = (scene == OWScene.SolarSystem || scene == OWScene.EyeOfTheUniverse) &&
                current != null && PlayerData.IsLoaded() && LateInitializerManager.isDoneInitializing &&
                Locator.GetPlayerController() && !OWTime.IsPaused(OWTime.PauseType.Loading);
            float now = Time.realtimeSinceStartup;
            if (active) elapsed += Math.Max(0, now - tick) * 1000.0;
            tick = now;
            if (!playing || !pad.Owned || !pad.CanCapture)
            {
                if (active || tap || frames.Count > 0) Reset();
                return;
            }
            if (PlayerState.IsDead()) Death(default(DeathType));
            if (dead && (deathAt < 0 || Now - deathAt >= 1000))
            {
                if (deathAt >= 0) Reset();
                if (PlayerState.IsDead()) return;
                dead = false;
            }
            if (pad.Held)
            {
                if (active && tap) tap.Record(false);
                active = false;
                return;
            }
            if (!Ready && now >= retryAt)
            {
                if (tap) { tap.Record(false); Object.Destroy(tap); }
                retryAt = now + 1f;
                tap = GameSound.StartTap();
                if (tap) tap.Record(true);
            }
            if (!active && Ready) tap.Record(true);
            active = true;
            while (frames.Count > 0 && frames[0].Time < Now - Window) frames.RemoveAt(0);
        }

        internal void Capture(Controls pad)
        {
            if (!active || !pad.Owned || !pad.CanCapture || pad.Held ||
                (frames.Count > 0 && Now - frames[frames.Count - 1].Time < 250)) return;
            var jpeg = GameView.Capture(640);
            if (jpeg != null) frames.Add(new Frame { Time = Now, Jpeg = jpeg });
        }

        internal void Attach(JObject state)
        {
            state["recent_ms"] = Math.Min(Window, Now);
            state["last_moments_available"] = HasLast;
        }

        internal object Read(JObject req)
        {
            bool last = (string)req["source"] == "last";
            bool sealedClip = last && deathAt < 0;
            int offset = (int)req["end_offset_ms"], count = (int)req["frames"], seconds = (int)req["seconds"];
            if (count < 1 || count > 8 || offset < 0 || offset >= Window || seconds < 1 || seconds > 10)
                return new { status = "invalid_input" };
            int end = sealedClip ? previousEnd : Now;
            int available = last && !HasLast ? 0 : Math.Min(Window, end);
            if (available <= offset || profile == null) return new { status = "no_replay", available_ms = available };
            int duration = Math.Min(seconds * 1000, available - offset);
            int start = end - offset - duration;
            var source = sealedClip ? previous : frames.ToArray();
            var selected = source.Where(f => f.Time >= start && f.Time <= end - offset).ToArray();
            string wav = null, audioStatus = null;
            int audioMs = 0;
            if ((bool)req["audio"])
            {
                var samples = sealedClip ? previousSound : Tail(available);
                if (samples != null)
                {
                    int stop = Math.Max(0, samples.Length - offset * GameSound.PerMs);
                    int begin = Math.Max(0, stop - duration * GameSound.PerMs);
                    var cut = new short[stop - begin];
                    Array.Copy(samples, begin, cut, 0, cut.Length);
                    samples = cut;
                }
                wav = GameSound.Encode(samples, out audioMs, out audioStatus);
            }
            var images = new JArray();
            int n = Math.Min(count, selected.Length);
            for (int i = 0; i < n; i++)
            {
                var f = selected[n == 1 ? selected.Length - 1 : i * (selected.Length - 1) / (n - 1)];
                images.Add(JObject.FromObject(new { ms = f.Time - start, jpeg = f.Jpeg }));
            }
            int marker = (sealedClip ? previousEvent : deathAt) - start;
            return new {
                status = images.Count == 0 && wav == null ? "no_media" : "ok",
                source = (string)req["source"], available_ms = available, duration_ms = duration, end_offset_ms = offset,
                death_ms = last && marker >= 0 && marker <= duration ? (int?)marker : null,
                finalizing = last && !sealedClip, frames = images, wav, audio_ms = audioMs, audio_status = audioStatus
            };
        }
    }
}
