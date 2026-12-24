#:property PublishAot=false
#:package Microsoft.CodeAnalysis.CSharp@4.12.0
// Замер люфта типов по релизам: скачивает сборки продукта с NuGet для каждой стабильной версии,
// привязывает версию к коммиту по тегу git и пишет CSV: по строке на тип в каждой версии.
//
// Метрики типа:
//   shape_bits   — log2 мощности конечной части: bool = 2, enum из k значений = k, Nullable<T> = |T| + 1;
//   optional     — число ссылочных полей, объявленных как допускающие null;
//   slack_bits   — люфт v1: для групп связанных конечных полей (записываются в одних и тех же местах)
//                  log2(мощность группы) − log2(число наблюдаемых наборов значений при записи);
//                  места записи — из исходников на коммите тега (синтаксис Roslyn, без компиляции):
//                  присваивания одному получателю в одном методе (x.A = …; x.B = …), включая инициализаторы
//                  объектов (new T { A = …, B = … }); тип получателя — по имени в new, по объемлющему типу для this,
//                  иначе по единственному типу, у которого есть все присвоенные члены; тесты и примеры исключены;
//                  без исходников — запасной вариант по IL опубликованных сборок (stfld и вызовы сеттеров);
//                  неконстантное значение поля в наборе считается как все его значения (оценка сверху);
//   size: fields, methods, il_bytes — поправки на размер.
//
// Запуск: dotnet run measure.cs <efcore|jellyfin> [версии через запятую | all | minor (только x.y.0)] [out.csv] [клон репозитория продукта]
// Колонки commit_date и files (файлы объявления типа на коммите релиза) заполняются, если передан клон.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var products = new Dictionary<string, (string[] Packages, string Repo, Version Min)>
{
    ["efcore"] = (["Microsoft.EntityFrameworkCore"], "https://github.com/dotnet/efcore", new Version(3, 0, 0)),
    ["jellyfin"] = (["Jellyfin.Data", "Jellyfin.Model=MediaBrowser.Model", "Jellyfin.Common=MediaBrowser.Common", "Jellyfin.Controller=MediaBrowser.Controller"], "https://github.com/jellyfin/jellyfin", new Version(10, 7, 0)),
};

string productName = args.Length > 0 ? args[0] : "jellyfin";
var product = products[productName];
string versionArg = args.Length > 1 ? args[1] : "all";
string outPath = args.Length > 2 ? args[2] : $"measure-{productName}.csv";
string? sourceRoot = args.Length > 3 ? args[3] : null;

var handler = new HttpClientHandler();
var proxyUrl = Environment.GetEnvironmentVariable("PROXY_URL");
if (proxyUrl is { Length: > 0 }) handler.Proxy = new WebProxy(proxyUrl) { UseDefaultCredentials = true };
using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };

// Версии
List<string> versions;
if (versionArg is not ("all" or "minor")) versions = versionArg.Split(',').ToList();
else
{
    var index = JsonDocument.Parse(await http.GetStringAsync($"https://api.nuget.org/v3-flatcontainer/{product.Packages[0].Split('=')[0].ToLowerInvariant()}/index.json"));
    versions = index.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.GetString()!)
        .Where(v => !v.Contains('-') && Version.TryParse(v, out var pv) && pv >= product.Min && (versionArg == "all" || pv.Build == 0)).ToList();
}
Console.WriteLine($"{productName}: версий {versions.Count}");

// Теги: версия -> коммит
var tags = LsRemoteTags(product.Repo, proxyUrl);
Console.WriteLine($"тегов в {product.Repo}: {tags.Count}");

using var csv = new StreamWriter(outPath, false, new UTF8Encoding(false));
csv.WriteLine("product,version,tag,commit,commit_date,assembly,type,namespace,files,fields,methods,il_bytes,finite_fields,shape_bits,optional,groups,slack_bits");

