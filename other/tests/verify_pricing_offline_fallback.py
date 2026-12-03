"""验收：价格「离线兜底 + 改价立刻生效」（2026-12-02 现场）。

现场两件事：
  ① 成员B那台机意外离线后，价格从云端的 0.3/0.4 跳成 0.2/0.3（print_config 退回出厂默认 /
     结算页用了 DEFAULT_PRICING），离线单按错价计价；
  ② 在「收支统计 → 设置」里改完价格，本地工具右上角标签不跟着变（重启也不变）——
     原因是云端模式下 /api/pricing 连不上时**没有任何兜底**，而本地模式要等 300 秒轮询。

本脚本验证现在这条链：
  pricing_cache.py 的归一化/读写 → gui._sync_pricing 的来源优先级与兜底 →
  settlement.html 云端模式断网时按「上次云端价格 / 0.30-0.40」而不是 0.2/0.3 →
  stats_server 本地/云端改价都镜像进缓存。

跑法：python other/tests/verify_pricing_offline_fallback.py
退出码 0 = 全绿。
"""

import json
import os
import shutil
import subprocess
import sys
import tempfile
import types

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
for p in (LOCAL_TOOL, ROOT):
    if p not in sys.path:
        sys.path.insert(0, p)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def read_text(path):
    with open(path, "r", encoding="utf-8") as f:
        return f.read()


