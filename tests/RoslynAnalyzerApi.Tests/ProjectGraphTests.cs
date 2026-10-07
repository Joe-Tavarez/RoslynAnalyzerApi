using System.Net.Http.Json;
using RoslynAnalyzerApi.Models;

namespace RoslynAnalyzerApi.Tests;

/// <summary>
/// Ablation: remove App's &lt;ProjectReference&gt; to Core from App.csproj — without touching any
/// .cs file — and the answers must break; restore it and they must come back. A text- or
/// file-based analyzer gives identical answers both times because the source never changes;
/// only Roslyn compiling against MSBuild's project graph is affected.
/// Own class + fixture because it mutates the project file and does full reloads.
/// </summary>
public class ProjectGraphTests(LoadedApiFixture api) : IClassFixture<LoadedApiFixture>
{
    private const string Greeter = "App/FriendlyGreeter.cs";

    [Fact]
    public async Task Answers_depend_on_the_msbuild_project_reference()
    {
        var csproj = Path.Combine(api.FixtureDir, "App", "App.csproj");
        var original = await File.ReadAllTextAsync(csproj);
        var sourceBefore = await File.ReadAllTextAsync(Path.Combine(api.FixtureDir, "App", "FriendlyGreeter.cs"));
        Assert.Contains("Core.csproj", original);

        // Baseline: resolved through the reference.
        var resolved = await GreetAsync();
        Assert.Equal(["Formatter.Format(string)", "StringExtensions.Shout(string)"], resolved.Method.Calls.Order());
        Assert.Empty(resolved.File.Diagnostics!);

        try
        {
            await File.WriteAllTextAsync(csproj, RemoveProjectReference(original));
            var reload = await api.PostAsync<ReloadResponse>("reload", new { });
            Assert.True(reload.Success, reload.Error);

            var health = await api.Client.GetFromJsonAsync<HealthResponse>("/api/Analyze/health", LoadedApiFixture.Json);
            var deps = await api.PostAsync<DeepAnalysisResult>("deep",
                new { filePath = Greeter, includeCallGraph = false, includeReferences = false, includeImplementations = false });
            Assert.Empty(deps.Dependencies!.Project.ProjectReferences);

            // Same source file, no reference: Core's types no longer exist for App.
            var broken = await GreetAsync();
            Assert.Equal(sourceBefore, await File.ReadAllTextAsync(Path.Combine(api.FixtureDir, "App", "FriendlyGreeter.cs")));
            Assert.Contains(broken.File.Diagnostics!, d => d.Id == "CS0246");      // 'Formatter'/'IGreeter' not found
            Assert.DoesNotContain("Formatter.Format(string)", broken.Method.Calls);
            Assert.DoesNotContain("StringExtensions.Shout(string)", broken.Method.Calls);
            Assert.Equal(2, health!.ProjectCount);
        }
        finally
        {
            await File.WriteAllTextAsync(csproj, original);
            await api.PostAsync<ReloadResponse>("reload", new { });
        }

        // Reference restored: answers come back.
        var restored = await GreetAsync();
        Assert.Equal(resolved.Method.Calls.Order(), restored.Method.Calls.Order());
        Assert.Empty(restored.File.Diagnostics!);
    }

    private async Task<(FileAnalysisResult File, MethodSummary Method)> GreetAsync()
    {
        var file = await api.PostAsync<FileAnalysisResult>("file", new { filePath = Greeter });
        return (file, file.Methods.Single(m => m.Name == "Greet"));
    }

    private static string RemoveProjectReference(string csproj)
    {
        var start = csproj.IndexOf("<ProjectReference", StringComparison.Ordinal);
        var end = csproj.IndexOf("/>", start, StringComparison.Ordinal) + 2;
        var edited = csproj.Remove(start, end - start);
        Assert.DoesNotContain("Core.csproj", edited);
        return edited;
    }
}
