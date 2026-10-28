using System.Net.Http.Json;
using System.Text.Json;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Tests;

/// <summary>
/// Each test asks something text search gets wrong but Roslyn gets right, proving answers come
/// from the compiler's view of the loaded solution. Tests in one class run sequentially, so the
/// disk-edit test can't race the others.
/// </summary>
public class RoslynSemanticsTests(LoadedApiFixture api) : IClassFixture<LoadedApiFixture>
{
    private const string Greeter = "App/FriendlyGreeter.cs";
    private const string Formatter = "Core/Formatter.cs";

    [Fact]
    public void Solution_is_loaded_through_msbuild_with_real_references()
    {
        var load = api.InitialLoad;

        Assert.True(load.Success, load.Error);
        Assert.Equal(2, load.ProjectCount);
        Assert.Empty(load.WorkspaceDiagnostics);
        Assert.Empty(load.Warnings);
    }

    [Fact]
    public async Task Calls_resolve_to_exact_overloads_through_var_and_extension_methods()
    {
        var file = await api.PostAsync<FileAnalysisResult>("file", new { filePath = Greeter });
        var greet = file.Methods.Single(m => m.Name == "Greet");
        var count = file.Methods.Single(m => m.Name == "Count");

        Assert.Equal("semantic", file.AnalysisMode);
        Assert.Equal("App", file.Project);
        // `var f = _formatter; f.Format(name).Shout()` — needs types to resolve, and Shout lives in Core.
        Assert.Contains("Formatter.Format(string)", greet.Calls);
        Assert.Contains("StringExtensions.Shout(string)", greet.Calls);
        Assert.Equal(["Formatter.Format(int)"], count.Calls);
    }

    [Fact]
    public async Task Callers_distinguish_overloads()
    {
        var formatString = await api.PostAsync<MethodAnalysisResult>("method",
            new { filePath = Formatter, line = api.LineOf(Formatter, "Format(string value)"), includeSource = false });
        var formatInt = await api.PostAsync<MethodAnalysisResult>("method",
            new { filePath = Formatter, line = api.LineOf(Formatter, "Format(int value)"), includeSource = false });

        Assert.Equal(["FriendlyGreeter.Greet(string)"], formatString.Matches.Single().Callers!.Select(c => c.Symbol));
        Assert.Equal(["FriendlyGreeter.Count(int)"], formatInt.Matches.Single().Callers!.Select(c => c.Symbol));
    }

    [Fact]
    public async Task Callers_are_found_through_interface_dispatch()
    {
        var result = await api.PostAsync<MethodAnalysisResult>("method",
            new { filePath = Greeter, methodName = "Greet", includeSource = false });
        var greet = result.Matches.Single();

        Assert.Contains("IGreeter.Greet(string)", greet.Implements);
        // Runner.Run only calls IGreeter.Greet; linking it to FriendlyGreeter needs the type hierarchy.
        Assert.Contains(greet.Callers!, c => c.Symbol == "Runner.Run(IGreeter)");
    }

    [Fact]
    public async Task Implementations_and_references_are_found_in_other_projects()
    {
        var deep = await api.PostAsync<DeepAnalysisResult>("deep",
            new { filePath = Formatter, includeCallGraph = false, includeDependencies = false });

        var implementation = Assert.Single(deep.Implementations!, i => i.Symbol == "IGreeter" && i.Relation == "implementedBy");
        Assert.Equal("FriendlyGreeter", implementation.Other);
        Assert.EndsWith(Path.Combine("App", "FriendlyGreeter.cs"), implementation.FilePath);

        var references = deep.References!.Single(r => r.Symbol == "IGreeter");
        Assert.Contains(references.Locations, l => l.FilePath!.EndsWith("FriendlyGreeter.cs"));
    }

    [Fact]
    public async Task Call_graph_follows_callers_across_projects()
    {
        var deep = await api.PostAsync<DeepAnalysisResult>("deep",
            new { filePath = Formatter, includeReferences = false, includeImplementations = false, includeDependencies = false, maxDepth = 2 });

        var callers = deep.CallGraph!.Callers;
        Assert.Contains(callers, e => e is { Caller: "FriendlyGreeter.Greet(string)", Callee: "Formatter.Format(string)", Depth: 1 });
        Assert.Contains(callers, e => e is { Caller: "Runner.Run(IGreeter)", Callee: "FriendlyGreeter.Greet(string)", Depth: 2 });
    }

    private const string Probe = "namespace App; class Probe { int x = \"s\"; string M(Core.Formatter f) => f.Format(1); }";

