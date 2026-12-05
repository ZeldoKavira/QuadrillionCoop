using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;

namespace QCoop.Sync
{
    // Clients picking up robots.
    //
    // Robot.TryCarry only works on a robot whose NavMeshAgent is on (CanNavigate), and on a client RobotSync keeps the
    // agents off so the host's positions aren't fought. So on a client we switch the agent on just for the TryCarry call.
    // While she carries it, RobotSync leaves that robot alone and this streams where it is to the host; the host carries
    // its copy with an invisible hand (TryCarry on a proxy transform it moves to those positions), which also pauses the
    // robot's AI the way the game does when you carry one. When she puts it down (or it drops back), the host releases
    // its copy at the same spot (same elevator platform if any) and the robot gets back to work there.
    [HarmonyPatch]
    internal static class RobotCarry
    {
        private enum Op : byte { Start = 0, Pose = 1, Release = 2 }

        // ---- client ----
        private static Robot _held;
        private static string _heldId;
        private static float _nextPose;
        private static readonly Dictionary<string, float> _ignoreHostUntil = new Dictionary<string, float>();

        // ---- host ----
        private sealed class Remote
        {
            public Robot Robot;
            public byte Holder;
            public GameObject Hand;     // null = TryCarry refused; then the robot is just frozen and moved
            public Vector3 Pos, SmoothPos;
            public Quaternion Rot, SmoothRot;
        }
        private static readonly Dictionary<string, Remote> _remote = new Dictionary<string, Remote>();
        private static readonly HashSet<IntPtr> _frozen = new HashSet<IntPtr>();
        private static bool _hostCarrying;

        public static void Reset()
        {
            // Host: put robots someone was carrying back where they were picked up (a client still carrying one
            // starts it again with its next position).
            foreach (var r in _remote.Values) Drop(r);
            _remote.Clear();
            _frozen.Clear();
            _held = null;
            _heldId = null;
            _ignoreHostUntil.Clear();
        }

        // RobotSync on a client: leave this robot to the local game (carried here, or just put down and the host's
        // positions don't show that yet).
        public static bool LocalOwns(Robot r)
        {
            if (r.IsCarried || r.IsPickupAnimating || r.IsPlacing) return true;
            return r.SaveId != null && _ignoreHostUntil.TryGetValue(r.SaveId, out var t) && Time.unscaledTime < t;
        }

        // HostOnly: a robot a client carries but the host couldn't "carry" stays paused.
        public static bool Frozen(Robot r) => _frozen.Count > 0 && _frozen.Contains(r.Pointer);