foreach (var version in versions)
{
    string? tag = new[] { "v" + version, version, "rel/" + version }.FirstOrDefault(tags.ContainsKey);
    string commit = tag is null ? "" : tags[tag];
    var assemblies = new List<Asm>();
    foreach (var package in product.Packages)
    {
        var asm = await LoadAssembly(http, package, version);
        if (asm is not null) assemblies.Add(asm);
    }
    if (assemblies.Count == 0) { Console.WriteLine($"  {version}: нет сборок"); continue; }
    bool haveSource = false;
    if (sourceRoot is not null && commit.Length > 0)
        haveSource = Git(sourceRoot, "checkout", "-q", "-f", commit) == 0;
    var rows = Analyze(assemblies, haveSource ? sourceRoot : null);
    var declared = haveSource ? SourceSites.Declarations(sourceRoot!) : new Dictionary<string, SortedSet<string>>();
    string commitDate = haveSource ? GitOut(sourceRoot!, "log", "-1", "--format=%cI", commit).Trim() : "";
    foreach (var r in rows)
        csv.WriteLine(string.Join(",", productName, version, tag ?? "", commit, commitDate, r.Assembly, Q(r.Type), Q(r.Namespace),
            Q(declared.TryGetValue(r.Type, out var fs) ? string.Join(";", fs) : ""),
            r.Fields, r.Methods, r.IlBytes, r.FiniteFields, F(r.ShapeBits), r.Optional, r.Groups, F(r.SlackBits)));
    Console.WriteLine($"  {version} src={(haveSource ? "да" : "нет")} tag={tag ?? "-"} commit={(commit.Length > 7 ? commit[..7] : "-")} типов={rows.Count} " +
        $"с люфтом={rows.Count(r => r.SlackBits > 0)} топ: {string.Join("; ", rows.OrderByDescending(r => r.SlackBits).Take(3).Select(r => $"{r.Type.Split('.').Last()} {r.SlackBits:F1}"))}");
}
Console.WriteLine($"готово: {outPath}");

static int Git(string dir, params string[] args)
{
    var psi = new ProcessStartInfo("git") { UseShellExecute = false };
    psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(dir);
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    p.WaitForExit();
    return p.ExitCode;
}

static string GitOut(string dir, params string[] args)
{
    var psi = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true };
    psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(dir);
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return output;
}

static string F(double x) => x.ToString("F3", CultureInfo.InvariantCulture);
static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

static Dictionary<string, string> LsRemoteTags(string repo, string? proxy)
{
    var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false };
    if (proxy is { Length: > 0 }) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("http.proxy=" + proxy); }
    foreach (var a in new[] { "ls-remote", "--tags", repo }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var result = new Dictionary<string, string>();
    string? line;
    while ((line = p.StandardOutput.ReadLine()) is not null)
    {
        var parts = line.Split('\t');
        if (parts.Length != 2 || !parts[1].StartsWith("refs/tags/")) continue;
        var name = parts[1]["refs/tags/".Length..];
        if (name.EndsWith("^{}")) result[name[..^3]] = parts[0];   // разыменованный аннотированный тег
        else result.TryAdd(name, parts[0]);
    }
    p.WaitForExit();
    return result;
}

// package — «Пакет» или «Пакет=ИмяСборки», если сборка называется иначе, чем пакет
static async Task<Asm?> LoadAssembly(HttpClient http, string spec, string version)
{
    var package = spec.Split('=')[0];
    var dllName = spec.Contains('=') ? spec.Split('=')[1] : package;
    var id = package.ToLowerInvariant();
    byte[] nupkg;
    try { nupkg = await http.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{id}/{version}/{id}.{version}.nupkg"); }
    catch (HttpRequestException) { return null; }
    using var zip = new ZipArchive(new MemoryStream(nupkg));
    var entry = zip.Entries
        .Where(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) && e.Name.Equals(dllName + ".dll", StringComparison.OrdinalIgnoreCase))
        .OrderBy(e => e.FullName.Contains("netstandard") ? 0 : 1).ThenBy(e => e.FullName).LastOrDefault();
    if (entry is null) return null;
    var ms = new MemoryStream();
    using (var s = entry.Open()) s.CopyTo(ms);
    var pe = new PEReader(ImmutableArray.Create(ms.ToArray()));
    return new Asm(dllName, pe, pe.GetMetadataReader());
}

