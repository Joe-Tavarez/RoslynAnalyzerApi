using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Tests;

/// <summary>Behavior before any workspace is loaded, plus the Swagger page.</summary>
public class ServiceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Health_reports_no_workspace_before_load()
    {
        var health = await _client.GetFromJsonAsync<HealthResponse>("/api/Analyze/health", LoadedApiFixture.Json);

        Assert.Equal("no workspace loaded", health!.Status);
    }

    [Fact]
    public async Task Analysis_returns_503_until_a_workspace_is_loaded()
    {
        var response = await _client.PostAsJsonAsync("/api/Analyze/file", new { filePath = "Any.cs" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Code_endpoint_still_works_without_a_workspace()
    {
        var response = await _client.PostAsJsonAsync("/api/Analyze/code", new { code = "class A { int F(int x) => x > 0 && x < 9 ? 1 : 0; }" });
        var result = await response.Content.ReadFromJsonAsync<FileAnalysisResult>(LoadedApiFixture.Json);

        Assert.Equal("semantic-framework-only", result!.AnalysisMode);
        Assert.Equal(3, result.Methods.Single().CyclomaticComplexity);
    }

    [Fact]
    public async Task Swagger_documents_all_seven_endpoints()
    {
        var json = await _client.GetStringAsync("/swagger/v1/swagger.json");
        var paths = JsonDocument.Parse(json).RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();

        Assert.Equal(
            ["/api/Analyze/code", "/api/Analyze/deep", "/api/Analyze/diagnostics", "/api/Analyze/file", "/api/Analyze/health", "/api/Analyze/method", "/api/Analyze/reload"],
            paths.Order());
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/swagger/index.html")).StatusCode);
    }
}
