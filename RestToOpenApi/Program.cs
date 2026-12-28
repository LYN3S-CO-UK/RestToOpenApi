using System.Text.Json;
using Mono.Cecil;
using RestToOpenApi;

var cli = CliOptions.Parse(args);
if (cli == null || cli.Help)
{
    CliOptions.PrintHelp();
    return cli == null ? 1 : 0;
}
if (!File.Exists(cli.AssemblyPath))
{
    Console.Error.WriteLine("Assembly not found: " + cli.AssemblyPath);
    return 2;
}

var pluginErrors = new List<string>();
var plugins = PluginLoader.Load(cli.Plugins, pluginErrors);
if (pluginErrors.Count > 0)
{
    foreach (var e in pluginErrors) Console.Error.WriteLine("Error: " + e);
    return 2;
}
foreach (var lp in plugins) Console.WriteLine($"Plugin loaded: {lp.Name} ({lp.Path})");

try
{
    var asmDir = Path.GetDirectoryName(Path.GetFullPath(cli.AssemblyPath))!;
    var resolver = new DefaultAssemblyResolver();
    resolver.AddSearchDirectory(asmDir);
    foreach (var d in cli.LibDirs) resolver.AddSearchDirectory(d);
    ModuleDefinition module;
    try
    {
        module = ModuleDefinition.ReadModule(cli.AssemblyPath, new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = false, InMemory = true });
    }
    catch (BadImageFormatException)
    {
        var head = new byte[32];
        using (var fs = File.OpenRead(cli.AssemblyPath)) { int n = fs.Read(head, 0, head.Length); }
        var magic = System.Text.Encoding.ASCII.GetString(head);
        Console.Error.WriteLine("Error: " + cli.AssemblyPath + " is not a valid .NET assembly (bad IL format).");
        if (magic.StartsWith("Microsoft C/C++ MSF")) Console.Error.WriteLine("       The file starts with the PDB signature 'Microsoft C/C++ MSF 7.00', i.e. it contains program-database (debug symbol) data, not IL. It was probably renamed or overwritten by mistake; supply the real assembly.");
        else if (head[0] != (byte)'M' || head[1] != (byte)'Z') Console.Error.WriteLine("       The file does not start with an 'MZ' DOS header, so it is not a Windows PE/.NET assembly.");
        return 3;
    }

    var result = EndpointExtractor.Analyze(module, cli.AssemblyPath, new ExtractOptions
    {
        IncludeOptions = !cli.ExcludeOptions,
        RouteTemplateOverride = cli.RouteTemplate,
        PathBase = cli.PathBase ?? ""
    }, cli.IncludeMvc);

    var primary = result.Routing.PrimaryConventional;
    EndpointExtractor.SetConventionalOptional(primary.OptionalParams.Count > 0 ? primary.OptionalParams : RouteTemplate.Placeholders(primary.Template).Where(p => !p.Equals("controller", StringComparison.OrdinalIgnoreCase) && !p.Equals("action", StringComparison.OrdinalIgnoreCase)));
    // Re-run extraction now that optional conventional placeholders are known.
    var extractOptions = new ExtractOptions
    {
        IncludeOptions = !cli.ExcludeOptions,
        RouteTemplateOverride = cli.RouteTemplate,
        PathBase = cli.PathBase ?? ""
    };
    result = EndpointExtractor.Analyze(module, cli.AssemblyPath, extractOptions, cli.IncludeMvc);
    PluginLoader.RunExtractors(plugins, module, cli.AssemblyPath, extractOptions, result);

    Directory.CreateDirectory(cli.OutputDir);

    var detection = SwaggerDiff.Detect(module, cli.AssemblyPath);
    PluginLoader.RunSwaggerDetection(plugins, module, cli.AssemblyPath, detection, result.Warnings);
    SwaggerDocument? swagger = null;
    string? swaggerPath = cli.SwaggerPath;
    if (swaggerPath == null)
        swaggerPath = detection.DocumentCandidates.FirstOrDefault(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
    if (swaggerPath != null)
    {
        try { swagger = SwaggerDiff.Load(swaggerPath); }
        catch (Exception ex) { Console.Error.WriteLine("Could not read Swagger document: " + ex.Message); result.Warnings.Add("Could not read Swagger document " + swaggerPath + ": " + ex.Message); }
    }
    SwaggerDiff.DiffResult? diff = swagger != null ? SwaggerDiff.Compare(result, swagger) : null;

    var schemas = new SchemaBuilder();
    var doc = OpenApiWriter.Build(result, schemas, cli.ServerUrl, swagger != null);
    var openapiPath = Path.Combine(cli.OutputDir, cli.OutputFileName);
    File.WriteAllText(openapiPath, OpenApiWriter.Serialize(doc));

    var md = SwaggerDiff.ToMarkdown(result, detection, swagger, diff);
    File.WriteAllText(Path.Combine(cli.OutputDir, "report.md"), md);
    File.WriteAllText(Path.Combine(cli.OutputDir, "report.json"), OpenApiWriter.Serialize(SwaggerDiff.ToJson(result, detection, swagger, diff)));
    if (diff != null)
    {
        File.WriteAllText(Path.Combine(cli.OutputDir, "swagger-diff.md"), md);
        File.WriteAllText(Path.Combine(cli.OutputDir, "swagger-diff.json"), OpenApiWriter.Serialize(SwaggerDiff.ToJson(result, detection, swagger, diff)));
    }

    if (cli.Decompile || cli.DecompileDir != null)
    {
        var decDir = cli.DecompileDir ?? Path.Combine(cli.OutputDir, "decompiled");
        Decompiler.Decompile(cli.AssemblyPath, decDir, !cli.DecompileAll, result.Controllers.Select(c => c.Type.FullName), Console.Out);
    }

    // Validate JSON round-trip
    using (JsonDocument.Parse(File.ReadAllText(openapiPath))) { }

    var eps = result.Endpoints;
    var unauth = eps.Where(e => e.IsUnauthenticated).ToList();
    int explicitAnon = unauth.Count(e => e.AllowAnonymous);
    if (unauth.Count > 0)
    {
        Console.WriteLine($"*** UNAUTHENTICATED: {unauth.Count} of {eps.Count} operation(s) do not require authentication " +
                          $"({explicitAnon} explicit [AllowAnonymous], {unauth.Count - explicitAnon} with no [Authorize]/auth attribute and no global auth filter detected). See report.md. ***");
        foreach (var e in unauth.OrderBy(e => e.AllowAnonymous ? 0 : 1).ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.HttpMethod).Take(cli.ListLimit))
            Console.WriteLine($"  UNAUTHENTICATED: {e.HttpMethod.ToUpperInvariant(),-7} {e.Path}  ({e.Controller}.{e.Action}) - {(e.AllowAnonymous ? "explicit [AllowAnonymous]" : "no auth attribute / no global auth filter")}");
        if (unauth.Count > cli.ListLimit) Console.WriteLine($"  ... {unauth.Count - cli.ListLimit} more in the 'Unauthenticated / Anonymous Endpoints' section of report.md");
    }
    else Console.WriteLine($"Unauthenticated: 0 of {eps.Count} operation(s) - every recovered operation requires authentication.");
    Console.WriteLine($"Assembly:     {result.AssemblyName} {result.AssemblyVersion} ({result.RuntimeVersion}, {result.Routing.FrameworkDisplay})");
    Console.WriteLine($"Controllers:  {result.Controllers.Count}");
    Console.WriteLine($"Operations:   {eps.Count}");
    Console.WriteLine($"  by verb:    {string.Join(", ", eps.GroupBy(e => e.HttpMethod.ToUpperInvariant()).OrderBy(g => g.Key).Select(g => g.Key + "=" + g.Count()))}");
    Console.WriteLine($"Schemas:      {schemas.Schemas.Count}");
    Console.WriteLine($"Routes:       {(result.Routing.ConventionalRoutes.Count == 0 ? "(none found, default assumed)" : string.Join("; ", result.Routing.ConventionalRoutes.Select(r => r.Template + " [" + r.Source + "]")))}{(result.Routing.AttributeRoutingEnabled ? "; attribute routing enabled" : "")}");
    if (result.Routing.GlobalAuthFilters.Count > 0) Console.WriteLine($"Global auth:  {string.Join(", ", result.Routing.GlobalAuthFilters)}");
    Console.WriteLine($"Hidden:       {eps.Count(e => e.HiddenFromApiExplorer)} operation(s) marked [ApiExplorerSettings(IgnoreApi = true)]");
    if (result.DocumentationPredictionPerformed)
    {
        int predicted = eps.Count(e => e.PredictedDocHidden);
        int conditional = eps.Count(e => !e.PredictedDocHidden && !string.IsNullOrEmpty(e.PredictedDocConditionalReason));
        Console.WriteLine($"Predicted undocumented (no generated spec needed): {predicted} of {eps.Count} operation(s)" + (conditional > 0 ? $"; {conditional} conditionally undocumented" : ""));
        foreach (var e in eps.Where(e => e.PredictedDocHidden).Take(cli.ListLimit))
            Console.WriteLine($"  PREDICTED UNDOCUMENTED: {e.HttpMethod.ToUpperInvariant(),-7} {e.Path}  ({e.Controller}.{e.Action}) - {e.PredictedDocHiddenReason}");
    }
    Console.WriteLine($"Auth:         {eps.Count(e => e.RequiresAuth)} operation(s) require auth; {unauth.Count} unauthenticated ({explicitAnon} explicit [AllowAnonymous])");
    if (result.Routing.PluginsUsed.Count > 0) Console.WriteLine($"Plugins used: {string.Join(", ", result.Routing.PluginsUsed)}");
    Console.WriteLine($"Swagger:      {(detection.Detected ? "detected" : "not detected")}{(detection.Evidence.Count > 0 ? " - " + string.Join("; ", detection.Evidence) : "")}");
    if (swagger != null && diff != null)
    {
        Console.WriteLine($"Compared to:  {swagger.Source} ({swagger.Version})");
        Console.WriteLine($"  matched {diff.Matched.Count}, in DLL but missing from Swagger {diff.MissingFromSwagger.Count}, in Swagger only {diff.OnlyInSwagger.Count}, parameter diffs {diff.ParameterDiffs.Count}");
        foreach (var e in diff.MissingFromSwagger.Take(cli.ListLimit))
            Console.WriteLine($"  MISSING FROM SWAGGER: {e.Key}  ({e.Controller}.{e.Action})");
        if (diff.MissingFromSwagger.Count > cli.ListLimit) Console.WriteLine($"  ... {diff.MissingFromSwagger.Count - cli.ListLimit} more in swagger-diff.md");
    }
    else if (cli.SwaggerPath == null && detection.DocumentCandidates.Count == 0)
        Console.WriteLine("              No Swagger/OpenAPI document found to diff against (use --swagger <file>).");
    foreach (var n in result.Routing.Notes) Console.WriteLine("Note: " + n);
    foreach (var w in result.Warnings) Console.WriteLine("Warning: " + w);
    Console.WriteLine($"OpenAPI:      {Path.GetFullPath(openapiPath)}");
    Console.WriteLine($"Report:       {Path.GetFullPath(Path.Combine(cli.OutputDir, "report.md"))}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Error: " + ex.Message);
    if (Environment.GetEnvironmentVariable("RESTTOOPENAPI_DEBUG") == "1") Console.Error.WriteLine(ex);
    return 3;
}

