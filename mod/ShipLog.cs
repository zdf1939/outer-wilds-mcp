using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace OuterWildsMCP
{
    internal sealed class ShipLog
    {
        // Retain IDs in the game process only. Different clients may read a cursor independently.
        private readonly Dictionary<string, HashSet<string>> history = new Dictionary<string, HashSet<string>>();
        private readonly Queue<string> order = new Queue<string>();
        private object profile;
        private string latest;

        private bool HasProfile()
        {
            var profiles = StandaloneProfileManager.SharedInstance;
            var active = profiles != null && profiles.isInitialized ? profiles.currentProfile : null;
            if (!ReferenceEquals(active, profile))
            {
                profile = active;
                history.Clear();
                order.Clear();
                latest = null;
            }
            return active != null;
        }

        private string Remember(HashSet<string> visible)
        {
            if (latest != null && history[latest].SetEquals(visible)) return latest;
            latest = Guid.NewGuid().ToString("N");
            history.Add(latest, visible);
            order.Enqueue(latest);
            if (order.Count > 64) history.Remove(order.Dequeue());
            return latest;
        }

        public object Read(ShipLogManager manager, string op, JObject request, out string cursor)
        {
            cursor = null;
            if (!HasProfile()) return new { status = "log_unavailable" };
            var entries = manager.GetEntryList().Where(entry =>
                entry.GetState() == ShipLogEntry.State.Explored ||
                entry.GetState() == ShipLogEntry.State.Rumored).ToList();
            var known = entries.ToDictionary(entry => entry.GetID());
            var facts = entries.ToDictionary(entry => entry, entry =>
                entry.GetFactsForDisplay().Where(f => f.IsRevealed()).ToList());
            cursor = Remember(new HashSet<string>(facts.Values.SelectMany(list => list).Select(f => f.GetID())));
            if (op == "observe") return null;

            string Source(ShipLogFact fact)
            {
                if (!fact.HasSource() || !known.TryGetValue(fact.GetSourceID(), out var source)) return null;
                return source.GetName(false);
            }

            if (op == "changes")
            {
                if (!history.TryGetValue((string)request["cursor"] ?? "", out var previous))
                    return new { status = "cursor_expired", cursor };
                var changes = entries.SelectMany(entry => facts[entry]
                    .Where(f => !previous.Contains(f.GetID()))
                    .Select(f => new { entry, fact = f }))
                    .OrderBy(x => x.fact.GetRevealOrder())
                    .Select(x => new {
                        name = x.entry.GetName(false), rumor = x.fact.IsRumor(),
                        text = x.fact.GetText(), source = Source(x.fact)
                    }).ToArray();
                return new { status = "ok", cursor, changes };
            }

            int offset = (int)request["offset"];
            int limit = (int)request["limit"];
            if (offset < 0 || offset > 10000 || limit < 1 || limit > 50) return new { status = "invalid_page" };
            var page = entries.Skip(offset).Take(limit).Select(entry => new {
                name = entry.GetName(false),
                rumored = entry.GetState() == ShipLogEntry.State.Rumored,
                more_to_explore = entry.GetState() == ShipLogEntry.State.Explored && entry.HasMoreToExplore(),
                facts = facts[entry].Select(f => f.GetText()).ToArray(),
                links_from = entry.GetRumorFacts().Where(f => f.IsRevealed() && f.HasSource())
                    .Select(f => new { source = Source(f), clue = f.GetText() })
                    .Where(link => link.source != null).ToArray()
            }).ToArray();
            int? next = offset + page.Length < entries.Count ? (int?)(offset + page.Length) : null;
            return new { status = "ok", cursor, entries = page, next_offset = next };
        }
    }
}
