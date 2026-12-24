#:property PublishAot=false
// Объединение замеров типов (measure-*.csv) с PR (fixes-*.csv) в таблицу наблюдений «тип × релизное окно».
//  - Окно релиза k: [дата коммита релиза k, дата коммита релиза k+1); последний релиз окна не имеет и не выводится.
//  - PR учитывается в окне по дате слияния.
//  - Файлы продукта: *.cs вне тестовых каталогов (test, tests, *.Tests, *.FunctionalTests, benchmark(s), sample(s), eng).
//    PR без изменённых файлов продукта (только тесты, сборка, документация) не учитываются вовсе — ни как исправления, ни в churn.
//  - Тип затронут PR, если PR изменил файл объявления типа на коммите релиза (partial — любой из файлов).
//  - fixes: число PR-исправлений, затронувших тип в окне; prs: число всех PR (churn), затронувших тип в окне.
//  - files_truncated: у PR больше 100 файлов (GraphQL отдаёт первые 100) — такие PR учитываются по известной части.
// Запуск: dotnet run join.cs <measure.csv> <fixes.csv> <out.csv>
using System.Globalization;
using System.Text;

string measurePath = args[0], fixesPath = args[1], outPath = args[2];

var measure = Csv.Read(measurePath);
var fixes = Csv.Read(fixesPath);

// Релизы и окна
var releases = measure.Where(r => r["commit_date"].Length > 0)
    .GroupBy(r => r["version"])
    .Select(g => (Version: g.Key, Date: DateTimeOffset.Parse(g.First()["commit_date"], CultureInfo.InvariantCulture)))
    .OrderBy(r => Version.Parse(r.Version)).ToList();
var windows = new List<(string Version, DateTimeOffset From, DateTimeOffset To)>();
for (int i = 0; i + 1 < releases.Count; i++)
    if (releases[i + 1].Date > releases[i].Date) windows.Add((releases[i].Version, releases[i].Date, releases[i + 1].Date));
Console.WriteLine($"релизов {releases.Count}, окон {windows.Count}: {string.Join(", ", windows.Select(w => $"{w.Version} [{w.From:yyyy-MM-dd}..{w.To:yyyy-MM-dd})"))}");

// PR: только с файлами продукта
static bool IsTest(string path) => path.Split('/').Any(seg =>
    seg is "test" or "tests" or "benchmark" or "benchmarks" or "sample" or "samples" or "eng" ||
    seg.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) || seg.EndsWith(".FunctionalTests", StringComparison.OrdinalIgnoreCase));
var prs = new List<(DateTimeOffset Merged, bool Bug, HashSet<string> Files)>();
int dropped = 0, droppedBugs = 0, truncated = 0;
foreach (var f in fixes)
{
    var product = f["files"].Split(';', StringSplitOptions.RemoveEmptyEntries).Where(p => p.EndsWith(".cs") && !IsTest(p)).ToHashSet();
    bool bug = f["is_bug"] == "1";
    if (product.Count == 0) { dropped++; if (bug) droppedBugs++; continue; }
    if (int.Parse(f["files_total"]) > 100) truncated++;
    prs.Add((DateTimeOffset.Parse(f["merged_at"], CultureInfo.InvariantCulture), bug, product));
}
Console.WriteLine($"PR всего {fixes.Count}: без файлов продукта отброшено {dropped} (из них помеченных исправлениями {droppedBugs}); " +
    $"осталось {prs.Count}, исправлений {prs.Count(p => p.Bug)}; с усечённым списком файлов {truncated}");

using var outCsv = new StreamWriter(outPath, false, new UTF8Encoding(false));
outCsv.WriteLine("product,version,window_from,window_to,window_days,type,namespace,files_count,fields,methods,il_bytes,finite_fields,shape_bits,optional,slack_bits,fixes,prs");
foreach (var w in windows)
{
    var types = measure.Where(r => r["version"] == w.Version && r["files"].Length > 0).ToList();
    var byFile = new Dictionary<string, List<Dictionary<string, string>>>();
    foreach (var t in types)
        foreach (var file in t["files"].Split(';'))
        {
            if (!byFile.TryGetValue(file, out var l)) byFile[file] = l = new();
            l.Add(t);
        }
    var fixCount = new Dictionary<Dictionary<string, string>, int>();
    var prCount = new Dictionary<Dictionary<string, string>, int>();
    foreach (var pr in prs.Where(p => p.Merged >= w.From && p.Merged < w.To))
    {
        var touched = pr.Files.SelectMany(f => byFile.GetValueOrDefault(f) ?? []).Distinct();
        foreach (var t in touched)
        {
            prCount[t] = prCount.GetValueOrDefault(t) + 1;
            if (pr.Bug) fixCount[t] = fixCount.GetValueOrDefault(t) + 1;
        }
    }
    int unmatched = measure.Count(r => r["version"] == w.Version) - types.Count;
    foreach (var t in types)
        outCsv.WriteLine(string.Join(",", t["product"], w.Version, w.From.ToString("yyyy-MM-dd"), w.To.ToString("yyyy-MM-dd"),
            ((int)(w.To - w.From).TotalDays).ToString(CultureInfo.InvariantCulture), Csv.Q(t["type"]), Csv.Q(t["namespace"]),
            t["files"].Split(';').Length, t["fields"], t["methods"], t["il_bytes"], t["finite_fields"], t["shape_bits"], t["optional"], t["slack_bits"],
            fixCount.GetValueOrDefault(t), prCount.GetValueOrDefault(t)));
    Console.WriteLine($"  {w.Version}: типов с файлами {types.Count} (без найденного файла {unmatched}), затронуто PR {prCount.Count}, исправлениями {fixCount.Count}, исправлений-касаний {fixCount.Values.Sum()}");
}
Console.WriteLine($"готово: {outPath}");

static class Csv
{
    public static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    public static List<Dictionary<string, string>> Read(string path)
    {
        var rows = new List<Dictionary<string, string>>();
        string[]? header = null;
        foreach (var fields in Records(File.ReadAllText(path)))
        {
            if (header is null) { header = fields.ToArray(); continue; }
            var row = new Dictionary<string, string>(header.Length);
            for (int i = 0; i < header.Length; i++) row[header[i]] = i < fields.Count ? fields[i] : "";
            rows.Add(row);
        }
        return rows;
    }

    static IEnumerable<List<string>> Records(string text)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else if (c == '\n')
            {
                fields.Add(sb.ToString().TrimEnd('\r')); sb.Clear();
                yield return fields;
                fields = new List<string>();
            }
            else sb.Append(c);
        }
        if (sb.Length > 0 || fields.Count > 0) { fields.Add(sb.ToString()); yield return fields; }
    }
}
