using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence;

/// <summary>
/// W1 设置与数据：print_config.json 的保真文档模型。
/// 根对象整体保存在 <see cref="Root"/>，本模型不认识的键（根级/嵌套任意层）原样保留；
/// 只对明确点名修改的键赋值，不做“反序列化→重写固定字段集合”的整对象覆盖。
/// 读取损坏文件/非对象根一律抛 InvalidDataException，绝不返回空文档覆盖坏文件（UI/存储层必须先提示）。
/// </summary>
public sealed class PrintConfigDocument
{
    internal PrintConfigDocument(JsonObject root, bool exists)
    {
        Root = root ?? throw new ArgumentNullException(nameof(root));
        Exists = exists;
    }

    /// <summary>源文件是否存在；新建文档为 false，首次 Save 后置 true。</summary>
    public bool Exists { get; internal set; }

    /// <summary>完整根对象（保序，含未知键）。调用方直接改它时自行承担类型/键名正确性。</summary>
    public JsonObject Root { get; }

    public IReadOnlyList<string> Keys => Root.Select(p => p.Key).ToList();

    public bool Contains(string key) => Root.ContainsKey(key);

    public JsonNode? GetNode(string key) => Root.TryGetPropertyValue(key, out var node) ? node : null;

    public string? GetString(string key)
    {
        var node = GetNode(key);
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return null;
    }

    public int? GetInt(string key)
    {
        var node = GetNode(key);
        return ReadInt(node);
    }

    public double? GetDouble(string key)
    {
        var node = GetNode(key);
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<decimal>(out var dec))
            {
                return (double)dec;
            }
        }

        return null;
    }

    public bool? GetBool(string key)
    {
        var node = GetNode(key);
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return null;
    }

    public decimal? GetDecimal(string key)
    {
        var node = GetNode(key);
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<decimal>(out var dec))
        {
            return dec;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            try
            {
                return (decimal)d;
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        return null;
    }

    public void SetString(string key, string? value)
    {
        if (value is null)
        {
            Root.Remove(key);
        }
        else
        {
            Root[key] = JsonValue.Create(value);
        }
    }

    public void SetInt(string key, int? value)
    {
        if (value is null)
        {
            Root.Remove(key);
        }
        else
        {
            Root[key] = JsonValue.Create(value.Value);
        }
    }

    public void SetDouble(string key, double? value)
    {
        if (value is null)
        {
            Root.Remove(key);
        }
        else
        {
            Root[key] = JsonValue.Create(value.Value);
        }
    }

    public void SetDecimal(string key, decimal? value)
    {
        if (value is null)
        {
            Root.Remove(key);
        }
        else
        {
            Root[key] = JsonValue.Create(value.Value);
        }
    }

    public void SetBool(string key, bool? value)
    {
        if (value is null)
        {
            Root.Remove(key);
        }
        else
        {
            Root[key] = JsonValue.Create(value.Value);
        }
    }

    public void SetNode(string key, JsonNode? value)
    {
        if (value is null)
        {
            Root.Remove(key);
        }
        else
        {
            Root[key] = value;
        }
    }

    // 常用设置的类型化便捷入口（只读写原始值，不替代 Python master 的归一规则；非法旧值留给上层校验/界面处理）。
    public string? PaperSize { get => GetString("paper_size"); set => SetString("paper_size", value); }
    public string? ScaleMode { get => GetString("scale_mode"); set => SetString("scale_mode", value); }
    public int? ScalePercent { get => GetInt("scale_percent"); set => SetInt("scale_percent", value); }
    public bool? BlankSplitAsk { get => GetBool("blank_split_ask"); set => SetBool("blank_split_ask", value); }
    public double? BlankSplitThresholdManual { get => GetDouble("blank_split_threshold_manual"); set => SetDouble("blank_split_threshold_manual", value); }
    public double? BlankSplitThresholdAuto { get => GetDouble("blank_split_threshold_auto"); set => SetDouble("blank_split_threshold_auto", value); }
    public int? BlankSplitMinBlanks { get => GetInt("blank_split_min_blanks"); set => SetInt("blank_split_min_blanks", value); }
    public int? BigJobChunkSides { get => GetInt("big_job_chunk_sides"); set => SetInt("big_job_chunk_sides", value); }
    public int? BigJobChunkThreshold { get => GetInt("big_job_chunk_threshold"); set => SetInt("big_job_chunk_threshold", value); }
    public int? BigJobChunkPauseMs { get => GetInt("big_job_chunk_pause_ms"); set => SetInt("big_job_chunk_pause_ms", value); }
    public bool? PrinterHealthGate { get => GetBool("printer_health_gate"); set => SetBool("printer_health_gate", value); }
    public decimal? SimplexPrice { get => GetDecimal("simplex_price"); set => SetDecimal("simplex_price", value); }
    public decimal? DuplexPrice { get => GetDecimal("duplex_price"); set => SetDecimal("duplex_price", value); }
    public decimal? ColorSimplexPrice { get => GetDecimal("color_simplex_price"); set => SetDecimal("color_simplex_price", value); }
    public decimal? ColorDuplexPrice { get => GetDecimal("color_duplex_price"); set => SetDecimal("color_duplex_price", value); }
    public bool? CloudEnabled { get => GetBool("cloud_enabled"); set => SetBool("cloud_enabled", value); }

    private static int? ReadInt(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var i))
            {
                return i;
            }

            if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue)
            {
                return (int)l;
            }

            if (value.TryGetValue<double>(out var d) && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue)
            {
                return (int)d;
            }
        }

        return null;
    }
}

