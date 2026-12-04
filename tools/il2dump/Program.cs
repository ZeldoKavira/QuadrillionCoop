// Dumps an IL2CPP game with the Cpp2IL.Core library (dev build, reads metadata v108).
// Usage: il2dump <gameDir> <exeName> <outDir>   -> outDir/dummy (stub DLLs), outDir/isil (per-method ISIL + disasm)
using Cpp2IL.Core; using Cpp2IL.Core.OutputFormats;
var (game, exe, outDir) = (args[0], args[1], args[2]);
Cpp2IlApi.Init();
Cpp2IlApi.ConfigureLib(false);
var data = Path.Combine(game, exe + "_Data");
var ver = Cpp2IlApi.DetermineUnityVersion(Path.Combine(game, "UnityPlayer.dll"), data);
Console.WriteLine($"Unity {ver}");
Cpp2IlApi.InitializeLibCpp2Il(Path.Combine(game, "GameAssembly.dll"), Path.Combine(data, "il2cpp_data", "Metadata", "global-metadata.dat"), ver);
var ctx = Cpp2IlApi.CurrentAppContext;
new AsmResolverDllOutputFormatDefault().DoOutput(ctx, Path.Combine(outDir, "dummy"));
Console.WriteLine("dummy done");
if (args.Length < 4 || args[3] != "--no-isil") { new IsilDumpOutputFormat().DoOutput(ctx, Path.Combine(outDir, "isil")); Console.WriteLine("isil done"); }
