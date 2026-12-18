using System;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace OuterWildsMCP
{
    // The only source of signal information is the rendered HUD. Keep localised
    // text (including unknown names, rounded distances and ambiguous markers).
    internal sealed class SignalTrack
    {
        internal readonly JArray Entries = new JArray();
        internal bool Truncated { get; private set; }
        private SignalscopeUI[] panels;
        private SignalscopeReticleController[] reticles;
        private Transform camera;
        private OWRigidbody floor;
        private Vector3 up, forward;
        private string[] last;
        private int lastMs;
        private string previousText;
        private static readonly Regex Readings = new Regex(@"[\d,.]+");

        internal SignalTrack()
        {
            var view = Locator.GetPlayerCamera();
            var c = Locator.GetPlayerController();
            if (!view || !view.mainCamera || !c) return;
            camera = view.mainCamera.transform;
            if (c.IsGrounded() && !PlayerState.AtFlightConsole()) floor = c.GetGroundBody();
            up = Local(PlayerState.AtFlightConsole() || PlayerState.InZeroG() ? camera.up : c.transform.up);
            forward = Local(camera.forward);
        }

        private Vector3 Local(Vector3 direction) => floor ? floor.transform.InverseTransformDirection(direction) : direction;

        internal void Sample(int ms)
        {
            if (!camera || Truncated) return;
            var swap = Locator.GetToolModeSwapper();
            if (!swap || swap.GetToolMode() != ToolMode.SignalScope) return;
            if (panels == null || panels.Length == 0 && reticles.Length == 0)
            {
                panels = Object.FindObjectsOfType<SignalscopeUI>();
                reticles = Object.FindObjectsOfType<SignalscopeReticleController>();
            }
            var labels = HudText.Scope(panels, reticles);
            if (labels == null || last != null && ms - lastMs < 250 && labels.SequenceEqual(last)) return;
            // A moving source may change distance every frame. Keep brief name
            // changes even when only a few milliseconds separate them.
            var text = Readings.Replace(string.Join("\n", labels), "#");
            if (ms - lastMs < 100 && text == previousText) return;
            previousText = text;
            if (Entries.Count >= 128) { Truncated = true; return; }
            var ray = Local(camera.forward);
            var from = Vector3.ProjectOnPlane(forward, up);
            var to = Vector3.ProjectOnPlane(ray, up);
            double? right = from.sqrMagnitude > .0001f && to.sqrMagnitude > .0001f ?
                (double?)Math.Round(Vector3.SignedAngle(from, to, up), 2) : null;
            var tilt = Math.Round(Vector3.Angle(forward, up) - Vector3.Angle(ray, up), 2);
            Entries.Add(JObject.FromObject(new { ms, right_deg = right, up_deg = tilt, labels }));
            last = labels;
            lastMs = ms;
        }
    }
}
