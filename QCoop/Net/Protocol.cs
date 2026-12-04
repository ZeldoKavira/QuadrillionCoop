using System;
using System.IO;
using System.Text;

namespace QCoop.Net
{
    // Wire format: every TCP frame is [int32 length][payload]; payload starts with one MsgType byte.
    // All numbers little endian (BinaryWriter). The host relays player messages to the other clients.
    internal enum MsgType : byte
    {
        Hello = 1,          // client -> host: protocol, name, mod version
        Welcome = 2,        // host -> client: your id, host name
        Reject = 3,         // host -> client: reason, then the host closes
        PlayerJoined = 4,   // host -> all: id, name
        PlayerLeft = 5,     // host -> all: id
        PlayerState = 6,    // any: id, position, yaw, pitch, flags (relayed by the host)
        Chat = 7,           // any: id, text (relayed)
        Ping = 8,           // any: ticks
        Pong = 9,           // any: echoed ticks
        Game = 10,          // any: id, GameEvent payload (relayed) - gameplay sync, see Sync/
    }

    internal static class Protocol
    {
        public const int Version = 1;
        public const int DefaultPort = 27615;
        public const int DiscoveryPort = 27616;
        public const byte HostId = 0;
        public const int MaxFrame = 64 * 1024 * 1024;

        public static byte[] Build(MsgType type, Action<BinaryWriter> body = null)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                w.Write((byte)type);
                body?.Invoke(w);
            }
            return ms.ToArray();
        }
    }

    // One decoded frame, handed from a socket thread to the main thread.
    internal readonly struct Packet
    {
        public readonly Peer From;
        public readonly byte[] Data;
        public Packet(Peer from, byte[] data) { From = from; Data = data; }
        public MsgType Type => (MsgType)Data[0];
        public BinaryReader Reader()
        {
            var r = new BinaryReader(new MemoryStream(Data, 1, Data.Length - 1), Encoding.UTF8);
            return r;
        }
    }
}
