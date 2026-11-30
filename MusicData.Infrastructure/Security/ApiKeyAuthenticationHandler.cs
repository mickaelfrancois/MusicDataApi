using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using MusicData.Shared.Telemetry;

namespace MusicData.Infrastructure.Security;

/// <summary>Which header carries the key and where the expected keys live; one instance per scheme.</summary>
internal sealed class ApiKeySchemeOptions : AuthenticationSchemeOptions
{
    public string HeaderName { get; set; } = "X-Api-Key";
    public string KeyConfigPath { get; set; } = "ApiKeySettings:Key";
    public string? PreviousKeyConfigPath { get; set; } = "ApiKeySettings:PreviousKey";
}

/// <summary>
/// Shared by the app scheme (<c>X-Api-Key</c>) and the admin scheme (<c>X-Admin-Key</c>): a rejected key
/// on either counts toward the same IP ban.
/// </summary>
internal sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeySchemeOptions>
{
    private readonly IConfiguration _configuration;
    private readonly IpBanList _banList;

    public ApiKeyAuthenticationHandler(IOptionsMonitor<ApiKeySchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration, IpBanList banList)
        : base(options, logger, encoder)
    {
        _configuration = configuration;
        _banList = banList;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Server misconfiguration is not the client's fault: a plain failure, never counted toward a ban.
        string? configuredApiKey = _configuration[Options.KeyConfigPath];
        if (string.IsNullOrWhiteSpace(configuredApiKey))
            return Task.FromResult(AuthenticateResult.Fail("API Key not configured on server."));

        // Requests issued by a web page (cross-site <img>, fetch…) are refused before the key is even looked at,
        // and never counted toward a ban: otherwise any page could get its visitors' address (and the app on
        // the same network) banned. The native app never sends these headers, and a page cannot forge them.
        // Spoofing them from a script gains nothing either: the key is not checked, so nothing can be guessed.
        if (IsBrowserCrossOriginRequest(Request.Headers))
            return Task.FromResult(AuthenticateResult.Fail("Browser requests are not accepted."));

        if (!Request.Headers.TryGetValue(Options.HeaderName, out StringValues headerValues))
            return Task.FromResult(AuthenticateResult.Fail(new ApiKeyRejectedException("missing")));

        string? providedApiKey = headerValues.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(providedApiKey))
            return Task.FromResult(AuthenticateResult.Fail(new ApiKeyRejectedException("missing")));

        if (!IsApiKeyValid(providedApiKey, configuredApiKey, Options.PreviousKeyConfigPath is { } previousPath ? _configuration[previousPath] : null))
            return Task.FromResult(AuthenticateResult.Fail(new ApiKeyRejectedException("invalid")));

        Claim[] claims = new[] { new Claim(ClaimTypes.NameIdentifier, Scheme.Name) };
        ClaimsIdentity identity = new(claims, Scheme.Name);
        ClaimsPrincipal principal = new(identity);
        AuthenticationTicket ticket = new(principal, Scheme.Name);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    /// <summary>
    /// Counts the rejection toward an IP ban. Done on challenge, not in <see cref="HandleAuthenticateAsync"/>:
    /// the default scheme authenticates every request (health probes, unknown routes…), while a challenge
    /// only happens when an endpoint actually requires the key.
    /// </summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        AuthenticateResult result = await HandleAuthenticateOnceSafeAsync();
        if (result.Failure is ApiKeyRejectedException rejected)
        {
            Telemetry.AuthFailures.Add(1, new KeyValuePair<string, object?>("reason", rejected.Reason));

            if (Context.Connection.RemoteIpAddress is { } address)
                _banList.RecordFailure(address);
        }

        await base.HandleChallengeAsync(properties);
    }

    /// <summary>
    /// True for a request a browser sent on behalf of a page: an <c>Origin</c> header, or a <c>Sec-Fetch-Site</c>
    /// other than <c>none</c> (<c>none</c> = typed in the address bar, which a page cannot trigger).
    /// </summary>
    internal static bool IsBrowserCrossOriginRequest(IHeaderDictionary headers) =>
        headers.ContainsKey(HeaderNames.Origin)
        || (headers.TryGetValue("Sec-Fetch-Site", out StringValues site) && !string.Equals(site.ToString(), "none", StringComparison.OrdinalIgnoreCase));

    private static bool IsApiKeyValid(string providedApiKey, string configuredApiKey, string? previousApiKey)
    {
        // Hash both sides so FixedTimeEquals compares equal-length buffers and
        // the key length is not leaked through timing.
        byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedApiKey));

        // Non-short-circuit '|': both keys are always compared, so timing does not tell which one matched.
        // PreviousKey only exists during a rotation, so old app versions are not rejected (and banned).
        return Matches(providedHash, configuredApiKey)
             | (!string.IsNullOrWhiteSpace(previousApiKey) && Matches(providedHash, previousApiKey));
    }

    private static bool Matches(byte[] providedHash, string apiKey) =>
        CryptographicOperations.FixedTimeEquals(providedHash, SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));

    /// <summary>The client's fault (missing or wrong key), as opposed to a server-side misconfiguration.</summary>
    private sealed class ApiKeyRejectedException(string reason) : Exception($"API key {reason}.")
    {
        public string Reason { get; } = reason;
    }
}
