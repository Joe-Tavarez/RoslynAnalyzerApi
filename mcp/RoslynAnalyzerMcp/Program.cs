using ModelContextProtocol.Protocol;
using RoslynAnalyzerMcp;

// MCP wrapper for the Roslyn Analyzer API: each MCP tool forwards to one HTTP endpoint, so every
// agent call still goes through (and is logged by) the API.
//
//   dotnet run                      Streamable HTTP at http://localhost:5051/mcp (for OpenHands)
//   dotnet run -- --stdio           stdio transport (for MCP clients that launch the server)

var serverInfo = new Implementation { Name = "roslyn-analyzer", Version = "1.0.0" };

if (args.Contains("--stdio"))
{
    var builder = Host.CreateApplicationBuilder(args.Where(a => a != "--stdio").ToArray());
    // stdout carries the protocol; logs must go to stderr.
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    AddRoslynClient(builder.Services, builder.Configuration);
    builder.Services.AddMcpServer(o => o.ServerInfo = serverInfo)
        .WithStdioServerTransport()
        .WithTools<RoslynTools>();
    await builder.Build().RunAsync();
}
else
{
    var builder = WebApplication.CreateBuilder(args);
    AddRoslynClient(builder.Services, builder.Configuration);
    builder.Services.AddMcpServer(o => o.ServerInfo = serverInfo)
        .WithHttpTransport(o => o.Stateless = true)
        .WithTools<RoslynTools>();

    var app = builder.Build();
    app.MapMcp("/mcp");
    app.MapGet("/", () => "Roslyn Analyzer MCP server: POST MCP requests to /mcp");
    await app.RunAsync();
}

static void AddRoslynClient(IServiceCollection services, IConfiguration config)
{
    services.AddSingleton<PathMapper>();
    services.AddHttpClient<RoslynApiClient>(http =>
    {
        http.BaseAddress = new Uri(config["RoslynApi:BaseUrl"] ?? "http://localhost:5050");
        // /reload of a large solution can take minutes; the API has its own load timeout.
        http.Timeout = TimeSpan.FromSeconds(config.GetValue("RoslynApi:TimeoutSeconds", 1200));
    });
}
