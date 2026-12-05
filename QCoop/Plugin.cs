using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using QCoop.Net;
using QCoop.Players;
using QCoop.UI;
using UnityEngine.InputSystem;

namespace QCoop
{
    // LAN co-op for Quadrillion Carrots. One player hosts (their world is the shared one), others join over the LAN.
    // Hot reloadable: lives in BepInEx/scripts, gets its Unity callbacks from HotReloader.Hooks.
    [BepInPlugin(GUID, NAME, VERSION)]
    public class Plugin : BasePlugin
    {
        public const string GUID = "zeldo.quadrillioncarrots.coop";
        public const string NAME = "Quadrillion Co-op";
        public const string VERSION = "0.3.53";

        internal static new ManualLogSource Log;
        internal static ConfigEntry<string> PlayerName;
        internal static ConfigEntry<int> Port;
        internal static ConfigEntry<Key> LobbyKey;
        internal static ConfigEntry<Key> UpdateKey;
        internal static ConfigEntry<Key> BringRobotsKey;
        internal static ConfigEntry<string> AvatarStyle;
        internal static ConfigEntry<float> AvatarScale;
        internal static ConfigEntry<bool> HideExplosions;
        internal static ConfigEntry<bool> ExplosionsSpareLooseCarrots;
        internal static ConfigEntry<bool> MaxedVacuumPullsPlanted;
        internal static ConfigEntry<bool> AutoInstallUpdates;
        internal static ConfigEntry<bool> ShowWaypoints;
        internal static ConfigEntry<Key> WaypointKey;

        internal static State S;
        private Harmony _harmony;
        private Diag.LogForward _logForward;

