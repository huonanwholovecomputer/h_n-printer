# -*- coding: utf-8 -*-
"""收支清算「🕒 打印时段」的**模型注入**验收（v7.39，2026-12-04）。

页面侧（时间轴的画法、判据、位置）由 verify_print_timeline.mjs 真渲染钉住；
这份脚本只管页面拿不到的那一半：**系数是本机打印档案的实测拟合，由 stats_server 注入**。

必须钉住的六件事：
  ① print_model_payload 的键与量纲：boot/sheet/flip 是秒，manual 是 0/1，source 只说 profile/default；
  ② 系数来自 PrinterProfile.speed_fit()（人工标定优先、否则实测样本拟合）而不是页面写死；
  ③ 本机要人工翻纸（auto_duplex 不是 True）⇒ manual=1（页面据此把双面整单按两趟算）；
     有自动双面器 ⇒ manual=0；
  ④ 读档案炸了也绝不抛 —— 回落 8.0 / 3.5 / 0 / manual=1 / source=default（时间轴宁可按默认画）；
  ⑤ 60 秒缓存：同一秒内两次调用是同一个对象；过期后重新读档案（改完标定刷新页面就生效）；
  ⑥ 真起的 StatsServer 吐出来的页面里，__PRINT_MODEL_JSON__ 已被换成可 JSON.parse 的对象，
     且与 print_model_payload() 同源（不是另拼的一份字符串）。

用法: python tests/verify_print_timeline_model.py   （exit 0 = 全部通过）
"""
import http.client
import io
import json
import os
import re
import sys
import tempfile
import time
import types

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace")

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

import printer_config                      # noqa: E402
import stats_server as ss                   # noqa: E402

PASSED = 0
FAILED = 0
TMP = tempfile.mkdtemp(prefix="hn_timeline_model_verify_")


def check(name, cond, detail=""):
    global PASSED, FAILED
    PASSED += 1
    if cond:
        print("[PASS] " + name)
    else:
        FAILED += 1
        print("[FAIL] " + name + ("  -- " + str(detail) if detail != "" else ""))


def section(t):
    print("\n" + "-" * 74)
    print(t)
    print("-" * 74)


def fake_profile(boot, sheet, flip, auto_duplex, measured=True):
    return types.SimpleNamespace(
        speed_fit=lambda: (boot, sheet),
        flip_ready_sec=flip,
        auto_duplex=auto_duplex,
        speed_samples=[1, 2, 3] if measured else [],
        speed_is_manual=bool(measured),
    )


def with_profile(prof):
    """把 printer_config.load_user_printer_profile 临时换成给定档案，并清掉缓存。"""
    orig = printer_config.load_user_printer_profile
    printer_config.load_user_printer_profile = lambda *a, **k: prof
    ss._PRINT_MODEL_CACHE["payload"] = None
    ss._PRINT_MODEL_CACHE["at"] = 0.0
    return orig


def restore_profile(orig):
    printer_config.load_user_printer_profile = orig
    ss._PRINT_MODEL_CACHE["payload"] = None
    ss._PRINT_MODEL_CACHE["at"] = 0.0


