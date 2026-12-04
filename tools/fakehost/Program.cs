// Headless fake HOST for testing the QCoop client path: accepts one game, welcomes it, sends a world file as the
// host's world, then a balance; logs what the client sends. Ctrl+C or the time limit ends it (client should restore).
// Usage: fakehost <port> <worldFile> <modVersion> [seconds] [balance]
using System.Net; using System.Net.Sockets; using System.Text;
int port = int.Parse(args[0]); var world = File.ReadAllBytes(args[1]); string ver = args[2];
int seconds = args.Length > 3 ? int.Parse(args[3]) : 120; double balance = args.Length > 4 ? double.Parse(args[4]) : 12345;
var l = new TcpListener(IPAddress.Loopback, port); l.Start(); Console.WriteLine($"listening on {port}");
var tcp = l.AcceptTcpClient(); var st = tcp.GetStream(); object lk = new();
void Send(byte type, Action<BinaryWriter> body) { var ms = new MemoryStream(); var w = new BinaryWriter(ms, Encoding.UTF8); w.Write(type); body(w); w.Flush();
  var d = ms.ToArray(); lock (lk) { st.Write(BitConverter.GetBytes(d.Length)); st.Write(d); } }
var start = DateTime.UtcNow; bool ready = false; int lastSeq = 0;
new Thread(() => { var hdr = new byte[4]; try { while (true) {
  st.ReadExactly(hdr); var data = new byte[BitConverter.ToInt32(hdr)]; st.ReadExactly(data);
  var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
  switch (data[0]) {
    case 1: { int proto = r.ReadInt32(); string name = r.ReadString(); string v = r.ReadString(); Console.WriteLine($"hello {name} v{v}");
              Send(2, w => { w.Write((byte)1); w.Write("FakeHost"); });
              Send(10, w => { w.Write((byte)0); w.Write((byte)1); w.Write(world.Length); w.Write(world); }); Console.WriteLine($"sent world {world.Length}"); break; }
    case 6: break;
    case 8: { long t = r.ReadInt64(); Send(9, w => w.Write(t)); break; }
    case 10: { byte id = r.ReadByte(); byte kind = r.ReadByte();
               if (kind == 5) { ready = true; Console.WriteLine("client READY"); }
               else if (kind == 3) { int seq = r.ReadInt32(); double d = r.ReadDouble(); balance += d; lastSeq = seq; Console.WriteLine($"coin delta {d:0.00} -> {balance:0.00}"); }
               else if (kind == 2) { string mgr = r.ReadString(); int n = r.ReadInt32(); Console.WriteLine($"carrots {mgr} x{n}"); }
               break; }
  } } } catch (Exception e) { Console.WriteLine("read ended: " + e.Message); } }) { IsBackground = true }.Start();
double sentBal = -1;
// Optional: "robot <saveId> x y z" in fakehost-cmd.txt moves that robot (sent 10x/s like a real host).
string robotId = null; float[] robotPos = null; string hcmd = Path.Combine(Path.GetTempPath(), "fakehost-cmd.txt");
while ((DateTime.UtcNow - start).TotalSeconds < seconds) {
  Thread.Sleep(100);
  if (File.Exists(hcmd)) { var a = File.ReadAllText(hcmd).Trim().Split(' '); File.Delete(hcmd); if (a[0] == "robot") { robotId = a[1]; robotPos = a.Skip(2).Select(float.Parse).ToArray(); Console.WriteLine($"moving robot {robotId}"); } }
  if (ready && robotId != null) { var id2 = robotId; var p2 = robotPos; float t2 = (float)(DateTime.UtcNow - start).TotalSeconds;
    Send(10, w => { w.Write((byte)0); w.Write((byte)7); w.Write(1); w.Write(id2); w.Write(p2[0] + MathF.Cos(t2)); w.Write(p2[1]); w.Write(p2[2] + MathF.Sin(t2)); w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); }); }
  if (ready && balance != sentBal) { sentBal = balance; double b = balance; int s = lastSeq;
    Send(10, w => { w.Write((byte)0); w.Write((byte)4); w.Write(b); w.Write((byte)1); w.Write((byte)1); w.Write(s); }); Console.WriteLine($"sent balance {b:0.00}"); }
}
Console.WriteLine("host quitting"); tcp.Close(); l.Stop();