static List<Row> Analyze(List<Asm> assemblies, string? sourceRoot)
{
    // 1. Конечные поля всех типов всех сборок
    var enums = new Dictionary<string, int>();
    foreach (var a in assemblies) foreach (var (n, k) in Meta.LocalEnums(a.Md)) enums[n] = k;

    var types = new List<TypeInfo>();
    var fieldsByKey = new Dictionary<string, FieldInfo>();          // "Тип::поле" -> поле
    var backingBySetter = new Dictionary<string, FieldInfo>();      // "Тип::set_X" -> поле
    foreach (var a in assemblies)
    {
        var provider = new NameProvider();
        foreach (var th in a.Md.TypeDefinitions)
        {
            var td = a.Md.GetTypeDefinition(th);
            var name = Meta.FullName(a.Md, th);
            if (name.Contains('<') || enums.ContainsKey(name) || Meta.HasAttribute(a.Md, td.GetCustomAttributes(), "CompilerGeneratedAttribute")) continue;
            if ((td.Attributes & TypeAttributes.Interface) != 0) continue;
            var ti = new TypeInfo(a, th, name, a.Md.GetString(td.Namespace));
            byte context = Meta.FirstByte(a.Md, td.GetCustomAttributes(), "NullableContextAttribute") ?? 1;
            foreach (var fh in td.GetFields())
            {
                var fd = a.Md.GetFieldDefinition(fh);
                if ((fd.Attributes & FieldAttributes.Static) != 0) continue;
                ti.FieldCount++;
                var ftype = fd.DecodeSignature(provider, null);
                var fname = a.Md.GetString(fd.Name);
                ti.Members.Add(SourceSites.MemberName(fname));
                int factor = Meta.Factor(ftype, enums);
                bool isValue = provider.ValueTypes.Contains(ftype) || Meta.IsPrimitiveValue(ftype) || enums.ContainsKey(ftype) || ftype.StartsWith("System.Nullable`1") || ftype.StartsWith("!");
                if (factor > 1)
                {
                    var fi = new FieldInfo(ti, fname, factor);
                    ti.Finite.Add(fi);
                    ti.FiniteByMember[SourceSites.MemberName(fname)] = fi;
                    fieldsByKey[name + "::" + fname] = fi;
                    if (fname.StartsWith('<') && fname.EndsWith(">k__BackingField"))
                        backingBySetter[name + "::set_" + fname[1..fname.IndexOf('>')]] = fi;
                }
                else if (!isValue && (Meta.FirstByte(a.Md, fd.GetCustomAttributes(), "NullableAttribute") ?? context) == 2) ti.Optional++;
            }
            foreach (var ph in td.GetProperties()) ti.Members.Add(a.Md.GetString(a.Md.GetPropertyDefinition(ph).Name));
            foreach (var mh in td.GetMethods())
            {
                ti.MethodCount++;
                var md = a.Md.GetMethodDefinition(mh);
                if (md.RelativeVirtualAddress != 0) ti.IlBytes += a.Pe.GetMethodBody(md.RelativeVirtualAddress).Size;
            }
            types.Add(ti);
        }
    }

    // 2. Места записи: из исходников, если есть; иначе по IL
    var sites = sourceRoot is not null
        ? SourceSites.Collect(sourceRoot, types, enums.Keys.Select(k => k.Split('.', '+').Last()).ToHashSet())
        : new List<Dictionary<FieldInfo, string>>();
    if (sourceRoot is null)
    foreach (var a in assemblies)
        foreach (var mh in a.Md.MethodDefinitions)
        {
            var md = a.Md.GetMethodDefinition(mh);
            if (md.RelativeVirtualAddress == 0) continue;
            var writes = new Dictionary<FieldInfo, string>();
            var il = IL.Decode(a.Pe.GetMethodBody(md.RelativeVirtualAddress).GetILBytes()!);
            for (int i = 0; i < il.Count; i++)
            {
                var ins = il[i];
                FieldInfo? target = null;
                string value = "*";
                if (ins.Op == IL.Stfld)
                {
                    target = ResolveField(a.Md, ins.Token, fieldsByKey);
                    value = i > 0 ? IL.ConstValue(il[i - 1]) ?? "*" : "*";
                }
                else if (ins.Op == IL.Initobj && i > 0 && il[i - 1].Op == IL.Ldflda)
                {
                    target = ResolveField(a.Md, il[i - 1].Token, fieldsByKey);
                    value = "null";
                }
                else if ((ins.Op == IL.Call || ins.Op == IL.Callvirt) && ResolveMethodKey(a.Md, ins.Token) is { } key && backingBySetter.TryGetValue(key, out var bf))
                {
                    target = bf;
                    value = i > 0 ? IL.ConstValue(il[i - 1]) ?? "*" : "*";
                }
                if (target is not null) writes[target] = value;   // последняя запись в методе
            }
            if (writes.Count > 0)
                foreach (var g in writes.GroupBy(w => w.Key.Owner))
                    sites.Add(g.ToDictionary(w => w.Key, w => w.Value));
        }

    // 3. Группы связанных полей и люфт
    var rows = new List<Row>();
    var sitesByType = sites.GroupBy(s => s.Keys.First().Owner).ToDictionary(g => g.Key, g => g.ToList());
    foreach (var t in types)
    {
        double shape = t.Finite.Sum(f => Math.Log2(f.Factor));
        int groups = 0;
        double slack = 0;
        if (t.Finite.Count >= 2 && sitesByType.TryGetValue(t, out var ts))
        {
            var siteSets = t.Finite.ToDictionary(f => f, f => ts.Select((s, i) => (s, i)).Where(x => x.s.ContainsKey(f)).Select(x => x.i).ToHashSet());
            var parent = t.Finite.ToDictionary(f => f, f => f);
            FieldInfo Find(FieldInfo f) => parent[f] == f ? f : parent[f] = Find(parent[f]);
            for (int i = 0; i < t.Finite.Count; i++)
                for (int j = i + 1; j < t.Finite.Count; j++)
                {
                    var a = siteSets[t.Finite[i]]; var b = siteSets[t.Finite[j]];
                    int common = a.Intersect(b).Count();
                    int union = a.Union(b).Count();
                    if (common >= 2 && union > 0 && common >= 0.8 * union) parent[Find(t.Finite[i])] = Find(t.Finite[j]);
                }
            foreach (var group in t.Finite.GroupBy(Find).Where(g => g.Count() >= 2))
            {
                var fields = group.ToList();
                double groupBits = fields.Sum(f => Math.Log2(f.Factor));
                var tuples = new HashSet<string>();
                double observed = 0;
                foreach (var s in ts.Where(s => fields.Any(s.ContainsKey)))
                {
                    var tuple = string.Join("|", fields.Select(f => s.TryGetValue(f, out var v) ? v : "-"));
                    if (!tuples.Add(tuple)) continue;
                    // «-» (не записано в этом месте) и «*» (неконстанта) — любое значение поля
                    observed += fields.Aggregate(1.0, (acc, f) => acc * (s.TryGetValue(f, out var v) && v != "*" ? 1 : f.Factor));
                }
                double total = Math.Pow(2, groupBits);
                observed = Math.Min(Math.Max(observed, 1), total);
                groups++;
                slack += groupBits - Math.Log2(observed);
            }
        }
        rows.Add(new Row(t.Asm.Package, t.Name, t.Namespace, t.FieldCount, t.MethodCount, t.IlBytes, t.Finite.Count, shape, t.Optional, groups, slack));
    }
    return rows;
}

