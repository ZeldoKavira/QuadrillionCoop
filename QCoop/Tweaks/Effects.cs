using System;
using HarmonyLib;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Tweaks
{
    // Optional visual tweaks (each player's own setting, nothing synced).
    //
    // HideExplosions: explosive carrots and grenades play their blast through WorldService.PlayExplosionVfx, which
    // spawns GameConfig.ExplosionAir / ExplosionGround via PlayVfx and plays the sound. We skip just those two particle
    // systems in PlayVfx: no blast animation, but the sound, knock-back and flying carrots stay.
    [HarmonyPatch]
    internal static class Effects
    {
        private static IntPtr _air, _ground;

        private static bool IsExplosion(ParticleSystem prefab)
        {
            if (prefab == null) return false;
            if (_air == IntPtr.Zero)
            {
                var cfg = Game.Config;
                if (cfg == null) return false;
                _air = cfg.ExplosionAir != null ? cfg.ExplosionAir.Pointer : new IntPtr(-1);
                _ground = cfg.ExplosionGround != null ? cfg.ExplosionGround.Pointer : new IntPtr(-1);
            }
            return prefab.Pointer == _air || prefab.Pointer == _ground;
        }

        // ExplosionsSpareLooseCarrots: while an explosive carrot or grenade goes off, the carrots it gathers
        // (CollectInteractionTargets) are cut down to planted ones - carrots lying on the ground or flying stay put.
        private static bool _exploding;

        public static void FrameReset() => _exploding = false;      // in case an explosion threw before its postfix

        [HarmonyPrefix, HarmonyPatch(typeof(ExplosiveCarrot), "Explode")]
        private static void ExplosiveCarrotExplodePrefix() => _exploding = true;

        [HarmonyPostfix, HarmonyPatch(typeof(ExplosiveCarrot), "Explode")]
        private static void ExplosiveCarrotExplodePostfix() => _exploding = false;

        [HarmonyPrefix, HarmonyPatch(typeof(GrenadeProjectile), "Explode")]
        private static void GrenadeExplodePrefix() => _exploding = true;

        [HarmonyPostfix, HarmonyPatch(typeof(GrenadeProjectile), "Explode")]
        private static void GrenadeExplodePostfix() => _exploding = false;

        [HarmonyPostfix, HarmonyPatch(typeof(CarrotManagerBurst), "CollectInteractionTargets")]
        private static void CollectTargetsPostfix(CarrotManagerBurst __instance)
        {
            if (!_exploding || !Plugin.ExplosionsSpareLooseCarrots.Value) return;
            try { Sync.ChunkRaw.KeepOnlyPlanted(__instance); }
            catch (Exception e) { Plugin.Log.LogError($"Sparing loose carrots: {e.Message}"); }
        }

        [HarmonyPrefix, HarmonyPatch(typeof(WorldService), nameof(WorldService.PlayVfx), new[] { typeof(ParticleSystem), typeof(VfxParams) })]
        private static bool PlayVfxPrefix(ParticleSystem prefab)
        {
            try { return !(Plugin.HideExplosions.Value && IsExplosion(prefab)); }
            catch (Exception) { return true; }
        }

        [HarmonyPrefix, HarmonyPatch(typeof(WorldService), nameof(WorldService.PlayVfx), new[] { typeof(ParticleSystem), typeof(Vector3), typeof(float) })]
        private static bool PlayVfxSimplePrefix(ParticleSystem prefab)
        {
            try { return !(Plugin.HideExplosions.Value && IsExplosion(prefab)); }
            catch (Exception) { return true; }
        }
    }
}