        public override void Load()
        {
            Log = base.Log;
            PlayerName = Config.Bind("General", "PlayerName", "", "Your name in co-op. Empty = your Steam name.");
            Port = Config.Bind("General", "Port", Protocol.DefaultPort, "TCP port used when hosting (LAN discovery uses the next port, UDP).");
            LobbyKey = Config.Bind("General", "LobbyKey", Key.F8, "Opens the co-op window.");
            AvatarStyle = Config.Bind("General", "AvatarStyle", "Carrot", new ConfigDescription(
                "How other players look: Carrot (a walking mandragora), Robot, or Simple (a capsule).",
                new AcceptableValueList<string>("Carrot", "Robot", "Simple")));
            // New key (was AvatarScale = 1.75 in 0.3.13) so existing installs pick up the new default.
            AvatarScale = Config.Bind("General", "AvatarSize", 3f, new ConfigDescription(
                "How big other players are drawn compared to the real creature (so they don't look like one). Applies right away.",
                new AcceptableValueRange<float>(0.5f, 5f)));
            HideExplosions = Config.Bind("Effects", "HideExplosions", false,
                "Don't show the blast animation of explosive carrots and grenades (sound and knock-back stay). Applies right away.");
            ExplosionsSpareLooseCarrots = Config.Bind("Effects", "ExplosionsSpareLooseCarrots", true,
                "Explosive carrots and grenades leave carrots lying on the ground alone (they still dig up planted ones). Applies right away.");
            MaxedVacuumPullsPlanted = Config.Bind("Tweaks", "MaxedVacuumPullsPlanted", true,
                "Once every vacuum upgrade is bought, the vacuum pulls planted carrots as fast as loose ones. Applies right away.");
            AutoInstallUpdates = Config.Bind("General", "AutoInstallUpdates", true,
                "Install mod updates as soon as the updater finds them, also while playing together (the session carries over). Off = only between sessions or with the update key.");
            ShowWaypoints = Config.Bind("General", "ShowWaypoints", false, "Show waypoints (light beams and on-screen markers to things to find).");
            WaypointKey = Config.Bind("General", "WaypointKey", Key.F10, "Shows / hides waypoints.");
            UpdateKey = Config.Bind("General", "UpdateKey", Key.F9, "Check for a mod update now and install it right away (even mid-session; the session resumes).");
            BringRobotsKey = Config.Bind("General", "BringRobotsKey", Key.F7, "Teleports every robot (bought, awake, not carried) to you, and they work there.");
            if (string.IsNullOrWhiteSpace(PlayerName.Value)) PlayerName.Value = SteamName() ?? "Player";
            _config = Config;

            S = new State();
            S.Discovery.StartListening();

            _logForward = new Diag.LogForward();
            BepInEx.Logging.Logger.Listeners.Add(_logForward);
            _harmony = new Harmony(GUID);
            // One group failing (e.g. after a game update) must not stop the others or the mod.
            foreach (var t in new[] { typeof(Sync.CarrotSync), typeof(Sync.HostOnly), typeof(Sync.LooseCarrots), typeof(Sync.BuffSync), typeof(Sync.CarrotHealthSync), typeof(Sync.RobotCarry), typeof(Tweaks.Effects), typeof(Sync.RobotCommands), typeof(Sync.AchievementSync) })
            {
                try { _harmony.PatchAll(t); }
                catch (Exception e) { Log.LogError($"Patching {t.Name} failed, that part won't sync: {e.Message}"); }
            }
            // Hot reloaded mid-session (e.g. an auto update): take over the live connection if the previous copy
            // handed it over, else pick the session back up by hosting / rejoining.
            HotReloader.Hooks.State.TryRemove("qcoop.resume", out var resume);
            var handover = AppDomain.CurrentDomain.GetData(Session.HandoverKey) as System.Collections.Generic.Dictionary<string, object>;
            AppDomain.CurrentDomain.SetData(Session.HandoverKey, null);
            Sync.Coop.Init(resumingJoin: handover != null || (resume != null && resume.StartsWith("join|")));
            if (handover != null)
            {
                if (S.Adopt(handover)) resume = null;
                else
                {
                    // Couldn't take it over: close it and fall back to hosting again / rejoining.
                    resume = (string)handover["role"] == "Host" ? "host" : $"join|{handover["remoteHost"]}|{handover["port"]}";
                    try
                    {
                        foreach (object[] p in (System.Collections.Generic.List<object[]>)handover["peers"]) ((System.Net.Sockets.TcpClient)p[0]).Close();
                        (handover["listener"] as System.Net.Sockets.TcpListener)?.Stop();
                    }
                    catch (Exception) { }
                }
            }
            S.Resume = resume;
            UI.Waypoints.RestoreAfterReload();
            HotReloader.Hooks.Update += OnUpdate;
            HotReloader.Hooks.LateUpdate += OnLateUpdate;
            HotReloader.Hooks.OnGUI += OnGUI;
            Log.LogInfo($"{NAME} {VERSION} loaded ({System.Linq.Enumerable.Count(_harmony.GetPatchedMethods())} patches). Press {LobbyKey.Value} in game for the co-op window.");
        }

        public override bool Unload()
        {
            HotReloader.Hooks.Update -= OnUpdate;
            HotReloader.Hooks.LateUpdate -= OnLateUpdate;
            HotReloader.Hooks.OnGUI -= OnGUI;
            _harmony?.UnpatchSelf();
            if (_logForward != null) BepInEx.Logging.Logger.Listeners.Remove(_logForward);
            S?.Dispose();
            S = null;
            return true;
        }

        private static ConfigFile _config;
        private static DateTime _configStamp;
        private static float _nextConfigCheck;

        // Pick up edits to the .cfg while the game runs (avatar size/style, keys, name).
        private static void WatchConfig()
        {
            if (UnityEngine.Time.unscaledTime < _nextConfigCheck || _config == null) return;
            _nextConfigCheck = UnityEngine.Time.unscaledTime + 2f;
            try
            {
                var stamp = System.IO.File.GetLastWriteTimeUtc(_config.ConfigFilePath);
                if (_configStamp != default && stamp != _configStamp) { _config.Reload(); Log.LogInfo("Settings reloaded"); }
                _configStamp = System.IO.File.GetLastWriteTimeUtc(_config.ConfigFilePath);
            }
            catch (Exception) { }
        }

