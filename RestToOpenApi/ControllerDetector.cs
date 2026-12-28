using Mono.Cecil;

namespace RestToOpenApi;

internal static class ControllerDetector
{
    public static Framework FrameworkOf(TypeDefinition t)
    {
        foreach (var b in CecilUtil.BaseChain(t))
        {
            if (b.FullName == "System.Web.Http.ApiController" || b.Name == "ApiController") return Framework.AspNetWebApi2;
            if (b.FullName == "Microsoft.AspNetCore.Mvc.ControllerBase" || b.FullName == "Microsoft.AspNetCore.Mvc.Controller") return Framework.AspNetCore;
            if (b.FullName == "System.Web.Mvc.Controller") return Framework.AspNetMvc;
        }
        return Framework.Unknown;
    }

    public static List<TypeDefinition> FindControllers(ModuleDefinition module, bool includeMvc)
    {
        var list = new List<TypeDefinition>();
        foreach (var t in CecilUtil.AllTypes(module))
        {
            if (!t.IsClass || t.IsAbstract || CecilUtil.HasAttr(t, "NonController")) continue;
            if (t.Name.StartsWith('<')) continue;
            var fw = FrameworkOf(t);
            if (fw == Framework.AspNetWebApi2 || fw == Framework.AspNetCore || (includeMvc && fw == Framework.AspNetMvc))
                list.Add(t);
            else if (fw == Framework.Unknown && CecilUtil.HasAttr(t, "ApiController") && t.Name.EndsWith("Controller"))
                list.Add(t); // ASP.NET Core POCO controller with [ApiController]
            else if (fw == Framework.Unknown && LooksLikeControllerWithUnresolvedBase(t))
                list.Add(t); // derives (via a base class in a missing external DLL) from a *Controller / *ControllerBase type
        }
        return list.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
    }

    /// <summary>Controllers whose base class lives in an external assembly that is not available: the chain cannot be followed
    /// to ApiController/ControllerBase, so rely on the unresolved base type name plus controller-like naming or routing attributes.</summary>
    private static bool LooksLikeControllerWithUnresolvedBase(TypeDefinition t)
    {
        if (t.BaseType == null || CecilUtil.SafeResolve(t.BaseType) != null) return false;
        var bn = t.BaseType.Name;
        var tick = bn.IndexOf('`');
        if (tick >= 0) bn = bn.Substring(0, tick);
        if (!(bn.EndsWith("Controller", StringComparison.Ordinal) || bn.EndsWith("ControllerBase", StringComparison.Ordinal) || bn.EndsWith("ApiController", StringComparison.Ordinal))) return false;
        if (t.Namespace.StartsWith("System.", StringComparison.Ordinal)) return false;
        return t.Name.EndsWith("Controller", StringComparison.Ordinal)
            || CecilUtil.HasAttr(t, "Route") || CecilUtil.HasAttr(t, "RoutePrefix") || CecilUtil.HasAttr(t, "ApiController")
            || t.Methods.Any(m => m.CustomAttributes.Any(a => a.AttributeType.Name is "RouteAttribute" or "HttpGetAttribute" or "HttpPostAttribute" or "HttpPutAttribute" or "HttpDeleteAttribute" or "HttpPatchAttribute"));
    }

    public static string ControllerName(TypeDefinition t)
    {
        var n = t.Name;
        var tick = n.IndexOf('`');
        if (tick >= 0) n = n.Substring(0, tick);
        if (n.EndsWith("Controller", StringComparison.Ordinal) && n.Length > "Controller".Length) n = n.Substring(0, n.Length - "Controller".Length);
        return n;
    }
}
