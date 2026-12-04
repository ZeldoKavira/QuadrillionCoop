using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace HotReloader
{
    // ScriptEngine-style hot reload for BepInEx 6 IL2CPP, which ScriptEngine doesn't support.
    //
    // Plugins in BepInEx/scripts/ (not plugins/) are loaded from a byte copy, so the file is never locked, and
    // reloaded a moment after the file changes: the old instance's Unload() runs, then the new assembly is loaded
    // (Assembly.Load(byte[]) gives every version its own load context, so same-named versions don't clash) and its
    // BasePlugin is constructed and Load()ed just as the chainloader would. Old assemblies stay in memory - CoreCLR
    // can't unload them from there - so a plugin must undo its Harmony patches and game changes in Unload().
    [BepInPlugin(GUID, "Hot Reloader", "1.0.0")]
    public class HotReloaderPlugin : BasePlugin
    {
        public const string GUID = "zeldo.hotreloader";

        public override void Load()
        {
            Reloader.Log = Log;
            Reloader.ScriptsDir = Path.Combine(Paths.BepInExRootPath, "scripts");
            Directory.CreateDirectory(Reloader.ScriptsDir);

            if (!ClassInjector.IsTypeRegisteredInIl2Cpp<ReloadTicker>())
                ClassInjector.RegisterTypeInIl2Cpp<ReloadTicker>();
            AddComponent<ReloadTicker>();
            Log.LogInfo($"Watching {Reloader.ScriptsDir}");
        }
    }

    // Main-thread tick: patching and Unity calls from a background thread would race the game.
    public class ReloadTicker : MonoBehaviour
    {
        public ReloadTicker(IntPtr ptr) : base(ptr) { }

        private void Update()
        {
            Reloader.Tick();
            Hooks.Raise(Hooks.Update, "Update");
        }

        private void LateUpdate() => Hooks.Raise(Hooks.LateUpdate, "LateUpdate");

        private void OnGUI() => Hooks.Raise(Hooks.OnGUI, "OnGUI");
    }

    // Unity callbacks for hot-loaded scripts. A script can't register its own MonoBehaviour type: every reload would
    // register a second il2cpp class with the same name. So scripts subscribe here in Load() and unsubscribe in Unload().
    public static class Hooks
    {
        public static Action Update;
        public static Action LateUpdate;
        public static Action OnGUI;

        // Values that outlive a script reload, and let other plugins (e.g. an updater) talk to scripts.
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> State =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>();

        private static readonly Dictionary<Delegate, DateTime> _lastError = new Dictionary<Delegate, DateTime>();

        internal static void Raise(Action hook, string name)
        {
            if (hook == null) return;
            foreach (Action handler in hook.GetInvocationList())
            {
                try { handler(); }
                catch (Exception e)
                {
                    // Log a failing handler at most every 5 s instead of every frame.
                    if (_lastError.TryGetValue(handler, out var last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(5)) continue;
                    _lastError[handler] = DateTime.UtcNow;
                    Reloader.Log.LogError($"{name} hook {handler.Method.DeclaringType?.Name}.{handler.Method.Name}: {e}");
                }
            }
        }
    }

    internal static class Reloader
    {
        internal static ManualLogSource Log;
        internal static string ScriptsDir;

        private sealed class Script
        {
            public DateTime Stamp;
            public long Size;
            public bool Pending;                // changed at the last scan; reload once it holds still
            public readonly List<BasePlugin> Plugins = new List<BasePlugin>();
        }

        private static readonly Dictionary<string, Script> _scripts = new Dictionary<string, Script>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _nextScan;

        internal static void Tick()
        {
            if (DateTime.UtcNow < _nextScan) return;
            _nextScan = DateTime.UtcNow.AddSeconds(1);

            string[] files;
            try { files = Directory.GetFiles(ScriptsDir, "*.dll"); }
            catch (Exception e) { Log.LogError($"Can't list {ScriptsDir}: {e.Message}"); return; }

            foreach (var path in files)
            {
                var info = new FileInfo(path);
                if (!_scripts.TryGetValue(path, out var s))
                    _scripts[path] = s = new Script { Pending = true };
                else if (info.LastWriteTimeUtc != s.Stamp || info.Length != s.Size)
                    s.Pending = true;
                else if (s.Pending)
                {
                    // Unchanged since the last scan: the copy has finished.
                    s.Pending = false;
                    Unload(path, s);
                    Load(path, s);
                }
                s.Stamp = info.LastWriteTimeUtc;
                s.Size = info.Length;
            }

            foreach (var gone in _scripts.Keys.Where(p => !files.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList())
            {
                Unload(gone, _scripts[gone]);
                _scripts.Remove(gone);
            }
        }

        private static void Load(string path, Script s)
        {
            Assembly asm;
            try
            {
                var pdb = Path.ChangeExtension(path, ".pdb");
                asm = File.Exists(pdb) ? Assembly.Load(File.ReadAllBytes(path), File.ReadAllBytes(pdb))
                                       : Assembly.Load(File.ReadAllBytes(path));
            }
            catch (Exception e) { Log.LogError($"Loading {Path.GetFileName(path)} failed: {e}"); return; }

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }

            foreach (var type in types.Where(t => !t.IsAbstract && typeof(BasePlugin).IsAssignableFrom(t)))
            {
                var meta = type.GetCustomAttribute<BepInPlugin>();
                if (meta == null) continue;
                try
                {
                    var plugin = (BasePlugin)Activator.CreateInstance(type);
                    s.Plugins.Add(plugin);      // before Load, so a half-loaded plugin still gets Unload()ed
                    plugin.Load();
                    Log.LogInfo($"Loaded {meta.Name} {meta.Version} from scripts/{Path.GetFileName(path)}");
                }
                catch (Exception e) { Log.LogError($"{meta.Name} failed to load: {e}"); }
            }
        }

        private static void Unload(string path, Script s)
        {
            foreach (var plugin in s.Plugins)
            {
                var name = plugin.GetType().GetCustomAttribute<BepInPlugin>()?.Name ?? plugin.GetType().Name;
                try
                {
                    if (!plugin.Unload())
                        Log.LogWarning($"{name} has no Unload(); its patches stay until the game restarts");
                }
                catch (Exception e) { Log.LogError($"{name} failed to unload: {e}"); }
                BepInEx.Logging.Logger.Sources.Remove(plugin.Log);
            }
            if (s.Plugins.Count > 0) Log.LogInfo($"Unloaded scripts/{Path.GetFileName(path)}");
            s.Plugins.Clear();
        }
    }
}
