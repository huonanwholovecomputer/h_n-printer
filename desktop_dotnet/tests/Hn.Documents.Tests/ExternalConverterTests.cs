using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Hn.Documents.External;

namespace Hn.Documents.Tests;

[Collection("ExternalConverterTempIsolation")]
public class ExternalConverterTests
{
    private sealed class FakeRunner : IExternalProcessRunner
    {
        public List<ExternalProcessSpec> Specs { get; } = new();
        public Func<ExternalProcessSpec, CancellationToken, Task<ExternalProcessResult>>? Handler { get; set; }

        public async Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default)
        {
            Specs.Add(spec);
            if (Handler is not null)
            {
                return await Handler(spec, cancellationToken);
            }

            return new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false);
        }
    }

    private static string ArgAfter(ExternalProcessSpec spec, string flag)
    {
        var index = spec.Arguments.ToList().IndexOf(flag);
        Assert.True(index >= 0 && index + 1 < spec.Arguments.Count, $"缺少参数 {flag}");
        return spec.Arguments[index + 1];
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(1024 * 1024, 60)]
    [InlineData(13 * 1024 * 1024, 65)]
    [InlineData(100 * 1024 * 1024, 500)]
    [InlineData(500 * 1024 * 1024, 600)]
    public void LibreOffice_timeout_scales_with_file_size(long bytes, int expectedSeconds)
    {
        Assert.Equal(expectedSeconds, LibreOfficeConverter.ComputeTimeoutSeconds(bytes));
    }

    [Fact]
    public async Task LibreOffice_success_uses_isolated_workdir_and_moves_expected_pdf()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("报告 2026.doc");
        File.WriteAllBytes(input, new byte[] { 1, 2, 3 });
        var output = Path.Combine(temp.Combine("out"), "final.pdf");
        var runner = new FakeRunner();
        string? workDir = null;
        string? profileDir = null;
        runner.Handler = (spec, _) =>
        {
            workDir = ArgAfter(spec, "--outdir");
            Assert.True(Directory.Exists(workDir));
            Assert.Contains(input, spec.Arguments);
            var profileArgs = spec.Arguments
                .Where(argument => argument.StartsWith("-env:UserInstallation=", StringComparison.Ordinal))
                .ToList();
            var profileArgument = Assert.Single(profileArgs);
            Assert.StartsWith("-env:UserInstallation=file://", profileArgument);
            profileDir = new Uri(profileArgument["-env:UserInstallation=".Length..]).LocalPath;
            Assert.Equal(Path.Combine(workDir!, "profile"), Path.GetFullPath(profileDir));
            Assert.True(Directory.Exists(profileDir));
            Assert.NotNull(spec.Environment);
            Assert.Equal(workDir, spec.Environment!["HOME"]);
            Assert.All(
                new[] { "--norestore", "--nologo", "--nodefault", "--nolockcheck", "--nofirststartwizard" },
                flag => Assert.Contains(flag, spec.Arguments));
            var generated = Path.Combine(workDir!, "报告 2026.pdf");
            File.WriteAllText(generated, "%PDF-fake");
            return Task.FromResult(new ExternalProcessResult(true, 0, "ok", string.Empty, false, false, false));
        };
        var result = await LibreOfficeConverter.ConvertAsync(input, output, runner, @"C:\fake\soffice.exe");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(Path.GetFullPath(output), result.OutputPath);
        Assert.Equal("%PDF-fake", File.ReadAllText(output));
        var spec = Assert.Single(runner.Specs);
        Assert.Equal(@"C:\fake\soffice.exe", spec.FileName);
        Assert.Equal(new[] { "--headless", "--convert-to", "pdf", "--outdir" }, spec.Arguments.Take(4));
        Assert.Equal(60_000, spec.TimeoutMs);
        Assert.False(Directory.Exists(workDir));
        Assert.NotNull(profileDir);
        Assert.False(Directory.Exists(profileDir));
    }

    [Fact]
    public async Task LibreOffice_failure_timeout_not_started_missing_output_and_cancel_are_readable_and_cleanup()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("doc.doc");
        File.WriteAllText(input, "dummy");
        var output = temp.Combine("out.pdf");
        File.WriteAllText(output, "old-output");
        var capturedDirs = new List<string>();

        var failureRunner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                capturedDirs.Add(ArgAfter(spec, "--outdir"));
                return Task.FromResult(new ExternalProcessResult(
                    true, 2, string.Empty, new string('E', 400) + "TAIL", false, false, false));
            },
        };
        var failed = await LibreOfficeConverter.ConvertAsync(input, output, failureRunner, "fake.exe");
        Assert.False(failed.Ok);
        Assert.Equal("CONVERT_FAILED", failed.Code);
        Assert.Contains("rc=2", failed.Error);
        Assert.EndsWith("TAIL", failed.Error);
        Assert.Equal("old-output", File.ReadAllText(output));
        Assert.All(capturedDirs, dir => Assert.False(Directory.Exists(dir)));

        var timeoutRunner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                capturedDirs.Add(ArgAfter(spec, "--outdir"));
                return Task.FromResult(new ExternalProcessResult(true, -1, string.Empty, string.Empty, true, false, true));
            },
        };
        var timedOut = await LibreOfficeConverter.ConvertAsync(input, output, timeoutRunner, "fake.exe");
        Assert.False(timedOut.Ok);
        Assert.Equal("TIMEOUT", timedOut.Code);
        Assert.Contains("LibreOffice 转换超时（60 秒）", timedOut.Error);
        Assert.Equal("old-output", File.ReadAllText(output));

        var notStartedRunner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                capturedDirs.Add(ArgAfter(spec, "--outdir"));
                return Task.FromResult(new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, "not found"));
            },
        };
        var notStarted = await LibreOfficeConverter.ConvertAsync(input, output, notStartedRunner, @"Z:\missing\soffice.exe");
        Assert.Equal("TOOL_NOT_FOUND", notStarted.Code);
        Assert.Contains(@"Z:\missing\soffice.exe", notStarted.Error);

        var missingOutputRunner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                capturedDirs.Add(ArgAfter(spec, "--outdir"));
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            },
        };
        var missing = await LibreOfficeConverter.ConvertAsync(input, output, missingOutputRunner, "fake.exe");
        Assert.Equal("CONVERT_FAILED", missing.Code);
        Assert.Contains("未生成预期的 PDF", missing.Error);
        Assert.Equal("old-output", File.ReadAllText(output));

        var cancelRunner = new FakeRunner
        {
            Handler = (_, _) => Task.FromResult(new ExternalProcessResult(true, -1, string.Empty, string.Empty, false, true, true)),
        };
        var cancelled = await LibreOfficeConverter.ConvertAsync(input, output, cancelRunner, "fake.exe");
        Assert.Equal("CANCELLED", cancelled.Code);
        Assert.Equal("old-output", File.ReadAllText(output));
        Assert.All(capturedDirs, dir => Assert.False(Directory.Exists(dir)));
        Assert.All(capturedDirs, dir => Assert.False(Directory.Exists(Path.Combine(dir, "profile"))));
        Assert.Equal(4, capturedDirs.Count);
    }

    [Fact]
    public async Task LibreOffice_same_basename_conversions_use_distinct_workdirs()
    {
        using var temp = new TempDirectory();
        var in1 = temp.Combine("a");
        var in2 = temp.Combine("b");
        Directory.CreateDirectory(in1);
        Directory.CreateDirectory(in2);
        var file1 = Path.Combine(in1, "same.doc");
        var file2 = Path.Combine(in2, "same.doc");
        File.WriteAllText(file1, "one");
        File.WriteAllText(file2, "two");
        var runner = new FakeRunner
        {
            Handler = async (spec, _) =>
            {
                var outdir = ArgAfter(spec, "--outdir");
                await Task.Delay(30);
                var input = spec.Arguments[^1];
                File.WriteAllText(Path.Combine(outdir, "same.pdf"), "%PDF-from:" + input);
                return new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false);
            },
        };
        var out1 = temp.Combine("o1.pdf");
        var out2 = temp.Combine("o2.pdf");
        var results = await Task.WhenAll(
            LibreOfficeConverter.ConvertAsync(file1, out1, runner, "fake.exe"),
            LibreOfficeConverter.ConvertAsync(file2, out2, runner, "fake.exe"));
        Assert.All(results, r => Assert.True(r.Ok, r.Error));
        Assert.Equal("%PDF-from:" + file1, File.ReadAllText(out1));
        Assert.Equal("%PDF-from:" + file2, File.ReadAllText(out2));
        var dirs = runner.Specs.Select(s => ArgAfter(s, "--outdir")).ToList();
        var profiles = runner.Specs
            .Select(spec => Assert.Single(spec.Arguments.Where(argument => argument.StartsWith("-env:UserInstallation=", StringComparison.Ordinal))))
            .ToList();
        Assert.Equal(2, dirs.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(2, profiles.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(dirs, dir => Assert.False(Directory.Exists(dir)));
        Assert.All(dirs, dir => Assert.False(Directory.Exists(Path.Combine(dir, "profile"))));
    }

    [Fact]
    public async Task Wkhtmltopdf_success_runs_security_pipeline_and_uses_safe_flags()
    {
        using var temp = new TempDirectory();
        var baseDir = temp.Combine("md");
        Directory.CreateDirectory(baseDir);
        var png = new byte[] { 4, 5, 6 };
        File.WriteAllBytes(Path.Combine(baseDir, "pic.png"), png);
        var output = Path.Combine(temp.Combine("pdf"), "out.pdf");
        var runner = new FakeRunner();
        string? htmlSeen = null;
        string? workDir = null;
        runner.Handler = (spec, _) =>
        {
            var args = spec.Arguments;
            var tempHtml = args[^2];
            var tempOut = args[^1];
            workDir = Path.GetDirectoryName(tempHtml);
            htmlSeen = File.ReadAllText(tempHtml);
            File.WriteAllText(tempOut, "%PDF-wk-fake");
            return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
        };
        var html = "<h1>标题</h1><img src=\"pic.png\"><img src=\"https://remote.invalid/x.png\">"
                   + "<a href=\"https://keep.invalid/link\">保留</a><script>no</script>";
        var unsafeResult = await WkhtmltopdfConverter.ConvertHtmlAsync(html, output, baseDir, runner, "wk.exe");
        Assert.False(unsafeResult.Ok);
        Assert.Equal("UNSAFE_CONTENT", unsafeResult.Code);
        Assert.Empty(runner.Specs);
        Assert.False(File.Exists(output));

        html = "<h1>标题</h1><img src=\"pic.png\"><img src=\"https://remote.invalid/x.png\">"
               + "<a href=\"https://keep.invalid/link\">保留</a>";
        var result = await WkhtmltopdfConverter.ConvertHtmlAsync(html, output, baseDir, runner, "wk.exe");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.RemovedRemoteRefs);
        Assert.Equal("%PDF-wk-fake", File.ReadAllText(output));
        Assert.NotNull(htmlSeen);
        Assert.Contains("data:image/png;base64," + Convert.ToBase64String(png), htmlSeen);
        Assert.Contains("https://keep.invalid/link", htmlSeen);
        Assert.DoesNotContain("remote.invalid", htmlSeen);
        var spec = Assert.Single(runner.Specs);
        Assert.Equal("wk.exe", spec.FileName);
        Assert.Equal(
            new[]
            {
                "--page-size", "A4", "--encoding", "UTF-8", "--disable-javascript", "--no-outline",
                "--margin-top", "12mm", "--margin-bottom", "12mm", "--margin-left", "12mm", "--margin-right", "12mm",
            },
            spec.Arguments.Take(14));
        Assert.DoesNotContain(spec.Arguments, a => a.Contains("local-file-access", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(spec.Arguments, a => a.Contains("javascript-delay", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(90_000, spec.TimeoutMs);
        Assert.False(Directory.Exists(workDir));
    }

    [Fact]
    public async Task Wkhtmltopdf_local_image_failure_never_invokes_tool()
    {
        using var temp = new TempDirectory();
        var runner = new FakeRunner();
        var result = await WkhtmltopdfConverter.ConvertHtmlAsync(
            "<img src=\"../outside.png\">", temp.Combine("out.pdf"), temp.Path, runner, "wk.exe");
        Assert.False(result.Ok);
        Assert.Equal("LOCAL_IMAGE", result.Code);
        Assert.Contains("目录之外", result.Error);
        Assert.Empty(runner.Specs);
    }

    [Fact]
    public async Task Wkhtmltopdf_failure_timeout_not_started_missing_output_cleanup_and_preserve_existing()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("out.pdf");
        File.WriteAllText(output, "existing");
        var dirs = new List<string>();
        var failure = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                dirs.Add(Path.GetDirectoryName(spec.Arguments[^2])!);
                return Task.FromResult(new ExternalProcessResult(true, 3, string.Empty, new string('X', 350) + "THE-END", false, false, false));
            },
        };
        var failed = await WkhtmltopdfConverter.ConvertHtmlAsync("<p>x</p>", output, temp.Path, failure, "wk.exe");
        Assert.Equal("CONVERT_FAILED", failed.Code);
        Assert.Contains("rc=3", failed.Error);
        Assert.EndsWith("THE-END", failed.Error);
        Assert.Equal("existing", File.ReadAllText(output));

        var timeout = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                dirs.Add(Path.GetDirectoryName(spec.Arguments[^2])!);
                return Task.FromResult(new ExternalProcessResult(true, -1, string.Empty, string.Empty, true, false, true));
            },
        };
        var timedOut = await WkhtmltopdfConverter.ConvertHtmlAsync("<p>x</p>", output, temp.Path, timeout, "wk.exe");
        Assert.Equal("TIMEOUT", timedOut.Code);
        Assert.Contains("wkhtmltopdf 转换超时（90 秒）", timedOut.Error);
        Assert.Equal("existing", File.ReadAllText(output));

        var notStarted = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                dirs.Add(Path.GetDirectoryName(spec.Arguments[^2])!);
                return Task.FromResult(new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, "missing"));
            },
        };
        var missingExe = await WkhtmltopdfConverter.ConvertHtmlAsync("<p>x</p>", output, temp.Path, notStarted, "wk.exe");
        Assert.Equal("TOOL_NOT_FOUND", missingExe.Code);
        Assert.Contains("wk.exe", missingExe.Error);

        var noOutput = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                dirs.Add(Path.GetDirectoryName(spec.Arguments[^2])!);
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            },
        };
        var missing = await WkhtmltopdfConverter.ConvertHtmlAsync("<p>x</p>", output, temp.Path, noOutput, "wk.exe");
        Assert.Equal("CONVERT_FAILED", missing.Code);
        Assert.Contains("未生成 PDF", missing.Error);
        Assert.Equal("existing", File.ReadAllText(output));
        Assert.Equal(4, dirs.Count);
        Assert.All(dirs, dir => Assert.False(Directory.Exists(dir)));
    }

    [Fact]
    public void Tool_locator_checks_explicit_path_and_injected_path_dirs()
    {
        using var temp = new TempDirectory();
        var fake = temp.Combine("wkhtmltopdf.exe");
        File.WriteAllText(fake, "fake");
        Assert.Equal(Path.GetFullPath(fake), ExternalToolLocator.FindWkhtmltopdf(fake));
        Assert.Null(ExternalToolLocator.FindWkhtmltopdf(temp.Combine("missing.exe")));

        var other = temp.Combine("other");
        Directory.CreateDirectory(other);
        var soffice = Path.Combine(other, "soffice.exe");
        File.WriteAllText(soffice, "fake");
        Assert.Equal(Path.GetFullPath(soffice), ExternalToolLocator.FindOnPath("soffice.exe", new[] { temp.Path, other }));
        Assert.Null(ExternalToolLocator.FindOnPath("nothing-here.exe", new[] { other }));
        Assert.Null(ExternalToolLocator.FindOnPath("   ", new[] { other }));
    }

    [Fact]
    public void Pdf_product_validator_checks_existence_nonempty_and_magic_header()
    {
        using var temp = new TempDirectory();
        Assert.False(PdfProductValidator.LooksLikePdf(null));
        Assert.False(PdfProductValidator.LooksLikePdf(temp.Combine("missing.pdf")));
        var empty = temp.Combine("empty.pdf");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.False(PdfProductValidator.LooksLikePdf(empty));
        var text = temp.Combine("text.pdf");
        File.WriteAllText(text, "not a pdf");
        Assert.False(PdfProductValidator.LooksLikePdf(text));
        var truncated = temp.Combine("truncated.pdf");
        File.WriteAllBytes(truncated, new byte[] { (byte)'%', (byte)'P', (byte)'D' });
        Assert.False(PdfProductValidator.LooksLikePdf(truncated));
        var valid = temp.Combine("valid.pdf");
        File.WriteAllBytes(valid, new byte[] { (byte)'%', (byte)'P', (byte)'D', (byte)'F', (byte)'-', (byte)'1' });
        Assert.True(PdfProductValidator.LooksLikePdf(valid));
        Assert.True(PdfProductValidator.HasExpectedExtension("a.PDF"));
        Assert.False(PdfProductValidator.HasExpectedExtension("a.pdf.txt"));
        Assert.False(PdfProductValidator.HasExpectedExtension(null));
    }

    [Fact]
    public async Task Converters_reject_invalid_products_and_keep_existing_output()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("bad.doc");
        File.WriteAllText(input, "input");
        var output = temp.Combine("out.pdf");
        File.WriteAllText(output, "existing");
        var loRunner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                var outdir = ArgAfter(spec, "--outdir");
                File.WriteAllText(Path.Combine(outdir, "bad.pdf"), "not a pdf");
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            },
        };
        var lo = await LibreOfficeConverter.ConvertAsync(input, output, loRunner, "fake.exe");
        Assert.False(lo.Ok);
        Assert.Equal("CONVERT_FAILED", lo.Code);
        Assert.Contains("LibreOffice 产物无效（空文件或非 PDF）", lo.Error);
        Assert.Equal("existing", File.ReadAllText(output));

        var wkRunner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                File.WriteAllText(spec.Arguments[^1], string.Empty);
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            },
        };
        var wk = await WkhtmltopdfConverter.ConvertHtmlAsync("<p>x</p>", output, temp.Path, wkRunner, "wk.exe");
        Assert.False(wk.Ok);
        Assert.Equal("CONVERT_FAILED", wk.Code);
        Assert.Contains("wkhtmltopdf 产物无效（空文件或非 PDF）", wk.Error);
        Assert.Equal("existing", File.ReadAllText(output));
    }

    private static void AddEntry(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        stream.Write(bytes);
    }

    private static string CreateDocx(string path, bool withExternal)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        AddEntry(zip, "[Content_Types].xml", "<Types/>");
        var document = "<w:document><w:body><a:blip r:embed=\"rId1\"/>"
                       + (withExternal ? "<a:blip r:link=\"rId9\"/><w:instrText xml:space=\"preserve\"> INCLUDEPICTURE \"https://evil.invalid/x.png\" \\d </w:instrText>" : string.Empty)
                       + "<w:instrText> PAGE </w:instrText><w:t>正文</w:t></w:body></w:document>";
        AddEntry(zip, "word/document.xml", document);
        var rels = "<Relationships><Relationship Id=\"rId1\" Type=\"image\" Target=\"media/image1.png\"/>"
                   + (withExternal ? "<Relationship Id=\"rId9\" Type=\"image\" Target=\"https://evil.invalid/x.png\" TargetMode=\"External\"/>" : string.Empty)
                   + "</Relationships>";
        AddEntry(zip, "word/_rels/document.xml.rels", rels);
        if (withExternal)
        {
            AddEntry(zip, "word/header1.xml", "<w:hdr><a:blip r:id=\"rId5\"/><w:t>H</w:t></w:hdr>");
            AddEntry(zip, "word/_rels/header1.xml.rels", "<Relationships><Relationship Id=\"rId5\" Type=\"image\" Target=\"https://evil.invalid/h\" TargetMode=\"External\"/></Relationships>");
        }

        var image = zip.CreateEntry("word/media/image1.png");
        using (var imageStream = image.Open())
        {
            imageStream.Write(new byte[] { 1, 2, 3, 4 });
        }

        AddEntry(zip, "docProps/app.xml", "<Properties/>");
        return path;
    }

    [Fact]
    public void Docx_stripper_removes_external_refs_and_fields_but_keeps_internal_and_source()
    {
        using var temp = new TempDirectory();
        var source = CreateDocx(temp.Combine("source.docx"), withExternal: true);
        var sourceBytes = File.ReadAllBytes(source);
        var result = DocxExternalReferenceStripper.StripExternalReferences(source);
        Assert.True(result.CreatedTemp);
        Assert.Equal(3, result.Stripped);
        Assert.NotEqual(Path.GetFullPath(source), result.Path);
        Assert.True(File.Exists(result.Path));
        try
        {
            using var zip = ZipFile.OpenRead(result.Path);
            string Text(string name)
            {
                using var reader = new StreamReader(zip.GetEntry(name)!.Open(), System.Text.Encoding.UTF8);
                return reader.ReadToEnd();
            }

            var document = Text("word/document.xml");
            Assert.Contains("r:embed=\"rId1\"", document);
            Assert.DoesNotContain("r:link=\"rId9\"", document);
            Assert.DoesNotContain("INCLUDEPICTURE", document);
            Assert.Contains("PAGE", document);
            Assert.Contains("正文", document);
            Assert.Contains("<w:instrText", document);
            var rels = Text("word/_rels/document.xml.rels");
            Assert.Contains("rId1", rels);
            Assert.DoesNotContain("rId9", rels);
            Assert.DoesNotContain("TargetMode", rels);
            var headerRels = Text("word/_rels/header1.xml.rels");
            Assert.DoesNotContain("TargetMode", headerRels);
            Assert.DoesNotContain("rId5", headerRels);
            var header = Text("word/header1.xml");
            Assert.DoesNotContain("r:id=\"rId5\"", header);
            Assert.Contains("<w:t>H</w:t>", header);
            using var image = zip.GetEntry("word/media/image1.png")!.Open();
            using var memory = new MemoryStream();
            image.CopyTo(memory);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, memory.ToArray());
            Assert.Equal("<Properties/>", Text("docProps/app.xml"));
        }
        finally
        {
            File.Delete(result.Path);
        }

        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
    }

    [Fact]
    public void Docx_stripper_returns_original_when_clean_and_rejects_bad_zip()
    {
        using var temp = new TempDirectory();
        var clean = CreateDocx(temp.Combine("clean.docx"), withExternal: false);
        var result = DocxExternalReferenceStripper.StripExternalReferences(clean);
        Assert.False(result.CreatedTemp);
        Assert.Equal(0, result.Stripped);
        Assert.Equal(Path.GetFullPath(clean), result.Path);
        var bad = temp.Combine("bad.docx");
        File.WriteAllText(bad, "not a zip");
        var ex = Assert.Throws<DocumentConversionException>(() =>
            DocxExternalReferenceStripper.StripExternalReferences(bad));
        Assert.Equal("DOCX_INVALID", ex.Code);
        var missing = Assert.Throws<DocumentConversionException>(() =>
            DocxExternalReferenceStripper.StripExternalReferences(temp.Combine("missing.docx")));
        Assert.Equal("DOCX_INVALID", missing.Code);
    }

    [Fact]
    public async Task LibreOffice_strips_docx_external_refs_in_temp_copy_and_cleans_it()
    {
        using var temp = new TempDirectory();
        var input = CreateDocx(temp.Combine("linked.docx"), withExternal: true);
        var sourceBytes = File.ReadAllBytes(input);
        var output = temp.Combine("out.pdf");
        string? conversionInput = null;
        var runner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                conversionInput = spec.Arguments[^1];
                var outdir = ArgAfter(spec, "--outdir");
                using (var zip = ZipFile.OpenRead(conversionInput))
                {
                    using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open(), System.Text.Encoding.UTF8);
                    var document = reader.ReadToEnd();
                    Assert.DoesNotContain("TargetMode", document);
                    Assert.DoesNotContain("r:link=\"rId9\"", document);
                }

                var baseName = Path.GetFileNameWithoutExtension(conversionInput);
                File.WriteAllText(Path.Combine(outdir, baseName + ".pdf"), "%PDF-stripped");
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            },
        };
        var result = await LibreOfficeConverter.ConvertAsync(input, output, runner, "fake.exe");
        Assert.True(result.Ok, result.Error);
        Assert.Equal("%PDF-stripped", File.ReadAllText(output));
        Assert.NotNull(conversionInput);
        Assert.NotEqual(Path.GetFullPath(input), conversionInput);
        Assert.StartsWith("_hn_noref_", Path.GetFileName(conversionInput));
        Assert.False(File.Exists(conversionInput));
        Assert.Equal(sourceBytes, File.ReadAllBytes(input));
    }

    [Fact]
    public void Docx_font_repairer_fixes_broken_family_names_only_in_temp_copy()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("fonts.docx");
        using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            AddEntry(zip, "word/document.xml",
                "<w:document><w:body>"
                + "<w:rFonts w:ascii=\"黑体;黑体\" w:hAnsi=\"宋体；黑体\" w:eastAsia=\"微软雅黑\" w:cs=\"Arial;Arial\"/>"
                + "<w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"宋体;宋体\"/>"
                + "<w:rFonts w:ascii=\";黑体\" w:cs=\" ;; \"/>"
                + "</w:body></w:document>");
            AddEntry(zip, "word/styles.xml", "<w:styles><w:rFonts w:eastAsia=\"仿宋；宋体\"/></w:styles>");
            AddEntry(zip, "custom.xml", "<w:rFonts w:ascii=\"黑体;黑体\"/>");
            var image = zip.CreateEntry("word/media/image1.png");
            using (var stream = image.Open())
            {
                stream.Write(new byte[] { 5, 6, 7 });
            }
        }

        var sourceBytes = File.ReadAllBytes(source);
        var result = DocxFontNameRepairer.Repair(source);
        Assert.True(result.CreatedTemp);
        Assert.Equal(6, result.FixedCount);
        Assert.NotEqual(Path.GetFullPath(source), result.Path);
        Assert.StartsWith("_hn_fontfix_", Path.GetFileName(result.Path));
        try
        {
            using var zip = ZipFile.OpenRead(result.Path);
            string Text(string name)
            {
                using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            }

            var document = Text("word/document.xml");
            Assert.Contains("w:ascii=\"黑体\"", document);
            Assert.Contains("w:hAnsi=\"宋体\"", document);
            Assert.Contains("w:cs=\"Arial\"", document);
            Assert.Contains("w:eastAsia=\"微软雅黑\"", document);
            Assert.Contains("w:ascii=\"Calibri\" w:hAnsi=\"宋体\"", document);
            Assert.Contains("w:ascii=\"黑体\" w:cs=\" ;; \"", document);
            Assert.Contains("w:eastAsia=\"仿宋\"", Text("word/styles.xml"));
            Assert.Contains("黑体;黑体", Text("custom.xml"));
            using var imageStream = zip.GetEntry("word/media/image1.png")!.Open();
            using var memory = new MemoryStream();
            imageStream.CopyTo(memory);
            Assert.Equal(new byte[] { 5, 6, 7 }, memory.ToArray());
        }
        finally
        {
            File.Delete(result.Path);
        }

        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
    }

    [Fact]
    public void Docx_font_repairer_returns_original_when_clean_and_rejects_bad_zip()
    {
        using var temp = new TempDirectory();
        var clean = CreateDocx(temp.Combine("clean-fonts.docx"), withExternal: false);
        var result = DocxFontNameRepairer.Repair(clean);
        Assert.False(result.CreatedTemp);
        Assert.Equal(0, result.FixedCount);
        Assert.Equal(Path.GetFullPath(clean), result.Path);
        var bad = temp.Combine("bad-fonts.docx");
        File.WriteAllText(bad, "not zip");
        var ex = Assert.Throws<DocumentConversionException>(() => DocxFontNameRepairer.Repair(bad));
        Assert.Equal("DOCX_INVALID", ex.Code);
        Assert.Equal("DOCX_INVALID", Assert.Throws<DocumentConversionException>(() =>
            DocxFontNameRepairer.Repair(temp.Combine("missing-fonts.docx"))).Code);
        Assert.True(DocxFontNameRepairer.IsBrokenFamilyName("宋体；黑体"));
        Assert.False(DocxFontNameRepairer.IsBrokenFamilyName("微软雅黑"));
        Assert.Equal("宋体", DocxFontNameRepairer.PrimaryFamilyName(" ； 宋体 ； 黑体"));
    }

    [Fact]
    public async Task LibreOffice_chains_external_ref_strip_and_font_repair_with_cleanup()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("combined.docx");
        using (var zip = ZipFile.Open(input, ZipArchiveMode.Create))
        {
            AddEntry(zip, "word/document.xml",
                "<w:document><w:body><w:rFonts w:ascii=\"黑体;黑体\"/>"
                + "<a:blip r:link=\"rId9\"/><w:t>正文</w:t></w:body></w:document>");
            AddEntry(zip, "word/_rels/document.xml.rels",
                "<Relationships><Relationship Id=\"rId9\" Type=\"image\" Target=\"https://evil.invalid/x\" TargetMode=\"External\"/></Relationships>");
        }

        var sourceBytes = File.ReadAllBytes(input);
        var norefBefore = Directory.GetFiles(Path.GetTempPath(), "_hn_noref_*.docx").Length;
        var output = temp.Combine("combined.pdf");
        string? conversionInput = null;
        var runner = new FakeRunner
        {
            Handler = (spec, _) =>
            {
                conversionInput = spec.Arguments[^1];
                using (var zip = ZipFile.OpenRead(conversionInput))
                {
                    using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open(), Encoding.UTF8);
                    var document = reader.ReadToEnd();
                    Assert.Contains("w:ascii=\"黑体\"", document);
                    Assert.DoesNotContain("r:link=\"rId9\"", document);
                    using var relsReader = new StreamReader(zip.GetEntry("word/_rels/document.xml.rels")!.Open(), Encoding.UTF8);
                    Assert.DoesNotContain("TargetMode", relsReader.ReadToEnd());
                }

                var outdir = ArgAfter(spec, "--outdir");
                File.WriteAllText(Path.Combine(outdir, Path.GetFileNameWithoutExtension(conversionInput) + ".pdf"), "%PDF-chain");
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            },
        };
        var result = await LibreOfficeConverter.ConvertAsync(input, output, runner, "fake.exe");
        Assert.True(result.Ok, result.Error);
        Assert.Equal("%PDF-chain", File.ReadAllText(output));
        Assert.NotNull(conversionInput);
        Assert.StartsWith("_hn_fontfix_", Path.GetFileName(conversionInput));
        Assert.False(File.Exists(conversionInput));
        Assert.Equal(norefBefore, Directory.GetFiles(Path.GetTempPath(), "_hn_noref_*.docx").Length);
        Assert.Equal(sourceBytes, File.ReadAllBytes(input));
    }

    [Fact]
    public async Task System_runner_reports_start_failure_stdout_and_timeout_kill_tree()
    {
        var runner = new SystemExternalProcessRunner();
        var missing = await runner.RunAsync(new ExternalProcessSpec(
            Path.Combine(Path.GetTempPath(), "hn-no-such-tool-" + Guid.NewGuid().ToString("N") + ".exe"),
            Array.Empty<string>(),
            TimeoutMs: 5000));
        Assert.False(missing.Started);
        Assert.False(string.IsNullOrWhiteSpace(missing.StartError));

        var (shell, echoArgs, hangArgs) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/d", "/c", "echo", "hn-ok" }, new[] { "/d", "/c", "ping", "-n", "8", "127.0.0.1" })
            : ("/bin/sh", new[] { "-c", "echo hn-ok" }, new[] { "-c", "sleep 8" });
        var echo = await runner.RunAsync(new ExternalProcessSpec(shell, echoArgs, TimeoutMs: 10_000));
        Assert.True(echo.Started, echo.StartError);
        Assert.Equal(0, echo.ExitCode);
        Assert.Contains("hn-ok", echo.StdOut);
        Assert.False(echo.TimedOut);

        var watch = Stopwatch.StartNew();
        var timeout = await runner.RunAsync(new ExternalProcessSpec(shell, hangArgs, TimeoutMs: 400));
        watch.Stop();
        Assert.True(timeout.Started);
        Assert.True(timeout.TimedOut, $"预期超时，实际 ExitCode={timeout.ExitCode} StdErr={timeout.StdErr}");
        Assert.True(timeout.KilledTree);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"超时回收耗时过长：{watch.Elapsed}");

        using var cts = new CancellationTokenSource(400);
        var cancelled = await runner.RunAsync(new ExternalProcessSpec(shell, hangArgs, TimeoutMs: 10_000), cts.Token);
        Assert.True(cancelled.Cancelled);
        Assert.False(cancelled.TimedOut);
        Assert.True(cancelled.KilledTree);
    }
}
