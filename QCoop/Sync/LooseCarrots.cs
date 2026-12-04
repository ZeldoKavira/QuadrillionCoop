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
    // the chunk's _settledSlots (the robots' "loose work" index). Twice a second we read that set for every loaded
    // chunk and compare with last time (same chunk object only, so streaming in/out isn't mistaken for anything):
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
        private static Queue<CarrotManagerBurst> _sweepManagers;
        private static readonly Queue<(string, Vector2Int, CarrotManagerBurst.Chunk, CarrotManagerBurst)> _sweepChunks = new Queue<(string, Vector2Int, CarrotManagerBurst.Chunk, CarrotManagerBurst)>();
        private static readonly HashSet<(string, Vector2Int)> _alive = new HashSet<(string, Vector2Int)>();
        private static readonly Dictionary<string, List<(int, int, Vector3, Quaternion, float)>> _sweepAdds = new Dictionary<string, List<(int, int, Vector3, Quaternion, float)>>();
        private static readonly Dictionary<string, List<int>> _sweepRemoves = new Dictionary<string, List<int>>();
        private static double _sweepMs;
        private static readonly HashSet<int> _expected = new HashSet<int>();     // remote carrots still settling here
        private static bool _replanting;
        private static bool _replantPending;
        public static int Sent, Applied, Chunks;
        public static double LastPollMs;

        public static void Reset()
        {
            _seen.Clear();
            _sweepManagers = null;
            _sweepChunks.Clear();
            _adds.Clear();
            _removes.Clear();
            _replantPending = false;
            _expected.Clear();
        }

        // ---- replant lever ----

        [HarmonyPostfix, HarmonyPatch(typeof(WorldService), nameof(WorldService.ReplantLostCarrots))]
        private static void ReplantPostfix()
        {
            if (_replanting || !Coop.Syncing) return;
            _replantPending = true;
        }

        public static void ReceiveReplant()
        {
            _replanting = true;
            try { Plugin.Log.LogInfo($"Remote replant: {Game.World.ReplantLostCarrots()} carrots"); }
            catch (Exception e) { Plugin.Log.LogError($"Replant: {e}"); }
            finally { _replanting = false; }
            _seen.Clear();      // the replant moved everything around; take a fresh baseline
        }

        // ---- polling ----

        public static void Tick(Net.Session s)
        {
            if (_replantPending)
            {
                _replantPending = false;
                s.SendGame(w => w.Write((byte)GameKind.Replant));
                _seen.Clear();
            }
            // The sweep over every loaded chunk (often 1500+) is spread over frames, ~0.5 ms per frame.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (_sweepManagers == null)
            {
                if (Time.unscaledTime < _nextPoll) return;
                _nextPoll = Time.unscaledTime + 0.5f;
                _sweepManagers = new Queue<CarrotManagerBurst>(UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None));
                _sweepChunks.Clear();
                _alive.Clear();
                _sweepAdds.Clear(); _sweepRemoves.Clear();
                _sweepMs = 0;
            }
            while (sw.Elapsed.TotalMilliseconds < 0.5)
            {
                if (_sweepChunks.Count == 0)
                {
                    if (_sweepManagers.Count == 0) break;
                    var m = _sweepManagers.Dequeue();
                    if (m == null) continue;
                    var mid = m.Terrain != null ? WorldSaveId.For(m.Terrain) : null;
                    if (mid == null || m._chunks == null) continue;
                    foreach (var kv in m._chunks) if (kv.Value != null) _sweepChunks.Enqueue((mid, kv.Key, kv.Value, m));
                    continue;
                }
                var (id, coord, chunk, owner) = _sweepChunks.Dequeue();
                // Queued in an earlier frame: it may have streamed out since, and its lists are freed then.
                if (owner == null || !owner._chunks.TryGetValue(coord, out var live) || live == null || live.Pointer != chunk.Pointer) continue;
                var key = (id, coord);
                _alive.Add(key);
                // Most chunks have no loose carrots: skip them without copying their carrot lists.
                var slots = chunk._settledSlots;
                int settled = slots == null ? 0 : slots.Count;
                if (settled == 0 && _seen.TryGetValue(key, out var quiet) && quiet.Ptr == chunk.Pointer && quiet.Loose.Count == 0) continue;
                var loose = ReadLoose(chunk, out var pids);
                if (!_seen.TryGetValue(key, out var st) || st.Ptr != chunk.Pointer)
                {
                    _seen[key] = new ChunkState { Ptr = chunk.Pointer, Loose = new HashSet<int>(loose.Keys) };
                    continue;
                }
                foreach (var (pid, index) in loose)
                {
                    if (st.Loose.Contains(pid)) continue;
                    if (_expected.Remove(pid)) continue;    // a remote carrot settling here: the sender knows
                    if (!_sweepAdds.TryGetValue(id, out var a)) _sweepAdds[id] = a = new List<(int, int, Vector3, Quaternion, float)>();
                    a.Add(Pose(chunk, index, pid));
                }
                foreach (var pid in st.Loose)
                {
                    if (loose.ContainsKey(pid)) continue;
                    // Gone from the settled set: picked up - unless it's still in the chunk (re-planted) or now flying.
                    if (Array.IndexOf(pids, pid) >= 0) continue;
                    if (!_sweepRemoves.TryGetValue(id, out var r)) _sweepRemoves[id] = r = new List<int>();
                    r.Add(pid);
                }
                st.Loose = new HashSet<int>(loose.Keys);
            }
            _sweepMs += sw.Elapsed.TotalMilliseconds;
            if (_sweepChunks.Count > 0 || _sweepManagers.Count > 0) return;
            _sweepManagers = null;

            // Sweep done. Forget chunks that streamed out.
            var gone = new List<(string, Vector2Int)>();
            foreach (var k in _seen.Keys) if (!_alive.Contains(k)) gone.Add(k);
            foreach (var k in gone) _seen.Remove(k);
            LastPollMs = _sweepMs;
            Chunks = _alive.Count;
            var adds = _sweepAdds;
            var removes = _sweepRemoves;

            var managers = new HashSet<string>(adds.Keys);
            managers.UnionWith(removes.Keys);
            foreach (var mgr in managers)
            {
                adds.TryGetValue(mgr, out var a);
                removes.TryGetValue(mgr, out var r);
                a ??= new List<(int, int, Vector3, Quaternion, float)>();
                r ??= new List<int>();
                s.SendGame(w =>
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
                });
                Sent += a.Count + r.Count;
            }
        }

        // pid -> chunk index for the chunk's settled (loose) carrots; also returns all pids in the chunk.
        private static Dictionary<int, int> ReadLoose(CarrotManagerBurst.Chunk chunk, out int[] pids)
        {
            var result = new Dictionary<int, int>();
            pids = CarrotSync.ReadIntList(chunk, "PersistentId");
            var slots = chunk._settledSlots;
            if (slots == null) return result;
            foreach (var kv in slots)
                if (kv.Key >= 0 && kv.Key < pids.Length) result[pids[kv.Key]] = kv.Key;
            return result;
        }

        internal static unsafe (int, int, Vector3, Quaternion, float) Pose(CarrotManagerBurst.Chunk chunk, int index, int pid)
        {
            var fields = CarrotSync.ReadIntList(chunk, "FieldId");
            var m = Element<Matrix4x4>(chunk, "Matrices", index);
            var rot = Element<Quaternion>(chunk, "Rotation", index);
            var scale = Element<float>(chunk, "Scale", index);
            return (pid, index < fields.Length ? fields[index] : -1, new Vector3(m.m03, m.m13, m.m23), rot, scale);
        }

        private static unsafe T Element<T>(CarrotManagerBurst.Chunk chunk, string fieldName, int index) where T : unmanaged
        {
            var field = IL2CPP.GetIl2CppField(Il2CppClassPointerStore<CarrotManagerBurst.Chunk>.NativeClassPtr, fieldName);
            var list = *(IntPtr*)((byte*)chunk.Pointer + (int)IL2CPP.il2cpp_field_get_offset(field));
            if (list == IntPtr.Zero) return default;
            T* ptr = *(T**)list;
            int len = *(int*)((byte*)list + 8);
            return ptr != null && index < len ? ptr[index] : default;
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
            var managers = new Dictionary<string, CarrotManagerBurst>();
            foreach (var m in UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None))
                if (m.Terrain != null) managers[WorldSaveId.For(m.Terrain)] = m;

            // The planted carrot must be gone first (normally CarrotSync already did that).
            foreach (var a in _adds) CarrotSync.Enqueue(a.mgr, a.pid, a.field);
            CarrotSync.ApplyIncoming();

            try
            {
                foreach (var (mgr, pid, field, pos, rot, scale) in _adds)
                {
                    if (!managers.TryGetValue(mgr, out var m)) continue;
                    try
                    {
                        // Upsert: if we have this carrot lying somewhere already, it moves to the sender's position.
                        RemoveLoose(m, mgr, pid);
                        // Not instanced: a physics carrot that drops and settles like any dug-up one (instanced adds at
                        // runtime land in a chunk but aren't drawn until it rebuilds).
                        var save = new DugUpCarrotSave(pid, field, pos, rot, scale, false);
                        _expected.Add(pid);
                        m.RestoreLooseCarrot(save, pid);
                        Applied++;
                    }
                    catch (Exception e) { Plugin.Log.LogError($"Loose add {pid}: {e.Message}"); }
                }
                foreach (var (mgr, pid) in _removes)
                {
                    if (!managers.TryGetValue(mgr, out var m)) continue;
                    try { RemoveLoose(m, mgr, pid); Applied++; }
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
            foreach (var (key, st) in _seen)
            {
                if (key.Item1 != mgr || !st.Loose.Contains(pid)) continue;
                if (m._chunks.TryGetValue(key.Item2, out var known) && known != null && TryRemove(known, pid))
                {
                    st.Loose.Remove(pid);
                    return;
                }
                break;
            }
            foreach (var kv in m._chunks)
            {
                if (kv.Value == null || !TryRemove(kv.Value, pid)) continue;
                if (_seen.TryGetValue((mgr, kv.Key), out var st)) st.Loose.Remove(pid);
                return;
            }
        }

        private static bool TryRemove(CarrotManagerBurst.Chunk chunk, int pid)
        {
            int index = Array.IndexOf(CarrotSync.ReadIntList(chunk, "PersistentId"), pid);
            if (index < 0) return false;
            chunk.RemoveAt(index);
            chunk.RenderCacheDirty = true;
            return true;
        }

    }
}
