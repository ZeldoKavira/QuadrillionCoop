using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace QCoop.Net
{
    // LAN discovery: a host broadcasts "QCOOP|<proto>|<name>|<port>|<players>" on UDP every second; the lobby listens and
    // lists hosts heard in the last 5 seconds.
    internal sealed class Discovery : IDisposable
    {
        public sealed class Host
        {
            public string Name;
            public IPAddress Address;
            public int Port;
            public int Players;
            public DateTime Seen;
        }

        private const string Magic = "QCOOP";
        private UdpClient _listen;
        private UdpClient _send;
        private readonly ConcurrentDictionary<string, Host> _hosts = new ConcurrentDictionary<string, Host>();
        private DateTime _nextBeacon;
        private volatile bool _disposed;

        public void StartListening()
        {
            if (_listen != null) return;
            try
            {
                var u = new UdpClient { ExclusiveAddressUse = false };
                u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                u.Client.Bind(new IPEndPoint(IPAddress.Any, Protocol.DiscoveryPort));
                _listen = u;
                new Thread(ListenLoop) { IsBackground = true, Name = "QCoop discovery" }.Start();
            }
            catch (Exception e) { Plugin.Log.LogWarning($"LAN discovery unavailable: {e.Message}"); }
        }

        private void ListenLoop()
        {
            var from = new IPEndPoint(IPAddress.Any, 0);
            while (!_disposed)
            {
                try
                {
                    var data = _listen.Receive(ref from);
                    var parts = Encoding.UTF8.GetString(data).Split('|');
                    if (parts.Length < 5 || parts[0] != Magic || parts[1] != Protocol.Version.ToString()) continue;
                    int port = int.Parse(parts[3]);
                    var key = $"{from.Address}:{port}";
                    _hosts[key] = new Host { Name = parts[2], Address = from.Address, Port = port, Players = int.Parse(parts[4]), Seen = DateTime.UtcNow };
                }
                catch (Exception) { if (_disposed) return; }
            }
        }

        public List<Host> Hosts => _hosts.Values.Where(h => DateTime.UtcNow - h.Seen < TimeSpan.FromSeconds(5)).OrderBy(h => h.Name).ToList();

        // Call every frame while hosting.
        public void Beacon(string name, int port, int players)
        {
            if (DateTime.UtcNow < _nextBeacon) return;
            _nextBeacon = DateTime.UtcNow.AddSeconds(1);
            try
            {
                _send ??= new UdpClient { EnableBroadcast = true };
                var msg = Encoding.UTF8.GetBytes($"{Magic}|{Protocol.Version}|{name.Replace("|", "")}|{port}|{players}");
                _send.Send(msg, msg.Length, new IPEndPoint(IPAddress.Broadcast, Protocol.DiscoveryPort));
                // Also loopback, so a second copy of the game on this PC sees us even without a LAN broadcast route.
                _send.Send(msg, msg.Length, new IPEndPoint(IPAddress.Loopback, Protocol.DiscoveryPort));
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            _disposed = true;
            try { _listen?.Close(); } catch { }
            try { _send?.Close(); } catch { }
        }
    }
}
