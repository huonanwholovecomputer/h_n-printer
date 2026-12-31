using System.IO.Compression;
using System.Text;
using Hn.Core.Presentation;
using Hn.Documents.External;
using Hn.Documents.Presentation;

namespace Hn.Documents.Tests;

internal static class PptTestPdf
{
    public static byte[] Build(int width, int height, string text, string extra = "")
    {
        var content = string.Join("\n", new[]
        {
            "q",
            extra,
            "Q",
            "BT",
            "/F1 18 Tf",
            "24 30 Td",
            $"({text}) Tj",
            "ET",
        });
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [4 0 R] /Count 1 >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << /Font << /F1 3 0 R >> >> /Contents 5 0 R >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream",
        };
        using var stream = new MemoryStream();
        void Write(string value)
        {
            var bytes = Encoding.Latin1.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
        }

        Write("%PDF-1.4\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new long[objects.Count + 1];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = stream.Position;
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = stream.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
        {
            Write($"{offsets[i]:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return stream.ToArray();
    }

    public static void Write(string path, int width = 540, int height = 720, string text = "SLIDE", string extra = "")
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(path, Build(width, height, text, extra));
    }
}

internal static class PptFixtures
{
    public static void CreatePptx(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>");
    }

    public static void CreatePptxWithApplication(string path, string application)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>");
        WriteEntry(
            zip,
            "docProps/app.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\">" +
            $"<Application>{application}</Application></Properties>");
    }

    public static void CreateOdp(string path, bool withContent = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        if (withContent)
        {
            WriteEntry(zip, "content.xml", "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\"/>");
        }
        else
        {
            WriteEntry(zip, "mimetype", "application/vnd.oasis.opendocument.presentation");
        }
    }

    public static void CreateOle(string path, string marker = "PowerPoint")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new List<byte> { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
        bytes.AddRange(Encoding.Unicode.GetBytes(marker));
        File.WriteAllBytes(path, bytes.ToArray());
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}

internal sealed class FakePptComRunner : IPptComRunner
{
    public sealed record Call(
        string Engine,
        string ProgId,
        string InputPath,
        string OutputPdfPath,
        PptLayoutOptions Options,
        bool FromCloud,
        bool InputExists,
        byte[] InputBytes);

    public List<Call> Calls { get; } = new();

    public Func<Call, PptComRunResult> Handler { get; set; } =
        call =>
        {
            PptTestPdf.Write(call.OutputPdfPath);
            return new PptComRunResult(
                true,
                null,
                OptionsApplied: DefaultApplied(call.Options),
                Hardened: new Dictionary<string, bool>
                {
                    ["Visible=False"] = true,
                    ["DisplayAlerts=ppAlertsNone"] = true,
                    ["AutomationSecurity=3"] = true,
                },
                Layout: call.Options.Layout,
                SlideCount: 4);
        };

    public PptComRunResult Run(
        string engine,
        string progId,
        string inputPath,
        string outputPdfPath,
        PptLayoutOptions options,
        bool fromCloud,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var call = new Call(
            engine,
            progId,
            inputPath,
            outputPdfPath,
            options,
            fromCloud,
            File.Exists(inputPath),
            File.Exists(inputPath) ? File.ReadAllBytes(inputPath) : Array.Empty<byte>());
        Calls.Add(call);
        return Handler(call);
    }

    public static IReadOnlyDictionary<string, bool> DefaultApplied(PptLayoutOptions options)
    {
        var applied = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var pair in PptOptions.ToEffectiveJson(options))
        {
            applied[pair.Key] = true;
        }

        return applied;
    }
}

internal sealed class FakeSofficeRunner : IExternalProcessRunner
{
    public List<ExternalProcessSpec> Specs { get; } = new();
    public int Calls => Specs.Count;
    public Func<ExternalProcessSpec, bool>? ShouldFail { get; set; }
    public Action<string>? PdfWriter { get; set; }
    public string PdfText { get; set; } = "LO";

    public Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default)
    {
        Specs.Add(spec);
        if (ShouldFail?.Invoke(spec) == true)
        {
            return Task.FromResult(new ExternalProcessResult(true, 1, string.Empty, "fake failure", false, false, false));
        }

        var outDirIndex = spec.Arguments.ToList().IndexOf("--outdir");
        var outDir = spec.Arguments[outDirIndex + 1];
        var input = spec.Arguments[^1];
        var generated = Path.Combine(outDir, Path.GetFileNameWithoutExtension(input) + ".pdf");
        if (PdfWriter is not null)
        {
            PdfWriter(generated);
        }
        else
        {
            PptTestPdf.Write(generated, text: PdfText);
        }

        return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
    }
}

