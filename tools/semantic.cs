#:property PublishAot=false
#:package Microsoft.CodeAnalysis.CSharp@4.12.0
// Люфт v2 (разведочный): достижимые состояния флагов по семантической модели Roslyn, без сборки проекта.
//
// Компиляция собирается вручную: все .cs продукта на коммите релиза (без тестов) + эталонные сборки платформы
// (Microsoft.NETCore.App.Ref, Microsoft.AspNetCore.App.Ref или NETStandard.Library) + зависимости опубликованных
// пакетов продукта из .nuspec (транзитивно, с NuGet). Ошибки компиляции допустимы; качество — доля разрешённых
// левых частей присваиваний (resolve_rate).
//
// Модель состояния типа: слоты — экземплярные поля и автосвойства конечного типа (bool, enum, Nullable<конечного или любого>).
// Абстрактные значения: bool {false,true}; enum — его константы; Nullable<T> — {null} ∪ домен T (для неконечного T — {null, hasvalue}).
// Переход — все присваивания слотам одного получателя в одном методе (считаются одновременными; охранные условия
// игнорируются — оценка сверху). Значение: константа (GetConstantValue), «не null» для выражения неnullable-типа,
// присвоенного Nullable, иначе — любое значение домена. Публичный сеттер автосвойства публичного типа — переход «любое значение».
// Также учитываются ??= и составные присваивания, передача по ref/out; типы, заполняемые извне (десериализация,
// конфигурация, материализация EF, атрибуты сериализации), считаются «любое значение достижимо» (факт external).
// Достижимое множество — неподвижная точка из состояния по умолчанию. Люфт v2 = log2(Π доменов) − log2(|достижимых|).
// Типы с доменом больше 2^20, переходом больше 2^16 вариантов или перебором больше 5 млн шагов не измеряются (capped = 1, значения NaN).
//
// Запуск: dotnet run semantic.cs <efcore|jellyfin> <версии|minor> <out.csv> <клон репозитория продукта> [каталог фактов для Datalog]
// С каталогом фактов для каждой версии пишутся <каталог>/<версия>/slot.csv, tw.csv, valname.csv (правила — rules/slack.dl).
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var products = new Dictionary<string, (string[] Packages, string Repo, Version Min)>
{
    ["efcore"] = (["Microsoft.EntityFrameworkCore"], "https://github.com/dotnet/efcore", new Version(3, 0, 0)),
    ["jellyfin"] = (["Jellyfin.Data", "Jellyfin.Model=MediaBrowser.Model", "Jellyfin.Common=MediaBrowser.Common", "Jellyfin.Controller=MediaBrowser.Controller"],
        "https://github.com/jellyfin/jellyfin", new Version(10, 7, 0)),
};
string productName = args[0];
var product = products[productName];
string versionArg = args[1], outPath = args[2], src = args[3];
string? factsDir = args.Length > 4 ? args[4] : null;

var handler = new HttpClientHandler();
if (Environment.GetEnvironmentVariable("PROXY_URL") is { Length: > 0 } proxyUrl) handler.Proxy = new WebProxy(proxyUrl) { UseDefaultCredentials = true };
var nuget = new NuGet(new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) });

List<string> versions;
if (versionArg is not ("all" or "minor")) versions = versionArg.Split(',').ToList();
else versions = (await nuget.Versions(product.Packages[0].Split('=')[0]))
    .Where(v => !v.Contains('-') && Version.TryParse(v, out var pv) && pv >= product.Min && (versionArg == "all" || pv.Build == 0)).ToList();

var tags = Git.Tags(product.Repo);
using var csv = new StreamWriter(outPath, false, new UTF8Encoding(false));
csv.WriteLine("product,version,type,slots,domain_bits,reachable,slack2_bits,transitions,resolve_rate,capped");

