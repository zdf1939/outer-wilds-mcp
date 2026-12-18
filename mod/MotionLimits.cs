using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UI;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    internal sealed partial class Controls
    {
        private JObject thresholds;
        internal JObject LimitReadout { get; private set; }
        private Vector3 lastPoint;
        private OWRigidbody floor;
        private float traveled;
        private ReferenceFrame locked;
        private ReferenceFrameGUI display;
        private static readonly Regex RangeLabel = new Regex(
            @"(?<![\d.,])(\d+(?:[.,]\d+)?)\s*(km|m|千米|公里|米)(?!\s*[/／])", RegexOptions.IgnoreCase);

        private static float? ReadRange(Text text)
        {
            string label = HudText.Displayed(text);
            if (label == null) return null;
            var m = RangeLabel.Match(label);
            if (!m.Success || !float.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out float value)) return null;
            string unit = m.Groups[2].Value.ToLowerInvariant();
            return unit == "m" || unit == "米" ? value : value * 1000;
        }

        private float? VisibleRange()
        {
            if (!flight.CanLock || locked == null || locked != Locator.GetReferenceFrame(true) ||
                PlayerState.InMapView() || GUIMode.IsHiddenMode()) return null;
            if (!display || !display.isActiveAndEnabled || !Field<bool>(display, "_showVisuals") ||
                Field<ReferenceFrame>(display, "_currentReferenceFrame") != locked) return null;
            // The game moves the same readout to a screen-edge indicator when the
            // selected object is outside the field of view.
            var edge = Field<OffScreenIndicator>(display, "_offScreenIndicator");
            if (edge && edge.isActiveAndEnabled)
            {
                var value = ReadRange(Field<Text>(edge, "_textField"));
                if (value.HasValue) return value;
            }
            foreach (var key in new[] { "_reticule1", "_reticule2" })
            {
                var reticle = Field<LockOnReticule>(display, key);
                if (reticle && reticle.GetLockState() == LockOnReticule.LockState.LOCK)
                    return ReadRange(Field<Text>(reticle, "_readout"));
            }
            return null;
        }

        private string PrepareLimits(JObject request)
        {
            thresholds = request["stop_when"] as JObject;
            LimitReadout = thresholds == null ? null : new JObject();
            floor = null;
            traveled = 0;
            locked = null;
            if (thresholds?["target_distance_lte"] != null)
            {
                locked = Locator.GetReferenceFrame(true);
                display = null;
                foreach (var gui in UnityEngine.Object.FindObjectsOfType<ReferenceFrameGUI>())
                    if (gui.isActiveAndEnabled && Field<bool>(gui, "_showVisuals") && !Field<bool>(gui, "_isMapView")
                        && Field<ReferenceFrame>(gui, "_currentReferenceFrame") == locked) { display = gui; break; }
            }
            return CheckLimits(true);
        }

        private string CheckLimits(bool initial = false)
        {
            if (thresholds == null) return null;
            var distance = (float?)thresholds["distance_traveled_m"];
            var falling = (float?)thresholds["down_speed_gte"];
            var lateral = (float?)thresholds["lateral_speed_lte"];
            var range = (float?)thresholds["target_distance_lte"];
            bool speeds = falling.HasValue || lateral.HasValue;
            if (distance.HasValue || speeds)
            {
                float descent, drift;
                if (PlayerState.AtFlightConsole())
                {
                    if (distance.HasValue || !flight.GaugeSpeeds(out var up, out var side)) return "surface_unavailable";
                    descent = -up.Value;
                    drift = side.Value;
                }
                else
                {
                    if (!body.MotionSample(out var ground, out var point, out var down, out var velocity) ||
                        !initial && (!floor || ground != floor)) return "surface_unavailable";
                    if (initial) floor = ground;
                    else traveled += floor.transform.TransformVector(point - lastPoint).magnitude;
                    lastPoint = point;
                    LimitReadout["distance_traveled_m"] = Math.Round(traveled, 3);
                    if (speeds && down == Vector3.zero) return "gravity_unavailable";
                    descent = Vector3.Dot(velocity, down);
                    drift = Vector3.ProjectOnPlane(velocity, down).magnitude;
                }
                if (speeds)
                {
                    LimitReadout["down_mps"] = Math.Round(descent, 3);
                    LimitReadout["lateral_mps"] = Math.Round(drift, 3);
                }
                if (traveled >= distance) return "distance_traveled_m";
                if (descent >= falling) return "down_speed_gte";
                if (drift <= lateral) return "lateral_speed_lte";
            }
            if (range.HasValue)
            {
                var shown = VisibleRange();
                if (!shown.HasValue) return "target_hud_unavailable";
                LimitReadout["target_distance_m"] = shown.Value;
                if (shown <= range) return "target_distance_lte";
            }
            return null;
        }
    }
}
