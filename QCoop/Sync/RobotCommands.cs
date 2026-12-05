using System;
using System.IO;
using HarmonyLib;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;

namespace QCoop.Sync
{
    // Beacon placements are shared, and the "bring robots" key teleports every robot to whoever pressed it.
    //
    // Robots only work in the host's game, so what matters is that the host's Beacon gets placed: a placement on any
    // machine (Beacon.Place) is sent to the others, which place their beacon at the same spot - on the host that
    // recruits robots there and, with the beacon ultimate, teleports them in.
    //
    // Bring robots: the host teleports each robot that can be teleported (bought, awake, not carried) to a free spot
    // around the player, the same way the beacon recall does (Robot.TryTeleportToBeacon), and makes them work there.
    [HarmonyPatch]
    internal static class RobotCommands
    {
        private enum Op : byte { BeaconPlaced = 0, BringRobots = 1 }

        private static bool _applying;

        private static void Header(BinaryWriter w, Op op) { w.Write((byte)GameKind.RobotCommand); w.Write((byte)op); }

        [HarmonyPostfix, HarmonyPatch(typeof(Beacon), "Place")]
        private static void BeaconPlacePostfix(Vector3 position)
        {
            if (_applying || !Coop.Syncing) return;
            var s = Coop.Session;
            if (s == null) return;
            s.SendGame(w => { Header(w, Op.BeaconPlaced); w.Write(position.x); w.Write(position.y); w.Write(position.z); });
            Plugin.Log.LogInfo($"Beacon placed at {position.ToString("F0")} - sent to the other players");
        }

        public static void Receive(byte from, BinaryReader r, Net.Session s)
        {
            var op = (Op)r.ReadByte();
            var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            switch (op)
            {
                case Op.BeaconPlaced: PlaceBeacon(pos); break;
                case Op.BringRobots when s.Role == Net.Session.Mode.Host:
                    Plugin.Log.LogInfo($"Player {from} asked for the robots");
                    BringRobots(pos);
                    break;
            }
        }

        private static void PlaceBeacon(Vector3 pos)
        {
            Beacon beacon = null;
            foreach (var b in UnityEngine.Object.FindObjectsByType<Beacon>(FindObjectsInactive.Include, FindObjectsSortMode.None)) { beacon = b; break; }
            if (beacon == null) { Plugin.Log.LogWarning("No beacon tool here to place"); return; }
            _applying = true;
            try
            {
                if (beacon.TryResolvePlacement(pos, out var spawn, out var zone)) beacon.Place(spawn, zone);
                else beacon.Place(pos, Game.World?.Haulers?.ResolveZone(pos));
                Plugin.Log.LogInfo($"Beacon placed at {pos.ToString("F0")} by the other player");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Placing the other player's beacon failed: {e.Message}"); }
            finally { _applying = false; }
        }

        // The key: on the host, bring them here; on a client, ask the host to bring them to us.
        public static string Bring(Net.Session s)
        {
            var player = Players.Avatars.LocalPlayer();
            if (player == null) return "No player to bring the robots to";
            var pos = player.transform.position;
            if (s != null && s.Role == Net.Session.Mode.Client)
            {
                s.SendGame(w => { Header(w, Op.BringRobots); w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); });
                return "Asked the host to bring the robots to you";
            }
            return $"Teleported {BringRobots(pos)} robots to you";
        }

        private static int BringRobots(Vector3 pos)
        {
            var robots = Game.World?.Robots;
            if (robots == null) return 0;
            var zone = Game.World.Haulers?.ResolveZone(pos);
            int moved = 0, slot = 0;
            foreach (var robot in robots)
            {
                if (robot == null || !robot.CanTeleportToBeacon) continue;
                bool ok = false;
                // Spread them around the player (golden-angle spiral), a few tries each for a spot on the navmesh.
                for (int attempt = 0; attempt < 12 && !ok; attempt++)
                {
                    float angle = (slot * 137.5f + attempt * 47f) * Mathf.Deg2Rad;
                    float radius = 3f + (slot % 4) * 1.5f + attempt * 0.4f;
                    var spot = pos + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * radius;
                    try { ok = robot.TryTeleportToBeacon(spot, zone); }
                    catch (Exception e) { Plugin.Log.LogWarning($"Teleporting robot {robot.SaveId}: {e.Message}"); break; }
                }
                slot++;
                if (!ok) continue;
                moved++;
                try { if (zone != null) robot.AssignWorkZone(zone, robot.transform.position); } catch (Exception) { }
            }
            Plugin.Log.LogInfo($"Teleported {moved} robots to {pos.ToString("F0")}");
            return moved;
        }
    }
}
