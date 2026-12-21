using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hn.Contracts.Json;

/// <summary>
/// Python 动态 JSON → C# 强类型 DTO 的统一宽松读取基座（opt-in，不改 System.Text.Json 默认行为）。
/// 覆盖：SQLite 0/1 布尔、null/"" 混用、无时区北京时间（yyyy-MM-dd HH:mm:ss 按 UTC+08:00）、
/// 数值/字符串/布尔混用；写出一律规范化（bool/数字/字符串、北京时间格式）。
/// </summary>
public static class FlexibleJson
{
    public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    public const string BeijingFormat = "yyyy-MM-dd HH:mm:ss";

    public static JsonSerializerOptions CreateOptions(bool writeIndented = false)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            WriteIndented = writeIndented,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new FlexibleJsonConverterFactory());
        return options;
    }

    public static JsonSerializerOptions Default { get; } = CreateOptions();

    public static T? Deserialize<T>(string json, JsonSerializerOptions? options = null) =>
        JsonSerializer.Deserialize<T>(json, options ?? Default);

    public static string Serialize<T>(T value, JsonSerializerOptions? options = null) =>
        JsonSerializer.Serialize(value, options ?? Default);

    public static string ReadString(JsonElement element) => FlexibleValues.ReadString(element);
    public static bool ReadBool(JsonElement element, bool fallback = false) => FlexibleValues.ReadBool(element, fallback);
    public static int ReadInt(JsonElement element, int fallback = 0) => FlexibleValues.ReadInt(element, fallback);
    public static long ReadLong(JsonElement element, long fallback = 0) => FlexibleValues.ReadLong(element, fallback);
    public static double ReadDouble(JsonElement element, double fallback = 0) => FlexibleValues.ReadDouble(element, fallback);
    public static decimal ReadDecimal(JsonElement element, decimal fallback = 0) => FlexibleValues.ReadDecimal(element, fallback);
    public static DateTimeOffset? ReadBeijingTime(JsonElement element) => FlexibleValues.ReadDateTimeOffset(element);
    public static DateTimeOffset ParseBeijingTime(string? value) => FlexibleValues.ParseDateTimeOffset(value) ?? default;
    public static string FormatBeijingTime(DateTimeOffset value) => value.ToOffset(BeijingOffset).ToString(BeijingFormat, CultureInfo.InvariantCulture);
}

public static class FlexibleValues
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string ReadString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => element.GetRawText(),
        _ => element.GetRawText(),
    };

    public static bool? TryReadBool(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Null or JsonValueKind.Undefined: return null;
            case JsonValueKind.Number:
                if (element.TryGetDecimal(out var d)) return d != 0m;
                return null;
            case JsonValueKind.String:
                var text = (element.GetString() ?? "").Trim().ToLowerInvariant();
                if (text is "true" or "1" or "yes" or "on") return true;
                if (text is "false" or "0" or "no" or "off" or "") return false;
                return null;
            default: return null;
        }
    }

    public static bool ReadBool(JsonElement element, bool fallback = false) => TryReadBool(element) ?? fallback;

    public static decimal? TryReadDecimal(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetDecimal(out var d)) return d;
                if (element.TryGetDouble(out var dbl) && double.IsFinite(dbl)) return (decimal)dbl;
                return null;
            case JsonValueKind.String:
                var text = (element.GetString() ?? "").Trim();
                if (text.Length == 0) return null;
                if (decimal.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, Inv, out var parsed)) return parsed;
                return null;
            case JsonValueKind.True: return 1m;
            case JsonValueKind.False: return 0m;
            default: return null;
        }
    }

    public static decimal ReadDecimal(JsonElement element, decimal fallback = 0) => TryReadDecimal(element) ?? fallback;
    public static double ReadDouble(JsonElement element, double fallback = 0) => (double)ReadDecimal(element, (decimal)fallback);
    public static long ReadLong(JsonElement element, long fallback = 0)
    {
        var value = TryReadDecimal(element);
        if (value is null) return fallback;
        if (value.Value > long.MaxValue || value.Value < long.MinValue) return fallback;
        return (long)Math.Truncate(value.Value);
    }
    public static int ReadInt(JsonElement element, int fallback = 0)
    {
        var value = ReadLong(element, fallback);
        return value > int.MaxValue || value < int.MinValue ? fallback : (int)value;
    }

    public static DateTimeOffset? ReadDateTimeOffset(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? ParseDateTimeOffset(element.GetString()) : null;

    public static DateTimeOffset? ParseDateTimeOffset(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        // 无时区字符串是后端/数据库的北京时间本地墙钟：必须按 UTC+08:00 解释，不能跟主机时区漂。
        string[] localFormats = { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" };
        if (DateTime.TryParseExact(text, localFormats, Inv, DateTimeStyles.None, out var local))
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.FromHours(8));
        if (DateTimeOffset.TryParse(text, Inv, DateTimeStyles.RoundtripKind, out var withZone))
            return withZone.ToOffset(TimeSpan.FromHours(8));
        return null;
    }
}

