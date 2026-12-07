using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record GitLabMergeRequest(string Project, int Number, string Title, string? Author, bool Draft);
public sealed record GitLabIssue(string Project, int Number, string Title, string? Author);
public sealed record GitLabPipeline(string Project, string? Ref, string Status);
public sealed record GitLabTodo(string Project, string Kind, string Action, string Title);
public sealed record GitLabSnapshot(IReadOnlyList<GitLabMergeRequest> MergeRequests, IReadOnlyList<GitLabIssue> Issues,
    IReadOnlyList<GitLabPipeline> Pipelines, IReadOnlyList<GitLabTodo> Todos, long? UpdatedAt, string? Error);

/// <summary>Reads a small GitLab work summary through the locally authenticated glab CLI, only for opted-in widgets.</summary>
public sealed class GitLabMonitor(ConfigStore config, ILogger<GitLabMonitor> log) : BackgroundService
{
    private const string Host = "gitlab.indeema.com";
    private const int MaxItems = 8;
    private const int ApiPageSize = 100;
    private const int MaxGlobalPages = 5;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(3);
    private const string CliError = "Install glab and sign in to gitlab.indeema.com.";
    private const string RequestError = "GitLab request failed; check sign-in, read access and the connection.";
    private static readonly GitLabSnapshot Empty = new([], [], [], [], null, null);
    private volatile GitLabSnapshot? _snap;

    internal Func<string, CancellationToken, Task<string>> Api { get; init; } = GetApi;

    private sealed record MemberProject(int Id, string Path);
    private sealed record Timed<T>(T Value, DateTimeOffset UpdatedAt);
    private sealed record TodoCandidate(int? ProjectId, GitLabTodo Todo);

    public GitLabSnapshot? Snapshot() => _snap;

    internal bool Shown() => config.Get().Widgets(enabledPagesOnly: true)
        .Any(w => w.Type == "html" && w.Bool("gitlab") == true);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(3000, ct);
        var refreshAt = 0L;
        while (!ct.IsCancellationRequested)
        {
            if (!Shown())
            {
                _snap = null;
                refreshAt = 0;
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                continue;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now >= refreshAt)
            {
                await RefreshAsync(ct);
                refreshAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)RefreshInterval.TotalMilliseconds;
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        if (!Shown())
        {
            _snap = null;
            return;
        }

        try
        {
            async Task<string?> Request(string endpoint)
            {
                if (!Shown()) return null;
                return await Api(endpoint, ct);
            }

            var projects = await LoadMemberProjects(Request);
            if (projects is null || !Shown()) { _snap = null; return; }
            if (projects.Count == 0)
            {
                _snap = Empty with { UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                return;
            }

            var memberProjects = projects.ToDictionary(project => project.Id);
            var mergeRequestsTask = LoadMemberItems(Request, memberProjects,
                page => $"merge_requests?scope=all&state=opened&order_by=updated_at&sort=desc&per_page={ApiPageSize}&page={page}",
                ParseMergeRequest);
            var issuesTask = LoadMemberItems(Request, memberProjects,
                page => $"issues?scope=all&state=opened&order_by=updated_at&sort=desc&per_page={ApiPageSize}&page={page}",
                ParseIssue);
            var pipelinesTask = LoadMemberPipelines(Request, memberProjects);
            var todosTask = LoadMemberTodos(Request, memberProjects);
            await Task.WhenAll(mergeRequestsTask, issuesTask, pipelinesTask, todosTask);
            if (!Shown() || mergeRequestsTask.Result is null || issuesTask.Result is null
                || pipelinesTask.Result is null || todosTask.Result is null)
            {
                _snap = null;
                return;
            }

            var mergeRequests = mergeRequestsTask.Result.Select(item => item.Value).ToArray();
            var issues = issuesTask.Result.Select(item => item.Value).ToArray();
            var pipelines = pipelinesTask.Result.Select(item => item.Value).ToArray();
            _snap = new(mergeRequests, issues, pipelines, todosTask.Result,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (GitLabCliMissingException)
        {
            log.LogInformation("GitLab data is enabled, but glab is not installed");
            _snap = Shown() ? Empty with { Error = CliError } : null;
        }
        catch (GitLabRequestException ex)
        {
            log.LogInformation("GitLab API request failed ({Code})", ex.Code);
            _snap = Shown() ? Empty with { Error = ex.Message } : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or TimeoutException or InvalidOperationException or Win32Exception)
        {
            log.LogInformation("GitLab refresh failed ({Kind})", ex.GetType().Name);
            _snap = Shown() ? Empty with { Error = RequestError } : null;
        }
    }

    internal static IReadOnlyList<GitLabMergeRequest> ParseMergeRequests(string json) =>
        ParseRows(json, item => ParseMergeRequest(item, "Unknown project"));

    internal static IReadOnlyList<GitLabIssue> ParseIssues(string json) =>
        ParseRows(json, item => ParseIssue(item, "Unknown project"));

    internal static IReadOnlyList<GitLabPipeline> ParsePipelines(string json) =>
        ParseRows(json, item => ParsePipeline(item, "Unknown project"));

    internal static IReadOnlyList<GitLabTodo> ParseTodos(string json) => ParseRows(json, ParseTodo);

    private static GitLabMergeRequest ParseMergeRequest(JsonElement item, string projectPath) =>
        new(projectPath, Number(item, "iid"), Text(item, "title") ?? "(untitled)",
            Text(Nested(item, "author"), "username"), Bool(item, "draft") || Bool(item, "work_in_progress"));

    private static GitLabIssue ParseIssue(JsonElement item, string projectPath) =>
        new(projectPath, Number(item, "iid"), Text(item, "title") ?? "(untitled)",
            Text(Nested(item, "author"), "username"));

    private static GitLabPipeline ParsePipeline(JsonElement item, string projectPath) =>
        new(projectPath, Text(item, "ref"), Text(item, "status") ?? "unknown");

    private static TodoCandidate ParseTodoCandidate(JsonElement item)
    {
        var projectId = Number(Nested(item, "project"), "id");
        return new(projectId > 0 ? projectId : null, ParseTodo(item));
    }

    private static GitLabTodo ParseTodo(JsonElement item)
    {
        var target = Nested(item, "target");
        return new GitLabTodo(
            Text(Nested(item, "project"), "path_with_namespace") ?? "Unknown project",
            Text(item, "target_type") ?? "item",
            Text(item, "action_name") ?? "updated",
            Text(target, "title") ?? "(untitled)");
    }

    private static IReadOnlyList<T> ParseRows<T>(string json, Func<JsonElement, T> parse, int limit = MaxItems)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a JSON array.");
        return document.RootElement.EnumerateArray().Take(limit).Select(parse).ToArray();
    }

    private static async Task<IReadOnlyList<Timed<T>>?> LoadMemberItems<T>(
        Func<string, Task<string?>> request, IReadOnlyDictionary<int, MemberProject> projects,
        Func<int, string> endpoint, Func<JsonElement, string, T> parse)
    {
        var matches = new List<Timed<T>>();
        for (var page = 1; ; page++)
        {
            var json = await request(endpoint(page));
            if (json is null) return null;
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Expected a JSON array.");
            var count = document.RootElement.GetArrayLength();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var projectId = Number(item, "project_id");
                if (projects.TryGetValue(projectId, out var project))
                    matches.Add(new Timed<T>(parse(item, project.Path), UpdatedAt(item)));
            }
            if (matches.Count >= MaxItems || count < ApiPageSize || page >= MaxGlobalPages)
                return Latest(matches);
        }
    }

    private static IReadOnlyList<Timed<T>> Latest<T>(IEnumerable<Timed<T>> items) =>
        items.OrderByDescending(item => item.UpdatedAt).Take(MaxItems).ToArray();

    private static async Task<IReadOnlyList<Timed<GitLabPipeline>>?> LoadMemberPipelines(
        Func<string, Task<string?>> request, IReadOnlyDictionary<int, MemberProject> projects)
    {
        var json = await request("pipelines?order_by=created_at&sort=desc&per_page=" + ApiPageSize);
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a JSON array.");
        var pipelines = new List<Timed<GitLabPipeline>>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var projectId = Number(item, "project_id");
            if (projects.TryGetValue(projectId, out var project))
                pipelines.Add(new Timed<GitLabPipeline>(ParsePipeline(item, project.Path), UpdatedAt(item)));
        }
        return Latest(pipelines);
    }

