using System;
using System.Globalization;
using QuadrillionCarrots;
using QuadrillionCarrots.Upgrades;
using UnityEngine;

namespace QCoop.Tweaks
{
    // MaxedVacuumPullsPlanted: once every regular vacuum upgrade is maxed, planted carrots go into the vacuum as fast as
    // loose ones. The vacuum uproots planted carrots by damaging them over time (ToolStats.Damage) and only damages
    // MaxDamageCount at once, while loose ones are simply picked up (MaxPickupCount). So we raise Damage far past any
    // carrot's health and MaxDamageCount to at least MaxPickupCount. Checked every second (upgrades and the vacuum
    // ultimate write these stats too); the original values are kept in HotReloader's shared state so a reload can still
    // put them back.
    internal static class VacuumBoost
    {
        private const float BoostDamage = 1_000_000f;
        private const string KeyDamage = "qcoop.vacuum.damage", KeyCount = "qcoop.vacuum.count";
        private static float _next;

        public static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 1f;
            try
            {
                var tool = Game.World?.Tools?.GetTool(ToolType.Vacuum);
                var stats = tool != null ? tool._stats : null;
                if (stats == null) return;
                bool want = Plugin.MaxedVacuumPullsPlanted.Value && Maxed();
                var state = HotReloader.Hooks.State;
                bool boosted = state.ContainsKey(KeyDamage);
                if (want)
                {
                    if (!boosted || stats.Damage < BoostDamage)
                    {
                        if (stats.Damage < BoostDamage)
                        {
                            state[KeyDamage] = stats.Damage.ToString(CultureInfo.InvariantCulture);
                            state[KeyCount] = stats.MaxDamageCount.ToString(CultureInfo.InvariantCulture);
                        }
                        stats.Damage = BoostDamage;
                        Plugin.Log.LogInfo("Vacuum fully upgraded: planted carrots now come up instantly");
                    }
                    int count = Math.Max(stats.MaxDamageCount, stats.MaxPickupCount);
                    if (stats.MaxDamageCount != count) stats.MaxDamageCount = count;
                }
                else if (boosted)
                {
                    state.TryRemove(KeyDamage, out var d);
                    state.TryRemove(KeyCount, out var c);
                    if (stats.Damage >= BoostDamage) stats.Damage = float.Parse(d, CultureInfo.InvariantCulture);
                    stats.MaxDamageCount = int.Parse(c, CultureInfo.InvariantCulture);
                    Plugin.Log.LogInfo("Vacuum back to normal");
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Vacuum tweak: {e.Message}"); _next = Time.unscaledTime + 30f; }
        }

        // All regular upgrades in the vacuum's upgrade group are bought (the ultimate isn't needed).
        private static UpgradeGroup _group;

        private static bool Maxed()
        {
            if (_group == null || _group.WasCollected)
            {
                _group = null;
                foreach (var g in Resources.FindObjectsOfTypeAll<UpgradeGroup>())
                    if (g != null && g.Ultimate != null && g.Ultimate.TryCast<VacuumUltimate>() != null) { _group = g; break; }
            }
            return _group != null && _group.AreUpgradesMaxed;
        }
    }
}
