using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OWML.ModHelper;
using UnityEngine;

namespace OuterWildsMCP
{
    public sealed partial class Bridge : ModBehaviour
    {
        // One authenticated request per connection, one pending main-thread job.
        private sealed class Job
        {
            public JObject Request;
            public string Reply;
            public bool Started;
        }

        private readonly object gate = new object();
        private readonly Explorer explorer = new Explorer();
        private readonly AchievementLog achievements = new AchievementLog();
        private readonly Replay replay = new Replay();
        private Job pending;
        private TcpListener listener;
        private volatile bool stopping;
        private byte[] key;

        private void Start()
        {
            try
            {
                key = File.ReadAllBytes(Path.Combine(ModHelper.Manifest.ModFolderPath, "bridge.key"));
                if (key.Length != 32) throw new InvalidDataException();
                listener = new TcpListener(IPAddress.Loopback, 18720);
                listener.Start(4);
                explorer.controls.Install();
                explorer.controls.HandedOff += explorer.conversation.Clear;
                explorer.controls.ControlLost += reason => voyage?.Event("handoff",reason);
                GlobalMessenger<DeathType>.AddListener("PlayerDeath", LogDeath);
                replay.BeforeReset += StopMovie;
                explorer.controls.HandedOff += replay.Reset;
                GlobalMessenger<DeathType>.AddListener("PlayerDeath", replay.Death);
                StartCoroutine(RecordFrames());
                new Thread(Serve) { IsBackground = true, Name = "Outer Wilds MCP" }.Start();
                ModHelper.Console.WriteLine("Outer Wilds MCP ready.");
            }
            catch (Exception error)
            {
                explorer.controls.Stop();
                listener?.Stop();
                ModHelper.Console.WriteLine("Bridge unavailable: " + error.GetType().Name);
            }
        }

        private void OnDestroy()
        {
            stopping = true;
            GlobalMessenger<DeathType>.RemoveListener("PlayerDeath", LogDeath);
            GlobalMessenger<DeathType>.RemoveListener("PlayerDeath", replay.Death);
            StopMovie("game_exit");
            replay.Clear();
            explorer.controls.Stop();
            listener?.Stop();
            lock (gate)
            {
                pending = null;
                Monitor.PulseAll(gate);
            }
        }

        private void LateUpdate()
        {
            try
            {
                if (explorer.controls.Running)
                {
                    lock (gate)
                        if (pending == null || !pending.Started) explorer.controls.Abort();
                }
                explorer.controls.Tick();
            }
            catch (Exception error)
            {
                explorer.controls.Abort();
                ModHelper.Console.WriteLine("MCP input interrupted: " + error.GetType().Name + " at " + error.TargetSite?.Name);
            }
            try { CheckProfile(); replay.Tick(explorer.controls); }
            catch (Exception) { replay.Clear(); }
            Job job;
            lock (gate)
            {
                job = pending;
                if (job == null || job.Started) return;
                job.Started = true;
            }

            if ((string)job.Request["op"] == "screen")
            {
                StartCoroutine(Capture(job));
                return;
            }
            try
            {
                var op = (string)job.Request["op"];
                if (op == "receipt_scope" || op == "input" || op == "dialogue" || op == "expedition" ||
                    op == "record" || op == "save")
                {
                    if ((string)job.Request["client_version"] != ModHelper.Manifest.Version.ToString())
                    {
                        RejectWrite(job, "version_mismatch");
                        return;
                    }
                    var scope = ProfileScope();
                    if (op == "receipt_scope")
                    {
                        Complete(job, new { status = scope == null ? "profile_unavailable" : "ok", scope });
                        return;
                    }
                    // The selected profile can change between reservation and execution.
                    if (scope == null || (string)job.Request["receipt_scope"] != scope)
                    {
                        RejectWrite(job, "profile_changed");
                        return;
                    }
                }
                if (op == "history" || op == "resume" || op == "album" || op == "memory" || op == "save")
                {
                    Recall(job);
                    return;
                }
                if (op == "record" || op == "movie")
                {
                    MovieRequest(job, op == "movie");
                    return;
                }
                if (op == "replay")
                {
                    Complete(job, replay.Read(job.Request));
                    return;
                }
                if (op == "health")
                {
                    var scene = LoadManager.GetCurrentScene();
                    string stage = scene == OWScene.TitleScreen && PlayerData.IsLoaded() ? "title" :
                        (scene == OWScene.SolarSystem || scene == OWScene.EyeOfTheUniverse) &&
                        PlayerData.IsLoaded() && LateInitializerManager.isDoneInitializing && Locator.GetPlayerController() ?
                        (PlayerState.IsDead() ? "dead" : "playing") :
                        scene == OWScene.Credits_Fast || scene == OWScene.Credits_Final ||
                        scene == OWScene.PostCreditsScene ? "credits" : "loading";
                    Complete(job, new { status = "ok", stage });
                    return;
                }
                if (op == "input")
                {
                    StartInput(job);
                    return;
                }
                if (op == "dialogue")
                {
                    StartDialogue(job);
                    return;
                }
                var result = op == "achievements" ? achievements.Read(job.Request) : explorer.Execute(job.Request);
                Complete(job, result);
            }
            catch (Exception error) { Failed(job, error); }
        }

        private IEnumerator RecordFrames()
        {
            var end = new WaitForEndOfFrame();
            while (!stopping)
            {
                yield return end;
                try { Film(); replay.Capture(explorer.controls); }
                catch (Exception) { /* Skip a lost frame. */ }
            }
        }

