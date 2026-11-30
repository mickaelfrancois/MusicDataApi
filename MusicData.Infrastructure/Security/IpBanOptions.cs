namespace MusicData.Infrastructure.Security;

/// <summary>
/// Bound from the <c>IpBan</c> configuration section. The mobile app always sends a valid
/// <c>X-Api-Key</c>, so repeated missing/invalid keys from one address are treated as hostile.
/// </summary>
public sealed class IpBanOptions
{
    public const string SectionName = "IpBan";

    public bool Enabled { get; set; } = true;

    /// <summary>Rejected keys within <see cref="Window"/> that trigger a ban.</summary>
    public int Threshold { get; set; } = 3;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan Duration { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Addresses or CIDR networks never banned (monitoring, office…). Loopback and the
    /// <c>ForwardedHeaders</c> proxies/networks are always added: banning a proxy would ban every client.
    /// </summary>
    public string[] Exempt { get; set; } = [];

    /// <summary>Upper bound of each in-memory table, so address rotation (IPv6) cannot exhaust memory.</summary>
    public int MaxEntries { get; set; } = 100_000;
}
