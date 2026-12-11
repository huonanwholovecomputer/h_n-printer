using System.Diagnostics;
using System.Globalization;
using Docnet.Core;
using Docnet.Core.Converters;
using Docnet.Core.Models;

namespace Hn.RasterProbe;

/// <summary>
/// Rasterisation probe. Renders one page of a PDF to PNG through PDFium (Docnet.Core) and
/// prints machine-readable key=value diagnostics so the Python truth side can diff numbers.
///
///   Hn.RasterProbe &lt;pdf&gt; &lt;page-1based&gt; &lt;dpi&gt; &lt;out.png&gt; [reps]
/// </summary>
internal static class Program
{
    private static int Main(string[] rawArgs)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        if (rawArgs.Length < 4)
        {
            Console.Error.WriteLine("usage: Hn.RasterProbe <pdf-path> <page-1based> <dpi> <out.png> [reps]");
            return 2;
        }

        string pdfPath = rawArgs[0];
        int page1 = int.Parse(rawArgs[1], NumberStyles.Integer, CultureInfo.InvariantCulture);
        double dpi = double.Parse(rawArgs[2], NumberStyles.Float, CultureInfo.InvariantCulture);
        string outPng = rawArgs[3];
        int reps = rawArgs.Length > 4 ? int.Parse(rawArgs[4], NumberStyles.Integer, CultureInfo.InvariantCulture) : 1;
        if (reps < 1) reps = 1;

        if (!File.Exists(pdfPath))
        {
            Console.Error.WriteLine($"pdf not found: {pdfPath}");
            return 3;
        }

        // Docnet.Core's single-argument PageDimensions(double) is a SCALING FACTOR in
        // pixels-per-point (documented as PPI/72), NOT a DPI value. Passing 300.0 here would
        // render at 21600 DPI.
        double scale = dpi / 72.0;
        var dims = new PageDimensions(scale);

        var sw = Stopwatch.StartNew();

        using (var doc = DocLib.Instance.GetDocReader(pdfPath, dims))
        {
            long openMs = sw.ElapsedMilliseconds;
            int pageCount = doc.GetPageCount();
            int pageIndex = page1 - 1;

            Console.WriteLine($"pdfName={Path.GetFileName(pdfPath)}");
            Console.WriteLine($"pageCount={pageCount}");
            Console.WriteLine($"page={page1}");
            Console.WriteLine($"dpi={dpi.ToString("0.###", CultureInfo.InvariantCulture)}");
            Console.WriteLine($"scalingFactorPxPerPoint={scale.ToString("0.000000", CultureInfo.InvariantCulture)}");
            Console.WriteLine($"openMs={openMs}");

            if (pageIndex < 0 || pageIndex >= pageCount)
            {
                Console.Error.WriteLine($"page {page1} out of range 1..{pageCount}");
                return 4;
            }

            // Nominal page box in points, probed with a 1 px/pt (=72 dpi) reader. PDFium reports
            // these as integers, so fractional point sizes are truncated here by design.
            using (var nominal = DocLib.Instance.GetDocReader(pdfPath, new PageDimensions(1.0)))
            using (var nominalPage = nominal.GetPageReader(pageIndex))
            {
                Console.WriteLine($"nominalPtWidth={nominalPage.GetPageWidth()}");
                Console.WriteLine($"nominalPtHeight={nominalPage.GetPageHeight()}");
                Console.WriteLine($"nominalPageIndex={nominalPage.PageIndex}");
            }

            long[] renderMs = new long[reps];
            int width = 0, height = 0, rawLen = 0;
            byte[] image = null;

            for (int r = 0; r < reps; r++)
            {
                var swRender = Stopwatch.StartNew();
                using (var page = doc.GetPageReader(pageIndex))
                {
                    width = page.GetPageWidth();
                    height = page.GetPageHeight();
                    image = page.GetImage(new NaiveTransparencyRemover(255, 255, 255));
                    rawLen = image.Length;
                }
                swRender.Stop();
                renderMs[r] = swRender.ElapsedMilliseconds;
            }

            var swPng = Stopwatch.StartNew();
            PngWriter.WriteBgraAsPng(outPng, image, width, height);
            swPng.Stop();

            long pngBytes = new FileInfo(outPng).Length;

            Console.WriteLine($"pixelWidth={width}");
            Console.WriteLine($"pixelHeight={height}");
            Console.WriteLine($"rawBytes={rawLen}");
            Console.WriteLine($"bytesPerPixel={(width * height == 0 ? 0 : rawLen / (width * height))}");
            Console.WriteLine($"pngBytes={pngBytes}");
            Console.WriteLine($"renderMs={string.Join(',', renderMs)}");
            Console.WriteLine($"pngEncodeMs={swPng.ElapsedMilliseconds}");
            Console.WriteLine($"totalMs={sw.ElapsedMilliseconds}");
            Console.WriteLine($"pdfiumVersion={DescribePdfiumVersion()}");
        }

        return 0;
    }

    /// <summary>The native pdfium.dll exposes FPDF_GetVersion-style strings; Docnet does not
    /// surface it, so we report the file version of the loaded native library instead.</summary>
    private static string DescribePdfiumVersion()
    {
        try
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "pdfium.dll");
            if (!File.Exists(candidate))
            {
                candidate = Path.Combine(AppContext.BaseDirectory, "pdfium.dll");
            }
            if (!File.Exists(candidate))
            {
                return "unknown(not-in-output)";
            }
            var fvi = FileVersionInfo.GetVersionInfo(candidate);
            string v = string.IsNullOrWhiteSpace(fvi.FileVersion) ? "unknown(no-fileversion)" : fvi.FileVersion.Trim();
            return $"{v}";
        }
        catch (Exception ex)
        {
            return "unknown(" + ex.GetType().Name + ")";
        }
    }
}
