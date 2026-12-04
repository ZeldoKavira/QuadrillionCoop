// Handover test: a host Session and a client Session stream to each other continuously (like a game: 200 msgs/s each
// way), then each side in turn Detach()es and a fresh Session Adopt()s the live connection. Passes if both sides keep
// receiving across both handovers and nobody sees a disconnect.
using System; using System.Collections.Generic; using System.Threading; using QCoop.Net;
int port = 27699;
var host = Session.StartHost("Host", port);
var client = Session.Join("Client", "127.0.0.1", port);
int hostGot = 0, clientGot = 0; bool ended = false;
void Hook(Session s, bool isHost) {
    s.PlayerStateReceived += (id, r) => { if (isHost) hostGot++; else clientGot++; };
    s.Ended += reason => { ended = true; Console.WriteLine($"ENDED ({(isHost ? "host" : "client")}): {reason}"); };
}
Hook(host, true); Hook(client, false);
void Run(double seconds) {
    var until = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < until) {
        host.Tick(); client.Tick();
        if (client.Connected) client.SendState(w => { w.Write(1f); w.Write(2f); w.Write(3f); w.Write(0f); w.Write(0f); w.Write((byte)0); });
        host.SendState(w => { w.Write(1f); w.Write(2f); w.Write(3f); w.Write(0f); w.Write(0f); w.Write((byte)0); });
        Thread.Sleep(5);
    }
}
Run(2);
Console.WriteLine($"before: host got {hostGot}, client got {clientGot}");
int h0 = hostGot, c0 = clientGot;

// The other game keeps sending while this one hands over (as in a real session).
Thread Flood(Func<Session> sender, Func<bool> stop) {
    var th = new Thread(() => { while (!stop()) { try { sender().SendState(w => { w.Write(1f); w.Write(2f); w.Write(3f); w.Write(0f); w.Write(0f); w.Write((byte)0); }); } catch { } Thread.Sleep(10); } }) { IsBackground = true };
    th.Start(); return th;
}
bool stopFlood = false;
var flood = Flood(() => client, () => stopFlood);
var t = DateTime.UtcNow;
bool ok = host.Detach(new Dictionary<string, object>());
stopFlood = true; flood.Join();
Console.WriteLine($"host detach: {ok} in {(DateTime.UtcNow - t).TotalMilliseconds:0} ms");
if (!ok) { Console.WriteLine("FAIL host detach"); return 1; }
host = Session.Adopt((Dictionary<string, object>)AppDomain.CurrentDomain.GetData(Session.HandoverKey));
Hook(host, true);
Run(2);
Console.WriteLine($"after host handover: host got {hostGot - h0}, client got {clientGot - c0}");
if (hostGot - h0 < 100 || clientGot - c0 < 100 || ended) { Console.WriteLine("FAIL after host handover"); return 1; }

h0 = hostGot; c0 = clientGot;
stopFlood = false;
flood = Flood(() => host, () => stopFlood);
t = DateTime.UtcNow;
ok = client.Detach(new Dictionary<string, object>());
stopFlood = true; flood.Join();
Console.WriteLine($"client detach: {ok} in {(DateTime.UtcNow - t).TotalMilliseconds:0} ms");
if (!ok) { Console.WriteLine("FAIL client detach"); return 1; }
client = Session.Adopt((Dictionary<string, object>)AppDomain.CurrentDomain.GetData(Session.HandoverKey));
Hook(client, false);
Run(2);
Console.WriteLine($"after client handover: host got {hostGot - h0}, client got {clientGot - c0}");
if (hostGot - h0 < 100 || clientGot - c0 < 100 || ended) { Console.WriteLine("FAIL after client handover"); return 1; }
Console.WriteLine("PASS");
return 0;