internal sealed class CliOptions
{
    public string AssemblyPath = "";
    public string OutputDir = "output";
    public string OutputFileName = "openapi.json";
    public string? SwaggerPath;
    public bool Decompile;
    public string? DecompileDir;
    public bool DecompileAll;
    public bool ExcludeOptions;
    public bool IncludeMvc;
    public string? RouteTemplate;
    public string? PathBase;
    public string? ServerUrl;
    public List<string> LibDirs = new();
    public List<string> Plugins = new();
    public bool Help;
    public int ListLimit = 40;

    public static CliOptions? Parse(string[] args)
    {
        var o = new CliOptions();
        bool outSet = false;
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a)
            {
                case "-h": case "--help": case "/?": o.Help = true; return o;
                case "-o": case "--output":
                    var v = Next(); if (v == null) return null;
                    if (v.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) { o.OutputFileName = Path.GetFileName(v); o.OutputDir = Path.GetDirectoryName(Path.GetFullPath(v))!; }
                    else o.OutputDir = v;
                    outSet = true;
                    break;
                case "--swagger": o.SwaggerPath = Next(); if (o.SwaggerPath == null) return null; break;
                case "--decompile": o.Decompile = true; break;
                case "--decompile-dir": o.DecompileDir = Next(); if (o.DecompileDir == null) return null; o.Decompile = true; break;
                case "--decompile-all": o.DecompileAll = true; o.Decompile = true; break;
                case "--exclude-options": o.ExcludeOptions = true; break;
                case "--include-mvc": o.IncludeMvc = true; break;
                case "--route-template": o.RouteTemplate = Next(); if (o.RouteTemplate == null) return null; break;
                case "--path-base": o.PathBase = Next(); if (o.PathBase == null) return null; break;
                case "--server": o.ServerUrl = Next(); if (o.ServerUrl == null) return null; break;
                case "--plugin": var pl = Next(); if (pl == null) return null; o.Plugins.Add(pl); break;
                case "--lib": var l = Next(); if (l == null) return null; o.LibDirs.Add(l); break;
                default:
                    if (a.StartsWith('-')) { Console.Error.WriteLine("Unknown option: " + a); return null; }
                    if (o.AssemblyPath.Length == 0) o.AssemblyPath = a;
                    else { Console.Error.WriteLine("Unexpected argument: " + a); return null; }
                    break;
            }
        }
        if (o.Help) return o;
        if (o.AssemblyPath.Length == 0) return null;
        if (!outSet) o.OutputDir = Path.Combine(Directory.GetCurrentDirectory(), "output");
        return o;
    }

    public static void PrintHelp()
    {
        Console.WriteLine(@"RestToOpenApi - recover REST endpoints from a C# assembly and generate OpenAPI 3.0

Usage:
  RestToOpenApi <assembly.dll> [options]

Options:
  -o, --output <dir|file.json>  Output folder (default .\output) or explicit JSON file
  --swagger <file.json>         Compare against an existing Swagger 2.0 / OpenAPI 3.x JSON document
  --decompile                   Export decompiled C# (controllers, models, config) using ICSharpCode.Decompiler
  --decompile-dir <dir>         Export decompiled C# to this folder
  --decompile-all               With --decompile, export every type in the assembly
  --route-template <template>   Override the conventional route template, e.g. api/{controller}/{action}/{id}
  --path-base <prefix>          Prefix added to every path (e.g. a virtual directory)
  --server <url>                servers[0].url in the generated document
  --exclude-options             Omit OPTIONS (CORS pre-flight) actions
  --include-mvc                 Also treat System.Web.Mvc controllers as endpoints
  --plugin <plugin.dll>         Load an extractor plugin for additional frameworks (repeatable)
  --lib <dir>                   Extra folder to search for referenced assemblies
  -h, --help                    Show this help

Unauthenticated / anonymous operations are listed at the top of report.md, in report.json
(unauthenticatedEndpoints) and marked x-auth-required: false in openapi.json.

Outputs: openapi.json, report.md, report.json, and swagger-diff.md/.json when a Swagger document is compared.");
    }
}
