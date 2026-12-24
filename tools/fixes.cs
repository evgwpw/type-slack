#:property PublishAot=false
// Сбор слитых PR репозитория через GitHub GraphQL API: номер, дата слияния, коммит слияния, метки PR и закрываемых issue,
// изменённые файлы. Признак исправления ошибки — метка, содержащая «bug», у PR или у закрываемого issue.
// Запуск: GITHUB_TOKEN=… dotnet run fixes.cs <owner/repo> [out.csv]
// Выход: CSV + fixes-sample-<repo>.md — 50 случайных PR, помеченных как исправления, для ручной проверки разметки.
using System.Globalization;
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

const string Query = """
query($owner:String!, $name:String!, $cursor:String, $size:Int!) {
  repository(owner:$owner, name:$name) {
    pullRequests(states:MERGED, first:$size, after:$cursor, orderBy:{field:CREATED_AT, direction:ASC}) {
      pageInfo { hasNextPage endCursor }
      nodes {
        number title mergedAt
        mergeCommit { oid }
        labels(first:15) { nodes { name } }
        closingIssuesReferences(first:5) { nodes { number labels(first:15) { nodes { name } } } }
        files(first:100) { totalCount nodes { path } }
      }
    }
  }
  rateLimit { remaining resetAt }
}
""";

var bugLabel = new Regex("bug", RegexOptions.IgnoreCase);
var fixTitle = new Regex(@"\bfix(es|ed|ing)?\b", RegexOptions.IgnoreCase);
using var csv = new StreamWriter(outPath, false, new UTF8Encoding(false));
csv.WriteLine("repo,pr,merged_at,merge_commit,is_bug,fix_in_title,labels,issue_labels,files_total,files");
var bugs = new List<(int Pr, string Title)>();
string? cursor = null;
int size = 50, total = 0, bugCount = 0;
while (true)
{
    var body = JsonSerializer.Serialize(new { query = Query, variables = new { owner, name, cursor, size } });
    JsonElement root;
    try
    {
        var resp = await http.PostAsync("https://api.github.com/graphql", new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"{(int)resp.StatusCode}: {text[..Math.Min(200, text.Length)]}");
        root = JsonDocument.Parse(text).RootElement;
        if (root.TryGetProperty("errors", out var errs)) throw new HttpRequestException(errs.ToString()[..Math.Min(300, errs.ToString().Length)]);
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        Console.WriteLine($"  ошибка ({e.Message[..Math.Min(120, e.Message.Length)]}), повтор с меньшей страницей");
        size = Math.Max(5, size / 2);
        await Task.Delay(5000);
        continue;
    }
    var prs = root.GetProperty("data").GetProperty("repository").GetProperty("pullRequests");
    foreach (var pr in prs.GetProperty("nodes").EnumerateArray())
    {
        var labels = pr.GetProperty("labels").GetProperty("nodes").EnumerateArray().Select(l => l.GetProperty("name").GetString()!).ToList();
        var issueLabels = pr.GetProperty("closingIssuesReferences").GetProperty("nodes").EnumerateArray()
            .SelectMany(i => i.GetProperty("labels").GetProperty("nodes").EnumerateArray().Select(l => l.GetProperty("name").GetString()!)).Distinct().ToList();
        bool isBug = labels.Concat(issueLabels).Any(bugLabel.IsMatch);
        var title = pr.GetProperty("title").GetString() ?? "";
        var files = pr.GetProperty("files");
        var paths = files.GetProperty("nodes").EnumerateArray().Select(f => f.GetProperty("path").GetString()!).ToList();
        var commit = pr.GetProperty("mergeCommit").ValueKind == JsonValueKind.Object ? pr.GetProperty("mergeCommit").GetProperty("oid").GetString() : "";
        int number = pr.GetProperty("number").GetInt32();
        csv.WriteLine(string.Join(",", repo, number, pr.GetProperty("mergedAt").GetString(), commit, isBug ? 1 : 0, fixTitle.IsMatch(title) ? 1 : 0,
            Q(string.Join(";", labels)), Q(string.Join(";", issueLabels)), files.GetProperty("totalCount").GetInt32(), Q(string.Join(";", paths))));
        total++;
        if (isBug) { bugCount++; bugs.Add((number, title)); }
    }
    var page = prs.GetProperty("pageInfo");
    var rate = root.GetProperty("data").GetProperty("rateLimit");
    if (total % 1000 < size) Console.WriteLine($"  PR: {total}, исправлений: {bugCount}, лимит: {rate.GetProperty("remaining")}");
    if (!page.GetProperty("hasNextPage").GetBoolean()) break;
    cursor = page.GetProperty("endCursor").GetString();
    if (size < 50) size = Math.Min(50, size * 2);
}
Console.WriteLine($"{repo}: слитых PR {total}, помечено исправлениями {bugCount} → {outPath}");

// Выборка для ручной проверки разметки: 50 случайных исправлений, зерно фиксировано
var rnd = new Random(20261224);
var sample = bugs.OrderBy(_ => rnd.Next()).Take(50).OrderBy(b => b.Pr).ToList();
var md = new StringBuilder($"# Проверка разметки: {repo}\n\nСлучайные 50 PR, помеченных как исправления ошибок (зерно 20261224). Отметьте `x`, если PR действительно исправляет ошибку в коде продукта.\n\n");
foreach (var (pr, t) in sample) md.AppendLine($"- [ ] [#{pr}](https://github.com/{repo}/pull/{pr}) {t.Replace("\n", " ")}");
File.WriteAllText($"fixes-sample-{name}.md", md.ToString(), new UTF8Encoding(false));

static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
