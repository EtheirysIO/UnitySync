using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using UnitySync.Clients;

namespace UnitySync.Tools;

/// <summary>
/// ClientCheck &lt;PlayerSync|Lightless|Snowcloak|Sphene&gt; &lt;plugin folder&gt; [Dalamud folder]
/// Prints a markdown report. Exit code: 0 everything needed is there, 1 something a feature needs is missing,
/// 2 the client couldn't be inspected.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 2 || !Enum.TryParse<SyncClientKind>(args[0], true, out var kind) || !Directory.Exists(args[1]))
        {
            Console.Error.WriteLine("Usage: ClientCheck <PlayerSync|Lightless|Snowcloak|Sphene> <plugin folder> [Dalamud folder]");
            return 2;
        }
        var pluginDir = args[1];
        var dalamudDir = args.Length > 2 ? args[2] : Environment.GetEnvironmentVariable("DALAMUD_HOME");

        var main = Path.Combine(pluginDir, kind.InternalName() + ".dll");
        if (!File.Exists(main))
        {
            Console.WriteLine($"**{kind.DisplayName()}**: {Path.GetFileName(main)} isn't in the release.");
            return 2;
        }

        // Resolve references from the client's own folder first, then Dalamud's, then the .NET runtime's.
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void AddDir(string? dir)
        {
            if (dir == null || !Directory.Exists(dir))
                return;
            foreach (var dll in Directory.EnumerateFiles(dir, "*.dll"))
                paths.TryAdd(Path.GetFileName(dll), dll);
        }
        AddDir(pluginDir);
        AddDir(dalamudDir);
        AddDir(RuntimeEnvironment.GetRuntimeDirectory());
        var shared = Path.GetDirectoryName(Path.GetDirectoryName(RuntimeEnvironment.GetRuntimeDirectory().TrimEnd('/', '\\')));
        foreach (var framework in new[] { "Microsoft.AspNetCore.App", "Microsoft.WindowsDesktop.App" })
        {
            var dir = shared == null ? null : Path.Combine(shared, framework);
            if (dir != null && Directory.Exists(dir))
                AddDir(Directory.GetDirectories(dir).OrderByDescending(d => d).FirstOrDefault());
        }

        using var context = new MetadataLoadContext(new PathAssemblyResolver(paths.Values), "System.Private.CoreLib");

        // The client's own assemblies: the main one first, then everything else it ships (its API, DTOs).
        var own = new List<Assembly> { context.LoadFromAssemblyPath(main) };
        foreach (var dll in Directory.EnumerateFiles(pluginDir, "*.dll"))
        {
            if (string.Equals(dll, main, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                own.Add(context.LoadFromAssemblyPath(dll));
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException)
            {
                // native or duplicate: not ours to look at
            }
        }

        var cache = new Dictionary<string, Type?>(StringComparer.Ordinal);
        Type? FindType(string name)
        {
            if (cache.TryGetValue(name, out var found))
                return found;
            foreach (var assembly in own)
            {
                found = Types(assembly).FirstOrDefault(t => t.Name == name);
                if (found != null)
                    break;
            }
            return cache[name] = found;
        }

        var results = ClientRequirements.For(kind, FindType).Select(r => (Req: r, Problem: ClientRequirements.Check(r, FindType))).ToList();
        var broken = results.Where(x => x.Problem != null && !x.Req.Optional).ToList();
        var skipped = results.Where(x => x.Problem != null && x.Req.Optional).ToList();
        var version = own[0].GetName().Version;

        Console.WriteLine($"**{kind.DisplayName()} {version}**: {results.Count - broken.Count - skipped.Count} of {results.Count} members found.");
        if (broken.Count == 0 && skipped.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("Everything UnitySync uses is still there.");
            return 0;
        }
        if (broken.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Missing (these switch features off in game):");
            Console.WriteLine();
            foreach (var group in broken.GroupBy(x => x.Req.Feature))
            {
                var what = group.Key is { } f ? f.Label() : "the basics (UnitySync can't attach to this client)";
                Console.WriteLine($"- **{what}**");
                foreach (var (req, problem) in group)
                    Console.WriteLine($"  - `{req}`: {problem}");
            }
        }
        if (skipped.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Shared settings that will be skipped:");
            Console.WriteLine();
            foreach (var (req, problem) in skipped)
                Console.WriteLine($"- `{req}`: {problem}");
        }
        return broken.Count > 0 ? 1 : 0;
    }

    private static IEnumerable<Type> Types(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t != null)!;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }
}
