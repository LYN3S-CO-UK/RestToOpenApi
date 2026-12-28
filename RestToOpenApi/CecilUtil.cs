using Mono.Cecil;

namespace RestToOpenApi;

/// <summary>Small helpers over Mono.Cecil metadata. Everything is read from metadata only, so
/// referenced assemblies (System.Web.Http etc.) do not need to be present.</summary>
internal static class CecilUtil
{
    public static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition module)
    {
        foreach (var t in module.Types)
        {
            yield return t;
            foreach (var n in Nested(t)) yield return n;
        }
    }

    private static IEnumerable<TypeDefinition> Nested(TypeDefinition t)
    {
        foreach (var n in t.NestedTypes)
        {
            yield return n;
            foreach (var nn in Nested(n)) yield return nn;
        }
    }

    public static TypeDefinition? SafeResolve(TypeReference? tr)
    {
        if (tr == null) return null;
        try { return tr.Resolve(); } catch { return null; }
    }

    /// <summary>Base types, nearest first. Stops when a base type cannot be resolved (framework base).</summary>
    public static IEnumerable<TypeReference> BaseChain(TypeDefinition t)
    {
        var seen = new HashSet<string>();
        TypeReference? b = t.BaseType;
        while (b != null && seen.Add(b.FullName))
        {
            yield return b;
            var def = SafeResolve(b);
            if (def == null) yield break;
            b = def.BaseType;
        }
    }

    public static bool HasAttr(ICustomAttributeProvider p, string shortName) =>
        p.HasCustomAttributes && p.CustomAttributes.Any(a => a.AttributeType.Name == shortName || a.AttributeType.Name == shortName + "Attribute");

    public static CustomAttribute? Attr(ICustomAttributeProvider p, string shortName) =>
        p.HasCustomAttributes ? p.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == shortName || a.AttributeType.Name == shortName + "Attribute") : null;

    public static IEnumerable<CustomAttribute> Attrs(ICustomAttributeProvider p, string shortName) =>
        p.HasCustomAttributes ? p.CustomAttributes.Where(a => a.AttributeType.Name == shortName || a.AttributeType.Name == shortName + "Attribute") : Enumerable.Empty<CustomAttribute>();

    public static object? CtorArg(CustomAttribute? a, int index = 0)
    {
        if (a == null || a.ConstructorArguments.Count <= index) return null;
        return a.ConstructorArguments[index].Value;
    }

    public static string? CtorString(CustomAttribute? a, int index = 0) => CtorArg(a, index) as string;

    public static List<string> CtorStrings(CustomAttribute? a, int index = 0)
    {
        var v = CtorArg(a, index);
        var list = new List<string>();
        if (v is string s) list.Add(s);
        else if (v is CustomAttributeArgument[] arr)
            foreach (var x in arr) if (x.Value is string xs) list.Add(xs);
        return list;
    }

    public static object? NamedArg(CustomAttribute? a, string name)
    {
        if (a == null) return null;
        foreach (var p in a.Properties) if (p.Name == name) return p.Argument.Value;
        foreach (var f in a.Fields) if (f.Name == name) return f.Argument.Value;
        return null;
    }

    public static bool IsCompilerGenerated(ICustomAttributeProvider p) => HasAttr(p, "CompilerGenerated");

    /// <summary>True if the attribute type is, or derives from, an attribute with one of the given names.</summary>
    public static bool AttrIsOrDerivesFrom(CustomAttribute a, params string[] names)
    {
        var t = a.AttributeType;
        var seen = new HashSet<string>();
        while (t != null && seen.Add(t.FullName))
        {
            if (names.Contains(t.Name)) return true;
            var def = SafeResolve(t);
            if (def == null) return false;
            t = def.BaseType;
        }
        return false;
    }

    public static bool ImplementsInterface(TypeDefinition t, params string[] ifaceNames)
    {
        var seen = new HashSet<string>();
        TypeDefinition? cur = t;
        while (cur != null && seen.Add(cur.FullName))
        {
            if (cur.HasInterfaces && cur.Interfaces.Any(i => ifaceNames.Contains(i.InterfaceType.Name))) return true;
            cur = SafeResolve(cur.BaseType);
        }
        return false;
    }

    public static bool IsNullable(TypeReference t, out TypeReference inner)
    {
        if (t is GenericInstanceType g && g.ElementType.FullName == "System.Nullable`1")
        {
            inner = g.GenericArguments[0];
            return true;
        }
        inner = t;
        return false;
    }

    public static TypeReference UnwrapNullable(TypeReference t) => IsNullable(t, out var i) ? i : t;

    private static readonly HashSet<string> SimpleNames = new(StringComparer.Ordinal)
    {
        "System.Boolean", "System.Byte", "System.SByte", "System.Char", "System.Int16", "System.UInt16",
        "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double",
        "System.Decimal", "System.String", "System.DateTime", "System.DateTimeOffset", "System.TimeSpan",
        "System.Guid", "System.Uri", "System.DateOnly", "System.TimeOnly", "System.Half", "System.Int128", "System.UInt128"
    };

    public static bool IsSimple(TypeReference t)
    {
        t = UnwrapNullable(t);
        if (t.IsByReference) t = ((ByReferenceType)t).ElementType;
        if (SimpleNames.Contains(t.FullName)) return true;
        if (t.IsGenericParameter) return false;
        var def = SafeResolve(t);
        return def != null && def.IsEnum;
    }

    public static bool IsEnum(TypeReference t)
    {
        var def = SafeResolve(UnwrapNullable(t));
        return def != null && def.IsEnum;
    }
}
