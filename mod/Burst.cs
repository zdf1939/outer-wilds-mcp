using System;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    internal sealed partial class Controls
    {
        private ProbeLauncher launcher;
        private int photoLimit, photoWidth;
        private float interval, nextShot;
        private bool launching, pressedShot, reverse, seenFlight;
        internal JArray Photos { get; private set; }
        internal int Taken { get; private set; }

        private bool BeginBurst(JObject req)
        {
            var probe = Locator.GetProbe();
            var tool = Locator.GetToolModeSwapper();
            bool launch = (bool?)req["launch"] == true;
            if (!probe || !tool || tool.GetToolMode() != ToolMode.Probe || !flight.Launcher ||
                !flight.Launcher.IsEquipped() || flight.PhotoMode || probe.IsRetrieving() ||
                probe.IsLaunched() == launch) return false;
            interval = ((int?)req["interval_ms"] ?? 350) / 1000f;
            photoLimit = (int?)req["max_photos"] ?? 8;
            photoWidth = (int?)req["width"] ?? 512;
            if (interval < .15f || interval > 2f || photoLimit < 1 || photoLimit > 8 ||
                photoWidth < 320 || photoWidth > 640) return false;
            reverse = (string)req["camera"] == "reverse";
            launching = launch;
            seenFlight = !launch;
            pressedShot = false;
            nextShot = 0;
            BeginPhotos(photoLimit, photoWidth);
            return true;
        }

        private void BeginPhotos(int limit, int width)
        {
            photoLimit = limit;
            photoWidth = width;
            Taken = 0;
            Photos = new JArray();
            launcher = flight.Launcher;
            launcher.OnTakeSnapshot += OnPhoto;
        }

        internal void ClearPhotos() { Photos = null; }

        private void EndBurst()
        {
            if (launcher) launcher.OnTakeSnapshot -= OnPhoto;
            launcher = null;
        }

        // One native press, then at least one fully released frame. Count only
        // the game's snapshot callbacks. Cooldowns and range still apply.
        private void SampleBurst(float now)
        {
            inputs.Clear();
            var probe = Locator.GetProbe();
            if (!launcher || !launcher.IsEquipped() || !probe || probe.IsRetrieving() ||
                (seenFlight && !probe.IsLaunched()))
            {
                Result = "context_changed";
                releasing = true;
                return;
            }
            if (Taken >= photoLimit || (probe.IsAnchored() && Wants("anchored") && Taken > 0))
            {
                StoppedOn = Taken >= photoLimit ? "max_photos" : "anchored";
                Result = "event_reached";
                releasing = true;
                return;
            }
            if (!launching && !seenFlight && !probe.IsLaunched() && now - started >= .35f)
            {
                Result = "launch_failed";
                releasing = true;
                return;
            }
            if (pressedShot) { pressedShot = false; return; }
            if (launching)
            {
                Button(InputLibrary.toolActionPrimary);
                launching = false;
            }
            else
            {
                if (!probe.IsLaunched() || now < nextShot) return;
                seenFlight = true;
                if (reverse && !launcher.IsReverseCamAvailable())
                {
                    Result = "camera_unavailable";
                    releasing = true;
                    return;
                }
                Button(reverse ? InputLibrary.toolActionSecondary : InputLibrary.toolActionPrimary);
                nextShot = now + interval;
            }
            pressedShot = true;
        }

        private void OnPhoto(RenderTexture texture, ProbeCamera camera, float time)
        {
            if (!Running || (verb != "burst" && verb != "photo") || !Owned || Taken >= photoLimit || !CanCapture) return;
            Taken++;
            try
            {
                int ms = Mathf.RoundToInt((Time.realtimeSinceStartup - started) * 1000);
                if (texture) Photos.Add(JObject.FromObject(new { ms, jpeg = GameView.Capture(photoWidth, texture) }));
            }
            catch (Exception) { /* Preserve the native shot and report fewer decoded frames. */ }
        }
    }
}
