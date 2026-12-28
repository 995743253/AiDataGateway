using AiDataGateway.Api.Endpoints;
using AiDataGateway.Application;
using AiDataGateway.Application.Abstractions;
using AiDataGateway.Application.Security;
using AiDataGateway.Api.Realtime;
using AiDataGateway.Infrastructure;
using AiDataGateway.Infrastructure.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.FileProviders;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using System.Threading.RateLimiting;

namespace AiDataGateway.Api;

public sealed class GatewayWebHost : IAsyncDisposable
{
    private readonly WebApplication _application;

    private GatewayWebHost(WebApplication application, Uri baseAddress)
    {
        _application = application;
        BaseAddress = baseAddress;
    }

    public Uri BaseAddress { get; }

    /// <summary>Root service provider, exposed so the release smoke test can drive real service pipelines.</summary>
    public IServiceProvider Services => _application.Services;

    public static async Task<GatewayWebHost> StartAsync(GatewayHostOptions options, CancellationToken cancellationToken = default)
    {
        var webRoot = options.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Directory.CreateDirectory(webRoot);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(GatewayWebHost).Assembly.FullName,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole();
        builder.Logging.AddDebug();

        var baseAddress = new Uri($"http://127.0.0.1:{options.Port}/");
        var listenAddress = NormalizeListenAddress(options.ListenAddress);
        var listenHost = listenAddress.Contains(':', StringComparison.Ordinal) ? $"[{listenAddress}]" : listenAddress;
        builder.WebHost.UseUrls($"http://{listenHost}:{options.Port}/");
        builder.Services.AddApplication();
        builder.Services.AddSingleton<GatewayEventHub>();
        builder.Services.AddSingleton<IGatewayEventPublisher>(services => services.GetRequiredService<GatewayEventHub>());
        builder.Services.AddInfrastructure(storage =>
        {
            storage.BasePath = options.StoragePath;
            storage.ProtectKeysWithDpapi = !options.UseEphemeralCertificates;
        });
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter("admin-recovery", limiter =>
            {
                limiter.PermitLimit = 5;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
                limiter.AutoReplenishment = true;
            });
        });
        builder.Services.AddAuthentication(authentication =>
            {
                authentication.DefaultAuthenticateScheme = "Gateway";
                authentication.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
            })
            .AddPolicyScheme("Gateway", "Cookie or OAuth bearer", policy =>
            {
                policy.ForwardDefaultSelector = context =>
                    context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme
                        : IdentityConstants.ApplicationScheme;
            });

        builder.Services.AddOpenIddict()
            .AddServer(server =>
            {
                server.SetIssuer(baseAddress);
                server.SetAuthorizationEndpointUris("/connect/authorize");
                server.SetTokenEndpointUris("/connect/token");
                server.SetEndSessionEndpointUris("/connect/logout");
                server.SetRevocationEndpointUris("/connect/revocation");
                server.AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange();
                server.AllowClientCredentialsFlow();
                server.AllowRefreshTokenFlow();
                server.RegisterScopes(
                    OpenIddictConstants.Scopes.OpenId,
                    OpenIddictConstants.Scopes.Profile,
                    OpenIddictConstants.Scopes.Email,
                    OpenIddictConstants.Scopes.OfflineAccess,
                    GatewayScopes.DataSourceRead,
                    GatewayScopes.QueryExecute,
                    GatewayScopes.ChangeSubmit,
                    GatewayScopes.ChangeApprove,
                    GatewayScopes.AuditRead,
                    GatewayScopes.LogRead,
                    GatewayScopes.MetricsRead,
                    GatewayScopes.PlatformRead,
                    GatewayScopes.PlatformChangeSubmit,
                    GatewayScopes.Admin);
                if (options.UseEphemeralCertificates)
                {
                    server.AddEphemeralEncryptionKey();
                    server.AddEphemeralSigningKey();
                }
                else
                {
                    server.AddDevelopmentEncryptionCertificate();
                    server.AddDevelopmentSigningCertificate();
                }
                server.DisableAccessTokenEncryption();
                server.UseAspNetCore()
                    .DisableTransportSecurityRequirement()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .EnableEndSessionEndpointPassthrough()
                    .EnableStatusCodePagesIntegration();
            })
            .AddValidation(validation =>
            {
                validation.UseLocalServer();
                validation.EnableTokenEntryValidation();
                validation.UseAspNetCore();
            });

        var app = builder.Build();
        app.UseExceptionHandler(exceptionHandler => exceptionHandler.Run(async context =>
        {
            var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
            context.Response.StatusCode = feature?.Error is KeyNotFoundException ? StatusCodes.Status404NotFound : StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { message = feature?.Error.Message ?? "Unexpected error." });
        }));
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(webRoot),
            OnPrepareResponse = context =>
            {
                // index.html must revalidate or WebView2 serves a stale shell
                // while the hashed asset filenames have already changed.
                var headers = context.Context.Response.Headers;
                headers.CacheControl = context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                    ? "no-cache"
                    : "public,max-age=31536000,immutable";
            }
        });
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapGet("/api/health", () => Results.Ok(new { status = "ok", version = typeof(GatewayWebHost).Assembly.GetName().Version?.ToString() }));
        app.MapSetupEndpoints();
        app.MapAuthEndpoints();
        app.MapOAuthEndpoints();
        app.MapAdminEndpoints();
        app.MapSettingsEndpoints();
        app.MapGatewayEndpoints();
        app.MapProjectLogEndpoints();
        app.MapToolboxEndpoints();
        app.MapCustomModuleEndpoints();
        app.MapMonitoringEndpoints();
        app.MapPlatformEndpoints();
        app.MapMcpEndpoints(baseAddress);
        app.MapRealtimeEndpoints();
        app.MapFallback(async context =>
        {
            var index = Path.Combine(webRoot, "index.html");
            if (File.Exists(index))
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.SendFileAsync(index);
                return;
            }

            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync("<html><body><h2>AiDataGateway is running</h2><p>Build the Vue application to enable the management UI.</p></body></html>");
        });

        // ConfigureAwait(false) throughout this startup chain: the Desktop shell blocks the
        // WPF UI thread on StartAsync, so continuations must never be posted back to its
        // SynchronizationContext (deadlock otherwise, e.g. once an extension registry exists).
        var scope = app.Services.CreateAsyncScope();
        try
        {
            await scope.ServiceProvider.GetRequiredService<GatewayDatabaseInitializer>().InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
        await app.Services.GetRequiredService<GatewayExtensionManager>().InitializeAsync(cancellationToken).ConfigureAwait(false);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        return new GatewayWebHost(app, baseAddress);
    }

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync();
        await _application.DisposeAsync();
    }

    private static string NormalizeListenAddress(string? value)
    {
        var address = string.IsNullOrWhiteSpace(value) ? "127.0.0.1" : value.Trim();
        if (string.Equals(address, "localhost", StringComparison.OrdinalIgnoreCase)) return "127.0.0.1";
        if (System.Net.IPAddress.TryParse(address, out _)) return address;
        throw new ArgumentException("ListenAddress must be an IPv4 or IPv6 address.", nameof(value));
    }
}
