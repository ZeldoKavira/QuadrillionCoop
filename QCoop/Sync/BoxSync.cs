using System;
using System.Collections.Generic;
using System.IO;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // Carrot boxes are physics objects the game creates and destroys freely (no save id), so we give them ids:
    //   - the host numbers its boxes; when a client becomes ready the host sends its full list and the client matches its
    //     own boxes (loaded from the same save) by position, spawning or removing the difference;
    //   - after that, a box that appears on any machine gets "<player>:<n>" and is announced; one that disappears
    //     (sold, despawned) is announced as removed;
    //   - whoever moves a box streams its pose (10/s) while it moves; receivers hold it kinematic and follow;
    //   - carrot contents are sent when they change.
    internal static class BoxSync
    {
        private enum Op : byte { List = 0, Spawn = 1, Remove = 2, Pose = 3, Contents = 4 }

        private sealed class Tracked
        {
            public string Id;
            public CarrotBox Box;
            public Vector3 LastPos;
            public Quaternion LastRot;
            public int LastCarrots;
            public float RemoteUntil;      // driven by a remote pose until then
        }

        private static readonly Dictionary<string, Tracked> _byId = new Dictionary<string, Tracked>();
        private static readonly Dictionary<IntPtr, Tracked> _byPtr = new Dictionary<IntPtr, Tracked>();
        private static readonly List<(byte, BinaryReader)> _incoming = new List<(byte, BinaryReader)>();
        private static int _counter;
        // Ids must never repeat, also across hot reloads (the counter starts over): a repeated id made a new box
        // invisible to the other side and later deleted the wrong one there.
        private static readonly string Nonce = Guid.NewGuid().ToString("N").Substring(0, 6);
        private static string NewId(Net.Session s) => $"{s.LocalId}:{Nonce}:{++_counter}";
        private static float _nextTick;
        private static bool _started;
        public static int Sent, Applied;

        public static string Debug()
        {
            var parts = new List<string>();
            foreach (var t in _byId.Values) parts.Add($"{t.Id}@{(t.Box != null ? t.Box.transform.position.ToString() : "?")}");
            return $"{LiveBoxes().Count} live, {_byId.Count} tracked: {string.Join(" ", parts)}";
        }

        public static void Reset()
        {
            _byId.Clear();
            _byPtr.Clear();
            _incoming.Clear();
            _started = false;
            _haveList = false;
        }

        private static List<CarrotBox> LiveBoxes()
        {
            var list = new List<CarrotBox>();
            var boxes = Game.World?.CarrotBoxes;
            if (boxes == null) return list;
            foreach (var b in boxes) if (b != null && b.gameObject.activeInHierarchy) list.Add(b);
            return list;
        }

        private static (int total, int[] byField) Contents(CarrotBox b)
        {
            var arr = b.CarrotsByField;
            if (arr == null) return (0, Array.Empty<int>());
            var copy = new int[arr.Length];
            int total = 0;
            for (int i = 0; i < arr.Length; i++) { copy[i] = arr[i]; total += arr[i]; }
            return (total, copy);
        }

        private static Tracked Track(CarrotBox b, string id)
        {
            var t = new Tracked { Id = id, Box = b, LastPos = b.transform.position, LastRot = b.transform.rotation, LastCarrots = Contents(b).total };
            _byId[id] = t;
            _byPtr[b.Pointer] = t;
            return t;
        }

        private static void Untrack(Tracked t)
        {
            _byId.Remove(t.Id);
            if (t.Box != null) _byPtr.Remove(t.Box.Pointer);
        }

        // ---- hot reload: keep the box ids (no renumbering, no re-matching by position) ----

        private const string HandoverBoxes = "boxes";

        public static void Export(Dictionary<string, object> into)
        {
            if (!_started || !_haveListOrHost) return;
            var map = new Dictionary<long, string>();
            foreach (var t in _byId.Values) if (t.Box != null) map[t.Box.Pointer.ToInt64()] = t.Id;
            into[HandoverBoxes] = map;
        }

        public static bool Import(Net.Session s, Dictionary<string, object> from)
        {
            if (!from.TryGetValue(HandoverBoxes, out var o) || !(o is Dictionary<long, string> map)) return false;
            int kept = 0;
            foreach (var b in LiveBoxes())
                if (map.TryGetValue(b.Pointer.ToInt64(), out var id)) { Track(b, id); kept++; }
            _started = true;
            _haveList = true;
            Plugin.Log.LogInfo($"Kept {kept} box ids through the reload");
            return true;
        }

        private static bool _haveListOrHost => _haveList || (Coop.IsClient == false);

        // ---- host: full list for a client that just loaded our world ----

        public static void SendListTo(Net.Session s, byte player)
        {
            EnsureStarted(s);
            var boxes = new List<Tracked>(_byId.Values);
            s.SendGameTo(player, w =>
            {
                w.Write((byte)GameKind.Boxes);
                w.Write((byte)Op.List);
                w.Write(boxes.Count);
                foreach (var t in boxes) WriteFull(w, t.Id, t.Box);
            });
        }

        private static void WriteFull(BinaryWriter w, string id, CarrotBox b)
        {
            w.Write(id);
            WritePose(w, b);
            var (_, byField) = Contents(b);
            w.Write(byField.Length);
            foreach (var n in byField) w.Write(n);
        }

        private static void WritePose(BinaryWriter w, CarrotBox b)
        {
            var p = b.transform.position;
            var q = b.transform.rotation;
            w.Write(p.x); w.Write(p.y); w.Write(p.z);
            w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
        }

        private static void EnsureStarted(Net.Session s)
        {
            if (_started) return;
            _started = true;
            // Host: number the boxes it has. Client: wait for the host's list (Op.List) to name its own.
            if (s.Role == Net.Session.Mode.Host)
                foreach (var b in LiveBoxes()) Track(b, NewId(s));
        }

        // ---- tick ----

        public static void Tick(Net.Session s)
        {
            EnsureStarted(s);
            ApplyIncoming(s);
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + 0.05f;     // 20/s
            // A client names nothing until it has the host's list.
            if (s.Role == Net.Session.Mode.Client && !_haveList) return;

            var live = LiveBoxes();
            var seen = new HashSet<IntPtr>();
            foreach (var b in live)
            {
                seen.Add(b.Pointer);
                if (!_byPtr.TryGetValue(b.Pointer, out var t))
                {
                    t = Track(b, NewId(s));
                    var id = t.Id;
                    s.SendGame(w => { w.Write((byte)GameKind.Boxes); w.Write((byte)Op.Spawn); WriteFull(w, id, b); });
                    Sent++;
                    continue;
                }
                var tr = b.transform;
                bool remote = Time.unscaledTime < t.RemoteUntil;
                if (!remote && t.RemoteUntil > 0f) Release(t);     // the remote mover stopped a moment ago
                else if (!remote && ((tr.position - t.LastPos).sqrMagnitude > 0.0004f || Quaternion.Angle(tr.rotation, t.LastRot) > 1f))
                {
                    t.LastPos = tr.position;
                    t.LastRot = tr.rotation;
                    var id = t.Id;
                    s.SendGame(w => { w.Write((byte)GameKind.Boxes); w.Write((byte)Op.Pose); w.Write(id); WritePose(w, b); });
                }
                var (total, byField) = Contents(b);
                if (total != t.LastCarrots)
                {
                    t.LastCarrots = total;
                    var id = t.Id;
                    s.SendGame(w =>
                    {
                        w.Write((byte)GameKind.Boxes); w.Write((byte)Op.Contents); w.Write(id);
                        w.Write(byField.Length); foreach (var n in byField) w.Write(n);
                    });
                }
            }
            foreach (var t in new List<Tracked>(_byId.Values))
            {
                if (t.Box != null && seen.Contains(t.Box.Pointer)) continue;
                Untrack(t);
                var id = t.Id;
                s.SendGame(w => { w.Write((byte)GameKind.Boxes); w.Write((byte)Op.Remove); w.Write(id); });
                Sent++;
            }
        }

        private static bool _haveList;

        // ---- receive ----

        public static void Receive(BinaryReader r)
        {
            var op = r.ReadByte();
            // Copy the rest: applied on the next tick (main thread, in order).
            var rest = r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position));
            _incoming.Add((op, new BinaryReader(new MemoryStream(rest))));
        }

        private static void ApplyIncoming(Net.Session s)
        {
            if (_incoming.Count == 0) return;
            var batch = new List<(byte, BinaryReader)>(_incoming);
            _incoming.Clear();
            foreach (var (op, r) in batch)
            {
                try { Apply(s, (Op)op, r); Applied++; }
                catch (Exception e) { Plugin.Log.LogWarning($"Box {(Op)op}: {e.Message}"); }
            }
        }

        private static (string id, Vector3 pos, Quaternion rot, int[] byField) ReadFull(BinaryReader r)
        {
            string id = r.ReadString();
            var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            int n = r.ReadInt32();
            var byField = new int[n];
            for (int i = 0; i < n; i++) byField[i] = r.ReadInt32();
            return (id, pos, rot, byField);
        }

        private static void Apply(Net.Session s, Op op, BinaryReader r)
        {
            var world = Game.World;
            switch (op)
            {
                case Op.List:
                {
                    // Match our boxes (same save) to the host's by position; spawn / remove the difference.
                    int n = r.ReadInt32();
                    var mine = LiveBoxes();
                    var used = new HashSet<IntPtr>();
                    _byId.Clear(); _byPtr.Clear();
                    for (int i = 0; i < n; i++)
                    {
                        var (id, pos, rot, byField) = ReadFull(r);
                        CarrotBox best = null;
                        float bestD = 1f;
                        foreach (var b in mine)
                        {
                            if (used.Contains(b.Pointer)) continue;
                            float d = (b.transform.position - pos).sqrMagnitude;
                            if (d < bestD) { bestD = d; best = b; }
                        }
                        if (best == null) best = Spawn(pos, rot, byField);
                        else SetContents(best, byField);
                        if (best == null) continue;
                        used.Add(best.Pointer);
                        Track(best, id);
                    }
                    foreach (var b in mine) if (!used.Contains(b.Pointer)) world.DespawnCarrotBox(b);
                    _haveList = true;
                    Plugin.Log.LogInfo($"Boxes matched to the host's {n}");
                    break;
                }
                case Op.Spawn:
                {
                    var (id, pos, rot, byField) = ReadFull(r);
                    if (_byId.ContainsKey(id)) break;
                    var box = Spawn(pos, rot, byField);
                    if (box != null) Track(box, id).RemoteUntil = Time.unscaledTime + 0.5f;
                    break;
                }
                case Op.Remove:
                {
                    string id = r.ReadString();
                    if (!_byId.TryGetValue(id, out var t)) break;
                    Untrack(t);
                    if (t.Box != null && t.Box.gameObject.activeInHierarchy) world.DespawnCarrotBox(t.Box);
                    break;
                }
                case Op.Pose:
                {
                    string id = r.ReadString();
                    var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    var rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    if (!_byId.TryGetValue(id, out var t) || t.Box == null) break;
                    var rb = t.Box.GetComponent<Rigidbody>();
                    if (rb != null && !rb.isKinematic) rb.isKinematic = true;
                    t.Box.transform.SetPositionAndRotation(pos, rot);
                    t.LastPos = pos;
                    t.LastRot = rot;
                    t.RemoteUntil = Time.unscaledTime + 0.5f;
                    break;
                }
                case Op.Contents:
                {
                    string id = r.ReadString();
                    int n = r.ReadInt32();
                    var byField = new int[n];
                    for (int i = 0; i < n; i++) byField[i] = r.ReadInt32();
                    if (!_byId.TryGetValue(id, out var t) || t.Box == null) break;
                    SetContents(t.Box, byField);
                    int total = 0; foreach (var c in byField) total += c;
                    t.LastCarrots = total;
                    break;
                }
            }
        }

        // The remote mover stopped: give the box back to our physics.
        private static void Release(Tracked t)
        {
            t.RemoteUntil = 0f;
            if (t.Box == null || t.Box.IsCarried) return;
            var rb = t.Box.GetComponent<Rigidbody>();
            if (rb != null && rb.isKinematic) rb.isKinematic = false;
            t.LastPos = t.Box.transform.position;
            t.LastRot = t.Box.transform.rotation;
        }

        private static CarrotBox Spawn(Vector3 pos, Quaternion rot, int[] byField)
        {
            int total = 0; foreach (var c in byField) total += c;
            return Game.World.SpawnCarrotBoxAt(pos, rot, total, new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(byField));
        }

        private static void SetContents(CarrotBox box, int[] byField)
        {
            int total = 0; foreach (var c in byField) total += c;
            box.SetCarrots(total, new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(byField));
        }
    }
}
