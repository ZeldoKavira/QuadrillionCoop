using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace QCoop.Net
{
    // One TCP connection. A reader thread turns frames into Packets on the session's inbox; a writer thread drains the
    // outbox, so the main thread never blocks on the socket. Nothing here touches Unity or il2cpp objects.
    // Detach() stops both threads between frames without closing the socket, so a hot-reloaded copy of the mod can
    // carry on with the same connection (see Session.Detach / Adopt).
    internal sealed class Peer
    {
        public byte Id;                 // player id once welcomed (host's own id is 0)
        public string Name = "?";
        public bool Welcomed;
        public readonly string Address;

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly BlockingCollection<byte[]> _outbox = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>());
        private readonly ConcurrentQueue<Packet> _inbox;
        private readonly Action<Peer, string> _onClosed;
        private int _closed;
        private volatile bool _detaching;
        private readonly Thread _reader, _writer;

        public bool Closed => _closed != 0;
        public TcpClient Tcp => _tcp;

        public Peer(TcpClient tcp, ConcurrentQueue<Packet> inbox, Action<Peer, string> onClosed)
        {
            _tcp = tcp;
            _tcp.NoDelay = true;
            _stream = tcp.GetStream();
            _inbox = inbox;
            _onClosed = onClosed;
            Address = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "QCoop read " + Address };
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "QCoop write " + Address };
            _reader.Start();
            _writer.Start();
        }

        public void Send(byte[] payload)
        {
            if (Closed) return;
            try { _outbox.Add(payload); } catch (InvalidOperationException) { }
        }

        private void ReadLoop()
        {
            var header = new byte[4];
            try
            {
                while (!Closed)
                {
                    // Stop at a frame boundary when detaching, even with more data waiting: the rest stays in the
                    // socket for the next copy of the mod. (Waiting for a quiet moment never comes mid-game.)
                    if (_detaching) return;
                    // Wait for data in short steps so Detach() can stop us between frames.
                    if (!_tcp.Client.Poll(100_000, SelectMode.SelectRead)) continue;
                    ReadExactly(header, 4);
                    int len = BitConverter.ToInt32(header, 0);
                    if (len <= 0 || len > Protocol.MaxFrame) throw new IOException($"bad frame length {len}");
                    var data = new byte[len];
                    ReadExactly(data, len);
                    _inbox.Enqueue(new Packet(this, data));
                }
            }
            catch (Exception e)
            {
                if (_detaching) return;
                Close(e is IOException || e is ObjectDisposedException || e is SocketException ? "connection lost" : e.Message);
            }
        }

        // Stop the threads, keep the socket open. True if both stopped cleanly (then the TcpClient can be handed on).
        public bool Detach()
        {
            if (Closed) return false;
            _detaching = true;
            try { _outbox.CompleteAdding(); } catch { }
            bool ok = _writer.Join(1500) & _reader.Join(1500);
            return ok && !Closed;
        }

        private void ReadExactly(byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = _stream.Read(buf, got, count - got);
                if (n <= 0) throw new IOException("closed by remote");
                got += n;
            }
        }

        private void WriteLoop()
        {
            try
            {
                foreach (var payload in _outbox.GetConsumingEnumerable())
                {
                    _stream.Write(BitConverter.GetBytes(payload.Length), 0, 4);
                    _stream.Write(payload, 0, payload.Length);
                }
            }
            catch (Exception) { if (!_detaching) Close("connection lost"); }
        }

        public void Close(string reason)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _outbox.CompleteAdding(); } catch { }
            // Let the writer flush a final message (e.g. Reject) before the socket goes.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(200);
                try { _tcp.Close(); } catch { }
            });
            _onClosed?.Invoke(this, reason);
        }
    }
}
