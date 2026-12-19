using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    // Owned by the game, not by any particular stdio/HTTP connection.
    internal sealed partial class Voyage
    {
        internal readonly string Session = Id();
        private readonly string folder;
        private readonly string journal;
        private readonly List<JObject> rows = new List<JObject>();
        private int lines;
        private const int Limit = 2000;
        internal static string Id() => Guid.NewGuid().ToString("N");
        internal static bool Valid(string id) => Guid.TryParseExact(id, "N", out _);
        internal static string DirectoryFor(string path)
        {
            Directory.CreateDirectory(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            return path;
        }
        internal static string Scope(byte[] key, ulong account, string profile)
        {
            if (account == 0 || string.IsNullOrWhiteSpace(profile)) throw new InvalidOperationException();
            using (var mac = new HMACSHA256(key))
                return BitConverter.ToString(mac.ComputeHash(Encoding.UTF8.GetBytes("voyage/" + account + "/" + profile)))
                    .Replace("-", "").ToLowerInvariant();
        }
        internal Voyage(string root, string scope)
        {
            folder = DirectoryFor(Path.Combine(DirectoryFor(Path.Combine(root,"voyages")),scope));
            Movies = DirectoryFor(Path.Combine(DirectoryFor(Path.Combine(root,"recordings")),scope));
            journal = Path.Combine(folder, "events.jsonl");
            if (File.Exists(journal))
            {
                foreach (string line in File.ReadLines(journal))
                {
                    lines++;
                    try { rows.Add(JObject.Parse(line)); }
                    catch (JsonException) { } // A power loss can leave a partial last record.
                }
                if (rows.Count > Limit) rows.RemoveRange(0, rows.Count - Limit);
            }
            LoadAlbum();
        }

        private static JObject Pick(JToken src, params string[] keys)
        {
            var value = new JObject();
            if (src is JObject obj)
                foreach (var name in keys)
                    if (obj[name] != null && obj[name].Type != JTokenType.Null) value[name] = obj[name].DeepClone();
            return value;
        }
        private static JObject Intent(JObject req) => Pick(req, "action","forward","right","up","turn","pitch",
            "x","y","right_deg","up_deg","duration_ms","expect_tool","option","camera","launch","stop_on","stop_when");

        private void Add(string kind, JObject row)
        {
            row["event_id"] = Id();
            row["session"] = Session;
            row["kind"] = kind;
            row["utc"] = DateTime.UtcNow.ToString("o");
            row["game_seconds"] = Math.Round(Time.timeSinceLevelLoad, 3);
            rows.Add(row);
            if (rows.Count > Limit) rows.RemoveAt(0);
            if (++lines > Limit + 100)
            {
                var temp = journal + "." + Id();
                File.WriteAllLines(temp, rows.Select(x => x.ToString(Formatting.None)));
                File.Replace(temp, journal, null);
                lines = rows.Count;
            }
            else File.AppendAllText(journal, row.ToString(Formatting.None) + "\n");
        }

        internal void Event(string kind, string reason)
        {
            try { Add(kind, new JObject { ["reason"] = reason }); }
            catch (Exception) { Failed = true; }
        }
        internal bool Failed { get; private set; }

        internal void Record(JObject req, JObject result)
        {
            string op = (string)req["op"];
            if (op != "input" && op != "dialogue" && op != "record" && op != "save" &&
                op != "expedition" && op != "screen") return;
            var row = Pick(result,"status","elapsed_ms","stopped_on","transition","displacement_m","turn",
                "movement","limits","photos_taken","page_count","recording_id","memory_id","media_ids","frames_trimmed");
            row["request_id"] = req["intent_id"];
            row["operation"] = op;
            row["input"] = Intent(req);
            if (result["steps"] is JArray steps && req["steps"] is JArray requested)
            {
                var actual = new JArray();
                for (int i=0; i<steps.Count && i<requested.Count; i++)
                {
                    var detail = Pick(steps[i],"action","elapsed_ms","status","displacement_m");
                    detail["input"] = Intent((JObject)requested[i]);
                    actual.Add(detail);
                }
                row["steps"] = actual;
            }
            var after = result["after"] ?? result["state"];
            if (after is JObject)
            {
                var state = Pick(after,"mode","status","held","paused","waking");
                state["environment"] = Pick(after["environment"],"grounded","in_ship","at_controls","zero_g","underwater");
                state["equipment"] = Pick(after["equipment"],"suited","tool","health_fraction","oxygen_fraction","fuel_fraction");
                row["state"] = state;
            }
            Add("action", row);
        }

        internal JObject History(JObject req, bool resume)
        {
            string session = (string)req["session"], before = (string)req["before"];
            var all = rows.AsEnumerable().Reverse().Where(x=> session==null || (string)x["session"]==session).ToList();
            int offset = before == null ? 0 : all.FindIndex(x=>(string)x["event_id"]==before)+1;
            if (before != null && offset==0) return new JObject { ["status"]="cursor_expired" };
            var page = all.Skip(offset).Take(Math.Min(30,(int)req["limit"])).Select(x=>(JObject)x.DeepClone()).ToList();
            foreach (var row in page)
                if (row["media_ids"] is JArray media)
                    row["available_ids"] = new JArray(media.Where(x=>Has((string)x)));
            var data = new JObject {
                ["status"]="ok", ["session"]=Session, ["events"]=new JArray(page), ["storage_warning"]=Failed,
                ["next_before"]=page.Count>0 && offset+page.Count < all.Count ? page.Last()["event_id"] : null
            };
            if (resume)
            {
                data["last_handoff"]=all.FirstOrDefault(x=>(string)x["kind"]=="handoff");
                data["recent_media"]=new JArray(Items().Take(8).Select(Summary));
            }
            return data;
        }
    }

    public sealed partial class Bridge
    {
        private Voyage voyage;
        // The title menu already has a selected profile, but has no open voyage.
        // Keep this tag on the authenticated local bridge, never in a tool result.
        private string ProfileScope()
        {
            var manager = StandaloneProfileManager.SharedInstance;
            var profile = manager != null && manager.isInitialized ? manager.currentProfile : null;
            if (profile == null || !SteamManager.Initialized || string.IsNullOrWhiteSpace(profile.profileName)) return null;
            ulong account = Steamworks.SteamUser.GetSteamID().m_SteamID;
            return account == 0 ? null : Voyage.Scope(key, account, profile.profileName);
        }
        private void OpenVoyage(StandaloneProfileManager.ProfileData profile)
        {
            voyage = null;
            string scope = profile == null ? null : ProfileScope();
            if (scope == null) return;
            voyage = new Voyage(Path.GetFullPath(Path.Combine(ModHelper.Manifest.ModFolderPath,"../../..")),scope);
        }
        private void LogDeath(DeathType cause) =>
            voyage?.Event("death", cause == DeathType.Meditation ? "meditation" : "player_death");
        private void Recall(Job job)
        {
            var req = job.Request;
            string op = (string)req["op"];
            var store = voyage;
            if (store == null) { Complete(job,new { status="profile_unavailable" }); return; }
            if (op=="history" || op=="resume")
            {
                var data = store.History(req,op=="resume");
                if (op=="resume")
                {
                    var live = JObject.FromObject(explorer.Execute(new JObject { ["op"]="observe" }));
                    replay.Attach(live);
                    if (currentTake != null) live["recording"]=currentTake.Describe();
                    data["live"]=live;
                }
                Complete(job,data);
            }
            else if (op=="save" && req["frame_ms"]?.Type==JTokenType.Integer)
                StartCoroutine(ExtractFrame(job,store));
            else Complete(job,store.Media(req));
        }
    }
}
