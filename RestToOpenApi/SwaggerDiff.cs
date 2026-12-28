using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mono.Cecil;

namespace RestToOpenApi;

internal sealed class SwaggerOperation
{
    public string Method = "";
    public string Path = "";
    public string OperationId = "";
    public List<string> Parameters = new(); // "in:name"
    public bool Deprecated;
    public string Key => Method.ToUpperInvariant() + " " + Path;
}

internal sealed class SwaggerDocument
{
    public string Source = "";
    public string Version = "";
    public string Title = "";
    public List<SwaggerOperation> Operations = new();
}

internal sealed class SwaggerDetection
{
    public List<string> Evidence = new();
    public List<string> DocumentCandidates = new();
    public bool Detected => Evidence.Count > 0 || DocumentCandidates.Count > 0;
}

internal static class SwaggerDiff
{
    private static readonly string[] Methods = { "get", "put", "post", "delete", "options", "head", "patch", "trace" };

    public static SwaggerDetection Detect(ModuleDefinition module, string assemblyPath)
    {
        var det = new SwaggerDetection();
        foreach (var r in module.AssemblyReferences)
        {
            var n = r.Name;
            if (n.Contains("Swagger", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Swashbuckle", StringComparison.OrdinalIgnoreCase) || n.StartsWith("NSwag", StringComparison.OrdinalIgnoreCase) || n.Contains("OpenApi", StringComparison.OrdinalIgnoreCase))
                det.Evidence.Add($"Assembly reference: {n} {r.Version}");
        }
        foreach (var t in CecilUtil.AllTypes(module))
        {
            if (t.Name.Contains("Swagger", StringComparison.OrdinalIgnoreCase) || t.Name.Contains("OpenApi", StringComparison.OrdinalIgnoreCase))
                det.Evidence.Add($"Type: {t.FullName}");
            foreach (var a in t.CustomAttributes)
                if (a.AttributeType.Namespace.Contains("Swagger", StringComparison.OrdinalIgnoreCase) || a.AttributeType.Name.StartsWith("Swagger", StringComparison.Ordinal))
                { det.Evidence.Add($"Swagger attribute on {t.FullName}: {a.AttributeType.FullName}"); break; }
        }

        foreach (var res in module.Resources)
        {
            var n = res.Name;
            if ((n.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                && (n.Contains("swagger", StringComparison.OrdinalIgnoreCase) || n.Contains("openapi", StringComparison.OrdinalIgnoreCase)))
            {
                det.Evidence.Add($"Embedded resource: {n}");
                if (res is EmbeddedResource er && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var dir = Path.Combine(Path.GetTempPath(), "resttoopenapi-embedded");
                    Directory.CreateDirectory(dir);
                    var file = Path.Combine(dir, Path.GetFileName(n));
                    File.WriteAllBytes(file, er.GetResourceData());
                    det.DocumentCandidates.Add(file);
                }
            }
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(assemblyPath)) ?? ".";
        var searchDirs = new List<string> { folder };
        foreach (var sub in new[] { "swagger", "swagger/v1", "wwwroot", "wwwroot/swagger", "wwwroot/swagger/v1", "App_Data", "docs" })
        {
            var d = Path.Combine(folder, sub);
            if (Directory.Exists(d)) searchDirs.Add(d);
        }
        foreach (var d in searchDirs)
        {
            foreach (var f in Directory.EnumerateFiles(d))
            {
                var fn = Path.GetFileName(f);
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".json" && ext != ".yaml" && ext != ".yml") continue;
                bool nameHit = fn.Contains("swagger", StringComparison.OrdinalIgnoreCase) || fn.Contains("openapi", StringComparison.OrdinalIgnoreCase);
                if (!nameHit && ext == ".json" && LooksLikeOpenApi(f)) nameHit = true;
                if (nameHit && !det.DocumentCandidates.Contains(f)) det.DocumentCandidates.Add(f);
            }
        }
        return det;
    }

    private static bool LooksLikeOpenApi(string file)
    {
        try
        {
            if (new FileInfo(file).Length > 50_000_000) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.ValueKind == JsonValueKind.Object && (doc.RootElement.TryGetProperty("swagger", out _) || doc.RootElement.TryGetProperty("openapi", out _)) && doc.RootElement.TryGetProperty("paths", out _);
        }
        catch { return false; }
    }

    public static SwaggerDocument Load(string file)
    {
        var text = File.ReadAllText(file);
        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !text.TrimStart().StartsWith('{'))
            throw new NotSupportedException($"{file}: only JSON Swagger/OpenAPI documents are supported (convert YAML to JSON first).");
        var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject
                   ?? throw new InvalidDataException(file + " is not a JSON object");
        var doc = new SwaggerDocument { Source = file };
        doc.Version = root["openapi"]?.ToString() ?? (root["swagger"] != null ? "swagger " + root["swagger"] : "unknown");
        doc.Title = root["info"]?["title"]?.ToString() ?? "";
        string basePath = root["basePath"]?.ToString() ?? "";
        if (root["servers"] is JsonArray servers && servers.Count > 0 && servers[0]?["url"]?.ToString() is string su)
        {
            // server url may contain a path prefix
            var m = Regex.Match(su, @"^https?://[^/]+(/.*)$");
            if (m.Success) basePath = m.Groups[1].Value;
            else if (su.StartsWith('/')) basePath = su;
        }
        if (root["paths"] is not JsonObject paths) return doc;
        foreach (var (p, item) in paths)
        {
            if (item is not JsonObject po) continue;
            var pathLevelParams = ReadParams(po["parameters"] as JsonArray, root);
            foreach (var method in Methods)
            {
                if (po[method] is not JsonObject op) continue;
                var so = new SwaggerOperation
                {
                    Method = method,
                    Path = CombinePath(basePath, p),
                    OperationId = op["operationId"]?.ToString() ?? "",
                    Deprecated = op["deprecated"] is JsonValue dv && dv.TryGetValue<bool>(out var dep) && dep
                };
                so.Parameters.AddRange(pathLevelParams);
                so.Parameters.AddRange(ReadParams(op["parameters"] as JsonArray, root));
                if (op["requestBody"] is JsonObject)
                    so.Parameters.Add("body:body");
                doc.Operations.Add(so);
            }
        }
        return doc;
    }

    private static List<string> ReadParams(JsonArray? arr, JsonObject root)
    {
        var list = new List<string>();
        if (arr == null) return list;
        foreach (var p in arr)
        {
            if (p is not JsonObject po) continue;
            if (po["$ref"]?.ToString() is string r)
            {
                var resolved = ResolveRef(root, r) as JsonObject;
                if (resolved == null) continue;
                po = resolved;
            }
            var name = po["name"]?.ToString() ?? "";
            var loc = po["in"]?.ToString() ?? "query";
            if (loc == "formData") loc = "body";
            list.Add(loc + ":" + name);
        }
        return list;
    }

    private static JsonNode? ResolveRef(JsonObject root, string r)
    {
        if (!r.StartsWith("#/")) return null;
        JsonNode? cur = root;
        foreach (var part in r.Substring(2).Split('/'))
        {
            if (cur is JsonObject o) cur = o[part.Replace("~1", "/").Replace("~0", "~")];
            else return null;
        }
        return cur;
    }

    private static string CombinePath(string basePath, string p)
    {
        basePath = (basePath ?? "").Trim('/');
        p = p.Trim('/');
        return "/" + (basePath.Length > 0 ? basePath + "/" : "") + p;
    }

    public static string Normalize(string path)
    {
        var s = Regex.Replace(path, @"\{[^}]*\}", "{}");
        s = Regex.Replace(s, "/+", "/").TrimEnd('/');
        if (s.Length == 0) s = "/";
        return s.ToLowerInvariant();
    }

    public sealed class DiffResult
    {
        public List<ApiEndpoint> MissingFromSwagger = new();
        public List<SwaggerOperation> OnlyInSwagger = new();
        public List<(ApiEndpoint dll, SwaggerOperation sw, List<string> diffs)> ParameterDiffs = new();
        public List<(ApiEndpoint dll, SwaggerOperation sw)> Matched = new();
        public int SwaggerOperations;
        public int DllOperations;
    }

    public static DiffResult Compare(AnalysisResult analysis, SwaggerDocument sw)
    {
        var diff = new DiffResult { SwaggerOperations = sw.Operations.Count, DllOperations = analysis.Endpoints.Count };
        var swByKey = new Dictionary<string, SwaggerOperation>();
        foreach (var o in sw.Operations) swByKey[o.Method.ToLowerInvariant() + " " + Normalize(o.Path)] = o;
        var matchedSw = new HashSet<string>();

        foreach (var ep in analysis.Endpoints)
        {
            var key = ep.HttpMethod.ToLowerInvariant() + " " + Normalize(ep.Path);
            if (swByKey.TryGetValue(key, out var so))
            {
                matchedSw.Add(key);
                diff.Matched.Add((ep, so));
                var diffs = ParamDiff(ep, so);
                if (diffs.Count > 0) diff.ParameterDiffs.Add((ep, so, diffs));
            }
            else
            {
                ep.MissingFromSwagger = true;
                diff.MissingFromSwagger.Add(ep);
            }
        }
        foreach (var (key, so) in swByKey)
            if (!matchedSw.Contains(key)) diff.OnlyInSwagger.Add(so);
        return diff;
    }

    private static List<string> ParamDiff(ApiEndpoint ep, SwaggerOperation so)
    {
        var diffs = new List<string>();
        var dllParams = ep.Parameters.Select(p => p.In + ":" + p.Name.ToLowerInvariant()).ToHashSet();
        var swParams = so.Parameters.Where(p => !p.StartsWith("body:")).Select(p => p.Split(':')[0] + ":" + p.Substring(p.IndexOf(':') + 1).ToLowerInvariant()).ToHashSet();
        // path parameter names can differ between docs; compare path params by count only
        var dllPath = dllParams.Count(p => p.StartsWith("path:"));
        var swPath = swParams.Count(p => p.StartsWith("path:"));
        if (dllPath != swPath) diffs.Add($"path parameter count differs (DLL {dllPath}, Swagger {swPath})");
        foreach (var p in dllParams.Where(p => p.StartsWith("query:") || p.StartsWith("header:")))
            if (!swParams.Contains(p)) diffs.Add($"parameter {p} in DLL but not in Swagger");
        foreach (var p in swParams.Where(p => p.StartsWith("query:") || p.StartsWith("header:")))
            if (!dllParams.Contains(p)) diffs.Add($"parameter {p} in Swagger but not in DLL");
        bool swBody = so.Parameters.Any(p => p.StartsWith("body:"));
        if (ep.Body != null && !swBody) diffs.Add("request body in DLL but not in Swagger");
        if (ep.Body == null && swBody) diffs.Add("request body in Swagger but not in DLL");
        return diffs;
    }

    private static string Cell(string s) => s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

    /// <summary>Section listing operations that a plugin predicts the framework's own runtime documentation generator omits.</summary>
    private static void AppendPredictedUndocumentedSection(StringBuilder sb, AnalysisResult a)
    {
        if (!a.DocumentationPredictionPerformed) return;
        var hidden = a.Endpoints.Where(e => e.PredictedDocHidden).ToList();
        var conditional = a.Endpoints.Where(e => !e.PredictedDocHidden && !string.IsNullOrEmpty(e.PredictedDocConditionalReason)).ToList();
        sb.AppendLine("## Predicted Undocumented / Hidden Endpoints (no generated spec needed)");
        sb.AppendLine();
        sb.AppendLine("Computed from the assemblies alone by predicting which recovered operations the framework's own runtime documentation generator would omit. " +
                      "This is independent of the `--swagger` diff (which compares against a supplied generated document) and of the unauthenticated callout below.");
        sb.AppendLine();
        foreach (var n in a.DocumentationPredictionNotes) sb.AppendLine("- " + n);
        if (a.DocumentationPredictionNotes.Count > 0) sb.AppendLine();
        if (hidden.Count == 0)
            sb.AppendLine($"None predicted: all {a.Endpoints.Count} recovered operation(s) are predicted to appear in the generated documentation of the API version(s) they belong to.");
        else
        {
            sb.AppendLine($"> **{hidden.Count} of {a.Endpoints.Count} operation(s) are predicted to be omitted from the generated documentation.**");
            sb.AppendLine();
            sb.AppendLine("| # | Method | Path | Controller.Action | Category | Reason | Auth |");
            sb.AppendLine("|---|---|---|---|---|---|---|");
            int i = 0;
            foreach (var e in hidden.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.HttpMethod))
                sb.AppendLine($"| {++i} | {e.HttpMethod.ToUpperInvariant()} | `{e.Path}` | {Cell(e.Controller + "." + e.Action)} | {Cell(e.PredictedDocHiddenCategory ?? "")} | {Cell(e.PredictedDocHiddenReason ?? "")} | {(e.IsUnauthenticated ? "unauthenticated" : "required")} |");
        }
        sb.AppendLine();
        if (conditional.Count > 0)
        {
            sb.AppendLine($"### Conditionally undocumented ({conditional.Count} operation(s), depends on runtime configuration or caller)");
            sb.AppendLine();
            sb.AppendLine("| # | Method | Path | Controller.Action | Condition |");
            sb.AppendLine("|---|---|---|---|---|");
            int j = 0;
            foreach (var e in conditional.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.HttpMethod))
                sb.AppendLine($"| {++j} | {e.HttpMethod.ToUpperInvariant()} | `{e.Path}` | {Cell(e.Controller + "." + e.Action)} | {Cell(e.PredictedDocConditionalReason ?? "")} |");
            sb.AppendLine();
        }
    }

    /// <summary>Prominent section listing every operation that can be called without authentication.</summary>
    private static void AppendUnauthenticatedSection(StringBuilder sb, AnalysisResult a)
    {
        var unauth = a.Endpoints.Where(e => e.IsUnauthenticated).ToList();
        int explicitAnon = unauth.Count(e => e.AllowAnonymous);
        int noAuth = unauth.Count - explicitAnon;
        sb.AppendLine("## Unauthenticated / Anonymous Endpoints");
        sb.AppendLine();
        if (unauth.Count == 0)
        {
            sb.AppendLine($"None: all {a.Endpoints.Count} recovered operation(s) require authentication.");
            sb.AppendLine();
            return;
        }
        sb.AppendLine($"> **{unauth.Count} of {a.Endpoints.Count} operation(s) do not require authentication.** " +
                      $"{explicitAnon} explicitly allow anonymous access ([AllowAnonymous]); " +
                      $"{noAuth} have no [Authorize] (or other authentication/authorization attribute) and no global authentication filter was detected.");
        sb.AppendLine(">");
        sb.AppendLine("> These operations should be reviewed first: anything reachable without credentials is exposed to unauthenticated callers.");
        sb.AppendLine();
        if (a.Routing.GlobalAuthFilters.Count > 0)
            sb.AppendLine("Global authentication filter(s) detected: " + string.Join(", ", a.Routing.GlobalAuthFilters) + ". Operations listed below opt out of them or are not covered by them.");
        else
            sb.AppendLine("No global authentication filter was detected in this assembly (authentication may still be enforced by the host, a reverse proxy or code inside the action).");
        sb.AppendLine();
        sb.AppendLine("| # | Method | Path | Controller.Action | Parameters / body | Why unauthenticated |");
        sb.AppendLine("|---|---|---|---|---|---|");
        int i = 0;
        foreach (var e in unauth.OrderBy(e => e.AllowAnonymous ? 0 : 1).ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.HttpMethod))
        {
            var ps = e.Parameters.Select(p => $"{p.Name} ({p.In}, {p.TypeName})").ToList();
            if (e.Body != null) ps.Add($"body: {e.Body.Name} ({e.Body.TypeName})");
            sb.AppendLine($"| {++i} | {e.HttpMethod.ToUpperInvariant()} | `{e.Path}` | {Cell(e.Controller + "." + e.Action)} | {Cell(string.Join(", ", ps))} | {Cell(e.UnauthenticatedReasonText)} |");
        }
        sb.AppendLine();
    }

    public static string ToMarkdown(AnalysisResult a, SwaggerDetection det, SwaggerDocument? sw, DiffResult? diff)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# RestToOpenApi report: " + a.AssemblyName);
        sb.AppendLine();

        AppendPredictedUndocumentedSection(sb, a);
        AppendUnauthenticatedSection(sb, a);
        sb.AppendLine($"- Assembly: `{a.AssemblyPath}`");
        sb.AppendLine($"- Framework: {a.Routing.FrameworkDisplay}");
        sb.AppendLine($"- Controllers: {a.Controllers.Count}");
        sb.AppendLine($"- Operations: {a.Endpoints.Count}");
        sb.AppendLine($"- Operations marked hidden from API explorer: {a.Endpoints.Count(e => e.HiddenFromApiExplorer)}");
        sb.AppendLine($"- Unauthenticated / anonymous operations: {a.Endpoints.Count(e => e.IsUnauthenticated)} of {a.Endpoints.Count}");
        if (a.Routing.PluginsUsed.Count > 0) sb.AppendLine("- Plugins: " + string.Join(", ", a.Routing.PluginsUsed));
        sb.AppendLine($"- Conventional routes: {(a.Routing.ConventionalRoutes.Count == 0 ? "(none found)" : string.Join(", ", a.Routing.ConventionalRoutes.Select(r => "`" + r.Template + "`")))}");
        if (a.Routing.GlobalAuthFilters.Count > 0) sb.AppendLine("- Global auth filters: " + string.Join(", ", a.Routing.GlobalAuthFilters));
        sb.AppendLine();
        sb.AppendLine("## Swagger/OpenAPI detection");
        sb.AppendLine();
        if (!det.Detected && sw == null) sb.AppendLine("No Swagger/OpenAPI configuration, references or documents were detected.");
        foreach (var e in det.Evidence) sb.AppendLine("- " + e);
        foreach (var c in det.DocumentCandidates) sb.AppendLine("- Document candidate: `" + c + "`");
        sb.AppendLine();

        if (sw != null && diff != null)
        {
            sb.AppendLine($"## Diff against `{sw.Source}` ({sw.Version}{(sw.Title.Length > 0 ? ", " + sw.Title : "")})");
            sb.AppendLine();
            sb.AppendLine($"- Operations in DLL: {diff.DllOperations}");
            sb.AppendLine($"- Operations in Swagger document: {diff.SwaggerOperations}");
            sb.AppendLine($"- Matched: {diff.Matched.Count}");
            sb.AppendLine($"- In DLL but missing from Swagger: {diff.MissingFromSwagger.Count}");
            sb.AppendLine($"- In Swagger but not found in DLL: {diff.OnlyInSwagger.Count}");
            sb.AppendLine($"- Matched with parameter differences: {diff.ParameterDiffs.Count}");
            sb.AppendLine();
            sb.AppendLine("### In DLL but missing from Swagger (undocumented / hidden)");
            sb.AppendLine();
            if (diff.MissingFromSwagger.Count == 0) sb.AppendLine("None.");
            else
            {
                sb.AppendLine("| Method | Path | Controller.Action | Hidden flag | Auth |");
                sb.AppendLine("|---|---|---|---|---|");
                foreach (var e in diff.MissingFromSwagger.OrderBy(e => e.Path).ThenBy(e => e.HttpMethod))
                    sb.AppendLine($"| {e.HttpMethod.ToUpperInvariant()} | `{e.Path}` | {e.Controller}.{e.Action} | {(e.HiddenFromApiExplorer ? "IgnoreApi" : "")} | {(e.AllowAnonymous ? "anonymous" : e.RequiresAuth ? "required" : "")} |");
            }
            sb.AppendLine();
            sb.AppendLine("### In Swagger but not found in DLL");
            sb.AppendLine();
            if (diff.OnlyInSwagger.Count == 0) sb.AppendLine("None.");
            else
            {
                sb.AppendLine("| Method | Path | operationId |");
                sb.AppendLine("|---|---|---|");
                foreach (var o in diff.OnlyInSwagger.OrderBy(o => o.Path).ThenBy(o => o.Method))
                    sb.AppendLine($"| {o.Method.ToUpperInvariant()} | `{o.Path}` | {o.OperationId} |");
            }
            sb.AppendLine();
            sb.AppendLine("### Parameter differences on matched operations");
            sb.AppendLine();
            if (diff.ParameterDiffs.Count == 0) sb.AppendLine("None.");
            foreach (var (dll, _, diffs) in diff.ParameterDiffs)
            {
                sb.AppendLine($"- **{dll.Key}** ({dll.Controller}.{dll.Action})");
                foreach (var d in diffs) sb.AppendLine("  - " + d);
            }
            sb.AppendLine();
        }

        sb.AppendLine("## All operations found in the DLL");
        sb.AppendLine();
        sb.AppendLine("| Method | Path | Controller.Action | Verb source | Parameters | Body | Returns | Auth |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var e in a.Endpoints.OrderBy(e => e.Controller).ThenBy(e => e.Path).ThenBy(e => e.HttpMethod))
        {
            var ps = string.Join(", ", e.Parameters.Select(p => $"{p.Name} ({p.In}, {p.TypeName})"));
            sb.AppendLine($"| {e.HttpMethod.ToUpperInvariant()} | `{e.Path}` | {e.Controller}.{e.Action} | {e.VerbSource} | {ps} | {(e.Body == null ? "" : e.Body.TypeName)} | {e.ReturnTypeName} | {(e.AllowAnonymous ? "anonymous" : e.RequiresAuth ? "required" : "")} |");
        }
        if (a.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Warnings");
            foreach (var w in a.Warnings) sb.AppendLine("- " + w);
        }
        return sb.ToString();
    }

    public static JsonObject ToJson(AnalysisResult a, SwaggerDetection det, SwaggerDocument? sw, DiffResult? diff)
    {
        var o = new JsonObject
        {
            ["assembly"] = a.AssemblyPath,
            ["framework"] = a.Routing.FrameworkDisplay,
            ["controllers"] = a.Controllers.Count,
            ["operations"] = a.Endpoints.Count,
            ["hiddenFromApiExplorer"] = a.Endpoints.Count(e => e.HiddenFromApiExplorer),
            ["unauthenticated"] = a.Endpoints.Count(e => e.IsUnauthenticated),
            ["unauthenticatedExplicitAllowAnonymous"] = a.Endpoints.Count(e => e.IsUnauthenticated && e.AllowAnonymous),
            ["unauthenticatedNoAuthConfigured"] = a.Endpoints.Count(e => e.IsUnauthenticated && !e.AllowAnonymous),
            ["plugins"] = new JsonArray(a.Routing.PluginsUsed.Select(p => (JsonNode)p).ToArray()),
            ["swaggerDetected"] = det.Detected || sw != null,
            ["swaggerEvidence"] = new JsonArray(det.Evidence.Select(e => (JsonNode)e).ToArray()),
            ["swaggerCandidates"] = new JsonArray(det.DocumentCandidates.Select(e => (JsonNode)e).ToArray())
        };
        if (sw != null && diff != null)
        {
            o["comparedWith"] = sw.Source;
            o["swaggerVersion"] = sw.Version;
            o["matched"] = diff.Matched.Count;
            o["missingFromSwagger"] = new JsonArray(diff.MissingFromSwagger.Select(e => (JsonNode)EndpointJson(e)).ToArray());
            o["onlyInSwagger"] = new JsonArray(diff.OnlyInSwagger.Select(e => (JsonNode)new JsonObject { ["method"] = e.Method.ToUpperInvariant(), ["path"] = e.Path, ["operationId"] = e.OperationId }).ToArray());
            o["parameterDifferences"] = new JsonArray(diff.ParameterDiffs.Select(d => (JsonNode)new JsonObject
            {
                ["method"] = d.dll.HttpMethod.ToUpperInvariant(),
                ["path"] = d.dll.Path,
                ["action"] = d.dll.Controller + "." + d.dll.Action,
                ["differences"] = new JsonArray(d.diffs.Select(x => (JsonNode)x).ToArray())
            }).ToArray());
        }
        o["unauthenticatedEndpoints"] = new JsonArray(a.Endpoints.Where(e => e.IsUnauthenticated)
            .OrderBy(e => e.AllowAnonymous ? 0 : 1).ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.HttpMethod)
            .Select(e => (JsonNode)UnauthenticatedJson(e)).ToArray());
        if (a.DocumentationPredictionPerformed)
        {
            o["documentationPredictionPerformed"] = true;
            o["documentationPredictionNotes"] = new JsonArray(a.DocumentationPredictionNotes.Select(n => (JsonNode)n).ToArray());
            o["predictedUndocumentedEndpoints"] = new JsonArray(a.Endpoints.Where(e => e.PredictedDocHidden)
                .OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.HttpMethod)
                .Select(e => (JsonNode)PredictedJson(e)).ToArray());
            o["conditionallyUndocumentedEndpoints"] = new JsonArray(a.Endpoints.Where(e => !e.PredictedDocHidden && !string.IsNullOrEmpty(e.PredictedDocConditionalReason))
                .OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.HttpMethod)
                .Select(e => (JsonNode)PredictedJson(e)).ToArray());
        }
        o["endpoints"] = new JsonArray(a.Endpoints.Select(e => (JsonNode)EndpointJson(e)).ToArray());
        return o;
    }

    private static JsonObject EndpointJson(ApiEndpoint e) => new()
    {
        ["method"] = e.HttpMethod.ToUpperInvariant(),
        ["path"] = e.Path,
        ["controller"] = e.ControllerFullName,
        ["action"] = e.Action,
        ["signature"] = e.Signature,
        ["verbSource"] = e.VerbSource,
        ["routeSource"] = e.RouteSource,
        ["parameters"] = new JsonArray(e.Parameters.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["in"] = p.In, ["type"] = p.TypeName, ["required"] = p.Required }).ToArray()),
        ["body"] = e.Body == null ? null : e.Body.TypeName,
        ["returns"] = e.ReturnTypeName,
        ["hiddenFromApiExplorer"] = e.HiddenFromApiExplorer,
        ["missingFromSwagger"] = e.MissingFromSwagger,
        ["predictedDocHidden"] = e.PredictedDocHidden,
        ["predictedDocHiddenReason"] = e.PredictedDocHidden ? e.PredictedDocHiddenReason : null,
        ["requiresAuth"] = e.RequiresAuth,
        ["allowAnonymous"] = e.AllowAnonymous,
        ["authRequired"] = e.RequiresAuth,
        ["unauthenticatedReason"] = e.IsUnauthenticated ? e.UnauthenticatedReasonText : null
    };

    private static JsonObject PredictedJson(ApiEndpoint e) => new()
    {
        ["method"] = e.HttpMethod.ToUpperInvariant(),
        ["path"] = e.Path,
        ["controller"] = e.Controller,
        ["controllerFullName"] = e.ControllerFullName,
        ["action"] = e.Action,
        ["apiVersion"] = e.ApiVersion,
        ["category"] = e.PredictedDocHidden ? e.PredictedDocHiddenCategory : "conditional",
        ["reason"] = e.PredictedDocHidden ? e.PredictedDocHiddenReason : e.PredictedDocConditionalReason,
        ["requiresAuth"] = e.RequiresAuth
    };

    private static JsonObject UnauthenticatedJson(ApiEndpoint e) => new()
    {
        ["method"] = e.HttpMethod.ToUpperInvariant(),
        ["path"] = e.Path,
        ["controller"] = e.Controller,
        ["controllerFullName"] = e.ControllerFullName,
        ["action"] = e.Action,
        ["signature"] = e.Signature,
        ["parameters"] = new JsonArray(e.Parameters.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["in"] = p.In, ["type"] = p.TypeName, ["required"] = p.Required }).ToArray()),
        ["body"] = e.Body == null ? null : new JsonObject { ["name"] = e.Body.Name, ["type"] = e.Body.TypeName },
        ["returns"] = e.ReturnTypeName,
        ["allowAnonymous"] = e.AllowAnonymous,
        ["kind"] = e.UnauthenticatedKind,
        ["reason"] = e.UnauthenticatedReasonText,
        ["hiddenFromApiExplorer"] = e.HiddenFromApiExplorer
    };
}
