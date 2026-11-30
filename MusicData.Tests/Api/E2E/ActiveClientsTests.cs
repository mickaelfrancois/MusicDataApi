using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MusicData.Shared.Telemetry;

namespace MusicData.Tests.Api.E2E;

public class ActiveClientsTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private static async Task<(int Count, HttpResponseMessage Response)> CallAsync(
        WebApplicationFactory<Program> factory, Action<HttpClient> configure, bool authenticated = true)
    {
        using HttpClient client = factory.CreateClient();
        if (authenticated)
            client.DefaultRequestHeaders.Add("X-Api-Key", MusicDataApiFactory.TestApiKey);
        configure(client);
        HttpResponseMessage response = await client.GetAsync("/v1/artists/byName/Unknown");
        return (factory.Services.GetRequiredService<ActiveClientTracker>().CountSince(Window), response);
    }

    [Fact]
    public async Task InstallHeader_CountsOneClient_PerDistinctGuid()
    {
        using MusicDataApiFactory factory = new();
        Guid a = Guid.NewGuid();

        await CallAsync(factory, c => c.DefaultRequestHeaders.Add("X-Rok-Install", a.ToString()));
        (int same, _) = await CallAsync(factory, c => c.DefaultRequestHeaders.Add("X-Rok-Install", a.ToString()));
        (int two, _) = await CallAsync(factory, c => c.DefaultRequestHeaders.Add("X-Rok-Install", Guid.NewGuid().ToString()));

        Assert.Equal(1, same);
        Assert.Equal(2, two);
    }

    [Fact]
    public async Task MissingOrInvalidHeader_FallsBackToIp_AsOneClient()
    {
        // TestServer has no remote address; inject one ahead of the whole pipeline.
        using MusicDataApiFactory root = new();
        using WebApplicationFactory<Program> factory = root.WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddTransient<IStartupFilter, FixedIpFilter>()));

        await CallAsync(factory, _ => { });
        (int count, _) = await CallAsync(factory, c => c.DefaultRequestHeaders.Add("X-Rok-Install", "not-a-guid"));

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task UnauthenticatedCalls_AreIgnored()
    {
        using MusicDataApiFactory factory = new();

        (int count, HttpResponseMessage response) = await CallAsync(
            factory, c => c.DefaultRequestHeaders.Add("X-Rok-Install", Guid.NewGuid().ToString()), authenticated: false);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task AdminCalls_AreIgnored()
    {
        using MusicDataApiFactory root = new();
        using WebApplicationFactory<Program> factory = root.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["AdminSettings:Key"] = "admin-key" })));
        using HttpClient admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", "admin-key");
        admin.DefaultRequestHeaders.Add("X-Rok-Install", Guid.NewGuid().ToString());

        HttpResponseMessage response = await admin.GetAsync("/v1/admin/ip-bans");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, factory.Services.GetRequiredService<ActiveClientTracker>().CountSince(Window));
    }

    [Fact]
    public async Task InstallValue_IsNeverEchoedInResponse()
    {
        using MusicDataApiFactory factory = new();
        string id = Guid.NewGuid().ToString();

        (_, HttpResponseMessage response) = await CallAsync(factory, c => c.DefaultRequestHeaders.Add("X-Rok-Install", id));

        string everything = response.ToString() + await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(id, everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(id.Replace("-", ""), everything, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FixedIpFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, n) =>
            {
                ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
                return n(ctx);
            });
            next(app);
        };
    }
}
