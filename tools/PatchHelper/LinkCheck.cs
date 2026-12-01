using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

// PatchHelper linkcheck <plugin.dll> <Assembly-CSharp.dll> [<Managed folder>]
//
// With a Managed folder, the game's other assemblies the plugin uses (Photon, Unity's modules)
// are checked against that game's copies too.
//
// Whether a plugin built against one Liftoff will link against another: every type, field and
// method the plugin references in Assembly-CSharp is looked up in the given copy of it (patched,
// so the MO_* types and mo_* fields are there), by name and, for members, by signature. A field
// whose type changed (Liftoff 2.0's instanceID, int to string) is as broken as a missing one: the
// runtime looks members up by their full signature. Prints what doesn't resolve; exit 1 if any.
public static class LinkCheck
{
    public static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: PatchHelper linkcheck <plugin.dll> <Assembly-CSharp.dll> [<Managed folder>]");
            return 1;
        }
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(args[2])));
        var managed = args.Length > 3 ? args[3] : null;
        if (managed != null)
            resolver.AddSearchDirectory(managed);
        var read = new ReaderParameters { AssemblyResolver = resolver };
        var plugin = AssemblyDefinition.ReadAssembly(args[1], read);

        // Each game assembly checked: Assembly-CSharp (patched) and, given the folder, the others in it.
        var games = new Dictionary<string, Dictionary<string, TypeDefinition>>();
        void Load(string path)
        {
            var asm = AssemblyDefinition.ReadAssembly(path, read);
            games[asm.Name.Name] = asm.MainModule.GetTypes().GroupBy(t => t.FullName).ToDictionary(g => g.Key, g => g.First());
        }
        Load(args[2]);
        if (managed != null)
            foreach (var reference in plugin.MainModule.AssemblyReferences)
            {
                var path = Path.Combine(managed, reference.Name + ".dll");
                // The game's own: Photon and Unity's modules. .NET's libraries forward their types.
                var own = reference.Name.StartsWith("Photon") || reference.Name.StartsWith("UnityEngine");
                if (own && !games.ContainsKey(reference.Name) && File.Exists(path))
                    Load(path);
            }
        Console.WriteLine("  checking against: " + string.Join(", ", games.Keys));
        var broken = new SortedSet<string>();

        string ScopeOf(TypeReference t)
        {
            while (t is TypeSpecification spec) t = spec.ElementType;
            while (t.DeclaringType != null) t = t.DeclaringType;
            return t.Scope is AssemblyNameReference a ? a.Name : null;
        }

        bool FromGame(TypeReference t) => ScopeOf(t) is { } s && games.ContainsKey(s);

        TypeDefinition Find(TypeReference t)
        {
            while (t is TypeSpecification spec) t = spec.ElementType;
            var scope = ScopeOf(t);
            if (scope == null || !games.TryGetValue(scope, out var types))
                return null;
            return types.TryGetValue(t.FullName, out var def) ? def : null;
        }

        // A signature's type as text, comparable across the two assemblies. A generic parameter is
        // named by its position: a call says Invoke(!0) where the definition says Invoke(T0).
        string Sig(TypeReference t) => t switch
        {
            GenericParameter g => (g.Type == GenericParameterType.Type ? "!" : "!!") + g.Position,
            GenericInstanceType i => i.ElementType.FullName + "<" + string.Join(",", i.GenericArguments.Select(Sig)) + ">",
            ArrayType a => Sig(a.ElementType) + "[]",
            ByReferenceType r => Sig(r.ElementType) + "&",
            _ => t.FullName,
        };

        foreach (var t in plugin.MainModule.GetTypeReferences().Where(FromGame))
            if (Find(t) == null)
                broken.Add($"type   {t.FullName}");

        foreach (var m in plugin.MainModule.GetMemberReferences())
        {
            if (!FromGame(m.DeclaringType))
                continue;
            var owner = Find(m.DeclaringType);
            if (owner == null)
            {
                broken.Add($"type   {m.DeclaringType.FullName} (for {m.Name})");
                continue;
            }
            if (m is FieldReference f)
            {
                var found = owner.Fields.FirstOrDefault(x => x.Name == f.Name);
                if (found == null)
                    broken.Add($"field  {owner.FullName}.{f.Name}: missing");
                else if (Sig(found.FieldType) != Sig(f.FieldType))
                    broken.Add($"field  {owner.FullName}.{f.Name}: {Sig(f.FieldType)} here, {Sig(found.FieldType)} in the game");
            }
            else if (m is MethodReference r)
            {
                var want = string.Join(",", r.Parameters.Select(p => Sig(p.ParameterType)));
                // Walk up: a call can name a method its owner inherits.
                MethodDefinition hit = null;
                for (var d = owner; d != null && hit == null; d = d.BaseType == null ? null : Find(d.BaseType) ?? d.BaseType.Resolve())
                    hit = d.Methods.FirstOrDefault(x => x.Name == r.Name
                        && string.Join(",", x.Parameters.Select(p => Sig(p.ParameterType))) == want);
                if (hit == null)
                    broken.Add($"method {owner.FullName}.{r.Name}({want}): missing");
            }
        }

        foreach (var line in broken)
            Console.WriteLine("  " + line);
        Console.WriteLine(broken.Count == 0 ? "linkcheck: everything resolves" : $"linkcheck: {broken.Count} broken");
        return broken.Count == 0 ? 0 : 1;
    }
}
