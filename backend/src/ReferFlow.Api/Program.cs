using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using ReferFlow.Api.Hubs;
using ReferFlow.Api.Middleware;
using ReferFlow.Api.Services;
using ReferFlow.Application;
using ReferFlow.Application.Interfaces;
using ReferFlow.Infrastructure;
using ReferFlow.Infrastructure.Persistence;

AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddJsonConsole();

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
builder.Services.AddScoped<INotificationBroadcaster, SignalRNotificationBroadcaster>();

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

builder.Services.AddControllers()
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddSignalR();
builder.Services.AddOpenApi();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("api", opt =>
    {
        opt.Window = TimeSpan.FromMinutes(1);
        opt.PermitLimit = 180;
        opt.QueueLimit = 20;
    });
});

var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
var csvOrigins = (builder.Configuration["Cors:AllowedOriginsCsv"] ?? builder.Configuration["Cors:AllowedOrigins"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var allowedOrigins = configuredOrigins
    .Concat(csvOrigins)
    .Concat(new[] { "http://localhost:5173", "http://127.0.0.1:5173", "http://localhost:3000" })
    .Select(o => o.TrimEnd('/'))
    .Where(o => !string.IsNullOrWhiteSpace(o))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontend", policy =>
        policy.SetIsOriginAllowed(origin =>
            {
                var normalized = origin.TrimEnd('/');
                return allowedOrigins.Contains(normalized, StringComparer.OrdinalIgnoreCase) ||
                       normalized.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);
            })
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials());
});

var app = builder.Build();

// Ensure database schema exists (plus additive tables on existing local SQLite DB)
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ReferFlowDbContext>();
    await db.Database.EnsureCreatedAsync();
    if (db.Database.IsSqlite())
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "UserAiConfigs" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_UserAiConfigs" PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "Provider" TEXT NOT NULL,
                "Model" TEXT NOT NULL,
                "BaseUrl" TEXT NULL,
                "EncryptedApiKey" TEXT NOT NULL,
                "EnableWebJobSearch" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_UserAiConfigs_UserId" ON "UserAiConfigs" ("UserId");
            """);
    }
}

app.UseMiddleware<GlobalExceptionMiddleware>();
app.UseCors("Frontend");
app.UseRateLimiter();

app.MapOpenApi();
app.MapGet("/swagger", () => Results.Content("""
    <!doctype html>
    <html>
      <head>
        <title>ReferFlow API Docs</title>
        <meta charset="utf-8" />
        <link rel="stylesheet" href="https://unpkg.com/swagger-ui-dist@5/swagger-ui.css" />
      </head>
      <body>
        <div id="swagger-ui"></div>
        <script src="https://unpkg.com/swagger-ui-dist@5/swagger-ui-bundle.js"></script>
        <script>SwaggerUIBundle({ url: '/openapi/v1.json', dom_id: '#swagger-ui' });</script>
      </body>
    </html>
    """, "text/html"));

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "ReferFlow.Api", utc = DateTime.UtcNow }));

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers().RequireRateLimiting("api");
app.MapHub<NotificationHub>("/hubs/notifications");

app.Run();

public partial class Program { }
