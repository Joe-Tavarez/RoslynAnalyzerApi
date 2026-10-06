# Per-benchmark-instance image. Mount the task repo (checked out at base_commit, without
# test_patch) at /repo and point Roslyn__SolutionPath at its .sln/.csproj.
#
#   docker build -t roslyn-analyzer-api .
#   docker run --rm -p 5050:5050 -v /path/to/repo:/repo \
#     -e Roslyn__SolutionPath=/repo/Foo.sln -e Roslyn__RestoreOnLoad=true \
#     -e Roslyn__RunId=<instance_id> roslyn-analyzer-api

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY RoslynAnalyzerApi.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app --no-restore

# The runtime image must be the SDK, not aspnet: MSBuildWorkspace evaluates the target
# repo's projects with real MSBuild + SDK targets. Repos targeting a newer TFM (e.g. net9.0)
# need that SDK installed here too.
FROM mcr.microsoft.com/dotnet/sdk:8.0
WORKDIR /app
COPY --from=build /app .
ENV Roslyn__CallLogPath=/logs/tool-calls.jsonl \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1
EXPOSE 5050
ENTRYPOINT ["dotnet", "RoslynAnalyzerApi.dll", "--urls", "http://0.0.0.0:5050"]
