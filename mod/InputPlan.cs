using System;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace OuterWildsMCP
{
    internal static class InputPlan
    {
        // The bridge is an independent trust boundary. Validate the entire plan before
        // its first input, then recheck mode and equipment against the live scene per step.
        private static readonly string[] Axes = { "forward", "right", "up", "turn", "pitch" };
        private static readonly string[] MotionSteps = { "move", "jump", "boost", "roll", "steer" };
        private static readonly string[] ButtonSteps = { "wait", "match", "scope", "unequip", "flashlight" };
        private static readonly string[] NoAxes = { "lock", "wake", "hold", "release", "landing_camera",
            "autopilot", "abort", "leave_seat", "burst", "equip", "launch", "photo", "recall" };

        internal static bool ValidInput(JObject command)
        {
            string name = (string)command["action"];
            if (command["launch"] != null && command["launch"].Type != JTokenType.Boolean) return false;
            bool allowAxes = !ButtonSteps.Contains(name) && !NoAxes.Contains(name);
            foreach (var key in Axes)
            {
                if (command[key] != null && command[key].Type != JTokenType.Integer &&
                    command[key].Type != JTokenType.Float) return false;
                float value = (float?)command[key] ?? 0;
                if (!(Math.Abs(value) <= 1) || (!allowAxes && value != 0)) return false;
            }
            string expected = (string)command["expect_tool"];
            return name == "unequip" ? expected == "signalscope" || expected == "probe" : expected == null;
        }

        internal static bool ValidStep(string kind, JObject step, string condition)
        {
            string action = (string)step["action"];
            if (!ValidInput(step) || step["duration_ms"]?.Type != JTokenType.Integer || (int)step["duration_ms"] < 50 ||
                (string)step["group"] != (action == "steer" ? "pilot" : "explore")) return false;
            if (kind == "sequence") return MotionSteps.Contains(action) || ButtonSteps.Contains(action);
            if (kind == "listen") return action == "wait";
            return kind == "advance_until" && !string.IsNullOrEmpty(condition) &&
                action == (condition == "translated" ? "primary" : condition == "matched" ? "match" : "wait");
        }

        internal static JObject[] Prepare(JObject request, JArray steps, int frames)
        {
            string kind = (string)request["action"];
            if (steps.Count < 1 || steps.Count > 8 || frames < 1 || frames > 5 ||
                (kind != "sequence" && steps.Count != 1) ||
                steps.Any(s => !(s is JObject step) || !ValidStep(kind, step,
                    kind == "advance_until" ? (string)request["stop_on"] : null))) return null;

            int limit = kind == "listen" ? 10000 : kind == "sequence" ? 6000 : 7000;
            long duration = steps.Sum(s => (long)s["duration_ms"]);
            bool audio = (bool?)request["audio"] == true;
            if (duration > limit || (kind == "listen" && (!audio || duration < 2000)) ||
                (kind == "sequence" && audio && duration < 2000)) return null;

            // Never attach tokens or execution flags to the original history request.
            return steps.Select((source, index) =>
            {
                var step = (JObject)source.DeepClone();
                step["op"] = "input";
                step["strict"] = true;
                step["listen"] = kind == "listen";
                if (kind == "sequence") step["sequence_start"] = index == 0;
                step["token"] = request["token"];
                step["stop_on"] = request["stop_on"];
                if (kind == "sequence") step["stop_when"] = request["stop_when"];
                step["hold_after"] = index == steps.Count - 1 && (bool)request["hold_after"];
                return step;
            }).ToArray();
        }
    }
}