foreach (var version in versions)
{
    var tag = new[] { "v" + version, version, "rel/" + version }.FirstOrDefault(tags.ContainsKey);
    if (tag is null || Git.Run(src, "checkout", "-q", "-f", tags[tag]) != 0) { Console.WriteLine($"{version}: нет тега или checkout не удался"); continue; }

    var phase = Stopwatch.StartNew();
    // Ссылки: платформа + зависимости пакетов продукта
    var refs = new List<MetadataReference>();
    string? tfm = null;
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var queue = new Queue<(string Id, string Version, int Depth)>();
    foreach (var spec in product.Packages)
    {
        var pkg = await nuget.Package(spec.Split('=')[0], version);
        if (pkg is null) continue;
        tfm ??= pkg.Tfm;
        foreach (var d in pkg.Dependencies) queue.Enqueue((d.Id, d.Version, 1));
        seen.Add(spec.Split('=')[0]);
    }
    if (tfm is null) { Console.WriteLine($"{version}: пакеты не найдены"); continue; }
    foreach (var spec in product.Packages) seen.Add(spec.Split('=')[0]);
    while (queue.Count > 0 && seen.Count < 150)
    {
        var (id, v, depth) = queue.Dequeue();
        if (!seen.Add(id) || id.StartsWith("System.", StringComparison.OrdinalIgnoreCase) && depth > 1 || id.StartsWith("Microsoft.NETCore", StringComparison.OrdinalIgnoreCase)) continue;
        var pkg = await nuget.Package(id, v, tfm);
        if (pkg is null) continue;
        refs.AddRange(pkg.Dlls.Select(d => MetadataReference.CreateFromImage(d)));
        if (depth < 4) foreach (var d in pkg.Dependencies) queue.Enqueue((d.Id, d.Version, depth + 1));
    }
    refs.AddRange(await nuget.Platform(tfm));
    Console.WriteLine($"{version}: ссылки {phase.Elapsed.TotalSeconds:F0} с, пакетов {seen.Count}");
    var symbols = Tfm.Symbols(tfm);

    // Исходники
    var parse = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: symbols);
    var trees = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
        .Where(f => !Paths.IsExcluded(Path.GetRelativePath(src, f).Replace('\\', '/')))
        .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, f)).ToList();
    var compilation = CSharpCompilation.Create("product", trees, refs,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));

    Console.WriteLine($"{version}: tfm={tfm}, файлов {trees.Count}, ссылок {refs.Count}; анализ…");
    var sw = Stopwatch.StartNew();
    var analysis = new StateAnalysis(compilation);
    analysis.Run();
    Console.WriteLine($"{version}: анализ {sw.Elapsed.TotalSeconds:F0} с");
    var all = analysis.Results().ToList();
    if (factsDir is not null) analysis.ExportFacts(Path.Combine(factsDir, version));
    Console.WriteLine($"{version}: неподвижные точки {sw.Elapsed.TotalSeconds:F0} с от начала анализа");
    foreach (var t in all)
        csv.WriteLine(string.Join(",", productName, version, Q(t.Type), t.Slots, F(t.DomainBits), F(t.Reachable), F(t.Slack), t.Transitions, F(analysis.ResolveRate), t.Capped ? 1 : 0));
    var res = all.Where(r => !r.Capped).ToList();
    Console.WriteLine($"{version}: разрешено {analysis.ResolveRate:P1}, типов со слотами {all.Count} (не измерено из-за размера {all.Count(r => r.Capped)}) " +
        $"с люфтом v2={res.Count(r => r.Slack > 0.01)} топ: {string.Join("; ", res.OrderByDescending(r => r.Slack).Take(4).Select(r => $"{r.Type.Split('.').Last()} {r.Slack:F1}"))}");
    csv.Flush();
}

static string F(double x) => x.ToString("G6", CultureInfo.InvariantCulture);
static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

sealed class StateAnalysis(CSharpCompilation compilation)
{
    // Слот — поле или автосвойство конечного типа
    sealed record Slot(INamedTypeSymbol Owner, ISymbol Member, string[] Domain, ITypeSymbol Type);
    readonly Dictionary<ISymbol, Slot> slots = new(SymbolEqualityComparer.Default);
    readonly Dictionary<INamedTypeSymbol, List<Dictionary<Slot, HashSet<int>>>> transitions = new(SymbolEqualityComparer.Default);
    int assignments, resolved;
    public double ResolveRate => assignments == 0 ? 0 : (double)resolved / assignments;

    public record Result(string Type, int Slots, double DomainBits, double Reachable, double Slack, int Transitions, bool Capped);

