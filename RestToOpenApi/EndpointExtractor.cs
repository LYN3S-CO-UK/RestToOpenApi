using Mono.Cecil;

namespace RestToOpenApi;

internal sealed class ExtractOptions
{
    public bool IncludeOptions { get; set; } = true;
    public string? RouteTemplateOverride { get; set; }
    public string PathBase { get; set; } = "";
}

internal static class EndpointExtractor
{
    private static readonly Dictionary<string, string> VerbAttributes = new(StringComparer.Ordinal)
    {
        ["HttpGet"] = "GET", ["HttpPost"] = "POST", ["HttpPut"] = "PUT", ["HttpDelete"] = "DELETE",
        ["HttpPatch"] = "PATCH", ["HttpHead"] = "HEAD", ["HttpOptions"] = "OPTIONS"
    };

    private static readonly string[] VerbPrefixes = { "GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS" };

    private static readonly HashSet<string> NonBoundParamTypes = new()
    {
        "System.Threading.CancellationToken", "System.Net.Http.HttpRequestContext", "System.Web.Http.Controllers.HttpRequestContext",
        "System.Web.Http.Controllers.HttpControllerContext", "System.Web.Http.Controllers.HttpActionContext",
        "System.Security.Principal.IPrincipal", "System.Security.Claims.ClaimsPrincipal", "Microsoft.AspNetCore.Http.HttpContext",
        "Microsoft.AspNetCore.Http.HttpRequest", "Microsoft.AspNetCore.Http.HttpResponse"
    };

    public static AnalysisResult Analyze(ModuleDefinition module, string path, ExtractOptions opts, bool includeMvc = false)
    {
        var result = new AnalysisResult
        {
            AssemblyPath = path,
            AssemblyName = module.Assembly.Name.Name,
            AssemblyVersion = module.Assembly.Name.Version?.ToString() ?? "",
            RuntimeVersion = module.RuntimeVersion
        };
        var controllers = ControllerDetector.FindControllers(module, includeMvc);
        result.Routing = RoutingDiscovery.Discover(module, controllers);
        if (opts.RouteTemplateOverride != null)
        {
            result.Routing.ConventionalRoutes.Clear();
            result.Routing.ConventionalRoutes.Add(new RouteTemplateInfo { Name = "override", Template = opts.RouteTemplateOverride, Source = "--route-template" });
            foreach (var ph in RouteTemplate.Placeholders(opts.RouteTemplateOverride))
                if (!ph.Equals("controller", StringComparison.OrdinalIgnoreCase) && !ph.Equals("action", StringComparison.OrdinalIgnoreCase))
                    result.Routing.ConventionalRoutes[0].OptionalParams.Add(ph);
            result.Routing.Notes.Add("Conventional route template overridden on the command line: " + opts.RouteTemplateOverride);
        }

        foreach (var ct in controllers)
        {
            var ci = new ControllerInfo { Type = ct, Name = ControllerDetector.ControllerName(ct), Framework = ControllerDetector.FrameworkOf(ct) };
            if (ci.Framework == Framework.Unknown) ci.Framework = result.Routing.Framework;
            foreach (var m in ActionMethods(ct))
            {
                try { ExtractMethod(ci, m, result.Routing, opts); }
                catch (Exception ex) { result.Warnings.Add($"Failed to analyse {ct.FullName}.{m.Name}: {ex.Message}"); }
            }
            result.Controllers.Add(ci);
        }
        return result;
    }

    /// <summary>Public instance methods declared on the controller or a user-defined base controller, excluding
    /// constructors, property accessors, [NonAction], static methods and object overrides.</summary>
    private static IEnumerable<MethodDefinition> ActionMethods(TypeDefinition ct)
    {
        var seen = new HashSet<string>();
        TypeDefinition? cur = ct;
        while (cur != null)
        {
            foreach (var m in cur.Methods)
            {
                if (!m.IsPublic || m.IsStatic || m.IsConstructor || m.IsSpecialName) continue;
                if (m.Name.StartsWith('<')) continue;
                if (CecilUtil.HasAttr(m, "NonAction")) continue;
                if (m.DeclaringType.FullName == "System.Object") continue;
                if (m.Name is "Dispose" or "Equals" or "GetHashCode" or "ToString" or "GetType") continue;
                var sig = m.Name + "(" + string.Join(",", m.Parameters.Select(p => p.ParameterType.FullName)) + ")";
                if (!seen.Add(sig)) continue; // overridden in derived class
                yield return m;
            }
            cur = CecilUtil.SafeResolve(cur.BaseType);
            if (cur != null && ControllerDetector.FrameworkOf(cur) == Framework.Unknown && !cur.Name.EndsWith("Controller")) break;
        }
    }

