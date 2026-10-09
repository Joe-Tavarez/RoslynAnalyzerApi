using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;

namespace RoslynAnalyzerMcp;

/// <summary>Forwards a tool call to the Roslyn Analyzer API and turns the response into an MCP result.</summary>
public sealed class RoslynApiClient(HttpClient http, PathMapper paths, IConfiguration config, ILogger<RoslynApiClient> logger)
{
    private static readonly JsonSerializerOptions BodyJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public Task<CallToolResult> GetAsync(string endpoint, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, $"api/Analyze/{endpoint}"), ct);

    public Task<CallToolResult> PostAsync(string endpoint, object body, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, $"api/Analyze/{endpoint}")
        {
            Content = JsonContent.Create(body, options: BodyJson),
        }, ct);

    private async Task<CallToolResult> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // Tags the API's call log so ablation metrics can be grouped per benchmark instance.
        if (config["RoslynApi:RunId"] is { Length: > 0 } runId)
            request.Headers.Add("X-Run-Id", runId);

        using (request)
        {
            try
            {
                using var response = await http.SendAsync(request, ct);
                var text = paths.ToAgent(await response.Content.ReadAsStringAsync(ct));
                return response.IsSuccessStatusCode
                    ? Result(text, isError: false)
                    : Result($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {text}", isError: true);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Roslyn API unreachable at {BaseAddress}", http.BaseAddress);
                return Result(
                    $"The Roslyn Analyzer API is not reachable at {http.BaseAddress} ({ex.Message}). " +
                    "It must be running before these tools can be used.", isError: true);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return Result($"The Roslyn Analyzer API did not respond within {http.Timeout.TotalSeconds:0}s.", isError: true);
            }
        }
    }

    private static CallToolResult Result(string text, bool isError) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        IsError = isError,
    };
}