public sealed class FlexibleJsonConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert)
    {
        var t = Nullable.GetUnderlyingType(typeToConvert) ?? typeToConvert;
        return t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(double)
            || t == typeof(decimal) || t == typeof(string) || t == typeof(DateTimeOffset);
    }

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var underlying = Nullable.GetUnderlyingType(typeToConvert);
        var nullable = underlying is not null;
        var t = underlying ?? typeToConvert;
        Type converter = t == typeof(bool) ? (nullable ? typeof(NullableBoolConverter) : typeof(BoolConverter))
            : t == typeof(int) ? (nullable ? typeof(NullableIntConverter) : typeof(IntConverter))
            : t == typeof(long) ? (nullable ? typeof(NullableLongConverter) : typeof(LongConverter))
            : t == typeof(double) ? (nullable ? typeof(NullableDoubleConverter) : typeof(DoubleConverter))
            : t == typeof(decimal) ? (nullable ? typeof(NullableDecimalConverter) : typeof(DecimalConverter))
            : t == typeof(string) ? typeof(StringConverter)
            : t == typeof(DateTimeOffset) ? (nullable ? typeof(NullableBeijingTimeConverter) : typeof(BeijingTimeConverter))
            : throw new NotSupportedException(typeToConvert.FullName);
        return (JsonConverter)Activator.CreateInstance(converter)!;
    }

    private abstract class NullableAware<T> : JsonConverter<T?> where T : struct
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
            try { return ReadValue(doc.RootElement); }
            catch (FormatException) { return null; }
        }
        protected abstract T? ReadValue(JsonElement element);
        public override void Write(Utf8JsonWriter writer, T? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue(); else WriteValue(writer, value.Value);
        }
        protected abstract void WriteValue(Utf8JsonWriter writer, T value);
    }

    private abstract class NonNullAware<T> : JsonConverter<T> where T : struct
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return ReadValue(doc.RootElement) ?? default;
        }
        protected abstract T? ReadValue(JsonElement element);
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => WriteValue(writer, value);
        protected abstract void WriteValue(Utf8JsonWriter writer, T value);
    }

    private sealed class BoolConverter : NonNullAware<bool>
    {
        protected override bool? ReadValue(JsonElement e) => FlexibleValues.TryReadBool(e);
        protected override void WriteValue(Utf8JsonWriter w, bool v) => w.WriteBooleanValue(v);
    }
    private sealed class NullableBoolConverter : NullableAware<bool>
    {
        protected override bool? ReadValue(JsonElement e) => FlexibleValues.TryReadBool(e);
        protected override void WriteValue(Utf8JsonWriter w, bool v) => w.WriteBooleanValue(v);
    }
    private sealed class IntConverter : NonNullAware<int>
    {
        protected override int? ReadValue(JsonElement e) => FlexibleValues.ReadInt(e);
        protected override void WriteValue(Utf8JsonWriter w, int v) => w.WriteNumberValue(v);
    }
    private sealed class NullableIntConverter : NullableAware<int>
    {
        protected override int? ReadValue(JsonElement e) => FlexibleValues.TryReadDecimal(e) is { } d && d <= int.MaxValue && d >= int.MinValue ? (int)Math.Truncate(d) : null;
        protected override void WriteValue(Utf8JsonWriter w, int v) => w.WriteNumberValue(v);
    }
    private sealed class LongConverter : NonNullAware<long>
    {
        protected override long? ReadValue(JsonElement e) => FlexibleValues.ReadLong(e);
        protected override void WriteValue(Utf8JsonWriter w, long v) => w.WriteNumberValue(v);
    }
    private sealed class NullableLongConverter : NullableAware<long>
    {
        protected override long? ReadValue(JsonElement e) => FlexibleValues.TryReadDecimal(e) is { } d && d <= long.MaxValue && d >= long.MinValue ? (long)Math.Truncate(d) : null;
        protected override void WriteValue(Utf8JsonWriter w, long v) => w.WriteNumberValue(v);
    }
    private sealed class DoubleConverter : NonNullAware<double>
    {
        protected override double? ReadValue(JsonElement e) => FlexibleValues.ReadDouble(e);
        protected override void WriteValue(Utf8JsonWriter w, double v) => w.WriteNumberValue(v);
    }
    private sealed class NullableDoubleConverter : NullableAware<double>
    {
        protected override double? ReadValue(JsonElement e) => FlexibleValues.TryReadDecimal(e) is { } d ? (double)d : null;
        protected override void WriteValue(Utf8JsonWriter w, double v) => w.WriteNumberValue(v);
    }
    private sealed class DecimalConverter : NonNullAware<decimal>
    {
        protected override decimal? ReadValue(JsonElement e) => FlexibleValues.ReadDecimal(e);
        protected override void WriteValue(Utf8JsonWriter w, decimal v) => w.WriteNumberValue(v);
    }
    private sealed class NullableDecimalConverter : NullableAware<decimal>
    {
        protected override decimal? ReadValue(JsonElement e) => FlexibleValues.TryReadDecimal(e);
        protected override void WriteValue(Utf8JsonWriter w, decimal v) => w.WriteNumberValue(v);
    }
    private sealed class StringConverter : JsonConverter<string?>
    {
        public override bool HandleNull => true;
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return FlexibleValues.ReadString(doc.RootElement);
        }
        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteStringValue(value ?? "");
    }
    private sealed class BeijingTimeConverter : NonNullAware<DateTimeOffset>
    {
        protected override DateTimeOffset? ReadValue(JsonElement e) => FlexibleValues.ReadDateTimeOffset(e);
        protected override void WriteValue(Utf8JsonWriter w, DateTimeOffset v) => w.WriteStringValue(FlexibleJson.FormatBeijingTime(v));
    }
    private sealed class NullableBeijingTimeConverter : NullableAware<DateTimeOffset>
    {
        protected override DateTimeOffset? ReadValue(JsonElement e) => FlexibleValues.ReadDateTimeOffset(e);
        protected override void WriteValue(Utf8JsonWriter w, DateTimeOffset v) => w.WriteStringValue(FlexibleJson.FormatBeijingTime(v));
    }
}
