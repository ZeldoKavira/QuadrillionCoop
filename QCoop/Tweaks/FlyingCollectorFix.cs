using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;
using UnityEngine.AI;

namespace QCoop.Tweaks
{
    // Game fix: an idle collector packs its carrots into a box and drops it (CollectCarrotsState.TryFinishPacking), but
    // it first has to reach a drop spot on the ground through the navmesh. A collector flying on a propeller never
    // arrives there, so it keeps its load forever. Here: a propeller robot that has held the same load for 30 s gets
    // (and hasn't moved more than a few metres, nor is it off to sell) gets its box dropped right below it (Robot.TryDropCollectedCarrotBox, the same call the game makes); with an empty load
    // the packing step then finishes normally. Runs where robots work: the host, or a game without a session.
    internal static class FlyingCollectorFix
    {
        private sealed class Watch { public int Count; public float Since; public Vector3 Pos; }

        private const float StuckSeconds = 30f;
        private static readonly Dictionary<IntPtr, Watch> _watch = new Dictionary<IntPtr, Watch>();
        private static float _next;

        public static void Tick()
        {
            if (Time.unscaledTime < _next || Sync.Coop.IsClient) return;
            _next = Time.unscaledTime + 1f;
            var robots = Game.World?.Robots;
            if (robots == null) return;
            foreach (var r in robots)
            {
                if (r == null || !r.HasPropeller || r.IsCarried) continue;
                int count = r.CollectedCarrotCount;
                if (count <= 0) { _watch.Remove(r.Pointer); continue; }
                var pos = r.transform.position;
                // Still working (load changed) or on its way somewhere (moved more than a few metres): not stuck.
                if (!_watch.TryGetValue(r.Pointer, out var w) || w.Count != count || r.IsSellingCollectedCarrots
                    || (pos - w.Pos).sqrMagnitude > 9f)
                {
                    _watch[r.Pointer] = new Watch { Count = count, Since = Time.unscaledTime, Pos = pos };
                    continue;
                }
                if (Time.unscaledTime - w.Since < StuckSeconds) continue;
                w.Since = Time.unscaledTime;     // try again in 30 s if this fails
                Drop(r, count);
            }
        }

        private static void Drop(Robot r, int count)
        {
            try
            {
                var t = r.transform;
                if (!Ground(r, out var point)) { Plugin.Log.LogWarning($"Flying collector {r.SaveId}: no ground below to drop its {count} carrots"); return; }
                var pose = new Pose(point, Quaternion.Euler(0f, t.eulerAngles.y, 0f));
                bool ok = r.TryDropCollectedCarrotBox(pose);
                Plugin.Log.LogInfo($"Flying collector {r.SaveId} was stuck holding {count} carrots: {(ok ? "dropped them in a box below it" : "drop failed")}");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Flying collector {r.SaveId}: {e.Message}"); }
        }

        // First thing below the robot that isn't the robot itself, snapped to the navmesh if there is one close by.
        private static bool Ground(Robot r, out Vector3 point)
        {
            point = default;
            var origin = r.transform.position + Vector3.up * 0.5f;
            var hits = Physics.RaycastAll(origin, Vector3.down, 300f, ~0, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            bool found = false;
            foreach (var h in hits)
            {
                if (h.collider == null || h.collider.transform.IsChildOf(r.transform)) continue;
                if (h.distance < best) { best = h.distance; point = h.point; found = true; }
            }
            if (!found) return false;
            if (NavMesh.SamplePosition(point, out var nav, 3f, NavMesh.AllAreas)) point = nav.position;
            return true;
        }
    }
}
