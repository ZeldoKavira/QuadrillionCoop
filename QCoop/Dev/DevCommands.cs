using System;
using System.IO;
using BepInEx;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Dev
{
    // Test hooks for development: write commands (one per line) into BepInEx/config/qcoop-cmd.txt; the mod runs them
    // and deletes the file. Output goes to the BepInEx log with a [dev] prefix.
    //   continue        load the saved world (same as the menu's Continue)
    //   menu            back to the main menu
    //   host | leave | join <ip> [port]
    //   status          session + player position
    //   lobby           toggle the co-op window
    internal static class DevCommands
    {
        private static readonly string File_ = Path.Combine(Paths.ConfigPath, "qcoop-cmd.txt");
        private static float _next;

        public static void Tick(Plugin.State st)
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            if (!File.Exists(File_)) return;
            string[] lines;
            try { lines = File.ReadAllLines(File_); File.Delete(File_); }
            catch (IOException) { return; }
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                try { Run(st, line.Split(' ', StringSplitOptions.RemoveEmptyEntries)); }
                catch (Exception e) { Plugin.Log.LogError($"[dev] {line}: {e}"); }
            }
        }

        private static Vector3 Ahead()
        {
            var f = Game.Camera.transform.forward;
            f.y = 0f;
            return f.normalized;
        }

        private static void Run(Plugin.State st, string[] a)
        {
            Plugin.Log.LogInfo($"[dev] > {string.Join(' ', a)}");
            switch (a[0])
            {
                case "continue": Game.State.LoadGameplay(false, WorldLoadMode.Default); break;
                case "menu": Game.State.LoadMenu(false); break;
                case "host": st.Host(); break;
                case "leave": st.Leave("left (dev)"); break;
                case "join": st.Join(a[1], a.Length > 2 ? int.Parse(a[2]) : Plugin.Port.Value); break;
                case "lobby": st.Lobby.Toggle(); break;
                case "status":
                {
                    var p = Players.Avatars.LocalPlayer();
                    Plugin.Log.LogInfo($"[dev] loaded={Game.World?.IsLoaded} player={(p != null ? p.transform.position.ToString() : "none")} " +
                                       $"session={(st.Session == null ? "none" : st.Session.Role + " " + st.Session.Status + " players=" + st.Session.Players.Count)}");
                    foreach (var (id, name, pos, has) in st.Avatars.List())
                        Plugin.Log.LogInfo($"[dev]   remote {id} {name} {(has ? pos.ToString() : "no pose")}");
                    break;
                }
                case "dig":
                {
                    // Pull carrots 3 m in front of the player through the game's own dig-up path.
                    var p = Players.Avatars.LocalPlayer();
                    float r = a.Length > 1 ? float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture) : 2f;
                    var pos = p.transform.position + Ahead() * 3f;
                    foreach (var m in UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None))
                        if (m.Contains(pos)) { m.DigUpInRadius(pos, r, 1f, 2f, 1f, null, 1000f); Plugin.Log.LogInfo($"[dev] dug at {pos} in {WorldSaveId.For(m.Terrain)}"); }
                    break;
                }
                case "chunkpids":
                {
                    // Write a fakepeer command removing every carrot in the chunk 8 m ahead (tests remote removal).
                    var p = Players.Avatars.LocalPlayer();
                    var pos = p.transform.position + Ahead() * float.Parse(a.Length > 1 ? a[1] : "8", System.Globalization.CultureInfo.InvariantCulture);
                    var sb = new System.Text.StringBuilder();
                    foreach (var m in UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None))
                    {
                        if (!m.Contains(pos)) continue;
                        var coord = m.WorldToChunk(pos);
                        if (!m._chunks.TryGetValue(coord, out var chunk) || chunk == null) continue;
                        var pids = Sync.CarrotSync.ReadIntList(chunk, "PersistentId");
                        var fields = Sync.CarrotSync.ReadIntList(chunk, "FieldId");
                        sb.Append("carrots ").Append(WorldSaveId.For(m.Terrain));
                        for (int i = 0; i < pids.Length; i++) sb.Append(' ').Append(pids[i]).Append(' ').Append(fields[i]);
                        sb.AppendLine();
                        Plugin.Log.LogInfo($"[dev] chunk {coord} of {WorldSaveId.For(m.Terrain)}: {pids.Length} carrots");
                    }
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "fakepeer-cmd.txt"), sb.ToString());
                    break;
                }
                case "look":
                {
                    var p = Players.Avatars.LocalPlayer();
                    var ci = System.Globalization.CultureInfo.InvariantCulture;
                    p.SetRotation(Quaternion.Euler(0f, float.Parse(a[1], ci), 0f));
                    if (a.Length > 2) p.RestorePitch(float.Parse(a[2], ci));
                    break;
                }
                case "coins":
                    Plugin.Log.LogInfo($"[dev] coins={Game.World.Inventory.Coins.Value} carrots sent={Sync.CarrotSync.Sent} recv={Sync.CarrotSync.Received} removed={Sync.CarrotSync.RemovedFromChunks}");
                    break;
                default: Plugin.Log.LogWarning($"[dev] unknown command {a[0]}"); break;
            }
        }
    }
}