def main():
    section("A. print_model_payload()：键、量纲、来源")

    ss._PRINT_MODEL_CACHE["payload"] = None
    payload = ss.print_model_payload()
    check("A1 返回的键恰好是 boot/sheet/flip/manual/source",
          set(payload.keys()) == {"boot", "sheet", "flip", "manual", "source"}, payload)
    check("A2 boot/sheet/flip 是秒（0 <= boot <= 120、0.1 <= sheet <= 30、0 <= flip <= 600）",
          isinstance(payload["boot"], (int, float)) and 0 <= payload["boot"] <= 120
          and isinstance(payload["sheet"], (int, float)) and 0.1 <= payload["sheet"] <= 30
          and isinstance(payload["flip"], (int, float)) and 0 <= payload["flip"] <= 600, payload)
    check("A3 manual 只能是 0/1（页面据此决定双面整单算一趟还是两趟）",
          payload["manual"] in (0, 1), payload)
    check("A4 source 只能说 profile / default（页脚据此说清是实测还是默认值）",
          payload["source"] in ("profile", "default"), payload)
    check("A5 系数确实来自 PrinterProfile.speed_fit()（人工标定优先、否则拟合样本）",
          ss.print_model_payload()["source"] == ("profile"
                                                 if (bool(getattr(
                                                     printer_config.load_user_printer_profile(),
                                                     "speed_samples", None))
                                                     or bool(getattr(
                                                         printer_config.load_user_printer_profile(),
                                                         "speed_is_manual", False)))
                                                 else "default"))

    section("B. 口径：人工翻纸机型 ⇒ 两趟（manual=1）；自动双面机型 ⇒ 一趟（manual=0）")

    orig = with_profile(fake_profile(6.0, 2.5, 4.0, auto_duplex=False))
    try:
        p = ss.print_model_payload()
        check("B1 读得到档案时 boot/sheet/flip 原样取档案（6.0 / 2.5 / 4.0）",
              (p["boot"], p["sheet"], p["flip"]) == (6.0, 2.5, 4.0), p)
        check("B2 auto_duplex=False（本机要人工翻纸）⇒ manual=1",
              p["manual"] == 1, p)
        check("B3 档案里有实测样本 ⇒ source=profile（页面注明「取自实测样本」）",
              p["source"] == "profile", p)
    finally:
        restore_profile(orig)

    orig = with_profile(fake_profile(6.0, 2.5, 4.0, auto_duplex=True))
    try:
        check("B4 auto_duplex=True（有自动双面器）⇒ manual=0（双面只走一趟）",
              ss.print_model_payload()["manual"] == 0)
    finally:
        restore_profile(orig)

    orig = with_profile(fake_profile(6.0, 2.5, 4.0, auto_duplex=None, measured=False))
    try:
        p = ss.print_model_payload()
        check("B5 auto_duplex=None（没探测）也按人工翻纸算（manual=1），且 source=default",
              p["manual"] == 1 and p["source"] == "default", p)
    finally:
        restore_profile(orig)

    section("C. 兜底与缓存")

    def boom(*a, **k):
        raise RuntimeError("模拟档案损坏")

    orig = printer_config.load_user_printer_profile
    printer_config.load_user_printer_profile = boom
    ss._PRINT_MODEL_CACHE["payload"] = None
    ss._PRINT_MODEL_CACHE["at"] = 0.0
    try:
        p = ss.print_model_payload()
        check("C1 读档案抛异常 ⇒ 回落默认 8.0 / 3.5 / 0 / manual=1 / source=default，绝不抛",
              (p["boot"], p["sheet"], p["flip"], p["manual"], p["source"])
              == (8.0, 3.5, 0.0, 1, "default"), p)
    finally:
        printer_config.load_user_printer_profile = orig
        ss._PRINT_MODEL_CACHE["payload"] = None
        ss._PRINT_MODEL_CACHE["at"] = 0.0

    orig = with_profile(fake_profile(7.0, 3.0, 5.0, auto_duplex=False))
    try:
        a = ss.print_model_payload()
        b = ss.print_model_payload()
        check("C2 60 秒缓存：两次调用返回同一份对象（不每次重读档案）", a is b)
        ss._PRINT_MODEL_CACHE["at"] = time.time() - (ss._PRINT_MODEL_TTL + 5)
        printer_config.load_user_printer_profile = lambda *a, **k: fake_profile(
            4.0, 1.5, 2.0, auto_duplex=False)
        c = ss.print_model_payload()
        check("C3 缓存过期后重新读档案（刚标定完刷新页面就能用上新系数）",
              (c["boot"], c["sheet"], c["flip"]) == (4.0, 1.5, 2.0), c)
    finally:
        restore_profile(orig)

    section("D. 真起 StatsServer：页面里注入的是可 parse 的 JSON，且与 print_model_payload() 同源")

    data_file = os.path.join(TMP, "route", "print_data.json")
    os.makedirs(os.path.dirname(data_file), exist_ok=True)
    srv = ss.StatsServer(api_url="", token="route-token", port=0,
                         data_file=data_file, finance_mode="local")
    srv.start_in_thread()
    try:
        conn = http.client.HTTPConnection("127.0.0.1", srv.port, timeout=20)
        conn.putrequest("GET", "/settlement.html", skip_accept_encoding=True)
        conn.putheader("X-Launch-Token", srv.launch_token)
        conn.endheaders()
        r = conn.getresponse()
        body = r.read().decode("utf-8", "replace")
        conn.close()

        check("D1 GET /settlement.html → 200", r.status == 200, r.status)
        check("D2 页面里没有残留的 __PRINT_MODEL_JSON__ 占位符",
              "__PRINT_MODEL_JSON__" not in body)
        m = re.search(r"var _PRINT_MODEL_RAW = '([^']*)'", body)
        check("D3 页面上 _PRINT_MODEL_RAW 是一段字符串字面量（裸 HTML 里也能安全存在）", bool(m))
        injected = json.loads(m.group(1)) if m else None
        check("D4 注入的 JSON 能解析，且五个键齐全",
              isinstance(injected, dict)
              and set(injected.keys()) == {"boot", "sheet", "flip", "manual", "source"},
              injected)
        check("D5 注入值与 print_model_payload() 同源（不是页面侧另拼一份）",
              injected == ss.print_model_payload(), {"page": injected, "fn": ss.print_model_payload()})
        check("D6 模式占位符也已替换（不是只换了模型、把模式漏了）",
              "__FINANCE_MODE__" not in body)
    finally:
        try:
            srv.stop()
        except Exception:                                          # noqa: BLE001
            pass

    section("E. 页面侧的兜底（静态接线，防止有人把 fallback 删掉）")

    raw = open(os.path.join(LOCAL_TOOL, "finance", "settlement.html"), encoding="utf-8").read()
    check("E1 页面留了注入位 __PRINT_MODEL_JSON__",
          "__PRINT_MODEL_JSON__" in raw)
    check("E2 默认模型就是 8 / 3.5 / 0（本机档案没测过速时的保守值）",
          re.search(r"DEFAULT_PRINT_MODEL = \{ boot: 8(?:\.0)?, sheet: 3\.5, flip: 0(?:\.0)?", raw) is not None)
    check("E3 _printModel() 只在字符串以 { 开头时才 JSON.parse（裸 HTML 打开不会炸）",
          "raw.charAt(0) === '{'" in raw
          and re.search(r"function _printModel\(\)[\s\S]{0,900}?try \{[\s\S]{0,600}?JSON\.parse", raw) is not None)
    check("E4 解析失败不抛到外面（catch 里什么都不做，按默认值继续画）",
          re.search(r"_printModel\(\)[\s\S]{0,1400}?catch \(e\) \{ /\* 注入串坏了就按默认值画", raw) is not None)

    print("\n" + "=" * 74)
    print("已跑断言 %d 项，失败 %d 项" % (PASSED, FAILED))
    print("打印时段的模型注入验收：" + ("全部通过 ✅" if FAILED == 0 else "有 %d 项不通过 ❌" % FAILED))
    return 0 if FAILED == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