    private static DateTimeOffset UpdatedAt(JsonElement item)
    {
        var value = Text(item, "updated_at") ?? Text(item, "created_at");
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;
    }

    private static async Task<IReadOnlyList<MemberProject>?> LoadMemberProjects(
        Func<string, Task<string?>> request)
    {
        var projects = new Dictionary<int, MemberProject>();
        for (var page = 1; ; page++)
        {
            var json = await request(
                $"projects?membership=true&simple=true&order_by=last_activity_at&sort=desc&per_page={ApiPageSize}&page={page}");
            if (json is null) return null;
            var rows = ParseRows(json, item =>
            {
                var id = Number(item, "id");
                var path = Text(item, "path_with_namespace");
                if (id <= 0 || string.IsNullOrWhiteSpace(path))
                    throw new JsonException("Invalid member project.");
                return new MemberProject(id, path);
            }, ApiPageSize);
            foreach (var project in rows) projects[project.Id] = project;
            if (rows.Count < ApiPageSize) return projects.Values.ToArray();
        }
    }

    private static async Task<IReadOnlyList<GitLabTodo>?> LoadMemberTodos(
        Func<string, Task<string?>> request, IReadOnlyDictionary<int, MemberProject> projects)
    {
        var todos = new List<GitLabTodo>();
        for (var page = 1; ; page++)
        {
            var json = await request($"todos?state=pending&per_page={ApiPageSize}&page={page}");
            if (json is null) return null;
            var rows = ParseRows(json, ParseTodoCandidate, ApiPageSize);
            foreach (var candidate in rows)
                if (candidate.ProjectId is int id && projects.TryGetValue(id, out var project))
                    todos.Add(candidate.Todo with { Project = project.Path });
            if (todos.Count >= MaxItems || rows.Count < ApiPageSize || page >= MaxGlobalPages)
                return todos.Take(MaxItems).ToArray();
        }
    }

    private static JsonElement Nested(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : default;

    private static string? Text(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Number(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;

    private static bool Bool(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.True;

    private static async Task<string> GetApi(string endpoint, CancellationToken ct)
    {
        var executable = ToolProcess.Find("glab");
        if (executable is null) throw new GitLabCliMissingException();

        var start = new ProcessStartInfo(executable);
        foreach (var argument in new[] { "api", "--hostname", Host, "--method", "GET", endpoint })
            start.ArgumentList.Add(argument);

        var result = await ToolProcess.RunAsync(start, TimeSpan.FromSeconds(20), ct);
        if (result.ExitCode != 0) throw new GitLabRequestException(RequestError, "glab-exit");
        return result.Output;
    }

    private sealed class GitLabCliMissingException : Exception { }

    private sealed class GitLabRequestException(string message, string code) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
