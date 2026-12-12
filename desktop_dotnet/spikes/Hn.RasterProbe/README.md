# Hn.RasterProbe

光栅化 spike（**不属于 `Hn.Desktop.sln`**，不被任何产品程序集引用）。只回答
`docs/overnight_cs/spike-findings.md` 里的三个问题，不含选型结论。

一行跑法（先 `. <WORKSPACE>\desktop_dotnet\tools\env.ps1`）：

```powershell
dotnet run -c Release -- <pdf> <页码(从1)> <dpi> <out.png> [重复次数]
# 例：dotnet run -c Release -- $env:TEMP\probe_31p_a4.pdf 3 300 $env:TEMP\p3.png 5
```

输出是 `key=value` 行（`pixelWidth` / `pixelHeight` / `renderMs` / `rawBytes` /
`pdfiumVersion` …），供 Python 侧直接比对。

其余三条脚本：

```powershell
python make_fixtures.py <out-dir>        # 生成 31 页 A4 / 方向 / 取整 三份 PDF
python compare.py <work-dir> <exe> <out.png>   # 量尺寸+边距，出 docs/overnight_cs/spike-compare.png
python native_deps.py <pdfium.dll>       # 读 PE 导入表：要不要 VC++ 运行时
```

`compare.py` 会把全部实测数字以 JSON 打到 stdout。

依赖：本机 `dotnet` 8.0.x；Python 3.12 + PyMuPDF 1.28.2 + numpy + Pillow。
**`Docnet.Core` 2.6.0（MIT）在本目录与产品项目 `src/Hn.Raster` 各有一份 PackageReference**；
spike 仍独立于 `Hn.Desktop.sln`，不参与产品构建。
