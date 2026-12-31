using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Core.Presentation;
using Hn.Documents.External;
using Hn.Documents.Presentation;
using Hn.Raster;

namespace Hn.Documents.Tests;

public class PptConversionCacheTests
{
    private static PptPrinterBackend Backend(
        bool powerpoint,
        bool wps,
        bool libreOffice,
        IPptComRunner? com = null,
        IExternalProcessRunner? external = null)
    {
        return new PptPrinterBackend
        {
            Probe = () => new PptEngineAvailability(powerpoint, wps, libreOffice),
            ComRunner = com,
            ExternalRunner = external,
            LibreOfficeLocator = _ => "soffice.exe",
            ComTimeout = TimeSpan.FromSeconds(5),
        };
    }

    private static string ValidPptx(TempDirectory temp, string name = "deck.pptx")
    {
        var path = temp.Combine(name);
        PptFixtures.CreatePptx(path);
        return path;
    }

    private static string MarkerPdf(string marker)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn_cache_marker_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "marker.pdf");
        PptTestPdf.Write(path, text: marker);
        return path;
    }

    [Fact]
    public async Task Different_layouts_and_orientation_use_distinct_cache_files_and_hit_without_calling_engine()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var cacheDir = temp.Combine("cache");
        var com = new FakePptComRunner
        {
            Handler = call =>
            {
                var marker = call.Options.Layout == PptOptions.LayoutSlides
                    ? "DEFAULT"
                    : call.Options.SlidesPerPage == 6 ? "SIX" : "FOUR";
                PptTestPdf.Write(call.OutputPdfPath, text: marker);
                return new PptComRunResult(
                    true,
                    null,
                    OptionsApplied: FakePptComRunner.DefaultApplied(call.Options),
                    Layout: call.Options.Layout);
            },
        };
        var backend = Backend(true, false, false, com);
        var md5 = PptConversionCache.ComputeMd5(input);
        var defaultOptions = new PptLayoutOptions();
        var sixUp = new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, SlidesPerPage = 6 };
        var fourUp = new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, SlidesPerPage = 4 };

        var defaultResult = await PptPrinter.ExportToPdfAsync(backend, input, temp.Combine("default.pdf"), defaultOptions, cacheDirectory: cacheDir);
        var sixResult = await PptPrinter.ExportToPdfAsync(backend, input, temp.Combine("six.pdf"), sixUp, cacheDirectory: cacheDir);
        var fourResult = await PptPrinter.ExportToPdfAsync(backend, input, temp.Combine("four.pdf"), fourUp, cacheDirectory: cacheDir);

        Assert.True(defaultResult.Ok, defaultResult.Error);
        Assert.True(sixResult.Ok, sixResult.Error);
        Assert.True(fourResult.Ok, fourResult.Error);
        Assert.False(defaultResult.CacheHit);
        Assert.False(sixResult.CacheHit);
        Assert.False(fourResult.CacheHit);
        Assert.Equal(3, com.Calls.Count);

        var cache = new PptConversionCache(cacheDir);
        var defaultKey = PptOptions.CacheKey(md5, "auto", "powerpoint", defaultOptions);
        var sixKey = PptOptions.CacheKey(md5, "auto", "powerpoint", sixUp);
        var fourKey = PptOptions.CacheKey(md5, "auto", "powerpoint", fourUp);
        Assert.Equal(md5 + "_pptpp", defaultKey);
        Assert.DoesNotContain("_o", defaultKey);
        Assert.NotEqual(defaultKey, sixKey);
        Assert.NotEqual(sixKey, fourKey);
        Assert.NotEqual(defaultKey, fourKey);
        Assert.StartsWith(md5 + "_pptpp_o", sixKey);
        Assert.StartsWith(md5 + "_pptpp_o", fourKey);

        Assert.True(File.Exists(cache.PathForKey(defaultKey)));
        Assert.True(File.Exists(cache.PathForKey(sixKey)));
        Assert.True(File.Exists(cache.PathForKey(fourKey)));
        Assert.False(File.Exists(Path.Combine(cacheDir, md5 + ".pdf")));

        string TextOf(string path)
        {
            using var document = new PdfiumGrayDocument(path);
            return document.ExtractPageText(0);
        }

        Assert.Equal("DEFAULT", TextOf(cache.PathForKey(defaultKey)));
        Assert.Equal("SIX", TextOf(cache.PathForKey(sixKey)));
        Assert.Equal("FOUR", TextOf(cache.PathForKey(fourKey)));

        // 同 key 二次调用：命中缓存，不重复调用引擎；输出内容来自对应版式的缓存。
        var secondOutput = temp.Combine("second.pdf");
        var second = await PptPrinter.ExportToPdfAsync(backend, input, secondOutput, defaultOptions, cacheDirectory: cacheDir);
        Assert.True(second.Ok, second.Error);
        Assert.True(second.CacheHit);
        Assert.Equal("powerpoint", second.Engine);
        Assert.Equal("slides", second.Layout);
        Assert.True(second.OptionsHonored);
        Assert.Equal(3, com.Calls.Count);
        Assert.Equal("DEFAULT", TextOf(secondOutput));

        // 方向进入 key：landscape 与默认不串。
        var landscapeOutput = temp.Combine("landscape.pdf");
        var landscape = await PptPrinter.ExportToPdfAsync(
            backend,
            input,
            landscapeOutput,
            defaultOptions,
            cacheDirectory: cacheDir,
            imageOrientation: "landscape");
        Assert.True(landscape.Ok, landscape.Error);
        Assert.False(landscape.CacheHit);
        Assert.Equal(4, com.Calls.Count);
        var landscapeKey = PptOptions.CacheKey(md5, "landscape", "powerpoint", defaultOptions);
        Assert.Equal(md5 + "_landscape_pptpp", landscapeKey);
        Assert.True(File.Exists(cache.PathForKey(landscapeKey)));

        var landscapeHit = await PptPrinter.ExportToPdfAsync(
            backend,
            input,
            temp.Combine("landscape2.pdf"),
            defaultOptions,
            cacheDirectory: cacheDir,
            imageOrientation: "landscape");
        Assert.True(landscapeHit.CacheHit);
        Assert.Equal(4, com.Calls.Count);

        // 索引记录每个 key 的 metadata，且不写裸 md5。
        var index = cache.Index.ReadAll();
        Assert.Equal(4, index.Count);
        Assert.Contains(defaultKey, index.Keys);
        Assert.Contains(sixKey, index.Keys);
        Assert.Contains(fourKey, index.Keys);
        Assert.Contains(landscapeKey, index.Keys);
        Assert.DoesNotContain(md5, index.Keys);
        var meta = cache.Index.TryGetMetadata(sixKey);
        Assert.NotNull(meta);
        Assert.Equal("powerpoint", meta!.Engine);
        Assert.Equal("handouts", meta.Layout);
        Assert.Equal(md5, meta.SourceMd5);
        Assert.True(meta.OptionsHonored);
        Assert.Equal(64, meta.PdfSha256!.Length);
        Assert.True(meta.PdfBytes > 0);
        Assert.Contains("\"slides_per_page\":6", meta.OptionsJson);
    }

    [Fact]
    public void Only_available_engine_keys_match_and_bare_md5_never_hits()
    {
        using var temp = new TempDirectory();
        var cacheDir = temp.Combine("cache");
        var cache = new PptConversionCache(cacheDir);
        var md5 = new string('a', 32);
        var wpsPdf = MarkerPdf("WPS");
        var powerpointPdf = MarkerPdf("PP");
        var barePdf = MarkerPdf("BARE");
        Directory.CreateDirectory(cacheDir);
        File.Copy(barePdf, Path.Combine(cacheDir, md5 + ".pdf"));

        var wpsKey = PptOptions.CacheKey(md5, "", "wps", null);
        Assert.Equal(md5 + "_pptwps", wpsKey);
        cache.Store(wpsKey, wpsPdf, new PptCacheMetadata
        {
            Engine = "wps",
            Layout = "slides",
            SourceMd5 = md5,
            OptionsJson = PptOptions.ToJson(new PptLayoutOptions()).ToJsonString(),
            OptionsSignature = string.Empty,
        });

        // 只有 wps key；即使裸 md5 文件存在，其他引擎/仅可用 powerpoint 都不命中。
        Assert.Null(cache.FindCached(md5, "", null, new[] { "powerpoint" }));
        Assert.Null(cache.FindCached(md5, "", null, new[] { "libreoffice" }));
        Assert.Null(cache.FindCached(md5, "", null, Array.Empty<string>()));
        var wpsHit = cache.FindCached(md5, "", null, new[] { "wps" });
        Assert.NotNull(wpsHit);
        Assert.Equal(wpsKey, wpsHit!.Key);
        Assert.Equal("wps", wpsHit.Engine);
        Assert.Equal(cache.PathForKey(wpsKey), wpsHit.PdfPath);
        var fallbackOrderHit = cache.FindCached(md5, "", null, new[] { "powerpoint", "wps" });
        Assert.NotNull(fallbackOrderHit);
        Assert.Equal("wps", fallbackOrderHit!.Engine);

        var powerpointKey = PptOptions.CacheKey(md5, "", "powerpoint", null);
        cache.Store(powerpointKey, powerpointPdf, new PptCacheMetadata
        {
            Engine = "powerpoint",
            Layout = "slides",
            SourceMd5 = md5,
        });
        var ppFirst = cache.FindCached(md5, "", null, new[] { "powerpoint", "wps" });
        Assert.NotNull(ppFirst);
        Assert.Equal("powerpoint", ppFirst!.Engine);
        Assert.Equal(powerpointKey, ppFirst.Key);
        var wpsFirst = cache.FindCached(md5, "", null, new[] { "wps", "powerpoint" });
        Assert.NotNull(wpsFirst);
        Assert.Equal("wps", wpsFirst!.Engine);

        // 损坏的 keyed PDF（不是 %PDF 头）不命中。
        File.WriteAllText(cache.PathForKey(powerpointKey), "not a pdf");
        var corrupted = cache.FindCached(md5, "", null, new[] { "powerpoint", "wps" });
        Assert.NotNull(corrupted);
        Assert.Equal("wps", corrupted!.Engine);
    }

    [Fact]
    public async Task Bare_md5_cache_file_is_not_used_by_export_pipeline()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var cacheDir = temp.Combine("cache");
        Directory.CreateDirectory(cacheDir);
        var md5 = PptConversionCache.ComputeMd5(input);
        var barePath = Path.Combine(cacheDir, md5 + ".pdf");
        PptTestPdf.Write(barePath, text: "BARE-STALE");
        var bareBytes = File.ReadAllBytes(barePath);

        var com = new FakePptComRunner
        {
            Handler = call =>
            {
                PptTestPdf.Write(call.OutputPdfPath, text: "FRESH");
                return new PptComRunResult(true, null, OptionsApplied: FakePptComRunner.DefaultApplied(call.Options));
            },
        };
        var output = temp.Combine("out.pdf");
        var result = await PptPrinter.ExportToPdfAsync(Backend(true, false, false, com), input, output, cacheDirectory: cacheDir);
        Assert.True(result.Ok, result.Error);
        Assert.False(result.CacheHit);
        Assert.Single(com.Calls);
        using (var document = new PdfiumGrayDocument(output))
        {
            Assert.Equal("FRESH", document.ExtractPageText(0));
        }

        // 裸 md5 文件未被当作缓存，也未被改写/删除。
        Assert.Equal(bareBytes, File.ReadAllBytes(barePath));
        var keyedPath = Path.Combine(cacheDir, md5 + "_pptpp.pdf");
        Assert.True(File.Exists(keyedPath));
        using (var document = new PdfiumGrayDocument(keyedPath))
        {
            Assert.Equal("FRESH", document.ExtractPageText(0));
        }
    }

    [Fact]
    public async Task Only_actual_success_engine_key_is_written_and_fallback_metadata_survives_cache_hit()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var cacheDir = temp.Combine("cache");
        var com = new FakePptComRunner
        {
            Handler = call => new PptComRunResult(false, call.Engine + " 不可用", PptErrorCodes.ComFailed),
        };
        var lo = new FakeSofficeRunner { PdfText = "LO-FALLBACK" };
        var backend = Backend(true, true, true, com, lo);
        var options = new PptLayoutOptions
        {
            Layout = PptOptions.LayoutHandouts,
            SlidesPerPage = 6,
            HandoutOrder = PptOptions.OrderVertical,
        };
        var output = temp.Combine("out.pdf");
        var first = await PptPrinter.ExportToPdfAsync(backend, input, output, options, cacheDirectory: cacheDir);
        Assert.True(first.Ok, first.Error);
        Assert.Equal("libreoffice", first.Engine);
        Assert.Equal("slides", first.Layout);
        Assert.True(first.Fallback);
        Assert.False(first.OptionsHonored);
        Assert.False(first.CacheHit);
        Assert.Contains("LibreOffice", first.Warning);

        var md5 = PptConversionCache.ComputeMd5(input);
        var sig = PptOptions.Signature(options);
        var expectedKey = md5 + "_pptlo_o" + sig;
        var cache = new PptConversionCache(cacheDir);
        Assert.Equal(expectedKey, PptOptions.CacheKey(md5, "auto", "libreoffice", options));
        var files = Directory.GetFiles(cacheDir, "*.pdf").Select(Path.GetFileName).OrderBy(name => name).ToArray();
        Assert.Equal(new[] { expectedKey + ".pdf" }, files);
        Assert.False(File.Exists(Path.Combine(cacheDir, md5 + ".pdf")));
        Assert.False(File.Exists(cache.PathForKey(md5 + "_pptpp")));
        Assert.False(File.Exists(cache.PathForKey(md5 + "_pptwps")));

        var metadata = cache.Index.TryGetMetadata(expectedKey);
        Assert.NotNull(metadata);
        Assert.Equal("libreoffice", metadata!.Engine);
        Assert.Equal("slides", metadata.Layout);
        Assert.False(metadata.OptionsHonored);
        Assert.True(metadata.Fallback);
        Assert.False(string.IsNullOrWhiteSpace(metadata.Warning));
        Assert.Equal(sig, metadata.OptionsSignature);
        Assert.Equal(md5, metadata.SourceMd5);

        var secondOutput = temp.Combine("second.pdf");
        var second = await PptPrinter.ExportToPdfAsync(backend, input, secondOutput, options, cacheDirectory: cacheDir);
        Assert.True(second.Ok, second.Error);
        Assert.True(second.CacheHit);
        Assert.Equal("libreoffice", second.Engine);
        Assert.Equal("slides", second.Layout);
        Assert.True(second.Fallback);
        Assert.False(second.OptionsHonored);
        Assert.Equal(first.Warning, second.Warning);
        Assert.Equal(1, lo.Calls);
        Assert.Equal(2, com.Calls.Count);
        using (var document = new PdfiumGrayDocument(secondOutput))
        {
            Assert.Equal("LO-FALLBACK", document.ExtractPageText(0));
        }
    }

    [Fact]
    public void Index_metadata_roundtrip_keeps_keys_separate_and_recovers_from_corruption()
    {
        using var temp = new TempDirectory();
        var dir = temp.Combine("index");
        var index = new PdfConversionCacheIndex(dir);
        var keyA = "md5a_pptpp_o12345678";
        var keyB = "md5b_pptwps";
        var created = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        var metaA = new PptCacheMetadata
        {
            Engine = "powerpoint",
            Layout = "handouts",
            SourceMd5 = "md5a",
            ImageOrientation = "auto",
            OptionsSignature = "12345678",
            OptionsJson = PptOptions.ToJson(new PptLayoutOptions { Layout = "handouts", SlidesPerPage = 6 }).ToJsonString(),
            OptionsHonored = true,
            SlideCount = 3,
            PdfSha256 = new string('a', 64),
            PdfBytes = 1234,
            CreatedUtc = created,
        };
        var metaB = new PptCacheMetadata
        {
            Engine = "wps",
            Layout = "notes",
            SourceMd5 = "md5b",
            OptionsHonored = false,
            Warning = "warn-b",
            Fallback = false,
            PdfSha256 = new string('b', 64),
            PdfBytes = 99,
            CreatedUtc = created.AddMinutes(5),
        };
        index.Upsert(keyA, metaA);
        index.Upsert(keyB, metaB);

        var fresh = new PdfConversionCacheIndex(dir);
        var all = fresh.ReadAll();
        Assert.Equal(2, all.Count);
        Assert.Contains(keyA, all.Keys);
        Assert.Contains(keyB, all.Keys);
        Assert.DoesNotContain("md5a", all.Keys);
        var readA = fresh.TryGetMetadata(keyA)!;
        Assert.Equal("powerpoint", readA.Engine);
        Assert.Equal("handouts", readA.Layout);
        Assert.Equal("md5a", readA.SourceMd5);
        Assert.Equal("12345678", readA.OptionsSignature);
        Assert.Contains("\"slides_per_page\":6", readA.OptionsJson);
        Assert.True(readA.OptionsHonored);
        Assert.Equal(3, readA.SlideCount);
        Assert.Equal(1234, readA.PdfBytes);
        Assert.Equal(created, readA.CreatedUtc);
        var readB = fresh.TryGetMetadata(keyB)!;
        Assert.Equal("wps", readB.Engine);
        Assert.Equal("notes", readB.Layout);
        Assert.False(readB.OptionsHonored);
        Assert.Equal("warn-b", readB.Warning);

        // 更新 keyA 不影响 keyB。
        index.Upsert(keyA, metaA with { Warning = "updated", PdfBytes = 4321 });
        var afterUpdate = new PdfConversionCacheIndex(dir).ReadAll();
        Assert.Equal(2, afterUpdate.Count);
        Assert.Equal(4321, new PdfConversionCacheIndex(dir).TryGetMetadata(keyA)!.PdfBytes);
        Assert.Equal("warn-b", new PdfConversionCacheIndex(dir).TryGetMetadata(keyB)!.Warning);

        // 损坏的 index.json → 读取按空处理，下一次 upsert 重建合法 JSON。
        File.WriteAllText(index.IndexPath, "{ this is not valid json");
        Assert.Empty(new PdfConversionCacheIndex(dir).ReadAll());
        index.Upsert("recovered", metaB);
        var parsed = JsonNode.Parse(File.ReadAllText(index.IndexPath));
        Assert.IsType<JsonObject>(parsed);
        Assert.Single(new PdfConversionCacheIndex(dir).ReadAll());
        Assert.True(new PdfConversionCacheIndex(dir).TryGetMetadata("recovered") is not null);
    }

    [Fact]
    public async Task Index_lock_is_shared_across_threads_and_normalizes_directory_names()
    {
        using var temp = new TempDirectory();
        var dir = temp.Combine("lockdir");
        Directory.CreateDirectory(dir);
        var withSeparator = dir + Path.DirectorySeparatorChar;
        var dotted = Path.Combine(dir, ".", "");
        Assert.Equal(PdfConversionCacheIndex.LockNameFor(dir), PdfConversionCacheIndex.LockNameFor(withSeparator));
        Assert.Equal(PdfConversionCacheIndex.LockNameFor(dir), PdfConversionCacheIndex.LockNameFor(dotted));
        Assert.Equal(PdfConversionCacheIndex.LockNameFor(dir), PdfConversionCacheIndex.LockNameFor(Path.Combine(dir, "..", Path.GetFileName(dir))));
        Assert.StartsWith("Local\\HnPdfCacheIndex_", PdfConversionCacheIndex.LockNameFor(dir));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(
                PdfConversionCacheIndex.LockNameFor(dir),
                PdfConversionCacheIndex.LockNameFor(dir.ToUpperInvariant()));
        }

        var index = new PdfConversionCacheIndex(dir);
        var metadata = new PptCacheMetadata { Engine = "powerpoint", Layout = "slides", SourceMd5 = "m" };
        Task? writer = null;
        using (var held = index.AcquireLock())
        {
            writer = Task.Run(() => index.Upsert("held-key", metadata));
            // 同一命名内核互斥体在另一个线程上必须等待（跨进程共享同一内核对象）。
            var otherThreadAcquired = true;
            var probeThread = new Thread(() =>
            {
                using var other = Mutex.OpenExisting(PdfConversionCacheIndex.LockNameFor(dir));
                otherThreadAcquired = other.WaitOne(80);
            });
            probeThread.Start();
            probeThread.Join();
            Assert.False(otherThreadAcquired);
            Thread.Sleep(150);
            Assert.False(writer.IsCompleted);
        }

        await writer!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(index.TryGetMetadata("held-key"));
    }

    [Fact]
    public async Task Concurrent_upserts_and_reads_do_not_corrupt_index_or_drop_entries()
    {
        using var temp = new TempDirectory();
        var dir = temp.Combine("concurrent");
        var writerCount = 16;
        var perWriter = 8;
        var stopReader = new CancellationTokenSource();
        var readerErrors = new List<Exception>();
        var reader = Task.Run(async () =>
        {
            try
            {
                while (!stopReader.IsCancellationRequested)
                {
                    var snapshot = new PdfConversionCacheIndex(dir).ReadAll();
                    foreach (var pair in snapshot)
                    {
                        Assert.IsType<JsonObject>(pair.Value);
                    }

                    await Task.Delay(5);
                }
            }
            catch (Exception exception)
            {
                readerErrors.Add(exception);
            }
        });

        var writers = Enumerable.Range(0, writerCount).Select(writer => Task.Run(() =>
        {
            var index = new PdfConversionCacheIndex(dir);
            for (var i = 0; i < perWriter; i++)
            {
                var key = $"key-{writer:D2}-{i:D2}";
                index.Upsert(key, new PptCacheMetadata
                {
                    Engine = i % 2 == 0 ? "powerpoint" : "wps",
                    Layout = "slides",
                    SourceMd5 = $"md5-{writer}-{i}",
                    OptionsHonored = true,
                    PdfBytes = writer * 1000 + i,
                });
            }
        })).ToArray();

        await Task.WhenAll(writers);
        stopReader.Cancel();
        await reader;
        Assert.Empty(readerErrors);

        var final = new PdfConversionCacheIndex(dir).ReadAll();
        Assert.Equal(writerCount * perWriter, final.Count);
        for (var writer = 0; writer < writerCount; writer++)
        {
            for (var i = 0; i < perWriter; i++)
            {
                var key = $"key-{writer:D2}-{i:D2}";
                Assert.True(final.ContainsKey(key), key);
                var meta = new PdfConversionCacheIndex(dir).TryGetMetadata(key);
                Assert.NotNull(meta);
                Assert.Equal(i % 2 == 0 ? "powerpoint" : "wps", meta!.Engine);
                Assert.Equal(writer * 1000 + i, meta.PdfBytes);
            }
        }

        // index.json 是合法完整 JSON，无残留临时文件。
        var root = JsonNode.Parse(File.ReadAllText(new PdfConversionCacheIndex(dir).IndexPath));
        Assert.IsType<JsonObject>(root);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    [Fact]
    public void Store_failure_does_not_destroy_existing_cache_or_index()
    {
        using var temp = new TempDirectory();
        var dir = temp.Combine("atomic");
        var cache = new PptConversionCache(dir);
        var key = "goodkey_pptpp";
        var goodPdf = MarkerPdf("GOOD");
        cache.Store(key, goodPdf, new PptCacheMetadata { Engine = "powerpoint", Layout = "slides", SourceMd5 = "goodkey" });
        var cachedBytes = File.ReadAllBytes(cache.PathForKey(key));
        var indexBytes = File.ReadAllBytes(cache.Index.IndexPath);

        // 源文件不存在 / 非 PDF：拒绝写入，既有缓存与索引不变。
        Assert.ThrowsAny<Exception>(() => cache.Store(
            key,
            temp.Combine("missing.pdf"),
            new PptCacheMetadata { Engine = "powerpoint" }));
        Assert.Throws<InvalidOperationException>(() => cache.Store(
            key,
            temp.Combine("not-pdf.pdf"),
            new PptCacheMetadata { Engine = "powerpoint" }));
        var notPdf = temp.Combine("not-pdf.pdf");
        File.WriteAllText(notPdf, "plain text, not a pdf");
        Assert.Throws<InvalidOperationException>(() => cache.Store(
            key,
            notPdf,
            new PptCacheMetadata { Engine = "powerpoint" }));
        // 裸 md5（无引擎 tag）绝不能作为 PPT 缓存 key 写入。
        Assert.Throws<ArgumentException>(() => cache.Store(
            new string('a', 32),
            goodPdf,
            new PptCacheMetadata { Engine = "powerpoint" }));
        Assert.Equal(cachedBytes, File.ReadAllBytes(cache.PathForKey(key)));
        Assert.Equal(indexBytes, File.ReadAllBytes(cache.Index.IndexPath));

        // 目标位置被目录占用导致替换失败：抛错、清理临时文件、不写 index、不动已有 key。
        var blockedKey = "blockedkey_pptpp";
        var blockedPath = cache.PathForKey(blockedKey);
        Directory.CreateDirectory(blockedPath);
        Assert.ThrowsAny<Exception>(() => cache.Store(
            blockedKey,
            goodPdf,
            new PptCacheMetadata { Engine = "powerpoint", SourceMd5 = "blockedkey" }));
        Assert.True(Directory.Exists(blockedPath));
        Assert.False(cache.Index.TryGetMetadata(blockedKey) is not null);
        Assert.Equal(cachedBytes, File.ReadAllBytes(cache.PathForKey(key)));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        Assert.Contains(key, cache.Index.ReadAll().Keys);
    }

    [Fact]
    public void Md5_and_sha256_stream_large_files_and_match_system_hash()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("large.bin");
        var bytes = new byte[2 * 1024 * 1024 + 12345];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 37 + 11) & 0xFF);
        }

        File.WriteAllBytes(path, bytes);
        var expectedMd5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
        var expectedSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Assert.Equal(expectedMd5, PptConversionCache.ComputeMd5(path));
        Assert.Equal(expectedSha, PptConversionCache.ComputeSha256(path));
    }
}
