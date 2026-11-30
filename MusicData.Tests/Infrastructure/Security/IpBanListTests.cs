using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using MusicData.Infrastructure.Security;

namespace MusicData.Tests.Infrastructure.Security;

public class IpBanListTests
{
    private static readonly IPAddress Client = IPAddress.Parse("203.0.113.7");

    private readonly ManualTime _time = new();

    private IpBanList Create(IpBanOptions? options = null, params string[] exempt) =>
        new(options ?? new IpBanOptions(), exempt, _time, NullLogger<IpBanList>.Instance);

    [Fact]
    public void BansAtThreshold_WithinWindow()
    {
        IpBanList list = Create();

        Assert.False(list.RecordFailure(Client));
        Assert.False(list.RecordFailure(Client));
        Assert.False(list.IsBanned(Client));
        Assert.True(list.RecordFailure(Client));

        Assert.True(list.IsBanned(Client));
        Assert.False(list.IsBanned(IPAddress.Parse("203.0.113.8")));
    }

    [Fact]
    public void GetActiveBans_ListsBansInForce_MostRecentFirst()
    {
        IpBanList list = Create();
        for (int i = 0; i < 3; i++)
            list.RecordFailure(IPAddress.Parse("198.51.100.1"));
        _time.Advance(TimeSpan.FromHours(12));
        for (int i = 0; i < 3; i++)
            list.RecordFailure(Client);

        Assert.Equal(["203.0.113.7", "198.51.100.1"], list.GetActiveBans().Select(ban => ban.Client));

        _time.Advance(TimeSpan.FromHours(13));
        IpBan remaining = Assert.Single(list.GetActiveBans());
        Assert.Equal("203.0.113.7", remaining.Client);
        Assert.Equal(3, remaining.Failures);
    }

    [Fact]
    public void FailuresOutsideWindow_StartOver()
    {
        IpBanList list = Create();

        list.RecordFailure(Client);
        list.RecordFailure(Client);
        _time.Advance(TimeSpan.FromMinutes(11));
        list.RecordFailure(Client);

        Assert.False(list.IsBanned(Client));
    }

    [Fact]
    public void Ban_ExpiresAfterDuration()
    {
        IpBanList list = Create();
        for (int i = 0; i < 3; i++)
            list.RecordFailure(Client);

        _time.Advance(TimeSpan.FromHours(23));
        Assert.True(list.IsBanned(Client));

        _time.Advance(TimeSpan.FromHours(1));
        Assert.False(list.IsBanned(Client));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("10.0.0.5")]       // exempt network
    [InlineData("192.0.2.1")]      // exempt address
    public void ExemptAddresses_AreNeverBanned(string address)
    {
        IpBanList list = Create(null, "10.0.0.0/8", "192.0.2.1");
        IPAddress ip = IPAddress.Parse(address);

        for (int i = 0; i < 10; i++)
            Assert.False(list.RecordFailure(ip));

        Assert.False(list.IsBanned(ip));
    }

    [Fact]
    public void Ipv4MappedAddress_SharesTheIpv4Ban()
    {
        IpBanList list = Create();
        for (int i = 0; i < 3; i++)
            list.RecordFailure(IPAddress.Parse("::ffff:203.0.113.7"));

        Assert.True(list.IsBanned(Client));
    }

    [Fact]
    public void Ipv6_IsBannedPerSlash64()
    {
        IpBanList list = Create();
        list.RecordFailure(IPAddress.Parse("2001:db8:1:2::a"));
        list.RecordFailure(IPAddress.Parse("2001:db8:1:2::b"));
        list.RecordFailure(IPAddress.Parse("2001:db8:1:2:ffff::c"));

        Assert.True(list.IsBanned(IPAddress.Parse("2001:db8:1:2::1234")));
        Assert.False(list.IsBanned(IPAddress.Parse("2001:db8:1:3::a")));
    }

    [Fact]
    public void Disabled_NeverBans()
    {
        IpBanList list = Create(new IpBanOptions { Enabled = false });
        for (int i = 0; i < 10; i++)
            list.RecordFailure(Client);

        Assert.False(list.IsBanned(Client));
    }

    [Fact]
    public void FullFailureTable_IgnoresNewAddresses()
    {
        IpBanList list = Create(new IpBanOptions { MaxEntries = 1, Threshold = 2 });
        list.RecordFailure(IPAddress.Parse("198.51.100.1"));

        list.RecordFailure(Client);
        list.RecordFailure(Client);

        Assert.False(list.IsBanned(Client));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