static FieldInfo? ResolveField(MetadataReader md, int token, Dictionary<string, FieldInfo> fields)
{
    var h = MetadataTokens.EntityHandle(token);
    if (h.Kind == HandleKind.FieldDefinition)
    {
        var fd = md.GetFieldDefinition((FieldDefinitionHandle)h);
        return fields.GetValueOrDefault(Meta.FullName(md, fd.GetDeclaringType()) + "::" + md.GetString(fd.Name));
    }
    if (h.Kind == HandleKind.MemberReference)
    {
        var mr = md.GetMemberReference((MemberReferenceHandle)h);
        var owner = Meta.ParentName(md, mr.Parent);
        return owner is null ? null : fields.GetValueOrDefault(owner + "::" + md.GetString(mr.Name));
    }
    return null;
}

static string? ResolveMethodKey(MetadataReader md, int token)
{
    var h = MetadataTokens.EntityHandle(token);
    if (h.Kind == HandleKind.MethodDefinition)
    {
        var m = md.GetMethodDefinition((MethodDefinitionHandle)h);
        var name = md.GetString(m.Name);
        return name.StartsWith("set_") ? Meta.FullName(md, m.GetDeclaringType()) + "::" + name : null;
    }
    if (h.Kind == HandleKind.MemberReference)
    {
        var mr = md.GetMemberReference((MemberReferenceHandle)h);
        var name = md.GetString(mr.Name);
        if (!name.StartsWith("set_")) return null;
        var owner = Meta.ParentName(md, mr.Parent);
        return owner is null ? null : owner + "::" + name;
    }
    return null;
}

