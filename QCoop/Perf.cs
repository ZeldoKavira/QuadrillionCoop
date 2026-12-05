using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

namespace QCoop
{
    // Where the mod spends frame time. Every 30 s logs one "[perf]" line: frame times, how much of each frame was the
    // mod's, slow frames and what the mod did in them, garbage collections, and the costliest parts.
    internal static class Perf
    {
        private sealed class Stat { public double Total, Max; public int Calls; }

        private static readonly Dictionary<string, Stat> _stats = new Dictionary<string, Stat>();
        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
        private static long _frameStart;
        private static double _modThisFrame, _modTotal, _modMax, _frameTotal, _frameMax, _modInSlow;
        private static int _frames, _slow;
        private static float _windowStart = -1f;
        private static int _gcNet, _gcIl2;
        private static string _slowWhat = "";

        public static long Now() => Stopwatch.GetTimestamp();

        public static void Add(string name, long start)
        {
            double ms = (Stopwatch.GetTimestamp() - start) * TickMs;
            if (!_stats.TryGetValue(name, out var s)) _stats[name] = s = new Stat();
            s.Total += ms; s.Calls++;
            if (ms > s.Max) s.Max = ms;
        }

        public static void BeginUpdate() => _frameStart = Stopwatch.GetTimestamp();

        // Called at the end of the mod's Update: frame bookkeeping for the frame that just ended.
        public static void EndUpdate()
        {
            _modThisFrame += (Stopwatch.GetTimestamp() - _frameStart) * TickMs;
            float dt = Time.unscaledDeltaTime * 1000f;
            if (_windowStart < 0f) { Reset(); return; }
            _frames++;
            _frameTotal += dt;
            if (dt > _frameMax) _frameMax = dt;
            _modTotal += _modThisFrame;
            if (_modThisFrame > _modMax) _modMax = _modThisFrame;
            if (dt > 40f)
            {
                _slow++;
                _modInSlow += _modThisFrame;
                if (_slowWhat.Length < 300) _slowWhat += $" {dt:0}ms(mod {_modThisFrame:0.0})";
            }
            _modThisFrame = 0;
            if (Time.unscaledTime - _windowStart < 30f) return;

            int gcNet = System.GC.CollectionCount(0) - _gcNet;
            int gcIl2 = Il2CppSystem.GC.CollectionCount(0) - _gcIl2;
            var top = _stats.OrderByDescending(kv => kv.Value.Total).Take(8)
                .Select(kv => $"{kv.Key} {kv.Value.Total / _frames:0.00}ms/f max {kv.Value.Max:0.0} x{kv.Value.Calls}");
            Plugin.Log.LogInfo($"[perf] {_frames} frames avg {_frameTotal / _frames:0.0} ms worst {_frameMax:0} | mod avg {_modTotal / _frames:0.00} ms worst {_modMax:0.0} | " +
                               $"slow(>40ms) {_slow}{_slowWhat} | GC net {gcNet} il2cpp {gcIl2} | {string.Join(", ", top)}");
            Reset();
        }

        // Time spent in the mod outside Update (hooks, OnGUI) counts toward the frame it happened in.
        public static void AddFrame(long start) => _modThisFrame += (Stopwatch.GetTimestamp() - start) * TickMs;

        private static void Reset()
        {
            _windowStart = Time.unscaledTime;
            _stats.Clear();
            _frames = _slow = 0;
            _modTotal = _modMax = _frameTotal = _frameMax = _modInSlow = 0;
            _slowWhat = "";
            _gcNet = System.GC.CollectionCount(0);
            _gcIl2 = Il2CppSystem.GC.CollectionCount(0);
        }
    }
}
