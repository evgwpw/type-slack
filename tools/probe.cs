#:property PublishAot=false
// Зонд реализуемости: скачивает версии пакета с NuGet, читает сборку через System.Reflection.Metadata
// и проверяет (1) хэш коммита в AssemblyInformationalVersion, (2) наличие символов (snupkg / встроенный PDB),
// (3) правдоподобность «мощности формы» типов: сколько бит состояния несут флаги (bool, enum, Nullable<значимого типа>);
//     ссылки, объявленные как допускающие null, считаются отдельно (необязательные части).
// Запуск: dotnet run probe.cs [пакет] [версии...]
using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Прокси с Windows-авторизацией (корпоративная сеть): адрес в переменной PROXY_URL. Без неё — прямое соединение.
var handler = new HttpClientHandler();
if (Environment.GetEnvironmentVariable("PROXY_URL") is { Length: > 0 } proxyUrl)
    handler.Proxy = new WebProxy(proxyUrl) { UseDefaultCredentials = true };
using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };

string package = (args.Length > 0 ? args[0] : "Microsoft.EntityFrameworkCore").ToLowerInvariant();
string[] versions = args.Length > 1 ? args[1..] : ["3.1.32", "6.0.36", "9.0.0"];

foreach (var version in versions)
{
    Console.WriteLine($"=== {package} {version}");
    var nupkg = await http.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{package}.{version}.nupkg");
    using var zip = new ZipArchive(new MemoryStream(nupkg));
    var dllEntry = zip.Entries
        .Where(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                    && e.Name.Equals(package + ".dll", StringComparison.OrdinalIgnoreCase))
        .OrderBy(e => e.FullName.Contains("netstandard") ? 0 : 1).ThenBy(e => e.FullName)
        .LastOrDefault();
    if (dllEntry is null) { Console.WriteLine("  нет DLL в lib/"); continue; }
    Console.WriteLine($"  сборка: {dllEntry.FullName}");

    var dll = new MemoryStream();
    using (var s = dllEntry.Open()) s.CopyTo(dll);
    dll.Position = 0;
    using var pe = new PEReader(dll);
    var md = pe.GetMetadataReader();

    // 1. Хэш коммита
    Console.WriteLine($"  InformationalVersion: {InformationalVersion(md) ?? "(нет)"}");

    // 2. Символы
    var debug = pe.ReadDebugDirectory();
    Console.WriteLine($"  отладочный каталог: {string.Join(", ", debug.Select(d => d.Type))}");
    using (var req = new HttpRequestMessage(HttpMethod.Head, $"https://globalcdn.nuget.org/symbol-packages/{package}.{version}.snupkg"))
    {
        var resp = await http.SendAsync(req);
        Console.WriteLine($"  snupkg на nuget.org: {(int)resp.StatusCode}");
    }

    // 3. Мощность формы
    var enums = LocalEnums(md);
    var provider = new NameProvider();
    var report = new List<(string Type, double Bits, int Optional, List<string> Fields)>();
    int types = 0;
    foreach (var th in md.TypeDefinitions)
    {
        var td = md.GetTypeDefinition(th);
        var name = FullName(md, th);
        if (name.Contains('<') || enums.ContainsKey(name) || IsCompilerGenerated(md, td.GetCustomAttributes())) continue;
        types++;
        byte typeContext = NullableContext(md, td.GetCustomAttributes()) ?? 1;
        double bits = 0;
        int optional = 0;
        var fields = new List<string>();
        foreach (var fh in td.GetFields())
        {
            var fd = md.GetFieldDefinition(fh);
            if ((fd.Attributes & System.Reflection.FieldAttributes.Static) != 0) continue;
            var ftype = fd.DecodeSignature(provider, null);
            var fname = md.GetString(fd.Name);
            byte nullable = NullableFlag(md, fd.GetCustomAttributes()) ?? typeContext;
            bool isValue = provider.ValueTypes.Contains(ftype) || IsPrimitiveValue(ftype) || enums.ContainsKey(ftype) || ftype.StartsWith("System.Nullable`1") || ftype.StartsWith("!");
            int factor = Factor(ftype, enums, isRefNullable: false);
            if (factor > 1)
            {
                bits += Math.Log2(factor);
                fields.Add($"{fname}:{Short(ftype)}×{factor}");
            }
            else if (!isValue && nullable == 2) optional++;
        }
        if (bits > 0 || optional > 0) report.Add((name, bits, optional, fields));
    }
    Console.WriteLine($"  типов: {types}, с флагами или необязательными ссылками: {report.Count}, enum: {enums.Count}");
    foreach (var r in report.OrderByDescending(r => r.Bits).Take(8))
        Console.WriteLine($"  {r.Bits,5:F1} бит флагов, {r.Optional,2} необяз. ссылок  {r.Type}  [{string.Join(", ", r.Fields.Take(6))}{(r.Fields.Count > 6 ? ", …" : "")}]");
}

