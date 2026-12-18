using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    public sealed partial class Bridge
    {
        private sealed class Reading
        {
            internal CharacterDialogueTree Tree;
            internal JObject Reply;
            internal readonly JArray Pages = new JArray();
            internal int Limit, Revision;
            internal OWScene Scene;
            internal float Started, Ended;
            internal bool Batch => Limit > 0;
            internal long SoundStart;
        }

        private void StartDialogue(Job job)
        {
            var req = job.Request;
            bool batch = (string)req["action"] == "read";
            int limit = batch ? (int?)req["max_pages"] ?? 20 : 0;
            if (batch && (limit < 1 || limit > 20))
            {
                Complete(job, new { status = "invalid_input" });
                return;
            }
            var reply = JObject.FromObject(explorer.Execute(req));
            bool reading = (string)reply["status"] == "reading";
            if (!reading && (string)reply["status"] != "submitted") { Complete(job, reply); return; }
            var run = new Reading {
                Tree = explorer.conversation.SubmittedTree, Reply = reply, Limit = limit,
                SoundStart = replay.BeginSound(explorer.controls),
                Revision = explorer.controls.Handoffs, Started = Time.realtimeSinceStartup,
                Scene = LoadManager.GetCurrentScene()
            };
            if (reading)
            {
                run.Reply = new JObject { ["action"] = "read", ["pages"] = run.Pages };
            }
            StartCoroutine(ReadPages(job, run));
        }

        private IEnumerator ReadPages(Job job, Reading run)
        {
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return end;
                if (!IsPending(job)) { explorer.controls.Abort(); break; }
                try
                {
                    string result = ReadFrame(job, run);
                    if (result == null) continue;
                    run.Reply["status"] = result;
                    run.Reply["elapsed_ms"] = Mathf.RoundToInt((Time.realtimeSinceStartup - run.Started) * 1000);
                    if (run.Batch) run.Reply["page_count"] = run.Pages.Count;
                    if ((bool?)job.Request["audio"] == true && result != "interrupted" && result != "scene_changed")
                    {
                        run.Reply["wav"] = replay.Sound(run.SoundStart, 10000, out int ms, out string state);
                        run.Reply["audio_ms"] = ms;
                        run.Reply["audio_status"] = state;
                    }
                    if (!run.Batch) run.Reply["in_conversation"] = run.Tree && run.Tree.InConversation();
                    run.Reply["after"] = JObject.FromObject(explorer.Execute(new JObject { ["op"] = "observe" }));
                    Complete(job, run.Reply);
                }
                catch (Exception error) { explorer.controls.Abort(); Failed(job, error); }
                break;
            }
        }

        private string ReadFrame(Job job, Reading run)
        {
            var pad = explorer.controls;
            if (run.Scene != LoadManager.GetCurrentScene()) return "scene_changed";
            if (PlayerState.IsDead()) return "dead";
            if (pad.Handoffs != run.Revision || !pad.CanCapture) return "interrupted";
            float now = Time.realtimeSinceStartup;
            bool ended = !run.Tree || !run.Tree.InConversation();
            if (ended)
            {
                if (run.Ended == 0) run.Ended = now;
                bool parked = pad.Held || (bool?)job.Request["hold_after"] == false;
                if (now - run.Ended < 1.1f && (!parked || OWInput.GetInputMode() == InputMode.Dialogue)) return null;
                return run.Batch ? "ended" : "submitted";
            }
            if (!run.Batch)
            {
                // The native dialogue often changes input mode one frame after talk.
                // Briefly wait so after contains the next ready page where possible.
                if (now - run.Started < 1.5f)
                {
                    var box = explorer.conversation.Visible(run.Tree);
                    if (box == null || JObject.FromObject(box)["action"] == null) return null;
                }
                return "submitted";
            }
            if (OWInput.GetInputMode() != InputMode.Dialogue || OWTime.IsPaused(OWTime.PauseType.Loading) ||
                OWTime.IsPaused(OWTime.PauseType.Streaming)) return "context_changed";
            if (now - run.Started >= 9.5f) return "time_limit";

            // Only consult the same live, fully rendered box. Each press consumes
            // that page's token via exactly the same validation as a single advance.
            var visible = explorer.conversation.Visible(run.Tree);
            if (visible == null) return null;
            var page = JObject.FromObject(visible);
            string action = (string)page["action"];
            if (action == "choose") return "choice";
            if (action != "advance") return null;
            if (run.Pages.Count >= run.Limit) return "page_limit";
            var advanced = JObject.FromObject(explorer.Execute(new JObject {
                ["op"] = "dialogue", ["action"] = "advance", ["token"] = page["token"],
                ["hold_after"] = (bool?)job.Request["hold_after"] ?? true
            }));
            if ((string)advanced["status"] != "submitted") return "context_changed";
            run.Pages.Add(new JObject { ["speaker"] = page["speaker"], ["text"] = page["text"] });
            return null;
        }
    }
}
