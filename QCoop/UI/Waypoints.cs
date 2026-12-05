using System;
using System.Collections.Generic;
using System.IO;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.UI
{
    // Waypoints: a tall light beam at a spot plus an on-screen marker with name and distance (pinned to the screen edge
    // when the spot is off-screen or behind you). Shared with the other players. A waypoint goes away when you get
    // within a few metres of it. Set with the "find" / "waypoint" dev commands. Hidden unless ShowWaypoints is on
    // (WaypointKey, F10, toggles it).
    internal static class Waypoints
    {
        private sealed class Point { public Vector3 Pos; public string Label; public GameObject Beam; }

        private static readonly List<Point> _points = new List<Point>();
        private static GUIStyle _style;
        private static Material _beamMaterial;
        private const float ReachedDistance = 6f;

        public static int Count => _points.Count;

        // Hot reload: hand the list to the next copy (its beams are rebuilt by Tick).
        private const string HandoverKey = "qcoop.waypoints";

        public static void SaveForReload()
        {
            var list = new List<(Vector3, string)>();
            foreach (var p in _points) list.Add((p.Pos, p.Label));
            AppDomain.CurrentDomain.SetData(HandoverKey, list);
        }

        public static void RestoreAfterReload()
        {
            if (AppDomain.CurrentDomain.GetData(HandoverKey) is List<(Vector3, string)> list)
                foreach (var (pos, label) in list) _points.Add(new Point { Pos = pos, Label = label });
            AppDomain.CurrentDomain.SetData(HandoverKey, null);
        }

        public static void Add(Vector3 pos, string label, bool share = true)
        {
            foreach (var p in _points) if ((p.Pos - pos).sqrMagnitude < 1f) return;
            _points.Add(new Point { Pos = pos, Label = label });
            Plugin.Log.LogInfo($"Waypoint: {label} at {pos.ToString("F0")}");
            if (share) Send(w => { w.Write((byte)0); w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); w.Write(label); });
        }

        public static void Clear(bool share = true)
        {
            foreach (var p in _points) if (p.Beam != null) UnityEngine.Object.Destroy(p.Beam);
            _points.Clear();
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
            if (r.ReadByte() == 1) { Clear(share: false); return; }
            var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            Add(pos, r.ReadString(), share: false);
        }

        public static void Tick()
        {
            if (_points.Count == 0) return;
            bool show = Plugin.ShowWaypoints.Value;
            var me = Players.Avatars.LocalPlayer();
            var mePos = me != null ? me.transform.position : (Vector3?)null;
            for (int i = _points.Count - 1; i >= 0; i--)
            {
                var p = _points[i];
                if (mePos.HasValue && (mePos.Value - p.Pos).sqrMagnitude < ReachedDistance * ReachedDistance)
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
