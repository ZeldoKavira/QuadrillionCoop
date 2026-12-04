using System;
using System.Linq;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.Decompiler.Metadata;

class Program
{
    static int Main(string[] args)
    {
        // args[0] = path to assembly, args[1] = mode, args[2] = query
        string asm = args[0];
        string mode = args.Length > 1 ? args[1] : "list";
        string query = args.Length > 2 ? args[2] : "";

        var decompiler = new CSharpDecompiler(asm, new DecompilerSettings(LanguageVersion.CSharp10_0)
        {
            ThrowOnAssemblyResolveErrors = false
        });

        if (mode == "find")
        {
            // list full names of types whose name OR any member matches query (case-insensitive)
            foreach (var t in decompiler.TypeSystem.MainModule.TypeDefinitions)
            {
                bool typeMatch = t.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                var memberMatches = t.Members.Where(m => m.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (typeMatch || memberMatches.Count > 0)
                {
                    Console.WriteLine("TYPE: " + t.FullName);
                    foreach (var m in memberMatches)
                        Console.WriteLine("    " + m.SymbolKind + " " + m.Name);
                }
            }
        }
        else if (mode == "type")
        {
            // decompile a single type by full name
            var t = decompiler.TypeSystem.MainModule.TypeDefinitions
                .FirstOrDefault(x => x.FullName == query);
            if (t == null) { Console.Error.WriteLine("Type not found: " + query); return 2; }
            Console.WriteLine(decompiler.DecompileTypeAsString(new FullTypeName(query)));
        }
        else if (mode == "grepall")
        {
            // decompile every type and print lines matching query - the only way to find where a
            // field is *used*, since "find" only looks at member names
            foreach (var t in decompiler.TypeSystem.MainModule.TypeDefinitions)
            {
                string src;
                try { src = decompiler.DecompileTypeAsString(new FullTypeName(t.FullName)); }
                catch { continue; }
                var lines = src.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                    if (lines[i].IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        Console.WriteLine(t.FullName + ":" + (i + 1) + ": " + lines[i].Trim());
            }
        }
        else if (mode == "dumpall")
        {
            // write every top-level type to <query>/<Namespace>/<Type>.cs - Cpp2IL dummy DLLs have no method
            // bodies, so this is a Grep-friendly map of fields, signatures and [Address] RVAs
            foreach (var t in decompiler.TypeSystem.MainModule.TopLevelTypeDefinitions)
            {
                string src;
                try { src = decompiler.DecompileTypeAsString(t.FullTypeName); }
                catch (Exception e) { src = "// failed: " + e.Message; }
                string dir = System.IO.Path.Combine(query, string.IsNullOrEmpty(t.Namespace) ? "_global" : t.Namespace);
                System.IO.Directory.CreateDirectory(dir);
                string name = string.Concat(t.Name.Split(System.IO.Path.GetInvalidFileNameChars()));
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, name + ".cs"), src);
            }
        }
        else if (mode == "signatures")
        {
            // print method/field/prop signatures of a type without bodies
            var t = decompiler.TypeSystem.MainModule.TypeDefinitions
                .FirstOrDefault(x => x.FullName == query);
            if (t == null) { Console.Error.WriteLine("Type not found: " + query); return 2; }
            Console.WriteLine("=== " + t.FullName + " ===");
            foreach (var f in t.Fields)
                Console.WriteLine("FIELD: " + f.ReturnType.Name + " " + f.Name + (f.IsStatic ? " [static]" : ""));
            foreach (var p in t.Properties)
                Console.WriteLine("PROP: " + p.ReturnType.Name + " " + p.Name);
            foreach (var m in t.Methods)
                Console.WriteLine("METHOD: " + m.ReturnType.Name + " " + m.Name + "(" +
                    string.Join(", ", m.Parameters.Select(pp => pp.Type.Name + " " + pp.Name)) + ")" +
                    (m.IsStatic ? " [static]" : ""));
        }
        return 0;
    }
}
