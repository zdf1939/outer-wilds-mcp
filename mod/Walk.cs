using System;
using UnityEngine;

namespace OuterWildsMCP
{
    // The ground is moving through space. Compare positions in the same local
    // frame only. Walking onto another platform invalidates this measurement.
    internal sealed class Walk
    {
        private OWRigidbody floor;
        private Transform player;
        private Transform camera;
        private Vector3 start, goal, origin, initialUp, initialRight;
        private float arc, lift;
        private bool targeted, airborne, checkYaw;
        private Vector3 lastLook;
        private Vector2 rate;
        private float sampledAt;
        private InputMode mode;
        internal bool PitchLimited { get; private set; }
        public bool Inertial { get; private set; }

        public bool Begin(bool aim, float x, float y, float? rightDeg, float? upDeg)
        {
            floor = null;
            PitchLimited = false;
            targeted = false;
            airborne = false;
            mode = OWInput.GetInputMode();
            Inertial = mode == InputMode.ShipCockpit ||
                (mode == InputMode.Character && PlayerState.IsWearingSuit() && PlayerState.InZeroG());
            if (mode != InputMode.Character && !(aim && Inertial)) return !aim;
            var controller = Locator.GetPlayerController();
            if (!controller) return !aim;
            // Swimming and jetpack flight still use ordinary camera look in gravity.
            // There is no stable floor here. Keep only the selected view direction.
            airborne = !Inertial && !controller.IsGrounded();
            if (airborne && !aim) return true;
            var view = Locator.GetPlayerCamera();
            if (!view || !view.mainCamera) return !aim;
            player = controller.transform;
            camera = view.mainCamera.transform;
            if (!Inertial && !airborne)
            {
                floor = controller.GetGroundBody();
                if (!floor) return !aim;
                start = floor.transform.InverseTransformPoint(player.position);
            }
            if (aim)
            {
                // Only the orientation of a ray through a visible pixel. No raycast,
                // object selection, or change to the camera transform.
                Vector3 direction;
                if (rightDeg != null || upDeg != null)
                {
                    var up = Inertial ? camera.up : player.up;
                    var pitch = upDeg ?? 0;
                    if (!Inertial)
                    {
                        float elevation = 90f - Vector3.Angle(camera.forward, up);
                        // PlayerCameraController.UpdateRotation clamps normal look to ±80°.
                        float limited = Mathf.Clamp(elevation + pitch, -80f, 80f) - elevation;
                        PitchLimited = Mathf.Abs(limited - pitch) > .01f;
                        pitch = limited;
                    }
                    direction = Quaternion.AngleAxis(rightDeg ?? 0, up) *
                        Quaternion.AngleAxis(-pitch, camera.right) * camera.forward;
                }
                else direction = view.mainCamera.ViewportPointToRay(new Vector3(x, 1 - y, 0)).direction;
                goal = floor ? floor.transform.InverseTransformDirection(direction) : direction;
                origin = Local(camera.forward);
                initialUp = Local(Inertial ? camera.up : player.up);
                initialRight = Local(camera.right);
                checkYaw = rightDeg.HasValue && !Inertial;
                arc = rightDeg ?? Bearing(goal);
                lift = Elevation(goal);
                lastLook = camera.forward;
                sampledAt = Time.time;
                rate = Vector2.zero;
                targeted = true;
            }
            return true;
        }

        private bool SameFloor()
        {
            var controller = Locator.GetPlayerController();
            return floor && camera && player && controller && controller.IsGrounded() &&
                controller.GetGroundBody() == floor && OWInput.GetInputMode() == InputMode.Character;
        }

        public double? Displacement()
        {
            if (!SameFloor()) return null;
            var end = floor.transform.InverseTransformPoint(player.position);
            return Math.Round(floor.transform.TransformVector(end - start).magnitude, 2);
        }

        public double? Error()
        {
            if (!targeted || !SameView()) return null;
            return Math.Round(Vector3.Angle(camera.forward, GoalDirection), 2);
        }

