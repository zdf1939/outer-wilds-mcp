using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    // Keep the HUD's localized labels. Do not substitute internal names, locations,
    // unselected signals or the true distance of a deliberately ambiguous marker.
    internal static class HudText
    {
        internal static string Displayed(Text text)
        {
            if (!text || !text.isActiveAndEnabled || !text.canvas || !text.canvas.isActiveAndEnabled ||
                text.color.a <= 0 || text.canvasRenderer.cull || text.canvasRenderer.GetInheritedAlpha() <= 0.01f)
                return null;
            var value = Plain(text.text);
            return value.Length == 0 ? null : value;
        }

        public static string[] Scope(SignalscopeUI[] screens = null, SignalscopeReticleController[] reticles = null)
        {
            var tools = Locator.GetToolModeSwapper();
            if (!tools || tools.GetToolMode() != ToolMode.SignalScope) return null;
            var labels = new List<string>();
            foreach (var ui in screens ?? Object.FindObjectsOfType<SignalscopeUI>())
            {
                if (!ui || !ui.isActiveAndEnabled || !ui.IsActivated()) continue;
                labels.Add(Displayed(Field<Text>(ui, "_signalscopeLabel")));
                labels.Add(Displayed(Field<Text>(ui, "_distanceLabel")));
            }
            foreach (var ui in reticles ?? Object.FindObjectsOfType<SignalscopeReticleController>())
                if (ui && ui.isActiveAndEnabled) labels.Add(Displayed(Field<Text>(ui, "_scopeDistanceText")));
            return labels.Where(s => s != null).Distinct().ToArray();
        }

        public static string[] Markers()
        {
            if (!PlayerState.IsWearingSuit() && !PlayerState.AtFlightConsole()) return null;
            if (PlayerState.InMapView() || PlayerState.UsingShipComputer()) return null;
            var labels = new List<string>();
            foreach (var marker in Object.FindObjectsOfType<CanvasMarker>())
            {
                if (!marker.isActiveAndEnabled || !marker.IsVisible()) continue;
                if (Field<bool>(marker, "_onScreen"))
                {
                    labels.Add(Displayed(Field<Text>(marker, "_mainTextField")));
                    if (marker.IsSecondaryLabelEnabled())
                        labels.Add(Displayed(Field<Text>(marker, "_secondaryTextField")));
                }
                else
                {
                    var indicator = Field<OffScreenIndicator>(marker, "_offScreenIndicator");
                    if (indicator && indicator.isActiveAndEnabled)
                        labels.Add(Displayed(Field<Text>(indicator, "_textField")));
                }
            }
            return labels.Where(s => s != null).Distinct().Take(10).ToArray();
        }

        public static string[] Messages()
        {
            var labels = new List<string>();
            foreach (var display in Object.FindObjectsOfType<NotificationDisplay>())
            {
                if (!display.isActiveAndEnabled) continue;
                if (display is NotificationDisplayTextLayout)
                {
                    // Read only the active text items. The queue, fitting template
                    // and inactive pool can contain text the player has not seen.
                    var root = Field<Transform>(display, "_textDisplayRoot");
                    if (root) labels.AddRange(root.GetComponentsInChildren<Text>().Select(Displayed));
                }
                else labels.Add(Displayed(Field<Text>(display, "_displayText")));
            }
            foreach (var field in Object.FindObjectsOfType<NotificationTextField>())
                if (field.isActiveAndEnabled) labels.Add(Displayed(Field<Text>(field, "_textField")));
            return labels.Where(s => s != null).Distinct().Take(6).ToArray();
        }

        public static object Computer(ShipLogManager manager)
        {
            if (!manager || !PlayerState.UsingShipComputer() || OWInput.GetInputMode() != InputMode.ShipComputer)
                return null;
            var controller = Object.FindObjectOfType<ShipLogController>();
            if (!controller || !Field<bool>(controller, "_usingShipLog")) return null;
            var mode = Field<ShipLogMode>(controller, "_currentMode");
            if (!mode) return null;
            string Name(string id)
            {
                if (string.IsNullOrEmpty(id)) return null;
                var entry = manager.GetEntryList().FirstOrDefault(e => e.GetID() == id);
                if (entry == null || (entry.GetState() != ShipLogEntry.State.Explored &&
                    entry.GetState() != ShipLogEntry.State.Rumored)) return null;
                return entry.GetName(false);
            }

            var marker = Object.FindObjectOfType<ShipLogEntryHUDMarker>();
            var prompts = new List<ScreenPrompt>();
            foreach (var field in new[] { "_centerPromptList", "_upperRightPromptListMap", "_upperRightPromptListDetective" })
                AddPrompts(prompts, Field<ScreenPromptList>(controller, field));
            var map = mode as ShipLogMapMode;
            string mark = null;
            if (map)
            {
                var root = Field<GameObject>(map, "_markOnHUDPromptRoot");
                if (root && root.activeInHierarchy)
                {
                    AddPrompts(prompts, Field<ScreenPromptList>(map, "_markHUDPromptList"));
                    mark = Displayed(Field<Text>(map, "_markOnHUDPromptText"));
                }
            }
            return new {
                view = mode is ShipLogMapMode ? "map" : "rumor",
                focused = Name(mode.GetFocusedEntryID()),
                marked = marker ? Name(marker.GetMarkedEntryID()) : null,
                prompts = prompts.Select(PromptText).Concat(new[] { mark }).Where(t => !string.IsNullOrEmpty(t))
                    .Distinct().ToArray()
            };
        }
    }
}
