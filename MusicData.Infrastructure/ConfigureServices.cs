using System.Threading.RateLimiting;
using LiteDB;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MusicData.Application.Interfaces;
using MusicData.Infrastructure.Concurrency;
using MusicData.Infrastructure.HealthChecks;
using MusicData.Infrastructure.RateLimiting;
using MusicData.Infrastructure.Repositories;
using MusicData.Infrastructure.Security;
using MusicData.Infrastructure.Services;
using MusicData.Infrastructure.Services.CoverArt;
using MusicData.Infrastructure.Services.Fanart;
using MusicData.Infrastructure.Services.LastFm;
using MusicData.Infrastructure.Services.LrcLib;
using MusicData.Infrastructure.Services.LyricsOvh;
using MusicData.Infrastructure.Services.MusicBrainz;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace MusicData.Infrastructure;

public static class ConfigureServices
{
    /// <summary>The app's scheme; also the identity's AuthenticationType once authenticated by it.</summary>
    public const string ApiKeyScheme = "ApiKeyScheme";
    private const string AdminKeyScheme = "AdminKeyScheme";

    /// <summary>Admin key (rok-telemetry); when empty, the admin endpoints are not mapped at all.</summary>
    public const string AdminKeyConfigPath = "AdminSettings:Key";

    public static IServiceCollection AddDataContext(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentException.ThrowIfNullOrEmpty(configuration.GetConnectionString("DefaultConnection"));

        services.AddSingleton<ILiteDatabase, LiteDatabase>(c =>
        {
            return new LiteDatabase(configuration.GetConnectionString("DefaultConnection"));
        });

        services.AddScoped<IArtistRepository, ArtistRepository>();
        services.AddScoped<IAlbumRepository, AlbumRepository>();
        services.AddScoped<ILyricsRepository, LyricsRepository>();

        services.AddHostedService<LiteDbInitializer>();

        services.AddSingleton<IKeyedLocker, KeyedLocker>();

        services.AddHealthChecks()
            .AddCheck<LiteDbHealthCheck>("litedb", tags: ["ready"]);

        return services;
    }

    public static IServiceCollection AddServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddExternalHttpClient<IMusicService, LastFmService, LastFmSettings>(
            configuration, "lastfm", "Services:LastFM",
            client => client.DefaultRequestHeaders.TryAddWithoutValidation("Content-type", "application/json"));

        services.AddExternalHttpClient<IMusicService, MusicBrainzService, MusicBrainzSettings>(
            configuration, "musicbrainz", "Services:MusicBrainz",
            // MusicBrainz frequently answers 503 "busy", mostly on search.
            retriesOnBusy: 2);

        services.AddExternalHttpClient<IMusicService, FanartService, FanartSettings>(
            configuration, "fanart", "Services:Fanart");

        services.AddExternalHttpClient<IMusicService, CoverArtService, CoverArtSettings>(
            configuration, "coverart", "Services:CoverArt");

        services.AddExternalHttpClient<ILyricsService, LyricsOvhService, LyricsOvhSettings>(
            configuration, "lyricsovh", "Services:LyricsOvh");

        services.AddExternalHttpClient<ILyricsService, LrcLibService, LrcLibSettings>(
            configuration, "lrclib", "Services:LrcLib");

        services.AddSingleton<IMusicBrainzLookup>(sp =>
            sp.GetRequiredService<IEnumerable<IMusicService>>().OfType<MusicBrainzService>().Single());

        services.AddSingleton<IMusicAggregator, MusicAggregator>();
        services.AddSingleton<ILyricsAggregator, LyricsAggregator>();

        services.Configure<RateLimitOptions>(configuration.GetSection("ServiceRateLimits"));

