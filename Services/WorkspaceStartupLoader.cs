namespace RoslynAnalyzerApi.Services;

/// <summary>
/// Loads Roslyn:SolutionPath (or --solution) in the background so the HTTP server comes up
/// immediately; /health reports "loading" until it finishes.
/// </summary>
public sealed class WorkspaceStartupLoader(RoslynWorkspaceService workspace, ILogger<WorkspaceStartupLoader> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var path = workspace.ConfiguredPath;
        if (path is null)
        {
            logger.LogInformation("No Roslyn:SolutionPath configured; waiting for POST /api/Analyze/reload.");
            return;
        }

        await Task.Yield();
        await workspace.LoadAsync(path, workspace.RestoreOnLoadDefault, stoppingToken);
    }
}
