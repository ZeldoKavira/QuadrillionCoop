using UnityEngine;
using UnityEngine.InputSystem;

namespace QCoop.UI
{
    // The game's build strips IMGUI's text editing (GUI.TextField throws "Method unstripping failed"), so this is a
    // minimal replacement: click the box to focus it, type, Enter/Esc or a click elsewhere to finish. Keys are read
    // from the Input System in Update; covers letters, digits and . : - _ space.
    internal sealed class TextBox
    {
        public string Text;
        public readonly int Max;
        public bool Focused { get; private set; }
        private static TextBox _focused;

        public TextBox(string text, int max) { Text = text ?? ""; Max = max; }

        public static bool AnyFocused => _focused != null;

        public void Draw(Rect r)
        {
            bool caret = Focused && (int)(Time.unscaledTime * 2f) % 2 == 0;
            if (GUI.Button(r, (Text.Length == 0 && !Focused ? " " : Text) + (caret ? "|" : (Focused ? " " : ""))))
                Focus();
        }

        public void Focus()
        {
            if (_focused != null) _focused.Focused = false;
            _focused = this;
            Focused = true;
        }

        public static void Blur()
        {
            if (_focused != null) _focused.Focused = false;
            _focused = null;
        }

        // Call once per frame (Update).
        public static void Tick()
        {
            var tb = _focused;
            var kb = Keyboard.current;
            if (tb == null || kb == null) return;
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame || kb.escapeKey.wasPressedThisFrame) { Blur(); return; }
            if (kb.backspaceKey.wasPressedThisFrame && tb.Text.Length > 0) { tb.Text = tb.Text.Substring(0, tb.Text.Length - 1); return; }
            bool shift = kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed;
            for (var k = Key.A; k <= Key.Z; k++)
                if (kb[k].wasPressedThisFrame) Add(tb, (char)((shift ? 'A' : 'a') + (k - Key.A)));
            for (var k = Key.Digit1; k <= Key.Digit0; k++)
                if (kb[k].wasPressedThisFrame) Add(tb, k == Key.Digit0 ? '0' : (char)('1' + (k - Key.Digit1)));
            for (var k = Key.Numpad0; k <= Key.Numpad9; k++)
                if (kb[k].wasPressedThisFrame) Add(tb, (char)('0' + (k - Key.Numpad0)));
            if (kb.periodKey.wasPressedThisFrame || kb.numpadPeriodKey.wasPressedThisFrame) Add(tb, '.');
            if (kb.semicolonKey.wasPressedThisFrame && shift) Add(tb, ':');
            if (kb.minusKey.wasPressedThisFrame) Add(tb, shift ? '_' : '-');
            if (kb.spaceKey.wasPressedThisFrame) Add(tb, ' ');
        }

        private static void Add(TextBox tb, char c)
        {
            if (tb.Text.Length < tb.Max) tb.Text += c;
        }
    }
}
