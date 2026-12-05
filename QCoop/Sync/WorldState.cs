using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using QuadrillionCarrots.Upgrades;
using UnityEngine;
using Object = UnityEngine.Object;

namespace QCoop.Sync
{
    // Shared world progress: unlocks, purchases, upgrades, tools, doors, chests, field totals...
    //
    // Every 2 seconds we capture the world into a flat key -> value map, using the game's own save code where it exists
    // (WorldService.CaptureGameplaySave and each object's OnBeforeWorldSave, written into a throwaway WorldSave), plus a
    // few live reads (tool unlocks, upgrade levels, robot purchases, field sold counts). Keys that changed since the last
    // capture are sent; a receiver applies each through the same restore path the game uses when loading a save.
    //
    // Values are last-writer-wins, except upgrades (only ever go up) and "sold:" which carries deltas, since both
    // players sell into the same field at once.
    internal static class WorldState
    {
        private static Dictionary<string, string> _known;
        private static float _nextCapture;
        private static readonly List<(string, string)> _incoming = new List<(string, string)>();
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public static int Sent, Applied;

        public static Dictionary<string, string> DebugCapture() => Capture();

        public static void DebugInject(string key, string value) => _incoming.Add((key, value));

        // Dev: one not-yet-done key per kind, as if a remote player had just done it.
        public static List<string> DebugInjectLocked()
        {
            var cur = Capture();
            var world = Game.World;
            var picks = new List<string>();
            void Pick(string prefix, IEnumerable<string> ids)
            {
                foreach (var id in ids) if (id != null && !cur.ContainsKey(prefix + id)) { picks.Add(prefix + id); return; }
            }
            IEnumerable<string> Ids<T>() where T : Component { foreach (var o in Find<T>()) yield return WorldSaveId.For(o); }
            IEnumerable<string> Keys<T>(Il2CppSystem.Collections.Generic.Dictionary<string, T> d) { if (d != null) foreach (var kv in d) yield return kv.Key; }
            IEnumerable<string> ZoneIds() { foreach (var t in Find<ZoneUnlockTrigger>()) if (t._zone != null) yield return WorldSaveId.For(t._zone); }
            IEnumerable<string> RobotIds() { foreach (var r in world.Robots) if (r != null && !r.IsPurchased) yield return r.SaveId; }
            Pick("sell:", Ids<SellPoint>());
            Pick("gate:", Ids<Gate>());
            Pick("purch:", Ids<Purchasable>());
            Pick("coll:", Ids<Collectable>());
            Pick("safe:", Ids<Safe>());
            Pick("zone:", ZoneIds());
            Pick("robot:", RobotIds());
            Pick("chest:", Keys(world._chests));
            Pick("coins:", Keys(world._coinPiles));
            Pick("shatter:", Keys(world._shatterableTargets));
            Pick("fkey:", Keys(world._fieldKeyPillars));
            Pick("ggate:", Keys(world._greatGates));
            Pick("hatch:", Keys(world._elevatorHatches));
            IEnumerable<string> Spawns<A, S>(Il2CppSystem.Collections.Generic.Dictionary<string, WorldService.CreatureSpawn<A, S>> d) where A : Component { if (d != null) foreach (var kv in d) yield return kv.Key; }
            Pick("mandra:", Spawns(world._mandragoraSpawns));
            Pick("boom:", Spawns(world._explosiveCarrotSpawns));
            Pick("cat:", Ids<QuadrillionCarrots.AI.CatCompanion>());
            foreach (var f in Find<Fountain>()) { var fid = "fount:" + WorldSaveId.For(f); if (!cur.ContainsKey(fid)) { _incoming.Add((fid, "60")); picks.Add(fid); break; } }
            foreach (var k in picks) if (!k.StartsWith("fount:")) _incoming.Add((k, "1"));
            return picks;
        }

        public static void Reset()
        {
            _known = null;
            _incoming.Clear();
        }

        // ---- capture ----

