#requires -Version 5.1
<#
.SYNOPSIS
    Starts the Roslyn Analyzer API.
.DESCRIPTION
    Builds and runs the .NET 8 minimal API that wraps Roslyn's MSBuildWorkspace.
    Requires the .NET 8 SDK (not only the runtime).
.PARAMETER Solution
    Optional path to a .sln/.csproj to load at startup. If omitted, start the API
    and then POST /api/Analyze/reload.
.PARAMETER Configuration
    Build configuration (Debug or Release). Defaults to Debug.
.EXAMPLE
    ./startRoslyn.ps1
.EXAMPLE
    ./startRoslyn.ps1 -Solution C:/path/to/repo/Repo.sln
#>
[CmdletBinding()]
param(
    [string]$Solution,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'

# Run from the script's own directory so the project is found regardless of cwd.
Set-Location -Path $PSScriptRoot

# Verify the .NET SDK is available.
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    Write-Error "The 'dotnet' command was not found. Install the .NET 8 SDK and try again."
    exit 1
}

$sdks = & dotnet --list-sdks
if (-not ($sdks -match '^8\.')) {
    Write-Warning "No .NET 8 SDK detected in 'dotnet --list-sdks'. The API targets net8.0 and needs the SDK."
}

$runArgs = @('run', '--configuration', $Configuration)
if ($Solution) {
    $runArgs += @('--', '--solution', $Solution)
}

Write-Host "Starting Roslyn Analyzer API (http://localhost:5050) ..." -ForegroundColor Cyan
& dotnet @runArgs
exit $LASTEXITCODE
