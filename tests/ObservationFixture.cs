// Tiny, deterministic game interfaces for running the production filters offline.
using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using OuterWildsMCP;

internal sealed class StandaloneProfileManager
{
    public static readonly StandaloneProfileManager SharedInstance = new StandaloneProfileManager();
    public bool isInitialized = true;
    public object currentProfile = new object();
}

internal sealed class ShipLogFact
{
    public string id, source;
    public int order;
    public bool hidden;
    public string GetID() => id;
    public bool HasSource() => source != null;
    public string GetSourceID() => source;
    public bool IsRevealed() => !hidden;
    public bool IsRumor() => source != null;
    public int GetRevealOrder() => order;
    public string GetText() => hidden ? throw new InvalidOperationException("Read an unrevealed fact") : "text-" + id;
}

internal sealed class ShipLogEntry
{
    public enum State { Hidden, Rumored, Explored }
    public State state;
    public string id;
    public List<ShipLogFact> facts = new List<ShipLogFact>();
    public List<ShipLogFact> links = new List<ShipLogFact>();
    public string GetID() => id;
    public State GetState() => state;
    public List<ShipLogFact> GetFactsForDisplay() => facts;
    public List<ShipLogFact> GetRumorFacts() => links;
    public string GetName(bool _) => state == State.Hidden
        ? throw new InvalidOperationException("Read a hidden entry") : "entry-" + id;
    public bool HasMoreToExplore() => state == State.Explored
        ? true : throw new InvalidOperationException("Read progress on an unexplored entry");
}

internal sealed class ShipLogManager
{
    public readonly List<ShipLogEntry> entries = new List<ShipLogEntry>();
    public List<ShipLogEntry> GetEntryList() => entries;
}

namespace OuterWildsMCP
{
    internal static class Explorer
    {
        public static string Plain(string text) => text;
        public static T Field<T>(object owner, string name) =>
            (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);
    }
}

internal sealed class SteamManager
{
    private static readonly SteamManager s_instance = new SteamManager();
    private bool m_bInitialized = true;
    public static implicit operator bool(SteamManager instance) => instance != null;
    public static void Active(bool active) { s_instance.m_bInitialized = active; }
}

internal static class Achievements
{
    private static readonly bool[] s_isEarned = new bool[8];
    private static readonly string[] s_names = Array.ConvertAll(new int[] { 0, 1, 2, 3, 4, 5, 6, 7 }, i => "key" + i);
    public static void Trigger(int n) { s_isEarned[n] = true; }
    public static string Key(uint n) => s_names[n];
}

namespace Steamworks
{
    internal static class SteamUserStats
    {
        public static HashSet<string> earned = new HashSet<string> { "key0" };
        public static uint GetNumAchievements() => 8;
        public static string GetAchievementName(uint n) => Achievements.Key(n);
        public static string GetAchievementDisplayAttribute(string id, string field) =>
            earned.Contains(id) ? field + ":" + id : throw new InvalidOperationException("Read a locked achievement");
        public static bool GetAchievementAndUnlockTime(string id, out bool flag, out uint seconds)
        {
            seconds = 1;
            return GetAchievement(id, out flag);
        }
        public static bool GetAchievement(string id, out bool flag) { flag = earned.Contains(id); return id != "key7"; }
    }
}

public static class ObservationFixture
{
    private static readonly JObject page = new JObject { ["offset"] = 0, ["limit"] = 20 };
    private static readonly JObject past = new JObject { ["offset"] = 0, ["limit"] = 20, ["view"] = "history" };

    public static JObject Records()
    {
        var result = new JObject();
        var log = new ShipLog();
        var manager = new ShipLogManager();
        var home = new ShipLogEntry { id = "A", state = ShipLogEntry.State.Explored };
        var second = new ShipLogEntry { id = "B", state = ShipLogEntry.State.Rumored };
        var unknown = new ShipLogEntry { id = "secret", state = ShipLogEntry.State.Hidden };
        var hint = new ShipLogFact { id = "hint", source = "A" };
        var hidden = new ShipLogFact { id = "secret", hidden = true, source = "A" };
        second.links.AddRange(new [] { hint, hidden, new ShipLogFact { id = "foreign", source = "secret" } });
        second.facts.AddRange(new [] { hint, hidden });
        manager.entries.AddRange(new [] { home, second, unknown });
        result["log"] = JObject.FromObject(log.Read(manager, "log", page, out string first));
        var request = new JObject { ["cursor"] = first };
        result["same"] = JObject.FromObject(log.Read(manager, "changes", request, out _));
        home.facts.Add(new ShipLogFact { id = "later", order = 4, source = "secret" });
        second.facts.Add(new ShipLogFact { id = "earlier", order = 3, source = "A" });
        result["added"] = JObject.FromObject(log.Read(manager, "changes", request, out _));
        result["addedAgain"] = JObject.FromObject(log.Read(manager, "changes", request, out _));
        result["firstPage"] = JObject.FromObject(log.Read(manager, "log",
            new JObject { ["offset"] = 0, ["limit"] = 1 }, out _));
        for (int i = 0; i < 64; i++)
        {
            home.facts.Add(new ShipLogFact { id = "fact" + i });
            log.Read(manager, "observe", page, out _);
        }
        result["old"] = JObject.FromObject(log.Read(manager, "changes", request, out string last));
        request["cursor"] = last;
        var profiles = StandaloneProfileManager.SharedInstance;
        profiles.isInitialized = false;
        result["unloading"] = JObject.FromObject(log.Read(manager, "log", page, out _));
        profiles.isInitialized = true;
        profiles.currentProfile = null;
        result["missing"] = JObject.FromObject(log.Read(manager, "log", page, out _));
        StandaloneProfileManager.SharedInstance.currentProfile = new object();
        result["other"] = JObject.FromObject(log.Read(manager, "changes", request, out _));
        return result;
    }

    public static JObject Platform()
    {
        var result = new JObject();
        var log = new AchievementLog();
        JObject Read(JObject req) => JObject.FromObject(log.Read(req));
        JObject Notice()
        {
            var view = new JObject();
            log.Attach(view);
            return view;
        }
        result["initial"] = Read(page);
        result["empty"] = Notice();
        for (int i = 0; i <= 5; i++) Achievements.Trigger(i);
        Steamworks.SteamUserStats.earned.Add("key2");
        result["visible"] = Read(page);
        result["batch"] = Notice();
        result["again"] = Notice();
        result["done"] = Notice();
        result["history"] = Read(past);
        SteamManager.Active(false);
        result["offline"] = Read(page);
        StandaloneProfileManager.SharedInstance.currentProfile = null;
        result["switching"] = Read(past);
        StandaloneProfileManager.SharedInstance.currentProfile = new object();
        result["next"] = Read(past);
        return result;
    }
}
