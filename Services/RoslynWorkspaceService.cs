using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using RoslynAnalyzerApi.Infrastructure;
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
    private IReadOnlyList<string> _skippedProjects = [];
    private string? _repoRoot;

    /// <summary>
    /// Global MSBuild properties for design-time evaluation (and restore). NuGetAudit is off:
    /// vulnerability advisories published *after* a benchmark's base_commit otherwise turn into
    /// restore/evaluation errors in repos with TreatWarningsAsErrors, and whole projects fail to
    /// load even though the code is fine. This changes no code and no package versions.
    /// </summary>
    private static readonly Dictionary<string, string> DesignTimeBuildProperties = new()
    {
        ["NuGetAudit"] = "false",
    };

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
    public IReadOnlyList<string> SkippedProjects => _skippedProjects;
    /// <summary>Nearest directory at or above the loaded solution that contains .git, if any.</summary>
    public string? RepoRoot => _repoRoot;

    public string? ConfiguredPath =>
        NullIfEmpty(_config["Roslyn:SolutionPath"]) ?? NullIfEmpty(_config["solution"]);

    public bool RestoreOnLoadDefault => _config.GetValue("Roslyn:RestoreOnLoad", false);

    /// <summary>Upper bound for opening a solution (after restore). Roslyn:LoadTimeoutSeconds, default 15 min.</summary>
    public TimeSpan LoadTimeout => TimeSpan.FromSeconds(_config.GetValue("Roslyn:LoadTimeoutSeconds", 900));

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

            _repoRoot = FindRepoRoot(Path.GetDirectoryName(fullPath)!);

            var sw = Stopwatch.StartNew();
            var diagnostics = new List<WorkspaceDiagnosticInfo>();
            var skipped = new List<string>();
            var workspace = MSBuildWorkspace.Create(DesignTimeBuildProperties);
#pragma warning disable CS0618 // WorkspaceFailed is the stable API in 4.11
            workspace.WorkspaceFailed += (_, e) =>
            {
                var message = e.Diagnostic.Message;
                if (IsUnsupportedLanguage(message))
                {
                    // F#/VB projects in a C# solution: expected, not a load failure.
                    lock (skipped)
                        skipped.Add(message);
                    return;
                }
                lock (diagnostics)
                    diagnostics.Add(new WorkspaceDiagnosticInfo(e.Diagnostic.Kind.ToString(), message));
                _logger.LogWarning("[Roslyn] {Kind}: {Message}", e.Diagnostic.Kind, message);
            };
