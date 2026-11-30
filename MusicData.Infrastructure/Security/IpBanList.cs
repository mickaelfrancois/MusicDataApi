using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using MusicData.Shared.Telemetry;

namespace MusicData.Infrastructure.Security;

/// <summary>
/// In-memory ban list fed by API-key rejections (see <see cref="ApiKeyAuthenticationHandler"/>).
/// An address reaching <see cref="IpBanOptions.Threshold"/> rejections within <see cref="IpBanOptions.Window"/>
/// is banned for <see cref="IpBanOptions.Duration"/>. IPv6 clients are grouped by /64 (one subscriber's
/// allocation), IPv4 by exact address. Bans are lost on restart (deliberate: no persistence).
/// </summary>
internal sealed class IpBanList : IIpBanReader
{
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromMinutes(1);

    private readonly IpBanOptions _options;
    private readonly IPNetwork[] _exempt;
    private readonly TimeProvider _time;
    private readonly ILogger<IpBanList> _logger;

    private readonly ConcurrentDictionary<string, FailureWindow> _failures = new();
    private readonly ConcurrentDictionary<string, IpBan> _bans = new();
    private long _nextPurgeTicks;

    public IpBanList(IpBanOptions options, IEnumerable<string> exempt, TimeProvider time, ILogger<IpBanList> logger)
    {
        _options = options;
        _time = time;
        _logger = logger;
        _exempt = exempt.Select(ParseNetwork).ToArray();
    }

    public bool IsBanned(IPAddress? address)
    {
        if (!_options.Enabled || address is null || _bans.IsEmpty)
            return false;

        string key = ToKey(Normalize(address));
        if (!_bans.TryGetValue(key, out IpBan? ban))
            return false;

        if (ban.BannedUntil > _time.GetUtcNow())
            return true;

        _bans.TryRemove(new KeyValuePair<string, IpBan>(key, ban));
        return false;
    }

    /// <summary>Records one rejected API key. Returns true when this call created a ban.</summary>
    public bool RecordFailure(IPAddress address)
    {
        if (!_options.Enabled)
            return false;

        IPAddress normalized = Normalize(address);
        if (IsExempt(normalized))
            return false;

        string key = ToKey(normalized);
        DateTimeOffset now = _time.GetUtcNow();
        PurgeIfDue(now);

        if (_bans.TryGetValue(key, out IpBan? existing) && existing.BannedUntil > now)
            return false;

        if (_failures.Count >= _options.MaxEntries && !_failures.ContainsKey(key))
            return false;

        FailureWindow window = _failures.AddOrUpdate(
            key,
            _ => new FailureWindow(now, 1),
            (_, current) => now - current.Start >= _options.Window
                ? new FailureWindow(now, 1)
                : current with { Count = current.Count + 1 });

        // Only the caller that actually removes the window bans, so concurrent failures ban (and log) once.
        if (window.Count < _options.Threshold || !_failures.TryRemove(key, out _))
            return false;

        if (_bans.Count >= _options.MaxEntries)
        {
            _logger.LogWarning("IP ban table full ({MaxEntries} entries), a client was not banned.", _options.MaxEntries);
            return false;
        }

        DateTimeOffset bannedUntil = now + _options.Duration;
        _bans[key] = new IpBan(key, now, bannedUntil, window.Count);
        Telemetry.IpBans.Add(1);
        // The address is personal data: never logged. GET /v1/admin/ip-bans (admin key, no-store) shows it.
        _logger.LogWarning("Client banned until {BannedUntil:u} after {Count} rejected API keys.", bannedUntil, window.Count);
        return true;
    }

    /// <summary>Bans still in force, most recent first (admin listing).</summary>
    public IReadOnlyList<IpBan> GetActiveBans()
    {
        DateTimeOffset now = _time.GetUtcNow();
        return _bans.Values.Where(ban => ban.BannedUntil > now).OrderByDescending(ban => ban.BannedAt).ToList();
    }

    /// <summary>Ban key: exact IPv4 address, or the /64 prefix of an IPv6 address.</summary>
    internal static string ToKey(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();

        byte[] bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    // Kestrel's dual-mode sockets report IPv4 clients as ::ffff:a.b.c.d.
    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private bool IsExempt(IPAddress address) =>
        IPAddress.IsLoopback(address) || _exempt.Any(network => network.Contains(address));

    private static IPNetwork ParseNetwork(string value)
    {
        if (IPNetwork.TryParse(value, out IPNetwork network))
            return network;

        IPAddress address = Normalize(IPAddress.Parse(value));
        return new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
    }

    private void PurgeIfDue(DateTimeOffset now)
    {
        long nowTicks = now.UtcTicks;
        long next = Interlocked.Read(ref _nextPurgeTicks);
        if (nowTicks < next || Interlocked.CompareExchange(ref _nextPurgeTicks, nowTicks + PurgeInterval.Ticks, next) != next)
            return;

        foreach (KeyValuePair<string, FailureWindow> entry in _failures)
            if (now - entry.Value.Start >= _options.Window)
                _failures.TryRemove(entry);

        foreach (KeyValuePair<string, IpBan> entry in _bans)
            if (entry.Value.BannedUntil <= now)
                _bans.TryRemove(entry);
    }

    private readonly record struct FailureWindow(DateTimeOffset Start, int Count);
}

/// <param name="Client">Banned address (IPv4) or /64 prefix (IPv6).</param>
/// <param name="Failures">Rejected API keys that triggered the ban.</param>
public sealed record IpBan(string Client, DateTimeOffset BannedAt, DateTimeOffset BannedUntil, int Failures);

/// <summary>Read-only view of the ban list, for the admin endpoint (the list itself stays internal).</summary>
public interface IIpBanReader
{
    IReadOnlyList<IpBan> GetActiveBans();
}
