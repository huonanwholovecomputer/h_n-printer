#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收：云端字体库 COS 冷备脚本（P2）。

判据分两层：
1. 静态：脚本必须走 sqlite backup API（不是 cp 活动库）、打包 fonts/files、上传三个对象、
   复核远端大小、按月份保留、失败非零退出；
2. 行为：在临时 fonts/ 上真跑一遍 `--no-upload`，断言 tar.gz / db.gz / SHA256SUMS 都生成、
   校验和能在解压后对上，且不改动原库。

怎么跑：`python other/tests/verify_fonts_cos_backup.py`（退出码 0 = 全绿）。
本机没有 bash（Windows 未装 Git Bash）时行为段跳过，静态段仍然生效。
"""
import gzip
import hashlib
import io
import os
import shutil
import sqlite3
import subprocess
import sys
import tarfile
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SCRIPT = os.path.join(REPO, "mobile_apps", "printer-backend", "fonts_cos_backup.sh")
PASSED = 0
FAILED = []


def check(name, cond, detail=""):
    global PASSED
    if cond:
        PASSED += 1
        print(f"  ✅ {name}")
    else:
        FAILED.append(name)
        print(f"  ❌ {name}" + (f"  → {detail}" if detail else ""))


def _bash():
    for candidate in (r"C:\Program Files\Git\bin\bash.exe", r"C:\Program Files\Git\usr\bin\bash.exe"):
        if os.path.isfile(candidate):
            return candidate
    return shutil.which("bash")


def _msys_path(bash, path):
    r"""Git Bash 的 tar/gzip 认不出 `C:\...`（会当成远程主机），统一换成 /c/...。"""
    proc = subprocess.run([bash, "-lc", 'cygpath -u "$1"', "cygpath", path],
                          capture_output=True, text=True, encoding="utf-8",
                          errors="replace", timeout=30)
    converted = (proc.stdout or "").strip()
    return converted or path


def main():
    with open(SCRIPT, encoding="utf-8") as fh:
        src = fh.read()

    print("\n[1] 静态判据")
    check("文件存在且是 bash 脚本", os.path.isfile(SCRIPT) and src.startswith("#!/usr/bin/env bash"))
    check("严格模式 set -euo pipefail", "set -euo pipefail" in src)
    check("用 sqlite backup API 做一致性快照", ".backup(" in src and "PRAGMA integrity_check" in src)
    check("打包 fonts/files", 'tar "${TAR_ARGS[@]}"' in src and 'C "$FONTS_DIR" files' in src)
    check("上传字体包/库/校验和三个对象",
          src.count('"$COSCMD" upload') == 3)
    check("上传后复核远端大小", "远端缺少" in src and "大小与本地不一致" in src)
    check("按月份保留（KEEP_MONTHS）", "KEEP_MONTHS" in src and "delete -r" in src)
    check("清理前列前缀根目录（不是只列当月）",
          'list "$COS_PREFIX/"' in src and 'ALL_MONTHS="$(printf' in src)
    check("失败走非零退出码", "exit 4" in src and "exit 5" in src)
    check("不把 token/密钥写进日志", "PRINTER_TOKEN" not in src and "SecretKey" not in src)
    check("支持 dry-run 与 no-upload", "--dry-run" in src and "--no-upload" in src)

    bash = _bash()
    if not bash:
        print("\n[2] 行为段：未找到 bash，跳过 [HN-SKIP]（静态判据仍生效）")
        print(f"\nPASSED={PASSED} FAILED={len(FAILED)}")
        return 0 if not FAILED else 1

    print("\n[2] 行为：在临时字体库上跑 --no-upload")
    tmp = tempfile.mkdtemp(prefix="hn_fonts_cos_")
    fonts = os.path.join(tmp, "fonts")
    os.makedirs(os.path.join(fonts, "files"))
    with open(os.path.join(fonts, "files", "f_demo.ttf"), "wb") as fh:
        fh.write(b"\x00\x01\x00\x00" + b"demo-font" * 100)
    with open(os.path.join(fonts, "manifest.json"), "w", encoding="utf-8") as fh:
        fh.write("[]")
    db_path = os.path.join(fonts, "fonts.db")
    conn = sqlite3.connect(db_path)
    conn.execute("CREATE TABLE fonts (id TEXT PRIMARY KEY, family TEXT)")
    conn.execute("INSERT INTO fonts VALUES ('f_demo', '演示字体')")
    conn.commit()
    conn.close()

    stage = os.path.join(tmp, "stage")
    env = dict(os.environ)
    env.update({
        "FONTS_DIR": _msys_path(bash, fonts),
        "STAGE_DIR": _msys_path(bash, stage),
        "KEEP_STAGE": "1",
        "PYTHON": _msys_path(bash, sys.executable),
        "STAMP": "202611",
    })
    proc = subprocess.run([bash, _msys_path(bash, SCRIPT), "--no-upload"], env=env,
                          capture_output=True, text=True, encoding="utf-8",
                          errors="replace", timeout=120)
    check("脚本退出码 0", proc.returncode == 0,
          (proc.stderr or proc.stdout or "")[-400:])
    files_tar = os.path.join(stage, "fonts-files-202611.tar.gz")
    db_gz = os.path.join(stage, "fonts-202611.db.gz")
    sums = os.path.join(stage, "SHA256SUMS")
    check("生成字体包", os.path.isfile(files_tar), files_tar)
    check("生成数据库快照", os.path.isfile(db_gz), db_gz)
    check("生成 SHA256SUMS", os.path.isfile(sums), sums)

    if os.path.isfile(files_tar):
        with tarfile.open(files_tar, "r:gz") as tar:
            names = tar.getnames()
        check("字体包里有 files/f_demo.ttf", "files/f_demo.ttf" in names, str(names[:5]))
    if os.path.isfile(db_gz):
        raw_db = os.path.join(stage, "restored.db")
        with gzip.open(db_gz, "rb") as fh:
            data = fh.read()
        with open(raw_db, "wb") as fh:
            fh.write(data)
        conn = sqlite3.connect(raw_db)
        try:
            row = conn.execute("SELECT family FROM fonts WHERE id='f_demo'").fetchone()
        finally:
            conn.close()
        check("快照里字体行完整", row is not None and row[0] == "演示字体", str(row))

    if os.path.isfile(sums):
        lines = [ln for ln in open(sums, encoding="utf-8").read().splitlines() if ln.strip()]
        check("校验和两行", len(lines) == 2, str(lines))
        ok = True
        for line in lines:
            digest, name = line.split(None, 1)
            name = name.strip().lstrip("*")
            path = os.path.join(stage, name)
            with open(path, "rb") as fh:
                actual = hashlib.sha256(fh.read()).hexdigest()
            ok = ok and actual == digest
        check("校验和与文件一致", ok)

    conn = sqlite3.connect(db_path)
    try:
        n = conn.execute("SELECT COUNT(*) FROM fonts").fetchone()[0]
    finally:
        conn.close()
    check("原库未被改动", n == 1, f"rows={n}")
    shutil.rmtree(tmp, ignore_errors=True)

    print(f"\nPASSED={PASSED} FAILED={len(FAILED)}")
    if FAILED:
        for name in FAILED:
            print(f"  - {name}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
