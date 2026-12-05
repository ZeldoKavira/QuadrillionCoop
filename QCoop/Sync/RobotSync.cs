using System.Collections.Generic;
using System.IO;
using QuadrillionCarrots.AI;
using UnityEngine;

namespace QCoop.Sync
{
    // Robots work in the host's game only (HostOnly pauses their AI on clients). The host streams where each robot is
    // 20 times a second; clients move their paused copies there (NavMeshAgent off, so it doesn't pull them back), with
    // a little smoothing.
    internal static class RobotSync
    {
        private struct Target { public Vector3 Pos; public Quaternion Rot; }

        private static float _nextSend;
        private static readonly Dictionary<string, Target> _targets = new Dictionary<string, Target>();
        private static readonly Dictionary<string, Robot> _bySaveId = new Dictionary<string, Robot>();

        public static void Reset()
        {
            _targets.Clear();
            _bySaveId.Clear();
        }

        public static void HostTick(Net.Session s)
        {
            if (Time.unscaledTime < _nextSend) return;
            _nextSend = Time.unscaledTime + 0.05f;     // 20/s
            var robots = QuadrillionCarrots.Game.World?.Robots;
            if (robots == null || robots.Count == 0) return;
            var list = new List<Robot>();
            foreach (var r in robots) if (r != null && r.SaveId != null && r.gameObject.activeInHierarchy) list.Add(r);
            if (list.Count == 0) return;
            s.SendGame(w =>
            {
                w.Write((byte)GameKind.Robots);
                w.Write(list.Count);
                foreach (var r in list)
                {
                    var t = r.transform;
                    w.Write(r.SaveId);
                    var p = t.position;
                    w.Write(p.x); w.Write(p.y); w.Write(p.z);
                    var q = t.rotation;
                    w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
                }
            });
        }

        public static void Receive(BinaryReader r)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string id = r.ReadString();
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                _targets[id] = new Target { Pos = pos, Rot = rot };
            }
        }

        public static void ClientTick()
        {
            if (_targets.Count == 0) return;
            if (_bySaveId.Count == 0 || Time.frameCount % 120 == 0) Index();
            float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 18f);
            foreach (var (id, target) in _targets)
            {
                if (!_bySaveId.TryGetValue(id, out var robot) || robot == null) continue;
                if (RobotCarry.LocalOwns(robot)) continue;      // in her hands / just put down
                var agent = robot.Agent;
                if (agent != null && agent.enabled) agent.enabled = false;
                var t = robot.transform;
                if ((t.position - target.Pos).sqrMagnitude > 25f) t.SetPositionAndRotation(target.Pos, target.Rot);
                else t.SetPositionAndRotation(Vector3.Lerp(t.position, target.Pos, k), Quaternion.Slerp(t.rotation, target.Rot, k));
            }
        }

        private static void Index()
        {
            _bySaveId.Clear();
            var robots = QuadrillionCarrots.Game.World?.Robots;
            if (robots == null) return;
            foreach (var r in robots) if (r != null && r.SaveId != null) _bySaveId[r.SaveId] = r;
        }
    }
}
