# Load check results

| Repo | Verdict | Load (s) | Peak MB | Projects | Docs | Workspace diag | Spot check (unresolved calls / errors) | global.json SDK |
|---|---|---|---|---|---|---|---|---|
| App-vNext/Polly | OK | 13.1 | 1750 | 44 | 2948 | 0 | RetryHelper.cs: 0/14 unresolved, 0 err; RetryResilienceStrategy.cs: 0/24 unresolved, 0 err | 8.0.302 (rollForward=latestMajor) |
| ardalis/CleanArchitecture | OK | 9.3 | 911 | 7 | 136 | 0 | ProjectDTO.cs: 0/1 unresolved, 0 err | 7.0.100 (rollForward=latestMajor) |
| autofac/Autofac | PARTIAL | 7.5 | 1107 | 24 | 2430 | 1 | RegistrationData.cs: 0/15 unresolved, 0 err; RegistrationExtensions.cs: 0/104 unresolved, 0 err | 8.0.401 (rollForward=latestFeature) |
| AvaloniaUI/Avalonia | PARTIAL | 15.9 | 2650 | 131 | 9123 | 7 | DataValidationErrors.cs: 0/31 unresolved, 0 err | 8.0.404 (rollForward=latestFeature) |
| devlooped/moq | PARTIAL | 5.1 | 555 | 4 | 455 | 2 | ExpressionComparer.cs: 0/52 unresolved, 0 err |  |
| dotnet/BenchmarkDotNet | PARTIAL | 8.1 | 2191 | 34 | 2487 | 6 | CharacteristicObject.cs: 0/92 unresolved, 0 err |  |
| dotnet/efcore | PARTIAL | 20.1 | 2971 | 65 | 5695 | 5 | SqlServerDatabaseModelFactory.cs: 0/239 unresolved, 0 err; SqlServerDatabaseCreator.cs: 0/74 unresolved, 0 err | 9.0.100-rc.1.24452.12 (rollForward=latestMajor) |
| gui-cs/Terminal.Gui | PARTIAL | 5.6 | 596 | 7 | 422 | 3 | Button.cs: 0/35 unresolved, 0 err | 7.0.200 (rollForward=latestMinor) |
| jellyfin/jellyfin | OK | 10.5 | 2378 | 37 | 1842 | 0 | VideoListResolver.cs: 0/44 unresolved, 0 err | 8.0.0 (rollForward=latestMinor) |
| JoshClose/CsvHelper | PARTIAL | 7.2 | 544 | 10 | 1387 | 0 | AllowCommentsAttribute.cs: 0/0 unresolved, 0 err; CacheFieldsAttribute.cs: 0/0 unresolved, 0 err; CountBytesAttribute.cs: 0/0 unresolved, 0 err | 6.0.100 (rollForward=latestMinor) |
| MessagePack-CSharp/MessagePack-CSharp | PARTIAL | 12.1 | 2444 | 35 | 1315 | 2 | TypeCollector.cs: 0/240 unresolved, 0 err | 8.0.402 (rollForward=patch) |
| restsharp/RestSharp | PARTIAL | 9.4 | 1575 | 51 | 1288 | 3 | ImmutableGenerator.cs: 0/21 unresolved, 0 err; JwtAuthenticator.cs: 0/5 unresolved, 0 err; OAuthWorkflow.cs: 0/55 unresolved, 0 err |  |
| serilog/serilog | OK | 3.9 | 609 | 15 | 949 | 0 | Log.cs: 0/82 unresolved, 0 err | 8.0.100 (rollForward=latestFeature) |
| SixLabors/ImageSharp | OK | 9.2 | 576 | 4 | 1964 | 0 | PaethFilter.cs: 0/79 unresolved, 0 err |  |
| spectreconsole/spectre.console | OK | 9.4 | 850 | 24 | 2579 | 0 | TemplateParser.cs: 0/23 unresolved, 0 err; CommandTreeParser.cs: 0/57 unresolved, 0 err; CommandTreeTokenizer.cs: 0/59 unresolved, 0 err | 8.0.204 (rollForward=latestFeature) |
| StackExchange/StackExchange.Redis | PARTIAL | 7.1 | 1346 | 23 | 1180 | 0 | ServerEndPoint.cs: 0/204 unresolved, 0 err | None (rollForward=default) |
| ThreeMammals/Ocelot | OK | 15.6 | 2853 | 58 | 2252 | 0 | ISecurityOptionsCreator.cs: 0/0 unresolved, 0 err; RoutesCreator.cs: 0/69 unresolved, 0 err; SecurityOptionsCreator.cs: 0/8 unresolved, 0 err |  |
