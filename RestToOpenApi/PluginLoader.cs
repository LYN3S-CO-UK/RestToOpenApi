using System.Reflection;
using System.Runtime.Loader;
using Mono.Cecil;
using RestToOpenApi.Plugins;

namespace RestToOpenApi;

/// <summary>Loads <see cref="IApiExtractorPlugin"/> implementations from plugin assemblies passed with --plugin.</summary>
internal sealed class LoadedPlugin
{
    public string Path { get; init; } = "";
    public IApiExtractorPlugin Instance { get; init; } = null!;
    public string Name => Instance.Name;
}

internal static class PluginLoader
{
    public static List<LoadedPlugin> Load(IEnumerable<string> paths, List<string> errors)
    {
        var plugins = new List<LoadedPlugin>();
        foreach (var raw in paths)
        {
            var path = System.IO.Path.GetFullPath(raw);
            if (Directory.Exists(path))
            {
                errors.Add($"Plugin path is a folder, expected a plugin .dll: {path}");
                continue;
            }
            if (!File.Exists(path))
            {
                errors.Add("Plugin not found: " + path);
                continue;
            }
            try
            {
                var alc = new PluginLoadContext(path);
                var asm = alc.LoadFromAssemblyPath(path);
                int found = 0;
                foreach (var t in GetTypes(asm))
                {
                    if (!t.IsClass || t.IsAbstract || !typeof(IApiExtractorPlugin).IsAssignableFrom(t)) continue;
                    if (t.GetConstructor(Type.EmptyTypes) == null) continue;
                    if (Activator.CreateInstance(t) is IApiExtractorPlugin p)
                    {
                        plugins.Add(new LoadedPlugin { Path = path, Instance = p });
                        found++;
                    }
                }
                if (found == 0) errors.Add($"No IApiExtractorPlugin implementation found in {path}");
            }
            catch (Exception ex)
            {
                errors.Add($"Could not load plugin {path}: {ex.Message}");
            }
        }
        return plugins;
    }