        return services;
    }

    public static IServiceCollection AddTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        string? otlpEndpoint = configuration["Telemetry:OTEL_EXPORTER_OTLP_ENDPOINT"]?.TrimEnd('/');
        string? rokKey = configuration["Telemetry:RokKey"];
        bool hasOtlpEndpoint = !string.IsNullOrWhiteSpace(otlpEndpoint);

        OpenTelemetryBuilder otel = services.AddOpenTelemetry()
           .WithTracing(tracingBuilder =>
           {
               tracingBuilder
                   .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("MusicDataApi"))
                   .AddSource("MusicDataApi")
                   .AddAspNetCoreInstrumentation()
                   .AddHttpClientInstrumentation();
           })
           .WithMetrics(metricsBuilder =>
           {
               metricsBuilder
                   .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("MusicDataApi"))
                   .AddMeter("MusicDataApi")
                   // Built-in runtime/host meters (net9+, no extra package): dotnet.* process/GC/thread-pool,
                   // kestrel.* connections, aspnetcore.rate_limiting.*.
                   .AddMeter("System.Runtime", "Microsoft.AspNetCore.Server.Kestrel", "Microsoft.AspNetCore.RateLimiting")
                   .AddAspNetCoreInstrumentation()
                   .AddHttpClientInstrumentation();

               if (hasOtlpEndpoint)
               {
                   // Rok.Telemetry only ingests metrics (deltas per window); traces are not exported.
                   metricsBuilder.AddOtlpExporter((options, readerOptions) =>
                   {
                       options.Endpoint = new Uri(otlpEndpoint! + "/v1/metrics");
                       options.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf;
                       if (!string.IsNullOrEmpty(rokKey))
                           options.Headers = $"X-Rok-Key={rokKey}";
                       readerOptions.TemporalityPreference = MetricReaderTemporalityPreference.Delta;
                   });
               }
           });

        return services;
    }

    public static IServiceCollection AddApiAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        IpBanOptions banOptions = configuration.GetSection(IpBanOptions.SectionName).Get<IpBanOptions>() ?? new IpBanOptions();

        // Proxies are never banned: when a request reaches us without a forwarded client address,
        // RemoteIpAddress is the proxy's, and banning it would ban every client behind it.
        string[] exempt =
        [
            .. banOptions.Exempt,
            .. configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [],
            .. configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [],
        ];

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new IpBanList(
            banOptions, exempt, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<IpBanList>>()));
        services.AddSingleton<IIpBanReader>(sp => sp.GetRequiredService<IpBanList>());

        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = ApiKeyScheme;
            options.DefaultChallengeScheme = ApiKeyScheme;
        })
        .AddScheme<ApiKeySchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyScheme, options =>
        {
            options.TimeProvider = TimeProvider.System;
        })
        // Distinct from the app key: the app key ships inside the mobile app, so it must never unlock admin data.
        .AddScheme<ApiKeySchemeOptions, ApiKeyAuthenticationHandler>(AdminKeyScheme, options =>
        {
            options.TimeProvider = TimeProvider.System;
            options.HeaderName = "X-Admin-Key";
            options.KeyConfigPath = AdminKeyConfigPath;
            options.PreviousKeyConfigPath = null;
        });

        services.AddAuthorization(options =>
        {
            options.AddPolicy("ApiKeyPolicy", policy =>
            {
                policy.AddAuthenticationSchemes(ApiKeyScheme);
                policy.RequireAuthenticatedUser();
            });

            options.AddPolicy("AdminKeyPolicy", policy =>
            {
                policy.AddAuthenticationSchemes(AdminKeyScheme);
                policy.RequireAuthenticatedUser();
            });
        });

        return services;
    }

    public static IServiceCollection AddIpRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        int requestsPerMinute = configuration.GetValue<int?>("RateLimiting:RequestsPerMinute") ?? 60;

        services.AddRateLimiter(options =>
        {
            options.AddPolicy("IpPolicy", httpContext =>
            {
                // Only the connection address (rewritten by UseForwardedHeaders for
                // trusted proxies). Reading X-Forwarded-For here would let any
                // client pick its own rate-limit bucket.
                string clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

                return RateLimitPartition.GetFixedWindowLimiter(clientIp, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = requestsPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0
                });
            });

            options.OnRejected = async (context, ct) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.ContentType = "text/plain";
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await context.HttpContext.Response.WriteAsync("Too many requests. Try again later.", ct);
            };
        });

        return services;
    }

    /// <summary>
    /// Rejects banned addresses with an empty 403. Must run right after UseForwardedHeaders (to see the real
    /// client address) and before the rate limiter and authentication (cheapest possible rejection).
    /// </summary>
    public static WebApplication UseIpBan(this WebApplication app)
    {
        IpBanList banList = app.Services.GetRequiredService<IpBanList>();

        app.Use(async (context, next) =>
        {
            if (banList.IsBanned(context.Connection.RemoteIpAddress))
            {
                // UseStatusCodePages would otherwise fill the empty 403 with a ProblemDetails body.
                if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
                    statusCodePages.Enabled = false;

                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        });

        return app;
    }

    public static WebApplication UseIpRateLimiting(this WebApplication app)
    {
        app.UseRateLimiter();
        return app;
    }
}
