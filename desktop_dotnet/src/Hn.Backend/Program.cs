var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// Phase 0 骨架：Phase 4 才承载真实路由；先给出最小健康探针，保证独立 sln 可 build/run。
app.MapGet("/healthz", () => Results.Ok(new { status = "ok", role = "hn-backend-skeleton" }));

app.Run();

public partial class Program;
