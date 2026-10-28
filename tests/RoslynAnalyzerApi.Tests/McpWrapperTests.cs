using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace RoslynAnalyzerApi.Tests;

/// <summary>
/// End to end, as OpenHands will use it: the API and the MCP wrapper run as separate processes on
/// real ports, and the official MCP client talks to the wrapper over Streamable HTTP. The wrapper
/// maps the agent's container path (/workspace/fixture) to the host fixture directory.
/// </summary>
public sealed class McpFixture : IAsyncLifetime
{
    public const string AgentRoot = "/workspace/fixture";
    public const string RunId = "mcp-test-run";

    private readonly StringBuilder _apiOutput = new();
    private readonly StringBuilder _mcpOutput = new();
    private Process? _api;
    private Process? _mcp;

    public string FixtureDir { get; } = TestPaths.CopyFixtureToTemp();
    public string CallLog => Path.Combine(FixtureDir, "tool-calls.jsonl");
    public McpClient Client { get; private set; } = null!;
    public string ApiBaseUrl { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var apiPort = RealProcessTests.FreePort();
        ApiBaseUrl = $"http://127.0.0.1:{apiPort}";
        _api = RealProcessTests.StartApi(apiPort, Path.Combine(FixtureDir, "Fixture.sln"), CallLog, _apiOutput);
        using (var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{apiPort}") })
            await RealProcessTests.WaitForReadyAsync(http, _api, _apiOutput);

        var mcpPort = RealProcessTests.FreePort();
        _mcp = StartMcp(mcpPort, $"http://127.0.0.1:{apiPort}", _mcpOutput,
            "--RoslynApi:RunId", RunId, "--PathMap:Agent", AgentRoot, "--PathMap:Host", FixtureDir);
        Client = await ConnectAsync(mcpPort, _mcp, _mcpOutput);
    }

    internal static Process StartMcp(int port, string apiBaseUrl, StringBuilder output, params string[] extraArgs)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var dir = Path.Combine(TestPaths.RepoRoot, "mcp", "RoslynAnalyzerMcp", "bin", configuration, "net8.0");
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { Path.Combine(dir, "RoslynAnalyzerMcp.dll"), "--urls", $"http://127.0.0.1:{port}", "--RoslynApi:BaseUrl", apiBaseUrl }.Concat(extraArgs))
            psi.ArgumentList.Add(arg);
        var process = Process.Start(psi)!;
        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    internal static async Task<McpClient> ConnectAsync(int port, Process process, StringBuilder output)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        using var probe = new HttpClient();
        while (true)
        {
            Assert.False(process.HasExited, $"MCP wrapper exited:\n{output}");
            try
            {
                await probe.GetAsync($"http://127.0.0.1:{port}/");
                break;
            }
            catch (HttpRequestException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
            }
        }
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri($"http://127.0.0.1:{port}/mcp") });
        return await McpClient.CreateAsync(transport);
    }

    public async Task DisposeAsync()
    {
        if (Client is not null)
            await Client.DisposeAsync();
        foreach (var p in new[] { _mcp, _api })
        {
            if (p is { HasExited: false })
                p.Kill(entireProcessTree: true);
            p?.Dispose();
        }
        TestPaths.TryDelete(FixtureDir);
    }
}

public class McpWrapperTests(McpFixture mcp) : IClassFixture<McpFixture>
{
    private const string Greeter = McpFixture.AgentRoot + "/App/FriendlyGreeter.cs";

