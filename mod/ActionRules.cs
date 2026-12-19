using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    internal sealed partial class Controls
    {
        private static bool Cockpit(InputMode input) =>
            input == InputMode.ShipCockpit || input == InputMode.LandingCam;

        private static ToolMode Equipped()
        {
            var tools = Locator.GetToolModeSwapper();
            return tools ? tools.GetToolMode() : ToolMode.None;
        }

        // Same native eligibility checks drive both suggestions and dispatch. Hints
        // deliberately omit ambiguous prompt-dependent actions and unknown targets.
        private bool Available(string action, InputMode input, ToolMode tool)
        {
            var probe = Locator.GetProbe();
            switch (action)
            {
                case "match": return flight.CanMatch;
                case "lock": return flight.CanLock;
                case "autopilot": return flight.CanFly;
                case "abort": return flight.Flying;
                case "steer": case "leave_seat": case "landing_camera": return Cockpit(input);
                case "move": return input == InputMode.Character || input == InputMode.ScopeZoom;
                case "scope": return input == InputMode.Character && tool == ToolMode.None;
                case "unequip": return input == InputMode.Character &&
                    (tool == ToolMode.SignalScope || tool == ToolMode.Probe);
                case "equip": return tool != ToolMode.Probe &&
                    (PlayerState.IsWearingSuit() || PlayerState.AtFlightConsole());
                case "launch": return tool == ToolMode.Probe && probe && !probe.IsLaunched() && !flight.PhotoMode;
                case "photo": return tool == ToolMode.Probe && probe && (probe.IsLaunched() || flight.PhotoMode);
                case "recall": return tool == ToolMode.Probe && probe && probe.IsLaunched() && !probe.IsRetrieving();
                case "flashlight": return input == InputMode.Character;
                default: return true;
            }
        }

        private static readonly string[] Hints = { "move", "steer", "scope", "unequip", "equip", "launch",
            "photo", "recall", "lock", "match", "landing_camera", "leave_seat", "autopilot", "abort", "wait" };

        internal string[] AvailableActions(string offered)
        {
            if (offered == null) return Array.Empty<string>();
            if (Sleeping) return new[] { "wake", "wait" };
            var input = OWInput.GetInputMode();
            if (!Cockpit(input) && input != InputMode.Character && input != InputMode.ScopeZoom)
                return Array.Empty<string>();
            var tool = Equipped();
            return Hints.Where(name => Available(name, input, tool)).ToArray();
        }

        private bool lightBefore;
        private bool EquipmentStep => verb == "unequip" || strict && (verb == "scope" || verb == "flashlight");

        private bool CanExecute(JObject command)
        {
            if (verb == "unequip")
            {
                var expected = (string)command["expect_tool"] == "signalscope" ? ToolMode.SignalScope : ToolMode.Probe;
                return mode == InputMode.Character && Equipped() == expected;
            }
            // Outside a sequence move also pans the ship log, scope can toggle,
            // and primary uses whichever tool is currently equipped.
            if (!strict && (verb == "move" || verb == "scope" || verb == "flashlight")) return true;
            if (verb == "flashlight") lightBefore = PlayerState.IsFlashlightOn();
            if (strict && verb == "primary") return Equipped() == ToolMode.Translator;
            return Available(verb, mode, Equipped());
        }

        private bool EquipmentChanged()
        {
            if (OWInput.GetInputMode() != mode || !Locator.GetToolModeSwapper()) return false;
            if (verb == "flashlight") return PlayerState.IsFlashlightOn() != lightBefore;
            return Equipped() == (verb == "scope" ? ToolMode.SignalScope : ToolMode.None);
        }
    }
}
