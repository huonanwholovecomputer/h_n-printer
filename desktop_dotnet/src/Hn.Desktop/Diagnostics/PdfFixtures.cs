using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Hn.Engine.Client;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// 现场生成 <c>pdf.inspect</c> 的测试样本（1 / 7 / 31 页，31 页含 2 页横向；加密；200 字节垃圾）。
/// 用 <c>HN_PYTHON</c> 指向的同一个 Python 子进程调 PyMuPDF 生成 —— C# 侧**不引任何 PDF 库**。
/// 生成目录在 <c>%TEMP%</c>，Dispose 时删除。
/// </summary>
internal sealed class PdfFixtures : IDisposable
{
    private PdfFixtures(
        string directoryPath,
        string onePagePath,
        string sevenPagePath,
        string thirtyOnePagePath,
        string encryptedPath,
        string corruptPath)
    {
        DirectoryPath = directoryPath;
        OnePagePath = onePagePath;
        SevenPagePath = sevenPagePath;
        ThirtyOnePagePath = thirtyOnePagePath;
        EncryptedPath = encryptedPath;
        CorruptPath = corruptPath;
    }

    public string DirectoryPath { get; }

    public string OnePagePath { get; }

    public string SevenPagePath { get; }

    public string ThirtyOnePagePath { get; }

    public string EncryptedPath { get; }

    public string CorruptPath { get; }

    public static PdfFixtures Create()
    {
        var directoryPath = Path.Combine(
            Path.GetTempPath(),
            "hn-desktop-pdf-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directoryPath);

        try
        {
            var python = EngineClientOptions.ResolvePythonExecutable();
            var startInfo = new ProcessStartInfo
            {
                FileName = python,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(PythonScript);
            startInfo.Environment["HN_FIXTURE_DIR"] = directoryPath;
            startInfo.Environment["PYTHONIOENCODING"] = "utf-8";

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动 Python 生成 PDF 样本");
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(60_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 已经退出/无权杀：忽略
                }

                throw new InvalidOperationException("生成 PDF 样本超时（60s）");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"生成 PDF 样本失败（exit {process.ExitCode}）：{stderr.Trim()}");
            }

            using var document = JsonDocument.Parse(stdout.Trim());
            var root = document.RootElement;

            string Read(string key) =>
                root.GetProperty(key).GetString()
                ?? throw new InvalidOperationException($"PDF 样本缺少路径：{key}");

            return new PdfFixtures(
                directoryPath,
                Read("one"),
                Read("seven"),
                Read("thirtyone"),
                Read("encrypted"),
                Read("corrupt"));
        }
        catch (Exception)
        {
            TryDeleteDirectory(directoryPath);
            throw;
        }
    }

    public void Dispose() => TryDeleteDirectory(DirectoryPath);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private const string PythonScript = """
import json
import os

import pymupdf

directory = os.environ["HN_FIXTURE_DIR"]
os.makedirs(directory, exist_ok=True)


def make(name, page_count, landscape=()):
    document = pymupdf.open()
    for page_number in range(1, page_count + 1):
        if page_number in landscape:
            page = document.new_page(width=842, height=595)
        else:
            page = document.new_page(width=595, height=842)
        page.insert_text((72, 72), "page %d" % page_number, fontsize=12)
    path = os.path.join(directory, name)
    document.save(path)
    document.close()
    return path


result = {
    "one": make("one.pdf", 1),
    "seven": make("seven.pdf", 7),
    "thirtyone": make("thirtyone.pdf", 31, (3, 4)),
}

document = pymupdf.open()
document.new_page(width=595, height=842)
encrypted = os.path.join(directory, "encrypted.pdf")
document.save(
    encrypted,
    encryption=pymupdf.PDF_ENCRYPT_AES_128,
    owner_pw="owner",
    user_pw="user",
)
document.close()
result["encrypted"] = encrypted

corrupt = os.path.join(directory, "corrupt.pdf")
with open(corrupt, "wb") as handle:
    handle.write(b"%PDF-1.4\n" + b"x" * 191)
result["corrupt"] = corrupt

print(json.dumps(result))
""";
}
