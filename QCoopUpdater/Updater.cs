using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;

namespace QCoopUpdater
{
    // Keeps Quadrillion Co-op up to date from the GitHub releases, without a restart where possible.
    //
    // Every CheckSeconds (and right away when the mod asks: the update hotkey, or a version mismatch with another
    // player) it reads manifest.json of the latest release through the plain download URL (not the GitHub API, whose
    // 60 requests/hour per IP two players at home would use up). Each release carries manifest.json: { "version": "x.y.z", "files": [ { "name", "sha256",
    // "target" } ] }. "scripts" files (QCoop.dll/.pdb) go to BepInEx/scripts, where HotReloader swaps them in while the
    // game runs; that waits until no co-op session has other players in it (the mod sets State["qcoop.busy"]).
    // "plugins" files (this updater, HotReloader) are only replaced when the manifest's "version" for them is newer
    // than the installed file; they can't be swapped while loaded, so the old file is renamed to .old and the new one
    // takes effect at the next start. Every download is checked against its SHA-256 before it is used.
    [BepInPlugin(GUID, "QCoop Updater", "1.3.0")]
    [BepInDependency(HotReloader.HotReloaderPlugin.GUID)]
    public class UpdaterPlugin : BasePlugin
    {
        public const string GUID = "zeldo.quadrillioncarrots.updater";
        public const string Repo = "ZeldoKavira/QuadrillionCoop";

        internal static ManualLogSource L;
        private ConfigEntry<bool> _enabled;
        private ConfigEntry<int> _seconds;

        public override void Load()
        {
            L = Log;
            _enabled = Config.Bind("Updates", "AutoUpdate", true, "Download and apply Quadrillion Co-op updates from GitHub automatically.");
            _seconds = Config.Bind("Updates", "CheckSeconds", 60, "How often to look for an update, in seconds (minimum 15).");
            CleanupOld(Paths.PluginPath);
            if (!_enabled.Value) { L.LogInfo("Auto update is off"); return; }
            new Thread(Loop) { IsBackground = true, Name = "QCoop updater" }.Start();
        }

        private void Loop()
        {
            var next = DateTime.UtcNow.AddSeconds(20);     // let the game start first
            while (true)
            {
                bool asked = HotReloader.Hooks.State.TryRemove("qcoop.checkUpdate", out _);
                if (asked || DateTime.UtcNow >= next)
                {
                    next = DateTime.UtcNow.AddSeconds(Math.Max(15, _seconds.Value));
                    if (asked) HotReloader.Hooks.State["qcoop.update"] = "checking...";
                    try { Check(asked); }
                    catch (Exception e) { Status($"update check failed: {Short(e)}"); }
                    HotReloader.Hooks.State.TryRemove("qcoop.forceUpdate", out _);
                }
                Thread.Sleep(500);
            }
        }

        private static void Status(string text)
        {
            HotReloader.Hooks.State["qcoop.update"] = text;
            L.LogInfo(text);
        }

        private static Version InstalledVersion()
        {
            var dll = Path.Combine(Paths.BepInExRootPath, "scripts", "QCoop.dll");
            if (!File.Exists(dll)) return new Version(0, 0, 0);
            var v = FileVersionInfo.GetVersionInfo(dll).FileVersion;
            return Version.TryParse(v, out var parsed) ? new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build)) : new Version(0, 0, 0);
        }

        private static HttpClient Http()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("QCoopUpdater/1.0");
            return http;
        }

        private static string Short(Exception e) => (e is AggregateException a ? a.GetBaseException() : e).Message;

        private static void Check(bool asked)
        {
            using var http = Http();
            var json = http.GetStringAsync($"https://github.com/{Repo}/releases/latest/download/manifest.json?t={DateTime.UtcNow.Ticks}").Result;
            using var manifest = JsonDocument.Parse(json);
            var tag = manifest.RootElement.GetProperty("version").GetString();
            if (!Version.TryParse(tag, out var latest)) { Status($"odd release version {tag}"); return; }
            var installed = InstalledVersion();
            if (latest <= installed)
            {
                var msg = $"up to date ({installed}, checked {DateTime.Now:HH:mm:ss})";
                if (asked) Status(msg); else HotReloader.Hooks.State["qcoop.update"] = msg;
                return;
            }

            string Asset(string name) => $"https://github.com/{Repo}/releases/download/v{tag}/{name}";
            Status($"downloading {latest} (have {installed})");

            // Download and verify everything first.
            var staged = new System.Collections.Generic.List<(string target, string name, byte[] data)>();
            foreach (var f in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                string name = f.GetProperty("name").GetString(), target = f.GetProperty("target").GetString();
                string sha = f.GetProperty("sha256").GetString();
                if (name.Contains('/') || name.Contains('\\') || name.Contains("..")) throw new Exception($"bad file name {name}");
                if (target == "plugins" && !PluginIsOlder(name, f)) continue;
                var url = Asset(name);
                var data = http.GetByteArrayAsync(url).Result;
                var got = Convert.ToHexString(SHA256.HashData(data));
                if (!got.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw new Exception($"{name}: checksum mismatch");
                staged.Add((target, name, data));
            }

            // Plugins: take effect next start.
            bool restart = false;
            foreach (var (target, name, data) in staged)
            {
                if (target != "plugins") continue;
                var path = Path.Combine(Paths.PluginPath, name);
                try
                {
                    if (File.Exists(path))
                    {
                        // A loaded plugin can be renamed but not overwritten. An earlier .old may still be loaded too.
                        var old = path + ".old";
                        for (int n = 1; File.Exists(old); n++)
                        {
                            try { File.Delete(old); }
                            catch (Exception) { old = path + ".old" + n; }
                        }
                        File.Move(path, old);
                    }
                    File.WriteAllBytes(path, data);
                    restart = true;
                }
                catch (Exception e) { L.LogWarning($"{name} not updated: {e.Message}"); }
            }

            // Scripts: hot reload, but not in the middle of a game with someone.
            while (HotReloader.Hooks.State.TryGetValue("qcoop.busy", out var busy) && busy == "1"
                   && !HotReloader.Hooks.State.TryRemove("qcoop.forceUpdate", out _))
            {
                HotReloader.Hooks.State["qcoop.update"] = $"update {latest} ready - installs when the co-op session ends (or press the update key)";
                Thread.Sleep(3000);
            }
            var scripts = Path.Combine(Paths.BepInExRootPath, "scripts");
            Directory.CreateDirectory(scripts);
            // pdb before dll: the reloader picks the dll up once it stops changing and loads the pdb beside it.
            staged.Sort((a, b) => a.name.EndsWith(".dll").CompareTo(b.name.EndsWith(".dll")));
            foreach (var (target, name, data) in staged)
            {
                if (target != "scripts") continue;
                var path = Path.Combine(scripts, name);
                var tmp = path + ".download";
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, path, true);
            }
            Status($"updated to {latest}" + (restart ? " (some parts finish at the next game start)" : ""));
        }

        // Replace a plugin only when the release says it has a newer version of it.
        private static bool PluginIsOlder(string name, JsonElement entry)
        {
            if (!entry.TryGetProperty("version", out var v) || !Version.TryParse(v.GetString(), out var remote)) return false;
            var path = Path.Combine(Paths.PluginPath, name);
            if (!File.Exists(path)) return true;
            return !Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion, out var local) || remote > local;
        }

        private static void CleanupOld(string dir)
        {
            foreach (var f in Directory.GetFiles(dir, "*.old*"))
            {
                try { File.Delete(f); } catch (Exception) { }
            }
        }
    }
}