        [HarmonyPrefix, HarmonyPatch(typeof(Robot), nameof(Robot.TryCarry))]
        private static void TryCarryPrefix(Robot __instance)
        {
            if (!Coop.IsClient || _hostCarrying) return;
            try
            {
                var agent = __instance.Agent;
                if (agent != null && !agent.enabled) agent.enabled = true;
            }
            catch (Exception e) { Plugin.Log.LogError($"Robot pickup: {e.Message}"); }
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Robot), nameof(Robot.TryCarry))]
        private static void TryCarryPostfix(Robot __instance, bool __result)
        {
            if (!Coop.IsClient || _hostCarrying) return;
            try
            {
                var agent = __instance.Agent;
                if (agent != null && agent.enabled) agent.enabled = false;
                if (__result && __instance.SaveId != null) { _held = __instance; _heldId = __instance.SaveId; _nextPose = 0f; }
            }
            catch (Exception e) { Plugin.Log.LogError($"Robot pickup: {e.Message}"); }
        }

        public static void ClientTick(Net.Session s)
        {
            if (_held == null) FindHeld();
            if (_held == null) return;
            var robot = _held;
            if (robot == null || robot.WasCollected) { _held = null; return; }
            var t = robot.transform;
            if (robot.IsCarried || robot.IsPickupAnimating || robot.IsPlacing)
            {
                if (Time.unscaledTime < _nextPose) return;
                _nextPose = Time.unscaledTime + 0.05f;
                var p = t.position; var q = t.rotation;
                var id = _heldId;
                s.SendGame(w =>
                {
                    w.Write((byte)GameKind.RobotCarry); w.Write((byte)Op.Pose); w.Write(id);
                    w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
                });
                return;
            }
            // Put down (or dropped back): tell the host where it ended up.
            var pos = t.position; var rot = t.rotation;
            var platform = robot._platform;
            bool onPlatform = platform != null;
            var platformPos = onPlatform ? platform.transform.position : Vector3.zero;
            var rid = _heldId;
            s.SendGame(w =>
            {
                w.Write((byte)GameKind.RobotCarry); w.Write((byte)Op.Release); w.Write(rid);
                w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); w.Write(rot.x); w.Write(rot.y); w.Write(rot.z); w.Write(rot.w);
                w.Write(onPlatform); w.Write(platformPos.x); w.Write(platformPos.y); w.Write(platformPos.z);
            });
            _ignoreHostUntil[rid] = Time.unscaledTime + 1.5f;
            Plugin.Log.LogInfo($"Put down robot {rid}");
            _held = null;
            _heldId = null;
        }

        // After a hot reload the new copy doesn't know which robot is in her hands yet.
        private static float _nextFind;
        private static void FindHeld()
        {
            if (Time.unscaledTime < _nextFind) return;
            _nextFind = Time.unscaledTime + 1f;
            var robots = Game.World?.Robots;
            if (robots == null) return;
            foreach (var r in robots)
                if (r != null && r.SaveId != null && r.IsCarried) { _held = r; _heldId = r.SaveId; return; }
        }

        // ---- host ----

        public static void Receive(byte from, BinaryReader r)
        {
            var op = (Op)r.ReadByte();
            string id = r.ReadString();
            var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            if (op == Op.Release)
            {
                bool onPlatform = r.ReadBoolean();
                var platformPos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                Release(id, pos, rot, onPlatform ? platformPos : (Vector3?)null);
                return;
            }
            if (!_remote.TryGetValue(id, out var remote))
            {
                remote = Begin(from, id, pos, rot);
                if (remote == null) return;
            }
            remote.Pos = pos;
            remote.Rot = rot;
        }

        private static Remote Begin(byte from, string id, Vector3 pos, Quaternion rot)
        {
            var robot = FindRobot(id);
            if (robot == null || robot.IsCarried) return null;     // gone, or the host has it in their own hands
            var t = robot.transform;
            var remote = new Remote { Robot = robot, Holder = from, Pos = pos, Rot = rot, SmoothPos = t.position, SmoothRot = t.rotation };
            var hand = new GameObject("QCoop remote hand");
            hand.transform.SetPositionAndRotation(t.position, t.rotation);
            bool carried = false;
            _hostCarrying = true;
            try
            {
                carried = robot.TryCarry(hand.transform);
                if (carried) robot.FinishPickupMotion();
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Carrying robot {id} for the other player failed: {e.Message}"); }
            finally { _hostCarrying = false; }
            if (carried) remote.Hand = hand;
            else
            {
                UnityEngine.Object.Destroy(hand);
                _frozen.Add(robot.Pointer);
                if (robot.Agent != null) robot.Agent.enabled = false;
            }
            _remote[id] = remote;
            Plugin.Log.LogInfo($"Player {from} picked up robot {id}{(carried ? "" : " (moved by hand)")}");
            return remote;
        }

        public static void HostTick()
        {
            if (_remote.Count == 0) return;
            float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 20f);
            List<string> gone = null;
            foreach (var (id, r) in _remote)
            {
                var robot = r.Robot;
                if (robot == null || robot.WasCollected) { (gone ??= new List<string>()).Add(id); continue; }
                r.SmoothPos = Vector3.Lerp(r.SmoothPos, r.Pos, k);
                r.SmoothRot = Quaternion.Slerp(r.SmoothRot, r.Rot, k);
                if (r.Hand != null)
                {
                    // Move the hand so the robot (its child, at a fixed local pose) lands where she holds it.
                    var rt = robot.transform;
                    var handRot = r.SmoothRot * Quaternion.Inverse(rt.localRotation);
                    r.Hand.transform.SetPositionAndRotation(r.SmoothPos - handRot * rt.localPosition, handRot);
                }
                else robot.transform.SetPositionAndRotation(r.SmoothPos, r.SmoothRot);
            }
            if (gone != null)
                foreach (var id in gone)
                {
                    if (_remote[id].Hand != null) UnityEngine.Object.Destroy(_remote[id].Hand);
                    _remote.Remove(id);
                }
        }

        private static void Release(string id, Vector3 pos, Quaternion rot, Vector3? platformPos)
        {
            if (!_remote.TryGetValue(id, out var r)) r = null;
            _remote.Remove(id);
            var robot = r?.Robot ?? FindRobot(id);
            if (robot == null) return;
            _frozen.Remove(robot.Pointer);
            RobotPlatform platform = null;
            if (platformPos != null)
            {
                float best = 4f;
                foreach (var p in UnityEngine.Object.FindObjectsByType<RobotPlatform>(FindObjectsSortMode.None))
                {
                    float d = (p.transform.position - platformPos.Value).sqrMagnitude;
                    if (d < best) { best = d; platform = p; }
                }
            }
            try
            {
                if (robot.IsCarried) robot.ReleaseCarry(pos, rot, platform, false);
                else
                {
                    robot.transform.SetPositionAndRotation(pos, rot);
                    var agent = robot.Agent;
                    if (agent != null) { agent.enabled = true; agent.Warp(pos); }
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Putting down robot {id} failed: {e.Message}"); }
            // The game's own put-down (Robot.TryPlace) also makes the robot work in the area it lands in; without this
            // it keeps walking back to its old area.
            try
            {
                var zone = Game.World?.Haulers?.ResolveZone(pos);
                if (zone != null) robot.AssignWorkZone(zone, pos);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Robot {id}: work area not updated: {e.Message}"); }
            if (r?.Hand != null) UnityEngine.Object.Destroy(r.Hand);
            Plugin.Log.LogInfo($"Robot {id} put down by the other player{(platform != null ? " on a platform" : "")}");
        }

        // A player left (or the session ended) while carrying: the robot goes back where it was picked up.
        public static void OnPlayerLeft(byte id)
        {
            List<string> drop = null;
            foreach (var (rid, r) in _remote) if (r.Holder == id) (drop ??= new List<string>()).Add(rid);
            if (drop == null) return;
            foreach (var rid in drop) { Drop(_remote[rid]); _remote.Remove(rid); }
        }

        private static void Drop(Remote r)
        {
            try
            {
                var robot = r.Robot;
                if (robot != null && !robot.WasCollected)
                {
                    _frozen.Remove(robot.Pointer);
                    if (r.Hand != null && robot.IsCarried) robot.CancelCarry();
                    else if (robot.Agent != null) robot.Agent.enabled = true;
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Dropping a carried robot failed: {e.Message}"); }
            if (r.Hand != null) UnityEngine.Object.Destroy(r.Hand);
        }

        private static Robot FindRobot(string id)
        {
            var robots = Game.World?.Robots;
            if (robots == null) return null;
            foreach (var r in robots) if (r != null && r.SaveId == id) return r;
            return null;
        }
    }
}
