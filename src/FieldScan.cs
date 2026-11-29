using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
class F {
  static int Main(string[] a) {
    var asm = AssemblyDefinition.ReadAssembly(a[0], new ReaderParameters{InMemory=true});
    string pat = a[1];
    var sb = new StringBuilder();
    foreach (var t in asm.MainModule.Types.SelectMany(Fl)) {
      foreach (var f in t.Fields) if (f.FieldType.Name.IndexOf(pat, StringComparison.OrdinalIgnoreCase)>=0)
        sb.AppendLine("FIELD " + t.FullName + " :: " + f.Name + " : " + f.FieldType.Name);
      foreach (var p in t.Properties) if (p.PropertyType.Name.IndexOf(pat, StringComparison.OrdinalIgnoreCase)>=0)
        sb.AppendLine("PROP  " + t.FullName + " :: " + p.Name + " : " + p.PropertyType.Name);
      foreach (var m in t.Methods) if (m.ReturnType.Name.IndexOf(pat, StringComparison.OrdinalIgnoreCase)>=0)
        sb.AppendLine("RET   " + t.FullName + " :: " + m.Name + "() -> " + m.ReturnType.Name);
    }
    File.WriteAllText(a[2], sb.ToString(), Encoding.UTF8);
    return 0;
  }
  static IEnumerable<TypeDefinition> Fl(TypeDefinition t) {
    yield return t;
    foreach (var n in t.NestedTypes) foreach (var x in Fl(n)) yield return x;
  }
}