static int Factor(string t, Dictionary<string, int> enums, bool isRefNullable)
{
    if (t == "System.Boolean") return 2;
    if (enums.TryGetValue(t, out var k)) return Math.Max(k, 1);
    if (t.StartsWith("System.Nullable`1<") && t.EndsWith(">"))
        return Factor(t[18..^1], enums, false) is var inner and > 1 ? inner + 1 : 2;
    return isRefNullable ? 2 : 1;
}

static bool IsPrimitiveValue(string t) => t is "System.Boolean" or "System.Int32" or "System.Int64" or "System.Double"
    or "System.Single" or "System.Byte" or "System.Char" or "System.Int16" or "System.UInt32" or "System.UInt64" or "System.Decimal" or "System.IntPtr";

static string Short(string t) => t.Length > 40 ? "…" + t[^39..] : t;

static Dictionary<string, int> LocalEnums(MetadataReader md)
{
    var result = new Dictionary<string, int>();
    foreach (var th in md.TypeDefinitions)
    {
        var td = md.GetTypeDefinition(th);
        if (td.BaseType.IsNil || td.BaseType.Kind != HandleKind.TypeReference) continue;
        var br = md.GetTypeReference((TypeReferenceHandle)td.BaseType);
        if (md.GetString(br.Namespace) != "System" || md.GetString(br.Name) != "Enum") continue;
        int count = td.GetFields().Count(f => (md.GetFieldDefinition(f).Attributes & System.Reflection.FieldAttributes.Literal) != 0);
        result[FullName(md, th)] = count;
    }
    return result;
}

static string FullName(MetadataReader md, TypeDefinitionHandle h)
{
    var td = md.GetTypeDefinition(h);
    var name = md.GetString(td.Name);
    var declaring = td.GetDeclaringType();
    if (!declaring.IsNil) return FullName(md, declaring) + "+" + name;
    var ns = md.GetString(td.Namespace);
    return ns.Length == 0 ? name : ns + "." + name;
}

static string AttributeName(MetadataReader md, CustomAttribute a)
{
    if (a.Constructor.Kind == HandleKind.MemberReference)
    {
        var mr = md.GetMemberReference((MemberReferenceHandle)a.Constructor);
        if (mr.Parent.Kind == HandleKind.TypeReference)
            return md.GetString(md.GetTypeReference((TypeReferenceHandle)mr.Parent).Name);
        if (mr.Parent.Kind == HandleKind.TypeDefinition)
            return md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)mr.Parent).Name);
    }
    else if (a.Constructor.Kind == HandleKind.MethodDefinition)
    {
        var m = md.GetMethodDefinition((MethodDefinitionHandle)a.Constructor);
        return md.GetString(md.GetTypeDefinition(m.GetDeclaringType()).Name);
    }
    return "";
}

static bool IsCompilerGenerated(MetadataReader md, CustomAttributeHandleCollection attrs) =>
    attrs.Any(h => AttributeName(md, md.GetCustomAttribute(h)) == "CompilerGeneratedAttribute");

