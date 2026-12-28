using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RestToOpenApi;

/// <summary>Finds conventional route templates by scanning the IL of route-registration methods
/// (WebApiConfig.Register, RouteConfig.RegisterRoutes, Startup.Configure, Program) for calls to
/// MapHttpRoute / MapRoute / MapControllerRoute etc.</summary>
internal static class RoutingDiscovery
{
    private static readonly HashSet<string> MapCalls = new()
    {
        "MapHttpRoute", "MapRoute", "MapControllerRoute", "MapDefaultControllerRoute"
    };

    public static RoutingInfo Discover(ModuleDefinition module, List<TypeDefinition> controllers)
    {
        var info = new RoutingInfo();
        var refs = module.AssemblyReferences.Select(a => a.Name).ToList();
        bool webApi = refs.Any(r => r == "System.Web.Http");
        bool core = refs.Any(r => r.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        bool mvc = refs.Any(r => r == "System.Web.Mvc");

        int webApiControllers = controllers.Count(c => ControllerDetector.FrameworkOf(c) == Framework.AspNetWebApi2);
        int coreControllers = controllers.Count(c => ControllerDetector.FrameworkOf(c) == Framework.AspNetCore);
        info.Framework = coreControllers > webApiControllers ? Framework.AspNetCore
            : webApiControllers > 0 ? Framework.AspNetWebApi2
            : core ? Framework.AspNetCore : webApi ? Framework.AspNetWebApi2 : mvc ? Framework.AspNetMvc : Framework.Unknown;

        foreach (var type in CecilUtil.AllTypes(module))
        {
            foreach (var m in type.Methods)
            {
                if (!m.HasBody) continue;
                ScanMethod(m, type, info);
            }
        }

        if (info.ConventionalRoutes.Count == 0)
            info.Notes.Add("No conventional route registration (MapHttpRoute/MapRoute) found in this assembly; assuming the framework default template. Route registration may live in another assembly (e.g. the web host). Use --route-template to override.");
        return info;
    }

    private static void ScanMethod(MethodDefinition m, TypeDefinition type, RoutingInfo info)
    {
        var ins = m.Body.Instructions;
        for (int i = 0; i < ins.Count; i++)
        {
            var cur = ins[i];
            if (cur.OpCode.Code != Code.Call && cur.OpCode.Code != Code.Callvirt) continue;
            if (cur.Operand is not MethodReference mr) continue;

            if (mr.Name == "MapHttpAttributeRoutes" || mr.Name == "MapAttributeRoutes")
                info.AttributeRoutingEnabled = true;

            if (mr.Name == "Add" && mr.DeclaringType.Name.Contains("Filter") )
            {
                // config.Filters.Add(new X()) - look back a few instructions for the constructed type
                for (int j = i - 1; j >= 0 && j >= i - 6; j--)
                {
                    if (ins[j].OpCode.Code == Code.Newobj && ins[j].Operand is MethodReference ctor)
                    {
                        var def = CecilUtil.SafeResolve(ctor.DeclaringType);
                        var n = ctor.DeclaringType.Name;
                        bool auth = n == "AuthorizeAttribute" || AuthNames.LooksLikeAuth(n);
                        if (def != null && CecilUtil.ImplementsInterface(def, "IAuthenticationFilter", "IAuthorizationFilter")) auth = true;
                        if (auth)
                        {
                            if (n == "AuthorizeAttribute") info.GlobalAuthorize = true;
                            if (!info.GlobalAuthFilters.Contains(n)) info.GlobalAuthFilters.Add(n);
                        }
                        break;
                    }
                }
            }

            if (!MapCalls.Contains(mr.Name)) continue;
            var parms = mr.Parameters;
            int templateIdx = -1, nameIdx = -1, defaultsIdx = -1;
            for (int p = 0; p < parms.Count; p++)
            {
                var pn = parms[p].Name;
                if (pn == "routeTemplate" || pn == "template" || pn == "url") templateIdx = p;
                else if (pn == "name") nameIdx = p;
                else if (pn == "defaults") defaultsIdx = p;
            }
            if (templateIdx < 0)
            {
                // fallback: first string parameter after an optional route collection
                for (int p = 0; p < parms.Count; p++)
                    if (parms[p].ParameterType.FullName == "System.String") { if (nameIdx < 0 && p + 1 < parms.Count && parms[p + 1].ParameterType.FullName == "System.String") { nameIdx = p; templateIdx = p + 1; } else templateIdx = p; break; }
            }
            if (templateIdx < 0) continue;

            // Walk backwards collecting values pushed for each argument.
            var argValues = new Dictionary<int, object?>();
            int depth = 0;
            int argIndex = parms.Count - 1;
            var pendingOptional = new List<string>();
            for (int j = i - 1; j >= 0 && argIndex >= 0; j--)
            {
                var x = ins[j];
                if (x.OpCode.Code == Code.Ldstr && depth == 0)
                {
                    argValues[argIndex--] = (string)x.Operand;
                    continue;
                }
                if (x.OpCode.Code == Code.Newobj && x.Operand is MethodReference c && c.DeclaringType.Name.Contains("AnonymousType"))
                {
                    // defaults anonymous object: capture property names and which are Optional
                    var props = DefaultsOfAnonymous(ins, j, c);
                    argValues[argIndex--] = props;
                    continue;
                }
                if (depth == 0 && (x.OpCode.Code == Code.Ldnull))
                {
                    argValues[argIndex--] = null;
                    continue;
                }
                // skip over nested expressions crudely
                if (IsPush(x)) { if (depth > 0) depth--; }
                if (IsCall(x) && x.Operand is MethodReference cm)
                {
                    int consumed = cm.Parameters.Count + (cm.HasThis && x.OpCode.Code != Code.Newobj ? 1 : 0);
                    int produced = cm.ReturnType.FullName == "System.Void" ? 0 : 1;
                    depth += consumed - produced;
                }
            }

            var template = argValues.TryGetValue(templateIdx, out var tv) ? tv as string : null;
            if (template == null) continue;
            var rt = new RouteTemplateInfo
            {
                Template = template,
                Name = nameIdx >= 0 && argValues.TryGetValue(nameIdx, out var nv) ? nv as string ?? "" : "",
                Source = type.FullName + "." + m.Name
            };
            if (defaultsIdx >= 0 && argValues.TryGetValue(defaultsIdx, out var dv) && dv is List<string> optional)
                foreach (var o in optional) rt.OptionalParams.Add(o);
            else
            {
                // defaults could not be read: treat every placeholder after {controller}/{action} as optional
                foreach (var ph in RouteTemplate.Placeholders(template))
                    if (!ph.Equals("controller", StringComparison.OrdinalIgnoreCase) && !ph.Equals("action", StringComparison.OrdinalIgnoreCase))
                        rt.OptionalParams.Add(ph);
            }
            if (!info.ConventionalRoutes.Any(r => r.Template == rt.Template)) info.ConventionalRoutes.Add(rt);
        }
    }

    /// <summary>Reads the defaults anonymous object created at newobjIdx. Returns names of properties set to RouteParameter.Optional.</summary>
    private static List<string> DefaultsOfAnonymous(Mono.Collections.Generic.Collection<Instruction> ins, int newobjIdx, MethodReference ctor)
    {
        var optional = new List<string>();
        var names = ctor.DeclaringType is GenericInstanceType g
            ? g.GenericArguments.Select(_ => "").ToList()
            : new List<string>();
        // generic parameter names of anonymous types are the property names
        if (ctor.DeclaringType is GenericInstanceType gi)
        {
            var def = CecilUtil.SafeResolve(gi.ElementType);
            if (def != null && def.GenericParameters.Count == gi.GenericArguments.Count)
                names = def.GenericParameters.Select(gp => gp.Name.Replace("j__TPar", "").Trim('<', '>')).ToList();
        }
        // values are pushed before the newobj in order; find them by walking back ctor.Parameters.Count pushes
        var values = new List<bool>();
        int need = ctor.Parameters.Count;
        for (int j = newobjIdx - 1; j >= 0 && values.Count < need; j--)
        {
            var x = ins[j];
            if (x.OpCode.Code == Code.Ldsfld && x.Operand is FieldReference fr && fr.Name == "Optional")
            {
                values.Insert(0, true);
            }
            else if (IsPush(x) && !IsCall(x))
            {
                values.Insert(0, false);
            }
            else if (x.OpCode.Code == Code.Box)
            {
                // ignore box
            }
        }
        for (int k = 0; k < values.Count && k < names.Count; k++)
            if (values[k]) optional.Add(names[k]);
        return optional;
    }

    private static bool IsCall(Instruction x) => x.OpCode.Code == Code.Call || x.OpCode.Code == Code.Callvirt || x.OpCode.Code == Code.Newobj;

    private static bool IsPush(Instruction x)
    {
        var c = x.OpCode.Code;
        if (c == Code.Ldstr || c == Code.Ldnull || c == Code.Ldsfld || c == Code.Ldfld || c == Code.Box) return true;
        if (c.ToString().StartsWith("Ldc", StringComparison.Ordinal)) return true;
        if (c.ToString().StartsWith("Ldarg", StringComparison.Ordinal)) return true;
        if (c.ToString().StartsWith("Ldloc", StringComparison.Ordinal)) return true;
        if (c == Code.Newobj || c == Code.Call || c == Code.Callvirt) return true;
        return false;
    }
}

internal static class RouteTemplate
{
    public sealed record Segment(string Raw, bool IsParam, string Name, bool Optional, string? Default, string? Constraint, bool CatchAll);

