// Stand-ins for the Unity / BepInEx bits the mod's network code touches, so it can run in a console test.
using System;
namespace UnityEngine { public static class Time { static readonly DateTime T0 = DateTime.UtcNow; public static float unscaledTime => (float)(DateTime.UtcNow - T0).TotalSeconds; } }
namespace HotReloader { public static class Hooks { public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> State = new(); } }
namespace QCoop
{
    public sealed class Logger { public void LogInfo(object m) => Console.WriteLine("[info] " + m); public void LogWarning(object m) => Console.WriteLine("[warn] " + m); public void LogError(object m) => Console.WriteLine("[error] " + m); }
    public static class Plugin { public const string VERSION = "test"; public static readonly Logger Log = new Logger(); }
}