/// <summary>Fake COM world（PowerPoint / WPS 演示 Application/Presentation/PrintOptions/Slides）。</summary>
internal sealed class FakePptComWorld
{
    public List<string> Log { get; } = new();
    public int SlideCount { get; set; } = 4;
    public HashSet<int> HiddenSlides { get; } = new();
    public double SlideWidth { get; set; } = 720;
    public double SlideHeight { get; set; } = 540;

    public bool RejectVisible { get; set; }
    public bool RejectDisplayAlerts { get; set; }
    public bool RejectAutomationSecurity { get; set; }
    public bool RejectNotesOrientation { get; set; }
    public bool RejectPrintOptions { get; set; }
    public bool RejectOutputType { get; set; }
    public bool RejectHandoutOrder { get; set; }
    public bool RejectFrameSlides { get; set; }
    public bool RejectPrintHiddenSlides { get; set; }
    public bool ThrowOnOpen { get; set; }
    public bool ThrowOnExport { get; set; }

    public Action<string>? PdfWriter { get; set; }
    public List<(string FileName, bool ReadOnly, bool Untitled, bool WithWindow)> OpenCalls { get; } = new();
    public Dictionary<string, List<object?>> ExportArgsByProgId { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<(string Name, object? Value)>> PrintOptionsSets { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<(string Name, object? Value)>> AppPropertySets { get; } = new(StringComparer.Ordinal);
    public List<(string ProgId, int SlideIndex, int Value)> TransitionHiddenSets { get; } = new();
    public List<int> NotesOrientationSets { get; } = new();
    public List<string> CloseCalls { get; } = new();
    public List<string> QuitCalls { get; } = new();
    public ManualResetEventSlim? OpenGate { get; set; }

    public object CreateApp(string progId) => new FakeApplication(this, progId);
}

internal sealed class FakeApplication
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;

    public FakeApplication(FakePptComWorld world, string progId)
    {
        _world = world;
        _progId = progId;
    }

    private void RecordProperty(string name, object? value)
    {
        if (!_world.AppPropertySets.TryGetValue(_progId, out var list))
        {
            list = new List<(string, object?)>();
            _world.AppPropertySets[_progId] = list;
        }

        list.Add((name, value));
        _world.Log.Add($"{_progId}:{name}={value}");
    }

    public bool Visible
    {
        get => false;
        set
        {
            if (value is false && _world.RejectVisible)
            {
                throw new InvalidOperationException("Hiding the application window is not allowed.");
            }

            RecordProperty("Visible", value);
        }
    }

    public int DisplayAlerts
    {
        get => 0;
        set
        {
            if (_world.RejectDisplayAlerts)
            {
                throw new InvalidOperationException("DisplayAlerts not supported");
            }

            RecordProperty("DisplayAlerts", value);
        }
    }

    public int AutomationSecurity
    {
        get => 1;
        set
        {
            if (_world.RejectAutomationSecurity)
            {
                throw new InvalidOperationException("AutomationSecurity not supported");
            }

            RecordProperty("AutomationSecurity", value);
        }
    }

    public FakePresentations Presentations => new(_world, _progId);

    public void Quit()
    {
        _world.QuitCalls.Add(_progId);
        _world.Log.Add($"{_progId}:Quit");
    }
}

internal sealed class FakePresentations
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;

    public FakePresentations(FakePptComWorld world, string progId)
    {
        _world = world;
        _progId = progId;
    }

    public FakePresentation Open(string fileName, bool readOnly, bool untitled, bool withWindow)
    {
        _world.OpenCalls.Add((fileName, readOnly, untitled, withWindow));
        _world.Log.Add($"{_progId}:Open");
        _world.OpenGate?.Wait(TimeSpan.FromSeconds(3));
        if (_world.ThrowOnOpen)
        {
            throw new InvalidOperationException("Open failed");
        }

        return new FakePresentation(_world, _progId);
    }
}