/// <summary>
/// W1 设置与数据：print_config.json 的读写/迁移前备份/原子落盘。
///   · 读取：损坏 JSON/根非对象 → InvalidDataException；文件不存在 → Exists=false 空文档；
///   · 保存：先对现有文件做 .bak 备份（迁移前备份），再同目录临时文件 + File.Move(overwrite) 原子替换；
///     写入失败清理临时文件、不破坏原文件/备份；UTF-8 无 BOM、缩进与中文不转义（Python master 可读）；
///   · 未知字段保真：整棵 JsonObject 读写，不“重建成已知字段清单”；
///   · 测试/调用方显式传路径，绝不默认访问真实 %APPDATA%。
/// </summary>
public static class PrintConfigStore
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>迁移前备份文件路径（与 print_config.json 同目录）。</summary>
    public static string BackupPathFor(string configPath) => Path.GetFullPath(configPath) + ".bak";

    public static PrintConfigDocument Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            return new PrintConfigDocument(new JsonObject(), exists: false);
        }

        var raw = File.ReadAllText(full, Encoding.UTF8);
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(raw, nodeOptions: new JsonNodeOptions { PropertyNameCaseInsensitive = false });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"print_config.json 无法解析，拒绝覆盖：{exception.Message}", exception);
        }

        if (parsed is not JsonObject root)
        {
            throw new InvalidDataException("print_config.json 根不是对象，拒绝覆盖");
        }

        return new PrintConfigDocument(root, exists: true);
    }

    /// <summary>
    /// 原子保存文档；<paramref name="createBackup"/>=true 且现有文件存在时先写 `.bak`（迁移前备份）。
    /// 返回备份路径（未创建备份时为 null）。
    /// </summary>
    public static string? Save(string path, PrintConfigDocument document, bool createBackup = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(document);
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("配置路径缺少目录：" + path, nameof(path));
        }

        Directory.CreateDirectory(directory);
        string? backupPath = null;
        if (createBackup && File.Exists(full))
        {
            backupPath = BackupPathFor(full);
            File.Copy(full, backupPath, overwrite: true);
        }

        var tmp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, document.Root.ToJsonString(WriteOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, full, overwrite: true);
            document.Exists = true;
            return backupPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    /// <summary>读取 → 调用方修改已知/点名键 → 原子保存（默认含备份）；mutate 抛异常时不写盘。</summary>
    public static PrintConfigDocument Update(
        string path,
        Action<PrintConfigDocument> mutate,
        bool createBackup = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(mutate);
        var document = Read(path);
        mutate(document);
        Save(path, document, createBackup);
        return document;
    }

    /// <summary>从 `.bak` 恢复配置：先复制到同目录临时文件再原子替换（备份不存在抛 FileNotFoundException）。</summary>
    public static void RestoreBackup(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var backup = BackupPathFor(full);
        if (!File.Exists(backup))
        {
            throw new FileNotFoundException("print_config.json 备份不存在：" + backup, backup);
        }

        var tmp = full + "." + Guid.NewGuid().ToString("N") + ".restore";
        try
        {
            File.Copy(backup, tmp, overwrite: true);
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }
    }
}
