using AiDataGateway.Application.Abstractions;
using AiDataGateway.Application.Platform;
using AiDataGateway.Domain.DataSources;
using AiDataGateway.Infrastructure.Databases;
using AiDataGateway.Infrastructure.Identity;
using AiDataGateway.Infrastructure.Maintenance;
using AiDataGateway.Infrastructure.Logs;
using AiDataGateway.Infrastructure.Persistence;
using AiDataGateway.Infrastructure.Security;
using AiDataGateway.Infrastructure.Toolbox;
using AiDataGateway.Infrastructure.Monitoring;
using AiDataGateway.Infrastructure.Extensions;
using AiDataGateway.Monitoring;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AiDataGateway.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, Action<GatewayStorageOptions>? configure = null)
    {
        var storage = new GatewayStorageOptions();
        configure?.Invoke(storage);
        Directory.CreateDirectory(storage.BasePath);
        Directory.CreateDirectory(Path.Combine(storage.BasePath, "keys"));
        Directory.CreateDirectory(Path.Combine(storage.BasePath, "logs"));

        services.AddSingleton(Options.Create(storage));
        var dataProtection = services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(storage.BasePath, "keys")))
            .SetApplicationName("AiDataGateway");
        if (storage.ProtectKeysWithDpapi && OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }

        var databasePath = Path.Combine(storage.BasePath, "gateway.db");
        services.AddDbContext<GatewayDbContext>(options =>
        {
            options.UseSqlite($"Data Source={databasePath}");
            options.UseOpenIddict();
        });

        services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
            {
                options.Password.RequiredLength = 6;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
                options.User.RequireUniqueEmail = true;
            })
            .AddEntityFrameworkStores<GatewayDbContext>()
            .AddDefaultTokenProviders();

        services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.Name = "AiDataGateway.Auth";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
            options.ExpireTimeSpan = TimeSpan.FromDays(30);
            options.SlidingExpiration = true;
            options.Events.OnRedirectToLogin = context =>
            {
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                }

                context.Response.Redirect(context.RedirectUri);
                return Task.CompletedTask;
            };
        });
        services.Configure<SecurityStampValidatorOptions>(options =>
            options.ValidationInterval = TimeSpan.Zero);

        services.AddOpenIddict()
            .AddCore(options => options.UseEntityFrameworkCore().UseDbContext<GatewayDbContext>());

        services.AddScoped<IDataSourceRepository, DataSourceRepository>();
        services.AddScoped<IProjectRepository, ProjectRepository>();
        services.AddScoped<ILogSourceRepository, LogSourceRepository>();
        services.AddScoped<IMonitoringRepository, MonitoringRepository>();
        services.AddScoped<IChangeRequestRepository, ChangeRequestRepository>();
        services.AddScoped<IAuditWriter, AuditWriter>();
        services.AddScoped<IAuditLogReader, AuditLogReader>();
        services.AddScoped<IMaintenanceSettingsRepository, MaintenanceSettingsRepository>();
        services.AddScoped<IGatewayDataCleaner, GatewayDataCleaner>();
        services.AddScoped<IUserHistoryChecker, UserHistoryChecker>();
        services.AddScoped<IToolboxWebHookRepository, ToolboxWebHookRepository>();
        services.AddScoped<IPlatformConnectionRepository, PlatformConnectionRepository>();
        services.AddScoped<IPlatformApiOperationRepository, PlatformApiOperationRepository>();
        services.AddScoped<IPlatformChangeRequestRepository, PlatformChangeRequestRepository>();
        services.AddSingleton<MaintenanceScheduleSignal>();
        services.AddSingleton<IMaintenanceScheduleNotifier>(services => services.GetRequiredService<MaintenanceScheduleSignal>());
        services.AddHostedService<GatewayCleanupBackgroundService>();
        services.AddSingleton<SystemMetricsCollector>();
        services.AddHostedService<LocalMetricsBackgroundService>();
        services.AddSingleton<ICredentialProtector, DataProtectionCredentialProtector>();
        services.AddSingleton<GatewayExtensionManager>();
        services.AddSingleton<IDatabaseAdapterFactory, DatabaseAdapterFactory>();
        services.AddHttpClient("AiDataGateway.Seq", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient(PlatformApiClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<ILogSourceAdapter, LocalNLogSourceAdapter>();
        services.AddSingleton<ILogSourceAdapter, SeqLogSourceAdapter>();
        services.AddSingleton<ILogSourceAdapter, RemoteAgentLogSourceAdapter>();
        services.AddSingleton<ILogSourceAdapterFactory, LogSourceAdapterFactory>();
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.SqlServer));
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.MySql));
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.PostgreSql));
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.Sqlite));
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.Oracle));
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.MariaDb));
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.Dameng));
        services.AddSingleton<IDatabaseAdapter>(new FreeSqlDatabaseAdapter(DatabaseProvider.Firebird));
        services.AddScoped<GatewayDatabaseInitializer>();
        return services;
    }
}