record Asm(string Package, PEReader Pe, MetadataReader Md);
record Row(string Assembly, string Type, string Namespace, int Fields, int Methods, int IlBytes, int FiniteFields, double ShapeBits, int Optional, int Groups, double SlackBits);

sealed class TypeInfo(Asm asm, TypeDefinitionHandle handle, string name, string ns)
{
    public Asm Asm = asm; public TypeDefinitionHandle Handle = handle; public string Name = name; public string Namespace = ns;
    public List<FieldInfo> Finite = new();
    public Dictionary<string, FieldInfo> FiniteByMember = new();
    public HashSet<string> Members = new();
    public string ShortName => Name.Split('.', '+').Last().Split('`')[0];
    public int FieldCount, MethodCount, IlBytes, Optional;
}
sealed class FieldInfo(TypeInfo owner, string name, int factor)
{
    public TypeInfo Owner = owner; public string Name = name; public int Factor = factor;
}

static class SourceSites
{
    // <X>k__BackingField -> X; обычное поле — как есть
    public static string MemberName(string field) =>
        field.StartsWith('<') && field.EndsWith(">k__BackingField") ? field[1..field.IndexOf('>')] : field;

    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { "test", "tests", "benchmark", "benchmarks", "samples", "sample", "eng", "bin", "obj", ".git", "artifacts" };

