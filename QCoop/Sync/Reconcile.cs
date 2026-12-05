using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace QCoop.Sync
{
    // Keeps the carrots identical on every machine, whatever went wrong on the way.
    //
    // CarrotSync / LooseCarrots send changes as they happen; if one is ever missed (a carrot rolling at the wrong
    // moment, a reload mid-pickup) nothing would notice. So every 10 s the host compares notes with each client:
    //
    //  * Pulled carrots: the game keeps them as one bit per carrot (CarrotBitSet, blocks of 4096). The host sends a
    //    hash per block; the client answers with the blocks that differ; the host merges. A carrot pulled on either
    //    machine ends up pulled on both (only the replant lever ever un-pulls one, and the check pauses around it).
    //
    //  * Loose carrots: the host sends which loose carrots it has. A difference the client has seen twice in a row
    //    (so not something still on its way) and that nobody touched lately is settled by what actually happened:
    //    a carrot one side knows it picked up is removed on the other; otherwise the side that has it sends it over.
    internal static class Reconcile
    {
        private enum Op : byte { PlantedDigest = 0, PlantedBits = 1, PulledFix = 2, LooseDigest = 3, LooseWant = 4, LooseExtra = 5 }

        private const float Period = 10f;
        private static float _nextPlanted = -1f, _nextLoose = -1f;
        private static readonly Dictionary<string, HashSet<int>> _suspectMissing = new Dictionary<string, HashSet<int>>();
        private static readonly Dictionary<string, HashSet<int>> _suspectExtra = new Dictionary<string, HashSet<int>>();
        private static readonly Dictionary<int, IntPtr> _blocks = new Dictionary<int, IntPtr>();
        public static int FixedPulled, FixedLoose;
        private static readonly Dictionary<(string, int), int> _asked = new Dictionary<(string, int), int>();

        public static void Reset()
        {
            _nextPlanted = _nextLoose = -1f;
            _suspectMissing.Clear();
            _suspectExtra.Clear();
        }

        private static bool Quiet => Time.unscaledTime - LooseCarrots.LastReplant < 20f;

        private static void Header(BinaryWriter w, Op op) { w.Write((byte)GameKind.Reconcile); w.Write((byte)op); }

        private static unsafe ulong Hash(IntPtr words)
        {
            ulong h = 1469598103934665603UL;
            var p = (ulong*)words;
            for (int i = 0; i < 64; i++) { h ^= p[i]; h *= 1099511628211UL; h ^= h >> 29; }
            return h;
        }

        // ---- host ----

        public static void Tick(Net.Session s)
        {
            if (s.Role != Net.Session.Mode.Host || s.Players.Count == 0) return;
            float now = Time.unscaledTime;
            if (_nextPlanted < 0f) { _nextPlanted = now + Period; _nextLoose = now + Period * 1.5f; }
            if (Quiet) return;
            if (now >= _nextPlanted)
            {
                _nextPlanted = now + Period;
                foreach (var (id, m) in CarrotSync.Managers())
                {
                    if (m == null || m.WasCollected) continue;
                    ChunkRaw.BitBlocks(m, _blocks);
                    var blocks = new List<(int, ulong)>(_blocks.Count);
                    foreach (var (key, words) in _blocks) blocks.Add((key, Hash(words)));
                    s.SendGame(w =>
                    {
                        Header(w, Op.PlantedDigest); w.Write(id); w.Write(blocks.Count);
                        foreach (var (key, h) in blocks) { w.Write(key); w.Write(h); }
                    });
                }
            }
            if (now >= _nextLoose)
            {
                _nextLoose = now + Period;
                foreach (var (id, m) in CarrotSync.Managers())
                {
                    var loose = LooseCarrots.LooseSet(id);
                    s.SendGame(w =>
                    {
                        Header(w, Op.LooseDigest); w.Write(id); w.Write(loose.Count);
                        foreach (var pid in loose) w.Write(pid);
                    });
                }
            }
        }

        public static unsafe void Receive(byte from, BinaryReader r, Net.Session s)
        {
            var op = (Op)r.ReadByte();
            string mgr = r.ReadString();
            var m = CarrotSync.Find(mgr);
            if (m == null || Quiet) return;
            switch (op)
            {
                case Op.PlantedDigest when s.Role == Net.Session.Mode.Client:
                {
                    int n = r.ReadInt32();
                    var host = new Dictionary<int, ulong>(n);
                    for (int i = 0; i < n; i++) host[r.ReadInt32()] = r.ReadUInt64();
                    ChunkRaw.BitBlocks(m, _blocks);
                    var differ = new List<int>();
                    foreach (var (key, h) in host) if (!_blocks.TryGetValue(key, out var words) || Hash(words) != h) differ.Add(key);
                    foreach (var key in _blocks.Keys) if (!host.ContainsKey(key)) differ.Add(key);
                    if (differ.Count == 0) return;
                    var payload = new List<(int key, ulong[] words)>();
                    foreach (var key in differ)
                    {
                        var copy = new ulong[64];
                        if (_blocks.TryGetValue(key, out var words)) for (int i = 0; i < 64; i++) copy[i] = ((ulong*)words)[i];
                        payload.Add((key, copy));
                    }
                    s.SendGame(w =>
                    {
                        Header(w, Op.PlantedBits); w.Write(mgr); w.Write(payload.Count);
                        foreach (var (key, words) in payload) { w.Write(key); foreach (var x in words) w.Write(x); }
                    });
                    break;
                }
                case Op.PlantedBits when s.Role == Net.Session.Mode.Host:
                {
                    int n = r.ReadInt32();
                    ChunkRaw.BitBlocks(m, _blocks);
                    var theirsOnly = new List<int>();
                    var oursOnly = new List<int>();
                    for (int b = 0; b < n; b++)
                    {
                        int key = r.ReadInt32();
                        _blocks.TryGetValue(key, out var mine);
                        for (int i = 0; i < 64; i++)
                        {
                            ulong theirs = r.ReadUInt64();
                            ulong ours = mine != IntPtr.Zero ? ((ulong*)mine)[i] : 0UL;
                            AddBits(theirsOnly, key, i, theirs & ~ours);
                            AddBits(oursOnly, key, i, ours & ~theirs);
                        }
                    }
                    if (theirsOnly.Count > 0)
                    {
                        int fixedHere = CarrotSync.ApplyPulledFix(m, theirsOnly);
                        FixedPulled += fixedHere;
                        Plugin.Log.LogInfo($"[reconcile] {mgr}: {fixedHere} carrots pulled on player {from}'s side were still in the ground here - pulled them");
                    }
                    if (oursOnly.Count > 0)
                    {
                        s.SendGameTo(from, w =>
                        {
                            Header(w, Op.PulledFix); w.Write(mgr); w.Write(oursOnly.Count);
                            foreach (var pid in oursOnly) w.Write(pid);
                        });
                        Plugin.Log.LogInfo($"[reconcile] {mgr}: {oursOnly.Count} carrots pulled here were still in the ground for player {from} - sent");
                    }
                    break;
                }
                case Op.PulledFix when s.Role == Net.Session.Mode.Client:
                {
                    int n = r.ReadInt32();
                    var pids = new List<int>(n);
                    for (int i = 0; i < n; i++) pids.Add(r.ReadInt32());
                    int fixedHere = CarrotSync.ApplyPulledFix(m, pids);
                    FixedPulled += fixedHere;
                    Plugin.Log.LogInfo($"[reconcile] {mgr}: pulled {fixedHere} carrots the host had already pulled");
                    break;
                }
                case Op.LooseDigest when s.Role == Net.Session.Mode.Client:
                {
                    int n = r.ReadInt32();
                    var host = new HashSet<int>();
                    for (int i = 0; i < n; i++) host.Add(r.ReadInt32());
                    var missing = new HashSet<int>(host); missing.ExceptWith(LooseCarrots.LooseSet(mgr));
                    var extra = LooseCarrots.LooseSet(mgr, withFalling: false); extra.ExceptWith(host);
                    missing.RemoveWhere(pid => LooseCarrots.RecentlyChanged(mgr, pid, 15f));
                    extra.RemoveWhere(pid => LooseCarrots.RecentlyChanged(mgr, pid, 15f));
                    // Act only on what was also off last time.
                    var actMissing = Confirm(_suspectMissing, mgr, missing);
                    var actExtra = Confirm(_suspectExtra, mgr, extra);
                    if (actMissing.Count > 0)
                    {
                        // The host has it, we don't: if we picked it up, the host should drop it; else ask for it.
                        var picked = actMissing.FindAll(pid => LooseCarrots.WasRemoved(mgr, pid));
                        var want = actMissing.FindAll(pid => !LooseCarrots.WasRemoved(mgr, pid));
                        LooseCarrots.SendRemoves(s, mgr, picked);
                        if (want.Count > 0) s.SendGame(w => { Header(w, Op.LooseWant); w.Write(mgr); w.Write(want.Count); foreach (var pid in want) w.Write(pid); });
                        FixedLoose += actMissing.Count;
                        Plugin.Log.LogInfo($"[reconcile] {mgr}: {actMissing.Count} loose carrots only the host had ({picked.Count} picked up here, {want.Count} asked for)");
                    }
                    if (actExtra.Count > 0)
                    {
                        // We have it, the host doesn't: the host decides (it may have picked it up).
                        s.SendGame(w => { Header(w, Op.LooseExtra); w.Write(mgr); w.Write(actExtra.Count); foreach (var pid in actExtra) w.Write(pid); });
                        FixedLoose += actExtra.Count;
                        Plugin.Log.LogInfo($"[reconcile] {mgr}: {actExtra.Count} loose carrots only we had - asked the host");
                    }
                    break;
                }
                case Op.LooseWant when s.Role == Net.Session.Mode.Host:
                {
                    var pids = ReadPids(r);
                    int sent = LooseCarrots.SendAdds(s, mgr, pids, from);
                    if (sent > 0 || pids.Count > 0)
                        Plugin.Log.LogInfo($"[reconcile] {mgr}: player {from} was missing {pids.Count} loose carrots, sent {sent} (the rest aren't lying here any more)");
                    break;
                }
                case Op.LooseExtra when s.Role == Net.Session.Mode.Host:
                {
                    // The client has loose carrots we don't: picked up here -> it removes them; else it sends them.
                    var pids = ReadPids(r);
                    var picked = pids.FindAll(pid => LooseCarrots.WasRemoved(mgr, pid));
                    var want = pids.FindAll(pid => !LooseCarrots.WasRemoved(mgr, pid));
                    // Diagnostics: carrots we keep being told about (asked for, added, and gone again).
                    foreach (var pid in want)
                    {
                        _asked.TryGetValue((mgr, pid), out int times);
                        _asked[(mgr, pid)] = ++times;
                        if (times == 3) Plugin.Log.LogInfo($"[reconcile] keeps coming back: {LooseCarrots.Describe(mgr, pid)}");
                    }
                    LooseCarrots.SendRemoves(s, mgr, picked, from);
                    if (want.Count > 0) s.SendGameTo(from, w => { Header(w, Op.LooseWant); w.Write(mgr); w.Write(want.Count); foreach (var pid in want) w.Write(pid); });
                    Plugin.Log.LogInfo($"[reconcile] {mgr}: player {from} had {pids.Count} loose carrots we didn't ({picked.Count} picked up here, {want.Count} asked for)");
                    break;
                }
                case Op.LooseWant when s.Role == Net.Session.Mode.Client:
                {
                    var pids = ReadPids(r);
                    LooseCarrots.SendAdds(s, mgr, pids);
                    break;
                }
            }
        }

        private static List<int> ReadPids(BinaryReader r)
        {
            int n = r.ReadInt32();
            var pids = new List<int>(n);
            for (int i = 0; i < n; i++) pids.Add(r.ReadInt32());
            return pids;
        }

        private static List<int> Confirm(Dictionary<string, HashSet<int>> suspects, string mgr, HashSet<int> now)
        {
            suspects.TryGetValue(mgr, out var before);
            var act = new List<int>();
            if (before != null) foreach (var pid in now) if (before.Contains(pid)) act.Add(pid);
            var next = new HashSet<int>(now);
            next.ExceptWith(act);
            suspects[mgr] = next;
            return act;
        }

        private static void AddBits(List<int> into, int key, int word, ulong bits)
        {
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                into.Add((key << 12) + (word << 6) + bit);
                bits &= bits - 1;
            }
        }
    }
}
