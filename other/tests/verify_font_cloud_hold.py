#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""云端字体库 P1 验收：holds 上报 / font_available 接收入口 / 自动上传接线。

只测客户端这一半（后端推送与管理端在 verify_font_cloud_api.py 的 [10][11]）：
  ① held_font_ids()：本机装着的字体才报，别名/全名/PS 名任一命中都算；
  ② FontCloud.holds()：POST /api/fonts/holds，带 client_id + font_ids，token 走头；
  ③ invalidate_catalog()：收到推送后旧清单缓存必须失效；
  ④ GUI 接线（静态断言）：启动/装完各报一次 holds、font_available 信号已连、
     自动上传开关不再置灰、自动上传只认「wants 里 wanted 的 key」；
  ⑤ 后端 socket 处理器真的注册了 font_available（读 cloud_client.py）。

跑法：python other/tests/verify_font_cloud_hold.py（退出码 0 才算绿）。
"""
import os
import re
import sys
import json
import shutil
import tempfile

sys.stdout.reconfigure(encoding="utf-8")

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
os.environ["HN_NO_DEVICE_TOKEN_ROTATE"] = "1"

PASSED = 0
FAILED = 0


def check(name, cond, detail=""):
    global PASSED, FAILED
    if cond:
        PASSED += 1
        print(f"  ✅ {name}")
    else:
        FAILED += 1
        print(f"  ❌ {name}" + (f" —— {detail}" if detail else ""))


class _Resp:
    def __init__(self, payload, status=200):
        self._payload = payload
        self.status_code = status
        self.headers = {}
        self.content = json.dumps(payload).encode("utf-8")

    def json(self):
        return dict(self._payload)

    def raise_for_status(self):
        return None


class _Session:
    """记录请求：只认 /holds，其它端点返回空清单。"""

    def __init__(self):
        self.calls = []

    def request(self, method, url, **kw):
        self.calls.append((method, url, kw))
        if str(url).endswith("/holds"):
            return _Resp({"success": True, "recorded": len(kw.get("json", {}).get("font_ids") or [])})
        return _Resp({"success": True, "fonts": [], "wants": []})


def main():
    import font_cloud

    print("\n[1] held_font_ids：本机装着的才算持有")
    catalog = {"fonts": [
        {"id": "f_a", "family": "华文行楷", "full_name": "STXingkai",
         "ps_name": "STXingkai", "aliases": ["stxingkai", "华文行楷"]},
        {"id": "f_b", "family": "思源黑体", "full_name": "Source Han Sans",
         "ps_name": "SourceHanSans", "aliases": ["sourcehansans"]},
        {"id": "f_c", "family": "", "full_name": "", "ps_name": "", "aliases": []},
        {"id": "f_d", "family": "方正小标宋简体", "aliases": []},
        {"id": "", "family": "没有 id 的字体"},
    ]}
    installed = {"华文行楷", "sourcehansans"}
    ids = font_cloud.held_font_ids(catalog, installed=lambda n: n in installed)
    check("命中别名（华文行楷）与 PS 名（SourceHanSans）", ids == ["f_a", "f_b"], str(ids))
    check("没装的、没名字的、没 id 的都不报", "f_c" not in ids and "f_d" not in ids, str(ids))
    check("全部未装 → 空列表",
          font_cloud.held_font_ids(catalog, installed=lambda n: False) == [])
    check("is_installed 抛异常不炸（跳过该字体）",
          font_cloud.held_font_ids(catalog, installed=lambda n: (_ for _ in ()).throw(RuntimeError())) == [])
    check("空清单 / None 安全", font_cloud.held_font_ids({}) == [] and font_cloud.held_font_ids(None) == [])

    print("\n[2] FontCloud.holds：POST /api/fonts/holds")
    tmp = tempfile.mkdtemp(prefix="hn_font_hold_")
    try:
        session = _Session()
        cloud = font_cloud.FontCloud("https://example.test", "tok-123", "dev-1",
                                     cache_path=os.path.join(tmp, "cache.json"),
                                     queue_path=os.path.join(tmp, "queue.json"),
                                     session=session)
        res = cloud.holds(["f_a", "f_b"])
        check("返回 success", res.get("success") is True, str(res))
        method, url, kw = session.calls[-1]
        check("POST 到 /api/fonts/holds", method == "POST" and url.endswith("/api/fonts/holds"), url)
        body = kw.get("json") or {}
        check("body 带 client_id 与 font_ids", body.get("client_id") == "dev-1"
              and body.get("font_ids") == ["f_a", "f_b"], str(body))
        headers = kw.get("headers") or {}
        check("token 走 X-Printer-Token 头（不进 URL）",
              headers.get("X-Printer-Token") == "tok-123" and "tok-123" not in url,
              str(headers))

        print("\n[3] invalidate_catalog：收到推送后清单缓存失效")
        cache = os.path.join(tmp, "cache.json")
        with open(cache, "w", encoding="utf-8") as fh:
            json.dump({"fetched_at": 1, "catalog": {"fonts": [{"id": "f_a"}]}}, fh)
        check("缓存文件已存在", os.path.exists(cache))
        cloud.invalidate_catalog()
        check("invalidate 后缓存文件被删", not os.path.exists(cache))
        check("cached_catalog 变空", cloud.cached_catalog() == {})

        print("\n[4] GUI / 客户端接线静态断言")
        gui_path = os.path.join(LOCAL_TOOL, "gui.py")
        client_path = os.path.join(LOCAL_TOOL, "cloud_client.py")
        sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
        from _source_loader import read_gui_tree_text  # noqa: E402
        gui = read_gui_tree_text().replace("_GUI.", "")
        with open(client_path, encoding="utf-8") as fh:
            client = fh.read()

        check("MainWindow 有 _report_cloud_font_holds", "def _report_cloud_font_holds" in gui)
        check("启动时报一次 holds",
              "QTimer.singleShot(4500, self._report_cloud_font_holds)" in gui)
        check("自动装完再报一次 holds",
              "QTimer.singleShot(600, self._report_cloud_font_holds)" in gui)
        check("hold 上报在后台线程（不卡界面）",
              'threading.Thread(target=_run, name="font-cloud-holds"' in gui)
        check("font_available 信号已连到 GUI",
              "self._cloud_client.font_available.connect(self._on_cloud_font_available)" in gui)
        check("GUI 收到推送只提示、不弹模态",
              "def _on_cloud_font_available" in gui and "showMessage" in gui)
        check("自动上传开关已不再置灰",
              "font_auto_upload.setEnabled(False)" not in gui)
        check("自动上传 worker 存在", "class CloudAutoUploadWorker" in gui)
        check("自动上传只扫用户字体目录",
              "font_install._fonts_dir()" in gui and "font_install.is_subset_candidate" in gui)
        check("自动上传只挑 wanted 的 key",
              "w.get(\"status\") == font_cloud.WANTED" in gui)
        check("自动上传默认关（不勾不跑）",
              "if not bool(getattr(self._config, \"cloud_font_auto_upload\", False)):" in gui)
        check("cloud_client 注册了 font_available 事件",
              '@sio.on("font_available")' in client)
        check("cloud_client 有 font_available 信号",
              "font_available = Signal(object)" in client)
        check("P1 状态词 wanted 已定义", font_cloud.WANTED == "wanted")

        print("\n[5] 设置页 values()/save() 真写自动上传")
        m = re.search(r'"font_auto_upload": bool\(([^)]+)\)', gui)
        check("values() 用复选框状态（不是回读旧配置）",
              bool(m) and "isChecked" in m.group(1), m.group(0) if m else "没找到")
        apply_path = gui
        check("_apply_cloud_settings 写入 cloud_font_auto_upload",
              "self._config.cloud_font_auto_upload = bool(" in apply_path)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

    print("\n" + "=" * 60)
    print(f"PASSED {PASSED}  FAILED {FAILED}")
    if FAILED:
        sys.exit(1)


if __name__ == "__main__":
    main()
