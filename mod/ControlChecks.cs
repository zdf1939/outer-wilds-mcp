using System;
using System.Linq;
using UnityEngine;
using static OuterWildsMCP.Explorer;
using Newtonsoft.Json.Linq;

namespace OuterWildsMCP
{
    internal sealed partial class Controls
    {
        private PauseMenuManager pauseMenu;
        internal string PauseToken { get; private set; }
        private bool watchingMenu;
        private bool strict, wasSeated, wasMap;
        private bool pendingUnbuckle, wasLanded, wasFlying;
        internal int? CockpitReadyMs { get; private set; }
        private int baseline, readyFrame;
        private float transitionDeadline, contactSince;
        private bool waitForDeparture;
        private string[] stopOn = Array.Empty<string>();
        private string translation;
        private bool Wants(string name) => name != null && Array.IndexOf(stopOn, name) >= 0;
        internal readonly BodyMotion body = new BodyMotion();
        private string[] center;
        public string Transition { get; private set; }
        public string StoppedOn { get; private set; }

        private static bool Motion(string name) => name == "move" || name == "jump" || name == "boost" ||
            name == "steer" || name == "roll" || name == "aim" || name == "wait";

        internal object Continue(JObject step)
        {
            if (Running || !PlayScene || LoadManager.GetCurrentScene() != scene || PlayerState.IsDead() ||
                Menu || OWTime.IsPaused() || OWInput.GetInputMode() != mode ||
                wasSeated != PlayerState.AtFlightConsole()) return new { status = "context_changed" };
            var prompts = Prompts("_centerList");
            var next = Offer(prompts, false);
            if (next == null) return new { status = "context_changed" };
            step["token"] = next;
            return Begin(step, prompts, false);
        }

        internal void Abort()
        {
            HandOff();
            holdAfter = false;
            if (Running) Finish("interrupted");
        }

        internal void Park() { if (!Held) Hold(); }

        private bool OwnMenu()
        {
            if (!PlayScene || !pauseMenu || !pauseMenu.IsOpen() || !OWTime.IsPaused(OWTime.PauseType.Menu) ||
                OWInput.GetInputMode() != InputMode.Menu) return false;
            var stack = MenuStackManager.SharedInstance;
            return stack != null && stack.GetMenuCount() == 1 && stack.Peek() == Field<Menu>(pauseMenu, "_pauseMenu");
        }

        private void CheckMenu()
        {
            if (!watchingMenu) return;
            if (ManualMenuInput()) HandOff("manual_input");
            else if (PauseToken != null && !OwnMenu()) HandOff("menu");
        }

        private object Pause()
        {
            var listener = Locator.GetPauseCommandListener();
            if (!listener || Field<int>(listener, "_pauseCommandLockCount") > 0 || Sleeping ||
                (OWTime.IsPaused() && !Held)) return new { status = "unavailable" };
            var menus = Locator.GetSceneMenuManager();
            if (!menus) return new { status = "unavailable" };
            pauseMenu = menus.pauseMenu;
            if (!pauseMenu || pauseMenu.IsOpen()) return new { status = "unavailable" };
            bool held = Held;
            Invalidate("pause_changed");
            Release();
            if (!pauseMenu.TryOpenPauseMenu() || !pauseMenu.IsOpen())
            {
                if (held) Hold();
                return new { status = "unavailable" };
            }
            watchingMenu = true;
            return null;
        }

        private object Resume(string given)
        {
            CheckMenu();
            if (PauseToken == null || given != PauseToken)
                return new { status = "stale", token_reason = "menu_changed" };
            PauseToken = null;
            watchingMenu = false;
            Field<Menu>(pauseMenu, "_pauseMenu").EnableMenu(false);
            return null;
        }

        internal object ConfirmMenu(bool opening)
        {
            // ChangeInputMode and RestorePreviousInputs land on the next input update.
            if (opening)
            {
                CheckMenu();
                if (!watchingMenu || !OwnMenu())
                {
                    watchingMenu = false;
                    return new { status = "menu_changed" };
                }
                PauseToken = Guid.NewGuid().ToString("N");
                return new { status = "ok", action = "pause" };
            }
            if (!PlayScene || !pauseMenu || pauseMenu.IsOpen() || Menu || PhysicalInput())
                return new { status = "interrupted" };
            Hold();
            return new { status = "ok", action = "resume", held = Held };
        }

        private void StartChecks(JObject request, bool? sequenceStart)
        {
            wasMap = PlayerState.InMapView();
            wasSeated = PlayerState.AtFlightConsole();
            pendingUnbuckle = false;
            CockpitReadyMs = null;
            wasLanded = flight.Landed;
            wasFlying = flight.Flying;
            Transition = StoppedOn = null;
            var condition = request["stop_on"];
            stopOn = condition is JArray many ? many.Values<string>().ToArray() :
                (string)condition == null ? Array.Empty<string>() : new[] { (string)condition };
            body.Begin(request, sequenceStart == false);
            baseline = wasSeated ? flight.Number : flight.SuitMatches;
            if (sequenceStart == false) return;
            // A launch/jump may start on the ground. Wait for departure before testing return.
            waitForDeparture = sequenceStart == true && (Wants("landed") && flight.Landed ||
                Wants("grounded") && Locator.GetPlayerController().IsGrounded());
            contactSince = -1;
            center = Wants("prompt") ? CenterText().Concat(BeforeHold ?? new string[0]).ToArray() : null;
            translation = Wants("translated") ? CurrentTranslation(out _) : null;
        }

