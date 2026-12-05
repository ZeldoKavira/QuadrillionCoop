using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // Shared fields: a carrot pulled out of the ground on one machine disappears from the ground on the others.
    //
    // Every planted carrot that leaves the ground goes through CarrotManagerBurst.SaveDugUpCarrot(persistentId, fieldId):
    // it adds the id to the manager's collected bitset (what the save stores and what chunk streaming skips) and
    // counts the field's Pulled. We postfix it to collect our removals and send them in batches. For remote removals
    // we call the same method (bitset + field count, so unloaded chunks stream in without the carrot), then remove the
    // carrot from its chunk if that chunk is loaded. Managers are identified like the save does: WorldSaveId.For(terrain).
    [HarmonyPatch]
    internal static class CarrotSync
    {
        private static bool _applying;
        private static readonly Dictionary<string, List<(int pid, int field)>> _outgoing = new Dictionary<string, List<(int, int)>>();
        private static readonly Dictionary<string, Dictionary<int, int>> _incoming = new Dictionary<string, Dictionary<int, int>>();
        private static readonly Dictionary<IntPtr, string> _idByManager = new Dictionary<IntPtr, string>();
        private static readonly Dictionary<string, CarrotManagerBurst> _managerById = new Dictionary<string, CarrotManagerBurst>();
        private static float _nextFlush;

        public static int Sent, Received, RemovedFromChunks;

        public static void Reset()
        {
            _outgoing.Clear();
            _incoming.Clear();
            _idByManager.Clear();
            _managerById.Clear();
            _managers.Clear();
            _managersAt = -100f;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(CarrotManagerBurst), nameof(CarrotManagerBurst.SaveDugUpCarrot))]
        private static void SaveDugUpCarrotPostfix(CarrotManagerBurst __instance, int persistentId, int fieldId)
        {
            if (_applying || !Coop.Syncing) return;
            try
            {
                var id = IdOf(__instance);
                if (id == null) return;
                if (!_outgoing.TryGetValue(id, out var list)) _outgoing[id] = list = new List<(int, int)>();
                list.Add((persistentId, fieldId));
            }
            catch (Exception e) { Plugin.Log.LogError($"CarrotSync postfix: {e}"); }
        }

        private static string IdOf(CarrotManagerBurst m)
        {
            if (_idByManager.TryGetValue(m.Pointer, out var id)) return id;
            var terrain = m.Terrain;
            id = terrain != null ? WorldSaveId.For(terrain) : null;
            if (id != null) { _idByManager[m.Pointer] = id; _managerById[id] = m; }
            return id;
        }

        internal static CarrotManagerBurst Find(string id)
        {
            if (_managerById.TryGetValue(id, out var m) && m != null && !m.WasCollected) return m;
            foreach (var (mid, mgr) in Managers()) if (mid == id) return mgr;
            return null;
        }

        // The world's carrot managers with their ids, looked up again every 10 s (FindObjectsByType isn't cheap).
        private static readonly List<(string id, CarrotManagerBurst m)> _managers = new List<(string, CarrotManagerBurst)>();
        private static float _managersAt = -100f;

        internal static List<(string id, CarrotManagerBurst m)> Managers()
        {
            bool stale = Time.unscaledTime - _managersAt > 10f;
            if (!stale) foreach (var (_, m) in _managers) if (m == null || m.WasCollected) { stale = true; break; }
            if (!stale) return _managers;
            _managersAt = Time.unscaledTime;
            _managers.Clear();
            foreach (var mgr in UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None))
            {
                var id = IdOf(mgr);
                if (id != null) _managers.Add((id, mgr));
            }
            return _managers;
        }

        // ---- network ----

        public static void Flush(Net.Session s, bool force = false)
        {
            if ((!force && Time.unscaledTime < _nextFlush) || _outgoing.Count == 0) return;
            _nextFlush = Time.unscaledTime + 0.1f;
            foreach (var (id, list) in _outgoing)
            {
                if (list.Count == 0) continue;
                // ~8 bytes per carrot; split very large harvests to keep frames small.
                for (int start = 0; start < list.Count; start += 20000)
                {
                    int n = Math.Min(20000, list.Count - start);
                    int from = start;
                    s.SendGame(w =>
                    {
                        w.Write((byte)GameKind.Carrots);
                        w.Write(id);
                        w.Write(n);
                        for (int i = from; i < from + n; i++) { w.Write(list[i].pid); w.Write(list[i].field); }
                    });
                }
                Sent += list.Count;
                list.Clear();
            }
        }

        public static void Enqueue(string managerId, int pid, int fieldId)
        {
            if (!_incoming.TryGetValue(managerId, out var set)) _incoming[managerId] = set = new Dictionary<int, int>();
            set[pid] = fieldId;
        }

        public static void Receive(BinaryReader r)
        {
            string id = r.ReadString();
            int n = r.ReadInt32();
            if (!_incoming.TryGetValue(id, out var set)) _incoming[id] = set = new Dictionary<int, int>();
            for (int i = 0; i < n; i++) set[r.ReadInt32()] = r.ReadInt32();
            Received += n;
        }

        // ---- applying remote removals (main thread, world loaded) ----

        public static void ApplyIncoming()
        {
            if (_incoming.Count == 0) return;
            foreach (var (id, pending) in _incoming)
            {
                if (pending.Count == 0) continue;
                var m = Find(id);
                if (m == null) { Plugin.Log.LogWarning($"No carrot manager '{id}' for {pending.Count} remote carrots"); pending.Clear(); continue; }
                _applying = true;
                try
                {
                    var collected = m._collectedCarrots;
                    var fresh = new Dictionary<int, int>();
                    foreach (var (pid, field) in pending)
                    {
                        if (collected != null && collected.Contains(pid)) continue;
                        m.SaveDugUpCarrot(pid, field);
                        fresh[pid] = field;
                    }
                    if (fresh.Count > 0) RemoveFromLoadedChunks(m, fresh);
                }
                catch (Exception e) { Plugin.Log.LogError($"Applying remote carrots: {e}"); }
                finally { _applying = false; }
                pending.Clear();
            }
        }

        // Reconcile: these carrots are pulled on the other machine. Pull any still planted here the normal way
        // (SaveDugUpCarrot + out of the chunk); for ones not planted here just mark them collected so the sets agree.
        internal static int ApplyPulledFix(CarrotManagerBurst m, List<int> pids)
        {
            var collected = m._collectedCarrots;
            if (collected == null) return 0;
            var wanted = new HashSet<int>();
            foreach (var pid in pids) if (pid >= 0 && !collected.Contains(pid)) wanted.Add(pid);
            if (wanted.Count == 0) return 0;
            int fixedCount = wanted.Count;
            var found = new List<(IntPtr chunk, int index, int pid, int field)>();
            ChunkRaw.FindCarrots(m, wanted, found);
            _applying = true;
            try
            {
                foreach (var f in found)
                    if (f.field >= 0 && wanted.Remove(f.pid)) m.SaveDugUpCarrot(f.pid, f.field);
                // Highest index first per chunk: RemoveAt swaps the last carrot into the hole.
                found.Sort((a, b) => a.chunk == b.chunk ? b.index.CompareTo(a.index) : a.chunk.ToInt64().CompareTo(b.chunk.ToInt64()));
                foreach (var f in found)
                    if (f.field >= 0) new CarrotManagerBurst.Chunk(f.chunk).RemoveAt(f.index);
                foreach (var pid in wanted) collected.Add(pid);
            }
            finally { _applying = false; }
            return fixedCount;
        }

        // Copy of a chunk's NativeList<int> field (PersistentId / FieldId).
        public static unsafe int[] ReadIntList(CarrotManagerBurst.Chunk chunk, string fieldName)
        {
            var field = IL2CPP.GetIl2CppField(Il2CppClassPointerStore<CarrotManagerBurst.Chunk>.NativeClassPtr, fieldName);
            int offset = (int)IL2CPP.il2cpp_field_get_offset(field);
            var list = *(IntPtr*)((byte*)chunk.Pointer + offset);
            if (list == IntPtr.Zero) return Array.Empty<int>();
            int* ptr = *(int**)list;
            int len = *(int*)((byte*)list + 8);
            var result = new int[Math.Max(0, len)];
            for (int i = 0; i < result.Length; i++) result[i] = ptr[i];
            return result;
        }

        private static readonly List<(Vector2Int, IntPtr)> _chunkScratch = new List<(Vector2Int, IntPtr)>();

        private static unsafe void RemoveFromLoadedChunks(CarrotManagerBurst m, Dictionary<int, int> pids)
        {
            ChunkRaw.Chunks(m, _chunkScratch);
            var hits = new List<int>();
            foreach (var (_, chunkPtr) in _chunkScratch)
            {
                int* ptr = ChunkRaw.PersistentIds(chunkPtr, out int len);
                if (ptr == null || len <= 0) continue;
                hits.Clear();
                for (int i = 0; i < len; i++)
                    if (pids.ContainsKey(ptr[i])) hits.Add(i);
                if (hits.Count == 0) continue;
                // RemoveAt swaps the last carrot into the hole: go from the highest index down.
                var chunk = new CarrotManagerBurst.Chunk(chunkPtr);
                for (int k = hits.Count - 1; k >= 0; k--) chunk.RemoveAt(hits[k]);
                RemovedFromChunks += hits.Count;
            }
        }
    }
}