    public static List<Segment> Parse(string template)
    {
        var result = new List<Segment>();
        foreach (var raw in template.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.StartsWith('{') && raw.EndsWith('}') && raw.IndexOf('{', 1) < 0 && raw.IndexOf('}') == raw.Length - 1)
            {
                var inner = raw.Substring(1, raw.Length - 2);
                bool optional = false, catchAll = false;
                string? def = null, constraint = null;
                if (inner.StartsWith('*')) { catchAll = true; inner = inner.Substring(1); if (inner.StartsWith('*')) inner = inner.Substring(1); }
                var eq = inner.IndexOf('=');
                if (eq >= 0) { def = inner.Substring(eq + 1); inner = inner.Substring(0, eq); optional = true; }
                if (inner.EndsWith('?')) { optional = true; inner = inner.TrimEnd('?'); }
                var colon = inner.IndexOf(':');
                if (colon >= 0) { constraint = inner.Substring(colon + 1); inner = inner.Substring(0, colon); }
                result.Add(new Segment(raw, true, inner.Trim(), optional, def, constraint, catchAll));
            }
            else result.Add(new Segment(raw, false, raw, false, null, null, false));
        }
        return result;
    }

    public static List<string> Placeholders(string template) => Parse(template).Where(s => s.IsParam).Select(s => s.Name).ToList();
}