    public void Run()
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            var root = tree.GetRoot();
            // Слоты и публичные сеттеры
            foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                if (model.GetDeclaredSymbol(decl) is INamedTypeSymbol type && type.TypeKind is TypeKind.Class or TypeKind.Struct)
                    foreach (var m in type.GetMembers())
                    {
                        if (m.IsStatic || m.IsImplicitlyDeclared) continue;
                        ITypeSymbol? mt = m switch
                        {
                            IFieldSymbol f when f.AssociatedSymbol is null && !f.IsConst => f.Type,
                            IPropertySymbol p when IsAuto(p) => p.Type,
                            _ => null
                        };
                        if (mt is null || Domain(mt) is not { } dom || slots.ContainsKey(m)) continue;
                        var slot = new Slot(type, m, dom, mt);
                        slots[m] = slot;
                        if (m is IPropertySymbol { SetMethod: { DeclaredAccessibility: Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal } }
                            && type.DeclaredAccessibility == Accessibility.Public)
                            AddTransition(type, new() { [slot] = Enumerable.Range(0, dom.Length).ToHashSet() });
                    }
        }
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            var groups = new Dictionary<(SyntaxNode Owner, string Receiver), Dictionary<Slot, HashSet<int>>>();
            foreach (var asg in tree.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                assignments++;
                var target = model.GetSymbolInfo(asg.Left).Symbol;
                if (target is null) continue;
                resolved++;
                if (!slots.TryGetValue(target.OriginalDefinition, out var slot)) continue;
                SyntaxNode owner = asg.Ancestors().FirstOrDefault(n => n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
                    or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax) ?? asg.Parent!;
                string receiver = asg.Left switch
                {
                    MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } => "this",
                    MemberAccessExpressionSyntax ma => model.GetSymbolInfo(ma.Expression).Symbol is { } rs ? rs.ToDisplayString() + "#" + rs.Kind : ma.Expression.ToString(),
                    IdentifierNameSyntax when asg.Parent is InitializerExpressionSyntax init => "new@" + init.SpanStart,
                    _ => "this"
                };
                var key = (owner, receiver);
                if (!groups.TryGetValue(key, out var g)) groups[key] = g = new();
                g[slot] = asg.Kind() switch
                {
                    SyntaxKind.SimpleAssignmentExpression => Values(slot, asg.Right, model),
                    SyntaxKind.CoalesceAssignmentExpression when slot.Domain[0] == "null" => Coalesce(Values(slot, asg.Right, model), slot),
                    _ => All(slot)
                };
            }
            // Передача слота по ref/out (в т.ч. Interlocked.*, TryParse(out …)) — любое значение
            foreach (var arg in tree.GetRoot().DescendantNodes().OfType<ArgumentSyntax>())
            {
                if (!arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) && !arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)) continue;
                if (model.GetSymbolInfo(arg.Expression).Symbol is { } rs && slots.TryGetValue(rs.OriginalDefinition, out var rslot))
                    AddTransition(rslot.Owner, new() { [rslot] = All(rslot) });
            }
            // Внешняя запись: десериализация, конфигурация, материализация EF
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (node is InvocationExpressionSyntax inv && model.GetSymbolInfo(inv).Symbol is IMethodSymbol ms && ms.IsGenericMethod
                    && ExternalMethods.Contains(ms.Name))
                    foreach (var ta in ms.TypeArguments) MarkExternal(ta);
                else if (node is PropertyDeclarationSyntax pd && model.GetDeclaredSymbol(pd) is IPropertySymbol ps
                    && ps.Type is INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } dbset)
                    MarkExternal(dbset.TypeArguments[0]);
                else if (node is TypeDeclarationSyntax td && model.GetDeclaredSymbol(td) is INamedTypeSymbol nt && IsSerializable(nt))
                    MarkExternal(nt);
            }
            foreach (var g in groups.Values)
                foreach (var byOwner in g.GroupBy(kv => kv.Key.Owner, SymbolEqualityComparer.Default))
                    AddTransition((INamedTypeSymbol)byOwner.Key!, byOwner.ToDictionary(kv => kv.Key, kv => kv.Value));
        }
    }

    // Факты для Datalog: slot(S, Type, Member, N), tw(Tr, S, V), valname(S, V, Text)
    public void ExportFacts(string dir)
    {
        Directory.CreateDirectory(dir);
        var ids = new Dictionary<Slot, int>();
        using var slotCsv = new StreamWriter(Path.Combine(dir, "slot.csv"), false, new UTF8Encoding(false));
        using var valCsv = new StreamWriter(Path.Combine(dir, "valname.csv"), false, new UTF8Encoding(false));
        using var twCsv = new StreamWriter(Path.Combine(dir, "tw.csv"), false, new UTF8Encoding(false));
        slotCsv.WriteLine("s,type,member,n"); valCsv.WriteLine("s,v,text"); twCsv.WriteLine("tr,s,v");
        using (var extCsv = new StreamWriter(Path.Combine(dir, "external.csv"), false, new UTF8Encoding(false)))
        {
            extCsv.WriteLine("type");
            foreach (var t in External) extCsv.WriteLine(Csv(MetadataName(t)));
        }
        foreach (var slot in slots.Values)
        {
            int id = ids[slot] = ids.Count + 1;
            slotCsv.WriteLine($"{id},{Csv(MetadataName(slot.Owner))},{Csv(slot.Member.Name)},{slot.Domain.Length}");
            for (int v = 0; v < slot.Domain.Length; v++) valCsv.WriteLine($"{id},{v},{Csv("v_" + slot.Domain[v])}");
        }
        int tr = 0;
        foreach (var list in transitions.Values)
            foreach (var t in list)
            {
                tr++;
                foreach (var (slot, vals) in t)
                    foreach (var v in vals) twCsv.WriteLine($"{tr},{ids[slot]},{v}");
            }
    }

    static string Csv(string x) => "\"" + x.Replace("\"", "\"\"") + "\"";

    static HashSet<int> All(Slot slot) => Enumerable.Range(0, slot.Domain.Length).ToHashSet();
    // ??= для Nullable: остаётся прежнее значение или записывается правая часть; если она может быть null — любое
    static HashSet<int> Coalesce(HashSet<int> rhs, Slot slot) => rhs.Contains(0) ? All(slot) : rhs;

    static readonly HashSet<string> ExternalMethods = new()
    {
        "Deserialize", "DeserializeAsync", "DeserializeObject", "ReadFromJsonAsync", "GetFromJsonAsync", "Get", "GetValue", "Bind",
        "Entity", "Set", "FromSqlRaw", "SqlQuery", "Query", "QueryAsync", "QueryFirstOrDefault", "QueryFirstOrDefaultAsync"
    };

    // Типы, чьи поля пишутся извне видимого кода (рефлексией): помечены атрибутами сериализации
    static bool IsSerializable(INamedTypeSymbol t) =>
        t.GetAttributes().Any(a => a.AttributeClass?.Name is "DataContractAttribute" or "SerializableAttribute" or "XmlRootAttribute" or "XmlTypeAttribute")
        || t.GetMembers().Any(m => m.GetAttributes().Any(a => a.AttributeClass?.Name is { } n
            && (n.StartsWith("Json") || n.StartsWith("Xml") || n is "DataMemberAttribute" or "ColumnAttribute" or "KeyAttribute")));

    public readonly HashSet<INamedTypeSymbol> External = new(SymbolEqualityComparer.Default);

    void MarkExternal(ITypeSymbol t)
    {
        if (t is IArrayTypeSymbol arr) { MarkExternal(arr.ElementType); return; }
        if (t is not INamedTypeSymbol nt) return;
        if (nt.IsGenericType && nt.TypeArguments.Length == 1 && nt.Name is "List" or "IList" or "IEnumerable" or "IReadOnlyList" or "ICollection" or "IReadOnlyCollection" or "Task" or "ValueTask")
        { MarkExternal(nt.TypeArguments[0]); return; }
        External.Add(nt.OriginalDefinition);
    }

    void AddTransition(INamedTypeSymbol type, Dictionary<Slot, HashSet<int>> t)
    {
        if (!transitions.TryGetValue(type, out var l)) transitions[type] = l = new();
        l.Add(t);
    }

    public IEnumerable<Result> Results()
    {
        foreach (var type in slots.Values.Select(s => s.Owner).Distinct(SymbolEqualityComparer.Default).Cast<INamedTypeSymbol>())
        {
            var ss = slots.Values.Where(s => SymbolEqualityComparer.Default.Equals(s.Owner, type)).ToList();
            double domainBits = ss.Sum(s => Math.Log2(s.Domain.Length));
            var ts = transitions.GetValueOrDefault(type) ?? new();
            if (External.Contains(type)) ts = ts.Concat(ss.Select(sl => new Dictionary<Slot, HashSet<int>> { [sl] = All(sl) })).ToList();
            // Неподвижная точка из состояния по умолчанию (индекс 0 — значение по умолчанию: false, 0 или первая константа, null)
            const int Cap = 200_000;
            const double MaxDomainBits = 20, MaxTransitionBits = 16;
            bool tooBig = domainBits > MaxDomainBits || ts.Any(t => t.Values.Sum(v => Math.Log2(Math.Max(1, v.Count))) > MaxTransitionBits);
            if (tooBig)
            {
                yield return new Result(MetadataName(type), ss.Count, domainBits, double.NaN, double.NaN, ts.Count, true);
                continue;
            }
            var index = ss.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);
            var start = new int[ss.Count];
            var reached = new HashSet<string> { Key(start) };
            var frontier = new Queue<int[]>(); frontier.Enqueue(start);
            bool capped = false;
            long work = 0;
            const long MaxWork = 5_000_000;
            while (frontier.Count > 0 && !capped)
            {
                var state = frontier.Dequeue();
                foreach (var t in ts)
                {
                    IEnumerable<int[]> next = [(int[])state.Clone()];
                    foreach (var (slot, vals) in t)
                    {
                        int i = index[slot];
                        next = next.SelectMany(st => vals.Select(v => { var c = (int[])st.Clone(); c[i] = v; return c; }));
                    }
                    foreach (var n in next)
                    {
                        if (++work > MaxWork) { capped = true; break; }
                        if (reached.Add(Key(n)))
                        {
                            frontier.Enqueue(n);
                            if (reached.Count > Cap) { capped = true; break; }
                        }
                    }
                    if (capped) break;
                }
            }
            yield return capped
                ? new Result(MetadataName(type), ss.Count, domainBits, double.NaN, double.NaN, ts.Count, true)
                : new Result(MetadataName(type), ss.Count, domainBits, reached.Count, Math.Max(0, domainBits - Math.Log2(reached.Count)), ts.Count, false);
        }
    }

    static string Key(int[] s) => string.Join(",", s);

    static bool IsAuto(IPropertySymbol p) =>
        !p.IsAbstract && p.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>()
            .Any(d => d.AccessorList is { } al && al.Accessors.All(a => a.Body is null && a.ExpressionBody is null));

    static string[]? Domain(ITypeSymbol t)
    {
        if (t.SpecialType == SpecialType.System_Boolean) return ["false", "true"];
        if (t.TypeKind == TypeKind.Enum && t is INamedTypeSymbol e)
        {
            var values = e.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
                .Select(f => Convert.ToInt64(f.ConstantValue, CultureInfo.InvariantCulture)).Distinct().OrderBy(v => v == 0 ? 0 : 1).ThenBy(v => v)
                .Select(v => v.ToString(CultureInfo.InvariantCulture)).ToList();
            if (!values.Contains("0")) values.Insert(0, "0");   // default(enum) = 0 достижим всегда
            return values.Count >= 2 ? values.ToArray() : null;
        }
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n)
        {
            var inner = Domain(n.TypeArguments[0]);
            return inner is null ? ["null", "hasvalue"] : ["null", .. inner];
        }
        return null;
    }

    HashSet<int> Values(Slot slot, ExpressionSyntax rhs, SemanticModel model)
    {
        var all = Enumerable.Range(0, slot.Domain.Length).ToHashSet();
        var cv = model.GetConstantValue(rhs);
        bool isNullable = slot.Domain[0] == "null" && slot.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        if (cv.HasValue)
        {
            string v = cv.Value switch
            {
                null => "null",
                bool b => b ? "true" : "false",
                _ => Convert.ToInt64(cv.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            };
            int i = Array.IndexOf(slot.Domain, v);
            return i >= 0 ? [i] : all;
        }
        if (rhs is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression } || rhs is DefaultExpressionSyntax) return [0];
        if (isNullable && model.GetTypeInfo(rhs).Type is { } rt && rt.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T && rt.TypeKind != TypeKind.Error)
            return Enumerable.Range(1, slot.Domain.Length - 1).ToHashSet();   // заведомо не null
        return all;
    }

    static string MetadataName(INamedTypeSymbol t)
    {
        var nested = new List<string>();
        for (var c = t; c is not null; c = c.ContainingType) nested.Insert(0, c.MetadataName);
        var ns = t.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() + "." : "";
        return ns + string.Join("+", nested);
    }
}

