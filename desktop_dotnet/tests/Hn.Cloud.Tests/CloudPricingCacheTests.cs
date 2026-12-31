using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudPricingCacheTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-pricing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Normalize_keeps_only_valid_scalars_and_numeric_maps_and_allows_zero_cover_price()
    {
        var normalized = CloudPricing.Normalize(JsonNode.Parse("""
        {
          "simplex_price": 0.3, "duplex_price": 0.4, "cover_page_price": 0,
          "delivery_percentages": { "A": 0, "B": 5.5, "bad": "5", "bool": true },
          "urgency_prices": { "高": 0.15, "低": 0 },
          "unknown": "dropped"
        }
        """));
        Assert.Equal(0.3, normalized["simplex_price"]!.GetValue<double>(), 9);
        Assert.Equal(0.4, normalized["duplex_price"]!.GetValue<double>(), 9);
        Assert.Equal(0.0, normalized["cover_page_price"]!.GetValue<double>(), 9);
        Assert.False(normalized.ContainsKey("unknown"));
        Assert.Equal(2, normalized["delivery_percentages"]!.AsObject().Count);
        Assert.Equal(0.0, normalized["delivery_percentages"]!["A"]!.GetValue<double>(), 9);
        Assert.False(normalized["delivery_percentages"]!.AsObject().ContainsKey("bad"));
        Assert.Equal(2, normalized["urgency_prices"]!.AsObject().Count);

        var rejected = CloudPricing.Normalize(JsonNode.Parse("""
        { "simplex_price": 0, "duplex_price": -1, "cover_page_price": -0.1,
          "delivery_percentages": { "bad": "5", "bool": true }, "urgency_prices": {} }
        """));
        Assert.Empty(rejected);
        Assert.Empty(CloudPricing.Normalize(JsonNode.Parse("[1,2]")));
        Assert.Empty(CloudPricing.Normalize(null));
    }

    [Fact]
    public void Save_then_load_roundtrip_is_atomic_and_preserves_metadata()
    {
        var dir = TempDir();
        try
        {
            var cache = new CloudPricingCache(dir);
            Assert.Equal(Path.Combine(dir, "pricing_cache.json"), cache.FilePath);
            Assert.Null(cache.Load());
            Assert.Null(cache.LoadWithMeta());
            var now = new DateTimeOffset(2026, 12, 20, 23, 25, 0, TimeSpan.FromHours(8));
            var saved = cache.Save(JsonNode.Parse("""
            { "simplex_price": 0.3, "duplex_price": 0.4, "cover_page_price": 0.1,
              "delivery_percentages": { "A": 5 }, "urgency_prices": { "高": 0.15 }, "junk": 1 }
            """), source: "cloud", now: now);
            Assert.NotNull(saved);
            Assert.True(File.Exists(cache.FilePath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp", SearchOption.AllDirectories));
            var loaded = cache.LoadWithMeta();
            Assert.NotNull(loaded);
            Assert.Equal("cloud", loaded!.Source);
            Assert.Equal("2026-12-20 23:25:00", loaded.FetchedAt);
            Assert.Equal(0.3, loaded.Pricing["simplex_price"]!.GetValue<double>(), 9);
            Assert.Equal(5.0, loaded.Pricing["delivery_percentages"]!["A"]!.GetValue<double>(), 9);
            Assert.False(loaded.Pricing.ContainsKey("junk"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Invalid_save_does_not_overwrite_and_corrupt_cache_loads_null_then_valid_save_recovers()
    {
        var dir = TempDir();
        try
        {
            var cache = new CloudPricingCache(dir);
            Assert.NotNull(cache.Save(JsonNode.Parse("{\"simplex_price\":0.3}")));
            Assert.Null(cache.Save(JsonNode.Parse("{\"simplex_price\":0}")));
            Assert.Null(cache.Save(null));
            Assert.Equal(0.3, cache.Load()!["simplex_price"]!.GetValue<double>(), 9);

            File.WriteAllText(cache.FilePath, "{broken");
            Assert.Null(cache.Load());
            Assert.Null(cache.LoadWithMeta());
            Assert.NotNull(cache.Save(JsonNode.Parse("{\"simplex_price\":0.5,\"duplex_price\":0.7}")));
            Assert.Equal(0.5, cache.Load()!["simplex_price"]!.GetValue<double>(), 9);
            Assert.Equal("cloud", cache.LoadWithMeta()!.Source);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Color_prices_are_normalized_only_when_positive_and_roundtrip_through_cache()
    {
        var normalized = CloudPricing.Normalize(JsonNode.Parse("""
        {
          "simplex_price": 0.3, "duplex_price": 0.4,
          "color_simplex_price": 0.5, "color_duplex_price": 0.8
        }
        """));
        Assert.Equal(0.5, normalized["color_simplex_price"]!.GetValue<double>(), 9);
        Assert.Equal(0.8, normalized["color_duplex_price"]!.GetValue<double>(), 9);

        var rejected = CloudPricing.Normalize(JsonNode.Parse("""
        {
          "color_simplex_price": 0, "color_duplex_price": -0.1
        }
        """));
        Assert.False(rejected.ContainsKey("color_simplex_price"));
        Assert.False(rejected.ContainsKey("color_duplex_price"));

        var dir = TempDir();
        try
        {
            var cache = new CloudPricingCache(dir);
            Assert.NotNull(cache.Save(JsonNode.Parse("""
            { "simplex_price": 0.3, "duplex_price": 0.4, "color_simplex_price": 0.45, "color_duplex_price": 0.65 }
            """)));
            var loaded = cache.Load();
            Assert.NotNull(loaded);
            Assert.Equal(0.45, loaded!["color_simplex_price"]!.GetValue<double>(), 9);
            Assert.Equal(0.65, loaded["color_duplex_price"]!.GetValue<double>(), 9);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
