using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // Loose carrots (dug up, dropped or knocked out and lying on the ground) and the replant lever.
    //
    // A loose carrot that has come to rest sits in its chunk's carrot lists like a planted one, but its index is in
    // the chunk's _settledSlots (the robots' "loose work" index). Twice a second we read that set (from memory, see
    // ChunkRaw) for every loaded chunk and compare with last time (same chunk object only, so streaming in/out isn't mistaken for anything):
    // new ones are sent with their pose, vanished ones (picked up) as removals.
    //
    // A remote loose carrot is created the way the game restores loose carrots from a save:
    // CarrotManagerBurst.RestoreLooseCarrot(DugUpCarrotSave, persistentId), non-instanced so it spawns as a physics
    // carrot that drops and settles into a loose chunk (game build 27154519+; before that, chunks streamed and this went
    // through _savedDugUpCarrotsByChunk + RestoreDugUpCarrots). A remote pickup removes it from its chunk and calls
    // ForgetDugUpCarrot.
    [HarmonyPatch]
    internal static class LooseCarrots
    {
        private sealed class ChunkState { public IntPtr Ptr; public HashSet<int> Loose = new HashSet<int>(); }

        private static readonly Dictionary<(string, Vector2Int), ChunkState> _seen = new Dictionary<(string, Vector2Int), ChunkState>();
        private static readonly List<(string mgr, int pid, int field, Vector3 pos, Quaternion rot, float scale)> _adds = new List<(string, int, int, Vector3, Quaternion, float)>();
        private static readonly List<(string mgr, int pid)> _removes = new List<(string, int)>();
        private static float _nextPoll;
        private static readonly HashSet<(string, Vector2Int)> _alive = new HashSet<(string, Vector2Int)>();
        // Remote carrots still falling here: (manager, pid) -> when they were added. Forgotten after a minute (one that
        // never settles shouldn't count as present forever).
        private static readonly Dictionary<(string, int), float> _expected = new Dictionary<(string, int), float>();

        private static bool Settling(string mgr, int pid) => _expected.TryGetValue((mgr, pid), out var at) && Time.unscaledTime - at < 60f;
        private static bool _replanting;
        private static bool _replantPending;
        public static int Sent, Applied, Chunks;
        public static double LastPollMs;

        public static void Reset()
        {
            _seen.Clear();
            _sweepManager = -1;
            _sweepAdds = null; _sweepRemoves = null;
            _adds.Clear();
            _removes.Clear();
            _replantPending = false;
            _expected.Clear();
        }

        // ---- hot reload: keep what we've seen, so changes during the reload aren't missed ----

        private const string HandoverLoose = "loose";
        private const string HandoverExpected = "looseExpected";

        public static void Export(Dictionary<string, object> into)
        {
            var seen = new Dictionary<(string, Vector2Int), (IntPtr, HashSet<int>)>();
            foreach (var (k, st) in _seen) seen[k] = (st.Ptr, st.Loose);
            into[HandoverLoose] = seen;
            into[HandoverExpected] = new Dictionary<(string, int), float>(_expected);
        }

        public static void Import(Dictionary<string, object> from)
        {
            if (from.TryGetValue(HandoverLoose, out var o) && o is Dictionary<(string, Vector2Int), (IntPtr, HashSet<int>)> seen)
                foreach (var (k, (ptr, loose)) in seen) _seen[k] = new ChunkState { Ptr = ptr, Loose = loose };
            if (from.TryGetValue(HandoverExpected, out var e) && e is Dictionary<(string, int), float> expected)
                foreach (var (k, at) in expected) _expected[k] = at;
        }

        // ---- what changed lately (for Reconcile) ----

        public static float LastReplant = -100f;
        // (manager, pid) -> when it last came or went here, and whether it went (picked up / removed).
        private static readonly Dictionary<(string, int), (float at, bool removed)> _recent = new Dictionary<(string, int), (float, bool)>();
        private static float _nextPrune;

        private static void Note(string mgr, int pid, bool removed) => _recent[(mgr, pid)] = (Time.unscaledTime, removed);

        public static bool RecentlyChanged(string mgr, int pid, float seconds) =>
            _recent.TryGetValue((mgr, pid), out var r) && Time.unscaledTime - r.at < seconds;

        public static bool WasRemoved(string mgr, int pid) => _recent.TryGetValue((mgr, pid), out var r) && r.removed;

        private static void PruneRecent()
        {
            if (Time.unscaledTime < _nextPrune) return;
            _nextPrune = Time.unscaledTime + 60f;
            var old = new List<(string, int)>();
            foreach (var (k, v) in _recent) if (Time.unscaledTime - v.at > 900f) old.Add(k);
            foreach (var k in old) _recent.Remove(k);
            var stale = new List<(string, int)>();
            foreach (var (k, at) in _expected) if (Time.unscaledTime - at > 60f) stale.Add(k);
            foreach (var k in stale) _expected.Remove(k);
        }

        // Dev/diagnostics: what this machine knows about a carrot.
        public static string Describe(string mgr, int pid)
        {
            var m = CarrotSync.Find(mgr);
            if (m == null) return "no manager";
            var found = new List<(IntPtr chunk, int index, int pid, int field)>();
            ChunkRaw.FindCarrots(m, new HashSet<int> { pid }, found);
            var where = new List<string>();
            foreach (var f in found) where.Add($"chunk idx {f.index}{(ChunkRaw.Settled(f.chunk, _loose) && _loose.ContainsKey(pid) ? " settled" : " not-settled")}");
            bool saved = m._savedDugUpCarrots != null && m._savedDugUpCarrots.ContainsKey(pid);
            _recent.TryGetValue((mgr, pid), out var rec);
            return $"pid {pid}: collected={m._collectedCarrots?.Contains(pid)} savedLoose={saved} falling={Settling(mgr, pid)} " +
                   $"in chunks=[{string.Join(", ", where)}] last change {(rec.at > 0 ? $"{Time.unscaledTime - rec.at:0}s ago ({(rec.removed ? "removed" : "added")})" : "none")}";
        }

        // Loose carrots we know of in a manager: settled ones (last sweep) and remote ones still falling.
        public static HashSet<int> LooseSet(string mgr, bool withFalling = true)
        {
            var set = new HashSet<int>();
            foreach (var ((m, _), st) in _seen) if (m == mgr) set.UnionWith(st.Loose);
            if (withFalling) foreach (var ((m, pid), _) in _expected) if (m == mgr && Settling(m, pid)) set.Add(pid);
            return set;
        }

        // Send these loose carrots (with where they lie here) as adds - to everyone, or one player.
        public static int SendAdds(Net.Session s, string mgr, ICollection<int> pids, byte? to = null)
        {
            var m = CarrotSync.Find(mgr);
            if (m == null || pids.Count == 0) return 0;
            var want = new HashSet<int>(pids);
            var adds = new List<(int, int, Vector3, Quaternion, float)>();
            ChunkRaw.Chunks(m, _chunkList);
            foreach (var (_, chunk) in _chunkList)
            {
                if (!ChunkRaw.Settled(chunk, _loose)) continue;
                foreach (var (pid, index) in _loose)
                    if (want.Remove(pid)) { adds.Add(ChunkRaw.Pose(chunk, index, pid)); Note(mgr, pid, false); }
                if (want.Count == 0) break;
            }
            if (adds.Count > 0) Send(s, mgr, adds, new List<int>(), to);
            return adds.Count;
        }

        public static void SendRemoves(Net.Session s, string mgr, List<int> pids, byte? to = null)
        {
            if (pids.Count > 0) Send(s, mgr, new List<(int, int, Vector3, Quaternion, float)>(), pids, to);
        }

        private static void Send(Net.Session s, string mgr, List<(int, int, Vector3, Quaternion, float)> a, List<int> r, byte? to)
        {
            void Body(BinaryWriter w)
            {
                w.Write((byte)GameKind.Loose);
                w.Write(mgr);
                w.Write(a.Count);
                foreach (var (pid, field, pos, rot, scale) in a)
                {
                    w.Write(pid); w.Write(field);
                    w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
                    w.Write(rot.x); w.Write(rot.y); w.Write(rot.z); w.Write(rot.w);
                    w.Write(scale);
                }
                w.Write(r.Count);
                foreach (var pid in r) w.Write(pid);
            }
            if (to.HasValue) s.SendGameTo(to.Value, Body); else s.SendGame(Body);
            Sent += a.Count + r.Count;
        }

        // ---- replant lever ----

        [HarmonyPostfix, HarmonyPatch(typeof(WorldService), nameof(WorldService.ReplantLostCarrots))]
        private static void ReplantPostfix()
        {
            if (_replanting || !Coop.Syncing) return;
            _replantPending = true;
            LastReplant = Time.unscaledTime;
        }

        public static void ReceiveReplant()
        {
            LastReplant = Time.unscaledTime;
            _replanting = true;
            try { Plugin.Log.LogInfo($"Remote replant: {Game.World.ReplantLostCarrots()} carrots"); }
            catch (Exception e) { Plugin.Log.LogError($"Replant: {e}"); }
            finally { _replanting = false; }
            _seen.Clear();      // the replant moved everything around; take a fresh baseline
        }

        // ---- polling ----

        private static readonly List<(Vector2Int, IntPtr)> _chunkList = new List<(Vector2Int, IntPtr)>();
        private static readonly Dictionary<int, int> _loose = new Dictionary<int, int>();

        // Twice a second: every loaded chunk's settled slots, read straight from memory (ChunkRaw), spread over frames
        // (about half a millisecond each) so a busy harvest doesn't show up as a hitch.
        private static int _sweepManager = -1, _sweepChunk;
        private static Dictionary<string, List<(int, int, Vector3, Quaternion, float)>> _sweepAdds;
        private static Dictionary<string, List<int>> _sweepRemoves;
        private static double _sweepMs;
        private static readonly HashSet<int> _pidSet = new HashSet<int>();

        public static unsafe void Tick(Net.Session s)
        {
            if (_replantPending)
            {
                _replantPending = false;
                s.SendGame(w => w.Write((byte)GameKind.Replant));
                _seen.Clear();
            }
            if (_sweepManager < 0)
            {
                if (Time.unscaledTime < _nextPoll) return;
                _nextPoll = Time.unscaledTime + 0.5f;
                _sweepManager = 0; _sweepChunk = 0; _sweepMs = 0;
                _sweepAdds = null; _sweepRemoves = null;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var managers = CarrotSync.Managers();
            while (_sweepManager < managers.Count && sw.Elapsed.TotalMilliseconds < 0.5)
            {
                var (id, m) = managers[_sweepManager];
                if (m == null || m.WasCollected) { _sweepManager++; _sweepChunk = 0; continue; }
                // Re-read every frame (cheap): chunks may have come or gone since the last slice.
                ChunkRaw.Chunks(m, _chunkList);
                while (_sweepChunk < _chunkList.Count && sw.Elapsed.TotalMilliseconds < 0.5)
                {
                    var (coord, chunk) = _chunkList[_sweepChunk++];
                    var key = (id, coord);
                    bool any = ChunkRaw.Settled(chunk, _loose);
                    bool known = _seen.TryGetValue(key, out var st) && st.Ptr == chunk;
                    if (!any && known && st.Loose.Count == 0) continue;     // most chunks: nothing loose, nothing was
                    if (!known)
                    {
                        _seen[key] = new ChunkState { Ptr = chunk, Loose = new HashSet<int>(_loose.Keys) };
                        continue;
                    }
                    bool changed = st.Loose.Count != _loose.Count;
                    foreach (var (pid, index) in _loose)
                    {
                        if (st.Loose.Contains(pid)) continue;
                        changed = true;
                        if (_expected.Remove((id, pid))) continue;    // a remote carrot settling here: the sender knows
                        _sweepAdds ??= new Dictionary<string, List<(int, int, Vector3, Quaternion, float)>>();
                        if (!_sweepAdds.TryGetValue(id, out var a)) _sweepAdds[id] = a = new List<(int, int, Vector3, Quaternion, float)>();
                        a.Add(ChunkRaw.Pose(chunk, index, pid));
                        Note(id, pid, false);
                    }
                    bool pidsRead = false;
                    foreach (var pid in st.Loose)
                    {
                        if (_loose.ContainsKey(pid)) continue;
                        changed = true;
                        // Gone from the settled set: picked up - unless it's still in the chunk (re-planted) or now flying.
                        if (!pidsRead) { ReadPids(chunk); pidsRead = true; }
                        if (_pidSet.Contains(pid)) continue;
                        _sweepRemoves ??= new Dictionary<string, List<int>>();
                        if (!_sweepRemoves.TryGetValue(id, out var r)) _sweepRemoves[id] = r = new List<int>();
                        r.Add(pid);
                        Note(id, pid, true);
                    }
                    if (changed) st.Loose = new HashSet<int>(_loose.Keys);
                }
                if (_sweepChunk >= _chunkList.Count) { _sweepManager++; _sweepChunk = 0; }
            }
            _sweepMs += sw.Elapsed.TotalMilliseconds;
            if (_sweepManager < managers.Count) return;
            _sweepManager = -1;
            var adds = _sweepAdds;
            var removes = _sweepRemoves;
            _sweepAdds = null; _sweepRemoves = null;

            // Which chunks exist now (a fresh, cheap listing).
            _alive.Clear();
            foreach (var (id, m) in managers)
            {
                if (m == null || m.WasCollected) continue;
                ChunkRaw.Chunks(m, _chunkList);
                foreach (var (coord, _) in _chunkList) _alive.Add((id, coord));
            }

            // Forget chunks that went away.
            if (_seen.Count > _alive.Count)
            {
                var gone = new List<(string, Vector2Int)>();
                foreach (var k in _seen.Keys) if (!_alive.Contains(k)) gone.Add(k);
                foreach (var k in gone) _seen.Remove(k);
            }
            LastPollMs = _sweepMs;
            Chunks = _alive.Count;
            if (adds == null && removes == null) return;

            var changedManagers = new HashSet<string>();
            if (adds != null) changedManagers.UnionWith(adds.Keys);
            if (removes != null) changedManagers.UnionWith(removes.Keys);
            foreach (var mgr in changedManagers)
            {
                List<(int, int, Vector3, Quaternion, float)> a = null;
                List<int> r = null;
                adds?.TryGetValue(mgr, out a);
                removes?.TryGetValue(mgr, out r);
                Send(s, mgr, a ?? new List<(int, int, Vector3, Quaternion, float)>(), r ?? new List<int>(), null);
            }
            PruneRecent();
        }

        // ---- remote ----

        public static void Receive(BinaryReader r)
        {
            string mgr = r.ReadString();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int pid = r.ReadInt32(), field = r.ReadInt32();
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                _adds.Add((mgr, pid, field, pos, rot, r.ReadSingle()));
            }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) _removes.Add((mgr, r.ReadInt32()));
        }

        public static void ApplyIncoming()
        {
            if (_adds.Count == 0 && _removes.Count == 0) return;
            // The planted carrot must be gone first (normally CarrotSync already did that).
            foreach (var a in _adds) CarrotSync.Enqueue(a.mgr, a.pid, a.field);
            CarrotSync.ApplyIncoming();

            try
            {
                foreach (var (mgr, pid, field, pos, rot, scale) in _adds)
                {
                    var m = CarrotSync.Find(mgr);
                    if (m == null) continue;
                    try
                    {
                        // Upsert: if we have this carrot lying somewhere already, it moves to the sender's position.
                        RemoveLoose(m, mgr, pid);
                        // Not instanced: a physics carrot that drops and settles like any dug-up one (instanced adds at
                        // runtime land in a chunk but aren't drawn until it rebuilds).
                        var save = new DugUpCarrotSave(pid, field, pos, rot, scale, false);
                        _expected[(mgr, pid)] = Time.unscaledTime;
                        m.RestoreLooseCarrot(save, pid);
                        Note(mgr, pid, false);
                        Applied++;
                    }
                    catch (Exception e) { Plugin.Log.LogError($"Loose add {pid}: {e.Message}"); }
                }
                foreach (var (mgr, pid) in _removes)
                {
                    var m = CarrotSync.Find(mgr);
                    if (m == null) continue;
                    try { _expected.Remove((mgr, pid)); RemoveLoose(m, mgr, pid); Note(mgr, pid, true); Applied++; }
                    catch (Exception e) { Plugin.Log.LogError($"Loose remove {pid}: {e.Message}"); }
                }
            }
            finally
            {
                // Never keep a batch around to fail again next frame.
                _adds.Clear();
                _removes.Clear();
            }
        }

        private static void RemoveLoose(CarrotManagerBurst m, string mgr, int pid)
        {
            m.ForgetDugUpCarrot(pid);
            if (!m._collectedCarrots.Contains(pid)) return;     // still planted here: not a loose carrot
            // The sweep knows which chunk holds each loose carrot; only scan everything when it doesn't.
            ChunkRaw.Chunks(m, _chunkList);
            foreach (var (key, st) in _seen)
            {
                if (key.Item1 != mgr || !st.Loose.Contains(pid)) continue;
                foreach (var (coord, chunk) in _chunkList)
                    if (coord == key.Item2 && TryRemove(chunk, pid)) { st.Loose.Remove(pid); return; }
                break;
            }
            foreach (var (coord, chunk) in _chunkList)
            {
                if (!TryRemove(chunk, pid)) continue;
                if (_seen.TryGetValue((mgr, coord), out var st)) st.Loose.Remove(pid);
                return;
            }
        }

        private static unsafe void ReadPids(IntPtr chunk)
        {
            _pidSet.Clear();
            int* p = ChunkRaw.PersistentIds(chunk, out int n);
            for (int i = 0; i < n; i++) _pidSet.Add(p[i]);
        }

        private static bool TryRemove(IntPtr chunkPtr, int pid)
        {
            int index = ChunkRaw.IndexOfPid(chunkPtr, pid);
            if (index < 0) return false;
            var chunk = new CarrotManagerBurst.Chunk(chunkPtr);
            chunk.RemoveAt(index);
            chunk.RenderCacheDirty = true;
            return true;
        }

    }
}
