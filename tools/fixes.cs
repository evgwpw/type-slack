#:property PublishAot=false
// Сбор слитых PR и их связи с исправлениями ошибок через GitHub GraphQL API.
//  1. Issue-баги: тип issue «Bug» (GitHub issue types) или метка, содержащая «bug» или «regression».
//  2. Слитые PR: номер, дата и коммит слияния, метки, изменённые файлы, ссылки на issue —
//     через closingIssuesReferences и по ключевым словам в заголовке и описании («Fixes #N», «Closes owner/repo#N», …).
//  PR — исправление ошибки, если ссылается на issue-баг или сам помечен меткой bug/regression.
// Запуск: GITHUB_TOKEN=… dotnet run fixes.cs <owner/repo> [out.csv]
// Выход: CSV + fixes-sample-<repo>.md — 50 случайных исправлений для ручной проверки разметки.
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

string repo = args.Length > 0 ? args[0] : "jellyfin/jellyfin";
string outPath = args.Length > 1 ? args[1] : $"fixes-{repo.Split('/')[1]}.csv";
var (owner, name) = (repo.Split('/')[0], repo.Split('/')[1]);
var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? throw new InvalidOperationException("нужен GITHUB_TOKEN");

var handler = new HttpClientHandler();
if (Environment.GetEnvironmentVariable("PROXY_URL") is { Length: > 0 } proxyUrl)
    handler.Proxy = new WebProxy(proxyUrl) { UseDefaultCredentials = true };
using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
http.DefaultRequestHeaders.UserAgent.ParseAdd("type-slack");

var bugLabel = new Regex("bug|regression", RegexOptions.IgnoreCase);

// 1. Issue-баги
const string IssuesQuery = """
query($owner:String!, $name:String!, $cursor:String, $size:Int!) {
  repository(owner:$owner, name:$name) {
    issues(first:$size, after:$cursor, orderBy:{field:CREATED_AT, direction:ASC}) {
      pageInfo { hasNextPage endCursor }
      nodes { number issueType { name } labels(first:20) { nodes { name } } }
    }
  }
}
""";
var bugIssues = new HashSet<int>();
int issuesTotal = 0, byType = 0;
await Paginate(IssuesQuery, "issues", node =>
{
    issuesTotal++;
    bool typeBug = node.TryGetProperty("issueType", out var it) && it.ValueKind == JsonValueKind.Object
                   && it.GetProperty("name").GetString() is { } tn && tn.Equals("Bug", StringComparison.OrdinalIgnoreCase);
    bool labelBug = Names(node.GetProperty("labels")).Any(bugLabel.IsMatch);
    if (typeBug) byType++;
    if (typeBug || labelBug) bugIssues.Add(node.GetProperty("number").GetInt32());
});
Console.WriteLine($"{repo}: issue {issuesTotal}, баги {bugIssues.Count} (по типу issue {byType})");

// 2. Слитые PR
const string PrQuery = """
query($owner:String!, $name:String!, $cursor:String, $size:Int!) {
  repository(owner:$owner, name:$name) {
    pullRequests(states:MERGED, first:$size, after:$cursor, orderBy:{field:CREATED_AT, direction:ASC}) {
      pageInfo { hasNextPage endCursor }
      nodes {
        number title bodyText mergedAt
        mergeCommit { oid }
        labels(first:20) { nodes { name } }
        closingIssuesReferences(first:10) { nodes { number } }
        files(first:100) { totalCount nodes { path } }
      }
    }
  }
}
""";
var refRx = new Regex($@"\b(fix(es|ed)?|close[sd]?|resolve[sd]?)\b\s*:?\s*((https://github\.com/{Regex.Escape(owner)}/{Regex.Escape(name)}/issues/|{Regex.Escape(owner)}/{Regex.Escape(name)}#|#)(?<n>\d+)([\s,]+(and\s+)?#(?<n>\d+))*)",
    RegexOptions.IgnoreCase);
var fixTitle = new Regex(@"\bfix(es|ed|ing)?\b", RegexOptions.IgnoreCase);

