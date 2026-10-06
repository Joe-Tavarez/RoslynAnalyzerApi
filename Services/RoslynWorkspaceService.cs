using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Services;

public enum WorkspaceState { Empty, Loading, Ready, Failed }

/// <summary>
/// Long-lived holder for the loaded solution. Reloading per request would be far too slow
/// for an agent loop, so analyses run against an immutable <see cref="Solution"/> snapshot
/// that is swapped on /reload.
/// </summary>
public sealed class RoslynWorkspaceService : IDisposable
{
    public static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private const int MaxReportedDiagnostics = 50;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<RoslynWorkspaceService> _logger;
    private readonly IConfiguration _config;

    private MSBuildWorkspace? _workspace;
    private volatile Solution? _solution;
    private volatile WorkspaceState _state = WorkspaceState.Empty;
    private string? _loadedPath;
    private string? _lastError;
    private DateTimeOffset? _loadedAt;
    private TimeSpan? _loadDuration;
    private IReadOnlyList<WorkspaceDiagnosticInfo> _diagnostics = [];
    private IReadOnlyList<string> _warnings = [];

    public RoslynWorkspaceService(ILogger<RoslynWorkspaceService> logger, IConfiguration config)
    {
        _logger = logger;
        _config = config;
    }

    public WorkspaceState State => _state;
    public bool IsLoaded => _state == WorkspaceState.Ready && _solution is not null;
    public Solution? CurrentSolution => IsLoaded ? _solution : null;
    public string? LoadedPath => _loadedPath;
    public IReadOnlyList<WorkspaceDiagnosticInfo> WorkspaceDiagnostics => _diagnostics;
    public IReadOnlyList<string> Warnings => _warnings;

    public string? ConfiguredPath =>
        NullIfEmpty(_config["Roslyn:SolutionPath"]) ?? NullIfEmpty(_config["solution"]);

    public bool RestoreOnLoadDefault => _config.GetValue("Roslyn:RestoreOnLoad", false);

    public string StatusText => _state switch
    {
        WorkspaceState.Ready => "ready",
        WorkspaceState.Loading => "loading",
        WorkspaceState.Failed => "failed",
        _ => "no workspace loaded",
    };

