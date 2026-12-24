using System;
using System.IO;
using Mono.Cecil;

if (args.Length >= 1 && args[0] == "explore")
    return Explore.Run(args);
if (args.Length >= 1 && args[0] == "audit")
    return Audit.Run(args);
if (args.Length >= 1 && args[0] == "search")
    return StringSearch.Run(args);
if (args.Length >= 1 && args[0] == "il")
    return DumpIL.Run(args);
if (args.Length >= 1 && args[0] == "linkcheck")
    return LinkCheck.Run(args);

// Which Liftoff an assembly is from: whether it has a type. Exit 0 if so, 3 if not.
if (args.Length >= 1 && args[0] == "hastype")
{
    if (args.Length < 3)
    {
        Console.Error.WriteLine("Usage: PatchHelper hastype <asm.dll> <Type>");
        return 1;
    }
    using var asm = AssemblyDefinition.ReadAssembly(args[1]);
    return asm.MainModule.GetType(args[2]) != null ? 0 : 3;
}

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: PatchHelper <input-asm-csharp.dll> <output-asm-csharp.dll>");
    Console.Error.WriteLine("       PatchHelper explore <asm.dll> <keyword>...");
    Console.Error.WriteLine("       PatchHelper hastype <asm.dll> <Type>");
    return 1;
}

var input = args[0];
var output = args[1];

if (!File.Exists(input))
{
    Console.Error.WriteLine($"Input not found: {input}");
    return 2;
}

var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(input)));

var rp = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false };
using (var assembly = AssemblyDefinition.ReadAssembly(input, rp))
{
    Liftoff.MovingObjects.Patcher.Patcher.Patch(assembly);
    assembly.Write(output);
}

Console.WriteLine($"Patched -> {output}");
return 0;