TMP = tempfile.mkdtemp(prefix="hn_pricing_")
try:
    # ══════════════════════════════════════════════════════════════════
    print("=== 1. pricing_cache：只收有效计价字段，读写原子 ===")
    import pricing_cache as pcache

    clean = pcache.normalize({"simplex_price": 0.3, "duplex_price": "0.4",
                              "cover_page_price": 0, "delivery_percentages": {"校内": 10, "bad": "x"},
                              "urgency_prices": {"加急": 2.5}, "junk": 1})
    check("非法标量（字符串/0 的单双面价）被丢掉", "duplex_price" not in clean, repr(clean))
    check("首页费 0 是「封面免费」，必须保留", clean.get("cover_page_price") == 0.0, repr(clean))
    check("负数价格被丢掉", "simplex_price" not in pcache.normalize({"simplex_price": -1}))
    check("合法标量收下", clean.get("simplex_price") == 0.3)
    check("映射表只留数字键值", clean.get("delivery_percentages") == {"校内": 10.0})
    check("不认识的字段不进缓存", "junk" not in clean)

    d1 = os.path.join(TMP, "d1")
    os.makedirs(d1, exist_ok=True)
    written = pcache.save(d1, {"simplex_price": 0.3, "duplex_price": 0.4}, "cloud")
    check("save 返回归一化结果", written == {"simplex_price": 0.3, "duplex_price": 0.4}, repr(written))
    check("缓存文件落在数据目录", os.path.exists(pcache.cache_path(d1)))
    loaded = pcache.load_with_meta(d1)
    check("load_with_meta 带回价格与来源",
          loaded and loaded["pricing"]["simplex_price"] == 0.3 and loaded["source"] == "cloud"
          and loaded["fetched_at"], repr(loaded))

    check("空/无效价格不会覆盖旧缓存", pcache.save(d1, {"simplex_price": 0}) is None
          and pcache.load(d1)["simplex_price"] == 0.3)
    with open(pcache.cache_path(d1), "w", encoding="utf-8") as f:
        f.write("{坏")
    check("缓存读坏 ⇒ 返回 None 不抛", pcache.load(d1) is None)
    check("没有缓存 ⇒ None", pcache.load(os.path.join(TMP, "nowhere")) is None)

    # ══════════════════════════════════════════════════════════════════
    print("\n=== 2. gui._sync_pricing：云端 → 缓存 → 本地，断网不缩回 0.2/0.3 ===")
    import printer_config as pcfg
    import gui as _gui

    class _Resp:
        ok = True

        def __init__(self, payload):
            self._payload = payload

        def json(self):
            return self._payload

    class _HTTP:
        def __init__(self, payload=None, exc=None):
            self.payload, self.exc = payload, exc

        def get(self, url, timeout=8):
            if self.exc:
                raise self.exc
            return _Resp(self.payload)

    _orig_http = _gui.http_requests
    _orig_local = _gui.load_local_data_file
    try:
        def _make_stub(cfg, data_dir):
            saved = {}

            def _save_config(sync_ui=True):
                saved["called"] = True
                cfg.save(os.path.join(data_dir, "print_config.json"))

            stub = types.SimpleNamespace(
                _config=cfg,
                _save_config=_save_config,
                _pricing_changed_flag=False,
                _pricing_source="",
                _on_pricing_synced=lambda: None,
                _pricingSynced=types.SimpleNamespace(emit=lambda: None),
                _pricing_watch_mtime={},
            )
            stub._pricing_source_files = types.MethodType(_gui.MainWindow._pricing_source_files, stub)
            stub._persist_pricing_cache = types.MethodType(_gui.MainWindow._persist_pricing_cache, stub)
            return stub, saved

        def _cfg_with(temp_dir, simplex=0.2, duplex=0.3):
            p = os.path.join(temp_dir, "print_config.json")
            c = pcfg.PrinterConfig()
            c.simplex_price = simplex
            c.duplex_price = duplex
            c.tabs = {}
            c.save(p)
            return c

        # (a) 云端成功：0.3/0.4 写进配置，并落兜底缓存
        d2 = os.path.join(TMP, "d2")
        os.makedirs(d2, exist_ok=True)
        cfg = _cfg_with(d2)
        cfg.cloud_enabled = True
        stub, saved = _make_stub(cfg, d2)
        stub._cloud_client = types.SimpleNamespace(api_url="https://hn-space.cn")
        _gui.http_requests = _HTTP({"success": True, "pricing": {"simplex_price": 0.3, "duplex_price": 0.4}})
        _gui.MainWindow._sync_pricing(stub, from_thread=False, cache_dir=d2)
        check("云端拿到价格 ⇒ 配置更新为 0.3/0.4",
              cfg.simplex_price == 0.3 and cfg.duplex_price == 0.4)
        check("云端成功 ⇒ 顺手写兜底缓存", (pcache.load(d2) or {}).get("duplex_price") == 0.4)
        check("来源标记为云端", "云端" in stub._pricing_source, stub._pricing_source)
        _cache_file = pcache.cache_path(d2)
        _mtime1 = os.path.getmtime(_cache_file)
        _gui.MainWindow._sync_pricing(stub, from_thread=False, cache_dir=d2)
        check("同样价格不重复写缓存（否则 mtime 变化会自激重同步）",
              os.path.getmtime(_cache_file) == _mtime1)

        # (b) 云端连不上：用兜底缓存（而不是 0.2/0.3）
        cfg2 = _cfg_with(d2, 0.2, 0.3)
        cfg2.cloud_enabled = True
        stub2, _ = _make_stub(cfg2, d2)
        stub2._cloud_client = types.SimpleNamespace(api_url="https://hn-space.cn")
        pcache.save(d2, {"simplex_price": 0.3, "duplex_price": 0.4,
                         "delivery_percentages": {"图书馆": 15.0},
                         "urgency_prices": {"中": 0.08}}, "cloud")
        _gui.http_requests = _HTTP(exc=RuntimeError("ReadTimeoutError"))
        _gui.MainWindow._sync_pricing(stub2, from_thread=False, cache_dir=d2)
        check("兜底缓存把配送百分比/加急价一起带回本地",
              cfg2.delivery_percentages == {"图书馆": 15.0}
              and cfg2.urgency_prices.get("中") == 0.08,
              f"{cfg2.delivery_percentages} / {cfg2.urgency_prices}")
        check("云端断网 ⇒ 用兜底缓存 0.3/0.4（不再停在 0.2/0.3）",
              cfg2.simplex_price == 0.3 and cfg2.duplex_price == 0.4)
        check("日志来源写清是兜底缓存", "兜底缓存" in stub2._pricing_source, stub2._pricing_source)

        # (c) 云端断网且没有缓存：保持原值，不乱改
        d3 = os.path.join(TMP, "d3")
        os.makedirs(d3, exist_ok=True)
        cfg3 = _cfg_with(d3, 0.2, 0.3)
        cfg3.cloud_enabled = True
        stub3, _ = _make_stub(cfg3, d3)
        stub3._cloud_client = types.SimpleNamespace(api_url="https://hn-space.cn")
        _gui.http_requests = _HTTP(exc=RuntimeError("offline"))
        _gui.MainWindow._sync_pricing(stub3, from_thread=False, cache_dir=d3)
        check("云端断网且无缓存 ⇒ 保持原值（0.2/0.3 不动）",
              cfg3.simplex_price == 0.2 and cfg3.duplex_price == 0.3)

        # (d) 本地模式：缓存优先（= 云端最后一版/本机最后一次改价）
        cfg4 = _cfg_with(d3, 0.2, 0.3)
        cfg4.cloud_enabled = False
        stub4, _ = _make_stub(cfg4, d3)
        stub4._cloud_client = None
        pcache.save(d3, {"simplex_price": 0.3, "duplex_price": 0.4}, "local")
        _gui.load_local_data_file = lambda: {"config": {"pricing": {"simplex_price": 0.9,
                                                                   "duplex_price": 0.9}}}
        _gui.MainWindow._sync_pricing(stub4, from_thread=False, cache_dir=d3)
        check("本地模式 ⇒ 缓存赢过 print_data.json 的旧值",
              cfg4.simplex_price == 0.3 and cfg4.duplex_price == 0.4,
              f"{cfg4.simplex_price}/{cfg4.duplex_price}")
        check("本地模式来源标记", "兜底缓存" in stub4._pricing_source, stub4._pricing_source)

        # (e) 本地模式且没有缓存：退回 print_data.json
        d4 = os.path.join(TMP, "d4")
        os.makedirs(d4, exist_ok=True)
        cfg5 = _cfg_with(d4, 0.2, 0.3)
        cfg5.cloud_enabled = False
        stub5, _ = _make_stub(cfg5, d4)
        stub5._cloud_client = None
        _gui.load_local_data_file = lambda: {"config": {"pricing": {"simplex_price": 0.55,
                                                                   "duplex_price": 0.65}}}
        _gui.MainWindow._sync_pricing(stub5, from_thread=False, cache_dir=d4)
        check("本地模式无缓存 ⇒ 读 print_data.json 的 0.55/0.65",
              cfg5.simplex_price == 0.55 and cfg5.duplex_price == 0.65)

        # (f) 巡检要盯的文件：云端盯改价标记、本地盯 print_data.json
        files_cloud = cfg.cloud_enabled and stub._pricing_source_files()
        # 秒级巡检：来源文件一变就置重同步时间戳（线程本身不在这里断言）
        import tempfile as _tf
        _watch = os.path.join(TMP, "watch")
        os.makedirs(_watch, exist_ok=True)
        _f = os.path.join(_watch, "pricing_cache.json")
        with open(_f, "w", encoding="utf-8") as fh:
            fh.write("{}")
        stubw = types.SimpleNamespace(
            _pricing_source_files=lambda: [_f],
            _pricing_watch_mtime={},
            _pricing_resync_at=0.0,
            _sync_pricing=lambda **kw: None,
        )
        stubw._maybe_resync_pricing = types.MethodType(_gui.MainWindow._maybe_resync_pricing, stubw)
        stubw._maybe_resync_pricing()          # 首次只记基线
        check("首次巡检只记基线、不触发", stubw._pricing_resync_at == 0.0)
        import time as _t
        _t.sleep(0.02)
        os.utime(_f, None)
        stubw._maybe_resync_pricing()
        check("来源文件 mtime 一变就触发重同步", stubw._pricing_resync_at > 0.0)

        check("云端模式巡检包含 pricing_touch.json",
              any(x.endswith("pricing_touch.json") for x in files_cloud), repr(files_cloud))
        check("巡检一定包含兜底缓存", any(x.endswith("pricing_cache.json") for x in files_cloud))
    finally:
        _gui.http_requests = _orig_http
        _gui.load_local_data_file = _orig_local

    # ══════════════════════════════════════════════════════════════════
    print("\n=== 3. stats_server：本地保存 / 云端改价都镜像进缓存 ===")
    import paths as _paths
    import stats_server as ss

    d5 = os.path.join(TMP, "d5")
    os.makedirs(d5, exist_ok=True)
    orig_dir = _paths.get_app_data_dir
    try:
        _paths.get_app_data_dir = lambda: d5
        ss._refresh_pricing_cache_from_local({"config": {"pricing": {"simplex_price": 0.3,
                                                                    "duplex_price": 0.4}}})
        check("本地保存的 config.pricing 被镜像进缓存",
              (pcache.load(d5) or {}).get("simplex_price") == 0.3)
        ss._refresh_pricing_cache_from_local({"config": {}})
        check("没有 pricing 时不覆盖缓存", (pcache.load(d5) or {}).get("simplex_price") == 0.3)

        class _Handler:
            pass

        h = _Handler()
        h.mirror = types.MethodType(ss._StatsHandler._mirror_cloud_pricing, h)
        h.mirror({"pricing": {"simplex_price": 0.31, "duplex_price": 0.41}})
        check("云端改价镜像进缓存", (pcache.load(d5) or {}).get("duplex_price") == 0.41)
        check("云端改价同时落 pricing_touch.json 标记（GUI 秒级巡检用）",
              os.path.exists(os.path.join(d5, "pricing_touch.json")))
    finally:
        _paths.get_app_data_dir = orig_dir

    # ══════════════════════════════════════════════════════════════════
    print("\n=== 4. settlement.html：云端模式断网不再按 0.2/0.3 计价（跑 JS）===")
    node = shutil.which("node")
    if not node:
        check("node 可用（跳过 JS 段就不算绿）", False, "找不到 node")
    else:
        html = read_text(os.path.join(LOCAL_TOOL, "finance", "settlement.html"))
        start = html.find("var PRICE_FALLBACK_SIMPLEX")
        end = html.find("/* 单面页/双面页摊纸", start)
        check("能截出价格规则函数块", start > 0 and end > start)
        block = html[start:end]
        js = """
const fs = require('fs');
const src = fs.readFileSync(process.argv[2], 'utf8');
const sandbox = {};
let store = {config: {pricing: {simplex_price: 0.2, duplex_price: 0.3}}};
let storeObj = {getItem: () => null, setItem: () => {}};
global.STORE = store;
global.localStorage = storeObj;
global.FINANCE_MODE = 'cloud';
eval(src);
const out = {};
global.STORE = store; global.FINANCE_MODE = 'cloud';
out.cloudStaleLocal = _priceRules();
global.localStorage = {getItem: () => JSON.stringify({simplex_price: 0.3, duplex_price: 0.4}),
                       setItem: () => {}};
_priceRulesCache = null;
out.cloudCached = _priceRules();
global.FINANCE_MODE = 'local';
_priceRulesCache = null;
out.localStore = _priceRules();
console.log(JSON.stringify(out));
"""
        js_path = os.path.join(TMP, "pricing_rules.cjs")
        with open(js_path, "w", encoding="utf-8") as f:
            f.write(js)
        blk_path = os.path.join(TMP, "pricing_rules_block.js")
        with open(blk_path, "w", encoding="utf-8") as f:
            f.write(block)
        proc = subprocess.run([node, js_path, blk_path], capture_output=True, text=True,
                              encoding="utf-8", errors="replace", timeout=60)
        check("node 跑完价格规则（exit 0）", proc.returncode == 0, (proc.stderr or "")[:300])
        if proc.returncode == 0:
            try:
                out = json.loads(proc.stdout.strip().splitlines()[-1])
            except Exception as e:            # noqa: BLE001
                out = {}
                check("node 输出可解析", False, f"{e}: {proc.stdout[:200]}")
            check("云端模式 + 本地 STORE 是 0.2/0.3 ⇒ 用 0.30/0.40 兜底（不拿老默认计价）",
                  out.get("cloudStaleLocal", {}).get("simplex_price") == 0.30
                  and out.get("cloudStaleLocal", {}).get("duplex_price") == 0.40,
                  json.dumps(out.get("cloudStaleLocal"), ensure_ascii=False))
            check("云端模式有上次云端价格 ⇒ 用 0.3/0.4",
                  out.get("cloudCached", {}).get("simplex_price") == 0.3)
            check("本地模式 ⇒ 仍然以本地 STORE 的 0.2/0.3 为准",
                  out.get("localStore", {}).get("simplex_price") == 0.2)
finally:
    shutil.rmtree(TMP, ignore_errors=True)

print("\n" + ("全部通过" if ok_all else "存在失败项"))
sys.exit(0 if ok_all else 1)

