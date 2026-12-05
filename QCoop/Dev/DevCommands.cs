using Il2CppInterop.Runtime;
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

        private static System.Collections.Generic.List<string> _verify;
        private static float _verifyAt;

        public static void Tick(Plugin.State st)
        {
            if (_verify != null && Time.unscaledTime >= _verifyAt)
            {
                var cur = Sync.WorldState.DebugCapture();
                foreach (var k in _verify) Plugin.Log.LogInfo($"[dev] verify {k}: {(cur.ContainsKey(k) ? "OK" : "missing")}");
                _verify = null;
            }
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

        // CoinPile.IsCollected through the wrapper reads wrong; read the backing field like the game's completion count.
        private static int _coinCollectedOffset = -1;
        private static unsafe bool CoinCollected(CoinPile pile)
        {
            if (_coinCollectedOffset < 0)
                _coinCollectedOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(Il2CppClassPointerStore<CoinPile>.NativeClassPtr, "<IsCollected>k__BackingField"));
            return *((byte*)pile.Pointer + _coinCollectedOffset) != 0;
        }

        private static float F(string v) => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);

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
                    var gc = Game.Camera; var mc = Camera.main;
                    Plugin.Log.LogInfo($"[dev] Game.Camera {gc?.name} {gc?.transform.position} fwd {gc?.transform.forward}; main {mc?.name} {mc?.transform.position} fwd {mc?.transform.forward}");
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
                case "world":
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var map = Sync.WorldState.DebugCapture();
                    Plugin.Log.LogInfo($"[dev] capture took {sw.Elapsed.TotalMilliseconds:0.0} ms");
                    var counts = new System.Collections.Generic.SortedDictionary<string, int>();
                    foreach (var k in map.Keys) { var kind = k.Substring(0, k.IndexOf(':')); counts[kind] = counts.TryGetValue(kind, out var c) ? c + 1 : 1; }
                    Plugin.Log.LogInfo($"[dev] world keys {map.Count}: {string.Join(", ", System.Linq.Enumerable.Select(counts, kv => kv.Key + "=" + kv.Value))}");
                    foreach (var (k, v) in map) if (a.Length > 1 && k.StartsWith(a[1])) Plugin.Log.LogInfo($"[dev]   {k} = {v}");
                    Plugin.Log.LogInfo($"[dev] world sent={Sync.WorldState.Sent} applied={Sync.WorldState.Applied} loose sent={Sync.LooseCarrots.Sent} applied={Sync.LooseCarrots.Applied} poll={Sync.LooseCarrots.LastPollMs:0.0} ms over {Sync.LooseCarrots.Chunks} chunks");
                    break;
                }
                case "loosetest":
                {
                    // fakepeer command: lay 20 carrots from the chunk ahead down as remote loose carrots, 1 m higher.
                    var p = Players.Avatars.LocalPlayer();
                    var pos = p.transform.position + Ahead() * 6f;
                    var sb = new System.Text.StringBuilder();
                    foreach (var m in UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None))
                    {
                        if (!m.Contains(pos) || !m._chunks.TryGetValue(m.WorldToChunk(pos), out var chunk)) continue;
                        var pids = Sync.CarrotSync.ReadIntList(chunk, "PersistentId");
                        var fields = Sync.CarrotSync.ReadIntList(chunk, "FieldId");
                        sb.Append("loose ").Append(WorldSaveId.For(m.Terrain));
                        for (int i = 0; i < Math.Min(20, pids.Length); i++)
                        {
                            var c = pos + new Vector3((i % 5) * 0.5f, 0.3f, (i / 5) * 0.5f);
                            sb.Append($" {pids[i]} {fields[i]} {c.x.ToString(System.Globalization.CultureInfo.InvariantCulture)} {c.y.ToString(System.Globalization.CultureInfo.InvariantCulture)} {c.z.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
                        }
                        sb.AppendLine();
                        Plugin.Log.LogInfo($"[dev] loosetest pids {pids[0]}..{pids[Math.Min(19, pids.Length - 1)]} of {pids.Length} near {pos}");
                    }
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "fakepeer-cmd.txt"), sb.ToString());
                    break;
                }
                case "pid":
                {
                    int pid = int.Parse(a[1]);
                    foreach (var m in UnityEngine.Object.FindObjectsByType<CarrotManagerBurst>(FindObjectsSortMode.None))
                    {
                        var id = WorldSaveId.For(m.Terrain);
                        bool collected = m._collectedCarrots.Contains(pid);
                        bool saved = m._savedDugUpCarrots.ContainsKey(pid);
                        string where = "";
                        foreach (var kv in m._chunks)
                        {
                            var pids = Sync.CarrotSync.ReadIntList(kv.Value, "PersistentId");
                            int i = Array.IndexOf(pids, pid);
                            for (int j = 0; j < pids.Length; j++)
                                if (pids[j] == pid)
                                {
                                    var pose = Sync.ChunkRaw.Pose(kv.Value.Pointer, j, pid);
                                    where += $" | chunk {kv.Key} idx {j}/{pids.Length} settled={kv.Value._settledSlots.ContainsKey(j)} pos={pose.Item3} scale={pose.Item5} rot={pose.Item4}";
                                }
                        }
                        if (collected || saved || where.Length > 0)
                            Plugin.Log.LogInfo($"[dev] pid {pid} in {id}: collected={collected} saved={saved}{where}");
                    }
                    break;
                }
                case "mark":
                {
                    var ci = System.Globalization.CultureInfo.InvariantCulture;
                    var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    UnityEngine.Object.Destroy(go.GetComponent<Collider>());
                    go.transform.position = new Vector3(float.Parse(a[1], ci), float.Parse(a[2], ci), float.Parse(a[3], ci));
                    go.transform.localScale = Vector3.one * 0.3f;
                    UnityEngine.Object.Destroy(go, 30f);
                    break;
                }
                case "updatecheck": HotReloader.Hooks.State["qcoop.checkUpdate"] = "1"; break;
                case "boxes": Plugin.Log.LogInfo($"[dev] boxes {Sync.BoxSync.Debug()} sent={Sync.BoxSync.Sent} applied={Sync.BoxSync.Applied}"); break;
                case "inject": Sync.WorldState.DebugInject(a[1], a[2]); break;
                case "applytest":
                {
                    var picks = Sync.WorldState.DebugInjectLocked();
                    Plugin.Log.LogInfo($"[dev] injected {picks.Count}: {string.Join(" ", picks)}");
                    _verify = picks;
                    _verifyAt = Time.unscaledTime + 4f;
                    break;
                }
                case "coins":
                    Plugin.Log.LogInfo($"[dev] coins={Game.World.Inventory.Coins.Value} carrots sent={Sync.CarrotSync.Sent} recv={Sync.CarrotSync.Received} removed={Sync.CarrotSync.RemovedFromChunks}");
                    break;
                case "soulcheck":
                case "soulfix":
                {
                    // Souls come only from turning in mandragoras (1 each, at teleport stones, chain stones and teleport
                    // pedestals) and go only to ultimates. Expected = turned in - spent on ultimates.
                    int earned = 0, stones = 0, chains = 0, pedestals = 0;
                    foreach (var t in UnityEngine.Object.FindObjectsByType<TeleportStone>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (t._isActivated) stones++;
                    foreach (var c in UnityEngine.Object.FindObjectsByType<ChainStone>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (c._isActivated) chains++;
                    foreach (var p in UnityEngine.Object.FindObjectsByType<TeleportPurchasable>(FindObjectsInactive.Include, FindObjectsSortMode.None)) pedestals += p._mandragoraCount;
                    earned = stones + chains + pedestals;
                    float spent = 0f;
                    var seen = new System.Collections.Generic.HashSet<string>();
                    var parts = new System.Collections.Generic.List<string>();
                    foreach (var u in Resources.FindObjectsOfTypeAll<QuadrillionCarrots.Upgrades.Upgrade>())
                    {
                        if (u == null || u.Currency != ResourceType.UltimatePoint || !seen.Add(u.Id)) continue;
                        float c = u.GetUnlockedLevelsCost();
                        if (c > 0f) { spent += c; parts.Add($"{u.Id}={c}"); }
                    }
                    var inv = Game.World.Inventory;
                    int expected = earned - (int)Math.Round(spent);
                    Plugin.Log.LogInfo($"[dev] souls: turned in {earned} (stones {stones}, chain stones {chains}, pedestals {pedestals}), spent {spent} on ultimates [{string.Join(", ", parts)}] -> expected {expected}, have {inv.UltimatePoints.Value}");
                    if (a[0] == "soulfix" && expected > inv.UltimatePoints.Value)
                    {
                        Plugin.Log.LogInfo($"[dev] souls: {inv.UltimatePoints.Value} -> {expected}");
                        inv.UltimatePoints.Value = expected;
                    }
                    break;
                }
                case "mandras":
                {
                    // Every mandragora spawn in the world, by zone and field: total, collected, still out, dead.
                    var spawns = Game.World._mandragoraSpawns;
                    var rows = new System.Collections.Generic.SortedDictionary<string, int[]>();   // total, collected, awake, dead, sleeping
                    foreach (var kv in spawns)
                    {
                        var sp = kv.Value;
                        if (sp == null) continue;
                        var f = sp.Field;
                        string zone = f != null && f.Zone != null ? f.Zone.gameObject.name : "(no zone)";
                        string field = f != null ? f.gameObject.name : "(no field)";
                        float y = sp.State != null ? sp.State.Position.Y : 0f;
                        string key = $"{zone} / {field} (y~{Math.Round(y / 10) * 10})";
                        if (!rows.TryGetValue(key, out var c)) rows[key] = c = new int[5];
                        c[0]++;
                        var a2 = sp.Actor;
                        if (sp.State != null && sp.State.Removed) c[1]++;
                        else if (a2 != null && a2.IsDead) c[3]++;
                        else if (a2 != null && !a2.IsSleeping) c[2]++;
                        else c[4]++;
                    }
                    int[] t = new int[5];
                    foreach (var (k, c) in rows)
                    {
                        Plugin.Log.LogInfo($"[dev] mandras {k}: {c[0]} total, {c[1]} collected, {c[4]} in the ground, {c[2]} awake, {c[3]} dead");
                        for (int i = 0; i < 5; i++) t[i] += c[i];
                    }
                    Plugin.Log.LogInfo($"[dev] mandras all: {t[0]} total, {t[1]} collected, {t[4]} in the ground, {t[2]} awake, {t[3]} dead; inventory {Game.World.Inventory.Mandragoras.Value}");
                    break;
                }
                case "targets":
                {
                    // Every shatterable target: shattered or not, where, which zone, how far from me.
                    var me = Players.Avatars.LocalPlayer();
                    var mePos = me != null ? me.transform.position : Vector3.zero;
                    int total = 0, done = 0;
                    var lines = new System.Collections.Generic.List<(string zone, string line)>();
                    foreach (var kv in Game.World._shatterableTargets)
                    {
                        var t = kv.Value;
                        if (t == null) continue;
                        total++;
                        if (t.IsShattered) { done++; continue; }
                        var p = t.transform.position;
                        var z = Game.World.Haulers?.ResolveZone(p);
                        string zone = z != null ? z.gameObject.name : "(no zone)";
                        string parent = t.transform.parent != null ? t.transform.parent.name : "";
                        lines.Add((zone, $"[dev] target missing: {zone} | {t.gameObject.name} under {parent} at ({p.x:F0}, {p.y:F0}, {p.z:F0}), {Vector3.Distance(mePos, p):F0} m from you, id {kv.Key}"));
                    }
                    lines.Sort((x, y) => string.CompareOrdinal(x.zone, y.zone));
                    foreach (var (_, line) in lines) Plugin.Log.LogInfo(line);
                    Plugin.Log.LogInfo($"[dev] targets: {total} total, {done} shattered, {total - done} left; you are at ({mePos.x:F0}, {mePos.y:F0}, {mePos.z:F0})");
                    break;
                }
                case "upgrades":
                {
                    // Every upgrade that isn't fully bought (what the end screen counts as missing).
                    var seen = new System.Collections.Generic.HashSet<string>();
                    int levels = 0, max = 0;
                    var list = new System.Collections.Generic.List<string>();
                    foreach (var u in Resources.FindObjectsOfTypeAll<QuadrillionCarrots.Upgrades.Upgrade>())
                    {
                        if (u == null || u.Id == null || !seen.Add(u.Id)) continue;
                        levels += u.CurrentLevel; max += u.MaxLevel;
                        if (u.CurrentLevel >= u.MaxLevel) continue;
                        string group = u.Group != null ? u.Group.name : "?";
                        bool avail = false;
                        try { avail = Game.World.IsUpgradeAvailable(u); } catch (Exception) { }
                        list.Add($"[dev] upgrade missing: {group} / {u.name} ({u.Id}) level {u.CurrentLevel}/{u.MaxLevel}, next costs {u.GetNextLevelCost()} {u.Currency}{(u.IsDemoLocked ? " DEMO-LOCKED" : "")}{(avail ? " - can buy now" : "")}");
                    }
                    list.Sort(string.CompareOrdinal);
                    foreach (var l in list) Plugin.Log.LogInfo(l);
                    Plugin.Log.LogInfo($"[dev] upgrades: {levels}/{max} levels bought, {list.Count} upgrades not maxed");
                    break;
                }
                case "tools":
                {
                    // Which tools are unlocked, and where every tool shop slot and tool pickup is.
                    var me = Players.Avatars.LocalPlayer();
                    var mePos = me != null ? me.transform.position : Vector3.zero;
                    var tools = Game.World.Tools;
                    var have = new System.Collections.Generic.List<string>();
                    foreach (ToolType t in Enum.GetValues(typeof(ToolType))) have.Add($"{t}={(tools != null && tools.IsUnlocked(t) ? "yes" : "no")}");
                    Plugin.Log.LogInfo($"[dev] tools unlocked: {string.Join(", ", have)}");
                    string Where(Component c)
                    {
                        var p = c.transform.position;
                        var z = Game.World.Haulers?.ResolveZone(p);
                        return $"{(z != null ? z.gameObject.name : "(no zone)")} at ({p.x:F0}, {p.y:F0}, {p.z:F0}), {Vector3.Distance(mePos, p):F0} m from you";
                    }
                    foreach (var slot in UnityEngine.Object.FindObjectsByType<ToolPurchaseSlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        Plugin.Log.LogInfo($"[dev] tool shop: {slot.Tool} {(slot._isPurchased ? "bought" : "NOT bought")}{(slot.IsDemoLocked ? " demo-locked" : "")} - {Where(slot)} ({slot.gameObject.name})");
                    foreach (var pick in UnityEngine.Object.FindObjectsByType<ToolPickup>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        Plugin.Log.LogInfo($"[dev] tool pickup: {pick.Tool} {(pick._isCollected ? "collected" : "NOT collected")} - {Where(pick)} ({pick.gameObject.name})");
                    break;
                }
                case "safe":
                {
                    // The safe code (one digit per dial, in order), which field shows each clue, and where the safes are.
                    var svc = Game.World.Safe;
                    var digits = new System.Collections.Generic.List<string>();
                    if (svc != null && svc.Code != null)
                    {
                        int n = svc.Code.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<int>>().Count;
                        for (int i = 0; i < n; i++) digits.Add(svc.Code[i].ToString());
                    }
                    Plugin.Log.LogInfo($"[dev] safe code: {string.Join(" ", digits)}");
                    foreach (var sf in UnityEngine.Object.FindObjectsByType<Safe>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    {
                        var z = Game.World.Haulers?.ResolveZone(sf.transform.position);
                        Plugin.Log.LogInfo($"[dev] safe: {(sf.IsOpen ? "open" : "closed")} in {(z != null ? z.gameObject.name : "(no zone)")} at {sf.transform.position.ToString("F0")}");
                    }
                    break;
                }
                case "missing":
                {
                    // Coin piles not collected, chests not opened, collectables not found: where they are.
                    var me = Players.Avatars.LocalPlayer();
                    var mePos = me != null ? me.transform.position : Vector3.zero;
                    string Where(Component c)
                    {
                        var p = c.transform.position;
                        var z = Game.World.Haulers?.ResolveZone(p);
                        return $"{(z != null ? z.gameObject.name : "(no zone)")} | at ({p.x:F0}, {p.y:F0}, {p.z:F0}), {Vector3.Distance(mePos, p):F0} m from you ({c.gameObject.name})";
                    }
                    void Report(string kind, int total, System.Collections.Generic.List<string> left)
                    {
                        left.Sort(string.CompareOrdinal);
                        foreach (var l in left) Plugin.Log.LogInfo($"[dev] missing {kind}: {l}");
                        Plugin.Log.LogInfo($"[dev] {kind}: {total} total, {total - left.Count} done, {left.Count} left");
                    }
                    int n = 0; var left = new System.Collections.Generic.List<string>();
                    foreach (var kv in Game.World._coinPiles) { if (kv.Value == null) continue; n++; if (!CoinCollected(kv.Value)) left.Add(Where(kv.Value)); }
                    Report("coin pile", n, left);
                    n = 0; left = new System.Collections.Generic.List<string>();
                    foreach (var kv in Game.World._chests) { if (kv.Value == null) continue; n++; if (!kv.Value.IsOpen) left.Add(Where(kv.Value)); }
                    Report("chest", n, left);
                    n = 0; left = new System.Collections.Generic.List<string>();
                    foreach (var c in UnityEngine.Object.FindObjectsByType<Collectable>(FindObjectsInactive.Include, FindObjectsSortMode.None)) { n++; if (!c.IsCollected) left.Add(Where(c)); }
                    Report("collectable", n, left);
                    Plugin.Log.LogInfo($"[dev] you are at ({mePos.x:F0}, {mePos.y:F0}, {mePos.z:F0})");
                    break;
                }
                case "waypoint":
                    // waypoint x y z label...  |  waypoint clear
                    if (a.Length > 1 && a[1] == "clear") { UI.Waypoints.Clear(); break; }
                    UI.Waypoints.Add(new Vector3(F(a[1]), F(a[2]), F(a[3])), a.Length > 4 ? string.Join(' ', a, 4, a.Length - 4) : "Here");
                    break;
                case "find":
                {
                    // find <tool type> | tools | chests | coins | targets | collectables  -> waypoints on what's left
                    string what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                    int added = 0;
                    void Mark(Component c, string label) { UI.Waypoints.Add(c.transform.position, label); added++; }
                    if (Enum.TryParse<ToolType>(what, true, out var tt) || what == "tools")
                    {
                        foreach (var pick in UnityEngine.Object.FindObjectsByType<ToolPickup>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                            if (!pick._isCollected && (what == "tools" || pick.Tool == tt)) Mark(pick, pick.Tool.ToString());
                        foreach (var slot in UnityEngine.Object.FindObjectsByType<ToolPurchaseSlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                            if (!slot._isPurchased && (what == "tools" || slot.Tool == tt)) Mark(slot, slot.Tool + " (shop)");
                    }
                    else if (what == "chests") { foreach (var kv in Game.World._chests) if (kv.Value != null && !kv.Value._isOpen) Mark(kv.Value, "Chest"); }
                    else if (what == "coins") { foreach (var kv in Game.World._coinPiles) if (kv.Value != null && !CoinCollected(kv.Value)) Mark(kv.Value, "Coins"); }
                    else if (what == "targets") { foreach (var kv in Game.World._shatterableTargets) if (kv.Value != null && !kv.Value.IsShattered) Mark(kv.Value, "Target"); }
                    else if (what == "collectables")
                    {
                        foreach (var c in UnityEngine.Object.FindObjectsByType<Collectable>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                            if (!c.IsCollected) Mark(c, "Collectable");
                    }
                    Plugin.Log.LogInfo($"[dev] find {what}: {added} waypoints");
                    break;
                }
                case "fields":
                {
                    // Per field: total, sold, pulled, and where the unsold carrots are.
                    var world = Game.World;
                    int nf = world.Fields.Count;
                    var planted = new int[nf]; var loose = new int[nf]; var robots = new int[nf]; var boxes = new int[nf]; var inv = new int[nf];
                    foreach (var (_, m) in Sync.CarrotSync.Managers()) if (m != null) Sync.ChunkRaw.CountByField(m, planted, loose);
                    void Add(int[] into, int[] from) { if (from == null) return; for (int i = 0; i < Math.Min(into.Length, from.Length); i++) into[i] += from[i]; }
                    foreach (var r in world.Robots) if (r != null) Add(robots, r.CollectedCarrotsByField);
                    foreach (var b in world.CarrotBoxes) if (b != null) Add(boxes, b.CarrotsByField);
                    Add(inv, world.Inventory.CarrotsByField);
                    int incomplete = 0;
                    for (int i = 0; i < nf; i++)
                    {
                        var f = world.Fields[i];
                        if (f == null) continue;
                        int missing = f.Total - f.Collected;
                        if (f.IsComplete || missing <= 0) continue;
                        incomplete++;
                        int accounted = planted[i] + loose[i] + robots[i] + boxes[i] + inv[i];
                        string zone = f.Zone != null ? f.Zone.gameObject.name : "?";
                        Plugin.Log.LogInfo($"[dev] field {zone} / {f.gameObject.name} #{f.Number}: sold {f.Collected}/{f.Total}, {missing} to go - in ground {planted[i]}, loose {loose[i]}, in robots {robots[i]}, in boxes {boxes[i]}, in your inventory {inv[i]}, unaccounted {missing - accounted} (pulled {f.Pulled}) at {f.transform.position.ToString("F0")}");
                    }
                    Plugin.Log.LogInfo($"[dev] fields: {nf} total, {incomplete} not complete");
                    break;
                }
                case "completion":
                {
                    // The end screen's numbers, from the game's own WorldService.CaptureCompletionProgress. Its fields are
                    // value tuples, which the generated wrapper reads wrongly: read them by offset.
                    var c = Game.World.CaptureCompletionProgress();
                    var cls = IL2CPP.il2cpp_object_get_class(c.Pointer);
                    unsafe string Pair(string name, bool isLong)
                    {
                        var f = IL2CPP.il2cpp_class_get_field_from_name(cls, name);
                        if (f == IntPtr.Zero) return "?";
                        byte* at = (byte*)c.Pointer + (int)IL2CPP.il2cpp_field_get_offset(f);
                        long a1 = isLong ? *(long*)at : *(int*)at, b1 = isLong ? *(long*)(at + 8) : *(int*)(at + 4);
                        return $"{a1:N0}/{b1:N0}{(b1 > 0 ? $" ({100.0 * a1 / b1:0.##}%)" : "")}";
                    }
                    Plugin.Log.LogInfo($"[dev] completion carrots {Pair("Carrots", true)}");
                    foreach (var n in new[] { "Fields", "Zones", "SellPoints", "Chests", "CoinPiles", "Collectables", "Targets", "Tools", "Upgrades", "Robots" })
                        Plugin.Log.LogInfo($"[dev] completion {n} {Pair(n, false)}");
                    break;
                }
                case "stats":
                {
                    var inv = Game.World.Inventory;
                    Plugin.Log.LogInfo($"[dev] coins={inv.Coins.Value} keys={inv.Keys.Value} mandragoras={inv.Mandragoras.Value} souls={inv.UltimatePoints.Value}");
                    break;
                }
                case "add":
                {
                    // add souls|keys|mandragoras|coins N  - on the host this changes the shared count for everyone.
                    var inv = Game.World.Inventory;
                    float n = float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture);
                    switch (a[1])
                    {
                        case "souls": inv.UltimatePoints.Value = Math.Max(0, inv.UltimatePoints.Value + (int)n); break;
                        case "keys": inv.Keys.Value = Math.Max(0, inv.Keys.Value + (int)n); break;
                        case "mandragoras": inv.Mandragoras.Value = Math.Max(0, inv.Mandragoras.Value + (int)n); break;
                        case "coins": inv.Coins.Value = Math.Max(0f, inv.Coins.Value + n); break;
                        default: Plugin.Log.LogWarning($"[dev] add: unknown {a[1]}"); return;
                    }
                    Plugin.Log.LogInfo($"[dev] coins={inv.Coins.Value} keys={inv.Keys.Value} mandragoras={inv.Mandragoras.Value} souls={inv.UltimatePoints.Value}");
                    break;
                }
                default: Plugin.Log.LogWarning($"[dev] unknown command {a[0]}"); break;
            }
        }
    }
}
