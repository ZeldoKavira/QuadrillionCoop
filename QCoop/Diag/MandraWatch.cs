using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Diag
{
    // Diagnostics: logs what happens to mandragoras (woke, died, collected, removed by the other player, vanished),
    // checked once a second. A client also sends its lines to the host's log ("[from <name>]"), so one log shows both
    // sides.
    internal static class MandraWatch
    {
        private sealed class Seen { public bool Actor, Sleeping, Dead, Removed; public Vector3 Pos; }

        private static readonly Dictionary<string, Seen> _seen = new Dictionary<string, Seen>();
        public static readonly HashSet<string> RemovedBySync = new HashSet<string>();
        private static float _next;
        private static bool _baseline;

        public static void Reset()
        {
            _seen.Clear();
            RemovedBySync.Clear();
            _baseline = false;
        }

        public static void Tick(Net.Session s)
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 1f;
            var spawns = Game.World?._mandragoraSpawns;
            if (spawns == null) return;
            var cam = Game.Camera != null ? Game.Camera.transform.position : Vector3.zero;
            foreach (var kv in spawns)
            {
                var id = kv.Key;
                var spawn = kv.Value;
                if (spawn == null) continue;
                var a = spawn.Actor;
                bool hasActor = a != null && a.gameObject.activeInHierarchy;
                var cur = new Seen
                {
                    Actor = hasActor,
                    Sleeping = !hasActor || a.IsSleeping,
                    Dead = hasActor && a.IsDead,
                    Removed = spawn.State != null && spawn.State.Removed,
                    Pos = hasActor ? a.transform.position : Vector3.zero,
                };
                if (!_seen.TryGetValue(id, out var old)) { _seen[id] = cur; continue; }
                _seen[id] = cur;
                if (!_baseline) continue;
                string Where() => $"{id} at {(cur.Actor ? cur.Pos : old.Pos):F0}, {Vector3.Distance(cam, cur.Actor ? cur.Pos : old.Pos):0} m from me";
                if (old.Sleeping && !cur.Sleeping && cur.Actor) Event(s, $"woke {Where()}");
                if (!old.Dead && cur.Dead) Event(s, $"died {Where()}");
                if (!old.Removed && cur.Removed)
                    Event(s, RemovedBySync.Remove(id) ? $"removed (collected by the other player) {Where()}" : $"collected here {Where()}");
                else if (old.Actor && !cur.Actor && !cur.Removed)
                    Event(s, $"{(old.Dead ? "dead one " : "")}disappeared without being collected {Where()}");
            }
            _baseline = true;
        }

        private static void Event(Net.Session s, string text)
        {
            Plugin.Log.LogInfo($"[mandra] {text}");
            if (s != null && s.Role == Net.Session.Mode.Client)
                s.SendGame(w => { w.Write((byte)Sync.GameKind.Log); w.Write("[mandra] " + text); });
        }
    }
}
