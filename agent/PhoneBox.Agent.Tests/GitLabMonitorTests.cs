using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class GitLabMonitorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-gitlab-" + Guid.NewGuid().ToString("N"));

    public GitLabMonitorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ConfigStore Config(string type = "html", bool pageEnabled = true, bool gitlab = true)
    {
        var path = Path.Combine(_dir, "config-" + Guid.NewGuid().ToString("N") + ".json");
        var json = JsonSerializer.Serialize(new
        {
            pages = new object[]
            {
                new
                {
                    id = "p", title = "P", enabled = pageEnabled,
                    widgets = new[] { new { id = "w", type, x = 0, y = 0, w = 6, h = 4, options = new { gitlab } } }
                },
                new
                {
                    id = "q", title = "Q", enabled = true,
                    widgets = new[] { new { id = "c", type = "clock", x = 0, y = 0, w = 6, h = 4 } }
                }
            }
        });
        File.WriteAllText(path, json);
        return new ConfigStore(path);
    }

    [Theory]
    [InlineData("html", true, false)]
    [InlineData("github", true, true)]
    [InlineData("html", false, true)]
    public async Task DisabledOrNonGitLabWidgetMakesNoRequests(string type, bool pageEnabled, bool gitlab)
    {
        var calls = 0;
        var config = Config(type, pageEnabled, gitlab);
        using var monitor = new GitLabMonitor(config, NullLogger<GitLabMonitor>.Instance)
        {
            Api = (_, _) => { calls++; return Task.FromResult("[]"); }
        };

        await monitor.RefreshAsync(CancellationToken.None);

        var pageSummary = JsonSerializer.Serialize(config.Get().Pages.Select(p => new { p.Id, p.Enabled, types = p.Widgets?.Select(w => w.Type) }));
        Assert.False(monitor.Shown(), pageSummary);
        Assert.Equal(0, calls);
        Assert.Null(monitor.Snapshot());
    }

    [Fact]
    public async Task RefreshQueriesOnlyMemberProjectsAndPublishesBoundedSummaries()
    {
        var calls = new ConcurrentBag<string>();
        var unrelatedMergeRequests = JsonSerializer.Serialize(Enumerable.Range(1, 100)
            .Select(i => new { iid = i, project_id = 99, title = "Not this project", updated_at = "2026-11-30T16:00:00Z" }));
        var monitor = new GitLabMonitor(Config(), NullLogger<GitLabMonitor>.Instance)
        {
            Api = (endpoint, _) =>
            {
                calls.Add(endpoint);
                var response = endpoint.StartsWith("projects?membership=true", StringComparison.Ordinal)
                    ? """[{"id":42,"path_with_namespace":"team/app"}]"""
                    : endpoint == "merge_requests?scope=all&state=opened&order_by=updated_at&sort=desc&per_page=100&page=1"
                        ? unrelatedMergeRequests
                        : endpoint == "merge_requests?scope=all&state=opened&order_by=updated_at&sort=desc&per_page=100&page=2"
                            ? """[{"iid":12,"project_id":42,"title":"Fix build","draft":true,"author":{"username":"alice"},"references":{"full":"team/app!12"},"description":"not for the phone","web_url":"https://gitlab.indeema.com/team/app/-/merge_requests/12"}]"""
                            : endpoint.StartsWith("issues?scope=all", StringComparison.Ordinal)
                                ? """[{"iid":4,"project_id":42,"title":"Review bug","author":{"username":"bob"},"references":{"full":"team/app#4"},"description":"not for the phone"},{"iid":5,"project_id":99,"title":"Other project","references":{"full":"team/other#5"}}]"""
                                : endpoint.StartsWith("pipelines?", StringComparison.Ordinal)
                                    ? """[{"project_id":42,"status":"failed","ref":"main","updated_at":"2026-11-30T15:00:00Z"},{"project_id":99,"status":"success","ref":"other","updated_at":"2026-11-30T16:00:00Z"}]"""
                                    : endpoint.StartsWith("todos?", StringComparison.Ordinal)
                                        ? """[{"target_type":"MergeRequest","action_name":"assigned","target":{"title":"Deploy"},"project":{"id":42,"path_with_namespace":"team/app"}},{"target_type":"Issue","action_name":"mentioned","target":{"title":"Other project"},"project":{"id":99,"path_with_namespace":"team/other"}}]"""
                                        : throw new InvalidOperationException("Unexpected API endpoint: " + endpoint);
                return Task.FromResult(response);
            }
        };
        using (monitor)
        {
            await monitor.RefreshAsync(CancellationToken.None);

            var snapshot = Assert.IsType<GitLabSnapshot>(monitor.Snapshot());
            Assert.Equal(6, calls.Count);
            Assert.Contains(calls, endpoint => endpoint == "projects?membership=true&simple=true&order_by=last_activity_at&sort=desc&per_page=100&page=1");
            Assert.Contains(calls, endpoint => endpoint == "merge_requests?scope=all&state=opened&order_by=updated_at&sort=desc&per_page=100&page=1");
            Assert.Contains(calls, endpoint => endpoint == "merge_requests?scope=all&state=opened&order_by=updated_at&sort=desc&per_page=100&page=2");
            Assert.Contains(calls, endpoint => endpoint == "issues?scope=all&state=opened&order_by=updated_at&sort=desc&per_page=100&page=1");
            Assert.Contains(calls, endpoint => endpoint == "pipelines?order_by=created_at&sort=desc&per_page=100");
            Assert.Contains(calls, endpoint => endpoint == "todos?state=pending&per_page=100&page=1");
            Assert.Equal(new GitLabMergeRequest("team/app", 12, "Fix build", "alice", true), Assert.Single(snapshot.MergeRequests));
            Assert.Equal(new GitLabIssue("team/app", 4, "Review bug", "bob"), Assert.Single(snapshot.Issues));
            Assert.Equal(new GitLabPipeline("team/app", "main", "failed"), Assert.Single(snapshot.Pipelines));
            Assert.Equal(new GitLabTodo("team/app", "MergeRequest", "assigned", "Deploy"), Assert.Single(snapshot.Todos));

            var phoneData = JsonSerializer.Serialize(snapshot);
            Assert.DoesNotContain("description", phoneData, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("web_url", phoneData, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Other project", phoneData, StringComparison.Ordinal);
            Assert.Null(snapshot.Error);
        }
    }

    [Fact]
    public async Task ApiFailureIsReportedWithoutLeakingProcessError()
    {
        using var monitor = new GitLabMonitor(Config(), NullLogger<GitLabMonitor>.Instance)
        {
            Api = (_, _) => throw new IOException("PRIVATE_TOKEN=do-not-forward")
        };

        await monitor.RefreshAsync(CancellationToken.None);

        var snapshot = Assert.IsType<GitLabSnapshot>(monitor.Snapshot());
        Assert.Equal("GitLab request failed; check sign-in, read access and the connection.", snapshot.Error);
        Assert.DoesNotContain("PRIVATE_TOKEN", snapshot.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshFailureClearsPreviouslyLoadedProjectData()
    {
        var fail = false;
        using var monitor = new GitLabMonitor(Config(), NullLogger<GitLabMonitor>.Instance)
        {
            Api = (endpoint, _) =>
            {
                if (fail) throw new IOException("request failed");
                var response = endpoint.StartsWith("projects?membership=true", StringComparison.Ordinal)
                    ? """[{"id":42,"path_with_namespace":"team/app"}]"""
                    : endpoint.StartsWith("merge_requests?scope=all", StringComparison.Ordinal)
                        ? """[{"iid":12,"project_id":42,"title":"Previous membership","references":{"full":"team/app!12"},"updated_at":"2026-11-30T15:00:00Z"}]"""
                        : "[]";
                return Task.FromResult(response);
            }
        };

        await monitor.RefreshAsync(CancellationToken.None);
        Assert.Single(Assert.IsType<GitLabSnapshot>(monitor.Snapshot()).MergeRequests);

        fail = true;
        await monitor.RefreshAsync(CancellationToken.None);

        var snapshot = Assert.IsType<GitLabSnapshot>(monitor.Snapshot());
        Assert.Empty(snapshot.MergeRequests);
        Assert.NotNull(snapshot.Error);
    }

    [Fact]
    public void GitHubPollingRequiresAnEnabledGitHubWidget()
    {
        var github = new GitHubMonitor(NullLogger<GitHubMonitor>.Instance, Config(type: "github"));
        var html = new GitHubMonitor(NullLogger<GitHubMonitor>.Instance, Config());
        var disabled = new GitHubMonitor(NullLogger<GitHubMonitor>.Instance, Config(type: "github", pageEnabled: false));

        Assert.True(github.Shown());
        Assert.False(html.Shown());
        Assert.False(disabled.Shown());
    }
}