        private static Dictionary<string, string> Capture()
        {
            var world = Game.World;
            var map = new Dictionary<string, string>();
            var save = new WorldSave();
            save.Warmup();
            world.CaptureGameplaySave(save);
            foreach (var g in Find<Gate>()) g.OnBeforeWorldSave(save);
            foreach (var c in Find<Collectable>()) c.OnBeforeWorldSave(save);
            foreach (var s in Find<SellPoint>()) s.OnBeforeWorldSave(save);
            foreach (var p in Find<Purchasable>()) p.OnBeforeWorldSave(save);
            foreach (var z in Find<ZoneUnlockTrigger>()) z.OnBeforeWorldSave(save);
            foreach (var t in Find<TeleportPurchasable>()) t.OnBeforeWorldSave(save);
            foreach (var t in Find<TeleportStone>()) t.OnBeforeWorldSave(save);
            foreach (var t in Find<ChainStone>()) t.OnBeforeWorldSave(save);
            foreach (var c in Find<CatCompanion>()) c.OnBeforeWorldSave(save);
            foreach (var f in Find<Fountain>()) f.OnBeforeWorldSave(save);

            Flags(map, "zone:", save.UnlockedZones);
            foreach (var id in Iter(save.UnlockedGates)) map["gate:" + id] = Contains(save.ReversedGates, id) ? "2" : "1";
            Flags(map, "coll:", save.Collectables);
            Flags(map, "sell:", save.UnlockedSellPoints);
            Flags(map, "purch:", save.UnlockedPurchases);
            Flags(map, "chest:", save.OpenedChests);
            Flags(map, "coins:", save.CollectedCoinPiles);
            Flags(map, "shatter:", save.ShatteredTargets);
            Flags(map, "fkey:", save.ClaimedFieldKeys);
            Flags(map, "ggate:", save.OpenGreatGates);
            Flags(map, "hatch:", save.OpenElevatorHatches);
            Flags(map, "safe:", LiveSave()?.OpenSafes);
            // Golden grenade launcher (all targets shattered).
            if (LiveSave()?.GoldenGrenadeLauncherUnlocked == true) map["golden:launcher"] = "1";
            if (save.CoinPickupProgress != null)
                foreach (var kv in save.CoinPickupProgress) map["cprog:" + kv.Key] = kv.Value.ToString(Inv);
            if (save.Doors != null)
                foreach (var kv in save.Doors) map["door:" + kv.Key] = Door(kv.Value);
            if (save.Elevators != null)
                foreach (var kv in save.Elevators) map["elev:" + kv.Key] = Elevator(kv.Value);
            if (save.Teleports != null)
                foreach (var kv in save.Teleports) map["tele:" + kv.Key] = kv.Value.MandragoraCount.ToString(Inv);
            Flags(map, "cat:", save.BefriendedCats);
            if (save.Mandragoras != null)
                foreach (var kv in save.Mandragoras) if (kv.Value != null && kv.Value.Removed) map["mandra:" + kv.Key] = "1";
            if (save.ExplosiveCarrots != null)
                foreach (var kv in save.ExplosiveCarrots) if (kv.Value != null && kv.Value.Removed) map["boom:" + kv.Key] = "1";
            if (save.EnergyBallDeliveries != null)
                foreach (var kv in save.EnergyBallDeliveries)
                    if (kv.Value != null && kv.Value.GateId != null) map["eball:" + kv.Key] = kv.Value.GateId + ";" + kv.Value.SocketIndex.ToString(Inv);
            if (save.PullableProps != null)
                foreach (var kv in save.PullableProps)
                    if (kv.Value != null) map["prop:" + kv.Key] = $"{F(kv.Value.Health)};{(kv.Value.Harvested ? 1 : 0)};{F(kv.Value.ReturnRotation)}";
            if (save.FountainCooldowns != null)
                foreach (var kv in save.FountainCooldowns) map["fount:" + kv.Key] = ((int)Math.Ceiling(kv.Value)).ToString(Inv);

            var tools = world.Tools;
            if (tools != null)
                foreach (ToolType t in Enum.GetValues(typeof(ToolType)))
                    if (tools.IsUnlocked(t)) map["tool:" + (int)t] = "1";
            foreach (var u in Upgrades())
                map["upg:" + u.Id] = u.CurrentLevel.ToString(Inv);
            if (world.Robots != null)
                foreach (var r in world.Robots)
                    if (r != null && r.IsPurchased && r.SaveId != null)
                    {
                        map["robot:" + r.SaveId] = "1";
                        if (r.HasPropeller) map["rprop:" + r.SaveId] = "1";
                    }
            // Propeller boxes (one per field, named by it - the boxes have no save id): 1 = opened, 2 = propeller taken.
            // Its own try: one odd box must never stop the rest of the world from syncing.
            try
            {
                foreach (var b in Find<PropellerBox>())
                {
                    if (b == null || !(b._isOpen || b.IsCollected)) continue;
                    var id = BoxId(b);
                    if (id != null) map["pbox:" + id] = b.IsCollected ? "2" : "1";
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Propeller boxes not synced: {e.Message}"); }
            if (world.Fields != null)
                foreach (var f in world.Fields)
                    if (f != null) map["sold:" + WorldSaveId.For(f)] = f.Collected.ToString(Inv);
            return map;
        }

        private static WorldSave LiveSave()
        {
            try { return Game.Save?.World?.Value; } catch { return null; }
        }

        private static void Flags(Dictionary<string, string> map, string prefix, Il2CppSystem.Collections.Generic.HashSet<string> set)
        {
            foreach (var id in Iter(set)) map[prefix + id] = "1";
        }

        private static IEnumerable<string> Iter(Il2CppSystem.Collections.Generic.HashSet<string> set)
        {
            if (set == null) yield break;
            var e = set.GetEnumerator();
            while (e.MoveNext()) yield return e.Current;
        }

        private static bool Contains(Il2CppSystem.Collections.Generic.HashSet<string> set, string id) => set != null && set.Contains(id);

        private static string BoxId(PropellerBox b)
        {
            var f = b._field;
            if (f == null) return null;
            try { return WorldSaveId.For(f); }
            catch (Exception) { return null; }
        }

        private static T[] Find<T>() where T : Object => Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);

        private static IEnumerable<Upgrade> Upgrades()
        {
            foreach (var u in Resources.FindObjectsOfTypeAll<Upgrade>())
            {
                if (u == null) continue;
                string id;
                try { if (u.Group == null || string.IsNullOrEmpty(id = u.Id)) continue; } catch { continue; }
                yield return u;
            }
        }

        private static string F(float v) => v.ToString("R", Inv);
        private static string Q(SerializableQuaternion q) => $"{F(q.X)},{F(q.Y)},{F(q.Z)},{F(q.W)}";
        private static string V(SerializableVector3 v) => $"{F(v.X)},{F(v.Y)},{F(v.Z)}";
        // Only the logical state: the current pose comes from physics and jitters, which made two games trade the
        // same door or elevator back and forth forever. Receivers keep their own pose and get the new target.
        private static string R(float v) => Math.Round(v, 1).ToString("0.0", Inv);
        private static string Door(DoorSave d)
        {
            var q = d.TargetLocalRotation;
            return $"{(d.IsOpen ? 1 : 0)};{R(d.HingeTargetAngle)};{R(q.X * 10)},{R(q.Y * 10)},{R(q.Z * 10)},{R(q.W * 10)}";
        }
        private static string Elevator(ElevatorSave e) => $"{e.TargetIndex};{(e.Enabled ? 1 : 0)}";

        private static float[] Floats(string s) => Array.ConvertAll(s.Split(','), x => float.Parse(x, Inv));
        private static SerializableQuaternion ParseQ(string s) { var f = Floats(s); return new SerializableQuaternion { X = f[0], Y = f[1], Z = f[2], W = f[3] }; }
        private static SerializableVector3 ParseV(string s) { var f = Floats(s); return new SerializableVector3 { X = f[0], Y = f[1], Z = f[2] }; }

        // ---- tick ----

        public static void Tick(Net.Session s)
        {
            if (Time.unscaledTime < _nextCapture) return;
            _nextCapture = Time.unscaledTime + 2f;     // ~4 ms per capture
            // All targets shattered (some by the other player) but no golden launcher yet: unlock it the game's way.
            try { if (LiveSave()?.GoldenGrenadeLauncherUnlocked == false) Game.World?.TryUnlockGoldenGrenadeLauncher(); }
            catch (Exception e) { Plugin.Log.LogWarning($"Golden launcher check: {e.Message}"); }

            Dictionary<string, string> cur;
            try { cur = Capture(); }
            catch (Exception e) { Plugin.Log.LogError($"World capture failed: {e}"); return; }

            if (_known == null) { _known = cur; ApplyIncoming(); return; }   // first look: baseline only

            var changes = new List<(string, string)>();
            foreach (var (key, value) in cur)
            {
                _known.TryGetValue(key, out var old);
                if (old == value) continue;
                if (key.StartsWith("fount:"))
                {
                    // The cooldown counts down every capture; only a fresh drink (a jump up) is news.
                    if (old == null || int.Parse(value, Inv) > int.Parse(old, Inv) + 3) changes.Add((key, value));
                }
                else if (key.StartsWith("sold:"))
                {
                    int delta = int.Parse(value, Inv) - (old == null ? 0 : int.Parse(old, Inv));
                    if (delta != 0) changes.Add((key, delta.ToString(Inv)));
                }
                else changes.Add((key, value));
            }
            _known = cur;
            if (changes.Count > 0)
            {
                s.SendGame(w =>
                {
                    w.Write((byte)GameKind.WorldState);
                    w.Write(changes.Count);
                    foreach (var (k, v) in changes) { w.Write(k); w.Write(v); }
                });
                Sent += changes.Count;
                foreach (var (k, v) in changes) Plugin.Log.LogDebug($"[world] sent {k} = {v}");
            }
            ApplyIncoming();
        }

        public static void Receive(BinaryReader r)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) _incoming.Add((r.ReadString(), r.ReadString()));
        }

