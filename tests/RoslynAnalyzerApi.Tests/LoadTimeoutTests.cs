using System.Diagnostics;
using System.Net.Http.Json;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Tests;

/// <summary>Runs alone: on timeout the API kills build hosts it started during that load, and in a
/// shared test process that would include build hosts of tests running in parallel.</summary>
[CollectionDefinition(nameof(LoadTimeoutCollection), DisableParallelization = true)]
public class LoadTimeoutCollection;

/// <summary>
/// Avalonia's design-time build hung forever (a TaskHostFactory task whose host never starts).
/// A blocked load must fail within Roslyn:LoadTimeoutSeconds, stop the blocked build host, and
/// leave the API usable.
/// </summary>
[Collection(nameof(LoadTimeoutCollection))]
public class LoadTimeoutTests(ShortTimeoutApiFactory factory) : IClassFixture<ShortTimeoutApiFactory>, IDisposable
{
    private readonly HttpClient _client = factory.CreateClient();
    private readonly List<string> _tempDirs = [];

    [Fact]
    public async Task Blocked_design_time_build_fails_after_the_timeout_and_the_api_recovers()
    {
        var hanging = Track(TestPaths.CopyFixtureToTemp());
        // Runs during the design-time build (BeforeTargets=CoreCompile) and blocks for ~2 minutes.
        await File.WriteAllTextAsync(Path.Combine(hanging, "Directory.Build.targets"),
            """
            <Project>
              <Target Name="BlockDesignTimeBuild" BeforeTargets="CoreCompile">
                <Exec Command="ping -n 120 127.0.0.1 &gt; nul" />
              </Target>
            </Project>
            """);

        var sw = Stopwatch.StartNew();
        var blocked = await ReloadAsync(Path.Combine(hanging, "Fixture.sln"));
        sw.Stop();

        Assert.False(blocked.Success);
        Assert.Equal("failed", blocked.Status);
        Assert.Contains("did not finish within 5s", blocked.Error);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"took {sw.Elapsed}");

        // The blocked build host and its build step (ping) were killed, not left running.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Process.GetProcessesByName("PING").Length > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(250);
        Assert.Empty(Process.GetProcessesByName("PING"));

        // The stuck build host was stopped; a normal solution loads afterwards.
        var healthy = await ReloadAsync(Path.Combine(Track(TestPaths.CopyFixtureToTemp()), "Fixture.sln"));
        Assert.True(healthy.Success, healthy.Error);
        Assert.Equal(2, healthy.ProjectCount);
    }

    private async Task<ReloadResponse> ReloadAsync(string path)
    {
        var response = await _client.PostAsJsonAsync("/api/Analyze/reload", new { path, restore = true });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ReloadResponse>(TestPaths.Json))!;
    }

    private string Track(string dir)
    {
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        _client.Dispose();
        foreach (var dir in _tempDirs)
            TestPaths.TryDelete(dir);
    }
}