    private sealed class RouteSpec
    {
        public string Template = "";
        public string Source = "";
        public bool Attribute;
    }

    private static void ExtractMethod(ControllerInfo ci, MethodDefinition m, RoutingInfo routing, ExtractOptions opts)
    {
        var ct = ci.Type;
        var (verbs, verbSource) = Verbs(m, ci.Framework);

        var routes = RoutesFor(ci, m, routing);

        bool hidden = IsHidden(m) || IsHidden(ct);
        bool obsolete = CecilUtil.HasAttr(m, "Obsolete") || CecilUtil.HasAttr(ct, "Obsolete");
        string? obsMsg = CecilUtil.CtorString(CecilUtil.Attr(m, "Obsolete")) ?? CecilUtil.CtorString(CecilUtil.Attr(ct, "Obsolete"));

        // [AllowAnonymous] on the action or on the controller exempts the action: the Web API / ASP.NET Core
        // authorization pipeline skips authorization filters when either scope allows anonymous access.
        bool methodAnon = CecilUtil.HasAttr(m, "AllowAnonymous");
        bool controllerAnon = CecilUtil.HasAttr(ct, "AllowAnonymous");
        bool allowAnon = methodAnon || controllerAnon;
        var authNotes = new List<string>();
        bool explicitAuth = false;
        foreach (var a in m.CustomAttributes.Concat(ct.CustomAttributes))
        {
            if (IsAuthAttribute(a))
            {
                explicitAuth = true;
                var n = a.AttributeType.Name.Replace("Attribute", "");
                if (!authNotes.Contains(n)) authNotes.Add(n);
            }
        }
        bool globalAuth = routing.GlobalAuthFilters.Count > 0 || routing.GlobalAuthorize;
        bool requiresAuth = !allowAnon && (explicitAuth || globalAuth);
        if (!allowAnon && !explicitAuth && globalAuth)
            authNotes.AddRange(routing.GlobalAuthFilters.Select(f => f.Replace("Attribute", "") + " (global filter)"));
        if (allowAnon && globalAuth) authNotes.Add("AllowAnonymous (exempt from global " + string.Join(", ", routing.GlobalAuthFilters) + ")");
        string? anonReason = null;
        if (allowAnon)
        {
            var scope = methodAnon ? "action" : "controller";
            anonReason = $"Explicit [AllowAnonymous] on the {scope}";
            if (!methodAnon && explicitAuth)
                anonReason += $"; the {scope}-level [AllowAnonymous] exempts this action even though it carries [" + string.Join("], [", authNotes.Where(n => !n.Contains("global filter") && !n.StartsWith("AllowAnonymous"))) + "]";
            else if (globalAuth)
                anonReason += ", exempt from global " + string.Join(", ", routing.GlobalAuthFilters);
        }

        foreach (var verb in verbs)
        {
            if (verb == "OPTIONS" && !opts.IncludeOptions) continue;
            foreach (var route in routes)
            {
                var ep = new ApiEndpoint
                {
                    Controller = ci.Name,
                    ControllerFullName = ct.FullName,
                    Action = m.Name,
                    HttpMethod = verb.ToLowerInvariant(),
                    VerbSource = verbSource,
                    RouteSource = route.Source,
                    Signature = Signature(m),
                    ReturnType = m.ReturnType,
                    HiddenFromApiExplorer = hidden,
                    RequiresAuth = requiresAuth,
                    AllowAnonymous = allowAnon,
                    UnauthenticatedReason = anonReason,
                    Obsolete = obsolete,
                    ObsoleteMessage = obsMsg
                };
                ep.AuthNotes.AddRange(authNotes);
                ep.Path = BuildPath(ci, m, route, ep, opts);
                ep.ReturnTypeName = FriendlyName(UnwrapReturn(m.ReturnType, out _));
                ci.Endpoints.Add(ep);
            }
        }
    }

