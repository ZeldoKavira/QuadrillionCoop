using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // Partly plucked carrots: a planted carrot loses health as it's damaged and rises out of the ground with it.
    //
    // Health lives in the chunk's Health column, and every damage path (tools, timed damage, dig-ups, vacuums) ends in
    // Chunk.UpdateMatrix(i), which turns Health / MaxHealth into the carrot's pose. We postfix it, collect the newest
    // health per carrot and send it 10 times a second with the chunk it's in. A receiver finds the carrot in that
    // chunk, lowers its health to match (never raises it: damage only goes one way, and both players may be working on
    // the same carrot) and calls UpdateMatrix itself so the carrot shows the same way. Fully pulled carrots go through
    // CarrotSync as before.
    [HarmonyPatch]
    internal static class CarrotHealthSync
    {
        private static bool _applying;
        private static readonly Dictionary<(string, int), (Vector2Int coord, float health)> _outgoing = new Dictionary<(string, int), (Vector2Int, float)>();
        private static readonly List<(string mgr, Vector2Int coord, int pid, float health)> _incoming = new List<(string, Vector2Int, int, float)>();
        private static readonly Dictionary<IntPtr, string> _idByManager = new Dictionary<IntPtr, string>();
        private static int _healthOffset = -1, _maxHealthOffset = -1, _pidOffset = -1;
        private static float _nextFlush;
        public static int Sent, Applied;

        public static void Reset()
        {
            _outgoing.Clear();
            _incoming.Clear();
            _idByManager.Clear();
        }

        private static void Offsets()
        {
            if (_healthOffset >= 0) return;
            var cls = Il2CppClassPointerStore<CarrotManagerBurst.Chunk>.NativeClassPtr;
            _healthOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(cls, "Health"));
            _maxHealthOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(cls, "MaxHealth"));
            _pidOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(cls, "PersistentId"));
        }

        // NativeList<T> field = pointer to UnsafeList<T> { T* Ptr; int m_length; ... }
        private static unsafe T* Column<T>(CarrotManagerBurst.Chunk chunk, int offset, out int length) where T : unmanaged
        {
            length = 0;
            var list = *(IntPtr*)((byte*)chunk.Pointer + offset);
            if (list == IntPtr.Zero) return null;
            length = *(int*)((byte*)list + 8);
            return *(T**)list;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(CarrotManagerBurst.Chunk), nameof(CarrotManagerBurst.Chunk.UpdateMatrix))]
        private static unsafe void UpdateMatrixPostfix(CarrotManagerBurst.Chunk __instance, int i)
        {
            if (_applying || !Coop.Syncing) return;
            long t0 = Perf.Now();
            try
            {
                Offsets();
                float* health = Column<float>(__instance, _healthOffset, out int n);
                float* max = Column<float>(__instance, _maxHealthOffset, out int nm);
                int* pid = Column<int>(__instance, _pidOffset, out int np);
                if (health == null || max == null || pid == null || i < 0 || i >= n || i >= nm || i >= np) return;
                if (health[i] >= max[i]) return;        // untouched (or regenerated) carrot: nothing to share
                var owner = __instance.Owner;
                if (owner == null) return;
                if (!_idByManager.TryGetValue(owner.Pointer, out var id))
                    _idByManager[owner.Pointer] = id = owner.Terrain != null ? WorldSaveId.For(owner.Terrain) : null;
                if (id == null) return;
                _outgoing[(id, pid[i])] = (__instance.Coordinate, health[i]);
            }
            catch (Exception e) { Plugin.Log.LogError($"Carrot health hook: {e.Message}"); }
            finally { Perf.Add("hook carrot damage", t0); Perf.AddFrame(t0); }
        }

        public static void Tick(Net.Session s)
        {
            Apply();
            if (_outgoing.Count == 0 || Time.unscaledTime < _nextFlush) return;
            _nextFlush = Time.unscaledTime + 0.1f;
            var byManager = new Dictionary<string, List<(Vector2Int, int, float)>>();
            foreach (var ((mgr, pid), (coord, health)) in _outgoing)
            {
                if (!byManager.TryGetValue(mgr, out var list)) byManager[mgr] = list = new List<(Vector2Int, int, float)>();
                list.Add((coord, pid, health));
            }
            _outgoing.Clear();
            foreach (var (mgr, list) in byManager)
            {
                s.SendGame(w =>
                {
                    w.Write((byte)GameKind.CarrotHealth);
                    w.Write(mgr);
                    w.Write(list.Count);
                    foreach (var (coord, pid, health) in list) { w.Write(coord.x); w.Write(coord.y); w.Write(pid); w.Write(health); }
                });
                Sent += list.Count;
            }
        }

        public static void Receive(BinaryReader r)
        {
            string mgr = r.ReadString();
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
                _incoming.Add((mgr, new Vector2Int(r.ReadInt32(), r.ReadInt32()), r.ReadInt32(), r.ReadSingle()));
        }

        private static unsafe void Apply()
        {
            if (_incoming.Count == 0) return;
            var managers = new Dictionary<string, CarrotManagerBurst>();
            foreach (var m in UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None))
                if (m.Terrain != null) managers[WorldSaveId.For(m.Terrain)] = m;
            Offsets();
            _applying = true;
            try
            {
                foreach (var (mgr, coord, pidWanted, value) in _incoming)
                {
                    if (!managers.TryGetValue(mgr, out var m) || m._chunks == null) continue;
                    if (!m._chunks.TryGetValue(coord, out var chunk) || chunk == null) continue;
                    float* health = Column<float>(chunk, _healthOffset, out int n);
                    int* pid = Column<int>(chunk, _pidOffset, out int np);
                    if (health == null || pid == null) continue;
                    for (int i = 0; i < Math.Min(n, np); i++)
                    {
                        if (pid[i] != pidWanted) continue;
                        if (value < health[i])
                        {
                            health[i] = value;
                            chunk.UpdateMatrix(i);
                            chunk.RenderCacheDirty = true;
                            chunk.SaveDirty = true;
                            Applied++;
                        }
                        break;
                    }
                }
            }
            catch (Exception e) { Plugin.Log.LogError($"Applying carrot health: {e.Message}"); }
            finally
            {
                _applying = false;
                _incoming.Clear();
            }
        }
    }
}