        private static void OnUpdate()
        {
            Perf.BeginUpdate();
            Tweaks.Effects.FrameReset();
            if (Sync.Coop.WorldLoaded)
            {
                Tweaks.VacuumBoost.Tick();
                Tweaks.FlyingCollectorFix.Tick();
            }
            WatchConfig();
            var kb = Keyboard.current;
            if (kb != null && kb[LobbyKey.Value].wasPressedThisFrame) S.Lobby.Toggle();
            if (kb != null && kb[UpdateKey.Value].wasPressedThisFrame && !UI.TextBox.AnyFocused)
            {
                HotReloader.Hooks.State["qcoop.forceUpdate"] = "1";
                HotReloader.Hooks.State["qcoop.checkUpdate"] = "1";
                S.Toast.Asked();
            }
            if (kb != null && kb[BringRobotsKey.Value].wasPressedThisFrame && !UI.TextBox.AnyFocused && Sync.Coop.WorldLoaded)
            {
                try { S.Toast.Show(Sync.RobotCommands.Bring(S.Session)); }
                catch (Exception e) { Log.LogError($"Bring robots: {e}"); }
            }
            if (kb != null && kb[WaypointKey.Value].wasPressedThisFrame && !UI.TextBox.AnyFocused)
            {
                ShowWaypoints.Value = !ShowWaypoints.Value;
                S.Toast.Show(ShowWaypoints.Value ? $"Waypoints shown ({UI.Waypoints.Count})" : "Waypoints hidden");
            }
            UI.Waypoints.Tick();
            S.Toast.Watch();
            UI.TextBox.Tick();
            S.Tick();
            Dev.DevCommands.Tick(S);
            Perf.EndUpdate();
        }

        private static void OnLateUpdate() => S.Lobby.LateUpdate();

        private static void OnGUI()
        {
            long t0 = Perf.Now();
            S.Avatars.OnGUI();
            UI.Waypoints.OnGUI();
            S.Toast.OnGUI();
            S.Lobby.OnGUI(S);
            Perf.Add("gui", t0);
            Perf.AddFrame(t0);
        }

        private static string SteamName()
        {
            try { return Steamworks.SteamFriends.GetPersonaName(); }
            catch (Exception) { return null; }
        }

        // Everything a hot reload must tear down.
        internal sealed class State : IDisposable
        {
            public Session Session;
            public readonly Discovery Discovery = new Discovery();
            public readonly Avatars Avatars = new Avatars();
            public readonly Lobby Lobby = new Lobby();
            public readonly Toast Toast = new Toast();
            public string LastStatus = "";
            public string Resume;       // "host" or "join|ip|port" after a reload

            public void Host()
            {
                if (!Sync.Coop.WorldLoaded) { LastStatus = "Load your world first, then host."; return; }
                try { Attach(Session.StartHost(PlayerName.Value, Port.Value)); }
                catch (Exception e) { LastStatus = "Can't host: " + e.Message; Log.LogError(LastStatus); }
            }

            public void Join(string host, int port) => Attach(Session.Join(PlayerName.Value, host, port));

            // Carry on with the connection the previous copy of the mod handed over.
            public bool Adopt(System.Collections.Generic.Dictionary<string, object> d)
            {
                try
                {
                    var s = Session.Adopt(d);
                    Attach(s, adopted: true, clientReady: d.TryGetValue("ready", out var r) && r is bool b && b, handover: d);
                    Sync.Coop.Readopting = true;
                    try { s.AnnouncePlayers(); }
                    finally { Sync.Coop.Readopting = false; }
                    Log.LogInfo($"Kept the co-op session through the reload ({s.Role}, {s.Players.Count} other players)");
                    return true;
                }
                catch (Exception e)
                {
                    Log.LogError($"Couldn't take over the session after the reload: {e}");
                    return false;
                }
            }

