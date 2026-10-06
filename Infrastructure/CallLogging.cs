using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RoslynAnalyzerApi.Infrastructure;

public sealed record CallLogEntry(
    DateTimeOffset Timestamp,
    string? RunId,
    string Method,
    string Path,
    int Status,
    bool Success,
    long LatencyMs,
    int RequestBytes,
    string? Request,
    string? Error);

/// <summary>
/// Appends one JSON line per API call (tool, args, latency, outcome) so the ablation can report
/// tool-call counts and failure rates alongside resolve rate. Disable with Roslyn:CallLogPath = "".
/// Tag calls with an X-Run-Id header (or Roslyn:RunId) to attribute them to a benchmark instance.
/// </summary>
public sealed class CallLog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _lock = new();
    private readonly string? _path;

    public CallLog(IConfiguration config, IHostEnvironment env)
    {
        var configured = config["Roslyn:CallLogPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            _path = Path.IsPathRooted(configured) ? configured : Path.Combine(env.ContentRootPath, configured);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        }
        DefaultRunId = string.IsNullOrWhiteSpace(config["Roslyn:RunId"]) ? null : config["Roslyn:RunId"];
    }

    public string? DefaultRunId { get; }

    public void Write(CallLogEntry entry)
    {
        if (_path is null)
            return;
        var line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;
        lock (_lock)
            File.AppendAllText(_path, line);
    }
}

public sealed class CallLoggingMiddleware(RequestDelegate next, CallLog log, ILogger<CallLoggingMiddleware> logger)
{
    private const int MaxLoggedBodyChars = 4000;

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api"))
        {
            await next(ctx);
            return;
        }

        string? body = null;
        if (ctx.Request.ContentLength is > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
        {
            ctx.Request.EnableBuffering();
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8, leaveOpen: true);
            body = await reader.ReadToEndAsync();
            ctx.Request.Body.Position = 0;
        }

        var sw = Stopwatch.StartNew();
        Exception? failure = null;
        try
        {
            await next(ctx);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            sw.Stop();
            var status = failure is null ? ctx.Response.StatusCode : StatusCodes.Status500InternalServerError;
            var entry = new CallLogEntry(
                DateTimeOffset.UtcNow,
                ctx.Request.Headers["X-Run-Id"].FirstOrDefault() ?? log.DefaultRunId,
                ctx.Request.Method,
                ctx.Request.Path,
                status,
                status < 400,
                sw.ElapsedMilliseconds,
                body?.Length ?? 0,
                body is { Length: > MaxLoggedBodyChars } ? body[..MaxLoggedBodyChars] + "…" : body,
                failure?.Message);
            try
            {
                log.Write(entry);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Could not write call log entry");
            }
        }
    }
}
