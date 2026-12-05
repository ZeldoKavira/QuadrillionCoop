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
