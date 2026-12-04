using System.Collections.Generic;
using System.Linq;
using QCoop.Net;
using UnityEngine;

namespace QCoop.UI
{
    // IMGUI lobby window (toggle with the lobby key, F8 by default): host, join a LAN game or an IP, see who's on,
    // and a small chat for checking the connection.
    internal sealed class Lobby
    {
        public bool Visible;

        private readonly TextBox _ip = new TextBox("", 64);
        private readonly TextBox _chat = new TextBox("", 120);
        private TextBox _name;
        private readonly List<string> _log = new List<string>();
        private Rect _rect = new Rect(40, 80, 420, 400);
        private CursorLockMode _prevLock;
        private bool _prevVisible;

        public void AddLine(string line)
        {
            _log.Add(line);
            if (_log.Count > 8) _log.RemoveAt(0);
        }

        public void Toggle()
        {
            Visible = !Visible;
            TextBox.Blur();
            if (Visible) { _prevLock = Cursor.lockState; _prevVisible = Cursor.visible; }
            else { Cursor.lockState = _prevLock; Cursor.visible = _prevVisible; }
        }

        public void LateUpdate()
        {
            if (!Visible) return;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        // IMGUI draws at 1080p size; scale up on bigger screens.
        public static float Scale => Mathf.Max(1f, Screen.height / 960f);

        public void OnGUI(Plugin.State st)
        {
            if (!Visible) return;
            float k = Scale;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(k, k, 1f));
            _rect.x = Screen.width / k - _rect.width - 40f;     // right side, clear of the game's menu buttons
            float x = _rect.x, y = _rect.y, w = _rect.width;
            GUI.Box(_rect, "");
            GUI.Box(_rect, "");
            GUI.Box(_rect, "");
            GUI.Label(new Rect(x + 10, y + 6, w - 20, 22), $"Quadrillion Co-op {Plugin.VERSION}   ({Plugin.LobbyKey.Value} to close, {Plugin.UpdateKey.Value} to update)");
            if (HotReloader.Hooks.State.TryGetValue("qcoop.update", out var upd))
                { GUI.Box(new Rect(x, _rect.y + _rect.height + 4, w, 26), ""); GUI.Label(new Rect(x + 10, _rect.y + _rect.height + 6, w - 20, 22), "Updates: " + upd); }
            y += 32;

            GUI.Label(new Rect(x + 10, y, 60, 22), "Name");
            _name ??= new TextBox(Plugin.PlayerName.Value, 24);
            _name.Draw(new Rect(x + 70, y, 200, 22));
            if (!_name.Focused && _name.Text.Trim().Length > 0 && _name.Text != Plugin.PlayerName.Value) Plugin.PlayerName.Value = _name.Text.Trim();
            y += 30;

            var s = st.Session;
            if (s == null)
            {
                if (GUI.Button(new Rect(x + 10, y, 190, 26), $"Host on port {Plugin.Port.Value}")) { TextBox.Blur(); st.Host(); }
                y += 36;
                GUI.Label(new Rect(x + 10, y, w - 20, 22), "Games on your network:");
                y += 24;
                var hosts = st.Discovery.Hosts;
                if (hosts.Count == 0) { GUI.Label(new Rect(x + 20, y, w - 30, 22), "(none found yet)"); y += 24; }
                foreach (var h in hosts.Take(5))
                {
                    GUI.Label(new Rect(x + 20, y, 260, 22), $"{h.Name}  [{h.Address}]  {h.Players + 1} playing");
                    if (GUI.Button(new Rect(x + w - 90, y, 80, 22), "Join")) { TextBox.Blur(); st.Join(h.Address.ToString(), h.Port); }
                    y += 26;
                }
                y += 6;
                GUI.Label(new Rect(x + 10, y, 60, 22), "IP");
                _ip.Draw(new Rect(x + 70, y, 200, 22));
                if (GUI.Button(new Rect(x + w - 90, y, 80, 22), "Join IP") && _ip.Text.Trim().Length > 0)
                {
                    TextBox.Blur();
                    var parts = _ip.Text.Trim().Split(':');
                    int port = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : Plugin.Port.Value;
                    st.Join(parts[0], port);
                }
                y += 32;
                if (!string.IsNullOrEmpty(st.LastStatus)) { GUI.Label(new Rect(x + 10, y, w - 20, 40), st.LastStatus); y += 40; }
            }
            else
            {
                GUI.Label(new Rect(x + 10, y, w - 20, 22), s.Status);
                y += 22;
                if (Sync.Coop.PhaseText.Length > 0) { GUI.Label(new Rect(x + 10, y, w - 20, 22), Sync.Coop.PhaseText); y += 22; }
                GUI.Label(new Rect(x + 10, y, w - 20, 22), $"carrots {Sync.CarrotSync.Sent}/{Sync.CarrotSync.Received}  loose {Sync.LooseCarrots.Sent}/{Sync.LooseCarrots.Applied}  world {Sync.WorldState.Sent}/{Sync.WorldState.Applied}  (sent/received)");
                y += 26;
                GUI.Label(new Rect(x + 20, y, w - 30, 22), $"{s.LocalName} (you, player {s.LocalId})");
                y += 22;
                foreach (var (id, name) in s.Players)
                {
                    string ping = s.PingMs.TryGetValue(id, out var ms) ? $"{ms} ms" : "";
                    GUI.Label(new Rect(x + 20, y, w - 30, 22), $"{name} (player {id})  {ping}");
                    y += 22;
                }
                y += 6;
                if (GUI.Button(new Rect(x + 10, y, 120, 24), s.Role == Session.Mode.Host ? "Stop hosting" : "Leave")) st.Leave("You left");
                y += 34;
            }

            // Chat
            float chatTop = _rect.y + _rect.height - 30 - 8 * 20;
            for (int i = 0; i < _log.Count; i++)
                GUI.Label(new Rect(x + 10, chatTop + i * 20, w - 20, 20), _log[i]);
            if (s != null)
            {
                _chat.Draw(new Rect(x + 10, _rect.y + _rect.height - 28, w - 100, 22));
                if (GUI.Button(new Rect(x + w - 85, _rect.y + _rect.height - 28, 75, 22), "Say") && _chat.Text.Trim().Length > 0)
                {
                    s.SendChat(_chat.Text.Trim());
                    AddLine($"{s.LocalName}: {_chat.Text.Trim()}");
                    _chat.Text = "";
                }
            }
            GUI.matrix = Matrix4x4.identity;
        }
    }
}
