using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hn.Persistence;

/// <summary>
/// 单台打印机档案（按打印队列名索引）。字段与 Python <c>printer_config.PrinterProfile</c> 一致；
/// 未知字段原样保存在 <see cref="ExtensionData"/>（[JsonExtensionData]），写回不丢。
/// </summary>
public sealed class PrinterProfile
{
    [JsonPropertyName("auto_duplex")]
    public bool? AutoDuplex { get; set; }

    [JsonPropertyName("capability_source")]
    public string CapabilitySource { get; set; } = string.Empty;

    [JsonPropertyName("manual_duplex")]
    public bool ManualDuplex { get; set; }

    [JsonPropertyName("first")]
    public string First { get; set; } = "odd";

    [JsonPropertyName("reverse_second")]
    public bool ReverseSecond { get; set; } = true;

    [JsonPropertyName("second_rotate_180")]
    public bool SecondRotate180 { get; set; } = true;

    [JsonPropertyName("verified_at")]
    public string VerifiedAt { get; set; } = string.Empty;

    [JsonPropertyName("verified_by")]
    public string VerifiedBy { get; set; } = string.Empty;

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("speed_samples")]
    public List<List<double>> SpeedSamples { get; set; } = new();

    [JsonPropertyName("stack_capacity")]
    public int StackCapacity { get; set; } = 90;

    [JsonPropertyName("stack_warn_after_sec")]
    public int StackWarnAfterSec { get; set; } = 1800;

    [JsonPropertyName("speed_manual_a")]
    public double SpeedManualA { get; set; }

    [JsonPropertyName("speed_manual_b")]
    public double SpeedManualB { get; set; }

    [JsonPropertyName("gate_ratio")]
    public double GateRatio { get; set; } = 0.5;

    [JsonPropertyName("flip_ready_sec")]
    public double FlipReadySec { get; set; }

    [JsonPropertyName("landscape_fill")]
    public bool LandscapeFill { get; set; } = true;

    [JsonPropertyName("next_order_gate")]
    public bool NextOrderGate { get; set; }

    /// <summary>彩色打印能力：true=彩色机 / false=黑白机 / null=未知（由探测决定）。</summary>
    [JsonPropertyName("supports_color")]
    public bool? SupportsColor { get; set; }

    private string _defaultColorMode = string.Empty;

    /// <summary>本机默认颜色模式覆写：""=跟随全局 | grayscale | bw | color（setter 归一非法值为 ""）。</summary>
    [JsonPropertyName("default_color_mode")]
    public string DefaultColorMode
    {
        get => _defaultColorMode;
        set => _defaultColorMode = PrinterColorPolicy.NormalizeOverride(value);
    }

    /// <summary>未知字段：从旧/新版本 Python 写下的键全部原样保留（回退 Python 不丢键）。</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();
}
