"""W5 安装脚本自检（只读对照 Python iss；不改 Python 安装脚本）：AppId/目录/快捷方式/升级保留用户数据/排除项超集/不夹带 Python 运行时。"""
from __future__ import annotations
import re, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PY_ISS = ROOT / "local_print_tool" / "installer" / "HN打印工具.iss"
CS_ISS = ROOT / "desktop_dotnet" / "installer" / "HN打印工具.iss"
SCRIPT = ROOT / "desktop_dotnet" / "tools" / "build-installer.ps1"
FAILS: list[str] = []
PASS = 0


def check(name, cond, detail=""):
    global PASS
    if cond:
        PASS += 1
        print("PASS", name)
    else:
        FAILS.append(name)
        print("FAIL", name, str(detail)[:300])


def main():
    py = PY_ISS.read_text(encoding="utf-8")
    cs = CS_ISS.read_text(encoding="utf-8")
    script = SCRIPT.read_text(encoding="utf-8")
    for key, val in {
        "AppId": r"AppId=\{\{6F2C8A91-4D7E-4B2A-9E3C-1F0D5B8A7C66\}",
        "DefaultDirName": r"DefaultDirName=\{autopf\}\\h_n printer",
        "OutputBaseFilename": r"OutputBaseFilename=h_n-printer_setup_v\{#MyAppVersion\}",
        "CloseApplications": r"CloseApplications=yes",
    }.items():
        check(f"C# iss preserves Python {key} semantic", re.search(val, cs) is not None and re.search(val, py) is not None)
    check("C# iss installs Hn.Desktop.exe with Start Menu + desktop shortcuts",
          all(s in cs for s in (r'Name: "{group}\HN打印工具"; Filename: "{app}\Hn.Desktop.exe"',
                                r'Name: "{autodesktop}\HN打印工具"; Filename: "{app}\Hn.Desktop.exe"; Tasks: desktopicon')))
    check("upgrade deletes legacy Python _internal / HN打印工具.exe / api before payload install",
          all(s in cs for s in (r'{app}\_internal', r'{app}\HN打印工具.exe', r'{app}\api')) and "PrepareToInstall" in cs and "taskkill.exe" in cs)
    uninstall_section = cs.split("[UninstallDelete]")[1].split("[Code]")[0] if "[UninstallDelete]" in cs else ""
    uninstall_active = "\n".join(line for line in uninstall_section.splitlines() if not line.strip().startswith(";"))
    check("uninstall leaves %APPDATA% user data untouched (no APPDATA delete directives)", "APPDATA" not in uninstall_active and "Delete:" not in uninstall_active)
    py_ex = re.search(r'Excludes:\s*"([^"]+)"', py).group(1)
    cs_ex = re.search(r'Excludes:\s*"([^"]+)"', cs).group(1)
    py_items = [s.strip() for s in py_ex.split(",") if s.strip()]
    cs_items = {s.strip().lower() for s in cs_ex.split(",") if s.strip()}
    missing = [x for x in py_items if x.lower() not in cs_items]
    check("C# iss Excludes is a superset of Python iss user-data list", not missing, missing)
    for extra in ("*.py", "*.pdb", "*.cs", "finance\\finance_hmac.key", "print_config.json", "printer-local.db", "agent_api.json", "logs", "file_cache", "updates"):
        check(f"C# Excludes additionally blocks {extra}", extra.lower() in cs_items)
    check("C# iss installs from C# publish dir only (not Python dist)", r'Source: "{#MyPublishDir}\*"' in cs and "dist\\HN打印工具" not in cs)
    check("build script auto detects ISCC (PATH/common dirs/-IsccPath) and reports PENDING_ISCC honestly",
          all(s in script for s in ("Get-Command ISCC.exe", "Inno Setup 6", "-IsccPath", "PENDING_ISCC", "PENDING", "待人工")))
    check("build script contains publish artifact exclusion self-check (Python runtime/user data/source/test/keys)",
          all(s.lower() in script.lower() for s in ("Test-PublishTree", "python.exe", "sumatrapdf.exe", "print_config.json", "print_data.json", "finance_hmac.key", "forbidden-pattern", "*.py")))
    check("build script optionally signs via signtool but never fakes signed status", "-SignTool" in script and "-SignCertificate" in script and "UNSIGNED_MANUAL_ACTION_REQUIRED" in script and "SIGNED_BY_PROVIDED_TOOL" in script)
    publish = ROOT / "desktop_dotnet" / "artifacts" / "installer" / "publish"
    if publish.is_dir():
        names = [p.name.lower() for p in publish.rglob("*") if p.is_file()]
        check("actual publish dir clean of Python/SumatraPDF/user data/source",
              not any(n.startswith("python") or n.endswith((".py", ".cs", ".pdb")) or n in ("sumatrapdf.exe", "print_config.json", "print_data.json", "finance_hmac.key") for n in names))
        check("actual publish dir has native pdfium.dll + finance assets",
              all((publish / p).is_file() for p in ("Hn.Desktop.exe", "pdfium.dll", "finance/settlement.html", "finance/chart.umd.min.js")))
    print("SUMMARY:", "PASS" if not FAILS else "FAIL", PASS, "FAIL", len(FAILS))
    return 0 if not FAILS else 1


if __name__ == "__main__":
    sys.exit(main())
