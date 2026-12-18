using System;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    internal sealed class Flight
    {
        private ShipCockpitController cockpit;
        private Autopilot autopilot;
        private ShipResources resources;
        private ShipAltimeter altimeter;
        internal bool Landed => PlayerState.AtFlightConsole() && pads && pads.IsLanded();
        internal int Number => eventNumber;
        internal string Latest => lastEvent;
        internal bool Switching => cockpit && Field<bool>(cockpit, "_enteringLandingCam");
        internal bool InLandingView => cockpit && cockpit.UsingLandingCam();
        internal bool ControlsLocked => cockpit && (Time.time < Field<float>(cockpit, "_controlsUnlockTime") ||
            Time.time < Field<float>(cockpit, "_enterFlightConsoleTime") + 0.4f);
        private LandingPadManager pads;
        private ShipDamageController damage;
        private LandingCamera landingCamera;
        private ReferenceFrameTracker targeting;
        private JetpackThrusterController jetpack;
        private string lastEvent;
        private int eventNumber, suitMatches;
        internal int SuitMatches => suitMatches;
        private void SuitMatched() { suitMatches++; }
        private ProbeLauncher handheld, mounted;
        private int photos;

        public bool Flying => autopilot && autopilot.IsFlyingToDestination();
        public bool CanFly => OWInput.GetInputMode() == InputMode.ShipCockpit &&
            cockpit && cockpit.IsAutopilotAvailable() && !Flying;
        public bool CanLock => targeting && (PlayerState.InMapView() ? targeting.IsMapTargetingActive() :
            targeting.IsPlayerTargetingActive() || targeting.IsShipTargetingActive());
        // The game can match a local frame in fog even with manual targeting disabled.
        // Ask only if the control is available. Never expose the automatic target.
        public bool CanMatch
        {
            get
            {
                var mode = OWInput.GetInputMode();
                if (mode == InputMode.ShipCockpit || mode == InputMode.LandingCam)
                    return cockpit && cockpit.IsMatchVelocityAvailable(false);
                if (mode != InputMode.Character || !PlayerState.IsWearingSuit() || !PlayerState.InZeroG()) return false;
                if (!jetpack)
                {
                    jetpack = Object.FindObjectOfType<JetpackThrusterController>();
                    if (jetpack)
                    {
                        var suitPilot = Field<Autopilot>(jetpack, "_autopilot");
                        if (suitPilot) suitPilot.OnMatchedVelocity += SuitMatched;
                    }
                }
                return jetpack && jetpack.IsMatchVelocityAvailable(false);
            }
        }
        internal ProbeLauncher Launcher => PlayerState.AtFlightConsole() ? mounted : handheld;
        public bool PhotoMode
        {
            get
            {
                var launcher = PlayerState.AtFlightConsole() ? mounted : handheld;
                return launcher && launcher.IsEquipped() && launcher.InPhotoMode();
            }
        }

        private void Event(string name) { lastEvent = name; eventNumber++; }
        private void Started() => Event("started");
        private void Aborted() => Event("aborted");
        private void Arrived(float speed) => Event("arrived");
        private void Matched() => Event("matched");
        private void Braking() => Event("braking");
        private void AlreadyThere() => Event("already_there");
        private void Picture(RenderTexture texture, ProbeCamera camera, float time) { photos++; }

        private void Listen(ref ProbeLauncher launcher, ProbeLauncher current)
        {
            if (launcher == current) return;
            if (launcher) launcher.OnTakeSnapshot -= Picture;
            launcher = current;
            if (launcher) launcher.OnTakeSnapshot += Picture;
        }

        public void Connect()
        {
            if (!targeting) targeting = Object.FindObjectOfType<ReferenceFrameTracker>();
            var swapper = Locator.GetToolModeSwapper();
            var current = swapper ? swapper.GetProbeLauncher() : null;
            if (handheld != current) photos = 0;
            Listen(ref handheld, current);
            if (PlayerState.AtFlightConsole() && !cockpit)
            {
                cockpit = Object.FindObjectOfType<ShipCockpitController>();
                if (!cockpit) return;
                Listen(ref mounted, cockpit.GetShipProbeLauncher());
                pads = Field<LandingPadManager>(cockpit, "_landingManager");
                landingCamera = Field<LandingCamera>(cockpit, "_landingCam");
                damage = Object.FindObjectOfType<ShipDamageController>();
                resources = Object.FindObjectOfType<ShipResources>();
                autopilot = Field<Autopilot>(cockpit, "_autopilot");
                if (autopilot)
                {
                    lastEvent = null;
                    eventNumber = 0;
                    autopilot.OnInitFlyToDestination += Started;
                    autopilot.OnAbortAutopilot += Aborted;
                    autopilot.OnArriveAtDestination += Arrived;
                    autopilot.OnMatchedVelocity += Matched;
                    autopilot.OnFireRetroRockets += Braking;
                    autopilot.OnAlreadyAtDestination += AlreadyThere;
                }
            }
        }

        public object ReadProbe()
        {
            var probe = Locator.GetProbe();
            if (!probe) return null;
            return new {
                launched = probe.IsLaunched(), anchored = probe.IsAnchored(), retrieving = probe.IsRetrieving(),
                photo_mode = PhotoMode, photos
            };
        }

        public object Target()
        {
            // true excludes automatic, unselected reference frames.
            if (!CanLock) return null;
            var target = Locator.GetReferenceFrame(true);
            if (target == null) return null;
            var from = PlayerState.AtFlightConsole() ? Locator.GetShipBody() : Locator.GetPlayerBody();
            var camera = cockpit && cockpit.UsingLandingCam() && landingCamera ?
                landingCamera.owCamera : Locator.GetPlayerCamera();
            if (!from || !camera || PlayerState.InMapView()) return new { name = target.GetHUDDisplayName() };
            Vector3 offset = target.GetPosition() - from.GetPosition();
            Vector3 velocity = from.GetVelocity() - target.GetVelocity();
            Vector3 direction = camera.transform.InverseTransformDirection(offset.normalized);
            return new {
                name = target.GetHUDDisplayName(), meters = Math.Round(offset.magnitude),
                closing_mps = Math.Round(Vector3.Dot(velocity, offset.normalized), 1),
                bearing_right_deg = Math.Round(Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg, 1),
                bearing_up_deg = Math.Round(Mathf.Asin(Mathf.Clamp(direction.y, -1, 1)) * Mathf.Rad2Deg, 1)
            };
        }

        private string[] DamageDisplay()
        {
            if (!damage || damage.IsElectricalFailed()) return null;
            var hulls = Field<ShipHull[]>(damage, "_shipHulls");
            var parts = Field<ShipComponent[]>(damage, "_shipComponents");
            return hulls.Where(h => h && h.isDamaged).Select(h => h.hullName)
                .Concat(parts.Where(p => p && p.isDamaged).Select(p => p.componentName))
                .Select(id => Plain(UITextLibrary.GetString(id))).Where(s => s.Length > 0).Distinct().ToArray();
        }

        private void SurfaceSpeeds(ref int? climb, ref int? lateral)
        {
            var target = CanLock ? Locator.GetReferenceFrame(true) : null;
            var ship = Locator.GetShipBody();
            var detector = Field<RulesetDetector>(altimeter, "_shipRulesetDetector");
            var local = detector ? detector.GetPlanetoidRuleset() : null;
            var body = local ? local.GetAttachedOWRigidbody() : null;
            if (ship && body && target != null && target.GetOWRigidBody() == body)
            {
                Vector3 radial = (ship.GetPosition() - body.GetWorldCenterOfMass()).normalized;
                // Compare with the rotating surface at the ship, not the planet's center.
                Vector3 v = ship.GetVelocity() - target.GetPointVelocity(ship.GetPosition());
                climb = Mathf.RoundToInt(Vector3.Dot(v, radial));
                lateral = Mathf.RoundToInt(Vector3.ProjectOnPlane(v, radial).magnitude);
            }
        }

        internal bool GaugeSpeeds(out int? climb, out int? lateral)
        {
            climb = lateral = null;
            if (PlayerState.InMapView() || !damage || damage.IsElectricalFailed()) return false;
            if (!altimeter) altimeter = Object.FindObjectOfType<ShipAltimeter>();
            if (!altimeter || !altimeter.isActiveAndEnabled || !altimeter.AltimeterIsActive()) return false;
            SurfaceSpeeds(ref climb, ref lateral);
            return climb.HasValue && lateral.HasValue;
        }

        private object Instruments()
        {
            if (PlayerState.InMapView() || !damage || damage.IsElectricalFailed()) return null;
            if (!altimeter) altimeter = Object.FindObjectOfType<ShipAltimeter>();
            if (!altimeter || !altimeter.isActiveAndEnabled || !altimeter.AltimeterIsActive()) return null;
            // The gauge estimates clearance over local terrain, not range to the target.
            float altitude = altimeter.GetShipAltitudeAboveTerrain();
            int? climb = null, lateral = null;
            SurfaceSpeeds(ref climb, ref lateral);
            return new {
                clearance_m = Mathf.Max(0, Mathf.RoundToInt(altitude)),
                climb_mps = climb, lateral_mps = lateral
            };
        }

        public object Read()
        {
            if (!PlayerState.AtFlightConsole() || !cockpit || !autopilot) return null;
            return new {
                landed = Landed, instruments = Instruments(), landing_camera = cockpit.UsingLandingCam(),
                damaged = DamageDisplay(),
                can_autopilot = CanFly, autopilot = Flying, aligning = autopilot.IsLiningUpDestination(),
                matching_velocity = autopilot.IsMatchingVelocity(), last_event = lastEvent, event_number = eventNumber,
                fuel_fraction = resources ? (float?)resources.GetFractionalFuel() : null,
                oxygen_fraction = resources ? (float?)resources.GetFractionalOxygen() : null
            };
        }
    }
}
