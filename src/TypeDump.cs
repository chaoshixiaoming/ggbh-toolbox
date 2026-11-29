using System;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
class T {
  static int Main(string[] a) {
    var asm = AssemblyDefinition.ReadAssembly(a[0], new ReaderParameters{InMemory=true});
    var sb = new StringBuilder();
    foreach (var t in asm.MainModule.Types.SelectMany(F)) {
      if (t.Name.Contains("MapProbe") || t.Name.Contains("Toolbox")) {
        sb.AppendLine("TYPE " + t.FullName + " attrs=" + t.Attributes);
        foreach (var m in t.Methods) sb.AppendLine("  M " + m.Name + " attrs=" + m.Attributes);
      }
    }
    File.WriteAllText(a[1], sb.ToString(), Encoding.UTF8);
    return 0;
  }
  static System.Collections.Generic.IEnumerable<TypeDefinition> F(TypeDefinition t) {
    yield return t;
    foreach (var n in t.NestedTypes) foreach (var x in F(n)) yield return x;
  }
}
