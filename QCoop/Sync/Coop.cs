using System;
using System.Collections.Generic;
using System.IO;
using QCoop.Net;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // Ties gameplay sync to the session: world transfer on join, then carrots + wallet while everyone is in the world.
    //
    // Join flow (client): Welcome -> host saves and sends World.bin -> we go to the main menu (the game saves our own
    // world on the way out), back up our World.bin (SaveGuard), write the host's, load it -> Ready. Leaving: main menu,
    // then our own World.bin comes back.
    internal static class Coop
    {
        private enum Phase { Idle, WaitSnapshot, ToMenu, Loading, Ready, Restoring }

        private static Session _session;
        public static Session Session => _session;
        private static Phase _phase;
        private static byte[] _snapshot;
        private static float _phaseTime;
        private static readonly WalletSync Wallet = new WalletSync();
        // Shared inventory counters (index = stat id).
        private static readonly WalletSync[] Stats = { null, WalletSync.Keys(), WalletSync.Mandragoras(), WalletSync.Souls() };

        // host: snapshot in progress
        private static readonly HashSet<byte> _snapshotFor = new HashSet<byte>();
        private static float _snapshotStarted = -1f;
        private static DateTime _snapshotMtime;

        public static bool IsClient => _session != null && _session.Role == Session.Mode.Client;
        public static bool Syncing => _session != null && (_session.Role == Session.Mode.Host ? WorldLoaded : _phase == Phase.Ready);
        public static bool WorldLoaded => Game.World != null && Game.World.IsLoaded;
        public static string PhaseText => _session == null ? (_phase == Phase.Restoring ? "restoring your save" : "") : _phase switch
        {
            Phase.WaitSnapshot => "waiting for the host's world...",
            Phase.ToMenu => "leaving your world...",
            Phase.Loading => "loading the host's world...",
            Phase.Ready => "in the host's world",
            _ => "",
        };

        public static void Init(bool resumingJoin)
        {
            // The game closed during a co-op session last time: our own save is in the backup. (Not when the mod was
            // just reloaded mid-session: then we rejoin, and the backup stays until we really leave.)
            if (SaveGuard.Active && !resumingJoin) SetPhase(Phase.Restoring);
        }

        public static bool IsReadyClient => IsClient && _phase == Phase.Ready;
        private static bool _resendBoxes;
        private static readonly HashSet<byte> _versionSent = new HashSet<byte>();
        // Someone runs a newer version: keep asking the updater (every 30 s) until this copy is replaced - right after a
        // release the download server can still hand out the previous version for a little while.
        private static string _newerPeer;
        private static float _nextUpdateTry;

        private static void TickVersion()
        {
            if (_newerPeer == null || Time.unscaledTime < _nextUpdateTry) return;
            if (Compare(_newerPeer, Plugin.VERSION) <= 0) { _newerPeer = null; return; }
            _nextUpdateTry = Time.unscaledTime + 30f;
            Plugin.Log.LogInfo($"Another player runs {_newerPeer}: updating");
            HotReloader.Hooks.State["qcoop.forceUpdate"] = "1";
            HotReloader.Hooks.State["qcoop.checkUpdate"] = "1";
        }
        public static readonly Dictionary<byte, string> PeerVersions = new Dictionary<byte, string>();

        private static void OnVersion(byte from, string version)
        {
            PeerVersions[from] = version;
            int cmp = Compare(version, Plugin.VERSION);
            Plugin.Log.LogInfo($"Player {from} runs {version}{(cmp == 0 ? "" : cmp > 0 ? " (newer: updating)" : " (older)")}");
            if (cmp > 0) { _newerPeer = version; _nextUpdateTry = 0f; }
            // Answer once so they learn ours too (they may have attached before we did).
            if (_session != null && _versionSent.Add(from))
                _session.SendGameTo(from, w => { w.Write((byte)GameKind.Version); w.Write(Plugin.VERSION); });
        }

        private static int Compare(string a, string b)
        {
            System.Version.TryParse(a, out var va);
            System.Version.TryParse(b, out var vb);
            return va == null || vb == null ? 0 : va.CompareTo(vb);
        }
        // Set while a reloaded copy re-announces players it took over: they already have the world.
        public static bool Readopting;

        public static void Attach(Session s, bool adopted = false, bool clientReady = false, Dictionary<string, object> handover = null)
        {
            _session = s;
            ResetSync();
            bool boxesKept = false;
            if (handover != null)
            {
                try
                {
                    boxesKept = BoxSync.Import(s, handover);
                    LooseCarrots.Import(handover);
                }
                catch (Exception e) { Plugin.Log.LogWarning($"Restoring sync state after the reload failed: {e.Message}"); }
            }
            _snapshotFor.Clear();
            _snapshotStarted = -1f;
            SetPhase(s.Role == Session.Mode.Client ? (adopted && clientReady ? Phase.Ready : Phase.WaitSnapshot) : Phase.Idle);
            // After a hot reload the box ids start over: the host re-sends its list, a client asks for it.
            _resendBoxes = adopted && !boxesKept;
            s.GameMessageReceived += OnGame;
            // Tell everyone our version (also after a hot reload): a player on an older one updates itself.
            _versionSent.Clear();
            s.SendGame(w => { w.Write((byte)GameKind.Version); w.Write(Plugin.VERSION); });
            s.PlayerJoined += (id, name) => s.SendGameTo(id, w => { w.Write((byte)GameKind.Version); w.Write(Plugin.VERSION); });
            s.PlayerJoined += (id, name) => { if (s.Role == Session.Mode.Host && !Readopting) _snapshotFor.Add(id); };
            s.PlayerLeft += id => { if (s.Role == Session.Mode.Host) RobotCarry.OnPlayerLeft(id); };
            s.Ended += _ =>
            {
                _session = null;
                ResetSync();
                if (s.Role == Session.Mode.Client && SaveGuard.Active) SetPhase(Phase.Restoring);
                else SetPhase(Phase.Idle);
            };
        }

        private static void ResetSync()
        {
            CarrotSync.Reset();
            Wallet.Reset();
            foreach (var st in Stats) st?.Reset();
            WorldState.Reset();
            RobotSync.Reset();
            RobotCarry.Reset();
            LooseCarrots.Reset();
            BoxSync.Reset();
            BuffSync.Reset();
            CarrotHealthSync.Reset();
            Reconcile.Reset();
            AchievementSync.Reset();
            Diag.MandraWatch.Reset();
        }

        private static void SetPhase(Phase p)
        {
            _phase = p;
            _phaseTime = Time.unscaledTime;
        }

        private static void OnGame(byte from, BinaryReader r)
        {
            var kind = (GameKind)r.ReadByte();
            switch (kind)
            {
                case GameKind.Snapshot when IsClient:
                    _snapshot = r.ReadBytes(r.ReadInt32());
                    Plugin.Log.LogInfo($"Got the host's world ({_snapshot.Length / 1024} KB)");
                    if (_phase == Phase.WaitSnapshot) SetPhase(Phase.ToMenu);
                    break;
                case GameKind.Carrots:
                    CarrotSync.Receive(r);
                    break;
                case GameKind.CoinDelta when !IsClient:
                    if (WorldLoaded) Wallet.OnDelta(from, r);
                    break;
                case GameKind.StatDelta when !IsClient:
                {
                    byte stat = r.ReadByte();
                    if (WorldLoaded && stat < Stats.Length && Stats[stat] != null) Stats[stat].OnDelta(from, r);
                    break;
                }
                case GameKind.StatBalance when IsClient:
                {
                    byte stat = r.ReadByte();
                    if (_phase == Phase.Ready && stat < Stats.Length && Stats[stat] != null) Stats[stat].OnBalance(_session.LocalId, r);
                    break;
                }
                case GameKind.Balance when IsClient:
                    if (_phase == Phase.Ready) Wallet.OnBalance(_session.LocalId, r);
                    break;
                case GameKind.WorldState:
                    WorldState.Receive(r);
                    break;
                case GameKind.Robots when IsClient:
                    RobotSync.Receive(r);
                    break;
                case GameKind.Loose:
                    LooseCarrots.Receive(r);
                    break;
                case GameKind.Replant:
                    if (Syncing) LooseCarrots.ReceiveReplant();
                    break;
                case GameKind.Boxes:
                    BoxSync.Receive(r);
                    break;
                case GameKind.Buff:
                    BuffSync.Receive(from, r);
                    break;
                case GameKind.Log when !IsClient:
                {
                    string line = r.ReadString();
                    string name = _session.Players.TryGetValue(from, out var n) ? n : "player " + from;
                    Plugin.Log.LogMessage($"[from {name}] {line}");
                    break;
                }
                case GameKind.RobotCommand:
                    if (Syncing) RobotCommands.Receive(from, r, _session);
                    break;
                case GameKind.Achievement:
                    if (Syncing) AchievementSync.Receive(from, r);
                    break;
                case GameKind.Waypoint:
                    UI.Waypoints.Receive(r);
                    break;
                case GameKind.Version:
                    OnVersion(from, r.ReadString());
                    break;
                case GameKind.Reconcile:
                    if (Syncing) Reconcile.Receive(from, r, _session);
                    break;
                case GameKind.CarrotHealth:
                    CarrotHealthSync.Receive(r);
                    break;
                case GameKind.RobotCarry when !IsClient:
                    if (Syncing) RobotCarry.Receive(from, r);
                    break;
                case GameKind.Ready when !IsClient:
                    Plugin.Log.LogInfo($"Player {from} is in the world");
                    if (WorldLoaded) BoxSync.SendListTo(_session, from);
                    break;
            }
        }

        public static void Tick()
        {
            var s = _session;
            if (_phase == Phase.Restoring) { TickRestore(); return; }
            if (s == null || !s.Connected) return;

            if (s.Role == Session.Mode.Host)
            {
                if (!WorldLoaded) { s.End("Host left the world"); return; }
                TickHostSnapshot(s);
            }
            else TickClientJoin(s);

            if (_resendBoxes && Syncing)
            {
                _resendBoxes = false;
                if (s.Role == Session.Mode.Host) foreach (var id in s.Players.Keys) BoxSync.SendListTo(s, id);
                else s.SendGame(w => w.Write((byte)GameKind.Ready));
            }
            if (Syncing)
            {
                // Each part on its own: if a game update breaks one, the others keep working.
                Step("carrots", () => { CarrotSync.ApplyIncoming(); CarrotSync.Flush(s); });
                Step("carrot damage", () => CarrotHealthSync.Tick(s));
                Step("loose carrots", () => { LooseCarrots.ApplyIncoming(); LooseCarrots.Tick(s); });
                Step("reconcile", () => Reconcile.Tick(s));
                Step("version", TickVersion);
                Step("achievements and chains", () => AchievementSync.Tick(s));
                Step("mandragora log", () => Diag.MandraWatch.Tick(s));
                Step("log forward", () => Diag.LogForward.Flush(s));
                Step("wallet", () => Wallet.Tick(s));
                Step("keys and mandragoras", () => { foreach (var st in Stats) st?.Tick(s); });
                Step("world", () => WorldState.Tick(s));
                Step("boxes", () => BoxSync.Tick(s));
                Step("buffs", () => BuffSync.Tick(s));
                Step("robots", () => { if (s.Role == Session.Mode.Host) RobotSync.HostTick(s); else RobotSync.ClientTick(); });
                Step("robot carrying", () => { if (s.Role == Session.Mode.Host) RobotCarry.HostTick(); else RobotCarry.ClientTick(s); });
            }
        }

        private static readonly Dictionary<string, float> _stepErrorAt = new Dictionary<string, float>();

        private static void Step(string name, Action step)
        {
            long t0 = Perf.Now();
            try { step(); }
            catch (Exception e)
            {
                if (_stepErrorAt.TryGetValue(name, out var at) && Time.unscaledTime - at < 10f) return;
                _stepErrorAt[name] = Time.unscaledTime;
                Plugin.Log.LogError($"{name} sync failed: {e}");
            }
            finally { Perf.Add(name, t0); }
        }

        // ---- host ----

        private static void TickHostSnapshot(Session s)
        {
            if (_snapshotFor.Count == 0) return;
            var file = SaveGuard.WorldFile;
            if (_snapshotStarted < 0f)
            {
                _snapshotMtime = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
                _snapshotStarted = Time.unscaledTime;
                Game.World.SaveAsync(Il2CppSystem.Threading.CancellationToken.None);
                return;
            }
            bool written = File.Exists(file) && File.GetLastWriteTimeUtc(file) > _snapshotMtime
                           && (DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds > 0.5;
            bool timedOut = Time.unscaledTime - _snapshotStarted > 8f;
            if (!written && !timedOut) return;
            if (!written) Plugin.Log.LogWarning("World save didn't finish in time; sending the last saved world");
            byte[] bytes;
            try { bytes = File.ReadAllBytes(file); }
            catch (IOException e) { Plugin.Log.LogWarning($"Can't read world yet: {e.Message}"); return; }
            foreach (var id in _snapshotFor)
            {
                s.SendGameTo(id, w => { w.Write((byte)GameKind.Snapshot); w.Write(bytes.Length); w.Write(bytes); });
                Plugin.Log.LogInfo($"Sent world ({bytes.Length / 1024} KB) to player {id}");
            }
            _snapshotFor.Clear();
            _snapshotStarted = -1f;
        }

        // ---- client ----

        private static void TickClientJoin(Session s)
        {
            float t = Time.unscaledTime - _phaseTime;
            switch (_phase)
            {
                case Phase.ToMenu:
                    if (WorldLoaded || Game.World.IsLoading)
                    {
                        if (t < 0.1f) Game.State.LoadMenu(false);
                        else if (t > 30f) { s.End("Couldn't leave your world"); }
                        return;
                    }
                    if (t < 2f) return;     // let the exit save finish
                    try
                    {
                        SaveGuard.BackupOwnWorld();
                        SaveGuard.WriteHostWorld(_snapshot);
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogError($"Couldn't swap in the host's world: {e}");
                        s.End("Couldn't load the host's world (your save is untouched)");
                        return;
                    }
                    _snapshot = null;
                    Game.State.LoadGameplay(false, WorldLoadMode.Default);
                    SetPhase(Phase.Loading);
                    break;
                case Phase.Loading:
                    if (WorldLoaded && !Game.World.IsLoading)
                    {
                        SetPhase(Phase.Ready);
                        ResetSync();
                        s.SendGame(w => w.Write((byte)GameKind.Ready));
                        Plugin.Log.LogInfo("In the host's world");
                    }
                    else if (t > 90f) s.End("Loading the host's world took too long");
                    break;
                case Phase.Ready:
                    if (!WorldLoaded && t > 2f) s.End("You left the world");
                    break;
            }
        }

        // Back to our own save: leave the host's world first so its exit save can't land on top of the restore.
        private static void TickRestore()
        {
            float t = Time.unscaledTime - _phaseTime;
            if (Game.World == null || Game.State == null) return;   // game still starting
            if (WorldLoaded || Game.World.IsLoading)
            {
                if (t < 0.1f || (t > 5f && (int)t % 10 == 0 && Time.frameCount % 60 == 0)) Game.State.LoadMenu(false);
                return;
            }
            if (t < 2f) return;
            try { SaveGuard.RestoreOwnWorld(); }
            catch (Exception e) { Plugin.Log.LogError($"Restoring your save failed (backup is in Game/qcoop-backup): {e}"); }
            SetPhase(Phase.Idle);
        }

        // Before a hot reload hands the session over: send what's queued, and save what the next copy needs.
        public static void SaveHandover(Session s, Dictionary<string, object> into)
        {
            if (!Syncing) return;
            CarrotSync.ApplyIncoming();
            CarrotSync.Flush(s, force: true);
            LooseCarrots.ApplyIncoming();
            BoxSync.Export(into);
            LooseCarrots.Export(into);
        }

        public static void Dispose()
        {
            _session = null;
            ResetSync();
        }
    }
}
