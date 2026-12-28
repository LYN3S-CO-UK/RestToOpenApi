using System.Text.Json.Nodes;
using Mono.Cecil;

namespace RestToOpenApi;

/// <summary>Maps CLR types to OpenAPI 3.0 schemas and collects component schemas for DTOs/enums.</summary>
internal sealed class SchemaBuilder
{
    private readonly Dictionary<string, string> _names = new(); // type full name -> schema name
    private readonly Dictionary<string, TypeReference> _pending = new();
    public JsonObject Schemas { get; } = new();
    public List<string> Notes { get; } = new();

    private static readonly HashSet<string> OpaqueTypes = new()
    {
        "System.Object", "System.Dynamic.ExpandoObject", "Newtonsoft.Json.Linq.JObject", "Newtonsoft.Json.Linq.JToken",
        "Newtonsoft.Json.Linq.JArray", "Newtonsoft.Json.Linq.JValue", "System.Text.Json.JsonElement", "System.Text.Json.Nodes.JsonNode",
        "System.Text.Json.Nodes.JsonObject", "System.Xml.Linq.XElement", "System.Xml.XmlElement"
    };

    public JsonObject SchemaFor(TypeReference t)
    {
        if (t is ByReferenceType br) t = br.ElementType;
        if (t is GenericParameter) return new JsonObject();

        bool nullable = CecilUtil.IsNullable(t, out var inner);
        if (nullable) t = inner;

        if (t is ArrayType arr)
        {
            if (arr.ElementType.FullName == "System.Byte")
                return Nullable(new JsonObject { ["type"] = "string", ["format"] = "byte" }, nullable);
            return Nullable(new JsonObject { ["type"] = "array", ["items"] = SchemaFor(arr.ElementType) }, nullable);
        }

        if (t is GenericInstanceType g)
        {
            var def = g.ElementType.FullName;
            var n = g.ElementType.Name;
            if (IsCollectionName(n) && g.GenericArguments.Count == 1)
                return Nullable(new JsonObject { ["type"] = "array", ["items"] = SchemaFor(g.GenericArguments[0]) }, nullable);
            if (IsDictionaryName(n) && g.GenericArguments.Count == 2)
                return Nullable(new JsonObject { ["type"] = "object", ["additionalProperties"] = SchemaFor(g.GenericArguments[1]) }, nullable);
            if (def.StartsWith("System.Linq.ILookup", StringComparison.Ordinal) || n == "IGrouping`2")
                return Nullable(new JsonObject { ["type"] = "array", ["items"] = SchemaFor(g.GenericArguments[1]) }, nullable);
            // Other generic types: describe the generic definition
            var gd = CecilUtil.SafeResolve(g.ElementType);
            if (gd != null && !gd.IsEnum) return Nullable(ComponentRef(g), nullable);
        }

        switch (t.FullName)
        {
            case "System.Boolean": return Nullable(new JsonObject { ["type"] = "boolean" }, nullable);
            case "System.Byte": case "System.SByte": return Nullable(new JsonObject { ["type"] = "integer", ["format"] = "int32" }, nullable);
            case "System.Int16": case "System.UInt16": return Nullable(new JsonObject { ["type"] = "integer", ["format"] = "int32" }, nullable);
            case "System.Int32": case "System.UInt32": return Nullable(new JsonObject { ["type"] = "integer", ["format"] = "int32" }, nullable);
            case "System.Int64": case "System.UInt64": return Nullable(new JsonObject { ["type"] = "integer", ["format"] = "int64" }, nullable);
            case "System.Single": return Nullable(new JsonObject { ["type"] = "number", ["format"] = "float" }, nullable);
            case "System.Double": return Nullable(new JsonObject { ["type"] = "number", ["format"] = "double" }, nullable);
            case "System.Decimal": return Nullable(new JsonObject { ["type"] = "number", ["format"] = "double" }, nullable);
            case "System.String": case "System.Char": return Nullable(new JsonObject { ["type"] = "string" }, nullable);
            case "System.DateTime": case "System.DateTimeOffset": case "System.DateOnly": return Nullable(new JsonObject { ["type"] = "string", ["format"] = "date-time" }, nullable);
            case "System.TimeSpan": case "System.TimeOnly": return Nullable(new JsonObject { ["type"] = "string", ["format"] = "time" }, nullable);
            case "System.Guid": return Nullable(new JsonObject { ["type"] = "string", ["format"] = "uuid" }, nullable);
            case "System.Uri": return Nullable(new JsonObject { ["type"] = "string", ["format"] = "uri" }, nullable);
            case "System.Void": return new JsonObject();
        }
        if (OpaqueTypes.Contains(t.FullName)) return new JsonObject { ["description"] = "Untyped value (" + t.Name + ")" };
        if (t.FullName == "System.Net.Http.HttpResponseMessage" || t.FullName == "System.Net.Http.HttpContent" || t.FullName == "System.IO.Stream")
            return new JsonObject { ["type"] = "string", ["format"] = "binary" };

        var td = CecilUtil.SafeResolve(t);
        if (td == null)
        {
            // Unresolvable external type (e.g. a library DTO): describe loosely.
            if (t.Namespace.StartsWith("System", StringComparison.Ordinal)) return new JsonObject { ["description"] = t.FullName };
            return Nullable(ComponentRef(t), nullable);
        }
        if (td.IsEnum) return Nullable(ComponentRef(t), nullable);
        if (td.IsInterface && t.Name.StartsWith("IEnumerable")) return new JsonObject { ["type"] = "array", ["items"] = new JsonObject() };
        return Nullable(ComponentRef(t), nullable);
    }

