// Headless test player for QCoop: joins a host, follows the first real player it hears about in a circle
// 4 m around them, chats once, and logs everything it receives.
// Usage: fakepeer <host> <port> <name> <modVersion> [seconds]
using System.Net.Sockets; using System.Text;
string host = args[0]; int port = int.Parse(args[1]); string name = args[2]; string ver = args[3];
int seconds = args.Length > 4 ? int.Parse(args[4]) : 60;
var tcp = new TcpClient(); tcp.NoDelay = true; tcp.Connect(host, port); var st = tcp.GetStream();
object sendLock = new();
void Send(byte type, Action<BinaryWriter> body) {
  var ms = new MemoryStream(); var w = new BinaryWriter(ms, Encoding.UTF8); w.Write(type); body(w); w.Flush();
  var data = ms.ToArray(); lock (sendLock) { st.Write(BitConverter.GetBytes(data.Length)); st.Write(data); }
}
byte myId = 255; string lastMgr = null; bool sawRobots = false; double lastBal = -1; float[] target = null; var start = DateTime.UtcNow;
Send(1, w => { w.Write(1); w.Write(name); w.Write(ver); });
new Thread(() => {
  var hdr = new byte[4];
  try { while (true) {
    st.ReadExactly(hdr); var data = new byte[BitConverter.ToInt32(hdr)]; st.ReadExactly(data);
    var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
    switch (data[0]) {
      case 2: myId = r.ReadByte(); Console.WriteLine($"welcome: id {myId}, host {r.ReadString()}"); break;
      case 3: Console.WriteLine("rejected: " + r.ReadString()); Environment.Exit(1); break;
      case 4: Console.WriteLine($"joined {r.ReadByte()} {r.ReadString()}"); break;
      case 5: Console.WriteLine($"left {r.ReadByte()}"); break;
      case 6: { byte id = r.ReadByte(); var p = new[] { r.ReadSingle(), r.ReadSingle(), r.ReadSingle() };
                if (target == null) Console.WriteLine($"first state from {id}: {p[0]:0.0},{p[1]:0.0},{p[2]:0.0}"); target = p; break; }
      case 7: { byte id = r.ReadByte(); Console.WriteLine($"chat {id}: {r.ReadString()}"); break; }
      case 8: { long t = r.ReadInt64(); Send(9, w => w.Write(t)); break; }
      case 10: { byte id = r.ReadByte(); byte kind = r.ReadByte();
                 if (kind == 2) { string mgr = r.ReadString(); int n = r.ReadInt32(); var ids = new List<string>(); for (int i = 0; i < n; i++) { int pid = r.ReadInt32(); int f = r.ReadInt32(); if (i < 5) ids.Add($"{pid}/{f}"); }
                                  Console.WriteLine($"carrots from {id}: {mgr} x{n}: {string.Join(" ", ids)}"); lastMgr = mgr; }
                 else if (kind == 4) { double v = r.ReadDouble(); if (v != lastBal) Console.WriteLine($"balance {v:0.00}"); lastBal = v; }
                 else if (kind == 6) { int n = r.ReadInt32(); for (int i = 0; i < n; i++) Console.WriteLine($"world {id}: {r.ReadString()} = {r.ReadString()}"); }
                 else if (kind == 7) { int n = r.ReadInt32(); if (!sawRobots) { Console.WriteLine($"robots: {n}"); for (int i = 0; i < Math.Min(n, 3); i++) Console.WriteLine($"  robot {r.ReadString()} at {r.ReadSingle():0.0},{r.ReadSingle():0.0},{r.ReadSingle():0.0} {r.ReadSingle()} {r.ReadSingle()} {r.ReadSingle()} {r.ReadSingle()}"); } sawRobots = true; }
                 else if (kind == 10) { byte op = r.ReadByte(); if (op == 0) { int n = r.ReadInt32(); Console.WriteLine($"box list {n}"); } else if (op != 3) Console.WriteLine($"box op {op} {r.ReadString()}"); }
                 else if (kind == 8) { string mgr = r.ReadString(); int na = r.ReadInt32(); r.ReadBytes(na * 40); int nr = r.ReadInt32(); Console.WriteLine($"loose {mgr}: +{na} -{nr}"); }
                 else Console.WriteLine($"game msg from {id}, {data.Length} bytes, kind {kind}"); break; }
    } } } catch (Exception e) { Console.WriteLine("read ended: " + e.Message); Environment.Exit(0); }
}) { IsBackground = true }.Start();
bool chatted = false; bool gave = false;
// Extra actions from a command file next to the log: "coins <delta>" or "carrots <mgr> <pid> <field>..."
string cmdFile = Path.Combine(Path.GetTempPath(), "fakepeer-cmd.txt"); int seq = 0;
while ((DateTime.UtcNow - start).TotalSeconds < seconds) {
  Thread.Sleep(50);
  if (myId == 255) continue;
  if (!chatted && (DateTime.UtcNow - start).TotalSeconds > 2) { chatted = true; Send(7, w => { w.Write(myId); w.Write("hello from " + name); }); }
  if (File.Exists(cmdFile)) { var lines = File.ReadAllLines(cmdFile); File.Delete(cmdFile);
    foreach (var line in lines) { var ca = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (ca.Length == 0) continue;
      if (ca[0] == "coins") { double d = double.Parse(ca[1]); int s2 = ++seq; Send(10, w => { w.Write(myId); w.Write((byte)3); w.Write(s2); w.Write(d); }); Console.WriteLine($"sent coins {d}"); }
      if (ca[0] == "world") { Send(10, w => { w.Write(myId); w.Write((byte)6); w.Write(1); w.Write(ca[1]); w.Write(ca[2]); }); Console.WriteLine($"sent world {ca[1]}={ca[2]}"); }
      if (ca[0] == "ready") { Send(10, w => { w.Write(myId); w.Write((byte)5); }); Console.WriteLine("sent ready"); }
      if (ca[0] == "box" && target != null) { var op = byte.Parse(ca[1]); var bid = ca[2]; var t0 = target; float dx = ca.Length > 3 ? float.Parse(ca[3]) : 2f;
        Send(10, w => { w.Write(myId); w.Write((byte)10); w.Write(op); w.Write(bid);
          if (op == 1 || op == 3) { w.Write(t0[0] + dx); w.Write(t0[1] + 1f); w.Write(t0[2]); w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); }
          if (op == 1) { w.Write(2); w.Write(0); w.Write(5); } }); Console.WriteLine($"sent box op {op} {bid}"); }
      if (ca[0] == "replant") { Send(10, w => { w.Write(myId); w.Write((byte)9); }); Console.WriteLine("sent replant"); }
      if (ca[0] == "loose") { var nums = ca.Skip(2).ToArray(); int cnt = nums.Length / 5;
        Send(10, w => { w.Write(myId); w.Write((byte)8); w.Write(ca[1]); w.Write(cnt);
          for (int i = 0; i < cnt; i++) { w.Write(int.Parse(nums[i*5])); w.Write(int.Parse(nums[i*5+1]));
            w.Write(float.Parse(nums[i*5+2], System.Globalization.CultureInfo.InvariantCulture)); w.Write(float.Parse(nums[i*5+3], System.Globalization.CultureInfo.InvariantCulture)); w.Write(float.Parse(nums[i*5+4], System.Globalization.CultureInfo.InvariantCulture));
            w.Write(0f); w.Write(0f); w.Write(0.7071f); w.Write(0.7071f); w.Write(1f); }
          w.Write(0); }); Console.WriteLine($"sent {cnt} loose"); }
      if (ca[0] == "carrots") { var rest = ca.Skip(2).Select(int.Parse).ToArray(); Send(10, w => { w.Write(myId); w.Write((byte)2); w.Write(ca[1]); w.Write(rest.Length / 2); foreach (var v in rest) w.Write(v); }); Console.WriteLine($"sent {rest.Length / 2} carrots"); } } }
  if (target == null) continue;
  double t = (DateTime.UtcNow - start).TotalSeconds; float a = (float)(t * 0.8);
  float x = target[0] + 4f * MathF.Cos(a), z = target[2] + 4f * MathF.Sin(a);
  float yaw = (float)(Math.Atan2(target[0] - x, target[2] - z) * 180 / Math.PI);
  Send(6, w => { w.Write(myId); w.Write(x); w.Write(target[1]); w.Write(z); w.Write(yaw); w.Write(10f * MathF.Sin(a * 2)); w.Write((byte)0); });
}
Console.WriteLine("done"); tcp.Close();
