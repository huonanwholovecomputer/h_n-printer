using Hn.Backend.Data;
using Hn.Backend.Runtime;
using Hn.Backend.Scheduler;

namespace Hn.Backend;

public static class BackendApplication
{
    public static WebApplication Create(string[] args, BackendOptions? options = null)
    {
        var effective = BackendOptions.FromEnvironment(options);
        var builder = WebApplication.CreateBuilder(args);
        var factory = new SqliteConnectionFactory(effective.DatabasePath, effective.BusyTimeoutMs);
        SqliteDatabase.InitializeAsync(factory).GetAwaiter().GetResult();
        var memory = new MemoryBudgetGate(effective.MemoryLimitBytes, effective.MaxConcurrentConversions);
        builder.Services.AddSingleton(effective);
        builder.Services.AddSingleton(factory);
        builder.Services.AddSingleton(memory);
        builder.Services.AddSingleton(new CrossProcessConversionLock(effective.ConversionLockDirectory));
        builder.Services.AddSingleton(new SchedulerLeaseStore(factory));
        builder.Services.AddSingleton<SchedulerBackgroundService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SchedulerBackgroundService>());
        builder.Services.AddSingleton<BackendHealthService>();
        var app = builder.Build();
        MapEndpoints(app);
        return app;
    }

    public static void MapEndpoints(WebApplication app)
    {
        var options = app.Services.GetRequiredService<BackendOptions>();
        app.MapGet("/healthz", () => Results.Json(new HealthzPayload("ok", "hn-backend", options.ServiceVersion)));
        app.MapGet("/api/health", async (BackendHealthService health, CancellationToken cancellationToken) =>
        {
            var snapshot = await health.GetAsync(cancellationToken).ConfigureAwait(false);
            return Results.Json(snapshot, statusCode: snapshot.Status == "ok" ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });
    }

    private sealed record HealthzPayload(
        [property: System.Text.Json.Serialization.JsonPropertyName("status")] string Status,
        [property: System.Text.Json.Serialization.JsonPropertyName("role")] string Role,
        [property: System.Text.Json.Serialization.JsonPropertyName("version")] string Version);
}
