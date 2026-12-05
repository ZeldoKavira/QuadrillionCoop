using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // Reading the game's carrot chunks straight from memory.
    //
    // Going through the generated wrappers (foreach over CarrotManagerBurst._chunks, chunk._settledSlots, ...) creates a
    // wrapper object per entry and crosses into IL2CPP for every step: a sweep over ~1500 chunks cost up to 65 ms in one
    // frame and kept the garbage collectors busy. Here an IL2CPP Dictionary is read through its entries array (layout
    // looked up by field name once per dictionary class), and a chunk's lists through their native pointers. Every chunk
    // pointer is checked to really be a Chunk before use.
    internal static unsafe class ChunkRaw
    {
        internal sealed class DictLayout { public int Entries, Count, EntrySize, Hash = -1, Next = -1, Key, Value; }

        private static readonly Dictionary<IntPtr, DictLayout> _layouts = new Dictionary<IntPtr, DictLayout>();
        private static IntPtr _chunkClass;
        private static int _pidOffset, _settledOffset, _fieldIdOffset, _matricesOffset, _rotationOffset, _scaleOffset;

        public static IntPtr ChunkClass { get { Init(); return _chunkClass; } }

        private static void Init()
        {
            if (_chunkClass != IntPtr.Zero) return;
            var cls = Il2CppClassPointerStore<CarrotManagerBurst.Chunk>.NativeClassPtr;
            int Off(string name) => (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(cls, name));
            _pidOffset = Off("PersistentId");
            _settledOffset = Off("_settledSlots");
            _fieldIdOffset = Off("FieldId");
            _matricesOffset = Off("Matrices");
            _rotationOffset = Off("Rotation");
            _scaleOffset = Off("Scale");
            _chunkClass = cls;
        }

        private static IntPtr Field(IntPtr klass, string a, string b)
        {
            var f = IL2CPP.il2cpp_class_get_field_from_name(klass, a);
            return f != IntPtr.Zero ? f : IL2CPP.il2cpp_class_get_field_from_name(klass, b);
        }

        public static DictLayout LayoutOf(IntPtr dict)
        {
            var klass = IL2CPP.il2cpp_object_get_class(dict);
            if (_layouts.TryGetValue(klass, out var l)) return l;
            _layouts[klass] = null;     // unknown layout: don't look again
            var entries = Field(klass, "_entries", "entries");
            var count = Field(klass, "_count", "count");
            if (entries == IntPtr.Zero || count == IntPtr.Zero) { Plugin.Log.LogWarning("Unknown dictionary layout"); return null; }
            var arrayClass = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(entries));
            var entry = IL2CPP.il2cpp_class_get_element_class(arrayClass);
            uint align = 0;
            l = new DictLayout
            {
                Entries = (int)IL2CPP.il2cpp_field_get_offset(entries),
                Count = (int)IL2CPP.il2cpp_field_get_offset(count),
                EntrySize = IL2CPP.il2cpp_class_value_size(entry, ref align),
            };
            var hash = IL2CPP.il2cpp_class_get_field_from_name(entry, "hashCode");
            var next = IL2CPP.il2cpp_class_get_field_from_name(entry, "next");
            var key = IL2CPP.il2cpp_class_get_field_from_name(entry, "key");
            var value = IL2CPP.il2cpp_class_get_field_from_name(entry, "value");
            if (key == IntPtr.Zero || value == IntPtr.Zero || (hash == IntPtr.Zero && next == IntPtr.Zero) || l.EntrySize <= 0)
            {
                Plugin.Log.LogWarning("Unknown dictionary entry layout");
                return null;
            }
            // Value-type field offsets count the (absent) object header; the first field must land at 0.
            int first = (int)IL2CPP.il2cpp_field_get_offset(hash != IntPtr.Zero ? hash : next);
            int header = first >= 16 ? 16 : 0;
            if (hash != IntPtr.Zero) l.Hash = (int)IL2CPP.il2cpp_field_get_offset(hash) - header;
            else l.Next = (int)IL2CPP.il2cpp_field_get_offset(next) - header;
            l.Key = (int)IL2CPP.il2cpp_field_get_offset(key) - header;
            l.Value = (int)IL2CPP.il2cpp_field_get_offset(value) - header;
            if (l.Key < 0 || l.Value < 0 || l.Key >= l.EntrySize || l.Value >= l.EntrySize)
            {
                Plugin.Log.LogWarning($"Odd dictionary entry layout (size {l.EntrySize}, key {l.Key}, value {l.Value})");
                return null;
            }
            Plugin.Log.LogInfo($"Dictionary layout: entries {l.Entries:X} count {l.Count:X}, entry {l.EntrySize} bytes (hash {l.Hash}, key {l.Key}, value {l.Value})");
            _layouts[klass] = l;
            return l;
        }

        // First entry of an IL2CPP Dictionary and how many to walk (skip unused ones with Used).
        public static byte* Entries(IntPtr dict, out int count, out DictLayout l)
        {
            count = 0;
            l = null;
            if (dict == IntPtr.Zero) return null;
            l = LayoutOf(dict);
            if (l == null) return null;
            var arr = *(IntPtr*)((byte*)dict + l.Entries);
            if (arr == IntPtr.Zero) return null;
            count = *(int*)((byte*)dict + l.Count);
            long max = *(long*)((byte*)arr + 0x18);       // Il2CppArray: klass, monitor, bounds, max_length, data
            if (count < 0) count = 0;
            if (count > max) count = (int)max;
            return (byte*)arr + 0x20;
        }

        public static bool Used(DictLayout l, byte* e) => l.Hash >= 0 ? *(int*)(e + l.Hash) >= 0 : *(int*)(e + l.Next) >= -1;

        // Every chunk of a manager: (coordinate, chunk pointer).
        public static void Chunks(CarrotManagerBurst m, List<(Vector2Int coord, IntPtr chunk)> into)
        {
            into.Clear();
            Init();
            var dict = m._chunks;
            if (dict == null) return;
            byte* e = Entries(dict.Pointer, out int n, out var l);
            if (e == null) return;
            for (int i = 0; i < n; i++, e += l.EntrySize)
            {
                if (!Used(l, e)) continue;
                var chunk = *(IntPtr*)(e + l.Value);
                if (chunk == IntPtr.Zero || *(IntPtr*)chunk != _chunkClass) continue;
                into.Add((*(Vector2Int*)(e + l.Key), chunk));
            }
        }

        // ---- the manager's collected (pulled) carrots: CarrotBitSet { Dictionary<int, ulong[64]> _chunks } ----
        // bit = key * 4096 + word * 64 + bit-in-word.

        private static int _bitChunksOffset = -1;

        public static void BitBlocks(CarrotManagerBurst m, Dictionary<int, IntPtr> into)
        {
            into.Clear();
            var bs = m._collectedCarrots;
            if (bs == null) return;
            if (_bitChunksOffset < 0)
                _bitChunksOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(Il2CppClassPointerStore<CarrotBitSet>.NativeClassPtr, "_chunks"));
            var dict = *(IntPtr*)((byte*)bs.Pointer + _bitChunksOffset);
            byte* e = Entries(dict, out int n, out var l);
            if (e == null) return;
            for (int i = 0; i < n; i++, e += l.EntrySize)
            {
                if (!Used(l, e)) continue;
                var arr = *(IntPtr*)(e + l.Value);
                if (arr == IntPtr.Zero || *(long*)((byte*)arr + 0x18) < 64) continue;
                into[*(int*)(e + l.Key)] = (IntPtr)((byte*)arr + 0x20);
            }
        }

        // Where the wanted carrots sit in the chunks: (chunk, index, pid, fieldId).
        public static void FindCarrots(CarrotManagerBurst m, HashSet<int> wanted, List<(IntPtr chunk, int index, int pid, int field)> into)
        {
            into.Clear();
            if (wanted.Count == 0) return;
            var chunks = new List<(Vector2Int, IntPtr)>();
            Chunks(m, chunks);
            foreach (var (_, chunk) in chunks)
            {
                int* pids = PersistentIds(chunk, out int n);
                if (pids == null) continue;
                int* fields = List<int>(chunk, _fieldIdOffset, out int nf);
                for (int i = 0; i < n; i++)
                    if (wanted.Contains(pids[i])) into.Add((chunk, i, pids[i], fields != null && i < nf ? fields[i] : -1));
            }
        }

        // ---- explosions: keep only planted carrots in CarrotManagerBurst._carrotInteractionQueue ----
        // List<CarrotInteraction> { _items, _size }; CarrotInteraction { CarrotId InstanceCarrot { Chunk Chunk; int Index; },
        // DynamicCarrot DynamicCarrot (flying/rolling carrot), ... }. Loose carrots on the ground are chunk carrots in a
        // LooseOnly chunk or in the chunk's settled slots.

        private sealed class QueueLayout { public int Items, Size, ElemSize, Chunk, Index, Dynamic; }
        private static QueueLayout _queue;
        private static int _looseOnlyOffset = -1;

        private static QueueLayout QueueLayoutOf(IntPtr list)
        {
            if (_queue != null) return _queue;
            var klass = IL2CPP.il2cpp_object_get_class(list);
            var items = IL2CPP.il2cpp_class_get_field_from_name(klass, "_items");
            var size = IL2CPP.il2cpp_class_get_field_from_name(klass, "_size");
            var elem = IL2CPP.il2cpp_class_get_element_class(IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(items)));
            var inst = IL2CPP.il2cpp_class_get_field_from_name(elem, "InstanceCarrot");
            var dyn = IL2CPP.il2cpp_class_get_field_from_name(elem, "DynamicCarrot");
            var idClass = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(inst));
            var chunk = IL2CPP.il2cpp_class_get_field_from_name(idClass, "Chunk");
            var index = IL2CPP.il2cpp_class_get_field_from_name(idClass, "Index");
            uint align = 0;
            int instOff = (int)IL2CPP.il2cpp_field_get_offset(inst) - 16;
            _queue = new QueueLayout
            {
                Items = (int)IL2CPP.il2cpp_field_get_offset(items),
                Size = (int)IL2CPP.il2cpp_field_get_offset(size),
                ElemSize = IL2CPP.il2cpp_class_value_size(elem, ref align),
                Chunk = instOff + (int)IL2CPP.il2cpp_field_get_offset(chunk) - 16,
                Index = instOff + (int)IL2CPP.il2cpp_field_get_offset(index) - 16,
                Dynamic = (int)IL2CPP.il2cpp_field_get_offset(dyn) - 16,
            };
            Plugin.Log.LogInfo($"Interaction queue layout: element {_queue.ElemSize} bytes (chunk {_queue.Chunk}, index {_queue.Index}, dynamic {_queue.Dynamic})");
            return _queue;
        }

        private static bool IsSettledIndex(IntPtr chunk, int index)
        {
            Init();
            if (_looseOnlyOffset < 0) _looseOnlyOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(_chunkClass, "LooseOnly"));
            if (*((byte*)chunk + _looseOnlyOffset) != 0) return true;
            var dict = *(IntPtr*)((byte*)chunk + _settledOffset);
            byte* e = Entries(dict, out int n, out var l);
            if (e == null) return false;
            for (int i = 0; i < n; i++, e += l.EntrySize)
                if (Used(l, e) && *(int*)(e + l.Key) == index) return true;
            return false;
        }

        // Returns how many targets were dropped.
        public static int KeepOnlyPlanted(CarrotManagerBurst m)
        {
            var q = m._carrotInteractionQueue;
            if (q == null) return 0;
            var l = QueueLayoutOf(q.Pointer);
            if (l.ElemSize <= 0) return 0;
            var arr = *(IntPtr*)((byte*)q.Pointer + l.Items);
            if (arr == IntPtr.Zero) return 0;
            int size = *(int*)((byte*)q.Pointer + l.Size);
            long max = *(long*)((byte*)arr + 0x18);
            if (size <= 0 || size > max) return 0;
            byte* data = (byte*)arr + 0x20;
            int kept = 0;
            for (int i = 0; i < size; i++)
            {
                byte* e = data + (long)i * l.ElemSize;
                if (*(IntPtr*)(e + l.Dynamic) != IntPtr.Zero) continue;          // flying / rolling
                var chunk = *(IntPtr*)(e + l.Chunk);
                if (chunk == IntPtr.Zero || *(IntPtr*)chunk != ChunkClass) continue;
                if (IsSettledIndex(chunk, *(int*)(e + l.Index))) continue;     // lying on the ground
                if (kept != i) Buffer.MemoryCopy(e, data + (long)kept * l.ElemSize, l.ElemSize, l.ElemSize);
                kept++;
            }
            // The array is an IL2CPP object array of structs holding a managed reference (DynamicCarrot): clear the
            // tail so nothing stale stays referenced.
            for (int i = kept; i < size; i++) new Span<byte>(data + (long)i * l.ElemSize, l.ElemSize).Clear();
            *(int*)((byte*)q.Pointer + l.Size) = kept;
            return size - kept;
        }

        // Carrots lying in this manager's chunks per field id: planted ones and loose (settled) ones.
        public static void CountByField(CarrotManagerBurst m, int[] planted, int[] loose)
        {
            Init();
            if (_looseOnlyOffset < 0) _looseOnlyOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(_chunkClass, "LooseOnly"));
            var chunks = new List<(Vector2Int, IntPtr)>();
            Chunks(m, chunks);
            var settled = new Dictionary<int, int>();
            var slots = new HashSet<int>();
            foreach (var (_, chunk) in chunks)
            {
                int* fields = List<int>(chunk, _fieldIdOffset, out int n);
                if (fields == null) continue;
                slots.Clear();
                if (Settled(chunk, settled)) foreach (var idx in settled.Values) slots.Add(idx);
                bool looseOnly = *((byte*)chunk + _looseOnlyOffset) != 0;
                for (int i = 0; i < n; i++)
                {
                    int f = fields[i];
                    if (f < 0 || f >= planted.Length) continue;
                    if (looseOnly || slots.Contains(i)) loose[f]++; else planted[f]++;
                }
            }
        }

        // A chunk's NativeList<T> field: pointer to UnsafeList<T> { T* Ptr; int m_length; ... }.
        private static T* List<T>(IntPtr chunk, int offset, out int length) where T : unmanaged
        {
            length = 0;
            var list = *(IntPtr*)((byte*)chunk + offset);
            if (list == IntPtr.Zero) return null;
            length = *(int*)((byte*)list + 8);
            if (length < 0 || length > 10_000_000) { length = 0; return null; }
            return *(T**)list;
        }

        public static int* PersistentIds(IntPtr chunk, out int length) { Init(); return List<int>(chunk, _pidOffset, out length); }

        public static int IndexOfPid(IntPtr chunk, int pid)
        {
            int* p = PersistentIds(chunk, out int n);
            if (p == null) return -1;
            for (int i = 0; i < n; i++) if (p[i] == pid) return i;
            return -1;
        }

        // The chunk's settled (loose) carrot slots: fills pid -> index. Returns false when there are none.
        public static bool Settled(IntPtr chunk, Dictionary<int, int> into)
        {
            Init();
            into.Clear();
            var dict = *(IntPtr*)((byte*)chunk + _settledOffset);
            byte* e = Entries(dict, out int n, out var l);
            if (e == null || n == 0) return false;
            int* pids = PersistentIds(chunk, out int len);
            if (pids == null) return false;
            for (int i = 0; i < n; i++, e += l.EntrySize)
            {
                if (!Used(l, e)) continue;
                int slot = *(int*)(e + l.Key);
                if (slot >= 0 && slot < len) into[pids[slot]] = slot;
            }
            return into.Count > 0;
        }

        public static (int pid, int field, Vector3 pos, Quaternion rot, float scale) Pose(IntPtr chunk, int index, int pid)
        {
            Init();
            int* fields = List<int>(chunk, _fieldIdOffset, out int nf);
            Matrix4x4* m = List<Matrix4x4>(chunk, _matricesOffset, out int nm);
            Quaternion* r = List<Quaternion>(chunk, _rotationOffset, out int nr);
            float* s = List<float>(chunk, _scaleOffset, out int ns);
            var mat = m != null && index < nm ? m[index] : default;
            return (pid, fields != null && index < nf ? fields[index] : -1, new Vector3(mat.m03, mat.m13, mat.m23),
                    r != null && index < nr ? r[index] : Quaternion.identity, s != null && index < ns ? s[index] : 1f);
        }
    }
}
