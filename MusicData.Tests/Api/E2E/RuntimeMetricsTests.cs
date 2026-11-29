using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit.Abstractions;

namespace MusicData.Tests.Api.E2E;

/// <summary>
/// Pins the runtime/host instruments that Rok.Telemetry whitelists. A <see cref="MeterListener"/>
/// sees the same instruments the OpenTelemetry pipeline exports (the OTel SDK is just another listener).
/// </summary>
public class RuntimeMetricsTests(MusicDataApiFactory factory, ITestOutputHelper output) : IClassFixture<MusicDataApiFactory>
{
    private sealed record Seen(string Meter, string Name, string Type, string? Unit, SortedSet<string> TagKeys, HashSet<string> Points);

    private static readonly string[] Expected =
    [
        "dotnet.process.cpu.time", "dotnet.process.cpu.count", "dotnet.process.memory.working_set",
        "dotnet.gc.collections", "dotnet.gc.heap.total_allocated", "dotnet.gc.last_collection.heap.size",
        "dotnet.thread_pool.thread.count", "dotnet.thread_pool.queue.length",
        "dotnet.exceptions", "http.server.request.duration", "http.server.active_requests",
    ];

    [Fact]
    public async Task RuntimeAndHostInstruments_AreEmitted_WithExpectedShape()
    {
        ConcurrentDictionary<string, Seen> seen = new();
        using MeterListener listener = new()
        {
            InstrumentPublished = (inst, l) =>
            {
                if (inst.Meter.Name is "System.Runtime" or "Microsoft.AspNetCore.Server.Kestrel"
                    or "Microsoft.AspNetCore.RateLimiting" or "Microsoft.AspNetCore.Hosting")
                    l.EnableMeasurementEvents(inst);
            }
        };
        void Record<T>(Instrument inst, ReadOnlySpan<KeyValuePair<string, object?>> tags) where T : struct
        {
            Seen s = seen.GetOrAdd(inst.Name, _ => new Seen(inst.Meter.Name, inst.Name,
                inst.GetType().Name.Replace("`1", ""), inst.Unit, [], []));
            lock (s)
            {
                foreach (KeyValuePair<string, object?> t in tags) s.TagKeys.Add(t.Key);
                s.Points.Add(string.Join(",", tags.ToArray().OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}")));
            }
        }
        listener.SetMeasurementEventCallback<long>((i, _, t, _) => Record<long>(i, t));
        listener.SetMeasurementEventCallback<int>((i, _, t, _) => Record<int>(i, t));
        listener.SetMeasurementEventCallback<double>((i, _, t, _) => Record<double>(i, t));
        listener.Start();

        using HttpClient client = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/v1/artists/byName/x")).StatusCode);
        try { throw new InvalidOperationException("probe"); } catch (InvalidOperationException) { }
        listener.RecordObservableInstruments();

        foreach (Seen s in seen.Values.OrderBy(s => s.Name))
            output.WriteLine($"{s.Name} | {s.Type} | {s.Unit} | tags=[{string.Join(",", s.TagKeys)}] | points={s.Points.Count}");

        foreach (string name in Expected)
            Assert.True(seen.ContainsKey(name), $"Missing instrument {name}");
    }

    /// <summary>TestServer bypasses Kestrel, so the kestrel.* meter is checked against a real loopback Kestrel host.</summary>
    [Fact]
    public async Task KestrelInstruments_AreEmitted_OnRealKestrelHost()
    {
        ConcurrentDictionary<string, string> seen = new();
        using MeterListener listener = new()
        {
            InstrumentPublished = (inst, l) =>
            {
                if (inst.Meter.Name == "Microsoft.AspNetCore.Server.Kestrel") l.EnableMeasurementEvents(inst);
            }
        };
        void Record(Instrument inst, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            seen[inst.Name] = $"{inst.GetType().Name.Replace("`1", "")} | {inst.Unit} | tags=[{string.Join(",", tags.ToArray().Select(t => t.Key).Order())}]";
        listener.SetMeasurementEventCallback<long>((i, _, t, _) => Record(i, t));
        listener.SetMeasurementEventCallback<int>((i, _, t, _) => Record(i, t));
        listener.SetMeasurementEventCallback<double>((i, _, t, _) => Record(i, t));
        listener.Start();

        WebApplicationBuilder b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = b.Build();
        app.MapGet("/ping", () => "ok");
        await app.StartAsync();
        string url = app.Urls.First();
        using (HttpClient c = new() { BaseAddress = new Uri(url) })
            Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/ping")).StatusCode);
        listener.RecordObservableInstruments();
        await app.StopAsync();

        foreach (KeyValuePair<string, string> kv in seen.OrderBy(k => k.Key))
            output.WriteLine($"{kv.Key} | {kv.Value}");
        Assert.True(seen.ContainsKey("kestrel.active_connections"), "Missing kestrel.active_connections");
    }
}
