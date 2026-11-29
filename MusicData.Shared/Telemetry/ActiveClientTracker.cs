using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MusicData.Shared.Telemetry;

/// <summary>
/// Counts distinct clients seen recently without keeping or exposing any identifier: each client id
/// is reduced to a keyed hash (HMAC-SHA256 truncated to 64 bits, random key per process) mapped to its
/// last-seen time. Nothing here is ever logged, exported or returned; only counts leave through
/// <see cref="CountSince"/>.
/// </summary>
public sealed class ActiveClientTracker
{
    public const int MaxEntries = 100_000;

    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(60);

    private readonly byte[] _salt = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<ulong, long> _lastSeen = new();
    private readonly TimeProvider _time;

    public ActiveClientTracker() : this(TimeProvider.System) { }

    public ActiveClientTracker(TimeProvider time)
    {
        _time = time;
        Current = this;
    }

    /// <summary>The tracker read by the <c>musicdata.clients.active</c> gauge (last one created; a single singleton in production).</summary>
    public static ActiveClientTracker? Current { get; private set; }

    /// <summary>Records that <paramref name="clientId"/> was just seen. Ignored once the table is full and the id is new.</summary>
    public void Touch(string clientId)
    {
        ulong key = BitConverter.ToUInt64(HMACSHA256.HashData(_salt, Encoding.UTF8.GetBytes(clientId)), 0);
        long now = _time.GetTimestamp();

        if (_lastSeen.Count >= MaxEntries && !_lastSeen.ContainsKey(key))
            return;

        _lastSeen[key] = now;
    }

    /// <summary>Distinct clients seen within <paramref name="window"/>. Also purges entries older than 60 minutes.</summary>
    public int CountSince(TimeSpan window)
    {
        long now = _time.GetTimestamp();
        long retentionCutoff = now - ToTicks(Retention);
        long windowCutoff = now - ToTicks(window);
        int count = 0;

        foreach (KeyValuePair<ulong, long> entry in _lastSeen)
        {
            if (entry.Value < retentionCutoff)
                _lastSeen.TryRemove(entry);
            else if (entry.Value >= windowCutoff)
                count++;
        }

        return count;
    }

    private long ToTicks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);
}
