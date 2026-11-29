using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;

class Dump
{
    static AssemblyDefinition asm;
    static StringBuilder sb = new StringBuilder();
    static int Main(string[] args)
    {
        asm = AssemblyDefinition.ReadAssembly(args[0], new ReaderParameters { InMemory = true });
        string mode = args[1];
        var all = asm.MainModule.Types.SelectMany(Flatten).ToList();
        if (mode == "search")
        {
            string q = args[2];
            foreach (var t in all) if (t.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) sb.AppendLine(t.FullName);
        }
        else if (mode == "type")
        {
            foreach (var name in args.Skip(2).Take(args.Length - 3))
            {
                var t = all.FirstOrDefault(x => x.FullName == name || x.Name == name);
                if (t == null) { sb.AppendLine("### NOT FOUND: " + name); continue; }
                sb.AppendLine("### " + t.FullName + " (base=" + (t.BaseType == null ? "null" : t.BaseType.FullName) + ")" + (t.IsEnum ? " [ENUM]" : ""));
                if (t.IsEnum)
                {
                    foreach (var f in t.Fields.Where(f => f.IsStatic))
                        sb.AppendLine("  ENUM  " + f.Name + " = " + (f.HasConstant ? f.Constant.ToString() : "?"));
                    sb.AppendLine();
                    continue;
                }
                foreach (var f in t.Fields.Where(f => f.IsPublic)) sb.AppendLine("  FIELD " + (f.IsStatic ? "static " : "") + f.FieldType.Name + " " + f.Name);
                foreach (var p in t.Properties)
                {
                    var g = p.GetMethod; var s = p.SetMethod;
                    sb.AppendLine("  PROP  " + (g != null && g.IsStatic ? "static " : "") + p.PropertyType.Name + " " + p.Name + (g != null && g.IsPublic ? " {get}" : "") + (s != null && s.IsPublic ? "{set}" : ""));
                }
                foreach (var m in t.Methods.Where(m => m.IsPublic && !m.IsGetter && !m.IsSetter))
                    sb.AppendLine("  METH  " + (m.IsStatic ? "static " : "") + m.ReturnType.Name + " " + m.Name + "(" + string.Join(", ", m.Parameters.Select(x => x.ParameterType.Name + " " + x.Name).ToArray()) + ")");
                sb.AppendLine();
            }
        }
        File.WriteAllText(args[args.Length - 1] + ".out", sb.ToString(), Encoding.UTF8);
        return 0;
    }
    static IEnumerable<TypeDefinition> Flatten(TypeDefinition t)
    {
        yield return t;
        foreach (var n in t.NestedTypes) foreach (var x in Flatten(n)) yield return x;
    }
}