    private static string Signature(MethodDefinition m) =>
        $"{FriendlyName(m.ReturnType)} {m.Name}({string.Join(", ", m.Parameters.Select(p => FriendlyName(p.ParameterType) + " " + p.Name))})";

    private static bool IsHidden(ICustomAttributeProvider p)
    {
        var a = CecilUtil.Attr(p, "ApiExplorerSettings");
        return a != null && CecilUtil.NamedArg(a, "IgnoreApi") is bool b && b;
    }

    private static bool HasAuthAttribute(ICustomAttributeProvider p) => p.HasCustomAttributes && p.CustomAttributes.Any(IsAuthAttribute);

    private static bool IsAuthAttribute(CustomAttribute a)
    {
        var n = a.AttributeType.Name;
        if (n == "AllowAnonymousAttribute") return false;
        if (n == "AuthorizeAttribute") return true;
        if (AuthNames.LooksLikeAuth(n)) return true;
        if (CecilUtil.AttrIsOrDerivesFrom(a, "AuthorizeAttribute")) return true;
        var def = CecilUtil.SafeResolve(a.AttributeType);
        if (def != null && CecilUtil.ImplementsInterface(def, "IAuthenticationFilter", "IAuthorizationFilter", "IAsyncAuthorizationFilter")) return true;
        return false;
    }