        // Applied right after a capture, so the baseline can absorb the change and we don't echo it back.
        private static void ApplyIncoming()
        {
            if (_incoming.Count == 0 || _known == null) return;
            var batch = new List<(string, string)>(_incoming);
            _incoming.Clear();
            foreach (var (key, value) in batch)
            {
                if (!key.StartsWith("sold:") && _known.TryGetValue(key, out var have) && have == value) continue;   // already so
                try
                {
                    if (Apply(key, value)) Applied++;
                    Plugin.Log.LogDebug($"[world] applied {key} = {value}");
                }
                catch (Exception e) { Plugin.Log.LogWarning($"[world] couldn't apply {key}: {e.Message}"); }
                if (key.StartsWith("sold:"))
                {
                    _known.TryGetValue(key, out var old);
                    _known[key] = ((old == null ? 0 : int.Parse(old, Inv)) + int.Parse(value, Inv)).ToString(Inv);
                }
                else if (!key.StartsWith("upg:")) _known[key] = value;
            }
            // Upgrades and anything else the apply changed indirectly: take a fresh baseline next time instead of
            // sending side effects back. (A local change in the same second is still caught: it differs from this.)
            try { foreach (var (k, v) in Capture()) if (!k.StartsWith("sold:")) _known[k] = v; } catch { }
        }

