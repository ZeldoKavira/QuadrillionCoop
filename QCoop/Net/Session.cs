using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace QCoop.Net
{
    // Star topology over TCP: the host accepts clients and relays player messages between them. Host is player 0,
    // clients get 1..N. All game-facing work happens in Tick() on the main thread.
    internal sealed class Session
    {
        public enum Mode { Host, Client }

        public readonly Mode Role;
        public string RemoteHost { get; private set; }     // client: where we connected
        public int Port => _port;
        public byte LocalId { get; private set; }
        public string LocalName { get; }
        public bool Connected => Role == Mode.Host || (_server != null && !_server.Closed && _server.Welcomed);
        public string Status { get; private set; } = "";
        public readonly Dictionary<byte, string> Players = new Dictionary<byte, string>();   // everyone but us
        public readonly Dictionary<byte, int> PingMs = new Dictionary<byte, int>();

        public event Action<byte, string> PlayerJoined;
        public event Action<byte> PlayerLeft;
        public event Action<byte, BinaryReader> PlayerStateReceived;
        public event Action<byte, BinaryReader> GameMessageReceived;
        public event Action<byte, string> ChatReceived;
        public event Action<string> Ended;

        private readonly ConcurrentQueue<Packet> _inbox = new ConcurrentQueue<Packet>();
        private readonly ConcurrentQueue<(Peer, string)> _closed = new ConcurrentQueue<(Peer, string)>();
        private readonly List<Peer> _clients = new List<Peer>();       // host only
        private Peer _server;                                           // client only
        private TcpListener _listener;
        private readonly int _port;
        private byte _nextId = 1;
        private float _nextPing;
        private bool _ended;

        private Session(Mode role, string localName, int port)
        {
            Role = role;
            LocalName = localName;
            _port = port;
        }

        public static Session StartHost(string name, int port)
        {
            var s = new Session(Mode.Host, name, port) { LocalId = Protocol.HostId };
            s._listener = new TcpListener(IPAddress.Any, port);
            s._listener.Start();
            new Thread(s.AcceptLoop) { IsBackground = true, Name = "QCoop accept" }.Start();
            s.Status = $"Hosting on port {port}";
            return s;
        }

        public static Session Join(string name, string host, int port)
        {
            var s = new Session(Mode.Client, name, port) { Status = $"Connecting to {host}:{port}...", RemoteHost = host };
            new Thread(() => s.ConnectLoop(host, port)) { IsBackground = true, Name = "QCoop connect" }.Start();
            return s;
        }

        private volatile bool _detached;

        private void AcceptLoop()
        {
            try
            {
                while (!_detached && !_ended)
                {
                    // Pending() instead of a blocking accept, so Detach() can hand the listener on without closing it.
                    if (!_listener.Pending()) { Thread.Sleep(50); continue; }
                    var tcp = _listener.AcceptTcpClient();
                    var peer = new Peer(tcp, _inbox, OnPeerClosed);
                    lock (_clients) _clients.Add(peer);
                }
            }
            catch (Exception) { /* listener stopped */ }
        }

        // ---- hot reload handover ----
        // A reloaded copy of the mod can't use this copy's types, so the live connection is handed over as plain .NET
        // objects (sockets, strings, numbers) through AppDomain data. The players on the other end notice nothing.

        public const string HandoverKey = "qcoop.handover";

        public bool Detach(Dictionary<string, object> extra)
        {
            if (_ended) return false;
            _detached = true;
            var peers = new List<object[]>();
            var all = Role == Mode.Host ? _clients.ToList() : (_server != null ? new List<Peer> { _server } : new List<Peer>());
            foreach (var peer in all)
            {
                if (!peer.Welcomed) { peer.Close("reloading"); continue; }
                if (!peer.Detach()) return false;
                peers.Add(new object[] { peer.Tcp, peer.Id, peer.Name });
            }
            var pending = new List<object[]>();
            while (_inbox.TryDequeue(out var pk)) pending.Add(new object[] { all.IndexOf(pk.From), pk.Data });
            var data = new Dictionary<string, object>(extra)
            {
                ["role"] = Role.ToString(), ["localId"] = LocalId, ["localName"] = LocalName, ["port"] = _port,
                ["remoteHost"] = RemoteHost, ["nextId"] = _nextId, ["status"] = Status, ["listener"] = _listener,
                ["peers"] = peers, ["pending"] = pending, ["players"] = new Dictionary<byte, string>(Players),
            };
            AppDomain.CurrentDomain.SetData(HandoverKey, data);
            _ended = true;      // this copy is done; the connection lives on
            return true;
        }

        public static Session Adopt(Dictionary<string, object> d)
        {
            var role = (string)d["role"] == "Host" ? Mode.Host : Mode.Client;
            var s = new Session(role, (string)d["localName"], (int)d["port"])
            {
                LocalId = (byte)d["localId"], RemoteHost = (string)d["remoteHost"], _nextId = (byte)d["nextId"], Status = (string)d["status"],
            };
            foreach (var (id, name) in (Dictionary<byte, string>)d["players"]) s.Players[id] = name;
            var peers = new List<Peer>();
            foreach (object[] p in (List<object[]>)d["peers"])
            {
                var peer = new Peer((TcpClient)p[0], s._inbox, s.OnPeerClosed) { Id = (byte)p[1], Name = (string)p[2], Welcomed = true };
                peers.Add(peer);
                if (role == Mode.Host) s._clients.Add(peer); else s._server = peer;
            }
            foreach (object[] f in (List<object[]>)d["pending"])
            {
                int i = (int)f[0];
                if (i >= 0 && i < peers.Count) s._inbox.Enqueue(new Packet(peers[i], (byte[])f[1]));
            }
            if (role == Mode.Host)
            {
                s._listener = (TcpListener)d["listener"];
                new Thread(s.AcceptLoop) { IsBackground = true, Name = "QCoop accept" }.Start();
            }
            return s;
        }

        // After Adopt, once the new copy has hooked its events: rebuild everyone's avatar etc.
        public void AnnouncePlayers()
        {
            foreach (var (id, name) in Players.ToList()) PlayerJoined?.Invoke(id, name);
        }

        private void ConnectLoop(string host, int port)
        {
            try
            {
                var tcp = new TcpClient();
                var task = tcp.ConnectAsync(host, port);
                if (!task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("no answer");
                if (task.IsFaulted) throw task.Exception.GetBaseException();
                _server = new Peer(tcp, _inbox, OnPeerClosed);
                _server.Send(Protocol.Build(MsgType.Hello, w =>
                {
                    w.Write(Protocol.Version);
                    w.Write(LocalName);
                    w.Write(Plugin.VERSION);
                }));
            }
            catch (Exception e) { _closed.Enqueue((null, "Could not connect: " + e.Message)); }
        }

        private void OnPeerClosed(Peer peer, string reason) => _closed.Enqueue((peer, reason));

        // ---- main thread ----

        public void Tick()
        {
            if (_ended) return;
            while (_inbox.TryDequeue(out var p))
            {
                try { Handle(p); }
                catch (Exception e) { Plugin.Log.LogError($"Bad {p.Type} message from {p.From.Name}: {e}"); }
            }
            while (_closed.TryDequeue(out var c)) HandleClosed(c.Item1, c.Item2);

            if (UnityEngine.Time.unscaledTime >= _nextPing && !_ended)
            {
                _nextPing = UnityEngine.Time.unscaledTime + 2f;
                var ping = Protocol.Build(MsgType.Ping, w => w.Write(DateTime.UtcNow.Ticks));
                foreach (var peer in Targets()) peer.Send(ping);
            }
        }

        private IEnumerable<Peer> Targets()
        {
            if (Role == Mode.Client) return _server != null && _server.Welcomed ? new[] { _server } : Array.Empty<Peer>();
            lock (_clients) return _clients.Where(c => c.Welcomed && !c.Closed).ToList();
        }

        private void Handle(Packet p)
        {
            var r = p.Reader();
            switch (p.Type)
            {
                case MsgType.Hello when Role == Mode.Host:
                {
                    int proto = r.ReadInt32();
                    string name = Clean(r.ReadString());
                    string version = r.ReadString();
                    // Only the wire protocol has to match; different mod versions on the same protocol play together
                    // (newer messages are ignored by older copies), so an update never locks anyone out mid-evening.
                    if (proto != Protocol.Version)
                    {
                        HotReloader.Hooks.State["qcoop.checkUpdate"] = "1";     // one of us is behind: look now
                        p.From.Send(Protocol.Build(MsgType.Reject, w => w.Write($"Version mismatch: host has QCoop {Plugin.VERSION}, you have {version}")));
                        p.From.Close("version mismatch");
                        return;
                    }
                    if (version != Plugin.VERSION)
                    {
                        Plugin.Log.LogInfo($"{name} has QCoop {version} (host {Plugin.VERSION}); same protocol, letting them in");
                        HotReloader.Hooks.State["qcoop.checkUpdate"] = "1";
                    }
                    if (_nextId == 255) { p.From.Send(Protocol.Build(MsgType.Reject, w => w.Write("Server full"))); p.From.Close("full"); return; }
                    p.From.Id = _nextId++;
                    p.From.Name = name;
                    p.From.Welcomed = true;
                    p.From.Send(Protocol.Build(MsgType.Welcome, w => { w.Write(p.From.Id); w.Write(LocalName); }));
                    // Tell the newcomer about everyone already here, and everyone about the newcomer.
                    foreach (var (id, n) in Players)
                        p.From.Send(Protocol.Build(MsgType.PlayerJoined, w => { w.Write(id); w.Write(n); }));
                    var joined = Protocol.Build(MsgType.PlayerJoined, w => { w.Write(p.From.Id); w.Write(name); });
                    foreach (var other in Targets()) if (other != p.From) other.Send(joined);
                    AddPlayer(p.From.Id, name);
                    Plugin.Log.LogInfo($"{name} joined from {p.From.Address} as player {p.From.Id}");
                    break;
                }
                case MsgType.Welcome when Role == Mode.Client:
                {
                    LocalId = r.ReadByte();
                    string hostName = r.ReadString();
                    _server.Welcomed = true;
                    _server.Name = hostName;
                    AddPlayer(Protocol.HostId, hostName);
                    Status = $"Connected to {hostName} as player {LocalId}";
                    Plugin.Log.LogInfo(Status);
                    break;
                }
                case MsgType.Reject:
                {
                    var reason = r.ReadString();
                    if (reason.StartsWith("Version mismatch"))
                    {
                        HotReloader.Hooks.State["qcoop.checkUpdate"] = "1";
                        reason += ". Checking for an update - try again in a minute.";
                    }
                    End(reason);
                    break;
                }
                case MsgType.PlayerJoined when Role == Mode.Client:
                {
                    byte id = r.ReadByte();
                    AddPlayer(id, r.ReadString());
                    break;
                }
                case MsgType.PlayerLeft when Role == Mode.Client:
                    RemovePlayer(r.ReadByte());
                    break;
                case MsgType.PlayerState:
                case MsgType.Chat:
                case MsgType.Game:
                {
                    if (!p.From.Welcomed) return;
                    byte id = r.ReadByte();
                    // The host trusts the connection, not the id in the message, and relays to everyone else.
                    if (Role == Mode.Host)
                    {
                        if (id != p.From.Id) return;
                        foreach (var other in Targets()) if (other != p.From) other.Send(p.Data);
                    }
                    if (p.Type == MsgType.PlayerState) PlayerStateReceived?.Invoke(id, r);
                    else if (p.Type == MsgType.Chat) ChatReceived?.Invoke(id, r.ReadString());
                    else GameMessageReceived?.Invoke(id, r);
                    break;
                }
                case MsgType.Ping:
                {
                    long ticks = r.ReadInt64();
                    p.From.Send(Protocol.Build(MsgType.Pong, w => w.Write(ticks)));
                    break;
                }
                case MsgType.Pong:
                {
                    long ticks = r.ReadInt64();
                    PingMs[p.From.Id] = (int)((DateTime.UtcNow.Ticks - ticks) / TimeSpan.TicksPerMillisecond);
                    break;
                }
            }
        }

        private void HandleClosed(Peer peer, string reason)
        {
            if (Role == Mode.Client)
            {
                End(reason);
                return;
            }
            lock (_clients) _clients.Remove(peer);
            if (peer != null && peer.Welcomed)
            {
                Plugin.Log.LogInfo($"{peer.Name} left ({reason})");
                var left = Protocol.Build(MsgType.PlayerLeft, w => w.Write(peer.Id));
                foreach (var other in Targets()) other.Send(left);
                RemovePlayer(peer.Id);
            }
        }

        private void AddPlayer(byte id, string name)
        {
            Players[id] = name;
            PlayerJoined?.Invoke(id, name);
        }

        private void RemovePlayer(byte id)
        {
            if (!Players.Remove(id)) return;
            PingMs.Remove(id);
            PlayerLeft?.Invoke(id);
        }

        // ---- sending (main thread) ----

        public void SendState(Action<BinaryWriter> body) => Broadcast(MsgType.PlayerState, body);
        public void SendChat(string text) => Broadcast(MsgType.Chat, w => w.Write(text));
        public void SendGame(Action<BinaryWriter> body) => Broadcast(MsgType.Game, body);

        private void Broadcast(MsgType type, Action<BinaryWriter> body)
        {
            if (_ended) return;
            var data = Protocol.Build(type, w => { w.Write(LocalId); body(w); });
            foreach (var peer in Targets()) peer.Send(data);
        }

        // Host only: send to one player (e.g. the world snapshot for a newcomer).
        // To one player. A client is only connected to the host, so from a client this goes to the host.
        public void SendGameTo(byte playerId, Action<BinaryWriter> body)
        {
            var data = Protocol.Build(MsgType.Game, w => { w.Write(LocalId); body(w); });
            if (Role == Mode.Client) { foreach (var peer in Targets()) peer.Send(data); return; }
            foreach (var peer in Targets()) if (peer.Id == playerId) peer.Send(data);
        }

        public void End(string reason)
        {
            if (_ended) return;
            _ended = true;
            Status = reason;
            try { _listener?.Stop(); } catch { }
            _server?.Close(reason);
            lock (_clients) foreach (var c in _clients.ToList()) c.Close("host closed");
            foreach (var id in Players.Keys.ToList()) RemovePlayer(id);
            Plugin.Log.LogInfo($"Session ended: {reason}");
            Ended?.Invoke(reason);
        }

        private static string Clean(string name)
        {
            name = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (name.Length > 24) name = name.Substring(0, 24);
            return name.Length == 0 ? "Player" : name;
        }
    }
}