    [Fact]
    public async Task Lists_one_described_tool_per_endpoint()
    {
        var tools = await mcp.Client.ListToolsAsync();

        Assert.Equal(
            ["roslyn_analyze_code", "roslyn_analyze_deep", "roslyn_analyze_file", "roslyn_analyze_method", "roslyn_diagnostics", "roslyn_health", "roslyn_reload"],
            tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.True(t.Description.Length > 100, $"{t.Name} needs a real description"));

        var file = tools.Single(t => t.Name == "roslyn_analyze_file");
        Assert.Equal(["filePath"], file.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Agent_file_documents_every_tool_and_parameter()
    {
        var agentFile = await File.ReadAllTextAsync(Path.Combine(TestPaths.RepoRoot, "agent", "AGENTS.md"));
        var tools = await mcp.Client.ListToolsAsync();

        foreach (var tool in tools)
        {
            var heading = $"### `{tool.Name}`";
            var start = agentFile.IndexOf(heading, StringComparison.Ordinal);
            Assert.True(start >= 0, $"AGENTS.md has no section for {tool.Name}");
            var end = agentFile.IndexOf("\n### ", start + heading.Length, StringComparison.Ordinal);
            var section = end < 0 ? agentFile[start..] : agentFile[start..end];

            foreach (var parameter in tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name))
                Assert.True(section.Contains($"| `{parameter}` |"), $"AGENTS.md section {tool.Name} doesn't document parameter '{parameter}'");
        }
    }

    [Fact]
    public async Task Health_reports_ready_with_paths_in_the_agents_view()
    {
        var health = await CallAsync("roslyn_health");

        Assert.Equal("ready", health.GetProperty("status").GetString());
        Assert.Equal(McpFixture.AgentRoot + "/Fixture.sln", health.GetProperty("solutionPath").GetString());
    }

    [Fact]
    public async Task Analyze_file_accepts_container_and_relative_paths_and_returns_resolved_calls()
    {
        foreach (var path in new[] { Greeter, "App/FriendlyGreeter.cs" })
        {
            var (file, text) = await CallRawAsync("roslyn_analyze_file", new() { ["filePath"] = path });

            Assert.Equal(Greeter, file.GetProperty("filePath").GetString());
            var greet = file.GetProperty("methods").EnumerateArray().Single(m => m.GetProperty("name").GetString() == "Greet");
            Assert.Contains("StringExtensions.Shout(string)", greet.GetProperty("calls").EnumerateArray().Select(c => c.GetString()));
            // The agent never sees host paths.
            Assert.DoesNotContain(mcp.FixtureDir, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Analyze_method_and_deep_work_through_the_wrapper()
    {
        var method = await CallAsync("roslyn_analyze_method", new() { ["filePath"] = Greeter, ["methodName"] = "Greet", ["includeSource"] = false });
        var callers = method.GetProperty("matches")[0].GetProperty("callers").EnumerateArray().Select(c => c.GetProperty("symbol").GetString());
        Assert.Contains("Runner.Run(IGreeter)", callers);

        var deep = await CallAsync("roslyn_analyze_deep", new() { ["filePath"] = "Core/Formatter.cs", ["includeCallGraph"] = false, ["includeDependencies"] = false });
        var impl = deep.GetProperty("implementations").EnumerateArray()
            .Single(i => i.GetProperty("relation").GetString() == "implementedBy" && i.GetProperty("symbol").GetString() == "IGreeter");
        Assert.Equal(Greeter, impl.GetProperty("filePath").GetString());
    }

    [Fact]
    public async Task Analyze_code_compiles_in_the_project_without_touching_disk()
    {
        var result = await CallAsync("roslyn_analyze_code", new()
        {
            ["code"] = "namespace App; class Probe { int x = \"s\"; }",
            ["filePath"] = McpFixture.AgentRoot + "/App/Probe.cs",
        });

        Assert.Equal("semantic-project", result.GetProperty("analysisMode").GetString());
        Assert.Contains("CS0029", result.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("id").GetString()));
        Assert.False(File.Exists(Path.Combine(mcp.FixtureDir, "App", "Probe.cs")));
    }

    [Fact]
    public async Task Reload_maps_paths_both_ways()
    {
        var reload = await CallAsync("roslyn_reload", new() { ["files"] = new[] { Greeter } });

        Assert.Equal("incremental", reload.GetProperty("mode").GetString());
        Assert.Equal([Greeter], reload.GetProperty("updated").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Api_errors_are_returned_as_tool_errors()
    {
        var result = await mcp.Client.CallToolAsync("roslyn_analyze_method",
            new Dictionary<string, object?> { ["filePath"] = Greeter, ["methodName"] = "Nope" });

        Assert.True(result.IsError);
        var text = Text(result);
        Assert.StartsWith("HTTP 404", text);
        Assert.Contains("FriendlyGreeter.Greet", text); // the error lists the available methods
    }

    [Fact]
    public async Task Calls_reach_the_api_log_tagged_with_the_run_id()
    {
        await CallAsync("roslyn_health");

        var entries = File.ReadAllLines(mcp.CallLog).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Contains(entries, e => e.GetProperty("path").GetString() == "/api/Analyze/health"
                                      && e.GetProperty("runId").GetString() == McpFixture.RunId);
    }

    [Fact]
    public async Task Unreachable_api_is_a_clear_tool_error()
    {
        var output = new StringBuilder();
        var port = RealProcessTests.FreePort();
        using var process = McpFixture.StartMcp(port, $"http://127.0.0.1:{RealProcessTests.FreePort()}", output);
        try
        {
            await using var client = await McpFixture.ConnectAsync(port, process, output);
            var result = await client.CallToolAsync("roslyn_health", new Dictionary<string, object?>());

            Assert.True(result.IsError);
            Assert.Contains("not reachable", Text(result));
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Stdio_mode_serves_the_same_tools()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var dir = Path.Combine(TestPaths.RepoRoot, "mcp", "RoslynAnalyzerMcp", "bin", configuration, "net8.0");
        var health = await mcp.Client.CallToolAsync("roslyn_health", new Dictionary<string, object?>());
        var apiUrl = JsonDocument.Parse(Text(health)).RootElement.GetProperty("status").GetString() == "ready"
            ? mcp.ApiBaseUrl
            : throw new InvalidOperationException("API not ready");

        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(dir, "RoslynAnalyzerMcp.dll"), "--stdio", "--RoslynApi:BaseUrl", apiUrl],
            WorkingDirectory = dir,
        }));

        Assert.Equal(7, (await client.ListToolsAsync()).Count);
        var result = await client.CallToolAsync("roslyn_analyze_file", new Dictionary<string, object?> { ["filePath"] = "Core/Formatter.cs" });
        Assert.True(result.IsError != true, Text(result));
        Assert.Contains("\"Format\"", Text(result));
    }

    private async Task<JsonElement> CallAsync(string tool, Dictionary<string, object?>? args = null) =>
        (await CallRawAsync(tool, args)).Json;

    private async Task<(JsonElement Json, string Text)> CallRawAsync(string tool, Dictionary<string, object?>? args = null)
    {
        var result = await mcp.Client.CallToolAsync(tool, args ?? new Dictionary<string, object?>());
        var text = Text(result);
        Assert.True(result.IsError != true, $"{tool} failed: {text}");
        return (JsonDocument.Parse(text).RootElement.Clone(), text);
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;
}