// NullableAttribute(byte) или NullableAttribute(byte[]) — берём первый байт: 1 = не null, 2 = может быть null.
static byte? NullableFlag(MetadataReader md, CustomAttributeHandleCollection attrs) => FirstByteOf(md, attrs, "NullableAttribute");
static byte? NullableContext(MetadataReader md, CustomAttributeHandleCollection attrs) => FirstByteOf(md, attrs, "NullableContextAttribute");

static byte? FirstByteOf(MetadataReader md, CustomAttributeHandleCollection attrs, string attrName)
{
    foreach (var h in attrs)
    {
        var a = md.GetCustomAttribute(h);
        if (AttributeName(md, a) != attrName) continue;
        var blob = md.GetBlobReader(a.Value);
        blob.ReadUInt16(); // пролог 0x0001
        // byte: следующий байт; byte[]: int32 длина, затем байты
        var rest = blob.RemainingBytes;
        if (rest == 1 + 2) return blob.ReadByte();
        if (rest >= 4 + 2) { int len = blob.ReadInt32(); return len > 0 ? blob.ReadByte() : null; }
    }
    return null;
}

static string? InformationalVersion(MetadataReader md)
{
    foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
    {
        var a = md.GetCustomAttribute(h);
        if (AttributeName(md, a) != "AssemblyInformationalVersionAttribute") continue;
        var blob = md.GetBlobReader(a.Value);
        blob.ReadUInt16();
        return blob.ReadSerializedString();
    }
    return null;
}

sealed class NameProvider : ISignatureTypeProvider<string, object?>
{
    public readonly HashSet<string> ValueTypes = new();
    string Mark(string name, byte k) { if (k == 0x11) ValueTypes.Add(name); return name; }
    public string GetPrimitiveType(PrimitiveTypeCode t) => "System." + t switch
    {
        PrimitiveTypeCode.Boolean => "Boolean", PrimitiveTypeCode.Int32 => "Int32", PrimitiveTypeCode.Int64 => "Int64",
        PrimitiveTypeCode.String => "String", PrimitiveTypeCode.Object => "Object", PrimitiveTypeCode.Double => "Double",
        PrimitiveTypeCode.Single => "Single", PrimitiveTypeCode.Byte => "Byte", PrimitiveTypeCode.Char => "Char",
        PrimitiveTypeCode.Int16 => "Int16", PrimitiveTypeCode.UInt32 => "UInt32", PrimitiveTypeCode.UInt64 => "UInt64",
        PrimitiveTypeCode.IntPtr => "IntPtr", _ => t.ToString()
    };
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k)
    {
        var td = r.GetTypeDefinition(h);
        var name = r.GetString(td.Name);
        var decl = td.GetDeclaringType();
        if (!decl.IsNil) return Mark(GetTypeFromDefinition(r, decl, 0) + "+" + name, k);
        var ns = r.GetString(td.Namespace);
        return Mark(ns.Length == 0 ? name : ns + "." + name, k);
    }
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k)
    {
        var tr = r.GetTypeReference(h);
        var name = r.GetString(tr.Name);
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
            return Mark(GetTypeFromReference(r, (TypeReferenceHandle)tr.ResolutionScope, 0) + "+" + name, k);
        var ns = r.GetString(tr.Namespace);
        return Mark(ns.Length == 0 ? name : ns + "." + name, k);
    }
    public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) =>
        r.GetTypeSpecification(h).DecodeSignature(this, c);
    public string GetSZArrayType(string e) => e + "[]";
    public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
    public string GetByReferenceType(string e) => e + "&";
    public string GetPointerType(string e) => e + "*";
    public string GetPinnedType(string e) => e;
    public string GetModifiedType(string m, string u, bool req) => u;
    public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
    public string GetGenericTypeParameter(object? c, int i) => "!" + i;
    public string GetGenericMethodParameter(object? c, int i) => "!!" + i;
    public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
}
