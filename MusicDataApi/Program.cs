using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using MusicData.Api.Endpoints;
using MusicData.Application;
using MusicData.Infrastructure;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Services.AddTelemetry(builder.Configuration);
builder.Services.AddFeatures();
builder.Services.AddDataContext(builder.Configuration);
builder.Services.AddServices(builder.Configuration);

builder.Services.AddSingleton<MusicData.Shared.Telemetry.ActiveClientTracker>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddIpRateLimiting(builder.Configuration);
builder.Services.AddResponseCaching();
builder.Services.AddApiAuthentication(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<MusicData.Api.ExternalServicesExceptionHandler>();

JsonSerializerOptions jsonOptions = new()
{
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
};
builder.Services.AddSingleton(jsonOptions);

builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.PropertyNameCaseInsensitive = jsonOptions.PropertyNameCaseInsensitive;
    opts.SerializerOptions.PropertyNamingPolicy = jsonOptions.PropertyNamingPolicy;
    opts.SerializerOptions.DefaultIgnoreCondition = jsonOptions.DefaultIgnoreCondition;
});

WebApplication app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseForwardedHeaders(MusicData.Api.ForwardedHeadersSetup.Create(app.Configuration));

// Banned addresses (repeated missing/invalid API keys) are turned away before anything else runs.
app.UseIpBan();

if (!app.Environment.IsEnvironment("Docker"))
    app.UseHttpsRedirection();

// Rate limiting must run before authentication so failed API-key attempts
// (401) are throttled too, otherwise the key could be brute-forced freely.
app.UseIpRateLimiting();

app.UseAuthentication();
app.UseAuthorization();
MusicData.Api.ActiveClientTrackingMiddleware.UseActiveClientTracking(app);
app.UseResponseCaching();

app.MapArtistsApiV1();
app.MapAlbumsApiV1();
app.MapLyricsApiV1();
app.MapAdminApiV1(app.Configuration);

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json";
        string result = JsonSerializer.Serialize(new
        {
            status = report.Status.ToString(),
            duration = report.TotalDuration,
            entries = report.Entries.ToDictionary(
                e => e.Key,
                e => new
                {
                    status = e.Value.Status.ToString(),
                    duration = e.Value.Duration
                })
        });
        await context.Response.WriteAsync(result);
    }
});
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
});

await app.RunAsync();


// Exposed so MusicData.Tests can use WebApplicationFactory<Program> for end-to-end tests.
public partial class Program { }

