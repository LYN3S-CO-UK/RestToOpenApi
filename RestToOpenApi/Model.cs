using Mono.Cecil;

namespace RestToOpenApi;

internal enum Framework { Unknown, AspNetWebApi2, AspNetCore, AspNetMvc, Plugin }

internal sealed class RouteTemplateInfo
{
    public string Name { get; set; } = "";
    public string Template { get; set; } = "";
    /// <summary>Placeholder names whose default is RouteParameter.Optional (may be omitted).</summary>
    public HashSet<string> OptionalParams { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Source { get; set; } = "";
    public bool HasController => Template.Contains("{controller", StringComparison.OrdinalIgnoreCase);
    public bool HasAction => Template.Contains("{action", StringComparison.OrdinalIgnoreCase);
}

internal sealed class RoutingInfo
{
    public Framework Framework { get; set; }
    public bool AttributeRoutingEnabled { get; set; }
    public List<RouteTemplateInfo> ConventionalRoutes { get; } = new();
    public List<string> Notes { get; } = new();
    /// <summary>Custom authentication/authorization filters registered globally (e.g. config.Filters.Add(new MyTokenAuthFilter())).</summary>
    public List<string> GlobalAuthFilters { get; } = new();
    public bool GlobalAuthorize { get; set; }
    /// <summary>Framework label supplied by a plugin (used when Framework == Plugin).</summary>
    public string? FrameworkLabel { get; set; }
    /// <summary>Plugins that analysed this assembly.</summary>
    public List<string> PluginsUsed { get; } = new();

    public string FrameworkDisplay => Framework == Framework.Plugin && !string.IsNullOrEmpty(FrameworkLabel) ? FrameworkLabel! : Framework.ToString();

    public RouteTemplateInfo PrimaryConventional
    {
        get
        {
            var c = ConventionalRoutes.FirstOrDefault(r => r.HasController);
            if (c != null) return c;
            return Framework == Framework.AspNetCore
                ? new RouteTemplateInfo { Name = "default", Template = "{controller}/{action}/{id}", Source = "ASP.NET Core default (assumed)" }
                : new RouteTemplateInfo { Name = "DefaultApi", Template = "api/{controller}/{id}", Source = "Web API default (assumed)", OptionalParams = { "id" } };
        }
    }
}

internal sealed class ApiParameter
{
    public string Name { get; set; } = "";
    /// <summary>path, query, header, body, form</summary>
    public string In { get; set; } = "query";
    public TypeReference? Type { get; set; }
    public string TypeName { get; set; } = "";
    public bool Required { get; set; }
    public bool HasDefault { get; set; }
    public object? Default { get; set; }
    public string? BindingSource { get; set; }
    public string? Description { get; set; }
}

internal sealed class ApiEndpoint
{
    public string Controller { get; set; } = "";
    public string ControllerFullName { get; set; } = "";
    public string Action { get; set; } = "";
    public string HttpMethod { get; set; } = "get";
    public string Path { get; set; } = "/";
    public string VerbSource { get; set; } = "";
    public string RouteSource { get; set; } = "";
    public string Signature { get; set; } = "";
    public List<ApiParameter> Parameters { get; } = new();
    public ApiParameter? Body { get; set; }
    public TypeReference? ReturnType { get; set; }
    public string ReturnTypeName { get; set; } = "";
    public bool HiddenFromApiExplorer { get; set; }
    public bool RequiresAuth { get; set; }
    public bool AllowAnonymous { get; set; }
    public List<string> AuthNotes { get; } = new();
    public bool Obsolete { get; set; }
    public string? ObsoleteMessage { get; set; }
    public List<string> Notes { get; } = new();
    public bool MissingFromSwagger { get; set; }
    /// <summary>Summary from XML documentation comments, if available.</summary>
    public string? Summary { get; set; }
    /// <summary>API version this operation belongs to, when a plugin expands versioned routes.</summary>
    public int? ApiVersion { get; set; }
    /// <summary>Responses declared with documentation attributes (supplied by plugins).</summary>
    public List<DocumentedResponse> DocumentedResponses { get; } = new();
    /// <summary>Plugin-supplied explanation of why the operation does not require authentication.</summary>
    public string? UnauthenticatedReason { get; set; }
    /// <summary>Predicted (from the assemblies alone) to be omitted from the framework's generated API documentation.</summary>
    public bool PredictedDocHidden { get; set; }
    public string? PredictedDocHiddenReason { get; set; }
    public string? PredictedDocHiddenCategory { get; set; }
    /// <summary>May be omitted from generated documentation depending on runtime configuration/caller.</summary>
    public string? PredictedDocConditionalReason { get; set; }

    /// <summary>True when the operation can be called without authentication.</summary>
    public bool IsUnauthenticated => !RequiresAuth;

    /// <summary>Why the operation does not require authentication (empty when it does).</summary>
    public string UnauthenticatedReasonText
    {
        get
        {
            if (RequiresAuth) return "";
            if (!string.IsNullOrEmpty(UnauthenticatedReason)) return UnauthenticatedReason!;
            if (AllowAnonymous) return "Explicit [AllowAnonymous]";
            return "No [Authorize] (or other authentication/authorization attribute) and no global authentication filter detected";
        }
    }

    /// <summary>Short category: "explicit-allow-anonymous" or "no-auth-configured".</summary>
    public string UnauthenticatedKind => AllowAnonymous ? "explicit-allow-anonymous" : "no-auth-configured";
    public string Key => HttpMethod.ToUpperInvariant() + " " + Path;
}

internal sealed class ControllerInfo
{
    public TypeDefinition Type { get; set; } = null!;
    public string Name { get; set; } = "";
    public Framework Framework { get; set; }
    public List<ApiEndpoint> Endpoints { get; } = new();
}

internal sealed class AnalysisResult
{
    public string AssemblyPath { get; set; } = "";
    public string AssemblyName { get; set; } = "";
    public string AssemblyVersion { get; set; } = "";
    public string RuntimeVersion { get; set; } = "";
    public RoutingInfo Routing { get; set; } = new();
    public List<ControllerInfo> Controllers { get; } = new();
    public List<ApiEndpoint> Endpoints => Controllers.SelectMany(c => c.Endpoints).ToList();
    public List<string> Warnings { get; } = new();
    /// <summary>True when a plugin predicted which operations the framework's own documentation generator would omit.</summary>
    public bool DocumentationPredictionPerformed { get; set; }
    public List<string> DocumentationPredictionNotes { get; } = new();
}

internal sealed class DocumentedResponse
{
    public string Status { get; set; } = "default";
    public string Description { get; set; } = "";
    /// <summary>Label appended to the response description, e.g. the attribute that declared it.</summary>
    public string? Source { get; set; }
}

/// <summary>Generic, name-based recognition of authentication/authorization types. Matches names containing
/// "Auth" (Authorize, Authentication, Authenticate, Auth...), "Jwt" or "Token", so no product-specific filter
/// names need to be hard-coded.</summary>
internal static class AuthNames
{
    public static bool LooksLikeAuth(string typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return false;
        if (typeName.Contains("AllowAnonymous", StringComparison.OrdinalIgnoreCase)) return false;
        return typeName.Contains("Auth", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Jwt", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Token", StringComparison.OrdinalIgnoreCase);
    }
}
