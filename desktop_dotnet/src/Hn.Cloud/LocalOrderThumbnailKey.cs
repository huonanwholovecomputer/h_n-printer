using System.Security.Cryptography;
using System.Text;

namespace Hn.Cloud;

/// <summary>
/// 本地单缩略图的稳定键（硬规矩 16）：`(订单号, order_files.file_name)`。
///   · 本地单 order_files.file_id 恒空、源文件从未上传；order_files.id 每次上报 DELETE+重插会变 ⇒ 都不能当键；
///   · name 必须是 `order_files.file_name`（= job.display_name or basename(...)），**不是** original_name；
///   · 服务端按 `md5(name.strip().lower())` 归一存储，本类给出同一归一口径供查询/缓存键使用；
///   · 展示名 `FileName` 原样保留（上传 payload 的 name 必须原样，服务端自己归一）。
/// </summary>
public sealed record LocalOrderThumbnailKey(string OrderNumber, string FileName, string FileNameMd5)
{
    public static string HashFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var normalized = fileName.Trim().ToLowerInvariant();
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public static LocalOrderThumbnailKey Create(string orderNumber, string fileName)
    {
        var order = (orderNumber ?? "").Trim();
        if (order.Length == 0) throw new ArgumentException("订单号不能为空", nameof(orderNumber));
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("文件名（order_files.file_name）不能为空", nameof(fileName));
        return new LocalOrderThumbnailKey(order, fileName, HashFileName(fileName));
    }
}
