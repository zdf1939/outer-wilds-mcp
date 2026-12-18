using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    // Only contributes named, bounded inputs to the game's own input layer. No OS input.
    internal sealed partial class Controls
    {
        private const string PatchId = "OuterWildsMCP.Bridge.Input";
        private const OWTime.PauseType HoldFlag = OWTime.PauseType.System;
        private static Controls active;
        private static readonly PropertyInfo Pressed = AccessTools.Property(typeof(AbstractCommands), "IsActiveThisFrame");
        private static readonly PropertyInfo DownTime = AccessTools.Property(typeof(AbstractCommands), "InputStartedTime");
        private static readonly PropertyInfo Value = AccessTools.Property(typeof(AbstractCommands), "AxisValue");
        private static readonly PropertyInfo Accumulated = AccessTools.Property(typeof(AbstractCommands), "AxisValueAccumulated");
        private readonly Dictionary<IInputCommands, Vector2> inputs = new Dictionary<IInputCommands, Vector2>();
        internal readonly Flight flight = new Flight();
        internal readonly Walk walk = new Walk();
        private InputMode mode;
        private OWScene scene;
        private float started, sweepSeconds, until, releaseAt, settleUntil;
        private bool holdAfter, claimed, applying, first, releasing;
        private int releaseFrames;
        private string token, signature, previous, invalidatedBy, focus;
        private OWScene offeredScene;
        private InputMode offeredMode;
        private bool offeredHeld;
        public int TokenSeconds => token == null ? 0 : Mathf.Max(0, Mathf.CeilToInt(expires - Time.realtimeSinceStartup));
        private float expires;
        private bool oldBackground;
        private string verb;
        internal int Handoffs { get; private set; }
        internal bool Owned { get; private set; }
        internal event Action HandedOff;
        private bool dialogueHold;
        private float dialogueEnd;
        internal event Action<string> ControlLost;
        private void HandOff(string reason = "interrupted")
        {
            if (!Owned && !Running && !dialogueHold && token == null) return;
            if (Owned || Running || dialogueHold || Held) ControlLost?.Invoke(reason);
            Owned = dialogueHold = false;
            body.Reset();
            ClearPhotos();
            Handoffs++;
            HandedOff?.Invoke();
        }

        // The native dialogue releases Reading before restoring character controls.
        // Wait for the first frame that is safe for a system hold, without changing
        // the player's reading preferences or interfering with a new conversation.
        private void CheckDialogueEnd()
        {
            if (!dialogueHold || Running) return;
            if (!PlayScene || Menu || PlayerState.IsDead()) { dialogueHold = false; return; }
            if (PlayerState.InConversation() || OWInput.GetInputMode() == InputMode.Dialogue)
            {
                dialogueEnd = 0;
                return;
            }
            if (dialogueEnd == 0) dialogueEnd = Time.realtimeSinceStartup + 1f;
            if (Time.realtimeSinceStartup > dialogueEnd) { dialogueHold = false; return; }
            if (OWInput.GetInputMode() != InputMode.Character || OWTime.IsPaused()) return;
            Hold();
            dialogueHold = false;
        }
        public bool Held => claimed && OWTime.IsPaused(HoldFlag);
        public int HoldSeconds => Held ? Mathf.Max(0, Mathf.CeilToInt(releaseAt - Time.realtimeSinceStartup)) : 0;
        public string[] BeforeHold { get; private set; }
        public bool Running { get; private set; }
        public string Result { get; private set; }
        public int Elapsed { get; private set; }
        public bool CanCapture => PlayScene && !Menu && (!OWTime.IsPaused(HoldFlag) || Held);
        private static bool PlayScene => LoadManager.GetCurrentScene() == OWScene.SolarSystem ||
            LoadManager.GetCurrentScene() == OWScene.EyeOfTheUniverse;
        private static bool Sleeping => OWTime.IsPaused(OWTime.PauseType.Sleeping) || PlayerState.IsSleepingAtCampfire();
        private static bool Menu => OWTime.IsPaused(OWTime.PauseType.Menu) ||
            OWInput.GetInputMode() == InputMode.Menu || OWInput.GetInputMode() == InputMode.KeyboardInput ||
            OWInput.GetInputMode() == InputMode.Rebinding;

        public void Install()
        {
            if (new[] { Pressed, DownTime, Value, Accumulated }.Any(p => p == null))
                throw new MissingMemberException();
            active = this;
            new Harmony(PatchId).Patch(AccessTools.Method(typeof(OWInput), "Update"),
                postfix: new HarmonyMethod(typeof(Controls), nameof(AfterInput)));
            OWTime.OnPause += PauseChanged;
            oldBackground = Application.runInBackground;
            Application.runInBackground = true;
        }

        public void Stop()
        {
            if (active != this) return;
            EndBurst();
            active = null;
            Running = false;
            Release();
            OWTime.OnPause -= PauseChanged;
            Application.runInBackground = oldBackground;
        }

        private void PauseChanged(OWTime.PauseType flag)
        {
            // Never release another owner's system pause.
            if (flag == HoldFlag && !applying) claimed = false;
        }

        private void Release()
        {
            if (Held) OWTime.Unpause(HoldFlag);
            BeforeHold = null;
            claimed = false;
        }

        private void Hold()
        {
            if (!PlayScene || OWTime.IsPaused() || Menu || PlayerState.IsDead() ||
                OWInput.GetInputMode() == InputMode.Dialogue ||
                (OWInput.GetInputMode() == InputMode.None && !PlayerState.IsSleepingAtCampfire())) return;
            // Some native prompts disappear on a system pause. Save only
            // text displayed on this frame and label it as historical.
            BeforeHold = CenterText();
            applying = true;
            try
            {
                OWTime.Pause(HoldFlag);
                claimed = true;
                releaseAt = Time.realtimeSinceStartup + 300f;
            }
            finally { applying = false; }
        }

        private static bool PhysicalInput()
        {
            return InputLibrary.pause.IsNewlyPressed() || InputLibrary.cancel.IsNewlyPressed() ||
                InputLibrary.interact.IsNewlyPressed() || InputLibrary.jump.IsNewlyPressed() ||
                InputLibrary.moveXZ.GetAxisValue(false).sqrMagnitude > 0.03f ||
                InputLibrary.look.GetAxisValue(false).sqrMagnitude > 0.12f ||
                InputLibrary.thrustUp.IsPressed(0f) || InputLibrary.thrustDown.IsPressed(0f) ||
                InputLibrary.flashlight.IsNewlyPressed() || InputLibrary.signalscope.IsNewlyPressed() ||
                InputLibrary.lockOn.IsNewlyPressed() || InputLibrary.autopilot.IsNewlyPressed() ||
                InputLibrary.matchVelocity.IsPressed(0f) || InputLibrary.landingCamera.IsNewlyPressed() ||
                InputLibrary.toolOptionLeft.IsNewlyPressed() || InputLibrary.toolOptionRight.IsNewlyPressed() ||
                InputLibrary.toolOptionUp.IsNewlyPressed() || InputLibrary.toolOptionDown.IsNewlyPressed() ||
                InputLibrary.map.IsNewlyPressed() || InputLibrary.boost.IsNewlyPressed() ||
                InputLibrary.rollMode.IsNewlyPressed() || InputLibrary.interactSecondary.IsNewlyPressed() ||
                InputLibrary.toolActionSecondary.IsNewlyPressed() || InputLibrary.probeRetrieve.IsNewlyPressed() ||
                InputLibrary.probeLaunch.IsNewlyPressed() || InputLibrary.toolActionPrimary.IsNewlyPressed();
        }

        private static void AfterInput()
        {
            var pad = active;
            if (pad == null || (!pad.Running && !pad.claimed && !pad.Owned && pad.token == null)) return;
            try { pad.Apply(); }
            catch
            {
                pad.HandOff();
                pad.holdAfter = false;
                pad.Finish("game_error");
                pad.Release();
            }
        }

        // UpdateFromAction has already sampled physical devices and cleared last frame's
        // contribution. The engine does the usual edge, release, consumption and mode checks.
        private void Apply()
        {
            bool manual = PlayScene && !Menu && (PhysicalInput() ||
                OWInput.GetInputMode() == InputMode.Dialogue && (InputLibrary.select.IsNewlyPressed() ||
                InputLibrary.up.IsNewlyPressed() || InputLibrary.down.IsNewlyPressed()));
            if (!PlayScene || Menu || manual)
            {
                if (manual || !PlayScene || (Menu && !OwnMenu())) HandOff(manual ? "manual_input" : Menu ? "menu" : "scene_changed");
                Invalidate(manual ? "manual_input" : Menu ? "menu" : "scene_changed");
                Release();
                holdAfter = false;
                if (Running) Finish("interrupted");
                return;
            }
            if (!Running) return;
            if (pendingUnbuckle) { Unbuckle(); return; }
            if (releasing) { releaseFrames++; return; }
            var current = OWInput.GetInputMode();
            bool zooming = verb == "primary" && mode == InputMode.Character && current == InputMode.ScopeZoom;
            if (LoadManager.GetCurrentScene() != scene || PlayerState.IsDead() ||
                (current != mode && (strict || verb != "wait") && !zooming) ||
                OWTime.IsPaused(HoldFlag) || OWTime.IsPaused(OWTime.PauseType.Loading))
            {
                releasing = true;
                Result = "context_changed";
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (verb == "burst") SampleBurst(now);
            string endAim = null;
            if (verb == "aim")
            {
                inputs.Clear();
                endAim = walk.Aim(sweepSeconds > 0 ? (now - started) / sweepSeconds : 1f, out float yaw, out float pitch);
                if (endAim == null)
                {
                    if (walk.Inertial)
                    {
                        Axis(InputLibrary.yaw, yaw);
                        Axis(InputLibrary.pitch, pitch);
                    }
                    else Stick(InputLibrary.look, yaw, pitch);
                }
                else Result = endAim;
            }
            if (endAim != null || (!first && now >= until))
            {
                if (verb == "aim" && endAim == null) Result = "aim_incomplete";
                releasing = true;
                releaseFrames = 1;
                // Grounded walking needs a few frames to brake and refresh the focus prompt.
                if (holdAfter && (verb == "move" || verb == "aim") && mode == InputMode.Character &&
                    Locator.GetPlayerController() && Locator.GetPlayerController().IsGrounded())
                    settleUntil = now + 0.13f;
                return;
            }
            foreach (var pair in inputs) Press(pair.Key, pair.Value, verb == "burst" ? now : started);
            first = false;
        }

        private static void Press(IInputCommands cmd, Vector2 value, float since)
        {
            DownTime.SetValue(cmd, since);
            Pressed.SetValue(cmd, true);
            Value.SetValue(cmd, value);
            Accumulated.SetValue(cmd, value);
        }

        public void Tick()
        {
            CheckMenu();
            CheckDialogueEnd();
            if (claimed && (!PlayScene || Time.realtimeSinceStartup > releaseAt || !Held ||
                Menu || PlayerState.IsDead() || OWTime.IsPaused(OWTime.PauseType.Loading)))
            {
                if (!PlayScene || Time.realtimeSinceStartup >= releaseAt) HandOff(PlayScene ? "hold_expired" : "scene_changed");
                Invalidate(Time.realtimeSinceStartup >= releaseAt ? "expired" : "pause_changed");
                Release();
            }
            if (!Running) return;
            if (!PlayScene || LoadManager.GetCurrentScene() != scene || PlayerState.IsDead())
            {
                holdAfter = false;
                Finish("scene_changed");
            }
            else if (CheckStop() || CheckTransition()) return;
            else if (releaseFrames >= 2 && Time.realtimeSinceStartup >= settleUntil) Finish(Result);
            else if (Time.realtimeSinceStartup > until + 1.5f)
            {
                holdAfter = false;
                HandOff();
                Finish("interrupted");
            }
        }

        private void Finish(string result)
        {
            EndBurst();
            Running = false;
            inputs.Clear();
            Result = result;
            Elapsed = Mathf.RoundToInt((Time.realtimeSinceStartup - started) * 1000f);
            if (holdAfter)
            {
                if (OWInput.GetInputMode() == InputMode.Dialogue || PlayerState.InConversation())
                {
                    dialogueHold = true;
                    dialogueEnd = 0;
                }
                else Hold();
            }
        }

        public void Invalidate(string reason = "context_changed")
        {
            if (token == null) return;
            previous = token;
            invalidatedBy = reason;
            token = null;
        }
        internal void ClaimRecording()
        {
            Owned = true;
            Invalidate("consumed");
        }

        public void BeforeDialogue(bool park)
        {
            Owned = true;
            dialogueHold = park;
            dialogueEnd = 0;
            Release();
        }

        public string Offer(List<ScreenPrompt> prompts, bool blocked, bool observing = true)
        {
            flight.Connect();
            var current = OWInput.GetInputMode();
            if (!CanCapture || Running || (blocked && !OWTime.IsPaused(OWTime.PauseType.Sleeping)) ||
                current == InputMode.Dialogue || current == InputMode.Rebinding ||
                (current == InputMode.None && !Sleeping))
            {
                Invalidate();
                return null;
            }
            var tool = Locator.GetToolModeSwapper();
            var item = CarriedItem(tool);
            var target = Locator.GetReferenceFrame(true);
            var here = LoadManager.GetCurrentScene();
            string key = string.Join("|", Sleeping, PlayerState.IsInsideShip(), PlayerState.AtFlightConsole(),
                PlayerState.IsWearingSuit(), flight.Flying, flight.CanLock, flight.CanMatch,
                tool ? tool.GetToolMode() : ToolMode.None, item ? item.GetInstanceID() : 0,
                target?.GetHashCode(), target?.GetHUDDisplayName());
            string center = string.Join("/", prompts.Select(p => p.GetHashCode() + ":" + PromptText(p)));
            float now = Time.realtimeSinceStartup;
            if (token != null)
            {
                if (here != offeredScene) Invalidate("scene_changed");
                else if (now >= expires) Invalidate("expired");
                else if (current != offeredMode) Invalidate("mode_changed");
                else if (Held != offeredHeld) Invalidate("pause_changed");
                else if (key != signature) Invalidate("equipment_or_target_changed");
                // A transient prompt never redirects an interaction. Locomotion can ignore text flicker.
                else if (center != focus && (observing || !Motion(verb))) Invalidate("interaction_changed");
            }
            if (token == null)
            {
                offeredScene = here;
                offeredMode = current;
                offeredHeld = Held;
                signature = key;
                focus = center;
                token = Guid.NewGuid().ToString("N");
                expires = Held ? releaseAt : now + 60f;
            }
            else if (observing && !Held) expires = now + 60f;
            return token;
        }

        private void Button(IInputCommands command) => inputs[command] = Vector2.right;
        private void Axis(IInputCommands command, float amount)
        {
            if (amount != 0) inputs[command] = new Vector2(amount /
                (Mathf.Max(0.001f, command.Sensitivity) * command.InversionFactor), 0);
        }
        private void Stick(IInputCommands command, float x, float y)
        {
            if (x != 0 || y != 0) inputs[command] = new Vector2(x * command.XInversionFactor,
                y * command.InversionFactor) / Mathf.Max(0.001f, command.Sensitivity);
        }

        private bool Prepare(string action)
        {
            var swapper = Locator.GetToolModeSwapper();
            var tool = swapper ? swapper.GetToolMode() : ToolMode.None;
            var probe = Locator.GetProbe();
            switch (action)
            {
                case "burst": case "wait": case "move": case "steer": case "aim": break;
                case "wake": case "interact": Button(InputLibrary.interact); break;
                case "secondary": Button(InputLibrary.interactSecondary); break;
                case "jump": Button(InputLibrary.jump); break;
                case "boost": Button(InputLibrary.boost); break;
                case "roll": Button(InputLibrary.rollMode); break;
                case "flashlight": Button(InputLibrary.flashlight); break;
                case "extend": if (mode != InputMode.Roasting) return false; Axis(InputLibrary.extendStick, 1); break;
                case "retract": if (mode != InputMode.Roasting) return false; Axis(InputLibrary.extendStick, -1); break;
                case "cancel": case "leave_seat": Button(InputLibrary.cancel); break;
                case "map": Button(InputLibrary.map); break;
                case "zoom_in": Button(InputLibrary.mapZoomIn); break;
                case "zoom_out": Button(InputLibrary.mapZoomOut); break;
                case "scope": Button(InputLibrary.signalscope); break;
                case "primary": Button(InputLibrary.toolActionPrimary); break;
                case "alternate": Button(InputLibrary.toolActionSecondary); break;
                case "tool_left": Button(InputLibrary.toolOptionLeft); break;
                case "tool_right": Button(InputLibrary.toolOptionRight); break;
                case "tool_up": Button(InputLibrary.toolOptionUp); break;
                case "tool_down": Button(InputLibrary.toolOptionDown); break;
                case "equip":
                    if (tool == ToolMode.Probe || (!PlayerState.IsWearingSuit() && !PlayerState.AtFlightConsole())) return false;
                    Button(InputLibrary.probeLaunch); break;
                case "launch":
                    if (tool != ToolMode.Probe || !probe || probe.IsLaunched() || flight.PhotoMode) return false;
                    Button(InputLibrary.toolActionPrimary); break;
                case "photo":
                    if (tool != ToolMode.Probe || !probe || !(probe.IsLaunched() || flight.PhotoMode)) return false;
                    Button(InputLibrary.toolActionPrimary); break;
                case "recall":
                    if (tool != ToolMode.Probe || !probe || !probe.IsLaunched() || probe.IsRetrieving()) return false;
                    Button(InputLibrary.probeRetrieve); break;
                case "lock": if (!flight.CanLock) return false; Button(InputLibrary.lockOn); break;
                case "match":
                    if (!flight.CanMatch) return false;
                    Button(InputLibrary.matchVelocity); break;
                case "landing_camera": Button(InputLibrary.landingCamera); break;
                case "autopilot": if (!flight.CanFly) return false; Button(InputLibrary.autopilot); break;
                case "abort": if (!flight.Flying) return false; Button(InputLibrary.autopilot); break;
                case "log_mode": Button(InputLibrary.swapShipLogMode); break;
                case "mark": Button(InputLibrary.markEntryOnHUD); break;
                case "scroll_up": if (mode != InputMode.ShipComputer) return false; Axis(InputLibrary.scrollLogText, 1); break;
                case "scroll_down": if (mode != InputMode.ShipComputer) return false; Axis(InputLibrary.scrollLogText, -1); break;
                case "select": Button(InputLibrary.select); break;
                case "up": Button(InputLibrary.up); break;
                case "down": Button(InputLibrary.down); break;
                case "left": Button(InputLibrary.left); break;
                case "right": Button(InputLibrary.right); break;
                default: return false;
            }
            return true;
        }

        public object Begin(JObject request, List<ScreenPrompt> prompts, bool blocked)
        {
            verb = (string)request["action"];
            string given = (string)request["token"];
            if (verb == "resume_menu") return Resume(given);
            var offered = Offer(prompts, blocked, false);
            if (offered == null || offered != given)
                return new { status = "stale", token_reason = given == previous ? invalidatedBy : "unknown_token" };
            if (verb == "pause_menu") return Pause();
            mode = OWInput.GetInputMode();
            scene = LoadManager.GetCurrentScene();
            bool ship = mode == InputMode.ShipCockpit || mode == InputMode.LandingCam;
            bool sleeping = Sleeping;
            if (verb == "release" || verb == "hold")
            {
                Invalidate();
                if (verb == "release") { HandOff("released"); Release(); }
                else if (!Held) Hold();
                return new { status = Held == (verb == "hold") ? "ok" : "unavailable", held = Held };
            }
            if (sleeping && verb != "wake" && verb != "wait" || !sleeping && verb == "wake" ||
                (string)request["group"] == "pilot" && !ship || (string)request["group"] == "explore" &&
                ship && (verb == "move" || verb == "jump" || verb == "boost")) return new { status = "unavailable" };
            float x = (float?)request["right"] ?? 0, z = (float?)request["forward"] ?? 0;
            float y = (float?)request["up"] ?? 0, yaw = (float?)request["turn"] ?? 0, pitch = (float?)request["pitch"] ?? 0;
            int ms = (int)request["duration_ms"];
            if (ms < 50 || ms > (verb == "wait" && (bool?)request["listen"] == true ? 10000 : 7000) || new[] { x, z, y, yaw, pitch }.Any(v => !(Math.Abs(v) <= 1)))
                return new { status = "invalid_input" };
            inputs.Clear();
            float px = (float?)request["x"] ?? -1, py = (float?)request["y"] ?? -1;
            float? horizontal = (float?)request["right_deg"], vertical = (float?)request["up_deg"];
            bool byAngle = horizontal != null || vertical != null;
            if (verb == "aim" && (byAngle
                ? request["x"] != null || request["y"] != null ||
                    !(Math.Abs(horizontal ?? 0) <= 180 && Math.Abs(vertical ?? 0) <= 90)
                : !(px >= 0 && px <= 1 && py >= 0 && py <= 1)))
                return new { status = "invalid_input" };
            if (!Prepare(verb) || !walk.Begin(verb == "aim", px, py, horizontal, vertical))
                return new { status = "unavailable" };
            if (!ship || mode == InputMode.LandingCam)
            {
                Stick(InputLibrary.moveXZ, x, z);
                Stick(InputLibrary.look, yaw, pitch);
            }
            if (ship || PlayerState.IsWearingSuit() || mode == InputMode.ModelShip)
            {
                Axis(InputLibrary.thrustX, x);
                Axis(InputLibrary.thrustZ, z);
            }
            if (ship || (PlayerState.IsWearingSuit() && PlayerState.InZeroG()) || mode == InputMode.ModelShip)
            {
                Axis(InputLibrary.yaw, yaw);
                Axis(InputLibrary.pitch, pitch);
            }
            if (y > 0) Axis(InputLibrary.thrustUp, y);
            if (y < 0) Axis(InputLibrary.thrustDown, -y);
            strict = (bool?)request["strict"] == true;
            if (strict && verb == "primary" && (!Locator.GetToolModeSwapper() ||
                Locator.GetToolModeSwapper().GetToolMode() != ToolMode.Translator))
                return new { status = "unavailable" };
            if (strict && (sleeping || (!ship && mode != InputMode.Character && mode != InputMode.ScopeZoom) ||
                ship && verb != "steer" && verb != "roll" && verb != "match" && verb != "wait"))
                return new { status = "unavailable" };
            if ((bool?)request["sequence_start"] != false)
            {
                string stop = PrepareLimits(request);
                if (stop != null) return new { status = stop.EndsWith("_unavailable") ? "unavailable" : "event_reached",
                    stopped_on = stop, limits = LimitReadout, elapsed_ms = 0 };
            }
            if (verb == "photo" && flight.Launcher)
            {
                photoLimit = 1;
                photoWidth = 640;
                Taken = 0;
                Photos = new JArray();
                launcher = flight.Launcher;
                launcher.OnTakeSnapshot += OnPhoto;
            }
            if (verb == "burst" && !BeginBurst(request)) return new { status = "unavailable" };
            Owned = true;
            dialogueHold = false;
            StartChecks(request, (bool?)request["sequence_start"]);
            Invalidate("consumed");
            Release();
            holdAfter = (bool)request["hold_after"];
            first = true;
            releasing = false;
            releaseFrames = 0;
            started = Time.realtimeSinceStartup;
            if ((bool?)request["sequence_start"] != false) body.Start = started;
            settleUntil = 0;
            sweepSeconds = verb == "aim" && (string)request["motion"] == "smooth" ? ms / 1000f : 0;
            until = started + ms / 1000f + (sweepSeconds > 0 ? 0.2f : 0);
            Result = "input_sent";
            Running = true;
            return null;
        }
    }
}
