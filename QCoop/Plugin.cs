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
        public const string VERSION = "0.3.8";

        internal static new ManualLogSource Log;
        internal static ConfigEntry<string> PlayerName;
        internal static ConfigEntry<int> Port;
        internal static ConfigEntry<Key> LobbyKey;
        internal static ConfigEntry<Key> UpdateKey;
        internal static ConfigEntry<string> AvatarStyle;

        internal static State S;
        private Harmony _harmony;

        public override void Load()
        {
            Log = base.Log;
            PlayerName = Config.Bind("General", "PlayerName", "", "Your name in co-op. Empty = your Steam name.");
            Port = Config.Bind("General", "Port", Protocol.DefaultPort, "TCP port used when hosting (LAN discovery uses the next port, UDP).");
            LobbyKey = Config.Bind("General", "LobbyKey", Key.F8, "Opens the co-op window.");
            AvatarStyle = Config.Bind("General", "AvatarStyle", "Carrot", new ConfigDescription(
                "How other players look: Carrot (a walking mandragora), Robot, or Simple (a capsule).",
                new AcceptableValueList<string>("Carrot", "Robot", "Simple")));
            UpdateKey = Config.Bind("General", "UpdateKey", Key.F9, "Check for a mod update now and install it right away (even mid-session; the session resumes).");
            if (string.IsNullOrWhiteSpace(PlayerName.Value)) PlayerName.Value = SteamName() ?? "Player";

            S = new State();
            S.Discovery.StartListening();

            _harmony = new Harmony(GUID);
            // One group failing (e.g. after a game update) must not stop the others or the mod.
            foreach (var t in new[] { typeof(Sync.CarrotSync), typeof(Sync.HostOnly), typeof(Sync.LooseCarrots), typeof(Sync.BuffSync) })
            {
                try { _harmony.PatchAll(t); }
                catch (Exception e) { Log.LogError($"Patching {t.Name} failed, that part won't sync: {e.Message}"); }
            }
            // Hot reloaded mid-session (e.g. an auto update): pick the session back up.
            HotReloader.Hooks.State.TryRemove("qcoop.resume", out var resume);
            S.Resume = resume;
            Sync.Coop.Init(resumingJoin: resume != null && resume.StartsWith("join|"));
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
            S?.Dispose();
            S = null;
            return true;
        }

        private static void OnUpdate()
        {
            var kb = Keyboard.current;
            if (kb != null && kb[LobbyKey.Value].wasPressedThisFrame) S.Lobby.Toggle();
            if (kb != null && kb[UpdateKey.Value].wasPressedThisFrame && !UI.TextBox.AnyFocused)
            {
                HotReloader.Hooks.State["qcoop.forceUpdate"] = "1";
                HotReloader.Hooks.State["qcoop.checkUpdate"] = "1";
                S.Toast.Asked();
            }
            S.Toast.Watch();
            UI.TextBox.Tick();
            S.Tick();
            Dev.DevCommands.Tick(S);
        }

        private static void OnLateUpdate() => S.Lobby.LateUpdate();

        private static void OnGUI()
        {
            S.Avatars.OnGUI();
            S.Toast.OnGUI();
            S.Lobby.OnGUI(S);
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

            private void Attach(Session s)
            {
                Session = s;
                s.PlayerJoined += (id, name) => { Avatars.OnJoined(id, name); Lobby.AddLine($"* {name} joined"); };
                s.PlayerLeft += id => { Lobby.AddLine($"* {NameOf(id)} left"); Avatars.OnLeft(id); };
                s.PlayerStateReceived += Avatars.OnState;
                Sync.Coop.Attach(s);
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
                HotReloader.Hooks.State["qcoop.busy"] = s != null && s.Players.Count > 0 ? "1" : "0";
                if (s == null) { Sync.Coop.Tick(); return; }
                s.Tick();
                if (Session == null) return;
                Sync.Coop.Tick();
                if (s.Role == Session.Mode.Host) Discovery.Beacon(s.LocalName, Port.Value, s.Players.Count);
                if (s.Connected) Avatars.Tick(s);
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
                if (s != null)
                    HotReloader.Hooks.State["qcoop.resume"] = s.Role == Session.Mode.Host ? "host" : $"join|{s.RemoteHost}|{s.Port}";
                HotReloader.Hooks.State["qcoop.busy"] = "0";
                Session?.End("Mod reloaded");
                Sync.Coop.Dispose();
                Avatars.Clear();
                Discovery.Dispose();
                if (Lobby.Visible) Lobby.Toggle();
            }
        }
    }
}