    private static IEnumerable<Type> GetTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null)!; }
    }

    /// <summary>Runs every loaded plugin that recognises the assembly and merges its results.</summary>
    public static void RunExtractors(List<LoadedPlugin> plugins, ModuleDefinition module, string assemblyPath, ExtractOptions opts, AnalysisResult result)
    {
        foreach (var lp in plugins)
        {
            var ctx = new PluginContext(module, assemblyPath, opts.IncludeOptions, opts.PathBase);
            try
            {
                if (!lp.Instance.CanAnalyze(ctx)) continue;
                var pr = new PluginAnalysisResult();
                lp.Instance.Extract(ctx, pr);
                Merge(lp, pr, result);
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Plugin {lp.Name} failed: {ex.Message}");
            }
        }
    }

    public static void RunSwaggerDetection(List<LoadedPlugin> plugins, ModuleDefinition module, string assemblyPath, SwaggerDetection det, List<string> warnings)
    {
        foreach (var lp in plugins)
        {
            var ctx = new PluginContext(module, assemblyPath, true, "");
            try
            {
                if (!lp.Instance.CanAnalyze(ctx)) continue;
                var pd = new PluginSwaggerDetection();
                lp.Instance.DetectSwagger(ctx, pd);
                foreach (var e in pd.Evidence) if (!det.Evidence.Contains(e)) det.Evidence.Add(e);
                foreach (var c in pd.DocumentCandidates) if (!det.DocumentCandidates.Contains(c)) det.DocumentCandidates.Add(c);
            }
            catch (Exception ex)
            {
                warnings.Add($"Plugin {lp.Name} swagger detection failed: {ex.Message}");
            }
        }
    }

    private static void Merge(LoadedPlugin lp, PluginAnalysisResult pr, AnalysisResult result)
    {
        if (!result.Routing.PluginsUsed.Contains(lp.Name)) result.Routing.PluginsUsed.Add(lp.Name);
        if (pr.Controllers.Count > 0 && result.Controllers.Count == 0)
        {
            result.Routing.Framework = Framework.Plugin;
            if (!string.IsNullOrEmpty(pr.FrameworkName)) result.Routing.FrameworkLabel = pr.FrameworkName;
            result.Routing.AttributeRoutingEnabled = true;
        }
        else if (!string.IsNullOrEmpty(pr.FrameworkName) && result.Routing.FrameworkLabel == null && result.Controllers.Count == 0)
        {
            result.Routing.FrameworkLabel = pr.FrameworkName;
        }
        foreach (var f in pr.GlobalAuthFilters)
            if (!result.Routing.GlobalAuthFilters.Contains(f)) result.Routing.GlobalAuthFilters.Add(f);
        foreach (var n in pr.Notes) result.Routing.Notes.Add(n);
        if (pr.DocumentationPredictionPerformed) result.DocumentationPredictionPerformed = true;
        foreach (var n in pr.DocumentationPredictionNotes)
            if (!result.DocumentationPredictionNotes.Contains(n)) result.DocumentationPredictionNotes.Add(n);
        result.Warnings.AddRange(pr.Warnings);

        foreach (var pc in pr.Controllers)
        {
            var ci = new ControllerInfo { Type = pc.Type!, Name = pc.Name, Framework = Framework.Plugin };
            foreach (var pe in pc.Endpoints)
            {
                var ep = new ApiEndpoint
                {
                    Controller = pe.Controller.Length > 0 ? pe.Controller : pc.Name,
                    ControllerFullName = pe.ControllerFullName.Length > 0 ? pe.ControllerFullName : pc.Type?.FullName ?? "",
                    Action = pe.Action,
                    HttpMethod = pe.HttpMethod.ToLowerInvariant(),
                    Path = pe.Path,
                    VerbSource = pe.VerbSource,
                    RouteSource = pe.RouteSource,
                    Signature = pe.Signature,
                    Body = pe.Body == null ? null : Convert(pe.Body),
                    ReturnType = pe.ReturnType,
                    ReturnTypeName = pe.ReturnTypeName,
                    HiddenFromApiExplorer = pe.HiddenFromApiExplorer,
                    RequiresAuth = pe.RequiresAuth,
                    AllowAnonymous = pe.AllowAnonymous,
                    UnauthenticatedReason = pe.UnauthenticatedReason,
                    Obsolete = pe.Obsolete,
                    ObsoleteMessage = pe.ObsoleteMessage,
                    Summary = pe.Summary,
                    ApiVersion = pe.ApiVersion,
                    PredictedDocHidden = pe.PredictedDocHidden,
                    PredictedDocHiddenReason = pe.PredictedDocHiddenReason,
                    PredictedDocHiddenCategory = pe.PredictedDocHiddenCategory,
                    PredictedDocConditionalReason = pe.PredictedDocConditionalReason
                };
                foreach (var p in pe.Parameters) ep.Parameters.Add(Convert(p));
                ep.AuthNotes.AddRange(pe.AuthNotes);
                ep.Notes.AddRange(pe.Notes);
                foreach (var d in pe.DocumentedResponses)
                    ep.DocumentedResponses.Add(new DocumentedResponse { Status = d.Status, Description = d.Description, Source = d.Source });
                ci.Endpoints.Add(ep);
            }
            result.Controllers.Add(ci);
        }
    }

    private static ApiParameter Convert(PluginParameter p) => new()
    {
        Name = p.Name,
        In = p.In,
        Type = p.Type,
        TypeName = p.TypeName,
        Required = p.Required,
        HasDefault = p.HasDefault,
        Default = p.Default,
        BindingSource = p.BindingSource,
        Description = p.Description
    };

    /// <summary>Plugin load context that shares RestToOpenApi.Abstractions and Mono.Cecil with the host, so the
    /// plugin interface and Cecil metadata types keep a single identity regardless of what sits next to the plugin.</summary>
    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private static readonly HashSet<string> Shared = new(StringComparer.OrdinalIgnoreCase) { "RestToOpenApi.Abstractions", "Mono.Cecil", "Mono.Cecil.Rocks", "Mono.Cecil.Mdb", "Mono.Cecil.Pdb" };

        public PluginLoadContext(string pluginPath) : base("plugin:" + System.IO.Path.GetFileNameWithoutExtension(pluginPath), isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name != null && Shared.Contains(assemblyName.Name))
            {
                var loaded = Default.Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
                if (loaded != null) return loaded;
                var hostCopy = System.IO.Path.Combine(AppContext.BaseDirectory, assemblyName.Name + ".dll");
                if (File.Exists(hostCopy)) return Default.LoadFromAssemblyPath(hostCopy);
                return null; // fall back to default probing
            }
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
