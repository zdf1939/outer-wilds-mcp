using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace OuterWildsMCP
{
    internal sealed class Explorer
    {
        private readonly ShipLog log = new ShipLog();
        internal readonly Conversation conversation = new Conversation();
        private readonly Expedition expedition = new Expedition();
        internal readonly Controls controls = new Controls();

        // OW exposes the UI components but keeps references to the rendered controls private.
        internal static T Field<T>(object owner, string name)
        {
            for (var type = owner.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic |
                    BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (field != null) return (T)field.GetValue(owner);
            }
            throw new MissingFieldException(owner.GetType().Name, name);
        }

        internal static string Plain(string text)
        {
            return Regex.Replace(text ?? "", @"</?(?:color|size|b|i|material)(?:=[^>]*)?>", "").Trim();
        }

        internal static string PromptText(ScreenPrompt prompt)
        {
            return Regex.Replace(Regex.Replace(Plain(prompt.GetText()), @"<CMD\d*>", ""), @"[ \t]+", " ").Trim();
        }

        // Reuse the localized label the game uses in pickup/socket prompts.
        // Do not enumerate nearby items, inventory IDs or puzzle state.
        internal static OWItem CarriedItem(ToolModeSwapper tools)
        {
            if (!tools || tools.GetToolMode() != ToolMode.Item) return null;
            var carrying = tools.GetItemCarryTool();
            return carrying ? carrying.GetHeldItem() : null;
        }

        internal static string CurrentTranslation(out string page)
        {
            page = null;
            var tools = Locator.GetToolModeSwapper();
            if (!tools || tools.GetToolMode() != ToolMode.Translator) return null;
            var translator = Field<NomaiTranslator>(tools, "_translator");
            if (!translator || !translator.IsCentered() || translator.IsPuttingAway()) return null;
            var prop = Field<NomaiTranslatorProp>(translator, "_translatorProp");
            if (!prop || !prop.HasNomaiText() || Field<bool>(prop, "_isTranslating")) return null;
            var target = Field<NomaiText>(prop, "_nomaiTextComponent");
            if (!target || !target.IsTranslated(Field<int>(prop, "_currentTextID"))) return null;
            var canvas = Field<Canvas>(prop, "_canvas");
            var field = Field<Text>(prop, "_textField");
            if (!canvas || !canvas.isActiveAndEnabled || !field || !field.isActiveAndEnabled) return null;
            // An already known line can still be animating randomized glyphs on the display.
            var words = Field<List<TranslatorWord>>(prop, "_listDisplayWords");
            if (words == null || words.Count == 0 || words.Any(word => !word.IsTranslated())) return null;
            var text = Plain(field.text);
            if (text.Length > 0) page = HudText.Displayed(Field<Text>(prop, "_pageNumberTextField"));
            return text.Length == 0 ? null : text;
        }

        internal static void AddPrompts(List<ScreenPrompt> result, ScreenPromptList list)
        {
            if (!list || !list.isActiveAndEnabled) return;
            foreach (var prompt in Field<List<ScreenPrompt>>(list, "_listPrompts"))
                if (list.IsDisplaying(prompt)) result.Add(prompt);
        }

        internal static string[] CenterText() =>
            Prompts("_centerList").Select(PromptText).Where(s => s.Length > 0).Distinct().ToArray();

        internal static List<ScreenPrompt> Prompts(params string[] lists)
        {
            var manager = Locator.GetPromptManager();
            var result = new List<ScreenPrompt>();
            if (!manager || !Field<bool>(manager, "_promptsVisible")) return result;
            foreach (var name in lists)
                AddPrompts(result, Field<ScreenPromptList>(manager, name));
            return result;
        }

        private static string CampfireClock()
        {
            if (!PlayerState.IsSleepingAtCampfire()) return null;
            var timer = Object.FindObjectOfType<SleepTimerUI>();
            var text = timer ? Field<Text>(timer, "_text") : null;
            return text && text.isActiveAndEnabled && text.canvasRenderer.GetAlpha() > 0 ? Plain(text.text) : null;
        }

        public object Execute(JObject request)
        {
            var scene = LoadManager.GetCurrentScene();
            var op = (string)request["op"];
            if (scene != OWScene.SolarSystem && scene != OWScene.EyeOfTheUniverse)
            {
                conversation.Clear();
                controls.Invalidate();
                if (scene == OWScene.TitleScreen) return expedition.Execute(request);
                if (scene == OWScene.Credits_Fast || scene == OWScene.Credits_Final ||
                    scene == OWScene.PostCreditsScene)
                    return new { status = "credits", ending = scene == OWScene.Credits_Fast ? "short" : "final" };
                return new { status = "outside_play" };
            }
            expedition.Reset();
            var controller = Locator.GetPlayerController();
            if (!controller || !PlayerData.IsLoaded() || !LateInitializerManager.isDoneInitializing)
                return new { status = "loading" };
            if (PlayerState.IsDead())
            {
                conversation.Clear();
                controls.Invalidate();
                return new { status = "dead" };
            }

            bool paused = OWTime.IsPaused();
            // Reading can freeze world time while dialogue input and translation stay active.
            bool blocked = paused && ((!controls.Held && !OWTime.IsPaused(OWTime.PauseType.Reading)) ||
                OWTime.IsPaused(OWTime.PauseType.Menu) || (OWTime.IsPaused(OWTime.PauseType.System) && !controls.Held) ||
                OWTime.IsPaused(OWTime.PauseType.Loading) || OWTime.IsPaused(OWTime.PauseType.Streaming) ||
                OWTime.IsPaused(OWTime.PauseType.Initializing) || OWTime.IsPaused(OWTime.PauseType.Sleeping));
            bool waking = OWTime.IsPaused(OWTime.PauseType.Sleeping) || PlayerState.IsSleepingAtCampfire();
            var prompts = blocked && !waking ? new List<ScreenPrompt>() : Prompts("_centerList");
            if (op == "dialogue")
            {
                controls.Invalidate();
                return conversation.Act(request, blocked, prompts,
                    () => controls.BeforeDialogue((bool?)request["hold_after"] ?? true));
            }
            if (op == "input") return controls.Begin(request, prompts, blocked);
            if (op != "observe" && op != "log" && op != "changes") return new { status = "invalid_op" };

            var manager = Locator.GetShipLogManager();
            string cursor = null;
            if (manager && manager.GetEntryList() != null)
            {
                var result = log.Read(manager, op, request, out cursor);
                if (op != "observe") return result;
            }
            else if (op != "observe") return new { status = "log_unavailable" };

            var detector = Locator.GetPlayerSectorDetector();
            var frame = detector ? detector.GetPassiveReferenceFrame() : null;
            var resources = Field<PlayerResources>(controller, "_playerResources");
            bool suited = PlayerState.IsWearingSuit();
            var token = controls.Offer(prompts, blocked);
            var tools = Locator.GetToolModeSwapper();
            var item = blocked ? null : CarriedItem(tools);
            var camera = Locator.GetPlayerCameraController();
            var hud = blocked ? new List<ScreenPrompt>() :
                Prompts("_topRightList", "_topLeftList", "_bottomLeftList", "_bottomCenterList");
            string page = null;
            var translated = blocked ? null : CurrentTranslation(out page);
            return new {
                status = "ok", cursor, paused, waking, token, held = controls.Held,
                available_actions = controls.AvailableActions(token),
                hold_seconds_left = controls.HoldSeconds, token_seconds_left = controls.TokenSeconds,
                pause_token = controls.PauseToken, can_meditate = controls.CanMeditate,
                campfire_clock = blocked ? null : CampfireClock(),
                mode = OWInput.GetInputMode().ToString(),
                language = TextTranslation.Get().GetLanguage().ToString(),
                body_motion = blocked ? null : controls.body.Read(),
                environment = new {
                    reference_frame = frame?.GetHUDDisplayName(),
                    grounded = controller.IsGrounded(), in_ship = PlayerState.IsInsideShip(),
                    at_controls = PlayerState.AtFlightConsole(), underwater = PlayerState.IsCameraUnderwater(),
                    zero_g = PlayerState.InZeroG(), map = PlayerState.InMapView(),
                    ship_computer = PlayerState.UsingShipComputer(),
                    look_up_deg = camera && OWInput.GetInputMode() == InputMode.Character ?
                        (double?)Math.Round(camera.GetDegreesY(), 1) : null
                },
                equipment = new {
                    suited, flashlight = PlayerState.IsFlashlightOn(),
                    health_fraction = suited && resources ? (float?)resources.GetHealthFraction() : null,
                    tool = tools ? tools.GetToolMode().ToString() : null,
                    held_item = item ? Plain(item.GetDisplayName()) : null,
                    oxygen_fraction = suited && resources ? (float?)resources.GetOxygenFraction() : null,
                    fuel_fraction = suited && resources ? (float?)resources.GetFuelFraction() : null,
                    boost_fraction = suited && resources ? (float?)resources.GetBoostChargeFraction() : null,
                    can_boost = suited && resources && resources.IsBoosterAllowed() && resources.IsJetpackUsable()
                },
                prompts = prompts.Select(PromptText).Where(s => s.Length > 0).Distinct().ToArray(),
                prompts_before_hold = !blocked && controls.Held && controls.BeforeHold?.Length > 0
                    ? controls.BeforeHold : null,
                hud = hud.Select(PromptText).Where(s => s.Length > 0).Distinct().ToArray(),
                signalscope = blocked ? null : HudText.Scope(),
                markers = blocked ? null : HudText.Markers(),
                messages = blocked ? null : HudText.Messages(),
                computer = blocked ? null : HudText.Computer(manager),
                can_lock = !blocked && controls.flight.CanLock,
                can_match = !blocked && controls.flight.CanMatch,
                target = blocked ? null : controls.flight.Target(),
                ship = blocked ? null : controls.flight.Read(), scout = controls.flight.ReadProbe(),
                dialogue = conversation.Observe(blocked, prompts),
                translation = translated, translation_page = page
            };
        }
    }
}
