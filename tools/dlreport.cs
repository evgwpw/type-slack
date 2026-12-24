#:property PublishAot=false
// Прогон правил rules/slack.dl интерпретатором Datalog (github.com/evgwpw/Datalog) по фактам каждой версии
// и сводка: попарный люфт по типам + свидетельства (explain / why-not) для главных кандидатов последней версии.
// Запуск: dotnet run dlreport.cs <путь к datalog (exe или dll)> <rules/slack.dl> <каталог фактов> <продукт> <out.csv> <out.md>
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

string datalog = args[0], rules = args[1], factsRoot = args[2], product = args[3], outCsv = args[4], outMd = args[5];

var versions = Directory.GetDirectories(factsRoot).Select(Path.GetFileName).OfType<string>()
    .OrderBy(v => Version.TryParse(v, out var pv) ? pv : new Version(0, 0)).ToList();
using var csv = new StreamWriter(outCsv, false, new UTF8Encoding(false));
csv.WriteLine("product,version,type,pairs,combos,unreachable");
var md = new StringBuilder($"# Попарный люфт по правилам Datalog: {product}\n\n");

foreach (var version in versions)
{
    var dir = Path.Combine(factsRoot, version!);
    File.Copy(rules, Path.Combine(dir, "slack.dl"), true);
    File.WriteAllText(Path.Combine(dir, "q.txt"),
        "#label: gap\n?- typegap(T, N).\n#label: pairs\n?- typepairs(T, N).\n#label: combos\n?- typecombos(T, N).\n#label: un\n?- unreach(S1, V1, S2, V2).\n");
    var sw = Stopwatch.StartNew();
    var (code, json, err) = Run(datalog, "ask", Path.Combine(dir, "slack.dl"), "--queries-file", Path.Combine(dir, "q.txt"), "-f", "json", "--stats",
        "--max-facts", "100000000", "--timeout-ms", "1800000");
    if (code != 0) { Console.WriteLine($"{version}: datalog exit {code}: {Trim(err + json, 400)}"); continue; }
    var root = JsonDocument.Parse(json).RootElement;
    var results = root.GetProperty("results").EnumerateArray().ToDictionary(r => r.GetProperty("label").GetString()!, r => r.GetProperty("answers"));
    Dictionary<string, long> ByType(string label) => results[label].EnumerateArray()
        .ToDictionary(a => a.GetProperty("bindings").GetProperty("T").GetString()!, a => a.GetProperty("bindings").GetProperty("N").GetInt64());
    var gap = ByType("gap"); var pairs = ByType("pairs"); var combos = ByType("combos");
    foreach (var (t, p) in pairs)
        csv.WriteLine(string.Join(",", product, version, Q(t), p, combos.GetValueOrDefault(t), gap.GetValueOrDefault(t)));
    Console.WriteLine($"{version}: типов с парами {pairs.Count}, с недостижимыми парами {gap.Count}, недостижимых пар {gap.Values.Sum()}, " +
        $"{sw.Elapsed.TotalSeconds:F0} с; статистика: {Trim(root.GetProperty("stats").ToString().Replace("\n", " "), 200)}");

    if (version != versions[^1]) continue;

    // Последняя версия: читаемые кандидаты и свидетельства
    var slot = ReadCsv(Path.Combine(dir, "slot.csv")).ToDictionary(r => r[0], r => (Type: r[1], Member: r[2]));
    var vname = ReadCsv(Path.Combine(dir, "valname.csv")).ToDictionary(r => (r[0], r[1]), r => r[2].StartsWith("v_") ? r[2][2..] : r[2]);
    var unreach = results["un"].EnumerateArray().Select(a => a.GetProperty("bindings"))
        .Select(b => (S1: b.GetProperty("S1").ToString(), V1: b.GetProperty("V1").ToString(), S2: b.GetProperty("S2").ToString(), V2: b.GetProperty("V2").ToString())).ToList();
    md.AppendLine($"Версия {version}. Типов с недостижимыми парами значений флагов: {gap.Count}.\n");
    md.AppendLine("| Тип | Пар слотов | Комбинаций | Недостижимо |\n|---|---|---|---|");
    var top = gap.OrderByDescending(g => (double)g.Value / Math.Max(1, combos.GetValueOrDefault(g.Key))).ThenByDescending(g => g.Value).Take(15).ToList();
    foreach (var (t, n) in top) md.AppendLine($"| `{t}` | {pairs.GetValueOrDefault(t)} | {combos.GetValueOrDefault(t)} | {n} |");
    md.AppendLine();
    foreach (var (t, _) in top.Take(5))
    {
        md.AppendLine($"## `{t}`\n\nНедостижимые пары значений:\n");
        var mine = unreach.Where(u => slot[u.S1].Type == t).ToList();
        foreach (var u in mine.Take(8))
            md.AppendLine($"- {slot[u.S1].Member} = {vname[(u.S1, u.V1)]} и {slot[u.S2].Member} = {vname[(u.S2, u.V2)]}");
        if (mine.Count > 8) md.AppendLine($"- … ещё {mine.Count - 8}");
        var w = mine[0];
        var (_, explain, explainErr) = Run(datalog, "explain", Path.Combine(dir, "slack.dl"), "--fact", $"rp({w.S1}, {w.V1}, {w.S2}, {w.V2})",
            "--max-facts", "100000000", "--timeout-ms", "1800000");
        md.AppendLine($"\nСвидетельство (why-not для `rp({w.S1}, {w.V1}, {w.S2}, {w.V2})`: {slot[w.S1].Member} = {vname[(w.S1, w.V1)]}, {slot[w.S2].Member} = {vname[(w.S2, w.V2)]}):\n");
        md.AppendLine("```\n" + Trim((explain + explainErr).Trim(), 3000) + "\n```\n");
    }
}
File.WriteAllText(outMd, md.ToString(), new UTF8Encoding(false));
Console.WriteLine($"готово: {outCsv}, {outMd}");

static (int Code, string Out, string Err) Run(string datalog, params string[] args)
{
    var psi = new ProcessStartInfo(datalog.EndsWith(".dll") ? "dotnet" : datalog)
    { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
    if (datalog.EndsWith(".dll")) psi.ArgumentList.Add(datalog);
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var errTask = p.StandardError.ReadToEndAsync();
    var output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return (p.ExitCode, output, errTask.Result);
}

static List<string[]> ReadCsv(string path)
{
    var rows = new List<string[]>();
    foreach (var line in File.ReadLines(path).Skip(1))
    {
        var fields = new List<string>(); var sb = new StringBuilder(); bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (q) { if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else if (c == '"') q = false; else sb.Append(c); }
            else if (c == '"') q = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        rows.Add(fields.ToArray());
    }
    return rows;
}

static string Trim(string s, int n) => s.Length > n ? s[..n] + "…" : s;
static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
