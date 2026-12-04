using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using QuadrillionCarrots;

namespace QCoop.Sync
{
    // Fountain buffs are shared: drinking gives everyone the same timed bonus.
    //
    // Fountain.Interact picks a random Bonus and calls BonusService.AddTimedBonus(Bonus, duration), an 11-instruction
    // forwarder (too small to patch safely in IL2CPP) to the private AddTimedBonus(BonusType, value, duration), which we
    // postfix. It also runs when a save restores its timed bonuses, but that happens while loading, before syncing.
    // A receiver calls the same private method, so the buff shows up exactly like one from its own fountain.
    [HarmonyPatch]
    internal static class BuffSync
    {
        private static bool _applying;
        private static readonly List<(int type, float value, float duration)> _outgoing = new List<(int, float, float)>();
        private static readonly List<(byte from, int type, float value, float duration)> _incoming = new List<(byte, int, float, float)>();

        public static void Reset()
        {
            _outgoing.Clear();
            _incoming.Clear();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BonusService), nameof(BonusService.AddTimedBonus), new[] { typeof(BonusType), typeof(float), typeof(float) })]
        private static void AddTimedBonusPostfix(BonusType type, float value, float duration)
        {
            if (_applying || !Coop.Syncing) return;
            _outgoing.Add(((int)type, value, duration));
        }

        public static void Tick(Net.Session s)
        {
            foreach (var (type, value, duration) in _outgoing)
                s.SendGame(w => { w.Write((byte)GameKind.Buff); w.Write(type); w.Write(value); w.Write(duration); });
            _outgoing.Clear();

            if (_incoming.Count == 0) return;
            var bonus = Game.World?.Bonus;
            if (bonus == null) return;
            var batch = new List<(byte, int, float, float)>(_incoming);
            _incoming.Clear();
            foreach (var (from, type, value, duration) in batch)
            {
                _applying = true;
                try
                {
                    bonus.AddTimedBonus((BonusType)type, value, duration);
                    var who = Plugin.S?.Session != null && Plugin.S.Session.Players.TryGetValue(from, out var n) ? n : "Your friend";
                    Plugin.S?.Toast.Show($"{who} drank from a fountain: {Nice((BonusType)type)} for {Math.Round(duration)} s", 6f);
                    Plugin.Log.LogInfo($"Shared buff {(BonusType)type} {value} for {duration} s");
                }
                catch (Exception e) { Plugin.Log.LogError($"Shared buff {type}: {e.Message}"); }
                finally { _applying = false; }
            }
        }

        public static void Receive(byte from, BinaryReader r) => _incoming.Add((from, r.ReadInt32(), r.ReadSingle(), r.ReadSingle()));

        // "HarvestRate" -> "harvest rate"
        private static string Nice(BonusType t)
        {
            var s = t.ToString();
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (i > 0 && char.IsUpper(s[i])) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(s[i]));
            }
            return sb.ToString();
        }
    }
}
