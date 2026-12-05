using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using QuadrillionCarrots;
using TryMyGames.Platform;
using UnityEngine;

namespace QCoop.Sync
{
    // Achievements and chains.
    //
    // Achievements: every unlock goes through AchievementService.Unlock(uid); we send the uid and the others unlock
    // it the same way. When a session starts (and after a reload) each side also sends the list of achievements it
    // already has, so ones earned before (or while apart) are shared too.
    //
    // Chains: a chain breaks when both of its chain stones are lit, but the game only checks that when a stone is lit
    // by hand (its Activated event). Stones lit by the other player arrive through WorldState without that event, so
    // every 2 s we ask each intact chain to check its stones (Chain.CheckStones), which breaks it the normal way.
    [HarmonyPatch]
    internal static class AchievementSync
    {
        private enum Op : byte { Unlocked = 0, List = 1 }

        private static bool _applying, _listSent;
        // Achievements already announced (or known) this session: the game calls Unlock again and again for ones it
        // re-confirms, so only the first unlock of each goes out.
        private static readonly HashSet<string> _announced = new HashSet<string>();
        private static float _nextChains;

        public static void Reset() { _listSent = false; _announced.Clear(); }

        private static void Header(BinaryWriter w, Op op) { w.Write((byte)GameKind.Achievement); w.Write((byte)op); }

        [HarmonyPostfix, HarmonyPatch(typeof(AchievementService), nameof(AchievementService.Unlock))]
        private static void UnlockPostfix(string uid)
        {
            if (_applying || !Coop.Syncing || string.IsNullOrEmpty(uid) || !_announced.Add(uid)) return;
            Coop.Session?.SendGame(w => { Header(w, Op.Unlocked); w.Write(uid); });
            Plugin.Log.LogInfo($"[achievement] unlocked {uid} - sent");
        }

        private static List<string> Unlocked()
        {
            var list = new List<string>();
            var all = CrossPlatform.Achievements;
            if (all == null) return list;
            int n = all.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<AchievementInstance>>().Count;
            for (int i = 0; i < n; i++)
            {
                var a = all[i];
                if (a != null && a.IsUnlocked && !string.IsNullOrEmpty(a.UID)) list.Add(a.UID);
            }
            return list;
        }

        public static void Tick(Net.Session s)
        {
            if (!_listSent)
            {
                _listSent = true;
                var have = Unlocked();
                _announced.UnionWith(have);      // the list covers these
                s.SendGame(w => { Header(w, Op.List); w.Write(have.Count); foreach (var uid in have) w.Write(uid); });
            }
            if (Time.unscaledTime >= _nextChains)
            {
                _nextChains = Time.unscaledTime + 2f;
                var chains = Chain.ALL;
                if (chains != null)
                    foreach (var c in chains)
                        if (c != null && !c.IsBroken && !c.IsDissolved && !c.IsDissolving) c.CheckStones();
            }
        }

        public static void Receive(byte from, BinaryReader r)
        {
            var op = (Op)r.ReadByte();
            var uids = new List<string>();
            if (op == Op.Unlocked) uids.Add(r.ReadString());
            else { int n = r.ReadInt32(); for (int i = 0; i < n; i++) uids.Add(r.ReadString()); }
            var have = new HashSet<string>(Unlocked());
            var service = Game.Achievements;
            if (service == null) return;
            _applying = true;
            try
            {
                foreach (var uid in uids)
                {
                    _announced.Add(uid);
                    if (have.Contains(uid)) continue;
                    service.Unlock(uid);
                    Plugin.Log.LogInfo($"[achievement] {uid} unlocked (earned by player {from})");
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Unlocking a shared achievement failed: {e.Message}"); }
            finally { _applying = false; }
        }
    }
}
