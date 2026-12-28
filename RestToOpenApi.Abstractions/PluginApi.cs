using Mono.Cecil;

namespace RestToOpenApi.Plugins;

/// <summary>
/// Extension point for REST frameworks that RestToOpenApi does not support out of the box
/// (for example in-house or interface-based routing frameworks). Load a plugin with
/// <c>--plugin &lt;path-to-dll&gt;</c> (repeatable). A plugin assembly must contain at least one
/// public, non-abstract class implementing <see cref="IApiExtractorPlugin"/> with a public parameterless constructor.
/// </summary>
/// <remarks>
/// Plugins are loaded into their own <see cref="System.Runtime.Loader.AssemblyLoadContext"/>, but
/// RestToOpenApi.Abstractions and Mono.Cecil are always shared with the host so that interface and
/// metadata types have a single identity.
/// </remarks>
public interface IApiExtractorPlugin
{
    /// <summary>Display name of the plugin.</summary>
    string Name { get; }

    /// <summary>Return true if this plugin recognises the assembly and wants to analyse it.</summary>
    bool CanAnalyze(PluginContext context);

    /// <summary>Recover services/controllers and operations and add them to <paramref name="result"/>.</summary>
    void Extract(PluginContext context, PluginAnalysisResult result);

    /// <summary>Optional: add evidence that the assembly (or its host) supports Swagger/OpenAPI documentation.</summary>
    void DetectSwagger(PluginContext context, PluginSwaggerDetection detection) { }
}

/// <summary>Information about the assembly being analysed.</summary>
public sealed class PluginContext
{
    public PluginContext(ModuleDefinition module, string assemblyPath, bool includeOptions, string pathBase)
    {
        Module = module;
        AssemblyPath = assemblyPath;
        IncludeOptions = includeOptions;
        PathBase = pathBase ?? "";
    }

    /// <summary>The target assembly, read with Mono.Cecil (metadata only).</summary>
    public ModuleDefinition Module { get; }
    public string AssemblyPath { get; }
    /// <summary>False when the user passed --exclude-options.</summary>
    public bool IncludeOptions { get; }
    /// <summary>Prefix to add to every path (--path-base), without leading/trailing slashes handling guarantees; may be empty.</summary>
    public string PathBase { get; }
    /// <summary>Folder containing the target assembly.</summary>
    public string AssemblyDirectory => Path.GetDirectoryName(Path.GetFullPath(AssemblyPath)) ?? ".";
}

/// <summary>Results contributed by plugins. The host merges them into its own analysis.</summary>
public sealed class PluginAnalysisResult
{
    /// <summary>Services/controllers found by plugins.</summary>
    public List<PluginController> Controllers { get; } = new();
    /// <summary>Framework label shown in reports, e.g. the name of the framework the plugin supports.</summary>
    public string? FrameworkName { get; set; }
    public List<string> Notes { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>Global authentication/authorization mechanisms that apply to every operation unless it opts out.</summary>
    public List<string> GlobalAuthFilters { get; } = new();
    /// <summary>Set by a plugin that predicts, from the assemblies alone, which recovered operations the framework's own
    /// runtime documentation generator would omit. When true the reports include a
    /// "Predicted Undocumented / Hidden Endpoints" section.</summary>
    public bool DocumentationPredictionPerformed { get; set; }
    /// <summary>Notes describing how the documentation prediction was made (rules applied, limits).</summary>
    public List<string> DocumentationPredictionNotes { get; } = new();
}

public sealed class PluginSwaggerDetection
{
    public List<string> Evidence { get; } = new();
    /// <summary>Swagger/OpenAPI JSON documents found by the plugin that could be diffed against.</summary>
    public List<string> DocumentCandidates { get; } = new();
}

public sealed class PluginController
{
    /// <summary>The controller/service type (used for decompiled output and descriptions).</summary>
    public TypeDefinition Type { get; set; } = null!;
    public string Name { get; set; } = "";
    public List<PluginEndpoint> Endpoints { get; } = new();
}

public sealed class PluginParameter
{
    public string Name { get; set; } = "";
    /// <summary>path, query, header, body or form.</summary>
    public string In { get; set; } = "query";
    /// <summary>Parameter type; used to build the OpenAPI schema. May be null for an unknown type (emitted as string).</summary>
    public TypeReference? Type { get; set; }
    public string TypeName { get; set; } = "";
    public bool Required { get; set; }
    public bool HasDefault { get; set; }
    public object? Default { get; set; }
    public string? BindingSource { get; set; }
    public string? Description { get; set; }
}

public sealed class PluginDocumentedResponse
{
    public string Status { get; set; } = "default";
    public string Description { get; set; } = "";
    /// <summary>Label appended to the response description, e.g. the attribute that declared it.</summary>
    public string? Source { get; set; }
}

public sealed class PluginEndpoint
{
    public string Controller { get; set; } = "";
    public string ControllerFullName { get; set; } = "";
    public string Action { get; set; } = "";
    /// <summary>Lower-case HTTP verb.</summary>
    public string HttpMethod { get; set; } = "get";
    public string Path { get; set; } = "/";
    public string VerbSource { get; set; } = "";
    public string RouteSource { get; set; } = "";
    public string Signature { get; set; } = "";
    public List<PluginParameter> Parameters { get; } = new();
    public PluginParameter? Body { get; set; }
    public TypeReference? ReturnType { get; set; }
    public string ReturnTypeName { get; set; } = "";
    /// <summary>True if the operation is excluded from generated API documentation (hidden route).</summary>
    public bool HiddenFromApiExplorer { get; set; }
    public bool RequiresAuth { get; set; }
    /// <summary>True if the operation explicitly opts out of authentication (e.g. [AllowAnonymous]).</summary>
    public bool AllowAnonymous { get; set; }
    /// <summary>Optional explanation of why the operation does not require authentication, shown in the
    /// "Unauthenticated / Anonymous Endpoints" report section. When empty the host derives one.</summary>
    public string? UnauthenticatedReason { get; set; }
    public List<string> AuthNotes { get; } = new();
    public bool Obsolete { get; set; }
    public string? ObsoleteMessage { get; set; }
    public List<string> Notes { get; } = new();
    public string? Summary { get; set; }
    public int? ApiVersion { get; set; }
    public List<PluginDocumentedResponse> DocumentedResponses { get; } = new();
    /// <summary>True when the plugin predicts that the framework's own documentation generator omits this operation
    /// from every document it generates (hidden/filtered), as opposed to merely belonging to another API version.</summary>
    public bool PredictedDocHidden { get; set; }
    /// <summary>Why the operation is predicted to be omitted from the generated documentation.</summary>
    public string? PredictedDocHiddenReason { get; set; }
    /// <summary>Short category of the prediction, e.g. "hidden-attribute", "filtered-framework-service".</summary>
    public string? PredictedDocHiddenCategory { get; set; }
    /// <summary>Set when the operation may be omitted from the generated documentation depending on runtime
    /// configuration or the caller, which cannot be decided from the assemblies alone.</summary>
    public string? PredictedDocConditionalReason { get; set; }
}
