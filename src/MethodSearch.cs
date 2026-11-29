using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;

class M
{
    static int Main(string[] args)
    {
        var asm = AssemblyDefinition.ReadAssembly(args[0], new ReaderParameters { InMemory = true });
        string pat = args[1];
        var sb = new StringBuilder();
        foreach (var t in asm.MainModule.Types.SelectMany(Flatten))
        {
            foreach (var m in t.Methods)
            {
                if (m.Name.IndexOf(pat, StringComparison.OrdinalIgnoreCase) < 0) continue;
                sb.AppendLine(t.FullName + " :: " + m.Name + "(" + string.Join(", ", m.Parameters.Select(p => p.ParameterType.Name).ToArray()) + ")");
            }
        }
        File.WriteAllText(args[2], sb.ToString(), Encoding.UTF8);
        return 0;
    }
    static IEnumerable<TypeDefinition> Flatten(TypeDefinition t)
    {
        yield return t;
        foreach (var n in t.NestedTypes) foreach (var x in Flatten(n)) yield return x;
    }
}