    [Fact]
    public async Task Submitted_code_in_a_project_gets_compiler_type_errors_and_resolved_calls()
    {
        var result = await api.PostAsync<FileAnalysisResult>("code", new { code = Probe, filePath = "App/Probe.cs" });

        Assert.Equal("semantic-project", result.AnalysisMode);
        // `int x = "s"` parses fine; only the semantic model reports CS0029.
        Assert.Contains(result.Diagnostics!, d => d.Id == "CS0029");
        Assert.Equal(["Formatter.Format(int)"], result.Methods.Single().Calls);
        Assert.False(File.Exists(Path.Combine(api.FixtureDir, "App", "Probe.cs")), "/code must not write to disk");
    }

    [Fact]
    public async Task Control_same_code_without_the_solution_does_not_resolve()
    {
        var result = await api.PostAsync<FileAnalysisResult>("code", new { code = Probe });

        Assert.Equal("semantic-framework-only", result.AnalysisMode);
        Assert.Contains(result.Diagnostics!, d => d.Id is "CS0246" or "CS0234");
        Assert.All(result.Methods.Single().Calls, c => Assert.EndsWith("(unresolved)", c));
    }

    [Fact]
    public async Task Reload_picks_up_edits_on_disk()
    {
        var path = Path.Combine(api.FixtureDir, "App", "FriendlyGreeter.cs");
        var original = await File.ReadAllTextAsync(path);
        try
        {
            await File.WriteAllTextAsync(path, original.Replace("_formatter.Format(n);", "_formatter.Format(n.ToString());"));

            var stale = await api.PostAsync<FileAnalysisResult>("file", new { filePath = Greeter });
            Assert.Contains("Formatter.Format(int)", stale.Methods.Single(m => m.Name == "Count").Calls);

            var reload = await api.PostAsync<ReloadResponse>("reload", new { files = new[] { Greeter } });
            Assert.Equal([path], reload.Updated);

            var fresh = await api.PostAsync<FileAnalysisResult>("file", new { filePath = Greeter });
            var count = fresh.Methods.Single(m => m.Name == "Count");
            Assert.Contains("Formatter.Format(string)", count.Calls);
            Assert.DoesNotContain("Formatter.Format(int)", count.Calls);
        }
        finally
        {
            await File.WriteAllTextAsync(path, original);
            await api.PostAsync<ReloadResponse>("reload", new { files = new[] { Greeter } });
        }
    }

    [Fact]
    public async Task Clean_solution_has_no_compiler_errors()
    {
        var result = await api.PostAsync<DiagnosticsResult>("diagnostics", new { });

        Assert.Equal("projects", result.Scope);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(["App", "Core"], result.Projects.Select(p => p.Project).Order());
    }

    [Fact]
    public async Task Renaming_a_method_breaks_callers_only_a_project_compile_sees()
    {
        var path = Path.Combine(api.FixtureDir, "Core", "Formatter.cs");
        var original = await File.ReadAllTextAsync(path);
        try
        {
            await File.WriteAllTextAsync(path, original.Replace("public string Format(string value)", "public string FormatText(string value)"));
            await api.PostAsync<ReloadResponse>("reload", new { files = new[] { Formatter } });

            // The edited file itself still compiles...
            var edited = await api.PostAsync<DiagnosticsResult>("diagnostics", new { files = new[] { Formatter } });
            Assert.Equal("files", edited.Scope);
            Assert.Equal(0, edited.ErrorCount);

            // ...but its caller in another project no longer does: Greet's Format(name) now hits Format(int).
            var all = await api.PostAsync<DiagnosticsResult>("diagnostics", new { });
            var error = Assert.Single(all.Diagnostics);
            Assert.Equal(1, all.ErrorCount);
            Assert.Equal("App", error.Project);
            Assert.Equal("Error", error.Severity);
            Assert.Equal(Path.Combine(api.FixtureDir, "App", "FriendlyGreeter.cs"), error.FilePath);
            Assert.Equal(api.LineOf(Greeter, "f.Format(name)"), error.Line);
            Assert.Equal([("App", 1), ("Core", 0)], all.Projects.Select(p => (p.Project, p.Errors)).Order());

            var coreOnly = await api.PostAsync<DiagnosticsResult>("diagnostics", new { projects = new[] { "Core" } });
            Assert.Equal(0, coreOnly.ErrorCount);
        }
        finally
        {
            await File.WriteAllTextAsync(path, original);
            await api.PostAsync<ReloadResponse>("reload", new { files = new[] { Formatter } });
        }
    }

