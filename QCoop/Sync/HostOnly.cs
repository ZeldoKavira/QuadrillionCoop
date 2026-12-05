using HarmonyLib;
using QuadrillionCarrots.AI;

namespace QCoop.Sync
{
    // Robots only work in the host's game: their harvest reaches everyone through CarrotSync and their sales through
    // the shared wallet. On a client they would harvest and sell a second time, so their AI is paused there.
    [HarmonyPatch]
    internal static class HostOnly
    {
        [HarmonyPrefix, HarmonyPatch(typeof(Robot), "Update")]
        private static bool RobotUpdate(Robot __instance)
        {
            long t0 = Perf.Now();
            bool run = !Coop.IsClient && !RobotCarry.Frozen(__instance);
            Perf.Add("hook Robot.Update", t0);
            Perf.AddFrame(t0);
            return run;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(RobotManager), nameof(RobotManager.Tick))]
        private static bool RobotManagerTick() => !Coop.IsClient;

        [HarmonyPrefix, HarmonyPatch(typeof(PluckerManager), nameof(PluckerManager.Tick))]
        private static bool PluckerManagerTick() => !Coop.IsClient;

        [HarmonyPrefix, HarmonyPatch(typeof(HaulerManager), nameof(HaulerManager.Tick))]
        private static bool HaulerManagerTick() => !Coop.IsClient;
    }
}
