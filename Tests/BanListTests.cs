using System.Text.Json;
using Xunit;

namespace SharedBanListPlugin.Tests;

public class BanListTests
{
    [Fact]
    public void ReadsPhpResponseAndLegacyNamesWithoutRoundingIds()
    {
        var bans = BanList.Parse("""
            [
              {"player_id":"76561198000000001","player_name":"Player","reason":"test","timestamp":"2025-01-02 03:04:05","server":"A","ip_address":"192.0.2.1"},
              {"PlayerId":9223372036854775807,"Reason":"legacy","IpAddress":"192.0.2.2"},
              {"playerId":"-123","reason":null,"ipAddress":null}
            ]
            """);

        Assert.Equal(3, bans.Count);
        Assert.Equal(0, bans.Skipped);
        Assert.Equal(new Ban(76561198000000001, "test", "192.0.2.1"), bans.Find(76561198000000001));
        Assert.Equal(new Ban(long.MaxValue, "legacy", "192.0.2.2"), bans.Find(123, "192.0.2.2"));
        Assert.Equal(new Ban(-123, null, null), bans.Find(-123));
        Assert.Null(bans.Find(76561198000000000));
    }

    [Fact]
    public void InvalidRowsDoNotDiscardValidBansOrCauseIpMatches()
    {
        var bans = BanList.Parse("""
            [null, 1, {}, {"player_id":null}, {"player_id":" "}, {"player_id":"oops","ip_address":"192.0.2.4"},
             {"player_id":9223372036854775808}, {"player_id":0}, {"player_id":1.5}, {"player_id":true},
             {"player_id":"42","reason":"newest"}, {"player_id":42,"reason":"older"}]
            """);

        Assert.Equal(1, bans.Count);
        Assert.Equal(10, bans.Skipped);
        Assert.Null(bans.Find(123, "192.0.2.4"));
        Assert.Equal("newest", bans.Find(42)?.Reason);
    }

    [Fact]
    public void EmptyListIsValidButApiErrorsAreNotLists()
    {
        Assert.Equal(0, BanList.Parse("[]").Count);
        Assert.Throws<JsonException>(() => BanList.Parse("""{"error":"unauthorized"}"""));
        Assert.ThrowsAny<JsonException>(() => BanList.Parse("["));
    }
}