    public static List<Dictionary<FieldInfo, string>> Collect(string root, List<TypeInfo> types, HashSet<string> enumShortNames)
    {
        var byShort = types.GroupBy(t => t.ShortName).ToDictionary(g => g.Key, g => g.ToList());
        var byMember = new Dictionary<string, List<TypeInfo>>();
        foreach (var t in types) foreach (var m in t.Members) { if (!byMember.TryGetValue(m, out var l)) byMember[m] = l = new(); l.Add(t); }

        var sites = new List<Dictionary<FieldInfo, string>>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (IsTestPath(Path.GetRelativePath(root, file).Replace('\\', '/'))) continue;
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            var groups = new Dictionary<(SyntaxNode Owner, string Receiver), (string? Hint, Dictionary<string, string> Writes)>();
            foreach (var asg in tree.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (!asg.IsKind(SyntaxKind.SimpleAssignmentExpression)) continue;
                SyntaxNode? owner = asg.Ancestors().FirstOrDefault(n => n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
                    or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);
                string? receiver = null, hint = null, member = null;
                if (asg.Parent is InitializerExpressionSyntax init && init.IsKind(SyntaxKind.ObjectInitializerExpression) && asg.Left is IdentifierNameSyntax iname)
                {
                    receiver = "new@" + init.SpanStart;
                    member = iname.Identifier.Text;
                    if (init.Parent is ObjectCreationExpressionSyntax oc) hint = ShortTypeName(oc.Type);
                    owner ??= init.Parent;
                }
                else if (asg.Left is IdentifierNameSyntax id) { receiver = "this"; member = id.Identifier.Text; hint = Enclosing(asg); }
                else if (asg.Left is MemberAccessExpressionSyntax ma)
                {
                    member = ma.Name.Identifier.Text;
                    if (ma.Expression is ThisExpressionSyntax) { receiver = "this"; hint = Enclosing(asg); }
                    else receiver = ma.Expression.ToString();
                }
                if (owner is null || receiver is null || member is null) continue;
                var key = (owner, receiver);
                if (!groups.TryGetValue(key, out var g)) groups[key] = g = (hint, new Dictionary<string, string>());
                g.Writes[member] = Classify(asg.Right, enumShortNames);
            }
            foreach (var entry in groups.Values)
            {
                var type = Resolve(entry.Hint, entry.Writes.Keys, byShort, byMember);
                if (type is null) continue;
                var site = new Dictionary<FieldInfo, string>();
                foreach (var (m, v) in entry.Writes)
                    if (type.FiniteByMember.TryGetValue(m, out var f)) site[f] = v;
                if (site.Count > 0) sites.Add(site);
            }
        }
        return sites;
    }

    // Полное имя типа в нотации метаданных (Ns.Outer`1+Inner) -> относительные пути файлов объявления (partial — несколько)
    public static Dictionary<string, SortedSet<string>> Declarations(string root)
    {
        var result = new Dictionary<string, SortedSet<string>>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (IsTestPath(rel)) continue;
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            foreach (var t in tree.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                var name = MetadataName(t);
                if (!result.TryGetValue(name, out var set)) result[name] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add(rel);
            }
        }
        return result;
    }

    static string MetadataName(BaseTypeDeclarationSyntax t)
    {
        static string Simple(BaseTypeDeclarationSyntax d) =>
            d.Identifier.Text + (d is TypeDeclarationSyntax td && td.TypeParameterList is { } tp ? "`" + tp.Parameters.Count : "");
        var nested = t.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(Simple);
        var ns = string.Join(".", t.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
        var typeName = string.Join("+", nested);
        return ns.Length == 0 ? typeName : ns + "." + typeName;
    }

    public static bool IsTestPath(string rel) =>
        rel.Split('/', '\\').Any(seg => Excluded.Contains(seg) || seg.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
                                       || seg.EndsWith(".FunctionalTests", StringComparison.OrdinalIgnoreCase));

    static TypeInfo? Resolve(string? hint, IEnumerable<string> members, Dictionary<string, List<TypeInfo>> byShort, Dictionary<string, List<TypeInfo>> byMember)
    {
        var ms = members.ToList();
        IEnumerable<TypeInfo>? candidates = null;
        if (hint is not null)
        {
            if (!byShort.TryGetValue(hint, out var named)) return null;
            candidates = named;
        }
        else
            foreach (var m in ms)
            {
                if (!byMember.TryGetValue(m, out var withMember)) return null;
                candidates = candidates is null ? withMember : candidates.Intersect(withMember);
            }
        if (candidates is null) return null;
        var list = candidates.Where(t => ms.All(t.Members.Contains) && ms.Any(t.FiniteByMember.ContainsKey)).Distinct().ToList();
        return list.Count == 1 ? list[0] : null;   // неоднозначность — пропускаем
    }

    static string? Enclosing(SyntaxNode n) => n.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text;

    static string ShortTypeName(TypeSyntax t) => t switch
    {
        QualifiedNameSyntax q => ShortTypeName(q.Right),
        GenericNameSyntax g => g.Identifier.Text,
        IdentifierNameSyntax i => i.Identifier.Text,
        AliasQualifiedNameSyntax a => ShortTypeName(a.Name),
        _ => t.ToString()
    };

    // Константа: true/false/null/число/default/член известного enum; иначе «*»
    static string Classify(ExpressionSyntax e, HashSet<string> enumShortNames)
    {
        if (e is ParenthesizedExpressionSyntax p) e = p.Expression;
        switch (e)
        {
            case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.TrueLiteralExpression): return "true";
            case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.FalseLiteralExpression): return "false";
            case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NullLiteralExpression): return "null";
            case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.DefaultLiteralExpression): return "default";
            case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NumericLiteralExpression): return lit.Token.ValueText;
            case DefaultExpressionSyntax: return "default";
            case MemberAccessExpressionSyntax ma:
                var left = ma.Expression switch
                {
                    IdentifierNameSyntax i => i.Identifier.Text,
                    MemberAccessExpressionSyntax m2 => m2.Name.Identifier.Text,
                    _ => null
                };
                return left is not null && enumShortNames.Contains(left) ? left + "." + ma.Name.Identifier.Text : "*";
            default: return "*";
        }
    }
}

