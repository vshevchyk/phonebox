using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The agent's memory stays flat: no regular poll puts objects on the large object heap (≥ 85,000 bytes), and the
/// runtime uses the workstation GC, which gives freed memory back instead of holding a heap per core.
/// </summary>
public sealed class MemoryChurnTests : IDisposable
{
    private const int LargeObjectBytes = 85_000;
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-churn-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>An Apple-silicon accelerator entry as ioreg prints it, with its ~42 K-character legend line.</summary>
    private static string AppleSiliconIoreg()
    {
        var legend = "{\"IOReportChannels\"=(" + string.Join(",", Enumerable.Range(0, 1600).Select(i => $"({i},6442450945,\"Ch {i}\")")) + ")}";
        return "+-o AGXAcceleratorG14X  <class AGXAcceleratorG14X, id 0x10000039e, registered, matched, active, busy 0 (0 ms), retain 28>\n"
            + "    {\n"
            + "      \"IOClass\" = \"AGXAcceleratorG14X\"\n"
            + "      \"IOReportLegend\" = (" + legend + ")\n"
            + "      \"model\" = \"Apple M2 Pro\"\n"
            + "      \"PerformanceStatistics\" = {\"Device Utilization %\"=37,\"Alloc system memory\"=2147483648,\"Renderer Utilization %\"=30}\n"
            + "    }\n";
    }

    [Fact]
    public async Task IoregReadingDropsTheLegendAndStaysOffTheLargeObjectHeap()
    {
        var raw = AppleSiliconIoreg();
        Assert.True(raw.Length * 2 > LargeObjectBytes); // the raw output alone used to be a large object

        var text = await SystemMonitor.ReadIoregAsync(new StringReader(raw), CancellationToken.None);

        Assert.DoesNotContain("IOReportLegend", text);
        Assert.True(text.Length * 2 < LargeObjectBytes);
        Assert.Equal(raw.Replace(raw.Split('\n')[3] + "\n", ""), text); // every other line kept as it was
        var gpu = Assert.Single(SystemMonitor.ParseAppleGpus(text, 16.0 * 1024 * 1024 * 1024));
        Assert.Equal(37, gpu.Util);
        Assert.Equal(2.0, gpu.VramUsed);
    }

    [Fact]
    public async Task IoregReadingKeepsTextWithoutALegendUnchanged()
    {
        const string text = "+-o Root  <class IORegistryEntry>\n  | {\n  |   \"IOReportLegendPublic\" = Yes\n  |   \"x\" = 1\n  | }\nno newline";
        Assert.Equal(text, await SystemMonitor.ReadIoregAsync(new StringReader(text), CancellationToken.None));
    }

    /// <summary>A 30 s poll over an idle Codex log read its last 1 MB twice each time; now it reads only after a change.</summary>
    [Fact]
    public void UnchangedCodexLogIsNotReadAgain()
    {
        var dir = Path.Combine(_root, "2026", "12", "07");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "rollout-2026-12-07T10-00-00-test.jsonl");
        string Reading(int percent) =>
            """{"timestamp":"2026-12-07T10:00:00Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":"""
            + percent + ""","window_minutes":300,"resets_at":4102444800}}}}""";
        File.WriteAllText(path, new string(' ', 900_000) + "\n" + Reading(10) + "\n");
        var agent = new QuotaMonitor(NullLogger<QuotaMonitor>.Instance) { CodexSessionsRoot = _root };

        agent.CodexTick();
        var first = Assert.Single(agent.Snapshot(), p => p.Id == "codex");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 50; i++) agent.CodexTick();
        var perTick = (GC.GetAllocatedBytesForCurrentThread() - before) / 50;

        Assert.Same(first, Assert.Single(agent.Snapshot(), p => p.Id == "codex"));
        Assert.True(perTick < LargeObjectBytes, $"{perTick} bytes per idle tick");

        File.AppendAllText(path, Reading(55) + "\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        agent.CodexTick();
        Assert.Equal(55, Assert.Single(agent.Snapshot(), p => p.Id == "codex").Limits[0].Percent);
    }

    [Fact]
    public void AgentRunsOnTheWorkstationGc()
    {
        var config = Path.Combine(AppContext.BaseDirectory, "PhoneBoxAgent.runtimeconfig.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(config));
        var options = doc.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");
        Assert.False(options.GetProperty("System.GC.Server").GetBoolean());
        Assert.Equal(5, options.GetProperty("System.GC.ConserveMemory").GetInt32());
    }
}
