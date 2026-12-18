using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    public sealed partial class Bridge
    {
        private readonly Dictionary<string, VideoFile> takes = new Dictionary<string, VideoFile>();
        private object movieProfile;
        private VideoFile currentTake;
        private int takeStart, captureWidth, captureHeight;
        private GameSound mixer;
        private long sampleCursor;

        private void CheckProfile()
        {
            var manager = StandaloneProfileManager.SharedInstance;
            var profile = manager != null && manager.isInitialized ? manager.currentProfile : null;
            if (LoadManager.GetCurrentScene() == OWScene.TitleScreen) profile = null;
            if (!ReferenceEquals(profile, movieProfile))
            {
                StopMovie("profile_changed");
                takes.Clear();
                currentTake = null;
                movieProfile = profile;
                try { OpenVoyage(profile); }
                catch (Exception) { voyage = null; }
            }
        }

        private void MovieRequest(Job job, bool read)
        {
            CheckProfile();
            var req = job.Request;
            string id = (string)req["recording_id"];
            if (read || (string)req["action"] == "stop")
            {
                var take = currentTake;
                if (id != null) takes.TryGetValue(id, out take);
                if (read && take == null && voyage != null)
                {
                    Complete(job, voyage.Movie(id, (int?)req["part"]));
                    return;
                }
                if (take == null || movieProfile == null) { Complete(job, new { status = "not_found" }); return; }
                if (!read && id == take.Id && take == currentTake) StopMovie("stopped");
                Complete(job, take.Describe(read ? (int?)req["part"] : null));
                return;
            }
            if ((string)req["action"] != "start") { Complete(job, new { status = "invalid_input" }); return; }
            var state = JObject.FromObject(explorer.Execute(new JObject { ["op"] = "observe" }));
            var pad = explorer.controls;
            if (movieProfile == null || !pad.CanCapture || (string)state["status"] != "ok" ||
                state["token"] == null || (string)state["token"] == null || (string)state["token"] != (string)req["token"])
            {
                Complete(job, new { status = "stale" });
                return;
            }
            if (currentTake != null && currentTake.Busy) { Complete(job, new { status = "busy", recording_id = currentTake.Id }); return; }
            int width = (int)req["width"], fps = (int)req["fps"], seconds = (int)req["seconds"];
            if (width < 320 || width > 960 || (fps != 5 && fps != 10 && fps != 15) || seconds < 1 || seconds > 180)
            {
                Complete(job, new { status = "invalid_input" });
                return;
            }
            try
            {
                string folder = ModHelper.Manifest.ModFolderPath;
                if (voyage == null) throw new IOException();
                var root = voyage.Movies;
                currentTake = new VideoFile(root, Path.Combine(folder, "ffmpeg.exe"), width, fps, seconds);
            }
            catch (Exception) { Complete(job, new { status = "recorder_unavailable" }); return; }
            takes.Add(currentTake.Id, currentTake);
            voyage.Track(currentTake);
            pad.ClaimRecording();
            replay.BeginSound(pad);
            takeStart = replay.Now;
            mixer = replay.Mixer;
            sampleCursor = mixer ? mixer.Cursor : 0;
            captureWidth = Screen.width;
            captureHeight = Screen.height;
            var reply = currentTake.Describe();
            reply["after"] = JObject.FromObject(explorer.Execute(new JObject { ["op"] = "observe" }));
            Complete(job, reply);
        }

        private short[] MovieAudio()
        {
            var active = replay.Mixer;
            if (!active) return null;
            if (active != mixer) { mixer = active; sampleCursor = 0; }
            long end = active.Cursor;
            var samples = active.Copy(sampleCursor, end);
            sampleCursor = end;
            return samples;
        }

        private void StopMovie(string reason)
        {
            var take = currentTake;
            if (take == null || take.State != "recording") return;
            take.Push(replay.Now - takeStart, null, MovieAudio(), reason);
            mixer = null;
        }

        private void Film()
        {
            var take = currentTake;
            if (take == null || take.State != "recording" || !replay.Recording) return;
            var pad = explorer.controls;
            if (!pad.Owned || !pad.CanCapture || pad.Held) return;
            int t = replay.Now - takeStart;
            if (t >= take.Limit) { StopMovie("limit"); return; }
            if (t * take.Fps / 1000 < take.Scheduled) return;
            if (Screen.width != captureWidth || Screen.height != captureHeight) { StopMovie("resolution_changed"); return; }
            try
            {
                var jpeg = GameView.CaptureBytes(take.Width, null, true);
                take.Push(t, jpeg, MovieAudio());
            }
            catch (Exception) { StopMovie("capture_error"); }
        }
    }
}