static class IL
{
    public const int Stfld = 0x7D, Ldflda = 0x7C, Call = 0x28, Callvirt = 0x6F, Initobj = 0xFE15, Ldnull = 0x14;
    static readonly Dictionary<int, OperandType> Ops = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Size == 1 ? o.Value & 0xFF : 0xFE00 | (o.Value & 0xFF), o => o.OperandType);

    public readonly record struct Ins(int Op, int Token, long Const);

    public static List<Ins> Decode(byte[] il)
    {
        var list = new List<Ins>();
        int pos = 0;
        while (pos < il.Length)
        {
            int op = il[pos++];
            if (op == 0xFE && pos < il.Length) op = 0xFE00 | il[pos++];
            if (!Ops.TryGetValue(op, out var kind)) break;
            int token = 0; long c = 0;
            switch (kind)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineVar: pos += 1; break;
                case OperandType.ShortInlineI: c = (sbyte)il[pos]; pos += 1; break;
                case OperandType.InlineVar: pos += 2; break;
                case OperandType.InlineI: c = BitConverter.ToInt32(il, pos); pos += 4; break;
                case OperandType.InlineField: case OperandType.InlineMethod: case OperandType.InlineTok: case OperandType.InlineType: case OperandType.InlineSig: case OperandType.InlineString:
                    token = BitConverter.ToInt32(il, pos); pos += 4; break;
                case OperandType.InlineBrTarget: case OperandType.ShortInlineR: pos += 4; break;
                case OperandType.InlineI8: case OperandType.InlineR: pos += 8; break;
                case OperandType.InlineSwitch: int n = BitConverter.ToInt32(il, pos); pos += 4 + 4 * n; break;
                default: pos += 4; break;
            }
            if (op >= 0x15 && op <= 0x1E) c = op - 0x16;   // ldc.i4.m1 .. ldc.i4.8
            list.Add(new Ins(op, token, c));
        }
        return list;
    }

    public static string? ConstValue(Ins i) => i.Op switch
    {
        Ldnull => "null",
        >= 0x15 and <= 0x20 => i.Const.ToString(CultureInfo.InvariantCulture),   // ldc.i4.*, ldc.i4.s, ldc.i4
        _ => null
    };
}

