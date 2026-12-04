using System;
using System.Collections.Generic;
using System.IO;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Sync
{
    // One shared coin balance, owned by the host.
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

        // client
        private int _seq;
        private readonly List<(int seq, double delta)> _pending = new List<(int, double)>();

        // host
        private readonly Dictionary<byte, int> _acked = new Dictionary<byte, int>();

        private static StatFloat Coins()
        {
            var inv = Game.World?.Inventory;
            return inv == null ? null : inv.Coins;
        }

        public void Reset()
        {
            _known = _lastBroadcast = double.NaN;
            _pending.Clear();
            _acked.Clear();
        }

        public void Tick(Net.Session s)
        {
            var coins = Coins();
            if (coins == null) return;
            double cur = coins.Value;
            if (double.IsNaN(_known)) _known = cur;

            if (s.Role == Net.Session.Mode.Client)
            {
                double delta = cur - _known;
                if (Math.Abs(delta) > 1e-4)
                {
                    int seq = ++_seq;
                    _pending.Add((seq, delta));
                    s.SendGame(w => { w.Write((byte)GameKind.CoinDelta); w.Write(seq); w.Write(delta); });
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
                        w.Write((byte)GameKind.Balance);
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
            double v = Math.Max(0.0, coins.Value + delta);
            coins.Value = (float)v;
            _known = coins.Value;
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
            if (Math.Abs(coins.Value - target) > 1e-4) coins.Value = (float)Math.Max(0.0, target);
            _known = coins.Value;
        }
    }
}
