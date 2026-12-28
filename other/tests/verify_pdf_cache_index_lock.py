# -*- coding: utf-8 -*-
"""验收 · pdf_cache/index.json 跨模块共享锁 + 原子写（2026-12-28 审查 G2）"""
import io
import json
import os
import sys
import tempfile
import threading

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL = os.path.join(REPO, "local_print_tool")
SANDBOX = tempfile.mkdtemp(prefix="hn_idx_lock_")
os.environ["APPDATA"] = SANDBOX
sys.path.insert(0, LOCAL)
os.chdir(LOCAL)

import pdf_cache_index as pci  # noqa: E402
import xlsx_printer as xp  # noqa: E402
import ppt_printer as pp  # noqa: E402

ok_all = True


def chk(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail and not cond else ""))


cache_dir = os.path.join(SANDBOX, "pdf_cache")
chk("同目录不同调用共享一把锁",
    pci.lock_for(cache_dir) is pci.lock_for(cache_dir + os.sep + ".." + os.sep + "pdf_cache"))

errors = []


def worker(prefix, start, count):
    try:
        for i in range(start, start + count):
            key = f"{prefix}{i:03d}"
            if prefix == "x":
                xp.upsert_cache_index(cache_dir, key, {"source_ext": ".xlsx", "page_count": 1})
            elif prefix == "p":
                pp.upsert_cache_index(cache_dir, key, {"source_ext": ".pptx", "page_count": 2})
            else:
                pci.upsert(cache_dir, key, {"source_ext": ".pdf"})
    except Exception as e:  # noqa: BLE001
        errors.append(repr(e))


threads = []
for prefix in ("x", "p", "c"):
    for offset in (0, 100):
        t = threading.Thread(target=worker, args=(prefix, offset, 50))
        threads.append(t)
        t.start()
for t in threads:
    t.join(30)

idx_path = os.path.join(cache_dir, "index.json")
try:
    idx = json.load(open(idx_path, encoding="utf-8"))
except Exception as e:  # noqa: BLE001
    idx = {}
    errors.append(f"index unreadable: {e}")

chk("并发写入无异常", not errors, errors[:3])
chk("并发 300 条索引一条不丢", len(idx) == 300, len(idx))
chk("索引同时含 xlsx/pptx/其它来源",
    idx.get("x000", {}).get("source_ext") == ".xlsx"
    and idx.get("p149", {}).get("source_ext") == ".pptx"
    and idx.get("c149", {}).get("source_ext") == ".pdf")
left = [n for n in os.listdir(cache_dir) if n.endswith(".tmp")]
chk("无遗留临时文件", not left, left)

if ok_all:
    print("\npdf_cache 索引共享锁验收：全部通过")
    sys.exit(0)
print("\npdf_cache 索引共享锁验收：存在失败")
sys.exit(1)