        private Vector3 Local(Vector3 v) => floor ? floor.transform.InverseTransformDirection(v) : v;
        private float Bearing(Vector3 v) => Vector3.SignedAngle(Vector3.ProjectOnPlane(origin, initialUp),
            Vector3.ProjectOnPlane(v, initialUp), initialUp);
        private float Elevation(Vector3 v) => Vector3.Angle(origin, initialUp) - Vector3.Angle(v, initialUp);
        public double? Turn(bool vertical)
        {
            if (!targeted || !SameView()) return null;
            var v = Local(camera.forward);
            return Math.Round(vertical ? Elevation(v) : Bearing(v), 2);
        }

        private Vector3 GoalDirection => floor ? floor.transform.TransformDirection(goal) : goal;

        private bool SameView()
        {
            if (airborne)
            {
                var controller = Locator.GetPlayerController();
                return player && camera && controller && !controller.IsGrounded() &&
                    OWInput.GetInputMode() == mode && !(PlayerState.IsWearingSuit() && PlayerState.InZeroG());
            }
            if (!Inertial) return SameFloor();
            return camera && OWInput.GetInputMode() == mode &&
                (mode == InputMode.ShipCockpit || PlayerState.InZeroG());
        }

        // The helmet and the ship keep turning after releasing a stick. Estimate
        // angular speed solely from successive visible camera directions. Spend
        // part of the input braking, just like a player using the opposite stick.
        private string Steady(Vector3 target, out float yaw, out float pitch)
        {
            float dt = Time.time - sampledAt;
            if (dt > 0.001f)
            {
                var delta = camera.InverseTransformDirection(camera.forward - lastLook);
                rate = Vector2.Lerp(rate, new Vector2(delta.x, delta.y) * (Mathf.Rad2Deg / dt),
                    Mathf.Clamp01(dt * 25f));
                lastLook = camera.forward;
                sampledAt = Time.time;
            }
            var local = camera.InverseTransformDirection(target);
            float angle = Vector3.Angle(camera.forward, target);
            var offset = new Vector2(local.x, local.y);
            if (offset.sqrMagnitude < 1e-8f && local.z < 0) offset = Vector2.right;
            var stick = Vector2.ClampMagnitude(offset.normalized * (angle * 0.085f) - rate * 0.027f, 1);
            yaw = stick.x;
            pitch = stick.y;
            return angle < 0.8f && rate.sqrMagnitude < 6.25f ? "aligned" : null;
        }

        public string Aim(float progress, out float yaw, out float pitch)
        {
            yaw = pitch = 0;
            if (!targeted || !SameView()) return "context_changed";
            var target = GoalDirection;
            if (progress < 1f)
            {
                var ray = Quaternion.AngleAxis(arc * progress, initialUp) *
                    Quaternion.AngleAxis(-lift * progress, initialRight) * origin;
                target = floor ? floor.transform.TransformDirection(ray) : ray;
            }
            if (Inertial)
            {
                var result = Steady(target, out yaw, out pitch);
                return progress >= 1f ? result : null;
            }
            var up = player.up;
            var look = camera.forward;
            var turn = Vector3.SignedAngle(Vector3.ProjectOnPlane(look, up), Vector3.ProjectOnPlane(target, up), up);
            // Near a pole very different headings can point at almost the same pixel.
            // Use the horizontal body heading even when the optical axis is vertical.
            if (checkYaw && Vector3.ProjectOnPlane(look, up).sqrMagnitude < .000001f)
                turn = Vector3.SignedAngle(Vector3.Cross(camera.right, up), Vector3.ProjectOnPlane(target, up), up);
            if (Vector3.Angle(look, target) < .65f && (!checkYaw || Mathf.Abs(turn) < .65f))
                return progress >= 1f ? "aligned" : null;
            var tilt = Vector3.Angle(look, up) - Vector3.Angle(target, up);
            float gain = 1f / Mathf.Max(6f, 220f * Time.unscaledDeltaTime);
            yaw = Mathf.Clamp(turn * gain, -1, 1);
            pitch = Mathf.Clamp(tilt * gain, -1, 1);
            return null;
        }
    }
}
