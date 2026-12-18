using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Steamworks;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    // Steam owns the earned list. The game's flags indicate only that it tried
    // to grant an achievement in this process, including previously earned ones.
    internal sealed class AchievementLog
    {
        private readonly List<object> history = new List<object>();
        private readonly HashSet<string> known = new HashSet<string>();
        private readonly HashSet<string> locked = new HashSet<string>();
        private bool[] previous;
        private int delivered;
        private object profile;

        private static T Static<T>(Type type, string name) =>
            (T)type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

        private static bool Ready()
        {
            // SteamManager.Initialized creates an instance when missing. Do not initialize it here.
            var instance = Static<SteamManager>(typeof(SteamManager), "s_instance");
            return instance && Field<bool>(instance, "m_bInitialized");
        }

        private static string Display(string id, string field) =>
            Plain(SteamUserStats.GetAchievementDisplayAttribute(id, field));

        private List<object> Earned(out int total, out int unknown)
        {
            total = checked((int)SteamUserStats.GetNumAchievements());
            unknown = 0;
            var result = new List<object>();
            for (uint index = 0; index < total; ++index)
            {
                string id = SteamUserStats.GetAchievementName(index);
                if (string.IsNullOrEmpty(id) ||
                    !SteamUserStats.GetAchievementAndUnlockTime(id, out bool earned, out uint seconds))
                {
                    unknown++;
                    continue;
                }
                if (!earned) { locked.Add(id); continue; }
                known.Add(id);
                result.Add(new {
                    source = "steam_confirmed", name = Display(id, "name"), description = Display(id, "desc"),
                    unlocked_at_utc = seconds == 0 ? null :
                        DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("o")
                });
            }
            return result;
        }

        private void Sample()
        {
            var manager = StandaloneProfileManager.SharedInstance;
            var current = manager != null && manager.isInitialized ? manager.currentProfile : null;
            if (!ReferenceEquals(profile, current))
            {
                profile = current;
                previous = null;
                history.Clear();
                known.Clear();
                locked.Clear();
                delivered = 0;
            }
            if (current == null) return;
            var flags = Static<bool[]>(typeof(Achievements), "s_isEarned");
            var names = Static<string[]>(typeof(Achievements), "s_names");
            if (previous == null)
            {
                previous = (bool[])flags.Clone();
                if (Ready()) Earned(out _, out _);
                return;
            }
            for (int i = 0; i < Math.Min(names.Length, flags.Length); ++i)
            {
                if (!flags[i] || previous[i]) continue;
                string id = names[i];
                if (!known.Contains(id))
                {
                    bool confirmed = Ready() && SteamUserStats.GetAchievement(id, out bool earned) && earned;
                    if (confirmed) known.Add(id);
                    // No hidden names or descriptions when Steam didn't confirm.
                    history.Add(new {
                        sequence = history.Count + 1,
                        source = confirmed && locked.Contains(id) ? "observed_unlock" : "game_trigger",
                        steam_confirmed = confirmed,
                        name = confirmed ? Display(id, "name") : null
                    });
                }
                previous[i] = true;
            }
        }

        public object Read(JObject request)
        {
            try
            {
                Sample();
                bool past = (string)request["view"] == "history";
                if (!past && !Ready()) return new { status = "steam_unavailable" };
                int limit = (int)request["limit"], offset = (int)request["offset"];
                if (limit < 1 || limit > 50 || offset < 0 || offset > 10000) return new { status = "invalid_page" };
                int total = 0, unknown = 0;
                var items = past ? history : Earned(out total, out unknown);
                if (!past && total == 0) return new { status = "not_initialized" };
                return new {
                    status = "ok", view = past ? "history" : "earned",
                    total = past ? history.Count : total, unknown, count = items.Count,
                    entries = items.Skip(offset).Take(limit).ToArray(),
                    next_offset = offset + limit < items.Count ? (int?)(offset + limit) : null
                };
            }
            catch { return new { status = "steam_unavailable" }; }
        }

        public void Attach(JObject result)
        {
            try
            {
                Sample();
                if (delivered >= history.Count) return;
                var events = history.Skip(delivered).Take(3).ToArray();
                result["notifications"] = JArray.FromObject(events);
                delivered += events.Length;
                result["notifications_pending"] = history.Count - delivered;
            }
            catch { /* An unavailable platform must not interrupt gameplay. */ }
        }
    }
}
