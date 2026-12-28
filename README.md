# RestToOpenApi

Recovers the REST API surface of a compiled C# assembly (ASP.NET Web API 2 or ASP.NET Core) and writes an **OpenAPI 3.0.3** document that can be imported into Burp Suite, Invicti, Postman and similar tools. It is meant for security testing and API inventory: it finds endpoints that exist in the code even when they are missing from, or hidden in, the published Swagger/OpenAPI documentation, and it calls out every endpoint that does not require authentication.

It reads metadata with **Mono.Cecil** (so the DLLs referenced by the target do not need to be present) and uses **ICSharpCode.Decompiler**, the engine behind ILSpy, to export readable C#. If an existing Swagger/OpenAPI document is found or supplied, it reports the differences between that document and what the DLL actually exposes.

Other frameworks (for example in-house, interface-based routing frameworks) can be supported through extractor plugins loaded with `--plugin`.

## Build

Requires the .NET 9 SDK.

```powershell
cd RestToOpenApi
dotnet build -c Release
```

The executable is `RestToOpenApi/bin/Release/net9.0/RestToOpenApi.exe` (keep `RestToOpenApi.Abstractions.dll` next to it; the build copies it there).

## Usage

```powershell
# Analyse MyApi.dll, write .\output\openapi.json, report.md and report.json
.\RestToOpenApi\bin\Release\net9.0\RestToOpenApi.exe .\samples\MyApi.dll

# Also export decompiled C# (controllers, models/classes and config types)
.\RestToOpenApi\bin\Release\net9.0\RestToOpenApi.exe .\samples\MyApi.dll -o .\output --decompile

# Export every type
.\RestToOpenApi\bin\Release\net9.0\RestToOpenApi.exe .\samples\MyApi.dll -o .\output --decompile-all

# Compare with an existing Swagger 2.0 / OpenAPI 3.x JSON document
.\RestToOpenApi\bin\Release\net9.0\RestToOpenApi.exe .\samples\MyApi.dll -o .\output --swagger C:\path\to\swagger.json

# Put the real host in servers[0].url so imported requests point at the service
.\RestToOpenApi\bin\Release\net9.0\RestToOpenApi.exe .\samples\MyApi.dll --server https://server/MyApi

# Load an extractor plugin for another framework (repeat --plugin for more than one)
.\RestToOpenApi\bin\Release\net9.0\RestToOpenApi.exe --plugin .\plugins\MyFrameworkPlugin.dll .\samples\MyApi.dll -o .\output
```

| Option | Meaning |
|---|---|
| `-o, --output <dir or file.json>` | Output folder (default `.\output`) or explicit JSON file |
| `--swagger <file.json>` | Existing Swagger/OpenAPI JSON to diff against |
| `--decompile` / `--decompile-dir <dir>` | Export decompiled C# (controllers, models, config) |
| `--decompile-all` | Decompile every type in the assembly |
| `--plugin <plugin.dll>` | Load an extractor plugin (repeatable) |
| `--route-template <t>` | Override the conventional route, e.g. `api/{controller}/{action}/{id}` |
| `--path-base <prefix>` | Prefix every path, e.g. a virtual directory |
| `--server <url>` | Value for `servers[0].url` |
| `--exclude-options` | Leave out OPTIONS (CORS pre-flight) actions |
| `--include-mvc` | Also include classic `System.Web.Mvc` controllers |
| `--lib <dir>` | Extra folder for referenced assemblies |

## Unauthenticated / anonymous endpoints

Every run highlights operations that can be reached without authentication:

- `report.md` starts with an **Unauthenticated / Anonymous Endpoints** section listing method, path, controller.action, parameters/body and why the operation is unauthenticated.
- The console prints an `UNAUTHENTICATED` summary with the count and the affected operations.
- `report.json` contains an `unauthenticatedEndpoints` array (plus `unauthenticated`, `unauthenticatedExplicitAllowAnonymous` and `unauthenticatedNoAuthConfigured` counts).
- In `openapi.json`, every operation carries `x-auth-required: true` or `x-auth-required: false`. Unauthenticated operations also get `security: []` when the document defines a security scheme, and `x-unauthenticated-reason`.

Two reasons are distinguished:

- **Explicit `[AllowAnonymous]`** on the action or on its controller. In ASP.NET Web API and ASP.NET Core, `[AllowAnonymous]` on the controller exempts its actions even when an action also carries an authentication attribute, so such actions are reported as unauthenticated, with a note naming the attribute.
- **No authentication configured**: no `[Authorize]` or other authentication/authorization attribute on the action or controller, and no global authentication filter detected.