        private IEnumerator Capture(Job job)
        {
            yield return new WaitForEndOfFrame();
            try
            {
                var state = JObject.FromObject(explorer.Execute(new JObject { ["op"] = "observe" }));
                // Title/profile/settings screens may contain a player's name.
                if ((string)state["status"] != "ok" || !explorer.controls.CanCapture)
                    Complete(job, new { status = "no_game_view", state });
                else
                {
                    string jpeg = GameView.Capture((int)job.Request["width"]);
                    Complete(job, new { status = jpeg == null ? "no_game_view" : "ok", state, jpeg });
                }
            }
            catch (Exception error) { Failed(job, error); }
        }

        private void Failed(Job job, Exception error)
        {
            ModHelper.Console.WriteLine("MCP request failed: " + error.GetType().Name + " at " + error.TargetSite?.Name);
            Complete(job, new { status = "game_error", message = "游戏接口暂不可用，请观察现场核对结果。" });
        }

        // Do not attach the new profile's tokens or journal a rejected request in it.
        private void RejectWrite(Job job, string status) =>
            Reply(job, new JObject { ["status"] = status, ["bridge_version"] = ModHelper.Manifest.Version.ToString() }
                .ToString(Formatting.None));

        private void Complete(Job job, object result)
        {
            var value = JObject.FromObject(result);
            value["bridge_version"] = ModHelper.Manifest.Version.ToString();
            var op = (string)job.Request["op"];
            if ((string)value["status"] == "stale" ||
                op == "input" && ((string)job.Request["group"] == "menu" || (string)value["status"] == "unavailable" ||
                    (string)value["status"] == "event_reached" && value["after"] == null))
                value["after"] = JObject.FromObject(explorer.Execute(new JObject { ["op"] = "observe" }));
            if (op == "observe" || op == "achievements" || value["after"] != null ||
                op == "screen" && (string)value["state"]?["status"] == "ok")
                achievements.Attach(value);
            if (currentTake != null && currentTake.Busy)
            {
                if (op == "observe") value["recording"] = currentTake.Describe();
                if (value["state"] is JObject screen) screen["recording"] = currentTake.Describe();
                if (value["after"] is JObject snapshot) snapshot["recording"] = currentTake.Describe();
            }
            if (op == "observe") replay.Attach(value);
            if (value["after"] is JObject after) replay.Attach(after);
            if (value["state"] is JObject view) replay.Attach(view);
            // Leave room for authentication and UTF-8 metadata in the 2 MiB packet.
            string reply = value.ToString(Formatting.None);
            if (value["frames"] is JArray frames)
            {
                while (frames.Count > 0 && Encoding.UTF8.GetByteCount(reply) > 2000000)
                {
                    frames.RemoveAt(frames.Count / 2);
                    value["frames_trimmed"] = true;
                    reply = value.ToString(Formatting.None);
                }
            }
            if (voyage != null && (op == "screen" || op == "input" || op == "record" ||
                op == "save" || op == "dialogue" || op == "expedition"))
            {
                try
                {
                    if (explorer.controls.CanCapture && (op == "screen" || op == "input" || op == "dialogue"))
                        voyage.Remember(job.Request, value);
                    voyage.Record(job.Request, value);
                }
                catch (Exception) { value["storage_warning"] = true; }
                reply = value.ToString(Formatting.None);
            }
            Reply(job, reply);
        }

        private void Reply(Job job, string reply)
        {
            lock (gate)
            {
                if (pending != job) return;
                job.Reply = reply;
                Monitor.PulseAll(gate);
            }
        }

        private string Schedule(JObject request)
        {
            var job = new Job { Request = request };
            lock (gate)
            {
                if (stopping) return null;
                pending = job;
                try
                {
                    Monitor.Wait(gate, (string)request["op"] == "input" || (string)request["op"] == "dialogue" || (string)request["op"] == "save" ? 14000 : 4000);
                    if (job.Reply != null) return job.Reply;
                    return job.Started ? "{\"status\":\"unknown\"}" : "{\"status\":\"game_unresponsive\"}";
                }
                finally { pending = null; }
            }
        }

        private void Serve()
        {
            using (var rng = RandomNumberGenerator.Create())
            using (var mac = new HMACSHA256(key))
            {
                while (!stopping)
                {
                    try
                    {
                        using (var client = listener.AcceptTcpClient())
                        {
                            client.ReceiveTimeout = 1600;
                            client.SendTimeout = 2000;
                            using (var stream = client.GetStream())
                            {
                                var nonce = new byte[32];
                                rng.GetBytes(nonce);
                                stream.Write(nonce, 0, nonce.Length);
                                var packet = new byte[4096];
                                int size = stream.Read(packet, 0, packet.Length);
                                while (size < packet.Length)
                                {
                                    int read = stream.Read(packet, size, packet.Length - size);
                                    if (read == 0) break;
                                    size += read;
                                }
                                if (size <= 32 || size >= packet.Length) continue;
                                var expected = mac.ComputeHash(nonce.Concat(packet.Skip(32).Take(size - 32)).ToArray());
                                int mismatch = 0;
                                for (int i = 0; i < 32; i++) mismatch |= expected[i] ^ packet[i];
                                if (mismatch != 0) continue;
                                var request = JObject.Parse(Encoding.UTF8.GetString(packet, 32, size - 32));
                                string reply = Schedule(request);
                                if (reply == null) continue;
                                var data = Encoding.UTF8.GetBytes(reply);
                                var signature = mac.ComputeHash(expected.Concat(data).ToArray());
                                stream.Write(signature, 0, signature.Length);
                                stream.Write(data, 0, data.Length);
                            }
                        }
                    }
                    catch (IOException) { }
                    catch (JsonException) { }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { if (!stopping) Thread.Sleep(100); }
                }
            }
        }
    }
}