            private void Attach(Session s, bool adopted = false, bool clientReady = false, System.Collections.Generic.Dictionary<string, object> handover = null)
            {
                Session = s;
                s.PlayerJoined += (id, name) => { Avatars.OnJoined(id, name); Lobby.AddLine($"* {name} joined"); };
                s.PlayerLeft += id => { Lobby.AddLine($"* {NameOf(id)} left"); Avatars.OnLeft(id); };
                s.PlayerStateReceived += Avatars.OnState;
                Sync.Coop.Attach(s, adopted, clientReady, handover);
                s.ChatReceived += (id, text) => Lobby.AddLine($"{NameOf(id)}: {text}");
                s.Ended += reason =>
                {
                    LastStatus = reason;
                    Lobby.AddLine($"* {reason}");
                    Avatars.Clear();
                    Session = null;
                };
                LastStatus = s.Status;
            }

            public void Leave(string reason) => Session?.End(reason);

            private string NameOf(byte id) => Session != null && Session.Players.TryGetValue(id, out var n) ? n : "Player " + id;

            public void Tick()
            {
                TickResume();
                var s = Session;
                // Updates carry the session over, so with AutoInstallUpdates they don't need to wait for it to end.
                HotReloader.Hooks.State["qcoop.busy"] = s != null && s.Players.Count > 0 && !AutoInstallUpdates.Value ? "1" : "0";
                if (s == null) { Sync.Coop.Tick(); return; }
                long t0 = Perf.Now();
                s.Tick();
                Perf.Add("network", t0);
                if (Session == null) return;
                Sync.Coop.Tick();
                if (s.Role == Session.Mode.Host) Discovery.Beacon(s.LocalName, Port.Value, s.Players.Count);
                t0 = Perf.Now();
                if (s.Connected) Avatars.Tick(s);
                Perf.Add("avatars", t0);
            }

            private void TickResume()
            {
                if (Resume == null || Session != null) return;
                if (Resume == "host")
                {
                    if (!Sync.Coop.WorldLoaded) return;
                    Resume = null;
                    Log.LogInfo("Resuming: hosting again after a reload");
                    Host();
                }
                else
                {
                    var p = Resume.Split('|');
                    Resume = null;
                    Log.LogInfo($"Resuming: rejoining {p[1]} after a reload");
                    Join(p[1], int.Parse(p[2]));
                }
            }

            public void Dispose()
            {
                var s = Session;
                bool handedOver = false;
                if (s != null)
                {
                    // Hand the live connection to the next copy of the mod; fall back to ending it and resuming.
                    try
                    {
                        var extra = new System.Collections.Generic.Dictionary<string, object> { ["ready"] = Sync.Coop.IsReadyClient };
                        // Send what's queued and pass on what we know (box ids, loose carrots seen) so nothing is
                        // forgotten or renumbered across the reload.
                        try { Sync.Coop.SaveHandover(s, extra); }
                        catch (Exception e) { Log.LogWarning($"Saving sync state for the reload failed: {e.Message}"); }
                        handedOver = s.Detach(extra);
                    }
                    catch (Exception e) { Log.LogWarning($"Handover failed: {e.Message}"); }
                    if (!handedOver)
                        HotReloader.Hooks.State["qcoop.resume"] = s.Role == Session.Mode.Host ? "host" : $"join|{s.RemoteHost}|{s.Port}";
                    else Log.LogInfo("Handing the co-op session over to the reloaded mod");
                }
                if (!handedOver) Session?.End("Mod reloaded");
                Sync.Coop.Dispose();
                UI.Waypoints.SaveForReload();
                UI.Waypoints.Clear(share: false);
                Avatars.Clear();
                Discovery.Dispose();
                if (Lobby.Visible) Lobby.Toggle();
            }
        }
    }
}
