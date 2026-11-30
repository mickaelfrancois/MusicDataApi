using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using MusicData.Infrastructure;
using MusicData.Infrastructure.Security;
using MusicData.Shared.Telemetry;

namespace MusicData.Api.Endpoints;

/// <summary>
/// Admin read endpoints, pulled by rok-telemetry. Authenticated by <c>X-Admin-Key</c> (never the app key)
/// and only mapped when <c>AdminSettings:Key</c> is set: without it they answer 404 like any unknown route.
/// </summary>
public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminApiV1(this IEndpointRouteBuilder app, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration[ConfigureServices.AdminKeyConfigPath]))
            return app;

        RouteGroupBuilder api = app.MapGroup("v1/admin")
            .RequireAuthorization("AdminKeyPolicy")
            .RequireRateLimiting("IpPolicy");

        api.MapGet("/ip-bans", GetIpBans)
            .Produces<IReadOnlyList<IpBan>>(StatusCodes.Status200OK)
            .DisableAntiforgery();

        return app;
    }

    public static IResult GetIpBans([FromServices] IIpBanReader bans, HttpContext httpContext)
    {
        using Activity? activity = Telemetry.ActivitySource.StartActivity("GetIpBans", ActivityKind.Server);

        IReadOnlyList<IpBan> result = bans.GetActiveBans();
        activity?.SetTag("ip_bans.count", result.Count);

        // Personal data (client addresses): never stored by any cache.
        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(result);
    }
}
