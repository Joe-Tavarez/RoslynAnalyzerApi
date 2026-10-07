using Microsoft.Build.Locator;

namespace RoslynAnalyzerApi;

public static class MSBuildSetup
{
    /// <summary>
    /// Registers MSBuild from the .NET SDK whose major version matches the running runtime.
    /// RegisterDefaults() picks the *highest* installed SDK, so with SDK 10 present an
    /// API running on .NET 8 would load an MSBuild built for a newer runtime.
    /// Must run before any Microsoft.Build / Microsoft.CodeAnalysis.Workspaces type loads.
    /// </summary>
    public static void Register()
    {
        if (MSBuildLocator.IsRegistered)
            return;

        var runtimeMajor = Environment.Version.Major;
        var instance = MSBuildLocator.QueryVisualStudioInstances()
            .Where(i => i.Version.Major <= runtimeMajor)
            .OrderByDescending(i => i.Version.Major == runtimeMajor)
            .ThenByDescending(i => i.Version)
            .FirstOrDefault();

        if (instance is null)
            MSBuildLocator.RegisterDefaults(); // throws a clear "no MSBuild found" error
        else
            MSBuildLocator.RegisterInstance(instance);
    }
}