#pragma warning restore CS0618

            try
            {
                if (!File.Exists(fullPath))
                    throw new FileNotFoundException($"Solution/project not found: {fullPath}");

                if (restore)
                    await RestoreAsync(fullPath, diagnostics);

                var ext = Path.GetExtension(fullPath).ToLowerInvariant();
                var openStarted = DateTime.Now;
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task<Solution> open = ext switch
                {
                    ".sln" or ".slnx" or ".slnf" => workspace.OpenSolutionAsync(fullPath, cancellationToken: timeoutCts.Token),
                    ".csproj" => workspace.OpenProjectAsync(fullPath, cancellationToken: timeoutCts.Token).ContinueWith(
                        t => t.GetAwaiter().GetResult().Solution, TaskScheduler.Default),
                    _ => throw new ArgumentException($"Expected a .sln, .slnf or .csproj file, got '{ext}'."),
                };

                // A design-time build can block forever (e.g. a TaskHostFactory task whose host never
                // starts). Fail the load instead of leaving the API stuck in "loading".
                if (await Task.WhenAny(open, Task.Delay(LoadTimeout, ct)) != open)
                {
                    timeoutCts.Cancel();
                    _ = open.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observe late failure
                    // Dispose() asks the build host to shut down, but one blocked inside a build task
                    // never answers. Kill the build host(s) this load started (our direct children).
                    workspace.Dispose();
                    foreach (var child in ChildProcesses.StartedSince(openStarted))
                    {
                        using (child)
                        {
                            _logger.LogWarning("Stopping blocked build host process {Pid}", child.Id);
                            try { child.Kill(entireProcessTree: true); }
                            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                        }
                    }
                    throw new TimeoutException(
                        $"Loading did not finish within {LoadTimeout.TotalSeconds:0}s (Roslyn:LoadTimeoutSeconds); " +
                        "a design-time build is probably blocked. The build host was stopped.");
                }
                var solution = RemoveEmptyProjects(await open, diagnostics);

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
                lock (skipped)
                    _skippedProjects = skipped.ToList();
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

    /// <summary>
    /// Absolute paths pass through. Relative paths are tried against the solution directory and
    /// then each parent up to the repository root, and the first one that exists wins — so both
    /// "Foo/Bar.cs" (solution-relative) and "src/Foo/Bar.cs" (repo-relative, what agents use)
    /// work when the solution lives in a subfolder. A path that exists nowhere (e.g. a new file)
    /// resolves against the repo root when there is one, else the solution directory.
    /// </summary>
    public string ResolvePath(string path)
    {
        if (Path.IsPathRooted(path))
            return Path.GetFullPath(path);

        var bases = BaseDirectories();
        foreach (var baseDir in bases)
        {
            var candidate = Path.GetFullPath(Path.Combine(baseDir, path));
            if (File.Exists(candidate) || Directory.Exists(candidate))
                return candidate;
        }
        return Path.GetFullPath(Path.Combine(_repoRoot ?? bases[0], path));
    }

    private List<string> BaseDirectories()
    {
        if (_loadedPath is null)
            return [Directory.GetCurrentDirectory()];

        var dirs = new List<string>();
        for (var dir = Path.GetDirectoryName(_loadedPath); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            dirs.Add(dir);
            if (_repoRoot is null || string.Equals(dir, _repoRoot, PathComparison))
                break;
        }
        return dirs;
    }

    private static string? FindRepoRoot(string startDir)
    {
        for (var dir = startDir; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            // .git is a directory in a normal clone and a file in worktrees/submodules.
            var git = Path.Combine(dir, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return dir;
        }
        return null;
    }

    private static bool IsUnsupportedLanguage(string message) =>
        message.Contains("is not associated with a language", StringComparison.Ordinal) ||
        message.Contains("is not supported", StringComparison.Ordinal) && message.Contains("language", StringComparison.OrdinalIgnoreCase);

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
            _skippedProjects,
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
            _skippedProjects,
            updated,
            removed,
            notInSolution,
            _lastError);
    }

    /// <summary>
    /// Drops C# projects that loaded with 0 documents. The case seen in SWE-Sharp-Bench is a
    /// TargetFrameworks list with an empty entry (serilog on Linux:
    /// "$(TargetFrameworks);net8.0;..." where the Windows-only prefix is empty): the empty entry
    /// becomes an extra TFM-less evaluation with no Compile target, no documents and one reference.
    /// It has nothing to analyze, but /health would list it as a broken project and the agent
    /// would be told to treat answers with care. The per-framework projects are unaffected.
    /// The MSBuild "does not contain 'Compile' target" failures from those evaluations are
    /// dropped too; every other workspace diagnostic is kept. Ignored projects go to the API log.
    /// </summary>
    private Solution RemoveEmptyProjects(Solution solution, List<WorkspaceDiagnosticInfo> diagnostics)
    {
        var empty = solution.Projects
            .Where(p => p.Language == LanguageNames.CSharp && p.DocumentIds.Count == 0)
            .ToList();
        foreach (var project in empty)
        {
            _logger.LogWarning("Ignoring project '{Name}' ({Path}): loaded with 0 documents", project.Name, project.FilePath);
            solution = solution.RemoveProject(project.Id);
        }

        var emptyFiles = empty.Select(p => p.FilePath).OfType<string>().ToList();
        if (emptyFiles.Count > 0)
        {
            lock (diagnostics)
                diagnostics.RemoveAll(d =>
                    d.Message.Contains("does not contain 'Compile' target", StringComparison.Ordinal) &&
                    emptyFiles.Any(f => d.Message.Contains(f, PathComparison)));
        }
        return solution;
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
            if (NeedsRestore(p))
                warnings.Add($"Project '{p.Name}' appears unrestored (no project.assets.json). Reload with restore=true.");
        }
        return warnings;
    }

    /// <summary>
    /// SDK-style project with no project.assets.json in its obj folder. Repos that redirect build
    /// output (UseArtifactsOutput, custom BaseOutputPath) keep it elsewhere, e.g.
    /// artifacts/obj/&lt;Project&gt;/, so besides ./obj we take the output path MSBuild reported
    /// (artifacts/bin/&lt;Project&gt;/debug/X.dll), map each "bin" segment to "obj", and check those
    /// directories and their parents.
    /// </summary>
    private static bool NeedsRestore(Project project)
    {
        if (project.FilePath is not { } projectFile)
            return false;
        try
        {
            if (!File.ReadAllText(projectFile).Contains("Sdk=", StringComparison.OrdinalIgnoreCase))
                return false;

            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(Path.GetDirectoryName(projectFile)!, "obj"),
            };
            if ((project.CompilationOutputInfo.AssemblyPath ?? project.OutputFilePath) is { } output)
            {
                var segments = Path.GetDirectoryName(output)!.Split(Path.DirectorySeparatorChar);
                for (var i = 0; i < segments.Length; i++)
                {
                    if (!segments[i].Equals("bin", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var objDir = string.Join(Path.DirectorySeparatorChar, segments.Select((s, j) => j == i ? "obj" : s));
                    for (var dir = objDir; dir is not null && dir.Length > objDir.Length - 200; dir = Path.GetDirectoryName(dir))
                    {
                        candidates.Add(dir);
                        if (dir.EndsWith(Path.DirectorySeparatorChar + "obj", StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
            }
            return !candidates.Any(d => File.Exists(Path.Combine(d, "project.assets.json")));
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
            // Run from the solution's folder so the repo's own global.json selects the SDK
            // (otherwise it's whatever global.json sits above this API's working directory).
            WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("restore");
        psi.ArgumentList.Add(path);
        foreach (var (name, value) in DesignTimeBuildProperties)
            psi.ArgumentList.Add($"-p:{name}={value}");
        // Reused MSBuild nodes outlive `dotnet restore`: they inherit its output pipes (so reading
        // the output after a failure blocks until they idle out, ~15 min) and pile up across loads.
        psi.ArgumentList.Add("-nodeReuse:false");
        // MSBuildLocator points these at the SDK *this API* registered (8.x). Inherited by the
        // child, they'd force that SDK's MSBuild on a repo whose global.json selects another one.
        foreach (var name in new[] { "MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath" })
            psi.Environment.Remove(name);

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
            // Bounded wait: never let a lingering child holding the pipe hang the load.
            var outputs = Task.WhenAll(stdout, stderr);
            var output = await Task.WhenAny(outputs, Task.Delay(TimeSpan.FromSeconds(10))) == outputs
                ? outputs.Result[0] + outputs.Result[1]
                : "(output unavailable)";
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
