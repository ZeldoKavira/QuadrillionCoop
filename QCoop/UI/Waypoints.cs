using System;
using System.Collections.Generic;
using System.IO;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.UI
{
    // Waypoints: a tall light beam at a spot plus an on-screen marker with name and distance (pinned to the screen edge
    // when the spot is off-screen or behind you). Shared with the other players. "find <category>" waypoints stay live
    // (rescanned every 2 s); a plain "waypoint x y z" goes away when you get within a few metres of it. Hidden unless ShowWaypoints is on
    // (WaypointKey, F10, toggles it).
    internal static class Waypoints
    {
        private sealed class Point { public Vector3 Pos; public string Label; public string Category; public GameObject Beam; }

        private static readonly List<Point> _points = new List<Point>();
        // Live categories ("chests", "coins", ...): rescanned every 2 s, so waypoints follow the world - things opened or
        // collected anywhere (also by the other player) lose theirs, new ones get one.
        private static readonly HashSet<string> _categories = new HashSet<string>();
        private static float _nextScan;
        private static GUIStyle _style;
        private static Material _beamMaterial;
        private const float ReachedDistance = 6f;

        public static int Count => _points.Count;

        // Hot reload: hand the list to the next copy (its beams are rebuilt by Tick).
        private const string HandoverKey = "qcoop.waypoints";

        public static void SaveForReload()
        {
            var list = new List<(Vector3, string, string)>();
            foreach (var p in _points) if (p.Category == null) list.Add((p.Pos, p.Label, null));
            foreach (var c in _categories) list.Add((Vector3.zero, null, c));
            AppDomain.CurrentDomain.SetData(HandoverKey, list);
        }

        public static void RestoreAfterReload()
        {
            if (AppDomain.CurrentDomain.GetData(HandoverKey) is List<(Vector3, string, string)> list)
                foreach (var (pos, label, cat) in list)
                {
                    if (cat != null) _categories.Add(cat);
                    else _points.Add(new Point { Pos = pos, Label = label });
                }
            AppDomain.CurrentDomain.SetData(HandoverKey, null);
            _nextScan = 0f;
        }

        public static void Add(Vector3 pos, string label, bool share = true)
        {
            foreach (var p in _points) if ((p.Pos - pos).sqrMagnitude < 1f) return;
            _points.Add(new Point { Pos = pos, Label = label });
            Plugin.Log.LogInfo($"Waypoint: {label} at {pos.ToString("F0")}");
            if (share) Send(w => { w.Write((byte)0); w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); w.Write(label); });
        }

        // Turn on a live category; returns how many waypoints it has right now.
        public static int Find(string category, bool share = true)
        {
            category = category.ToLowerInvariant();
            if (Scan(category) == null) { Plugin.Log.LogWarning($"Waypoints: nothing called '{category}' to find"); return 0; }
            _categories.Add(category);
            _nextScan = 0f;
            Rescan();
            if (share) Send(w => { w.Write((byte)2); w.Write(category); });
            int n = 0;
            foreach (var p in _points) if (p.Category == category) n++;
            return n;
        }

        public static void Clear(bool share = true)
        {
            foreach (var p in _points) if (p.Beam != null) UnityEngine.Object.Destroy(p.Beam);
            _points.Clear();
            _categories.Clear();
            if (share) Send(w => w.Write((byte)1));
        }

        private static void Send(Action<BinaryWriter> body)
        {
            var s = Sync.Coop.Session;
            if (s == null || !s.Connected) return;
            s.SendGame(w => { w.Write((byte)Sync.GameKind.Waypoint); body(w); });
        }

        public static void Receive(BinaryReader r)
        {
            switch (r.ReadByte())
            {
                case 1: Clear(share: false); return;
                case 2: Find(r.ReadString(), share: false); return;
                default:
                    var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    Add(pos, r.ReadString(), share: false);
                    return;
            }
        }

        // What's left to do in a category: (position, label). null = unknown category.
        private static List<(Vector3, string)> Scan(string category)
        {
            var world = Game.World;
            if (world == null) return new List<(Vector3, string)>();
            var list = new List<(Vector3, string)>();
            if (Enum.TryParse<ToolType>(category, true, out var tool) || category == "tools")
            {
                foreach (var pick in UnityEngine.Object.FindObjectsByType<ToolPickup>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if (!pick._isCollected && (category == "tools" || pick.Tool == tool)) list.Add((pick.transform.position, pick.Tool.ToString()));
                foreach (var slot in UnityEngine.Object.FindObjectsByType<ToolPurchaseSlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if (!slot._isPurchased && (category == "tools" || slot.Tool == tool)) list.Add((slot.transform.position, slot.Tool + " (shop)"));
                return list;
            }
            switch (category)
            {
                case "chests":
                    foreach (var kv in world._chests) if (kv.Value != null && !kv.Value._isOpen) list.Add((kv.Value.transform.position, "Chest"));
                    return list;
                case "coins":
                    foreach (var kv in world._coinPiles) if (kv.Value != null && !CoinCollected(kv.Value)) list.Add((kv.Value.transform.position, "Coins"));
                    return list;
                case "targets":
                    foreach (var kv in world._shatterableTargets) if (kv.Value != null && !kv.Value.IsShattered) list.Add((kv.Value.transform.position, "Target"));
                    return list;
                case "collectables":
                    foreach (var c in UnityEngine.Object.FindObjectsByType<Collectable>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        if (!c.IsCollected) list.Add((c.transform.position, "Collectable"));
                    return list;
                case "fields":
                    foreach (var f in world.Fields)
                        if (f != null && !f.IsComplete && f.Total > f.Collected) list.Add((f.transform.position, $"Field ({f.Total - f.Collected:N0} to sell)"));
                    return list;
                case "robots":
                    foreach (var r in world.Robots) if (r != null && !r.IsPurchased) list.Add((r.transform.position, "Robot for sale"));
                    return list;
            }
            return null;
        }

        private static int _coinOffset = -1;
        private static unsafe bool CoinCollected(CoinPile pile)
        {
            if (_coinOffset < 0)
                _coinOffset = (int)Il2CppInterop.Runtime.IL2CPP.il2cpp_field_get_offset(Il2CppInterop.Runtime.IL2CPP.GetIl2CppField(
                    Il2CppInterop.Runtime.Il2CppClassPointerStore<CoinPile>.NativeClassPtr, "<IsCollected>k__BackingField"));
            return *((byte*)pile.Pointer + _coinOffset) != 0;
        }

        private static void Rescan()
        {
            if (Time.unscaledTime < _nextScan || _categories.Count == 0) return;
            _nextScan = Time.unscaledTime + 2f;
            foreach (var cat in _categories)
            {
                List<(Vector3, string)> now;
                try { now = Scan(cat) ?? new List<(Vector3, string)>(); }
                catch (Exception e) { Plugin.Log.LogWarning($"Waypoints ({cat}): {e.Message}"); continue; }
                // Drop the ones that are done, update labels, add new ones (one beam per spot).
                for (int i = _points.Count - 1; i >= 0; i--)
                {
                    var p = _points[i];
                    if (p.Category != cat) continue;
                    int match = now.FindIndex(x => (x.Item1 - p.Pos).sqrMagnitude < 1f);
                    if (match < 0)
                    {
                        if (p.Beam != null) UnityEngine.Object.Destroy(p.Beam);
                        _points.RemoveAt(i);
                        continue;
                    }
                    p.Label = now[match].Item2;
                }
                foreach (var (pos, label) in now)
                {
                    bool have = false;
                    foreach (var p in _points) if ((p.Pos - pos).sqrMagnitude < 1f) { have = true; break; }
                    if (!have) _points.Add(new Point { Pos = pos, Label = label, Category = cat });
                }
            }
        }

        public static void Tick()
        {
            Rescan();
            if (_points.Count == 0) return;
            bool show = Plugin.ShowWaypoints.Value;
            var me = Players.Avatars.LocalPlayer();
            var mePos = me != null ? me.transform.position : (Vector3?)null;
            for (int i = _points.Count - 1; i >= 0; i--)
            {
                var p = _points[i];
                // A plain waypoint goes when you reach it; a live one when the thing is done (the rescan).
                if (p.Category == null && mePos.HasValue && (mePos.Value - p.Pos).sqrMagnitude < ReachedDistance * ReachedDistance)
                {
                    if (p.Beam != null) UnityEngine.Object.Destroy(p.Beam);
                    _points.RemoveAt(i);
                    Plugin.Log.LogInfo($"Waypoint reached: {p.Label}");
                    continue;
                }
                if (show && p.Beam == null) p.Beam = MakeBeam(p.Pos);
                else if (!show && p.Beam != null) { UnityEngine.Object.Destroy(p.Beam); p.Beam = null; }
            }
        }

        private static GameObject MakeBeam(Vector3 pos)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = "QCoop waypoint";
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            go.transform.position = pos + Vector3.up * 150f;
            go.transform.localScale = new Vector3(0.5f, 150f, 0.5f);      // 300 m tall
            var mr = go.GetComponent<Renderer>();
            if (mr != null)
            {
                mr.material = BeamMaterial();
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            return go;
        }

        private static Material BeamMaterial()
        {
            if (_beamMaterial != null) return _beamMaterial;
            var color = new Color(1f, 0.85f, 0.1f);
            var sh = Shader.Find("Universal Render Pipeline/Unlit");
            _beamMaterial = sh != null ? new Material(sh) : new Material(Players.Avatars.BaseMaterial());
            _beamMaterial.color = color;
            if (_beamMaterial.HasProperty("_BaseColor")) _beamMaterial.SetColor("_BaseColor", color);
            if (_beamMaterial.HasProperty("_EmissionColor")) _beamMaterial.SetColor("_EmissionColor", color * 2f);
            return _beamMaterial;
        }

        public static void OnGUI()
        {
            if (_points.Count == 0 || !Plugin.ShowWaypoints.Value) return;
            var cam = Game.Camera;
            if (cam == null) return;
            _style ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 18, fontStyle = FontStyle.Bold };
            float k = Lobby.Scale;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(k, k, 1f));
            float w = Screen.width / k, h = Screen.height / k;
            foreach (var p in _points)
            {
                var sp = cam.WorldToScreenPoint(p.Pos + Vector3.up * 1.5f);
                float dist = Vector3.Distance(cam.transform.position, p.Pos);
                float x = sp.x / k, y = (Screen.height - sp.y) / k;
                bool onScreen = sp.z > 0f && x > 40f && x < w - 40f && y > 30f && y < h - 30f;
                string text = $"{p.Label}  {dist:0} m";
                if (!onScreen)
                {
                    // Off-screen or behind: pin to the edge in the direction of the spot.
                    var dir = new Vector2(x - w / 2f, y - h / 2f);
                    if (sp.z <= 0f) dir = -dir;
                    if (dir.sqrMagnitude < 1f) dir = Vector2.down;
                    float scale = Mathf.Min((w / 2f - 120f) / Mathf.Max(1f, Mathf.Abs(dir.x)), (h / 2f - 30f) / Mathf.Max(1f, Mathf.Abs(dir.y)));
                    x = w / 2f + dir.x * scale;
                    y = h / 2f + dir.y * scale;
                    string arrow = Mathf.Abs(dir.x) > Mathf.Abs(dir.y) ? (dir.x > 0 ? "▶" : "◀") : (dir.y > 0 ? "▼" : "▲");
                    text = $"{arrow} {text}";
                }
                var rect = new Rect(x - 150f, y - 14f, 300f, 28f);
                GUI.color = Color.black; GUI.Label(new Rect(rect.x + 1, rect.y + 1, rect.width, rect.height), text, _style);
                GUI.color = new Color(1f, 0.9f, 0.3f); GUI.Label(rect, text, _style);
            }
            GUI.color = Color.white;
            GUI.matrix = Matrix4x4.identity;
        }
    }
}