    private static JsonObject Nullable(JsonObject o, bool nullable)
    {
        if (nullable) o["nullable"] = true;
        return o;
    }

    private static bool IsCollectionName(string n) => n is "List`1" or "IEnumerable`1" or "IList`1" or "ICollection`1" or "IReadOnlyList`1"
        or "IReadOnlyCollection`1" or "ISet`1" or "HashSet`1" or "Collection`1" or "ObservableCollection`1" or "Queue`1" or "Stack`1" or "SortedSet`1" or "IQueryable`1";

    private static bool IsDictionaryName(string n) => n is "Dictionary`2" or "IDictionary`2" or "IReadOnlyDictionary`2" or "SortedDictionary`2" or "ConcurrentDictionary`2" or "SortedList`2";

    private JsonObject ComponentRef(TypeReference t)
    {
        var key = t.FullName;
        if (!_names.TryGetValue(key, out var name))
        {
            name = MakeName(t);
            int i = 2;
            var baseName = name;
            while (_names.Values.Contains(name)) name = baseName + "_" + i++;
            _names[key] = name;
            _pending[key] = t;
        }
        return new JsonObject { ["$ref"] = "#/components/schemas/" + name };
    }

    private static string MakeName(TypeReference t)
    {
        string Clean(string s)
        {
            var tick = s.IndexOf('`');
            if (tick >= 0) s = s.Substring(0, tick);
            return new string(s.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-' ? c : '_').ToArray());
        }
        if (t is GenericInstanceType g)
            return Clean(g.ElementType.Name) + "Of" + string.Join("And", g.GenericArguments.Select(MakeName));
        return Clean(t.Name);
    }

    /// <summary>Emit all referenced component schemas (transitively).</summary>
    public void Flush()
    {
        while (_pending.Count > 0)
        {
            var (key, t) = _pending.First();
            _pending.Remove(key);
            Schemas[_names[key]] = BuildComponent(t);
        }
        // Sort schemas alphabetically for stable output
        var sorted = Schemas.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var kv in sorted) Schemas.Remove(kv.Key);
        foreach (var kv in sorted) Schemas[kv.Key] = kv.Value?.DeepClone();
    }

