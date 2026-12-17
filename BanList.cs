using System.Globalization;
using System.Text.Json;

namespace SharedBanListPlugin;

internal sealed record Ban(long PlayerId, string? Reason, string? IpAddress);

internal sealed class BanList
{
    private readonly Dictionary<long, Ban> _byId = new();
    private readonly Dictionary<string, Ban> _byIp = new();

    public int Count => _byId.Count;
    public int Skipped { get; private set; }

    public Ban? Find(long networkId, string? ipAddress = null)
    {
        if (ipAddress != null && _byIp.TryGetValue(ipAddress, out var ban))
            return ban;

        return _byId.GetValueOrDefault(networkId);
    }

    public static BanList Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected an array of bans.");

        var bans = new BanList();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !TryReadId(row, out var playerId))
            {
                bans.Skipped++;
                continue;
            }

            var ban = new Ban(playerId, ReadString(row, "reason", "Reason"),
                ReadString(row, "ip_address", "IpAddress", "ipAddress"));

            // The PHP API returns newest first. Apply at most one action per client.
            bans._byId.TryAdd(playerId, ban);
            if (!string.IsNullOrWhiteSpace(ban.IpAddress))
                bans._byIp.TryAdd(ban.IpAddress, ban);
        }

        return bans;
    }

    private static bool TryReadId(JsonElement row, out long playerId)
    {
        // GET uses SQL column names. Some deployments return the POST field names.
        playerId = 0;
        if (!row.TryGetProperty("player_id", out var value) &&
            !row.TryGetProperty("PlayerId", out value) &&
            !row.TryGetProperty("playerId", out value))
            return false;

        return value.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out playerId) && playerId != 0,
            JsonValueKind.Number => value.TryGetInt64(out playerId) && playerId != 0,
            _ => false
        };
    }

    private static string? ReadString(JsonElement row, string name, string alternate, string? camelCase = null)
    {
        if (row.TryGetProperty(name, out var value) || row.TryGetProperty(alternate, out value) ||
            (camelCase != null && row.TryGetProperty(camelCase, out value)))
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        return null;
    }
}
