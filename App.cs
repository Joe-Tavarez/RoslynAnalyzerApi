using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using RoslynAnalyzerApi.Endpoints;
using RoslynAnalyzerApi.Infrastructure;
using RoslynAnalyzerApi.Services;

namespace RoslynAnalyzerApi;

public static class App
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(o =>
        {
            o.SwaggerDoc("v1", new() { Title = "Roslyn Analyzer API", Version = "v1" });
            var xml = Path.Combine(AppContext.BaseDirectory, "RoslynAnalyzerApi.xml");
            if (File.Exists(xml))
                o.IncludeXmlComments(xml);
        });
        builder.Services.AddSingleton<RoslynWorkspaceService>();
        builder.Services.AddSingleton<CallLog>();
        builder.Services.AddHostedService<WorkspaceStartupLoader>();

        var app = builder.Build();

        // Logging wraps the exception handler so failed calls are still recorded with a 500.
        app.UseMiddleware<CallLoggingMiddleware>();
        app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
        {
            var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsJsonAsync(new { error = ex?.Message, type = ex?.GetType().Name });
        }));

        // Always on (not just Development): this is a local research tool, and the UI is the
        // easiest way to poke at endpoints while building the agent's rules file.
        app.UseSwagger();
        app.UseSwaggerUI(o => o.DocumentTitle = "Roslyn Analyzer API");
        app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

        app.MapAnalyzeEndpoints();

        await app.RunAsync();
    }
}
