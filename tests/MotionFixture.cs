using System;
using Newtonsoft.Json.Linq;
using OuterWildsMCP;
using UnityEngine;

// Only the contact, acceleration and health samples are scripted. The event
// detector, thresholds, timestamps and opt-in logic come from the actual mod.
namespace UnityEngine
{
    public static class Time
    {
        public static float time = 1;
        public static float realtimeSinceStartup => time;
    }
    public static class Mathf
    {
        public static float Max(float a, float b) => Math.Max(a, b);
        public static int RoundToInt(float n) => (int)Math.Round(n);
    }
    public struct Vector3
    {
        public float x,y,z;
        public static Vector3 zero => default(Vector3);
        public float sqrMagnitude => x*x+y*y+z*z;
        public float magnitude => (float)Math.Sqrt(sqrMagnitude);
        public Vector3 normalized => new Vector3 {x=x/magnitude, y=y/magnitude, z=z/magnitude};
        public static Vector3 operator -(Vector3 a,Vector3 b) =>
            new Vector3 { x=a.x-b.x, y=a.y-b.y, z=a.z-b.z };
        public static float Angle(Vector3 a,Vector3 b) =>
            (float)(Math.Acos((a.x*b.x+a.y*b.y+a.z*b.z)/(a.magnitude*b.magnitude))*180/Math.PI);
    }
    public class Component
    {
        public static implicit operator bool(Component c) => c != null;
        public Component transform => this;
        public Vector3 position;
        public Vector3 InverseTransformDirection(Vector3 v) => v;
        public Vector3 InverseTransformPoint(Vector3 v) => v-position;
        public Vector3 TransformVector(Vector3 v) => v;
    }
}

internal enum InputMode { Character, ScopeZoom, ShipCockpit }
internal static class OWInput
{
    public static InputMode Mode;
    public static InputMode GetInputMode() => Mode;
}
internal static class PlayerState
{
    public static bool AtFlightConsole() => false;
    public static bool InZeroG() => false;
    public static bool IsWearingSuit() => true;
}
internal class OWRigidbody : Component
{
    public Vector3 GetVelocity() => new Vector3 { y=-7 };
    public Vector3 GetPointVelocity(Vector3 v) => new Vector3 { y=-2 };
}
internal class PlayerResources : Component
{
    public float Health = 1;
    public float GetHealthFraction() => Health;
}
internal class PlayerCharacterController : Component
{
    public bool OnFloor = true;
    public Vector3 Field = new Vector3 {y=-12};
    public Vector3 GetForceAcceleration() => Field;
    public bool IsGrounded() => OnFloor;
    public bool HasGroundControl() => true;
    public Vector3 GetRelativeGroundVelocity() => Vector3.zero;
    public OWRigidbody GetGroundBody() => Locator.Ground;
    public float GetNormalAccelerationScalar() => 12;
}
internal static class Locator
{
    public static readonly PlayerCharacterController Player = new PlayerCharacterController();
    public static readonly OWRigidbody Ground = new OWRigidbody();
    public static readonly PlayerResources Health = new PlayerResources();
    public static PlayerCharacterController GetPlayerController() => Player;
    public static PlayerCharacterController GetPlayerForceDetector() => Player;
    public static OWRigidbody GetPlayerBody() => Ground;
}
namespace OuterWildsMCP
{
    internal static class Explorer
    {
        public static T Field<T>(object c, string key) where T:class => Locator.Health as T;
    }
}

public static class MotionFixture
{
    public static JObject Play()
    {
        var m = new BodyMotion { Start=Time.time };
        var p = Locator.Player;
        var result = new JObject();
        string Next(float step) { Time.time += step; return m.Sample(_ => true); }
        m.Begin(new JObject { ["action"]="move", ["forward"]=1 }, false);
        p.OnFloor = false;
        Next(.01f);
        result["step"] = Next(.05f);
        p.OnFloor = true;
        Next(.01f);
        p.OnFloor = false;
        Next(.01f);
        result["fall"] = Next(.10f);
        result["air"] = JObject.FromObject(m.Read());
        p.OnFloor = true;
        Next(.2f);
        result["landing"] = JObject.FromObject(m.Read());
        Locator.Health.Health -= .15f;
        result["hit"] = Next(.01f);
        p.Field = new Vector3 { x=12 };
        result["gravity"] = Next(.04f);
        result["wall"] = Next(.48f);
        result["events"] = m.Events.DeepClone();
        m.Begin(new JObject { ["action"]="jump" }, false);
        p.OnFloor = false;
        Next(.01f);
        m.Begin(new JObject { ["action"]="wait" }, true);
        result["jump"] = Next(.20f);
        result["intent"] = m.Events[0]["detail"]["intentional"];
        Next(8);
        result["lost"] = JObject.FromObject(m.Read());
        OWInput.Mode = InputMode.ScopeZoom;
        m.Reset();
        p.OnFloor = true;
        m.Begin(new JObject { ["action"]="move", ["forward"]=1 }, false);
        Next(.01f);
        result["zoomWall"] = Next(.48f);
        p.OnFloor = false;
        Next(.01f);
        result["zoomFall"] = Next(.11f);
        OWInput.Mode = InputMode.ShipCockpit;
        result["lostMode"] = Next(.01f);
        m.Begin(new JObject { ["action"]="wait" }, false);
        result["missing"] = m.Missing(name => name == "damaged");
        result["ship"] = m.Missing(name => name == "landed");
        OWInput.Mode = InputMode.Character;
        return result;
    }
}
