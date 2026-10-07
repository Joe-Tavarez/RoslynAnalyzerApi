using System.Runtime.CompilerServices;

namespace RoslynAnalyzerApi.Tests;

internal static class MSBuildRegistration
{
    // Same rule as the API's Program.cs: MSBuild must be located before any
    // Microsoft.CodeAnalysis / Microsoft.Build type loads. A module initializer runs
    // before any test code in this assembly.
    [ModuleInitializer]
    internal static void Register() => MSBuildSetup.Register();
}
