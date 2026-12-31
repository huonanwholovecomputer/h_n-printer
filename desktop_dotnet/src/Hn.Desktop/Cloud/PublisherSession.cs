using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Persistence;

namespace Hn.Desktop.Cloud;

internal sealed record PublisherSession(
    string DataDirectory,
    PublisherStore Store,
    PublisherClient? Client,
    string? Error,
    string OwnerName = "",
    decimal SimplexPrice = 0.30m,
    decimal DuplexPrice = 0.40m,
    decimal ColorSimplexPrice = 0.40m,
    decimal ColorDuplexPrice = 0.60m,
    bool CloudEnabled = false) : IDisposable
{
    public bool IsConfigured => Client is not null;

    public void Dispose() => Client?.Dispose();
}

internal static class PublisherSessionFactory
{
    /// <summary>按 print_config.json 的云端配置创建 publisher 会话；publisher.db 固定放数据目录，不自行读 %APPDATA%。</summary>
    public static PublisherSession Create(string dataDirectory)
    {
        var dir = Path.GetFullPath(dataDirectory);
        var store = new PublisherStore(Path.Combine(dir, "publisher.db"));
        try
        {
            var document = PrintConfigStore.Read(Path.Combine(dir, "print_config.json"));
            var root = document.Root;
            var ownerName = ReadString(root["cloud_owner_name"]);
            var simplex = ReadDecimal(root["price_simplex"], 0.30m);
            var duplex = ReadDecimal(root["price_duplex"], 0.40m);
            var colorSimplex = ReadDecimal(root["color_simplex_price"], 0.40m);
            var colorDuplex = ReadDecimal(root["color_duplex_price"], 0.60m);
            var cloudEnabled = ReadBool(root["cloud_enabled"]);
            var options = CloudClientOptions.FromConfig(root, dir);
            if (!options.IsConfigured)
            {
                return new PublisherSession(
                    dir,
                    store,
                    null,
                    "云端未启用或配置不完整（需地址、设备/旧 token、client_id）：请先在设置中配置云端。",
                    ownerName,
                    simplex,
                    duplex,
                    colorSimplex,
                    colorDuplex,
                    cloudEnabled);
            }

            var token = !string.IsNullOrWhiteSpace(options.DeviceToken) ? options.DeviceToken : options.Token;
            var client = new PublisherClient(new PublisherClientOptions
            {
                ApiUrl = options.ApiUrl,
                Token = token,
                ClientId = options.ClientId,
            });
            return new PublisherSession(dir, store, client, null, ownerName, simplex, duplex, colorSimplex, colorDuplex, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            return new PublisherSession(dir, store, null, "读取云端配置/打开 publisher.db 失败：" + exception.Message);
        }
    }

    private static string ReadString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    private static decimal ReadDecimal(JsonNode? node, decimal fallback)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<decimal>(out var m) && m > 0) return m;
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && d > 0) return (decimal)d;
            if (v.TryGetValue<string>(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0) return parsed;
        }
        return fallback;
    }

    private static bool ReadBool(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<int>(out var i)) return i != 0;
        }
        return false;
    }
}
