using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

namespace RestToOpenApi;

/// <summary>Exports decompiled C# using ICSharpCode.Decompiler (the engine behind ILSpy / dnSpy's ILSpy mode).</summary>
internal static class Decompiler
{
    public static int Decompile(string assemblyPath, string outDir, bool controllersAndModelsOnly, IEnumerable<string> controllerFullNames, TextWriter log)
    {
        var settings = new DecompilerSettings(LanguageVersion.Latest)
        {
            ThrowOnAssemblyResolveErrors = false,
            UseSdkStyleProjectFormat = true,
            RemoveDeadCode = false
        };
        var resolver = new UniversalAssemblyResolver(assemblyPath, false, null);
        var dir = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
        if (dir != null) resolver.AddSearchDirectory(dir);
        var decompiler = new CSharpDecompiler(assemblyPath, resolver, settings);

        var wanted = new HashSet<string>(controllerFullNames);
        Directory.CreateDirectory(outDir);
        int written = 0, failed = 0;
        foreach (var type in decompiler.TypeSystem.MainModule.TypeDefinitions)
        {
            if (type.DeclaringType != null) continue;
            var full = type.FullName;
            if (type.Name.StartsWith('<') || full == "<Module>") continue;
            if (controllersAndModelsOnly)
            {
                bool isController = wanted.Contains(full);
                bool isModel = type.Namespace.Contains("Models", StringComparison.OrdinalIgnoreCase) || type.Namespace.Contains("Classes", StringComparison.OrdinalIgnoreCase) || type.Namespace.Contains("Dto", StringComparison.OrdinalIgnoreCase);
                bool isConfig = type.Name.Contains("Config") || type.Name.Contains("Startup") || type.Name.Contains("Swagger");
                if (!isController && !isModel && !isConfig) continue;
            }
            var nsDir = Path.Combine(outDir, string.Join(Path.DirectorySeparatorChar, type.Namespace.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(Safe)));
            Directory.CreateDirectory(nsDir);
            var file = Path.Combine(nsDir, Safe(type.Name) + ".cs");
            try
            {
                var code = decompiler.DecompileTypeAsString(type.FullTypeName);
                File.WriteAllText(file, code);
                written++;
            }
            catch (Exception ex)
            {
                failed++;
                File.WriteAllText(file, "// Decompilation failed: " + ex.Message);
            }
        }
        try
        {
            var project = decompiler.DecompileWholeModuleAsString();
            // Whole-module text is handy as a single file for grepping.
            File.WriteAllText(Path.Combine(outDir, "_all.cs"), project);
        }
        catch (Exception ex) { log.WriteLine("Whole-module decompilation failed: " + ex.Message); }
        log.WriteLine($"Decompiled {written} types to {outDir}" + (failed > 0 ? $" ({failed} failed)" : ""));
        return written;
    }

    private static string Safe(string s) => new string(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == '<' || c == '>' ? '_' : c).ToArray());
}
