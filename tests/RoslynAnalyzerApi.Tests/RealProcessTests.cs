using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Tests;

/// <summary>
/// Launches the built API as a separate `dotnet RoslynAnalyzerApi.dll` process on a real port —
/// the way it runs in a benchmark container — loads the fixture via --solution at startup, and
/// talks to it over HTTP. Covers what the in-process tests can't: real Kestrel, command-line
/// configuration, background startup load, and the JSONL call log.
/// </summary>
public class RealProcessTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task Api_runs_as_a_real_process_and_answers_over_http()
    {
        var fixtureDir = TestPaths.CopyFixtureToTemp();
        var callLog = Path.Combine(fixtureDir, "tool-calls.jsonl");
        var port = FreePort();
        var output = new StringBuilder();
        using var process = StartApi(port, Path.Combine(fixtureDir, "Fixture.sln"), callLog, output);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromMinutes(2) };

        try
        {
            // The startup load runs in the background: health must go loading -> ready on its own.
            var health = await WaitForReadyAsync(client, process, output);
            Assert.Equal(2, health.ProjectCount);
            Assert.Equal(0, health.WorkspaceDiagnosticCount);

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/swagger/index.html")).StatusCode);

            var fileResponse = await client.PostAsJsonAsync("/api/Analyze/file", new { filePath = "App/FriendlyGreeter.cs" });
            Assert.Equal(HttpStatusCode.OK, fileResponse.StatusCode);
            var file = (await fileResponse.Content.ReadFromJsonAsync<FileAnalysisResult>(TestPaths.Json))!;
            Assert.Contains("StringExtensions.Shout(string)", file.Methods.Single(m => m.Name == "Greet").Calls);

            var missing = await client.PostAsJsonAsync("/api/Analyze/file", new { filePath = "App/Nope.cs" });
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            // Every /api call is logged as one JSON line, including failures, tagged with X-Run-Id or Roslyn:RunId.
            var entries = File.ReadAllLines(callLog).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            var fileCalls = entries.Where(e => e.GetProperty("path").GetString() == "/api/Analyze/file").ToList();
            Assert.Equal([200, 404], fileCalls.Select(e => e.GetProperty("status").GetInt32()));
            Assert.All(entries, e => Assert.Equal("real-process-test", e.GetProperty("runId").GetString()));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            TestPaths.TryDelete(fixtureDir);
        }
    }

    internal static Process StartApi(int port, string solution, string callLog, StringBuilder output)
    {
        // Run the API's own build output (built by the project reference) with the same configuration.
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;   // bin/<Configuration>/net8.0
        var apiDir = Path.Combine(TestPaths.RepoRoot, "bin", configuration, "net8.0");
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

        var psi = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = apiDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[]
                 {
                     Path.Combine(apiDir, "RoslynAnalyzerApi.dll"),
                     "--urls", $"http://127.0.0.1:{port}",
                     "--solution", solution,
                     "--Roslyn:RestoreOnLoad", "true",
                     "--Roslyn:CallLogPath", callLog,
                     "--Roslyn:RunId", "real-process-test",
                 })
        {
            psi.ArgumentList.Add(arg);
        }

        var process = Process.Start(psi)!;
        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    internal static async Task<HealthResponse> WaitForReadyAsync(HttpClient client, Process process, StringBuilder output)
    {
        var deadline = DateTime.UtcNow + StartupTimeout;
        var sawStatus = new List<string>();
        while (DateTime.UtcNow < deadline)
        {
            Assert.False(process.HasExited, $"API exited with code {(process.HasExited ? process.ExitCode : 0)}:\n{output}");
            try
            {
                var health = (await client.GetFromJsonAsync<HealthResponse>("/api/Analyze/health", TestPaths.Json))!;
                if (sawStatus.LastOrDefault() != health.Status)
                    sawStatus.Add(health.Status);
                if (health.Status == "ready")
                    return health;
                Assert.NotEqual("failed", health.Status);
            }
            catch (HttpRequestException)
            {
                // Server not listening yet.
            }
            await Task.Delay(250);
        }
        throw new TimeoutException($"API not ready after {StartupTimeout} (statuses: {string.Join(" -> ", sawStatus)}):\n{output}");
    }

    internal static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