        // ---- apply ----

        private static bool Apply(string key, string value)
        {
            int colon = key.IndexOf(':');
            string kind = key.Substring(0, colon), id = key.Substring(colon + 1);
            var world = Game.World;
            switch (kind)
            {
                case "zone":
                {
                    // Same as loading a save: the zone's unlock trigger unlocks it (and records it from then on).
                    var save = Scratch();
                    save.UnlockedZones.Add(id);
                    foreach (var t in Find<ZoneUnlockTrigger>())
                        if (t._zone != null && WorldSaveId.For(t._zone) == id) { t.OnWorldLoaded(save); return true; }
                    return false;
                }
                case "gate":
                {
                    var save = Scratch();
                    save.UnlockedGates.Add(id);
                    if (value == "2") save.ReversedGates.Add(id);
                    foreach (var g in Find<Gate>()) if (WorldSaveId.For(g) == id) { g.OnWorldLoaded(save); return true; }
                    return false;
                }
                case "coll":
                {
                    var save = Scratch();
                    save.Collectables.Add(id);
                    foreach (var c in Find<Collectable>()) if (c.gameObject.activeSelf && WorldSaveId.For(c) == id) { c.OnWorldLoaded(save); return true; }
                    return false;
                }
                case "sell":
                    foreach (var p in Find<SellPoint>()) if (WorldSaveId.For(p) == id) { p.UnlockInstantly(); return true; }
                    return false;
                case "purch":
                    foreach (var p in Find<Purchasable>()) if (WorldSaveId.For(p) == id) { p.Unlock(); return true; }
                    return false;
                case "chest":
                    return world._chests.TryGetValue(id, out var chest) && Do(chest.RestoreOpen);
                case "coins":
                    return world._coinPiles.TryGetValue(id, out var pile) && Do(() => pile.RestoreCoinPickup(true, 0));
                case "cprog":
                {
                    int received = int.Parse(value, Inv);
                    if (world._coinPiles.TryGetValue(id, out var cp)) { cp.RestoreCoinPickup(false, received); return true; }
                    if (world._chests.TryGetValue(id, out var ch)) { ch.RestoreCoinPickup(ch.IsOpen, received); return true; }
                    return false;
                }
                case "shatter":
                    return world._shatterableTargets.TryGetValue(id, out var target) && Do(target.RestoreShattered);
                case "fkey":
                    return world._fieldKeyPillars.TryGetValue(id, out var pillar) && Do(() => pillar.Restore(true));
                case "ggate":
                    return world._greatGates.TryGetValue(id, out var gg) && Do(gg.RestoreOpen);
                case "hatch":
                    return world._elevatorHatches.TryGetValue(id, out var hatch) && Do(hatch.RestoreOpen);
                case "safe":
                {
                    var live = LiveSave();
                    if (live != null)
                    {
                        if (live.OpenSafes == null) live.OpenSafes = new Il2CppSystem.Collections.Generic.HashSet<string>();
                        live.OpenSafes.Add(id);
                    }
                    var save = Scratch();
                    save.OpenSafes.Add(id);
                    foreach (var sf in Find<Safe>()) if (WorldSaveId.For(sf) == id) { sf.OnWorldLoaded(save); return true; }
                    return false;
                }
                case "door":
                {
                    var p = value.Split(';');
                    if (p.Length < 3) return false;
                    var q = Floats(p[2]);
                    void Set(DoorSave d)
                    {
                        d.IsOpen = p[0] == "1";
                        d.HingeTargetAngle = float.Parse(p[1], Inv);
                        d.TargetLocalRotation = new SerializableQuaternion { X = q[0] / 10f, Y = q[1] / 10f, Z = q[2] / 10f, W = q[3] / 10f };
                    }
                    if (world._doors.TryGetValue(id, out var door)) { var d = door.Capture(); Set(d); door.Restore(d); return true; }
                    if (world._hingedDoors.TryGetValue(id, out var hinge)) { var d = hinge.Capture(); Set(d); hinge.Restore(d); return true; }
                    return false;
                }
                case "elev":
                {
                    var p = value.Split(';');
                    if (p.Length != 2 || !world._elevators.TryGetValue(id, out var el)) return false;
                    int floor = int.Parse(p[0], Inv);
                    bool enabled = p[1] == "1";
                    var cur = el.Capture();
                    if (cur.Enabled != enabled) { cur.Enabled = enabled; el.Restore(cur); }
                    if (cur.TargetIndex != floor) el.SetTargetIndex(floor);
                    return true;
                }
                case "tele":
                {
                    var save = Scratch();
                    save.GetOrCreateTeleport(id).MandragoraCount = int.Parse(value, Inv);
                    bool hit = false;
                    foreach (var t in Find<TeleportPurchasable>()) if (WorldSaveId.For(t) == id) { t.OnWorldLoaded(save); hit = true; }
                    foreach (var t in Find<TeleportStone>()) if (WorldSaveId.For(t) == id) { t.OnWorldLoaded(save); hit = true; }
                    foreach (var t in Find<ChainStone>()) if (WorldSaveId.For(t) == id) { t.OnWorldLoaded(save); hit = true; }
                    if (hit) foreach (var t in Find<Teleport>()) t.RestoreAfterStones();
                    return hit;
                }
                case "cat":
                {
                    var save = Scratch();
                    save.BefriendedCats.Add(id);
                    foreach (var c in Find<CatCompanion>()) if (WorldSaveId.For(c) == id) { c.OnWorldLoaded(save); return true; }
                    return false;
                }
                case "mandra":
                {
                    if (!world._mandragoraSpawns.TryGetValue(id, out var spawn) || spawn == null) return false;
                    spawn.State.Removed = true;
                    Diag.MandraWatch.RemovedBySync.Add(id);
                    var actor = spawn.Actor;
                    // A live actor's own state wins at save time: hide it and detach it from the spawn.
                    if (actor != null) { actor.gameObject.SetActive(false); spawn.Actor = null; }
                    return true;
                }
                case "boom":
                {
                    if (!world._explosiveCarrotSpawns.TryGetValue(id, out var spawn) || spawn == null) return false;
                    spawn.State.Removed = true;
                    var actor = spawn.Actor;
                    if (actor != null) { actor.gameObject.SetActive(false); spawn.Actor = null; }
                    return true;
                }
                case "eball":
                {
                    var p = value.Split(';');
                    if (!world._energyBalls.TryGetValue(id, out var ball) || !world._greatGates.TryGetValue(p[0], out var gate)) return false;
                    ball.RestoreDelivery(gate, int.Parse(p[1], Inv));
                    return true;
                }
                case "prop":
                {
                    var p = value.Split(';');
                    var props = world.PullableProps;
                    if (props == null || !props._props.TryGetValue(id, out var prop) || prop == null) return false;
                    prop.Restore(new PullablePropSave { Health = float.Parse(p[0], Inv), Harvested = p[1] == "1", ReturnRotation = float.Parse(p[2], Inv) });
                    return true;
                }
                case "fount":
                {
                    var save = Scratch();
                    if (save.FountainCooldowns == null) save.FountainCooldowns = new Il2CppSystem.Collections.Generic.Dictionary<string, float>();
                    save.FountainCooldowns[id] = float.Parse(value, Inv);
                    foreach (var f in Find<Fountain>()) if (WorldSaveId.For(f) == id) { f.OnWorldLoaded(save); return true; }
                    return false;
                }
                case "tool":
                {
                    var type = (ToolType)int.Parse(id, Inv);
                    if (!world.Tools.IsUnlocked(type)) world.Tools.Unlock(type);
                    foreach (var slot in Find<ToolPurchaseSlot>()) if (slot.Tool == type) slot.SetPurchased();
                    foreach (var pick in Find<ToolPickup>()) if (pick.Tool == type) pick.gameObject.SetActive(false);
                    return true;
                }
                case "upg":
                {
                    int level = int.Parse(value, Inv);
                    foreach (var u in Upgrades())
                    {
                        if (u.Id != id) continue;
                        for (int guard = 0; u.CurrentLevel < level && guard < 200; guard++) u.Unlock();
                        return true;
                    }
                    return false;
                }
                case "golden":
                    // The game only checks this when a target is shattered here; the other player shattered the last.
                    world.TryUnlockGoldenGrenadeLauncher();
                    return true;
                case "robot":
                    foreach (var r in world.Robots) if (r != null && r.SaveId == id && !r.IsPurchased) { r.Purchase(); return true; }
                    return false;
                case "rprop":
                    // A propeller was put on this robot on the other machine.
                    foreach (var r in world.Robots)
                        if (r != null && r.SaveId == id)
                        {
                            if (!r.HasPropeller) { r.InstallPropeller(false); Plugin.Log.LogInfo($"Propeller installed on robot {id} by the other player"); }
                            return true;
                        }
                    return false;
                case "pbox":
                    foreach (var b in Find<PropellerBox>())
                    {
                        if (b == null || BoxId(b) != id) continue;
                        if (!b._isOpen && !b.IsCollected) b.Open();
                        if (value == "2" && !b.IsCollected)
                        {
                            // Someone else took this box's propeller: ours goes (unless it's already in our hands).
                            var p = b._propeller;
                            if (p != null && !p.IsCarried && !p.IsInstalled) p.Consume();
                            b.MarkCollected();
                        }
                        return true;
                    }
                    return false;
                case "sold":
                {
                    int delta = int.Parse(value, Inv);
                    foreach (var f in world.Fields) if (f != null && WorldSaveId.For(f) == id) { if (delta > 0) f.AddCollect(delta); return true; }
                    return false;
                }
            }
            return false;
        }

        private static WorldSave Scratch()
        {
            var s = new WorldSave();
            s.Warmup();
            if (s.OpenSafes == null) s.OpenSafes = new Il2CppSystem.Collections.Generic.HashSet<string>();
            return s;
        }

        private static bool Do(Action a) { a(); return true; }
    }
}
