using UnityEngine;

namespace QCoop.UI
{
    // A short message at the top of the screen: update progress from the updater (HotReloader.Hooks.State["qcoop.update"])
    // and anything else worth a glance. Shown for a few seconds.
    internal sealed class Toast
    {
        private string _text;
        private float _until;
        private string _lastUpdate;
        private GUIStyle _style;

        public void Show(string text, float seconds = 5f)
        {
            _text = text;
            _until = Time.unscaledTime + seconds;
        }

        private float _askedUntil;

        // The player pressed the update key: report the result even if it's "up to date".
        public void Asked()
        {
            _askedUntil = Time.unscaledTime + 30f;
            Show("Co-op mod: checking for updates...", 10f);
        }

        // Pops up what the updater reports; periodic "up to date" results stay quiet.
        public void Watch()
        {
            if (!HotReloader.Hooks.State.TryGetValue("qcoop.update", out var u) || u == _lastUpdate) return;
            bool first = _lastUpdate == null;
            _lastUpdate = u;
            // Right after a hot reload the new copy of the mod sees the updater's "updated to ..." first: show that.
            if (first && !u.StartsWith("updated to")) return;
            if (u == "checking...") return;
            if (u.StartsWith("up to date") && Time.unscaledTime > _askedUntil) return;
            _askedUntil = 0f;
            Show("Co-op mod: " + u, u.StartsWith("downloading") ? 10f : 6f);
        }

        public void OnGUI()
        {
            if (_text == null || Time.unscaledTime > _until) return;
            float k = Lobby.Scale;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(k, k, 1f));
            _style ??= new GUIStyle(GUI.skin.box) { fontSize = 16, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            float w = 560f, x = Screen.width / k / 2f - w / 2f;
            var r = new Rect(x, 14f, w, 34f);
            GUI.Box(r, "");
            GUI.Box(r, _text, _style);
            GUI.matrix = Matrix4x4.identity;
        }
    }
}