Authentication attributes and global filters are recognised generically: `[Authorize]` and attributes derived from it, types implementing `IAuthenticationFilter` / `IAuthorizationFilter` / `IAsyncAuthorizationFilter`, and filter or attribute names containing `Auth` (Authorize, Authentication, ...), `Jwt` or `Token`. Global filters are found by scanning the IL for `Filters.Add(new ...)` registrations. Authentication enforced elsewhere (host middleware, reverse proxy, code inside the action) cannot be seen from metadata, so confirm findings against the running service.

## Plugins

A plugin is a .NET class library that references `RestToOpenApi.Abstractions` and implements `RestToOpenApi.Plugins.IApiExtractorPlugin`:

```csharp
public interface IApiExtractorPlugin
{
    string Name { get; }
    bool CanAnalyze(PluginContext context);
    void Extract(PluginContext context, PluginAnalysisResult result);
    void DetectSwagger(PluginContext context, PluginSwaggerDetection detection) { }
}
```

`PluginContext` exposes the target `Mono.Cecil.ModuleDefinition`, its path, and the `--exclude-options` / `--path-base` settings. The plugin adds `PluginController` / `PluginEndpoint` objects (with Cecil `TypeReference`s so schemas are generated as usual), notes, warnings and Swagger detection evidence. Plugins are loaded into their own `AssemblyLoadContext`, while `RestToOpenApi.Abstractions` and `Mono.Cecil` are shared with the host, so a plugin can ship its own dependencies without type-identity problems. Reference the abstractions project with `Private="false"` so it is not copied next to the plugin.

## What it extracts

- **Controllers**: classes deriving from `System.Web.Http.ApiController`, or from ASP.NET Core `ControllerBase`/`Controller`, including user base controllers. Public instance methods are actions unless they are constructors, property accessors, static, or marked `[NonAction]`. Public helper methods on a controller are therefore included, because Web API treats them as actions too.
- **Routes**:
  - Attribute routes: `[RoutePrefix]`, `[Route]`, `~/` overrides, ASP.NET Core `[HttpGet("...")]` templates, `[controller]`/`[action]` tokens and `[Area]`.
  - Conventional routes: the tool scans the IL of `WebApiConfig.Register` / `RouteConfig` / `Startup` for `MapHttpRoute`/`MapRoute` calls and reads the template and which placeholders are `RouteParameter.Optional`. Optional trailing segments that an action does not use are dropped. If `{action}` is in the template, the action name is included.
- **Verbs**: `[HttpGet]`... `[HttpOptions]`, `[AcceptVerbs(...)]` (including multiple verbs), otherwise the Web API method-name prefix (`Get*`, `Post*`, ...), otherwise POST.
- **Parameters**: `[FromBody]`, `[FromUri]`, `[FromQuery]`, `[FromRoute]`, `[FromHeader]`, route placeholder names, simple types from the query string, complex types from the body. `HttpRequestMessage` parameters are recorded as a raw request body.
- **Responses**: `Task<T>`, `ActionResult<T>` are unwrapped. `IHttpActionResult`/`HttpResponseMessage` are emitted as 200 with an unspecified JSON body because the body type is decided at runtime. `void` becomes 204.
- **Models**: `components.schemas` is built recursively for DTOs, base-class properties and enums, with cycle protection. `[JsonIgnore]` members are skipped and `[JsonProperty]` names are honoured.
- **Auth and hiding**: `[ApiExplorerSettings(IgnoreApi = true)]` sets `x-hidden-from-swagger: true`. `[AllowAnonymous]`, `[Authorize]`, custom authentication/authorization filter attributes, and global filters added in the configuration drive `x-auth-required`, the `security` requirements and a bearer security scheme. `[Obsolete]` becomes `deprecated`.

## Swagger detection and diff

The tool looks for Swashbuckle/NSwag/Swagger assembly references, types or attributes with Swagger/OpenAPI in the name, embedded swagger/openapi JSON resources, and `swagger*.json` / `openapi*.json` (or any JSON containing `swagger`/`openapi` and `paths`) in the DLL folder and common subfolders. `--swagger` overrides this. Plugins can add their own detection evidence.

When a document is compared, `swagger-diff.md` and `swagger-diff.json` list:

- operations found in the DLL but missing from the Swagger document (undocumented or hidden)
- operations in the Swagger document that were not found in the DLL
- parameter differences on matched operations

Paths are matched case-insensitively, and path parameter names are ignored (`{id}` equals `{orderNo}`). Swagger 2.0 `basePath` is honoured. Operations missing from the Swagger document are also marked `x-missing-from-swagger: true` in `openapi.json`.

## Limitations

- Reflected/decompiled metadata cannot show routes registered dynamically, in another assembly (for example the web host), or rewritten by handlers. Use `--route-template` if the registration is elsewhere.
- Response body types of `IHttpActionResult` and `HttpResponseMessage` actions are not inferred.
- Only JSON Swagger/OpenAPI documents are read; convert YAML first.
- Two actions with the same verb and path (overloads) are kept: the second is stored under `x-alternative-actions` on the operation.
