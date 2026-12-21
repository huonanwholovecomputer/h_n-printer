using Hn.Cloud;
using System.IO;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop.Cloud;

internal sealed record PublisherSession(string DataDirectory, PublisherStore Store, PublisherClient? Client, string? Error) : IDisposable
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
            var options = CloudClientOptions.FromConfig(document.Root, dir);
            if (!options.IsConfigured)
            {
                return new PublisherSession(dir, store, null, "云端未启用或配置不完整（需地址、设备/旧 token、client_id）：请先在设置中配置云端。");
            }

            var token = !string.IsNullOrWhiteSpace(options.DeviceToken) ? options.DeviceToken : options.Token;
            var client = new PublisherClient(new PublisherClientOptions
            {
                ApiUrl = options.ApiUrl,
                Token = token,
                ClientId = options.ClientId,
            });
            return new PublisherSession(dir, store, client, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            return new PublisherSession(dir, store, null, "读取云端配置/打开 publisher.db 失败：" + exception.Message);
        }
    }
}
