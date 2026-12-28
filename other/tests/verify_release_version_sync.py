# -*- coding: utf-8 -*-
"""验收 · 桌面版发布三处版本号一致性（2026-12-28 审查 Y17）

4.9.2 起每次手工改版本号，最容易漏的是 installer 默认值与 update.json：
  · local_print_tool/gui.py 的 APP_VERSION（运行时/更新比较的唯一来源）
  · local_print_tool/version_info.txt 的 filevers/prodvers/FileVersion/ProductVersion
  · local_print_tool/installer/HN打印工具.iss 的 #define MyAppVersion 默认值
  · local_print_tool/installer/update.json 的 version（清单模板必须同版；签名/哈希由发布步骤生成）

本脚本只锁这四个位置的版本一致性；Android 的 versionName/versionCode 与三份 app_update.json
由 verify_apk_version_manifest.py 负责，不在这里重复检查。
"""
import io
import json
import os
import re
import sys

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
TOOL = os.path.join(ROOT, "local_print_tool")

failures = []


def chk(name, ok, detail=""):
    if not ok:
        failures.append(name)
    print(("[PASS] " if ok else "[FAIL] ") + name + ("  -- " + str(detail) if detail and not ok else ""))


gui_src = open(os.path.join(TOOL, "gui.py"), encoding="utf-8").read()
m = re.search(r'^APP_VERSION\s*=\s*"([0-9]+(?:\.[0-9]+)+)"', gui_src, re.M)
version = m.group(1) if m else ""
chk("gui.py 有 APP_VERSION", bool(version), version)


def _version_tuple(ver):
    parts = [int(x) for x in ver.split(".")] + [0, 0, 0]
    return tuple(parts[:4])


vi = open(os.path.join(TOOL, "version_info.txt"), encoding="utf-8").read()
tuples = re.findall(r"(?:filevers|prodvers)=\(([^)]*)\)", vi)
want_tuple = str(_version_tuple(version)) if version else ""
for name, got in zip(("filevers", "prodvers"), tuples):
    got_tuple = str(tuple(int(x.strip()) for x in got.split(",") if x.strip()))
    chk("version_info.txt 的 %s 与 APP_VERSION 同步" % name, got_tuple == want_tuple, got_tuple)
for field in ("FileVersion", "ProductVersion"):
    mm = re.search(r"StringStruct\(u'%s', u'([^']*)'\)" % field, vi)
    got = mm.group(1) if mm else ""
    chk("version_info.txt 的 %s 字符串与 APP_VERSION 同步" % field, got == version, got)

iss_path = os.path.join(TOOL, "installer", "HN打印工具.iss")
iss = open(iss_path, encoding="utf-8-sig").read()
mm = re.search(r'^\s*#define\s+MyAppVersion\s+"([^"]+)"', iss, re.M)
iss_ver = mm.group(1) if mm else ""
chk(".iss 默认 MyAppVersion 与 APP_VERSION 同步", iss_ver == version, iss_ver)

upd_path = os.path.join(TOOL, "installer", "update.json")
try:
    upd = json.load(open(upd_path, encoding="utf-8"))
except (OSError, ValueError) as e:
    upd = {}
    print("[FAIL] 读取 installer/update.json 失败: %s" % e)
    failures.append("read update.json")
upd_ver = str(upd.get("version") or "")
chk("installer/update.json 的 version 与 APP_VERSION 同步", upd_ver == version,
    "%r vs %r；发版时请同步更新 version/md5/sha256/notes 并重新签名" % (upd_ver, version))
chk("update.json 带 ed25519 签名（sig_algo/sig 非空）",
    upd.get("sig_algo") == "ed25519" and bool(upd.get("sig")), upd.get("sig_algo"))
chk("update.json 不再带 url（4.9.0 起由下载码换短链）", "url" not in upd)

if failures:
    print("\n版本同步校验失败 %d 项" % len(failures))
    sys.exit(1)
print("\n发布版本同步：全部通过（%s）" % version)
