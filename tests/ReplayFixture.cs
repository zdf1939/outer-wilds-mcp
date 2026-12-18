using System;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using OuterWildsMCP;
using UnityEngine;

// Drive the real audio filter and recording clock without a device or a game.
namespace UnityEngine
{
    public class Object
    {
        public static implicit operator bool(Object value) => value != null;
        public static void Destroy(Object value) { }
        public static T[] FindObjectsOfType<T>() where T : new() => new[] { new T() };
    }
    public class MonoBehaviour : Object { }
    public class AudioListener : Object
    {
        public bool isActiveAndEnabled => true;
        public AudioListener gameObject => this;
        public T AddComponent<T>() where T : new() => new T();
    }
    public static class AudioSettings { public static int outputSampleRate => 48000; }
    public static class Time { public static float realtimeSinceStartup; }
}
internal class Controls { internal bool Owned = true, Held, CanCapture = true; }
internal enum OWScene { SolarSystem, TitleScreen, EyeOfTheUniverse }
internal enum DeathType { Ignored }
internal static class LoadManager { internal static OWScene Scene = OWScene.SolarSystem; internal static OWScene GetCurrentScene() => Scene; }
internal class StandaloneProfileManager
{
    internal static StandaloneProfileManager SharedInstance = new StandaloneProfileManager();
    internal bool isInitialized => true;
    internal object currentProfile = new object();
}
internal static class PlayerData { internal static bool IsLoaded() => true; }
internal static class PlayerState { internal static bool IsDead() => false; }
internal static class LateInitializerManager { internal static bool isDoneInitializing => true; }
internal static class Locator { internal static bool GetPlayerController() => true; }
internal static class OWTime { internal enum PauseType { Loading } internal static bool IsPaused(PauseType type) => false; }
internal static class GameView { internal static string Capture(int width) => "frame"; }

public static class ReplayFixture
{
    private static readonly MethodInfo Filter = typeof(GameSound).GetMethod("OnAudioFilterRead",
        BindingFlags.NonPublic | BindingFlags.Instance);
    public static JObject Audio()
    {
        var tap = GameSound.StartTap();
        var chunk = new float[48000 * 2];
        tap.Record(true);
        for (int i = 1; i <= 14; i++)
        {
            for (int j = 0; j < chunk.Length; j += 2)
            {
                chunk[j] = i / 16f;
                chunk[j + 1] = -chunk[j];
            }
            Filter.Invoke(tap, new object[] { chunk, 2 });
        }
        tap.Record(false);
        Filter.Invoke(tap, new object[] { chunk, 2 });
        var ring = tap.Copy(0, tap.Cursor);
        var excerpt = tap.Copy(tap.Cursor - 32000, tap.Cursor);
        var data = GameSound.Encode(excerpt, out int ms, out string status);
        return JObject.FromObject(new {
            tap.Cursor, ring.Length, first = ring.First(), last = ring.Last(),
            untouched = chunk[0] == .875f && chunk[1] == -.875f, data, ms, status
        });
    }

    public static JObject Play()
    {
        var pad = new Controls();
        var replay = new Replay();
        JObject Read(string source, int offset = 0) => JObject.FromObject(replay.Read(
            JObject.FromObject(new { source, end_offset_ms = offset, seconds = 10, frames = 8, audio = false })));
        void Step(float seconds)
        {
            Time.realtimeSinceStartup += seconds;
            replay.Tick(pad);
            replay.Capture(pad);
        }
        Step(0);
        for (int i = 0; i < 60; i++) Step(.25f);
        pad.Held = true;
        Step(0);
        var before = Read("recent");
        Step(85);
        var held = Read("recent");
        var earlier = Read("recent", 7800);
        pad.Held = false;
        Step(0);
        replay.Death(DeathType.Ignored);
        Step(.25f);
        var pending = Read("last");
        Step(.75f);
        pad.Owned = false;
        Step(1);
        var last = Read("last");
        var released = Read("recent");
        StandaloneProfileManager.SharedInstance.currentProfile = new object();
        Step(1);
        var other = Read("last");
        pad.Owned = true;
        Step(0);
        Step(2);
        LoadManager.Scene = OWScene.TitleScreen;
        Step(1);
        return JObject.FromObject(new { before, held, earlier, pending, last, released, other, title = Read("recent") });
    }
}