    public async Task<bool> LoadAsync(string solutionOrProjectPath, bool restore, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(solutionOrProjectPath);
        await _gate.WaitAsync(ct);
        try
        {
            _state = WorkspaceState.Loading;
            _solution = null;
            _loadedPath = fullPath;
            _lastError = null;

            var sw = Stopwatch.StartNew();
            var diagnostics = new List<WorkspaceDiagnosticInfo>();
            var workspace = MSBuildWorkspace.Create();
#pragma warning disable CS0618 // WorkspaceFailed is the stable API in 4.11
            workspace.WorkspaceFailed += (_, e) =>
            {
                lock (diagnostics)
                    diagnostics.Add(new WorkspaceDiagnosticInfo(e.Diagnostic.Kind.ToString(), e.Diagnostic.Message));
                _logger.LogWarning("[Roslyn] {Kind}: {Message}", e.Diagnostic.Kind, e.Diagnostic.Message);
            };
#pragma warning restore CS0618

            try
            {
                if (!File.Exists(fullPath))
                    throw new FileNotFoundException($"Solution/project not found: {fullPath}");

                if (restore)
                    await RestoreAsync(fullPath, diagnostics);

                var ext = Path.GetExtension(fullPath).ToLowerInvariant();
                var solution = ext switch
                {
                    ".sln" or ".slnx" => await workspace.OpenSolutionAsync(fullPath, cancellationToken: ct),
                    ".csproj" => (await workspace.OpenProjectAsync(fullPath, cancellationToken: ct)).Solution,
                    _ => throw new ArgumentException($"Expected a .sln or .csproj file, got '{ext}'."),
                };

                var old = _workspace;
                _workspace = workspace;
                _solution = solution;
                _state = WorkspaceState.Ready;
                old?.Dispose();
                _logger.LogInformation("Loaded {Path}: {Projects} projects in {Ms} ms",
                    fullPath, solution.ProjectIds.Count, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                workspace.Dispose();
                _workspace?.Dispose();
                _workspace = null;
                _state = WorkspaceState.Failed;
                _lastError = ex.Message;
                _logger.LogError(ex, "Failed to load {Path}", fullPath);
            }
            finally
            {
                lock (diagnostics)
                    _diagnostics = diagnostics.ToList();
                _warnings = _solution is null ? [] : ComputeWarnings(_solution);
                _loadedAt = DateTimeOffset.UtcNow;
                _loadDuration = sw.Elapsed;
            }

            return _state == WorkspaceState.Ready;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Fast path after edits: re-read the given files from disk into the current snapshot.
    /// Files that aren't part of the solution are reported — adding files needs a full reload.
    /// </summary>
    public async Task<(IReadOnlyList<string> Updated, IReadOnlyList<string> Removed, IReadOnlyList<string> NotInSolution)>
        RefreshFilesAsync(IEnumerable<string> files, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var solution = _solution ?? throw new InvalidOperationException("No workspace loaded.");
            List<string> updated = [], removed = [], notInSolution = [];

            foreach (var file in files)
            {
                var full = ResolvePath(file);
                var ids = solution.GetDocumentIdsWithFilePath(full);
                if (ids.IsEmpty)
                {
                    notInSolution.Add(full);
                }
                else if (File.Exists(full))
                {
                    var text = SourceText.From(await File.ReadAllTextAsync(full, ct));
                    foreach (var id in ids)
                        solution = solution.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
                    updated.Add(full);
                }
                else
                {
                    foreach (var id in ids)
                        solution = solution.RemoveDocument(id);
                    removed.Add(full);
                }
            }

            _solution = solution;
            return (updated, removed, notInSolution);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Absolute paths pass through; relative paths resolve against the solution directory.</summary>
    public string ResolvePath(string path)
    {
        if (Path.IsPathRooted(path))
            return Path.GetFullPath(path);
        var baseDir = _loadedPath is null ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(_loadedPath)!;
        return Path.GetFullPath(Path.Combine(baseDir, path));
    }

    public bool IsSamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(ResolvePath(a), ResolvePath(b), PathComparison);

    public Document? FindDocument(Solution solution, string path)
    {
        var full = ResolvePath(path);
        var id = solution.GetDocumentIdsWithFilePath(full).FirstOrDefault();
        if (id is not null)
            return solution.GetDocument(id);

        return solution.Projects
            .SelectMany(p => p.Documents)
            .FirstOrDefault(d => d.FilePath is not null && string.Equals(Path.GetFullPath(d.FilePath), full, PathComparison));
    }

    public HealthResponse GetHealth()
    {
        var solution = _solution;
        var projects = solution?.Projects
            .Select(p => new ProjectSummary(p.Name, p.FilePath, p.DocumentIds.Count, p.MetadataReferences.Count))
            .OrderBy(p => p.Name)
            .Take(100)
            .ToList() ?? [];

        return new HealthResponse(
            StatusText,
            _loadedPath ?? ConfiguredPath,
            _loadedAt,
            (long?)_loadDuration?.TotalMilliseconds,
            solution?.ProjectIds.Count ?? 0,
            solution?.Projects.Sum(p => p.DocumentIds.Count) ?? 0,
            _diagnostics.Count,
            _diagnostics.Take(MaxReportedDiagnostics).ToList(),
            _warnings,
            projects,
            _lastError);
    }

    public ReloadResponse BuildReloadResponse(
        string mode, TimeSpan elapsed,
        IReadOnlyList<string>? updated = null, IReadOnlyList<string>? removed = null, IReadOnlyList<string>? notInSolution = null)
    {
        var solution = _solution;
        return new ReloadResponse(
            IsLoaded,
            mode,
            StatusText,
            _loadedPath,
            (long)elapsed.TotalMilliseconds,
            solution?.ProjectIds.Count ?? 0,
            solution?.Projects.Sum(p => p.DocumentIds.Count) ?? 0,
            _diagnostics.Count,
            _diagnostics.Take(MaxReportedDiagnostics).ToList(),
            _warnings,
            updated,
            removed,
            notInSolution,
            _lastError);
    }

    /// <summary>
    /// Flags "loaded but broken" states that would otherwise silently degrade analysis
    /// (and bias ablation results): empty solutions, projects with no references, unrestored projects.
    /// </summary>
    private static IReadOnlyList<string> ComputeWarnings(Solution solution)
    {
        var warnings = new List<string>();
        var csharp = solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList();
        if (csharp.Count == 0)
            warnings.Add("Loaded solution contains no C# projects.");

        foreach (var p in csharp)
        {
            if (p.DocumentIds.Count == 0)
                warnings.Add($"Project '{p.Name}' loaded with 0 documents — project evaluation likely failed.");
            if (p.MetadataReferences.Count == 0)
                warnings.Add($"Project '{p.Name}' has no metadata references — symbols will not resolve (restore/SDK problem?).");
            if (p.FilePath is { } projFile && NeedsRestore(projFile))
                warnings.Add($"Project '{p.Name}' appears unrestored (no obj/project.assets.json). Reload with restore=true.");
        }
        return warnings;
    }

    private static bool NeedsRestore(string projectFile)
    {
        try
        {
            var dir = Path.GetDirectoryName(projectFile)!;
            var isSdkStyle = File.ReadAllText(projectFile).Contains("Sdk=", StringComparison.OrdinalIgnoreCase);
            return isSdkStyle && !File.Exists(Path.Combine(dir, "obj", "project.assets.json"));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private async Task RestoreAsync(string path, List<WorkspaceDiagnosticInfo> diagnostics)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("restore");
        psi.ArgumentList.Add(path);

        _logger.LogInformation("Running dotnet restore {Path}", path);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            lock (diagnostics)
                diagnostics.Add(new WorkspaceDiagnosticInfo("Failure", "dotnet restore timed out after 10 minutes."));
            return;
        }

        if (process.ExitCode != 0)
        {
            var output = (await stdout) + (await stderr);
            var tail = output.Length > 2000 ? output[^2000..] : output;
            lock (diagnostics)
                diagnostics.Add(new WorkspaceDiagnosticInfo("Failure", $"dotnet restore exited with code {process.ExitCode}: {tail}"));
        }
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public void Dispose()
    {
        _workspace?.Dispose();
        _gate.Dispose();
    }
}
