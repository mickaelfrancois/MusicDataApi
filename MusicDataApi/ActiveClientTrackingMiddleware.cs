using MusicData.Shared.Telemetry;

namespace MusicData.Api;

/// <summary>
/// Feeds <see cref="ActiveClientTracker"/> for authenticated calls only. The client is identified by the
/// <c>X-Rok-Install</c> GUID, falling back to the remote IP when the header is missing or not a GUID.
/// The identifier is never logged or stored in clear.
/// </summary>
internal static class ActiveClientTrackingMiddleware
{
    public const string InstallHeader = "X-Rok-Install";

    public static IApplicationBuilder UseActiveClientTracking(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated == true)
            {
                string? id = Guid.TryParse(context.Request.Headers[InstallHeader].ToString(), out Guid install)
                    ? "install:" + install.ToString("N")
                    : context.Connection.RemoteIpAddress is { } ip ? "ip:" + ip : null;

                if (id is not null)
                    context.RequestServices.GetRequiredService<ActiveClientTracker>().Touch(id);
            }

            await next();
        });
}
