using System;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    // Observe only the player and actual contacts. Never probe the path ahead.
    internal sealed class BodyMotion
    {
        private PlayerCharacterController player;
        private PlayerResources resources;
        private OWRigidbody support, blockedOn;
        private Vector3 field, previousField, localPoint;
        private Vector3? velocity;
        private bool grounded, departed, deliberate, stationary, initialized;
        private float offSince, peakDown, lastVertical, lastHealth, intentUntil;
        private float blockedSince, gravityAt, lastContact, lastImpactTime = -100;
        private double? lastImpact;
        private bool pushing, armed, hasVertical;
        private readonly JArray events = new JArray();
        internal JArray Events => events;
        internal bool Truncated { get; private set; }
        internal float Start { get; set; }
        internal double MaxDown => Math.Round(peakDown, 2);
        private static bool Foot => !PlayerState.AtFlightConsole() &&
            (OWInput.GetInputMode() == InputMode.Character || OWInput.GetInputMode() == InputMode.ScopeZoom);
        private bool hasField;

        internal void Reset()
        {
            initialized = armed = departed = deliberate = stationary = false;
            lastImpact = null;
            intentUntil = 0;
            player = null;
            support = blockedOn = null;
            events.Clear();
        }

        private bool Measure()
        {
            if (!Foot) return false;
            var c = Locator.GetPlayerController();
            var body = Locator.GetPlayerBody();
            if (!c || !body) return false;
            var detector = Locator.GetPlayerForceDetector();
            hasField = detector != null;
            field = detector ? detector.GetForceAcceleration() : Vector3.zero;
            grounded = c.IsGrounded();
            if (player != c)
            {
                player = c;
                resources = Field<PlayerResources>(c, "_playerResources");
                initialized = false;
                lastImpact = null;
                support = null;
            }
            if (grounded)
            {
                support = c.GetGroundBody();
                lastContact = Time.time;
            }
            // Keep the last moving surface briefly through liftoff. Report missing
            // reference explicitly when it disappears. The native helper otherwise
            // returns a misleading zero in free flight.
            if (!grounded && (Time.time - lastContact > 8f || PlayerState.InZeroG())) support = null;
            velocity = null;
            if (support)
            {
                velocity = grounded && c.HasGroundControl() ? c.GetRelativeGroundVelocity() :
                    c.transform.InverseTransformDirection(body.GetVelocity() - support.GetPointVelocity(c.transform.position));
            }
            return true;
        }

        private static object Axes(Vector3 v) => new {
            right = Math.Round(v.x, 2), up = Math.Round(v.y, 2), forward = Math.Round(v.z, 2)
        };

        internal bool MotionSample(out OWRigidbody floor, out Vector3 point, out Vector3 down, out Vector3 speed)
        {
            floor = null;
            point = down = speed = Vector3.zero;
            if (!Measure() || !support || !velocity.HasValue) return false;
            floor = support;
            point = floor.transform.InverseTransformPoint(player.transform.position);
            if (field.sqrMagnitude > .01f) down = player.transform.InverseTransformDirection(field.normalized);
            speed = velocity.Value;
            return true;
        }

        internal object Read()
        {
            if (!Measure()) return null;
            if (initialized && wasGrounded != grounded) initialized = false;
            var down = player.transform.InverseTransformDirection(field.normalized);
            return new {
                reference = support ? (grounded ? "ground" : "last_ground") : null,
                velocity_mps = velocity.HasValue ? Axes(velocity.Value) : null,
                field_mps2 = Math.Round(field.magnitude, 2),
                down_local = field.sqrMagnitude > .01f ? Axes(down) : null,
                hud_g = PlayerState.IsWearingSuit() ? (double?)Math.Round(player.GetNormalAccelerationScalar() / 12f, 1) : null,
                airborne_ms = grounded ? (int?)0 : initialized ? (int?)Mathf.RoundToInt((Time.time - offSince) * 1000) : null,
                last_landing_down_mps = Time.time - lastImpactTime < 8 ? lastImpact : null
            };
        }

        internal void Begin(JObject request, bool continuation)
        {
            if (!continuation)
            {
                events.Clear();
                Truncated = false;
                peakDown = 0;
                blockedOn = null;
                stationary = false;
                previousField = Vector3.zero;
                gravityAt = Time.time;
            }
            string action = (string)request["action"];
            float x = (float?)request["right"] ?? 0, z = (float?)request["forward"] ?? 0;
            float up = (float?)request["up"] ?? 0;
            pushing = action == "move" && x*x + z*z >= .16f && up <= 0;
            if (!pushing) { blockedOn = null; stationary = false; }
            armed = Measure();
            if (!armed) { initialized = false; return; }
            // An unheld game can make or lose contact between commands.
            // Do not backdate an event to a time we did not observe.
            if (!initialized || (!continuation && wasGrounded != grounded))
            {
                wasGrounded = grounded;
                deliberate = false;
                intentUntil = 0;
                departed = !grounded;
                offSince = Time.time;
                hasVertical = false;
                lastVertical = 0;
                initialized = true;
            }
            if (action == "jump" || action == "boost" || up > 0)
            {
                intentUntil = Time.time + .55f + ((int?)request["duration_ms"] ?? 0) / 1000f;
                if (!grounded) deliberate = true;
            }
            if (!continuation)
            {
                previousField = field;
                lastHealth = resources ? resources.GetHealthFraction() : 0;
            }
        }

        private bool wasGrounded;
        private void Mark(string kind, object detail = null)
        {
            if (events.Count >= 24) { Truncated = true; return; }
            events.Add(JObject.FromObject(new { ms = Mathf.RoundToInt((Time.realtimeSinceStartup - Start) * 1000), kind, detail }));
        }

        // Check before the first input and while moving. A missing sensor is not
        // evidence that a requested stop condition has not happened.
        internal string Missing(Func<string, bool> wants)
        {
            if (!armed)
                return wants("airborne") || wants("blocked") || wants("gravity_changed") ||
                    wants("damaged") || wants("grounded") ? "body_motion_unavailable" : null;
            if (wants("damaged") && !resources) return "health_unavailable";
            if (wants("gravity_changed") && !hasField) return "gravity_unavailable";
            if (wants("blocked") && pushing && grounded && !support) return "surface_unavailable";
            return null;
        }

        internal string Sample(Func<string, bool> shouldStop)
        {
            armed = armed && Measure();
            string missing = Missing(shouldStop);
            if (!armed || missing != null) return missing;
            float now = Time.time;
            string hit = null;
            if (resources)
            {
                float hp = resources.GetHealthFraction();
                if (hp < lastHealth - .00001f)
                {
                    Mark("damaged", new { lost_fraction = Math.Round(lastHealth - hp, 4) });
                    if (shouldStop("damaged")) hit = "damaged";
                }
                lastHealth = hp;
            }
            if (wasGrounded && !grounded)
            {
                offSince = now;
                hasVertical = false;
                deliberate = now < intentUntil;
                departed = false;
            }
            if (!grounded)
            {
                if (velocity.HasValue)
                {
                    hasVertical = true;
                    lastVertical = velocity.Value.y;
                    peakDown = Mathf.Max(peakDown, -lastVertical);
                }
                if (!departed && now - offSince >= .09f)
                {
                    departed = true;
                    Mark("airborne", new { intentional = deliberate });
                    if (hit == null && !deliberate && shouldStop("airborne")) hit = "airborne";
                }
            }
            else if (!wasGrounded)
            {
                if (departed)
                {
                    lastImpact = hasVertical ? (double?)Math.Round(Mathf.Max(0, -lastVertical), 2) : null;
                    lastImpactTime = now;
                    Mark("grounded", new { down_mps = lastImpact, airborne_ms = Mathf.RoundToInt((now - offSince) * 1000) });
                }
                deliberate = departed = false;
                intentUntil = 0;
            }
            wasGrounded = grounded;
            // Compare acceleration in a non-rotating frame. A simple head turn
            // should never be reported as a change in the field.
            if (field.sqrMagnitude > .25f && previousField.sqrMagnitude > .25f)
            {
                float angle = Vector3.Angle(previousField, field);
                if (angle >= 30f)
                {
                    Mark("gravity_changed", new { degrees = Math.Round(angle, 1) });
                    if (hit == null && shouldStop("gravity_changed")) hit = "gravity_changed";
                    previousField = field;
                    gravityAt = now;
                }
            }
            if (now - gravityAt > .25f || previousField.sqrMagnitude <= .25f)
            {
                previousField = field;
                gravityAt = now;
            }
            if (pushing && grounded && support)
            {
                var here = support.transform.InverseTransformPoint(player.transform.position);
                if (support != blockedOn || support.transform.TransformVector(here - localPoint).magnitude >= .12f)
                {
                    blockedSince = now;
                    blockedOn = support;
                    localPoint = here;
                    stationary = false;
                }
                else if (!stationary && now - blockedSince >= .45f)
                {
                    stationary = true;
                    Mark("blocked");
                    if (hit == null && shouldStop("blocked")) hit = "blocked";
                }
            }
            else blockedOn = null;
            return hit;
        }
    }
}