    private JsonObject BuildComponent(TypeReference t)
    {
        var def = CecilUtil.SafeResolve(t is GenericInstanceType gi ? gi.ElementType : t);
        if (def == null)
            return new JsonObject { ["type"] = "object", ["description"] = $"External type {t.FullName} (definition not available in the analysed assembly or its folder)." };

        if (def.IsEnum)
        {
            var values = new JsonArray();
            var names = new JsonArray();
            string underlying = def.Fields.FirstOrDefault(f => f.Name == "value__")?.FieldType.FullName ?? "System.Int32";
            bool isString = underlying == "System.String";
            foreach (var f in def.Fields.Where(f => f.IsStatic && f.HasConstant))
            {
                names.Add(f.Name);
                if (isString) values.Add(f.Name);
                else values.Add(JsonValue.Create(Convert.ToInt64(f.Constant)));
            }
            var e = new JsonObject { ["type"] = isString ? "string" : "integer", ["enum"] = values, ["x-enum-names"] = names };
            if (CecilUtil.HasAttr(def, "Flags")) e["description"] = "Flags enum; values may be combined.";
            return e;
        }

        var obj = new JsonObject { ["type"] = "object" };
        var props = new JsonObject();
        var required = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var bases = new List<string>();

        TypeDefinition? cur = def;
        var chain = new List<TypeDefinition>();
        while (cur != null && cur.FullName != "System.Object" && cur.FullName != "System.ValueType")
        {
            chain.Add(cur);
            var next = CecilUtil.SafeResolve(cur.BaseType);
            if (next == null) { if (cur.BaseType != null && cur.BaseType.FullName != "System.Object") bases.Add(cur.BaseType.FullName + " (external)"); break; }
            cur = next;
        }
        chain.Reverse(); // base properties first
        if (chain.Count > 1) obj["x-base-types"] = new JsonArray(chain.Take(chain.Count - 1).Select(c => (JsonNode)c.FullName).ToArray());

        foreach (var type in chain)
        {
            foreach (var p in type.Properties)
            {
                if (p.GetMethod == null || !p.GetMethod.IsPublic || p.GetMethod.IsStatic || p.HasParameters) continue;
                if (IsIgnored(p)) continue;
                var jsonName = JsonName(p) ?? p.Name;
                if (!seen.Add(jsonName)) { props.Remove(jsonName); }
                var s = SchemaFor(p.PropertyType);
                props[jsonName] = s;
                if (IsRequired(p)) required.Add(jsonName);
                seen.Add(jsonName);
            }
            foreach (var f in type.Fields)
            {
                if (!f.IsPublic || f.IsStatic || CecilUtil.IsCompilerGenerated(f) || f.Name.Contains('<')) continue;
                if (IsIgnored(f)) continue;
                var jsonName = JsonName(f) ?? f.Name;
                if (!seen.Add(jsonName)) continue;
                props[jsonName] = SchemaFor(f.FieldType);
            }
        }
        obj["properties"] = props;
        if (required.Count > 0) obj["required"] = required;
        if (def.IsAbstract) obj["description"] = "Abstract type; derived types may add properties.";
        return obj;
    }

    private static bool IsIgnored(ICustomAttributeProvider p) =>
        CecilUtil.HasAttr(p, "JsonIgnore") || CecilUtil.HasAttr(p, "IgnoreDataMember") || CecilUtil.HasAttr(p, "NonSerialized");

    private static string? JsonName(ICustomAttributeProvider p)
    {
        var jp = CecilUtil.Attr(p, "JsonProperty");
        if (jp != null && CecilUtil.CtorString(jp) is string s && s.Length > 0) return s;
        var dm = CecilUtil.Attr(p, "DataMember");
        if (dm != null && CecilUtil.NamedArg(dm, "Name") is string d && d.Length > 0) return d;
        var jpn = CecilUtil.Attr(p, "JsonPropertyName");
        if (jpn != null && CecilUtil.CtorString(jpn) is string n && n.Length > 0) return n;
        return null;
    }

    private static bool IsRequired(PropertyDefinition p)
    {
        var jp = CecilUtil.Attr(p, "JsonProperty");
        if (jp != null && CecilUtil.NamedArg(jp, "Required") is int r && r >= 2) return true; // Required.AllowNull=2, Always=3
        var dm = CecilUtil.Attr(p, "DataMember");
        if (dm != null && CecilUtil.NamedArg(dm, "IsRequired") is bool b && b) return true;
        if (CecilUtil.HasAttr(p, "Required")) return true;
        return false;
    }
}
