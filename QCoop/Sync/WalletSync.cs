using System;
using System.Collections.Generic;
using System.IO;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // One shared balance, owned by the host: coins, and the inventory's keys and mandragoras (Stat != 0).
    //
    // Coins change through many paths (selling, luck procs, chests, coin piles, purchases, upgrades), several inlined,
    // so instead of hooking each one we watch Inventory.Coins every frame:
    //   host:   broadcasts its balance when it changes (max 10/s), with the last delta seq it applied per client.
    //   client: any change it didn't make itself is a local earn/spend -> sent to the host as a numbered delta;
    //           when a balance arrives, local = host balance + our deltas the host hasn't applied yet.
    internal sealed class WalletSync
    {
        private double _known = double.NaN;      // what we last saw / set
        private double _lastBroadcast = double.NaN;
        private float _nextBroadcast;
        private bool _dirty;
        private bool _merged;      // keys/mandragoras: first balance keeps the higher of the two counts

        // client
        private int _seq;
        private readonly List<(int seq, double delta)> _pending = new List<(int, double)>();

        // host
        private readonly Dictionary<byte, int> _acked = new Dictionary<byte, int>();

        public readonly byte Stat;                  // 0 = coins (own message kinds, as before), else StatDelta/StatBalance
        private readonly Func<Inventory, double> _get;
        private readonly Action<Inventory, double> _set;

        public WalletSync() : this(0, inv => inv.Coins.Value, (inv, v) => inv.Coins.Value = (float)v) { }

        public WalletSync(byte stat, Func<Inventory, double> get, Action<Inventory, double> set)
        {
            Stat = stat; _get = get; _set = set;
        }

        // Inventory counters as shared balances (whole numbers).
        public static WalletSync Keys() => new WalletSync(1, inv => inv.Keys.Value, (inv, v) => inv.Keys.Value = (int)Math.Round(v));
        public static WalletSync Souls() => new WalletSync(3, inv => inv.UltimatePoints.Value, (inv, v) => inv.UltimatePoints.Value = (int)Math.Round(v));
        public static WalletSync Mandragoras() => new WalletSync(2, inv => inv.Mandragoras.Value, (inv, v) => inv.Mandragoras.Value = (int)Math.Round(v));

        private sealed class Value
        {
            private readonly WalletSync _w; private readonly Inventory _inv;
            public Value(WalletSync w, Inventory inv) { _w = w; _inv = inv; }
            public double Get() => _w._get(_inv);
            public void Set(double v) => _w._set(_inv, v);
        }

        private Value Coins()
        {
            var inv = Game.World?.Inventory;
            return inv == null ? null : new Value(this, inv);
        }

        private string Name => Stat == 1 ? "keys" : Stat == 2 ? "mandragoras" : Stat == 3 ? "souls" : "coins";

        private void Header(System.IO.BinaryWriter w, GameKind coinKind, GameKind statKind)
        {
            if (Stat == 0) w.Write((byte)coinKind);
            else { w.Write((byte)statKind); w.Write(Stat); }
        }

        public void Reset()
        {
            _known = _lastBroadcast = double.NaN;
            _merged = false;
            _pending.Clear();
            _acked.Clear();
        }

        public void Tick(Net.Session s)
        {
            var coins = Coins();
            if (coins == null) return;
            double cur = coins.Get();
            if (double.IsNaN(_known)) _known = cur;

            if (s.Role == Net.Session.Mode.Client)
            {
                double delta = cur - _known;
                if (Math.Abs(delta) > 1e-4)
                {
                    int seq = ++_seq;
                    _pending.Add((seq, delta));
                    s.SendGame(w => { Header(w, GameKind.CoinDelta, GameKind.StatDelta); w.Write(seq); w.Write(delta); });
                    if (Stat != 0) Plugin.Log.LogInfo($"[{Name}] sent {delta:+0;-0} (now {cur})");
                }
                _known = cur;
            }
            else
            {
                if (cur != _lastBroadcast) _dirty = true;
                _known = cur;
                if (_dirty && Time.unscaledTime >= _nextBroadcast)
                {
                    _dirty = false;
                    _nextBroadcast = Time.unscaledTime + 0.1f;
                    _lastBroadcast = cur;
                    s.SendGame(w =>
                    {
                        Header(w, GameKind.Balance, GameKind.StatBalance);
                        w.Write(cur);
                        w.Write((byte)_acked.Count);
                        foreach (var (id, seq) in _acked) { w.Write(id); w.Write(seq); }
                    });
                }
            }
        }

        // host: a client earned or spent
        public void OnDelta(byte from, BinaryReader r)
        {
            int seq = r.ReadInt32();
            double delta = r.ReadDouble();
            var coins = Coins();
            if (coins == null) return;
            double before = coins.Get();
            coins.Set(Math.Max(0.0, before + delta));
            _known = coins.Get();
            if (Stat != 0) Plugin.Log.LogInfo($"[{Name}] player {from} {delta:+0;-0}: {before} -> {_known}");
            _acked[from] = seq;
            _dirty = true;
        }

        // client: the host's balance
        public void OnBalance(byte localId, BinaryReader r)
        {
            double host = r.ReadDouble();
            int n = r.ReadByte();
            int acked = 0;
            for (int i = 0; i < n; i++)
            {
                byte id = r.ReadByte();
                int seq = r.ReadInt32();
                if (id == localId) acked = seq;
            }
            _pending.RemoveAll(p => p.seq <= acked);
            double target = host;
            foreach (var p in _pending) target += p.delta;
            var coins = Coins();
            if (coins == null) return;
            if (!_merged)
            {
                _merged = true;
                // Before this version each player had their own keys/mandragoras: keep the higher count. Our surplus
                // goes to the host as an ordinary delta on the next tick.
                if (Stat != 0 && coins.Get() > target + 1e-4) { _known = target; return; }
            }
            if (Math.Abs(coins.Get() - target) > 1e-4)
            {
                if (Stat != 0) Plugin.Log.LogInfo($"[{Name}] host count {target} (was {coins.Get()})");
                coins.Set(Math.Max(0.0, target));
            }
            _known = coins.Get();
        }
    }
}
