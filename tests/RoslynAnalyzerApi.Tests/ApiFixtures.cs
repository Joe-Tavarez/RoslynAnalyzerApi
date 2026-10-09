using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Tests;

/// <summary>Hosts the API in-process (no port, nothing left running) with no workspace loaded.</summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    protected virtual Dictionary<string, string?> Settings => new()
    {
        ["Roslyn:SolutionPath"] = "",
        ["Roslyn:CallLogPath"] = "",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(Settings));
}

/// <summary>API with a 5-second load timeout.</summary>
public class ShortTimeoutApiFactory : ApiFactory
{
    protected override Dictionary<string, string?> Settings =>
        new(base.Settings) { ["Roslyn:LoadTimeoutSeconds"] = "5" };
}

public static class TestPaths
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static string RepoRoot { get; } = FindRepoRoot();

    /// <summary>
    /// Copies tests/Fixture (without bin/obj) to a new temp directory so tests can edit files
    /// on disk without touching the repository.
    /// Fixture: Core (IGreeter, Formatter.Format overloads, StringExtensions.Shout, OrderService)
    /// and App (FriendlyGreeter, Runner), with App referencing Core.
    /// </summary>
    public static string CopyFixtureToTemp() =>
        CopyFixtureTo(Path.Combine(Path.GetTempPath(), "roslyn-fixture-" + Guid.NewGuid().ToString("N")[..8]));

    public static string CopyFixtureTo(string destination)
    {
        CopyDirectory(Path.Combine(RepoRoot, "tests", "Fixture"), destination);
        return destination;
    }

    public static void TryDelete(string directory)
    {
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RoslynAnalyzerApi.csproj")))
                return dir.FullName;
        }
        throw new InvalidOperationException("Could not find RoslynAnalyzerApi.csproj above " + AppContext.BaseDirectory);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (name is "bin" or "obj")
                continue;
            CopyDirectory(dir, Path.Combine(destination, name));
        }
    }
}

/// <summary>One in-process API instance per test class, loaded with a private copy of the fixture.</summary>
public sealed class LoadedApiFixture : IAsyncLifetime
{
    public static JsonSerializerOptions Json => TestPaths.Json;

    private readonly ApiFactory _factory = new();

    public HttpClient Client { get; private set; } = null!;
    public string FixtureDir { get; } = TestPaths.CopyFixtureToTemp();
    public ReloadResponse InitialLoad { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Client = _factory.CreateClient();
        Client.Timeout = TimeSpan.FromMinutes(5);

        var response = await Client.PostAsJsonAsync("/api/Analyze/reload",
            new { path = Path.Combine(FixtureDir, "Fixture.sln"), restore = true });
        response.EnsureSuccessStatusCode();
        InitialLoad = (await response.Content.ReadFromJsonAsync<ReloadResponse>(Json))!;
    }

    public async Task<T> PostAsync<T>(string endpoint, object body)
    {
        var response = await Client.PostAsJsonAsync($"/api/Analyze/{endpoint}", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{endpoint} returned {(int)response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<T>(text, Json)!;
    }

    public int LineOf(string relativeFile, string text)
    {
        var lines = File.ReadAllLines(Path.Combine(FixtureDir, relativeFile));
        var index = Array.FindIndex(lines, l => l.Contains(text, StringComparison.Ordinal));
        Assert.True(index >= 0, $"'{text}' not found in {relativeFile}");
        return index + 1;
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
        TestPaths.TryDelete(FixtureDir);
    }
}
