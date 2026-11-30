using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MusicData.Tests.Api.E2E;

/// <summary>
/// Each test builds its own host: the ban list is a singleton and would leak bans between tests.
/// TestServer has no remote address, so <see cref="RemoteIpFromHeader"/> sets it from a test header.
/// </summary>
public class IpBanTests : IClassFixture<MusicDataApiFactory>
{
    private const string TestIpHeader = "X-Test-Remote-Ip";
    private const string ProtectedPath = "/v1/artists/byName/Foo";
    private const string AdminPath = "/v1/admin/ip-bans";
    private const string AdminKey = "test-admin-key";

    private readonly MusicDataApiFactory _factory;

    public IpBanTests(MusicDataApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task InvalidKeysReachingThreshold_BanTheIp_WithAnEmpty403()
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient attacker = CreateClient(host, "203.0.113.10", "wrong-key");

        for (int i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.GetAsync(ProtectedPath)).StatusCode);

        // Even the right key is refused now, and nothing is said about why.
        using HttpClient sameIp = CreateClient(host, "203.0.113.10", MusicDataApiFactory.TestApiKey);
        HttpResponseMessage banned = await sameIp.GetAsync(ProtectedPath);
        Assert.Equal(HttpStatusCode.Forbidden, banned.StatusCode);
        Assert.Empty(await banned.Content.ReadAsByteArrayAsync());

        // Another address is unaffected.
        using HttpClient other = CreateClient(host, "203.0.113.11", MusicDataApiFactory.TestApiKey);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task MissingKey_CountsTowardTheBan()
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = CreateClient(host, "203.0.113.20", apiKey: null);

        for (int i = 0; i < 3; i++)
            await client.GetAsync(ProtectedPath);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(ProtectedPath)).StatusCode);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData("Origin", "https://evil.example")]
    public async Task BrowserRequests_AreRefused_WithoutCountingTowardTheBan(string header, string value)
    {
        // A malicious page making its visitors' browser hit the API must not get their address banned.
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient browser = CreateClient(host, "203.0.113.90", apiKey: null);
        browser.DefaultRequestHeaders.Add(header, value);

        for (int i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(ProtectedPath)).StatusCode);

        using HttpClient app = CreateClient(host, "203.0.113.90", MusicDataApiFactory.TestApiKey);
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task BrowserRequests_AreRefused_EvenWithTheRightKey()
    {
        // Spoofing the headers from a script must not turn into an unbanned key oracle.
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = CreateClient(host, "203.0.113.91", MusicDataApiFactory.TestApiKey);
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task AddressBarRequests_StillCountTowardTheBan()
    {
        // Sec-Fetch-Site: none cannot be triggered by a page, so it gets no exemption.
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = CreateClient(host, "203.0.113.92", "wrong-key");
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "none");

        for (int i = 0; i < 3; i++)
            await client.GetAsync(ProtectedPath);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task ServerWithoutConfiguredKey_NeverBans()
    {
        using WebApplicationFactory<Program> host = CreateHost(new() { ["ApiKeySettings:Key"] = "" });
        using HttpClient client = CreateClient(host, "203.0.113.30", "whatever");

        for (int i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task UnauthenticatedHealthAndUnknownRoutes_DoNotCount()
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient anonymous = CreateClient(host, "203.0.113.40", apiKey: null);

        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/health/live")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/wp-login.php")).StatusCode);
        }

        using HttpClient app = CreateClient(host, "203.0.113.40", MusicDataApiFactory.TestApiKey);
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task PreviousKey_IsAcceptedDuringRotation()
    {
        using WebApplicationFactory<Program> host = CreateHost(new()
        {
            ["ApiKeySettings:Key"] = "new-key",
            ["ApiKeySettings:PreviousKey"] = MusicDataApiFactory.TestApiKey,
        });

        using HttpClient oldApp = CreateClient(host, "203.0.113.50", MusicDataApiFactory.TestApiKey);
        using HttpClient newApp = CreateClient(host, "203.0.113.51", "new-key");

        Assert.Equal(HttpStatusCode.NotFound, (await oldApp.GetAsync(ProtectedPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await newApp.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task AdminEndpoint_ListsActiveBans_WithAdminKeyOnly()
    {
        using WebApplicationFactory<Program> host = CreateHost(new() { ["AdminSettings:Key"] = AdminKey });
        using HttpClient attacker = CreateClient(host, "203.0.113.60", "wrong-key");
        for (int i = 0; i < 3; i++)
            await attacker.GetAsync(ProtectedPath);

        using HttpClient admin = CreateClient(host, "198.51.100.1", apiKey: null);
        admin.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);
        HttpResponseMessage response = await admin.GetAsync(AdminPath);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        JsonElement[] bans = (await response.Content.ReadFromJsonAsync<JsonElement[]>())!;
        JsonElement ban = Assert.Single(bans);
        Assert.Equal("203.0.113.60", ban.GetProperty("client").GetString());
        Assert.Equal(3, ban.GetProperty("failures").GetInt32());
        Assert.True(ban.GetProperty("bannedUntil").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(23));
    }

    [Fact]
    public async Task AdminEndpoint_RefusesTheAppKey_AndCountsItTowardTheBan()
    {
        using WebApplicationFactory<Program> host = CreateHost(new() { ["AdminSettings:Key"] = AdminKey });
        using HttpClient client = CreateClient(host, "203.0.113.70", MusicDataApiFactory.TestApiKey);

        for (int i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(AdminPath)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(ProtectedPath)).StatusCode);
    }

    [Fact]
    public async Task AdminEndpoint_IsNotMapped_WithoutAdminKey()
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = CreateClient(host, "203.0.113.80", MusicDataApiFactory.TestApiKey);
        client.DefaultRequestHeaders.Add("X-Admin-Key", "anything");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(AdminPath)).StatusCode);
    }

    // Settings go through ConfigureAppConfiguration, registered after the factory's in-memory
    // collection so they win (UseSetting would be overridden by it).
    private WebApplicationFactory<Program> CreateHost(Dictionary<string, string?>? settings = null) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter, RemoteIpFromHeader>());
            if (settings is not null)
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> host, string remoteIp, string? apiKey)
    {
        HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestIpHeader, remoteIp);
        if (apiKey is not null)
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    private sealed class RemoteIpFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[TestIpHeader].ToString(), out IPAddress? ip))
                    context.Connection.RemoteIpAddress = ip;
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
