// MUST run before any Microsoft.CodeAnalysis.* / Microsoft.Build.* type is loaded.
// All other startup code lives in App.RunAsync (a separate, non-inlined method) so the
// JIT doesn't pull those assemblies in while compiling this entry point.
try
{
    RoslynAnalyzerApi.MSBuildSetup.Register();
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(
        "Could not locate MSBuild. The .NET SDK (not just the runtime) must be installed " +
        $"wherever this API runs. Details: {ex.Message}");
    return 1;
}

await RoslynAnalyzerApi.App.RunAsync(args);
return 0;

// Lets the test project host the API in-process via WebApplicationFactory<Program>.
public partial class Program { }