    [Fact]
    public async Task Diagnostics_for_unknown_project_returns_404()
    {
        var response = await api.Client.PostAsJsonAsync("/api/Analyze/diagnostics", new { projects = new[] { "Nope" } });

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_file_returns_404()
    {
        var response = await api.Client.PostAsJsonAsync("/api/Analyze/file", new { filePath = "App/Nope.cs" });

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- health ---------------------------------------------------------------------------

    [Fact]
    public async Task Health_reports_ready_with_both_projects_after_load()
    {
        var health = (await api.Client.GetFromJsonAsync<HealthResponse>("/api/Analyze/health", LoadedApiFixture.Json))!;

        Assert.Equal("ready", health.Status);
        Assert.Equal(Path.Combine(api.FixtureDir, "Fixture.sln"), health.SolutionPath);
        Assert.Equal(["App", "Core"], health.Projects.Select(p => p.Name));
        // Real metadata references (BCL etc.) prove MSBuild evaluated the projects, not just globbed files.
        Assert.All(health.Projects, p => Assert.True(p.MetadataReferenceCount > 100, $"{p.Name}: {p.MetadataReferenceCount} refs"));
        Assert.Equal(0, health.WorkspaceDiagnosticCount);
        Assert.Empty(health.Warnings);
    }

    // ---- file: complexity + patterns on a solution file -----------------------------------

    private const string Orders = "Core/OrderService.cs";

    [Fact]
    public async Task File_reports_complexity_and_patterns_from_symbols()
    {
        var file = await api.PostAsync<FileAnalysisResult>("file", new { filePath = Orders });
        var classify = file.Methods.Single(m => m.Name == "Classify");
        var service = file.Patterns.Where(p => p.Target == "OrderService").ToDictionary(p => p.Pattern, p => p.Evidence);

        Assert.Equal(6, classify.CyclomaticComplexity);
        Assert.Equal(6, file.Metrics.MaxComplexity);
        Assert.Equal("Core.OrderService.Classify(int)", file.Metrics.MostComplexMethod);
        Assert.Equal("string", classify.ReturnType);
        Assert.Equal(["int id"], classify.Parameters);
        Assert.Contains("IOrderRepository.Total(int)", classify.Calls);

        Assert.Equal("name ends with 'Service'", service["Service"]);
        // The injected type is known to be an interface only via the semantic model.
        Assert.Equal("injects IOrderRepository", service["Constructor injection"]);

        var types = file.Types.ToDictionary(t => t.Name);
        Assert.Equal("interface", types["IOrderRepository"].Kind);
        Assert.Equal("Core.OrderService", types["OrderService"].FullName);
    }

    // ---- method: body facts -------------------------------------------------------------

    [Fact]
    public async Task Method_reports_locals_members_exceptions_and_source()
    {
        var result = await api.PostAsync<MethodAnalysisResult>("method", new { filePath = Orders, methodName = "OrderService.Classify" });
        var classify = result.Matches.Single();

        Assert.Equal(["decimal total"], classify.Locals);                  // `var` resolved to its real type
        Assert.Contains(classify.ReferencedMembers, m => m is { Symbol: "OrderService._repository", Kind: "Field" });
        Assert.Equal(["ArgumentOutOfRangeException"], classify.ThrownExceptions);
        Assert.Equal(2, classify.ReturnCount);
        Assert.Equal(0, classify.AwaitCount);
        Assert.Empty(classify.Diagnostics);
        Assert.StartsWith("public string Classify(int id)", classify.Source);
    }

    [Fact]
    public async Task Method_not_found_lists_available_methods()
    {
        var response = await api.Client.PostAsJsonAsync("/api/Analyze/method", new { filePath = Formatter, methodName = "Nope" });
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var available = body.GetProperty("available").EnumerateArray().Select(e => e.GetString()).ToList();

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains($"Formatter.Format (line {api.LineOf(Formatter, "Format(int value)")})", available);
        Assert.Contains($"StringExtensions.Shout (line {api.LineOf(Formatter, "Shout(")})", available);
    }

    // ---- deep: dependencies ---------------------------------------------------------------

    [Fact]
    public async Task Deep_reports_project_and_type_dependencies()
    {
        var app = await api.PostAsync<DeepAnalysisResult>("deep",
            new { filePath = Greeter, includeCallGraph = false, includeReferences = false, includeImplementations = false });
        var core = await api.PostAsync<DeepAnalysisResult>("deep",
            new { filePath = Formatter, includeCallGraph = false, includeReferences = false, includeImplementations = false });

        var appDeps = app.Dependencies!;
        Assert.Equal("App", appDeps.Project.Project);
        Assert.Equal(["Core"], appDeps.Project.ProjectReferences);
        Assert.Equal(["App"], core.Dependencies!.Project.ReferencedBy);

        var types = appDeps.Types.ToDictionary(t => t.Type);
        Assert.Equal(("solution", "Core"), (types["Core.Formatter"].Origin, types["Core.Formatter"].Container));
        Assert.Equal(("solution", "Core"), (types["Core.StringExtensions"].Origin, types["Core.StringExtensions"].Container));
        Assert.EndsWith(Path.Combine("Core", "Formatter.cs"), types["Core.IGreeter"].FilePath);
    }
}