internal sealed class FakePresentation
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;

    public FakePresentation(FakePptComWorld world, string progId)
    {
        _world = world;
        _progId = progId;
    }

    public FakeSlides Slides => new(_world, _progId);

    public FakePageSetup PageSetup => new(_world, _progId);

    public FakePrintOptions PrintOptions
    {
        get
        {
            if (_world.RejectPrintOptions)
            {
                throw new InvalidOperationException("PrintOptions unavailable");
            }

            return new FakePrintOptions(_world, _progId);
        }
    }

    public void ExportAsFixedFormat(
        string path,
        int fixedFormatType,
        int intent,
        int frameSlides,
        int handoutOrder,
        int outputType,
        int printHiddenSlides,
        object? printRange,
        int rangeType,
        string slideShowName,
        bool includeDocProperties,
        bool keepIrmSettings,
        bool docStructureTags,
        bool bitmapMissingFonts,
        bool useIso19005)
    {
        var args = new List<object?>
        {
            path,
            fixedFormatType,
            intent,
            frameSlides,
            handoutOrder,
            outputType,
            printHiddenSlides,
            printRange,
            rangeType,
            slideShowName,
            includeDocProperties,
            keepIrmSettings,
            docStructureTags,
            bitmapMissingFonts,
            useIso19005,
        };
        _world.ExportArgsByProgId[_progId] = args;
        _world.Log.Add($"{_progId}:ExportAsFixedFormat");
        if (_world.ThrowOnExport)
        {
            throw new InvalidOperationException("Export failed");
        }

        if (_world.PdfWriter is not null)
        {
            _world.PdfWriter(path);
        }
        else
        {
            PptTestPdf.Write(path);
        }
    }

    public void Close()
    {
        _world.CloseCalls.Add(_progId);
        _world.Log.Add($"{_progId}:Close");
    }
}

internal sealed class FakeSlides
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;

    public FakeSlides(FakePptComWorld world, string progId)
    {
        _world = world;
        _progId = progId;
    }

    public int Count => _world.SlideCount;

    public FakeSlide Item(int index) => new(_world, _progId, index);
}

internal sealed class FakeSlide
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;
    private readonly int _index;

    public FakeSlide(FakePptComWorld world, string progId, int index)
    {
        _world = world;
        _progId = progId;
        _index = index;
    }

    public FakeTransition SlideShowTransition => new(_world, _progId, _index);
}

internal sealed class FakeTransition
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;
    private readonly int _index;

    public FakeTransition(FakePptComWorld world, string progId, int index)
    {
        _world = world;
        _progId = progId;
        _index = index;
    }

    public int Hidden
    {
        get => _world.HiddenSlides.Contains(_index) ? -1 : 0;
        set
        {
            if (value == 0)
            {
                _world.HiddenSlides.Remove(_index);
            }
            else
            {
                _world.HiddenSlides.Add(_index);
            }

            _world.TransitionHiddenSets.Add((_progId, _index, value));
        }
    }
}

internal sealed class FakePageSetup
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;

    public FakePageSetup(FakePptComWorld world, string progId)
    {
        _world = world;
        _progId = progId;
    }

    public double SlideWidth => _world.SlideWidth;

    public double SlideHeight => _world.SlideHeight;

    public int NotesOrientation
    {
        get => 0;
        set
        {
            if (_world.RejectNotesOrientation)
            {
                throw new InvalidOperationException("NotesOrientation not supported");
            }

            _world.NotesOrientationSets.Add(value);
            _world.Log.Add($"{_progId}:NotesOrientation={value}");
        }
    }
}

internal sealed class FakePrintOptions
{
    private readonly FakePptComWorld _world;
    private readonly string _progId;

    public FakePrintOptions(FakePptComWorld world, string progId)
    {
        _world = world;
        _progId = progId;
    }

    private void Record(string name, object? value, bool reject)
    {
        if (reject)
        {
            throw new InvalidOperationException($"{name} not supported");
        }

        if (!_world.PrintOptionsSets.TryGetValue(_progId, out var list))
        {
            list = new List<(string, object?)>();
            _world.PrintOptionsSets[_progId] = list;
        }

        list.Add((name, value));
        _world.Log.Add($"{_progId}:PrintOptions.{name}={value}");
    }

    public int OutputType
    {
        get => 0;
        set => Record("OutputType", value, _world.RejectOutputType);
    }

    public int HandoutOrder
    {
        get => 0;
        set => Record("HandoutOrder", value, _world.RejectHandoutOrder);
    }

    public int FrameSlides
    {
        get => 0;
        set => Record("FrameSlides", value, _world.RejectFrameSlides);
    }

    public int PrintHiddenSlides
    {
        get => 0;
        set => Record("PrintHiddenSlides", value, _world.RejectPrintHiddenSlides);
    }
}
