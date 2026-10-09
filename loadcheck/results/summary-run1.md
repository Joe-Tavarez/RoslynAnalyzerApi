# Load check results

| Repo | Verdict | Load (s) | Peak MB | Projects | Docs | Workspace diag | Spot check (unresolved calls / errors) | global.json SDK |
|---|---|---|---|---|---|---|---|---|
| App-vNext/Polly | PARTIAL | 20.7 | 611 | 44 | 2948 | 2 | RetryHelper.cs: 0/14 unresolved, 0 err; RetryResilienceStrategy.cs: 0/24 unresolved, 0 err | 8.0.302 (rollForward=latestMajor) |
| ardalis/CleanArchitecture | OK | 16.4 | 310 | 7 | 136 | 0 | ProjectDTO.cs: 0/1 unresolved, 0 err | 7.0.100 (rollForward=latestMajor) |
| autofac/Autofac | PARTIAL | 16.7 | 400 | 24 | 2430 | 1 | RegistrationData.cs: 0/15 unresolved, 0 err; RegistrationExtensions.cs: 0/104 unresolved, 0 err | 8.0.401 (rollForward=latestFeature) |
| AvaloniaUI/Avalonia | PARTIAL | 40.3 | 640 | 171 | 10022 | 60 | DataValidationErrors.cs: 0/31 unresolved, 0 err | 8.0.404 (rollForward=latestFeature) |
| devlooped/moq | PARTIAL | 11.7 | 263 | 4 | 455 | 4 | ExpressionComparer.cs: 0/52 unresolved, 0 err |  |
| dotnet/BenchmarkDotNet | PARTIAL | 18.6 | 414 | 34 | 2487 | 9 | CharacteristicObject.cs: 0/92 unresolved, 0 err |  |
| dotnet/efcore | PARTIAL | 22.8 | 469 | 65 | 5666 | 16 | SqlServerDatabaseModelFactory.cs: 2/240 unresolved, 49 err; SqlServerDatabaseCreator.cs: 12/74 unresolved, 34 err | 9.0.100-rc.1.24452.12 (rollForward=latestMajor) |
| gui-cs/Terminal.Gui | FAIL | 3.8 | 230 | 0 | 0 | 0 |  | 7.0.200 (rollForward=latestMinor) |
| jellyfin/jellyfin | PARTIAL | 24.4 | 500 | 37 | 1842 | 3 | VideoListResolver.cs: 0/44 unresolved, 0 err | 8.0.0 (rollForward=latestMinor) |
| JoshClose/CsvHelper | FAIL | 12.2 | 269 | 0 | 0 | 0 |  | 6.0.100 (rollForward=latestMinor) |
| MessagePack-CSharp/MessagePack-CSharp | PARTIAL | 31.2 | 1033 | 35 | 1280 | 31 | TypeCollector.cs: 0/240 unresolved, 0 err | 8.0.402 (rollForward=patch) |
| restsharp/RestSharp | PARTIAL | 23.5 | 532 | 51 | 1288 | 15 | ImmutableGenerator.cs: 0/21 unresolved, 0 err; JwtAuthenticator.cs: 0/5 unresolved, 0 err; OAuthWorkflow.cs: 0/55 unresolved, 0 err |  |
| serilog/serilog | OK | 17.9 | 639 | 15 | 949 | 0 | Log.cs: 0/84 unresolved, 0 err | 8.0.100 (rollForward=latestFeature) |
| SixLabors/ImageSharp | PARTIAL | 13.2 | 380 | 4 | 1964 | 498 | PaethFilter.cs: 0/79 unresolved, 0 err |  |
| spectreconsole/spectre.console | PARTIAL | 20.6 | 398 | 24 | 2579 | 12 | TemplateParser.cs: 404; CommandTreeParser.cs: 404; CommandTreeTokenizer.cs: 404 | 8.0.204 (rollForward=latestFeature) |
| StackExchange/StackExchange.Redis | PARTIAL | 18.9 | 364 | 23 | 1175 | 1 | ServerEndPoint.cs: 0/204 unresolved, 38 err | None (rollForward=default) |
| ThreeMammals/Ocelot | PARTIAL | 31.8 | 536 | 58 | 2252 | 27 | ISecurityOptionsCreator.cs: 0/0 unresolved, 0 err; RoutesCreator.cs: 0/69 unresolved, 0 err; SecurityOptionsCreator.cs: 0/8 unresolved, 0 err |  |
