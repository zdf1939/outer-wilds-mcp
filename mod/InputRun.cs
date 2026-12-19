using System;
using System.Collections;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    public sealed partial class Bridge
    {
        private sealed class InputRun : ActionRun
        {
            internal readonly JArray Results = new JArray(), Frames = new JArray();
            internal JObject[] Steps;
            internal SignalTrack Signals;
            internal float Start;
            internal int Duration, Count, Index, NextFrame;
            internal int Elapsed => Mathf.RoundToInt((Time.realtimeSinceStartup - Start) * 1000);
        }

        private void StartInput(Job job)
        {
            var req = job.Request;
            var series = req["steps"] as JArray;
            if (series == null && (string)req["group"] == "menu")
            {
                var menuResult = explorer.Execute(req);
                if (menuResult != null) Complete(job, menuResult);
                else StartCoroutine(FinishMenu(job));
                return;
            }
            int count = (int?)req["frames"] ?? 1;
            var steps = series == null ? new[] { req } : InputPlan.Prepare(req, series, count);
            if (steps == null)
            {
                Complete(job, new { status = "invalid_input" });
                return;
            }
            var run = new InputRun {
                Steps = steps, Count = count,
                Duration = steps.Sum(s => (int?)s["duration_ms"] ?? 0)
            };
            var result = explorer.Execute(run.Steps[0]);
            if (result != null || !explorer.controls.Running) { Complete(job, result); return; }
            run.Start = explorer.controls.body.Start;
            if ((bool?)req["track_signals"] == true) run.Signals = new SignalTrack();
            RunAction(job, run, () => Advance(job, run));
        }

        private IEnumerator FinishMenu(Job job)
        {
            yield return null;
            yield return new WaitForEndOfFrame();
            if (!IsPending(job)) yield break;
            try
            {
                string action = (string)job.Request["action"];
                Complete(job, action == "meditate_menu" ? explorer.controls.ConfirmMeditation()
                    : explorer.controls.ConfirmMenu(action == "pause_menu"));
            }
            catch (Exception error) { Failed(job, error); }
        }

        private string Picture(int width)
        {
            try
            {
                if (explorer.controls.CanCapture && !PlayerState.IsDead()) return GameView.Capture(width);
            }
            catch (Exception) { /* A lost frame must not discard a control receipt. */ }
            return null;
        }

        private abstract class ActionRun
        {
            internal long SoundStart;
            internal bool Audio;
        }

        private void RunAction(Job job, ActionRun run, Func<bool> advance)
        {
            run.Audio = (bool?)job.Request["audio"] == true;
            if (run.Audio) run.SoundStart = replay.BeginSound(explorer.controls);
            StartCoroutine(FinishAction(job, advance));
        }

        private IEnumerator FinishAction(Job job, Func<bool> advance)
        {
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return end;
                // Never proceed to a new input/page after the bridge reservation expires.
                if (!IsPending(job)) { explorer.controls.Abort(); break; }
                try
                {
                    if (advance()) break;
                }
                catch (Exception error)
                {
                    explorer.controls.Abort();
                    Failed(job, error);
                    break;
                }
            }
        }

        private static bool UnsafeCapture(string status) =>
            status == "interrupted" || status == "scene_changed" || status == "transition_timeout" || status == "dead";

        private string Sound(ActionRun run, string status, int window, out int ms, out string state)
        {
            ms = 0;
            state = null;
            if (!run.Audio) return null;
            if (UnsafeCapture(status)) { state = "discarded"; return null; }
            return replay.Sound(run.SoundStart, window, out ms, out state);
        }

        private object ObserveAfter() => explorer.Execute(new JObject { ["op"] = "observe" });

        private bool IsPending(Job job)
        {
            lock (gate) return pending == job;
        }

        private bool Advance(Job job, InputRun run)
        {
            var req = job.Request;
            var pad = explorer.controls;
            bool series = req["steps"] != null;
            int width = (int?)req["width"] ?? 0;
            if (run.Signals != null && pad.Owned && pad.CanCapture && !PlayerState.IsDead())
                run.Signals.Sample(run.Elapsed);
            if (pad.Running)
            {
                if (run.Count > 1 && run.NextFrame < run.Count - 1 &&
                    run.Elapsed >= run.Duration * run.NextFrame / (run.Count - 1))
                {
                    int t = run.Elapsed;
                    string frame = Picture(Math.Min(640, width));
                    if (frame != null) run.Frames.Add(JObject.FromObject(new { ms = t, jpeg = frame }));
                    run.NextFrame++;
                }
                return false;
            }

            string status = pad.Result;
            var step = run.Steps[run.Index];
            if (series)
            {
                run.Results.Add(JObject.FromObject(new {
                    action = (string)step["action"], status, elapsed_ms = pad.Elapsed,
                    displacement_m = pad.walk.Displacement()
                }));
                if (status == "input_sent" && ++run.Index < run.Steps.Length)
                {
                    object failure = pad.Continue(run.Steps[run.Index]);
                    if (failure == null) return false;
                    status = (string)JObject.FromObject(failure)["status"];
                    run.Results.Add(JObject.FromObject(new {
                        action = (string)run.Steps[run.Index]["action"], status, elapsed_ms = 0
                    }));
                }
                if ((bool)req["hold_after"] && (status == "event_reached" || status == "unavailable" ||
                    status == "context_changed")) pad.Park();
                if ((string)req["action"] == "advance_until" && status == "input_sent") status = "timeout";
            }
            int elapsed = series ? run.Elapsed : pad.Elapsed;
            bool unsafeView = UnsafeCapture(status);
            string wav = Sound(run, status, Math.Max(elapsed, run.Duration), out int audioMs, out string audioStatus);
            if (unsafeView) run.Frames.Clear();
            var after = ObserveAfter();
            bool burst = (string)req["action"] == "burst";
            if (burst || (string)req["action"] == "photo")
            {
                if (!unsafeView && pad.Photos != null)
                    foreach (var photo in pad.Photos) run.Frames.Add(photo);
                pad.ClearPhotos();
                if (burst && status == "input_sent") status = pad.Taken > 0 ? "timeout" : "no_photos";
            }
            if ((string)req["action"] == "launch" && status == "input_sent" &&
                Locator.GetProbe() && !Locator.GetProbe().IsLaunched()) status = "launch_failed";
            string jpeg = width > 0 && !unsafeView && !burst ? Picture(run.Count > 1 ? Math.Min(640, width) : width) : null;
            if (run.Count > 1 && jpeg != null)
            {
                run.Frames.Add(JObject.FromObject(new { ms = elapsed, jpeg }));
                jpeg = null;
            }
            double? right = series ? null : pad.walk.Turn(false);
            double? up = series ? null : pad.walk.Turn(true);
            double? error = series ? null : pad.walk.Error();
            var turn = (string)req["action"] == "aim" ? new {
                requested_right_deg = (double?)req["right_deg"], requested_up_deg = (double?)req["up_deg"],
                actual_right_deg = right, actual_up_deg = up, error_deg = error, pitch_limited = pad.walk.PitchLimited
            } : null;
            Complete(job, new {
                status, action = (string)req["action"], elapsed_ms = elapsed,
                transition = pad.Transition, cockpit_ready_ms = pad.CockpitReadyMs, stopped_on = pad.StoppedOn,
                limits = pad.LimitReadout,
                displacement_m = series ? null : pad.walk.Displacement(),
                aim_error_deg = error, turned_right_deg = right, turned_up_deg = up, turn,
                movement = new { displacement_m = series ? null : pad.walk.Displacement(),
                    events = pad.body.Events, truncated = pad.body.Truncated, peak_down_mps = pad.body.MaxDown },
                signal_track = unsafeView ? null : run.Signals?.Entries,
                signals_truncated = !unsafeView && run.Signals != null && run.Signals.Truncated,
                photos_taken = burst ? (int?)pad.Taken : null,
                steps = series ? run.Results : null, after, jpeg, frames = run.Frames, wav,
                audio_status = audioStatus, audio_ms = audioMs
            });
            return true;
        }
    }
}
