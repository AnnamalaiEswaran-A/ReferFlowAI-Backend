using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReferFlow.Application.Interfaces;
using ReferFlow.Infrastructure.Persistence;
using ReferFlow.Infrastructure.Services;

namespace ReferFlow.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var provider = config["Database:Provider"] ?? "Sqlite";
        var connStr = config.GetConnectionString("DefaultConnection");

        services.AddDbContext<ReferFlowDbContext>(options =>
        {
#if ENABLE_POSTGRES
            if (string.Equals(provider, "PostgreSQL", StringComparison.OrdinalIgnoreCase))
            {
                options.UseNpgsql(connStr ?? "Host=localhost;Database=referflow;Username=postgres;Password=postgres");
                return;
            }
#endif
            var sqlitePath = connStr ?? "Data Source=referflow.db";
            options.UseSqlite(sqlitePath);
        });

        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<ReferFlowDbContext>());

        var dpBuilder = services.AddDataProtection();
        var keysPath = config["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(keysPath))
        {
            Directory.CreateDirectory(keysPath);
            dpBuilder.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        }
        services.AddSingleton<ITokenEncryptionService, TokenEncryptionService>();
        services.AddSingleton<IFileStorageService, LocalFileStorageService>();
        services.AddSingleton<ITemporaryResumeStore, TemporaryResumeStore>();
        services.AddScoped<IResumeParserService, ResumeParserService>();
        services.AddScoped<IAuthService, JwtAuthService>();

        services.AddHttpClient<IJobExtractionService, JobExtractionService>();
        services.AddHttpClient<IJobDiscoveryService, JobDiscoveryService>()
            .ConfigurePrimaryHttpMessageHandler(JobDiscoveryService.CreateIpv4PreferredHandler);
        services.AddHttpClient<IContactDiscoveryService, ContactDiscoveryService>()
            .ConfigurePrimaryHttpMessageHandler(JobDiscoveryService.CreateIpv4PreferredHandler);
        services.AddHttpClient<IGmailIntegrationService, GmailIntegrationService>();
        services.AddHttpClient<IAiProviderClient, AiProviderClient>()
            .ConfigurePrimaryHttpMessageHandler(JobDiscoveryService.CreateIpv4PreferredHandler);

        services.AddSingleton<IBackgroundJobScheduler, BackgroundJobScheduler>();
        services.AddHostedService<PeriodicSyncHostedService>();

        services.AddAuthentication("Bearer")
            .AddScheme<AuthenticationSchemeOptions, JwtBearerAuthenticationHandler>("Bearer", _ => { });
        services.AddAuthorization();

        return services;
    }
}
