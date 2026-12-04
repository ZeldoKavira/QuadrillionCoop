// Offline disassembler for GameAssembly.dll exports (follows one level of jmp thunks).
// Usage: exportdis <dll> <exportNameRegex> [maxInstr]
using System.Text; using System.Text.RegularExpressions; using Iced.Intel;
var img = File.ReadAllBytes(args[0]); var rx = new Regex(args[1]); int maxI = args.Length > 2 ? int.Parse(args[2]) : 40;
int pe = BitConverter.ToInt32(img, 0x3c); int nsec = BitConverter.ToUInt16(img, pe + 6); int szopt = BitConverter.ToUInt16(img, pe + 20);
long ib = BitConverter.ToInt64(img, pe + 24 + 24);
var secs = new List<(int va, int size, int raw)>();
for (int i = 0; i < nsec; i++) { int sh = pe + 24 + szopt + i * 40; secs.Add((BitConverter.ToInt32(img, sh + 12), BitConverter.ToInt32(img, sh + 8), BitConverter.ToInt32(img, sh + 20))); }
int Off(long rva) { foreach (var s in secs) if (rva >= s.va && rva < s.va + s.size) return (int)(rva - s.va + s.raw); return -1; }
int expRva = BitConverter.ToInt32(img, pe + 24 + 112);
int eo = Off(expRva); int nNames = BitConverter.ToInt32(img, eo + 24); int aFuncs = Off(BitConverter.ToInt32(img, eo + 28)), aNames = Off(BitConverter.ToInt32(img, eo + 32)), aOrd = Off(BitConverter.ToInt32(img, eo + 36));
string CStr(int o) { int e = o; while (img[e] != 0) e++; return Encoding.ASCII.GetString(img, o, e - o); }
var exps = new SortedDictionary<string, long>();
for (int i = 0; i < nNames; i++) { var n = CStr(Off(BitConverter.ToInt32(img, aNames + i * 4))); int ord = BitConverter.ToUInt16(img, aOrd + i * 2); exps[n] = BitConverter.ToInt32(img, aFuncs + ord * 4); }
void Dis(long rva, int depth) {
  int o = Off(rva); var dec = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(img, o, Math.Min(0x1000, img.Length - o)), (ulong)(ib + rva));
  var fmt = new NasmFormatter(); var sb = new StringBuilder();
  for (int k = 0; k < maxI; k++) { var ins = dec.Decode(); var so = new StringOutput(); fmt.Format(ins, so);
    Console.WriteLine($"{new string(' ', depth * 2)}  {ins.IP - (ulong)ib:X}: {so.ToStringAndReset()}");
    if (ins.FlowControl == FlowControl.UnconditionalBranch && ins.Op0Kind == OpKind.NearBranch64 && depth < 2) { Dis((long)(ins.NearBranchTarget - (ulong)ib), depth + 1); return; }
    if (ins.FlowControl == FlowControl.Return || ins.FlowControl == FlowControl.Interrupt || ins.FlowControl == FlowControl.UnconditionalBranch || ins.FlowControl == FlowControl.IndirectBranch) return; }
}
if (args[1].StartsWith("0x")) { foreach (var a in args[1].Split(",")) { Console.WriteLine(a); Dis(Convert.ToInt64(a, 16), 0); } return; }
foreach (var (n, rva) in exps) if (rx.IsMatch(n)) { Console.WriteLine($"{n} @ {rva:X}"); Dis(rva, 0); }
