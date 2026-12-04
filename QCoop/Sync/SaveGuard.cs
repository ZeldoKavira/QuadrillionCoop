using System;
using System.IO;
using UnityEngine;

namespace QCoop.Sync
{
    // A joining player plays in a copy of the host's world, written over their own World.bin. This class keeps their
    // own save safe: it is copied to Game/qcoop-backup/World.bin (plus a timestamped copy that is never deleted)
    // before the host's world goes in, and copied back when the session ends. The ACTIVE marker means "World.bin is
    // currently a host's world"; if the game closes mid-session, the next start restores the backup before anything
    // loads.
    internal static class SaveGuard
    {
        public static string GameDir => Path.Combine(Application.persistentDataPath, "Game");
        public static string WorldFile => Path.Combine(GameDir, "World.bin");
        private static string BackupDir => Path.Combine(GameDir, "qcoop-backup");
        private static string BackupFile => Path.Combine(BackupDir, "World.bin");
        private static string Marker => Path.Combine(BackupDir, "ACTIVE");

        public static bool Active => File.Exists(Marker);

        // Before writing a host's world over ours. Keeps the first backup if one is already active.
        public static void BackupOwnWorld()
        {
            Directory.CreateDirectory(BackupDir);
            if (Active)
            {
                Plugin.Log.LogInfo("Own world already backed up (co-op session still marked active)");
                return;
            }
            if (File.Exists(WorldFile))
            {
                File.Copy(WorldFile, BackupFile, true);
                var history = Path.Combine(BackupDir, "history");
                Directory.CreateDirectory(history);
                File.Copy(WorldFile, Path.Combine(history, $"World-{DateTime.Now:yyyyMMdd-HHmmss}.bin"), true);
            }
            else if (File.Exists(BackupFile)) File.Delete(BackupFile);   // no own world yet: restore = delete
            File.WriteAllText(Marker, DateTime.Now.ToString("O"));
            Plugin.Log.LogInfo($"Backed up own world to {BackupFile}");
        }

        public static void WriteHostWorld(byte[] bytes)
        {
            if (!Active) throw new InvalidOperationException("refusing to overwrite World.bin without a backup");
            var tmp = WorldFile + ".qcoop-tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Copy(tmp, WorldFile, true);
            File.Delete(tmp);
        }

        // Only call while no world is loaded (the game would save over it on exit).
        public static void RestoreOwnWorld()
        {
            if (!Active) return;
            if (File.Exists(BackupFile)) File.Copy(BackupFile, WorldFile, true);
            else if (File.Exists(WorldFile)) File.Move(WorldFile, WorldFile + $".coop-{DateTime.Now:yyyyMMdd-HHmmss}");
            File.Delete(Marker);
            Plugin.Log.LogInfo("Restored own world save");
        }
    }
}