static class Paths
{
    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { "test", "tests", "benchmark", "benchmarks", "samples", "sample", "eng", "bin", "obj", ".git", "artifacts", "tools" };
    public static bool IsExcluded(string rel) => rel.Split('/').Any(seg => Excluded.Contains(seg)
        || seg.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) || seg.EndsWith(".FunctionalTests", StringComparison.OrdinalIgnoreCase));
}

static class Tfm
{
    public static string[] Symbols(string tfm)
    {
        var list = new List<string> { "RELEASE" };
        if (tfm.StartsWith("netstandard")) { list.Add("NETSTANDARD"); list.Add(tfm.ToUpperInvariant().Replace('.', '_')); return list.ToArray(); }
        if (tfm.StartsWith("net") && int.TryParse(tfm[3..].Split('.')[0], out var major))
        {
            list.AddRange(["NET", "NETCOREAPP", $"NET{major}_0"]);
            for (int m = 5; m <= major; m++) list.Add($"NET{m}_0_OR_GREATER");
            list.AddRange(["NETCOREAPP3_0_OR_GREATER", "NETCOREAPP3_1_OR_GREATER", "NETCOREAPP2_1_OR_GREATER"]);
        }
        return list.ToArray();
    }
}

static class Git
{
    public static int Run(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false };
        psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    public static Dictionary<string, string> Tags(string repo)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false };
        if (Environment.GetEnvironmentVariable("PROXY_URL") is { Length: > 0 } proxy) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("http.proxy=" + proxy); }
        foreach (var a in new[] { "ls-remote", "--tags", repo }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var result = new Dictionary<string, string>();
        string? line;
        while ((line = p.StandardOutput.ReadLine()) is not null)
        {
            var parts = line.Split('\t');
            if (parts.Length != 2 || !parts[1].StartsWith("refs/tags/")) continue;
            var name = parts[1]["refs/tags/".Length..];
            if (name.EndsWith("^{}")) result[name[..^3]] = parts[0]; else result.TryAdd(name, parts[0]);
        }
        p.WaitForExit();
        return result;
    }
}

