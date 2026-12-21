using System.Text.Json;
using Hn.Contracts.Json;

namespace Hn.Backend.Tests;

public class FlexibleJsonTests
{
    private sealed class DynamicDto
    {
        public bool IsFree { get; set; }
        public bool? Flag { get; set; }
        public bool AutoPrint { get; set; }
        public int Copies { get; set; }
        public int? MaybeCopies { get; set; }
        public long PageCount { get; set; }
        public double PricePerPage { get; set; }
        public double? MaybePrice { get; set; }
        public decimal TotalPrice { get; set; }
        public decimal? MaybeTotal { get; set; }
        public string Remark { get; set; } = "";
        public string? NullableRemark { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? ScheduledAt { get; set; }
    }

    [Fact]
    public void Sqlite_zero_one_and_loose_values_map_to_booleans()
    {
        var dto = FlexibleJson.Deserialize<DynamicDto>("""
            {"isFree":0,"flag":1,"autoPrint":"yes","copies":2,"maybeCopies":"3","pageCount":"12",
             "pricePerPage":"0.25","maybePrice":1,"totalPrice":"12.50","maybeTotal":false,
             "remark":null,"nullableRemark":null,"createdAt":"2026-12-21 08:00:00",
             "scheduledAt":"2026-12-21 09:30:00"}
            """)!;
        Assert.False(dto.IsFree);
        Assert.True(dto.Flag);
        Assert.True(dto.AutoPrint);
        Assert.Equal(2, dto.Copies);
        Assert.Equal(3, dto.MaybeCopies);
        Assert.Equal(12L, dto.PageCount);
        Assert.Equal(0.25, dto.PricePerPage, 6);
        Assert.Equal(1.0, dto.MaybePrice!.Value, 6);
        Assert.Equal(12.50m, dto.TotalPrice);
        Assert.Equal(0m, dto.MaybeTotal);
        Assert.Equal("", dto.Remark);
        Assert.Equal("", dto.NullableRemark);

        var alt = FlexibleJson.Deserialize<DynamicDto>("""
            {"isFree":1,"flag":0,"autoPrint":1,"copies":1.0,"maybeCopies":null,"pageCount":null,
             "pricePerPage":"bad","maybePrice":"","totalPrice":true,"maybeTotal":null,
             "remark":123,"nullableRemark":false,"createdAt":"2026-12-21 08:00:00"}
            """)!;
        Assert.True(alt.IsFree);
        Assert.False(alt.Flag);
        Assert.True(alt.AutoPrint);
        Assert.Equal(1, alt.Copies);
        Assert.Null(alt.MaybeCopies);
        Assert.Equal(0L, alt.PageCount);
        Assert.Equal(0, alt.PricePerPage);
        Assert.Null(alt.MaybePrice);
        Assert.Equal(1m, alt.TotalPrice);
        Assert.Null(alt.MaybeTotal);
        Assert.Equal("123", alt.Remark);
        Assert.Equal("false", alt.NullableRemark);
    }

    [Fact]
    public void Naive_beijing_time_is_utc_plus_eight_and_roundtrips_without_timezone_drift()
    {
        var parsed = FlexibleJson.ParseBeijingTime("2026-12-21 00:30:00");
        Assert.Equal(TimeSpan.FromHours(8), parsed.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 16, 30, 0, TimeSpan.Zero), parsed.ToUniversalTime());
        Assert.Equal("2026-12-21 00:30:00", FlexibleJson.FormatBeijingTime(parsed));

        var dto = FlexibleJson.Deserialize<DynamicDto>("""
            {"createdAt":"2026-12-21 00:30:00","scheduledAt":"2026-12-20T16:30:00Z"}
            """)!;
        Assert.Equal(TimeSpan.FromHours(8), dto.CreatedAt.Offset);
        Assert.Equal(dto.CreatedAt.ToUniversalTime(), dto.ScheduledAt!.Value.ToUniversalTime());
        Assert.Equal("2026-12-21 00:30:00", dto.ScheduledAt.Value.ToString("yyyy-MM-dd HH:mm:ss"));
        var json = FlexibleJson.Serialize(dto);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("2026-12-21 00:30:00", doc.RootElement.GetProperty("createdAt").GetString());
        Assert.Equal("2026-12-21 00:30:00", doc.RootElement.GetProperty("scheduledAt").GetString());
        Assert.Equal("", doc.RootElement.GetProperty("remark").GetString());
        Assert.False(doc.RootElement.GetProperty("isFree").GetBoolean());
        Assert.Equal(0m, doc.RootElement.GetProperty("totalPrice").GetDecimal());
    }

    [Fact]
    public void Direct_element_helpers_and_invalid_time_are_safe()
    {
        using var doc = JsonDocument.Parse("""{"s":null,"i":"42","d":"1,234.5","b":"1","t":"not-a-time","z":"2026-12-21T08:00:00+08:00"}""");
        var r = doc.RootElement;
        Assert.Equal("", FlexibleJson.ReadString(r.GetProperty("s")));
        Assert.Equal(42, FlexibleJson.ReadInt(r.GetProperty("i")));
        Assert.Equal(1234.5, FlexibleJson.ReadDouble(r.GetProperty("d")), 6);
        Assert.True(FlexibleJson.ReadBool(r.GetProperty("b")));
        Assert.Null(FlexibleValues.ReadDateTimeOffset(r.GetProperty("t")));
        Assert.Null(FlexibleValues.ParseDateTimeOffset("not-a-time"));
        Assert.Equal(TimeSpan.FromHours(8), FlexibleJson.ParseBeijingTime(r.GetProperty("z").GetString()).Offset);
    }
}