    private static (List<string> verbs, string source) Verbs(MethodDefinition m, Framework fw)
    {
        var verbs = new List<string>();
        foreach (var a in m.CustomAttributes)
        {
            var n = a.AttributeType.Name;
            if (n.EndsWith("Attribute")) n = n.Substring(0, n.Length - 9);
            if (VerbAttributes.TryGetValue(n, out var v)) { if (!verbs.Contains(v)) verbs.Add(v); }
            else if (n == "AcceptVerbs")
            {
                foreach (var s in CecilUtil.CtorStrings(a))
                    foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        if (!verbs.Contains(part.ToUpperInvariant())) verbs.Add(part.ToUpperInvariant());
            }
        }
        if (verbs.Count > 0) return (verbs, "attribute");

        foreach (var p in VerbPrefixes)
        {
            if (m.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase) &&
                (m.Name.Length == p.Length || !char.IsLower(m.Name[p.Length]) || p.Length >= 3))
            {
                // "GetAlerts" -> GET. Guard against names like "Getter"? Accept common convention.
                return (new List<string> { p }, "method-name prefix");
            }
        }
        return (new List<string> { "POST" }, fw == Framework.AspNetCore ? "default (ASP.NET Core requires a verb attribute; assumed POST)" : "default (no verb prefix or attribute)");
    }

    private static List<RouteSpec> RoutesFor(ControllerInfo ci, MethodDefinition m, RoutingInfo routing)
    {
        var ct = ci.Type;
        var list = new List<RouteSpec>();
        var methodRoutes = new List<(string template, string? name)>();
        foreach (var a in CecilUtil.Attrs(m, "Route"))
            methodRoutes.Add((CecilUtil.CtorString(a) ?? "", CecilUtil.NamedArg(a, "Name") as string));
        foreach (var a in m.CustomAttributes)
        {
            var n = a.AttributeType.Name;
            if (n.EndsWith("Attribute")) n = n.Substring(0, n.Length - 9);
            // Only ASP.NET Core verb attributes take a route template; Web API 2 [AcceptVerbs("GET")] takes verbs.
            if (VerbAttributes.ContainsKey(n) && a.AttributeType.Namespace.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
            {
                var t = CecilUtil.CtorString(a);
                if (t != null) methodRoutes.Add((t, null));
            }
        }

        string? prefix = CecilUtil.CtorString(CecilUtil.Attr(ct, "RoutePrefix"));
        var controllerRoutes = CecilUtil.Attrs(ct, "Route").Select(a => CecilUtil.CtorString(a) ?? "").ToList();
        if (controllerRoutes.Count == 0) controllerRoutes.Add(prefix ?? "");
        else if (prefix != null) controllerRoutes = controllerRoutes.Select(r => Combine(prefix, r)).ToList();

        string? area = CecilUtil.CtorString(CecilUtil.Attr(ct, "Area"));

        if (methodRoutes.Count > 0)
        {
            foreach (var (template, _) in methodRoutes)
            {
                if (template.StartsWith("~/") || template.StartsWith("/"))
                {
                    list.Add(new RouteSpec { Template = template.TrimStart('~'), Source = "attribute route (absolute)", Attribute = true });
                    continue;
                }
                foreach (var cr in controllerRoutes)
                {
                    var combined = Combine(cr, template);
                    if (cr.StartsWith("~/"))
                        combined = Combine(cr.Substring(1), template);
                    list.Add(new RouteSpec { Template = combined, Source = "attribute route", Attribute = true });
                }
            }
        }
        else if (prefix != null || CecilUtil.Attrs(ct, "Route").Any())
        {
            // Controller-level route only (typical ASP.NET Core [Route("api/[controller]")]), action reached via verb template or ""
            foreach (var cr in controllerRoutes)
                list.Add(new RouteSpec { Template = cr.TrimStart('~'), Source = "controller attribute route", Attribute = true });
        }
        else
        {
            var conv = routing.PrimaryConventional;
            list.Add(new RouteSpec { Template = conv.Template, Source = $"conventional route '{conv.Template}' ({conv.Source})", Attribute = false });
        }

        if (area != null)
            foreach (var r in list) r.Template = r.Template.Replace("{area}", area, StringComparison.OrdinalIgnoreCase).Replace("[area]", area, StringComparison.OrdinalIgnoreCase);
        return list;
    }

    private static string Combine(string prefix, string template)
    {
        prefix = prefix.Trim('/');
        template = template.Trim('/');
        if (prefix.Length == 0) return template;
        if (template.Length == 0) return prefix;
        return prefix + "/" + template;
    }

    private static string BuildPath(ControllerInfo ci, MethodDefinition m, RouteSpec route, ApiEndpoint ep, ExtractOptions opts)
    {
        var ct = ci.Type;
        var segments = RouteTemplate.Parse(route.Template);
        var parms = m.Parameters.ToList();
        var usedParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathParts = new List<string>();
        var routeParamNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);


        // Determine which conventional placeholders are optional
        var optionalPlaceholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!route.Attribute)
        {
            // filled by caller? re-derive from template defaults plus conventional defaults
            foreach (var s in segments) if (s.Optional) optionalPlaceholders.Add(s.Name);
        }


        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            if (!s.IsParam)
            {
                pathParts.Add(ReplaceTokens(s.Raw, ci, m));
                continue;
            }
            var name = ReplaceTokens(s.Name, ci, m);
            if (s.Name.Equals("controller", StringComparison.OrdinalIgnoreCase))
            {
                pathParts.Add(ci.Name);
                continue;
            }
            if (s.Name.Equals("action", StringComparison.OrdinalIgnoreCase))
            {
                pathParts.Add(m.Name);
                continue;
            }
            if (s.Name.Equals("area", StringComparison.OrdinalIgnoreCase))
            {
                pathParts.Add(name);
                continue;
            }
            routeParamNames.Add(s.Name);

            var match = parms.FirstOrDefault(p => string.Equals(p.Name, s.Name, StringComparison.OrdinalIgnoreCase) && !IsBodyOnly(p));
            bool optional = s.Optional || (!route.Attribute && IsConventionalOptional(s.Name));
            if (!route.Attribute && match == null && optional && !LaterPlaceholderUsed(segments, i, parms))
            {
                // conventional optional segment that this action does not use, and no later segment is used: omit it
                continue;
            }
            pathParts.Add("{" + s.Name + "}");
            if (match != null)
            {
                usedParams.Add(match.Name);
                ep.Parameters.Add(new ApiParameter
                {
                    Name = s.Name,
                    In = "path",
                    Type = match.ParameterType,
                    TypeName = FriendlyName(match.ParameterType),
                    Required = true,
                    HasDefault = match.HasDefault || s.Default != null,
                    Default = match.HasDefault ? match.Constant : s.Default,
                    BindingSource = "route",
                    Description = optional ? "Optional route segment (has a default value); may be omitted by clients." : null
                });
            }
            else
            {
                ep.Parameters.Add(new ApiParameter
                {
                    Name = s.Name,
                    In = "path",
                    Type = null!,
                    TypeName = "String",
                    Required = true,
                    BindingSource = "route",
                    Description = "Route placeholder with no matching action parameter."
                });
            }
        }

        // Remaining parameters
        int complexBodyCount = 0;
        foreach (var p in parms)
        {
            if (usedParams.Contains(p.Name)) continue;
            var pt = p.ParameterType;
            if (pt.IsByReference) pt = ((ByReferenceType)pt).ElementType;
            if (NonBoundParamTypes.Contains(pt.FullName)) continue;

            if (pt.FullName == "System.Net.Http.HttpRequestMessage")
            {
                ep.Body ??= new ApiParameter { Name = p.Name, In = "body", Type = pt, TypeName = "HttpRequestMessage", BindingSource = "raw request", Description = "The action reads the raw request body via HttpRequestMessage (content type not declared)." };
                continue;
            }

            string? src = BindingSource(p);
            bool simple = CecilUtil.IsSimple(pt) || IsSimpleCollection(pt);
            string location;
            if (src == "body") location = "body";
            else if (src == "route") location = "path";
            else if (src == "header") location = "header";
            else if (src == "form") location = "form";
            else if (src == "query") location = "query";
            else if (src == "services") continue;
            else
            {
                if (simple) location = "query";
                else if (ci.Framework == Framework.AspNetCore && (ep.HttpMethod == "get" || ep.HttpMethod == "delete" || ep.HttpMethod == "head"))
                    location = "query";
                else location = "body";
            }

            if (location == "body")
            {
                complexBodyCount++;
                if (ep.Body == null)
                {
                    ep.Body = new ApiParameter
                    {
                        Name = p.Name,
                        In = "body",
                        Type = pt,
                        TypeName = FriendlyName(pt),
                        Required = !p.HasDefault && !p.IsOptional && !(ci.Framework == Framework.AspNetCore),
                        BindingSource = src ?? (simple ? "body" : "body (complex type default)")
                    };
                    if (ep.HttpMethod == "get") ep.Notes.Add("GET action declares a body parameter; some clients and proxies do not send bodies with GET.");
                }
                else ep.Notes.Add($"Additional body-bound parameter '{p.Name}' ({FriendlyName(pt)}) ignored; only one body is allowed.");
                continue;
            }

            if (location == "query" && !simple && src == null && ci.Framework == Framework.AspNetCore)
            {
                // complex [FromQuery] object: expand public properties
                var def = CecilUtil.SafeResolve(pt);
                if (def != null)
                {
                    foreach (var prop in PublicProperties(def))
                        ep.Parameters.Add(new ApiParameter { Name = prop.Name, In = "query", Type = prop.PropertyType, TypeName = FriendlyName(prop.PropertyType), Required = false, BindingSource = "query (expanded object)" });
                    continue;
                }
            }

            string pname = p.Name;
            if (src == "header")
            {
                var hn = CecilUtil.CtorString(CecilUtil.Attr(p, "FromHeader"));
                var named = CecilUtil.NamedArg(CecilUtil.Attr(p, "FromHeader"), "Name") as string;
                pname = named ?? hn ?? p.Name;
            }

            ep.Parameters.Add(new ApiParameter
            {
                Name = pname,
                In = location == "form" ? "query" : location,
                Type = pt,
                TypeName = FriendlyName(pt),
                Required = location == "path" ? true : !(p.HasDefault || p.IsOptional || CecilUtil.IsNullable(pt, out _) || !pt.IsValueType),
                HasDefault = p.HasDefault,
                Default = p.HasDefault ? SafeConstant(p) : null,
                BindingSource = src ?? (routeParamNames.Count > 0 ? "query (simple type not in route)" : "query")
            });
            if (location == "form") ep.Notes.Add($"Parameter '{p.Name}' is form-bound.");
        }

        var path = "/" + string.Join("/", pathParts.Where(x => x.Length > 0));
        if (!string.IsNullOrEmpty(opts.PathBase)) path = "/" + opts.PathBase.Trim('/') + path;
        return path;
    }

    // Conventional route optional placeholders are recorded globally; set by Analyze via static? Use thread-safe field.
    [ThreadStatic] private static HashSet<string>? _convOptional;
    public static void SetConventionalOptional(IEnumerable<string> names) => _convOptional = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
    private static bool IsConventionalOptional(string name) => _convOptional?.Contains(name) ?? true;

    private static bool LaterPlaceholderUsed(List<RouteTemplate.Segment> segments, int index, List<ParameterDefinition> parms)
    {
        for (int k = index + 1; k < segments.Count; k++)
        {
            var s = segments[k];
            if (!s.IsParam) continue;
            if (parms.Any(p => string.Equals(p.Name, s.Name, StringComparison.OrdinalIgnoreCase) && !IsBodyOnly(p))) return true;
        }
        return false;
    }

    private static object? SafeConstant(ParameterDefinition p) { try { return p.HasConstant ? p.Constant : null; } catch { return null; } }

    private static bool IsBodyOnly(ParameterDefinition p) => BindingSource(p) == "body";

    private static string? BindingSource(ParameterDefinition p)
    {
        if (!p.HasCustomAttributes) return null;
        foreach (var a in p.CustomAttributes)
        {
            switch (a.AttributeType.Name)
            {
                case "FromBodyAttribute": return "body";
                case "FromUriAttribute": return "query";
                case "FromQueryAttribute": return "query";
                case "FromRouteAttribute": return "route";
                case "FromHeaderAttribute": return "header";
                case "FromFormAttribute": return "form";
                case "FromServicesAttribute": return "services";
                case "ModelBinderAttribute":
                case "BindAttribute": break;
            }
        }
        return null;
    }

    private static bool IsSimpleCollection(TypeReference t)
    {
        if (t is ArrayType at) return CecilUtil.IsSimple(at.ElementType);
        if (t is GenericInstanceType g && g.GenericArguments.Count == 1)
        {
            var n = g.ElementType.Name;
            if (n is "List`1" or "IEnumerable`1" or "IList`1" or "ICollection`1" or "IReadOnlyList`1" or "IReadOnlyCollection`1")
                return CecilUtil.IsSimple(g.GenericArguments[0]);
        }
        return false;
    }

    public static IEnumerable<PropertyDefinition> PublicProperties(TypeDefinition def)
    {
        var seen = new HashSet<string>();
        TypeDefinition? cur = def;
        var collected = new List<PropertyDefinition>();
        while (cur != null && cur.FullName != "System.Object")
        {
            foreach (var p in cur.Properties)
            {
                if (p.GetMethod == null || !p.GetMethod.IsPublic || p.GetMethod.IsStatic) continue;
                if (p.HasParameters) continue;
                if (!seen.Add(p.Name)) continue;
                collected.Add(p);
            }
            cur = CecilUtil.SafeResolve(cur.BaseType);
        }
        return collected;
    }

    private static string ReplaceTokens(string s, ControllerInfo ci, MethodDefinition m)
    {
        return s.Replace("[controller]", ci.Name, StringComparison.OrdinalIgnoreCase)
                .Replace("[action]", m.Name, StringComparison.OrdinalIgnoreCase);
    }

    public static TypeReference UnwrapReturn(TypeReference t, out bool unwrappedTask)
    {
        unwrappedTask = false;
        while (t is GenericInstanceType g)
        {
            var n = g.ElementType.FullName;
            if (n == "System.Threading.Tasks.Task`1" || n == "System.Threading.Tasks.ValueTask`1")
            {
                t = g.GenericArguments[0];
                unwrappedTask = true;
                continue;
            }
            if (g.ElementType.Name == "ActionResult`1" && g.ElementType.Namespace == "Microsoft.AspNetCore.Mvc")
            {
                t = g.GenericArguments[0];
                continue;
            }
            break;
        }
        return t;
    }

    public static string FriendlyName(TypeReference t)
    {
        if (t is GenericInstanceType g)
        {
            var baseName = g.ElementType.Name;
            var tick = baseName.IndexOf('`');
            if (tick >= 0) baseName = baseName.Substring(0, tick);
            if (g.ElementType.FullName == "System.Nullable`1") return FriendlyName(g.GenericArguments[0]) + "?";
            return baseName + "<" + string.Join(", ", g.GenericArguments.Select(FriendlyName)) + ">";
        }
        if (t is ArrayType at) return FriendlyName(at.ElementType) + "[]";
        if (t is ByReferenceType br) return FriendlyName(br.ElementType);
        if (t is GenericParameter) return t.Name;
        return t.Name switch
        {
            "Void" => "void",
            "String" => "string",
            "Int32" => "int",
            "Int64" => "long",
            "Int16" => "short",
            "Boolean" => "bool",
            "Double" => "double",
            "Single" => "float",
            "Decimal" => "decimal",
            "Byte" => "byte",
            "Object" => "object",
            "Char" => "char",
            _ => t.Name
        };
    }
}