        private bool OnGround(string condition)
        {
            bool contact = condition == "landed" ? flight.Landed : Locator.GetPlayerController().IsGrounded();
            if (!contact)
            {
                waitForDeparture = false;
                contactSince = -1;
                return false;
            }
            if (waitForDeparture) return false;
            if (condition == "grounded") return true;
            // A single physics tick of pad contact can be a bounce. Keep ship.landed native.
            if (contactSince < 0) contactSince = Time.time;
            return Time.time - contactSince >= 0.4f;
        }

        private bool CheckStop()
        {
            string signal = wasSeated ? (flight.Number != baseline ? flight.Latest : null) :
                flight.SuitMatches != baseline ? "matched" : null;
            if (StoppedOn == null) StoppedOn = body.Sample(Wants);
            if (StoppedOn == null) StoppedOn = CheckLimits();
            if (StoppedOn == null && signal == "matched" && verb == "match") StoppedOn = signal;
            if (StoppedOn == null)
            {
                foreach (string condition in stopOn)
                {
                    if (signal == condition ||
                        (condition == "grounded" && !wasSeated || condition == "landed" && wasSeated) && OnGround(condition) ||
                        condition == "prompt" && CenterText().Except(center).Any() ||
                        condition == "dialogue" && OWInput.GetInputMode() == InputMode.Dialogue ||
                        condition == "translated" && CurrentTranslation(out _) is string text && text != translation)
                    {
                        StoppedOn = condition;
                        break;
                    }
                }
            }
            if (StoppedOn != null)
            {
                Finish(StoppedOn.EndsWith("_unavailable") ? "unavailable" : "event_reached");
                return true;
            }
            if (strict && (OWInput.GetInputMode() != mode || wasSeated != PlayerState.AtFlightConsole()))
            {
                Finish("context_changed");
                return true;
            }
            return false;
        }

        private void Unbuckle()
        {
            pendingUnbuckle = false;
            if (LoadManager.GetCurrentScene() != scene || PlayerState.IsDead() || OWTime.IsPaused() ||
                !PlayerState.AtFlightConsole() || OWInput.GetInputMode() != InputMode.ShipCockpit ||
                flight.Switching || flight.InLandingView || flight.ControlsLocked ||
                flight.Landed != wasLanded || flight.Flying != wasFlying || Time.realtimeSinceStartup >= transitionDeadline)
            {
                holdAfter = false;
                Finish("context_changed");
                return;
            }
            Press(InputLibrary.cancel, Vector2.right, Time.realtimeSinceStartup);
        }

        // Stop contributing input immediately. Native updates and rendering must continue
        // during the return from the black landing monitor to the forward camera.
        private bool CheckTransition()
        {
            if (strict) return false;
            var current = OWInput.GetInputMode();
            bool seated = PlayerState.AtFlightConsole();
            bool map = PlayerState.InMapView();
            if (Transition == null)
            {
                if ((verb == "landing_camera" || (mode == InputMode.LandingCam &&
                    (verb == "leave_seat" || verb == "cancel") && seated)) &&
                    (flight.Switching || current != mode ||
                    flight.InLandingView != (mode == InputMode.LandingCam)))
                    Transition = mode == InputMode.LandingCam ? "cockpit" : "landing_camera";
                else if ((verb == "map" || verb == "cancel") && map != wasMap)
                    Transition = map ? "enter_map" : "exit_map";
                else if ((verb == "interact" || verb == "leave_seat" || verb == "cancel") && wasSeated != seated)
                    Transition = seated ? "enter_seat" : "leave_seat";
                if (Transition == null) return false;
                releasing = true;
                readyFrame = -1;
                transitionDeadline = Time.realtimeSinceStartup + 3f;
            }
            if (Time.realtimeSinceStartup >= transitionDeadline)
            {
                holdAfter = false;
                Finish("transition_timeout");
                return true;
            }
            var cam = Locator.GetPlayerCameraController();
            var starMap = Locator.GetMapController();
            if (Transition == "enter_seat") flight.Connect();
            bool stable = Transition == "enter_map" ? map && current == InputMode.Map && starMap &&
                Field<float>(starMap, "_revealTimer") >= Field<float>(starMap, "_revealLength") :
                Transition == "exit_map" ? !map && current != InputMode.Map && current != InputMode.None :
                Transition == "enter_seat" ? seated && current == InputMode.ShipCockpit && !flight.ControlsLocked :
                Transition == "leave_seat" ? !seated && current == InputMode.Character :
                Transition == "landing_camera" ? seated && current == InputMode.LandingCam && flight.InLandingView :
                seated && current == InputMode.ShipCockpit && !flight.InLandingView;
            if (!stable || flight.Switching || (!map && (!cam || Field<bool>(cam, "_isSnapping") ||
                Field<bool>(cam, "_isSnapZooming")))) readyFrame = -1;
            else if (readyFrame < 0) readyFrame = Time.renderedFrameCount;
            else if (Time.renderedFrameCount > readyFrame)
            {
                if (Transition == "cockpit" && verb == "leave_seat")
                {
                    // The first cancel was consumed by ExitLandingView. Wait for
                    // both camera animations and a rendered cockpit before a new edge.
                    CockpitReadyMs = Mathf.RoundToInt((Time.realtimeSinceStartup - started) * 1000);
                    Transition = "leave_seat";
                    readyFrame = -1;
                    pendingUnbuckle = true;
                }
                else Finish("transition_complete");
            }
            return true;
        }
    }
}
