using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Tests;

/// <summary>
/// Repository layouts found in the SWE-Sharp-Bench load check. Each test builds a variant of
/// tests/Fixture in a temp directory and loads it into one shared in-process API.
/// </summary>
public class WorkspaceSetupTests(ApiFactory factory) : IClassFixture<ApiFactory>, IDisposable
{
    private readonly HttpClient _client = CreateClient(factory);
    private readonly List<string> _tempDirs = [];

    private static HttpClient CreateClient(ApiFactory factory)
    {
        var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(5);
        return client;
    }

    [Fact]
    public async Task Repo_root_relative_paths_work_when_the_solution_is_in_a_subfolder()
    {
        // spectre.console layout: <repo>/.git and <repo>/src/Spectre.Console.sln.
        var repo = NewTempDir();
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var src = Path.Combine(repo, "src");
        TestPaths.CopyFixtureTo(src);

        await LoadAsync(Path.Combine(src, "Fixture.sln"));

        foreach (var path in new[] { "src/App/FriendlyGreeter.cs", "App/FriendlyGreeter.cs" })
        {
            var response = await _client.PostAsJsonAsync("/api/Analyze/file", new { filePath = path });
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var file = await response.Content.ReadFromJsonAsync<FileAnalysisResult>(TestPaths.Json);
            Assert.Equal(Path.Combine(src, "App", "FriendlyGreeter.cs"), file!.FilePath);
        }
    }

    [Fact]
    public async Task Restore_uses_the_repos_own_global_json()
    {
        // efcore pins its SDK in global.json; restore must run where that file applies, not in the
        // API's working directory (which has its own global.json pinning SDK 8).
        var dir = Track(TestPaths.CopyFixtureToTemp());
        await File.WriteAllTextAsync(Path.Combine(dir, "global.json"),
            """{ "sdk": { "version": "99.0.100", "rollForward": "disable" } }""");

        await _client.PostAsJsonAsync("/api/Analyze/reload", new { path = Path.Combine(dir, "Fixture.sln"), restore = true });
        var health = await HealthAsync();

        Assert.Contains(health.WorkspaceDiagnostics, d => d.Message.StartsWith("dotnet restore exited") && d.Message.Contains("99.0.100"));
    }

    [Fact]
    public async Task Artifacts_output_layout_is_not_reported_as_unrestored()
    {
        // Polly/ImageSharp layout: project.assets.json lives under artifacts/obj/<Project>/.
        var dir = Track(TestPaths.CopyFixtureToTemp());
        await File.WriteAllTextAsync(Path.Combine(dir, "Directory.Build.props"),
            "<Project><PropertyGroup><UseArtifactsOutput>true</UseArtifactsOutput></PropertyGroup></Project>");

        var load = await LoadAsync(Path.Combine(dir, "Fixture.sln"));

        Assert.True(File.Exists(Path.Combine(dir, "artifacts", "obj", "Core", "project.assets.json")), "layout not applied");
        Assert.False(Directory.Exists(Path.Combine(dir, "Core", "obj")), "layout not applied");
        Assert.True(load.Warnings.Count == 0, string.Join(" | ", load.Warnings));
    }

    [Fact]
    public async Task Non_csharp_projects_are_skipped_not_failures()
    {
        // moq/BenchmarkDotNet contain F#/VB projects; MSBuildWorkspace can't load them in a C# host.
        var dir = Track(TestPaths.CopyFixtureToTemp());
        var vb = Path.Combine(dir, "VbLib");
        Directory.CreateDirectory(vb);
        await File.WriteAllTextAsync(Path.Combine(vb, "VbLib.vbproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(vb, "Lib.vb"), "Public Class Lib\nEnd Class\n");
        RunDotnet(dir, "sln", "Fixture.sln", "add", Path.Combine("VbLib", "VbLib.vbproj"));

        var load = await LoadAsync(Path.Combine(dir, "Fixture.sln"));

        Assert.Equal(2, load.ProjectCount);
        Assert.Equal(0, load.WorkspaceDiagnosticCount);
        Assert.Contains(load.SkippedProjects, s => s.Contains("VbLib.vbproj"));
    }

    [Fact]
    public async Task Solution_filters_load_only_their_projects()
    {
        // Avalonia ships Avalonia.Desktop.slnf to avoid mobile/browser workloads.
        var dir = Track(TestPaths.CopyFixtureToTemp());
        await File.WriteAllTextAsync(Path.Combine(dir, "Core.slnf"),
            """{ "solution": { "path": "Fixture.sln", "projects": [ "Core\\Core.csproj" ] } }""");

        var load = await LoadAsync(Path.Combine(dir, "Core.slnf"));
        var health = await HealthAsync();

        Assert.Equal(["Core"], health.Projects.Select(p => p.Name));
        Assert.Equal(0, load.WorkspaceDiagnosticCount);
    }

    [Fact]
    public async Task Empty_target_framework_entry_does_not_leave_an_empty_project()
    {
        // serilog on Linux: <TargetFrameworks>$(TargetFrameworks);net8.0;...</TargetFrameworks> with an
        // empty prefix. The leading ';' gives an extra TFM-less evaluation that loads as a project
        // with 0 documents and shows up in /health warnings. It must be dropped; Core(net8.0) stays.
        var dir = Track(TestPaths.CopyFixtureToTemp());
        var csproj = Path.Combine(dir, "Core", "Core.csproj");
        var xml = await File.ReadAllTextAsync(csproj);
        await File.WriteAllTextAsync(csproj, xml.Replace(
            "<TargetFramework>net8.0</TargetFramework>",
            "<TargetFrameworks>$(TargetFrameworks);net8.0;net8.0-windows</TargetFrameworks><EnableWindowsTargeting>true</EnableWindowsTargeting>"));

        await LoadAsync(Path.Combine(dir, "Fixture.sln"));
        var health = await HealthAsync();

        Assert.DoesNotContain(health.Projects, p => p.DocumentCount == 0);
        Assert.DoesNotContain(health.Warnings, w => w.Contains("0 documents"));
        Assert.Contains(health.Projects, p => p.Name == "Core(net8.0)" && p.DocumentCount > 0);
        Assert.DoesNotContain(health.WorkspaceDiagnostics, d => d.Message.Contains("does not contain 'Compile' target"));

        // Analyses still work against the real per-framework project.
        var response = await _client.PostAsJsonAsync("/api/Analyze/file", new { filePath = "Core/Formatter.cs" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<ReloadResponse> LoadAsync(string path)
    {
        var response = await _client.PostAsJsonAsync("/api/Analyze/reload", new { path, restore = true });
        response.EnsureSuccessStatusCode();
        var load = (await response.Content.ReadFromJsonAsync<ReloadResponse>(TestPaths.Json))!;
        Assert.True(load.Success, $"load failed: {load.Error}; {string.Join(" | ", load.WorkspaceDiagnostics.Select(d => d.Message))}");
        return load;
    }

    private async Task<HealthResponse> HealthAsync() =>
        (await _client.GetFromJsonAsync<HealthResponse>("/api/Analyze/health", TestPaths.Json))!;

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "roslyn-repo-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return Track(dir);
    }

    private string Track(string dir)
    {
        _tempDirs.Add(dir);
        return dir;
    }

    private static void RunDotnet(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"dotnet {string.Join(' ', args)} failed: {output}");
    }

    public void Dispose()
    {
        _client.Dispose();
        foreach (var dir in _tempDirs)
            TestPaths.TryDelete(dir);
    }
}