using var csv = new StreamWriter(outPath, false, new UTF8Encoding(false));
csv.WriteLine("repo,pr,merged_at,merge_commit,is_bug,bug_source,fix_in_title,issues,labels,files_total,files");
var bugs = new List<(int Pr, string Title)>();
int total = 0;
var sources = new Dictionary<string, int>();
await Paginate(PrQuery, "pullRequests", pr =>
{
    var labels = Names(pr.GetProperty("labels")).ToList();
    var title = pr.GetProperty("title").GetString() ?? "";
    var body = pr.GetProperty("bodyText").GetString() ?? "";
    var issues = pr.GetProperty("closingIssuesReferences").GetProperty("nodes").EnumerateArray().Select(i => i.GetProperty("number").GetInt32()).ToHashSet();
    foreach (Match m in refRx.Matches(title + "\n" + body))
        foreach (Capture c in m.Groups["n"].Captures) issues.Add(int.Parse(c.Value));
    string source = issues.Any(bugIssues.Contains) ? "issue" : labels.Any(bugLabel.IsMatch) ? "label" : "";
    if (source.Length > 0) sources[source] = sources.GetValueOrDefault(source) + 1;
    var files = pr.GetProperty("files");
    var paths = files.GetProperty("nodes").EnumerateArray().Select(f => f.GetProperty("path").GetString()!);
    var commit = pr.GetProperty("mergeCommit").ValueKind == JsonValueKind.Object ? pr.GetProperty("mergeCommit").GetProperty("oid").GetString() : "";
    int number = pr.GetProperty("number").GetInt32();
    csv.WriteLine(string.Join(",", repo, number, pr.GetProperty("mergedAt").GetString(), commit, source.Length > 0 ? 1 : 0, source,
        fixTitle.IsMatch(title) ? 1 : 0, Q(string.Join(";", issues.Order())), Q(string.Join(";", labels)),
        files.GetProperty("totalCount").GetInt32(), Q(string.Join(";", paths))));
    total++;
    if (source.Length > 0) bugs.Add((number, title));
});
Console.WriteLine($"{repo}: слитых PR {total}, исправлений {bugs.Count} ({string.Join(", ", sources.Select(s => $"{s.Key}: {s.Value}"))}) → {outPath}");

var rnd = new Random(20261224);
var sample = bugs.OrderBy(_ => rnd.Next()).Take(50).OrderBy(b => b.Pr).ToList();
var md = new StringBuilder($"# Проверка разметки: {repo}\n\nСлучайные 50 PR, помеченных как исправления ошибок (зерно 20261224). Отметьте `x`, если PR действительно исправляет ошибку в коде продукта.\n\n");
foreach (var (pr, t) in sample) md.AppendLine($"- [ ] [#{pr}](https://github.com/{repo}/pull/{pr}) {t.Replace("\n", " ")}");
File.WriteAllText($"fixes-sample-{name}.md", md.ToString(), new UTF8Encoding(false));

async Task Paginate(string query, string connection, Action<JsonElement> onNode)
{
    string? cursor = null;
    int size = 50, failures = 0, seen = 0;
    while (true)
    {
        JsonElement conn;
        try
        {
            var body = JsonSerializer.Serialize(new { query, variables = new { owner, name, cursor, size } });
            var resp = await http.PostAsync("https://api.github.com/graphql", new StringContent(body, Encoding.UTF8, "application/json"));
            var text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode || string.IsNullOrWhiteSpace(text)) throw new HttpRequestException($"{(int)resp.StatusCode}: пустой или ошибочный ответ");
            var root = JsonDocument.Parse(text).RootElement;
            if (root.TryGetProperty("errors", out var errs)) throw new HttpRequestException(Trim(errs.ToString(), 300));
            conn = root.GetProperty("data").GetProperty("repository").GetProperty(connection);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (++failures > 20) throw;
            Console.WriteLine($"  {connection}: ошибка ({Trim(e.Message, 120)}), повтор {failures}");
            size = Math.Max(5, size / 2);
            await Task.Delay(Math.Min(60000, 3000 * failures));
            continue;
        }
        failures = 0;
        foreach (var node in conn.GetProperty("nodes").EnumerateArray()) { onNode(node); seen++; }
        if (seen % 2000 < size) Console.WriteLine($"  {connection}: {seen}");
        var page = conn.GetProperty("pageInfo");
        if (!page.GetProperty("hasNextPage").GetBoolean()) break;
        cursor = page.GetProperty("endCursor").GetString();
        if (size < 50) size = Math.Min(50, size * 2);
    }
}

static IEnumerable<string> Names(JsonElement labels) => labels.GetProperty("nodes").EnumerateArray().Select(l => l.GetProperty("name").GetString()!);
static string Trim(string s, int n) => s.Length > n ? s[..n] : s;
static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
