using System;
using System.IO;
using System.Text;
using Mono.Cecil;

class Fixer
{
    static int Main(string[] args)
    {
        var log = new StringBuilder();
        if (args.Length < 2) { return 2; }
        try
        {
            var rp = new ReaderParameters();
            rp.InMemory = true;
            using (var asm = AssemblyDefinition.ReadAssembly(args[0], rp))
            {
                var wp = new WriterParameters();
                wp.WriteSymbols = false;
                asm.Write(args[1], wp);
            }
            log.AppendLine("OK " + Path.GetFileName(args[0]));
            File.AppendAllText(args[0] + ".log", log.ToString(), Encoding.UTF8);
            return 0;
        }
        catch (Exception ex)
        {
            File.AppendAllText(args[0] + ".log", "ERR " + ex.ToString() + Environment.NewLine, Encoding.UTF8);
            return 1;
        }
    }
}