static class Meta
{
    public static int Factor(string t, Dictionary<string, int> enums)
    {
        if (t == "System.Boolean") return 2;
        if (enums.TryGetValue(t, out var k)) return Math.Max(k, 1);
        if (t.StartsWith("System.Nullable`1<") && t.EndsWith(">"))
            return Factor(t[18..^1], enums) is var inner and > 1 ? inner + 1 : 2;
        return 1;
    }

    public static bool IsPrimitiveValue(string t) => t is "System.Boolean" or "System.Int32" or "System.Int64" or "System.Double"
        or "System.Single" or "System.Byte" or "System.Char" or "System.Int16" or "System.UInt32" or "System.UInt64" or "System.Decimal" or "System.IntPtr";

    public static Dictionary<string, int> LocalEnums(MetadataReader md)
    {
        var result = new Dictionary<string, int>();
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            if (td.BaseType.IsNil || td.BaseType.Kind != HandleKind.TypeReference) continue;
            var br = md.GetTypeReference((TypeReferenceHandle)td.BaseType);
            if (md.GetString(br.Namespace) != "System" || md.GetString(br.Name) != "Enum") continue;
            result[FullName(md, th)] = td.GetFields().Count(f => (md.GetFieldDefinition(f).Attributes & FieldAttributes.Literal) != 0);
        }
        return result;
    }

    public static string FullName(MetadataReader md, TypeDefinitionHandle h)
    {
        var td = md.GetTypeDefinition(h);
        var name = md.GetString(td.Name);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil) return FullName(md, declaring) + "+" + name;
        var ns = md.GetString(td.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    public static string RefName(MetadataReader md, TypeReferenceHandle h)
    {
        var tr = md.GetTypeReference(h);
        var name = md.GetString(tr.Name);
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference) return RefName(md, (TypeReferenceHandle)tr.ResolutionScope) + "+" + name;
        var ns = md.GetString(tr.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    // Родитель MemberReference: тип из этой или другой сборки; обобщённые инстанциации (TypeSpec) пропускаем
    public static string? ParentName(MetadataReader md, EntityHandle parent) => parent.Kind switch
    {
        HandleKind.TypeDefinition => FullName(md, (TypeDefinitionHandle)parent),
        HandleKind.TypeReference => RefName(md, (TypeReferenceHandle)parent),
        _ => null
    };

    public static string AttributeName(MetadataReader md, CustomAttribute a)
    {
        if (a.Constructor.Kind == HandleKind.MemberReference)
        {
            var mr = md.GetMemberReference((MemberReferenceHandle)a.Constructor);
            return ParentName(md, mr.Parent)?.Split('.').Last() ?? "";
        }
        if (a.Constructor.Kind == HandleKind.MethodDefinition)
        {
            var m = md.GetMethodDefinition((MethodDefinitionHandle)a.Constructor);
            return md.GetString(md.GetTypeDefinition(m.GetDeclaringType()).Name);
        }
        return "";
    }

    public static bool HasAttribute(MetadataReader md, CustomAttributeHandleCollection attrs, string name) =>
        attrs.Any(h => AttributeName(md, md.GetCustomAttribute(h)) == name);

    // NullableAttribute(byte) / NullableAttribute(byte[]) / NullableContextAttribute(byte): первый байт; 2 = может быть null
    public static byte? FirstByte(MetadataReader md, CustomAttributeHandleCollection attrs, string attrName)
    {
        foreach (var h in attrs)
        {
            var a = md.GetCustomAttribute(h);
            if (AttributeName(md, a) != attrName) continue;
            var blob = md.GetBlobReader(a.Value);
            blob.ReadUInt16();
            var rest = blob.RemainingBytes;
            if (rest == 1 + 2) return blob.ReadByte();
            if (rest >= 4 + 2) { int len = blob.ReadInt32(); return len > 0 ? blob.ReadByte() : null; }
        }
        return null;
    }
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
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => Mark(Meta.FullName(r, h), k);
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => Mark(Meta.RefName(r, h), k);
    public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) => r.GetTypeSpecification(h).DecodeSignature(this, c);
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