sealed class NuGet(HttpClient http)
{
    public record Pkg(string Tfm, List<ImmutableArray<byte>> Dlls, List<(string Id, string Version)> Dependencies);
    readonly Dictionary<string, byte[]?> cache = new();

    public async Task<List<string>> Versions(string id)
    {
        var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.nuget.org/v3-flatcontainer/{id.ToLowerInvariant()}/index.json"));
        return doc.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.GetString()!).ToList();
    }

    async Task<byte[]?> Download(string id, string version)
    {
        var key = id.ToLowerInvariant() + "/" + version.ToLowerInvariant();
        if (cache.TryGetValue(key, out var b)) return b;
        try { b = await http.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{key}/{key.Replace('/', '.')}.nupkg"); }
        catch (HttpRequestException) { b = null; }
        return cache[key] = b;
    }

    // Минимальная версия из диапазона NuGet: "[1.2.3, )" -> 1.2.3
    static string MinVersion(string range) => range.Trim('[', '(', ' ').Split(',')[0].Trim(']', ')', ' ');

    static int TfmRank(string tfm) => tfm switch
    {
        _ when tfm.StartsWith("netstandard2.1") => 21,
        _ when tfm.StartsWith("netstandard2.0") => 20,
        _ when tfm.StartsWith("netstandard") => 10,
        _ when tfm.StartsWith("netcoreapp") => 30,
        _ when tfm.StartsWith("net") && int.TryParse(tfm[3..].Split('.')[0], out var m) && m >= 5 => 100 + m,
        _ => 0
    };

    // Лучший lib/<tfm>, совместимый с целевым (не новее целевого для net*)
    static string? PickTfm(IEnumerable<string> available, string? target)
    {
        int max = target is null ? int.MaxValue : TfmRank(target);
        return available.Where(t => TfmRank(t) > 0 && TfmRank(t) <= Math.Max(max, 21)).OrderByDescending(TfmRank).FirstOrDefault();
    }

    public async Task<Pkg?> Package(string id, string versionRange, string? targetTfm = null)
    {
        var bytes = await Download(id, MinVersion(versionRange));
        if (bytes is null) return null;
        using var zip = new ZipArchive(new MemoryStream(bytes));
        var libTfms = zip.Entries.Where(e => e.FullName.StartsWith("lib/") && e.FullName.EndsWith(".dll") && e.FullName.Count(c => c == '/') == 2)
            .Select(e => e.FullName.Split('/')[1]).Distinct().ToList();
        var tfm = PickTfm(libTfms, targetTfm);
        var dlls = new List<ImmutableArray<byte>>();
        if (tfm is not null)
            foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith($"lib/{tfm}/") && e.FullName.EndsWith(".dll")))
            {
                using var s = e.Open(); var ms = new MemoryStream(); s.CopyTo(ms);
                dlls.Add(ImmutableArray.Create(ms.ToArray()));
            }
        var deps = new List<(string, string)>();
        var nuspec = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".nuspec") && !e.FullName.Contains('/'));
        if (nuspec is not null)
        {
            using var s = nuspec.Open();
            var xml = XDocument.Load(s);
            var groups = xml.Descendants().Where(x => x.Name.LocalName == "group").ToList();
            IEnumerable<XElement> depEls;
            if (groups.Count > 0)
            {
                var gTfm = PickTfm(groups.Select(g => Norm((string?)g.Attribute("targetFramework") ?? "")), targetTfm ?? tfm);
                depEls = groups.Where(g => Norm((string?)g.Attribute("targetFramework") ?? "") == gTfm).SelectMany(g => g.Elements());
            }
            else depEls = xml.Descendants().Where(x => x.Name.LocalName == "dependency");
            foreach (var d in depEls.Where(x => x.Name.LocalName == "dependency"))
                deps.Add(((string)d.Attribute("id")!, (string?)d.Attribute("version") ?? "0.0.0"));
        }
        return new Pkg(tfm ?? "", dlls, deps);
    }

    // ".NETStandard2.0" -> "netstandard2.0", "net8.0" -> "net8.0", ".NETCoreApp3.1" -> "netcoreapp3.1"
    static string Norm(string t) => t.ToLowerInvariant().Replace(".netstandard", "netstandard").Replace(".netcoreapp", "netcoreapp")
        .Replace(".netframework", "net").Trim();

    public async Task<List<MetadataReference>> Platform(string tfm)
    {
        var result = new List<MetadataReference>();
        async Task Add(string id, string version, string prefix)
        {
            var bytes = await Download(id, version);
            if (bytes is null) return;
            using var zip = new ZipArchive(new MemoryStream(bytes));
            foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith(prefix) && e.FullName.EndsWith(".dll")))
            {
                using var s = e.Open(); var ms = new MemoryStream(); s.CopyTo(ms);
                result.Add(MetadataReference.CreateFromImage(ms.ToArray()));
            }
        }
        if (tfm.StartsWith("netstandard")) await Add("NETStandard.Library.Ref", "2.1.0", "ref/netstandard2.1/");
        else if (tfm.StartsWith("netcoreapp3")) { await Add("Microsoft.NETCore.App.Ref", "3.1.0", "ref/netcoreapp3.1/"); await Add("Microsoft.AspNetCore.App.Ref", "3.1.10", "ref/netcoreapp3.1/"); }
        else
        {
            var major = tfm[3..].Split('.')[0];
            await Add("Microsoft.NETCore.App.Ref", $"{major}.0.0", $"ref/net{major}.0/");
            await Add("Microsoft.AspNetCore.App.Ref", $"{major}.0.0", $"ref/net{major}.0/");
        }
        return result;
    }
}
