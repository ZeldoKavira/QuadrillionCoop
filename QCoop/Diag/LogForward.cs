using System.Collections.Concurrent;
using System.Collections.Generic;
using BepInEx.Logging;

namespace QCoop.Diag
{
    // A client sends its log to the host's log, so the host's LogOutput.log shows both games: everything the mod,
    // updater and hot reloader log (not debug), and warnings/errors from anything else in the game. Shown on the host
    // as "[from <name>] ...".
    internal sealed class LogForward : ILogListener
    {
        private static readonly ConcurrentQueue<string> _pending = new ConcurrentQueue<string>();
        private static readonly HashSet<string> Ours = new HashSet<string> { Plugin.NAME, "QCoop Updater", "Hot Reloader" };

        public LogLevel LogLevelFilter => LogLevel.All;

        public void LogEvent(object sender, LogEventArgs e)
        {
            if (!Sync.Coop.IsClient || _pending.Count > 1000) return;
            string source = e.Source?.SourceName ?? "?";
            bool ours = Ours.Contains(source);
            bool problem = (e.Level & (LogLevel.Error | LogLevel.Fatal | LogLevel.Warning)) != 0;
            if (ours ? (e.Level & LogLevel.Debug) != 0 : !problem) return;
            string text = e.Data?.ToString() ?? "";
            if (text.Length > 4000) text = text.Substring(0, 4000) + "...";
            _pending.Enqueue($"[{e.Level}:{source}] {text}");
        }

        public void Dispose() { }

        // Main thread, client: send what's queued (a few dozen lines a frame at most).
        public static void Flush(Net.Session s)
        {
            if (s.Role != Net.Session.Mode.Client) { while (_pending.TryDequeue(out _)) { } return; }
            for (int i = 0; i < 50 && _pending.TryDequeue(out var line); i++)
                s.SendGame(w => { w.Write((byte)Sync.GameKind.Log); w.Write(line); });
        }
    }
}
