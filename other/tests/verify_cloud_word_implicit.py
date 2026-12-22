# -*- coding: utf-8 -*-
"""云端 Word 转换引擎 = **隐式规则**（2026-10-26 晚，替代原「方案 B」设备级开关）验收

用户口径（原话）：
    「管理员直接默认不强制使用 LO 即可，普通用户必须强制使用 LO。
      也就是说这个行为直接隐式执行就行。」

规则（唯一判定本体 `printer_config.cloud_word_com_allowed`）：
  · 云端 .doc/.docx 默认强制 LibreOffice（S1-04：不执行宏，装没装 LO 是硬前提）；
  · **唯一例外**：该子任务是「管理员自打」（`is_admin_print`）**且**该文件由管理员上传
    （`uploader_is_admin`）⇒ 允许 Word/WPS COM（仍带 AutomationSecurity=3 / DisplayAlerts=0 /
    UpdateLinksAtOpen=False 硬化）；顾客内容永远强制 LO。
  · **不再有设备级开关**：没有 `print_config.cloud_word_engine`、没有移动端「☁ LO / ☁ Word」
    胶囊、没有 `POST /api/printer/cloud_word_engine`、没有 `cloud_word_state` 上报。

本脚本钉住的事实：
  ① 纯函数真值表（4 组）+ PrintWorker._cloud_com_allowed 的行为（不是"源码里有没有那句话"）；
  ② PrinterConfig 不再有该字段、旧配置残留字段被忽略；PrintJob 两个位往返保留；
  ③ 后端 `is_admin_uploader()` 行为（admin / super_admin 都算；普通用户/空 openid 不算）；
  ④ 后端两条下发通道（socket push / HTTP pull）都用它算 `uploader_is_admin`；
  ⑤ 开关确实**删干净**了：端点 404、claiming_devices 不带 cloud_word_* 字段、无镜像/事件；
  ⑥ 本地工具 / converter / 小程序 / APP 的静态接线（无开关、闸门仍在）；
  ⑦ 判据自证（变异必须变红）。

用法: python tests/verify_cloud_word_implicit.py   （exit 0 = 全部通过）
"""
import io
import os
import re
import shutil
import sys
import tempfile
import traceback
from datetime import datetime

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")
sys.path.insert(0, LOCAL_TOOL)

# ⚠ 必须在 import printer_config / gui **之前**把用户目录指到沙箱（gui 模块里的路径都是运行期读，
#   但以后若加模块级落盘就会写真实目录）。
os.environ["APPDATA"] = tempfile.mkdtemp(prefix="hn_cwi_appdata_")
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def section(title):
    print("\n" + "=" * 68)
    print(title)
    print("=" * 68)


# ==================== ① 纯函数真值表 ====================
section("① 隐式规则：cloud_word_com_allowed 只看上传者（2026-10-28 口径）")

from printer_config import (  # noqa: E402
    cloud_word_com_allowed, PrinterConfig, PrintJob,
)

_CASES = [
    (True, True, "管理员上传（含普通「接单」订单）→ 放行 COM"),
    (False, False, "顾客上传 → 强制 LibreOffice（S1-04 默认口径）"),
]
for up_p, want, label in _CASES:
    got = cloud_word_com_allowed(up_p)
    check(f"真值表（纯函数）：{label}", got is want, f"uploader={up_p} got={got}")

# 2026-10-28 口径变化：订单类型（is_admin_print）**不再参与**。旧写法接受两个入参，
# 现在多传一个必须直接报错 —— 这样"把订单类型当判据"的写法无法悄悄回流。
check("★ 纯函数只接受 1 个入参（旧的 admin_self_print 位置已不存在）",
      cloud_word_com_allowed(uploader_is_admin=True) is True)
_two_arg_raises = False
try:
    cloud_word_com_allowed(False, True)      # 旧的两参调用形状
except TypeError:
    _two_arg_raises = True
check("★ 旧的两参调用形状必须报错（防止订单类型判据回流）", _two_arg_raises)

# 设备端真正用的是 PrintWorker._cloud_com_allowed（不是直接调纯函数）—— 空壳对象直调未绑定方法，
# 不需要 QApplication。有人往方法体里插 `return True` 时，"应强制 LO"的用例必须变红。
try:
    import gui  # noqa: E402
except Exception:
    traceback.print_exc()
    check("能导入 gui（行为断言的前提）", False, "导入 gui 失败 ⇒ 行为判据无法成立")
    gui = None

if gui is not None:
    class _SelfStub:
        pass

    def _gui_allow(self_print, uploader):
        s = _SelfStub()
        job = PrintJob(admin_self_print=self_print, uploader_is_admin=uploader)
        return gui.PrintWorker._cloud_com_allowed(s, job)

    check("★ 行为：PrintWorker._cloud_com_allowed 只看上传者",
          _gui_allow(True, True) is True
          and _gui_allow(True, False) is False
          and _gui_allow(False, False) is False)
    check("★ 行为：订单类型（admin_self_print）**不影响**结论 —— "
          "现场 HN20261028-0002 就是「管理员上传 + 普通接单」被旧规则判成强制 LO",
          _gui_allow(False, True) is True)
    check("★ 行为：PrintWorker 不再读任何「本机策略」属性（旧 _cloud_word_engine 已删）",
          not hasattr(_SelfStub(), "_cloud_word_engine"))
    # 变异自证：把判定函数换成无条件 True，真值表必须红
    _orig_pred = gui.cloud_word_com_allowed
    gui.cloud_word_com_allowed = lambda *a, **kw: True
    _mut_red = not (_gui_allow(False, False) is False)
    gui.cloud_word_com_allowed = _orig_pred
    check("★ 变异「判定恒 True」→ 真值表必须变红（证明行为断言不是恒真）", _mut_red)

# ==================== ② 配置 / PrintJob 字段 ====================
section("② PrinterConfig 不再有 cloud_word_engine；PrintJob 两个位往返保留")

_cfg = PrinterConfig()
check("★ PrinterConfig 没有 cloud_word_engine 字段（开关已删）",
      not hasattr(_cfg, "cloud_word_engine"))
check("★ to_dict 不再写 cloud_word_engine",
      "cloud_word_engine" not in _cfg.to_dict())
_legacy = PrinterConfig.from_dict({"cloud_word_engine": "admin_self_com"})
check("旧配置里的残留字段被忽略、且不会写回（升级后自然消失）",
      not hasattr(_legacy, "cloud_word_engine")
      and "cloud_word_engine" not in _legacy.to_dict())

j = PrintJob.from_dict({"task_id": 3, "admin_self_print": True, "uploader_is_admin": True})
check("PrintJob 往返保留 admin_self_print / uploader_is_admin（崩溃续打不丢放行判定）",
      j.admin_self_print is True and j.to_dict().get("admin_self_print") is True
      and j.uploader_is_admin is True and j.to_dict().get("uploader_is_admin") is True)
check("PrintJob 缺字段默认 False（顾客单/旧数据按最严处理）",
      PrintJob.from_dict({}).admin_self_print is False
      and PrintJob.from_dict({}).uploader_is_admin is False)

# ==================== ③ 后端夹具 ====================
tmp = tempfile.mkdtemp(prefix="hn_cloud_word_")
dst = os.path.join(tmp, "printer-backend")
shutil.copytree(SRC, dst, ignore=shutil.ignore_patterns(
    "__pycache__", "orders.db", "users.db", "uploads", "logs", "venv"))
sys.path.insert(0, dst)
os.chdir(dst)
try:
    import app as backend
    print(f"imported app.py from {dst}")
except Exception:
    traceback.print_exc()
    sys.exit("无法导入 app.py")

backend.init_db()

CID = "DESKTOP-WORD-a1b2"
ADMIN_OID, USER_OID, SUPER_OID = "openid-admin", "openid-user", "openid-super"
backend.PRINTER_TOKEN = "test-token"
backend.compute_role = lambda oid: ("admin" if oid == ADMIN_OID else "user")
backend.SUPER_ADMIN_OPENID = SUPER_OID
ADMIN_TOKEN = backend.token_serializer.dumps(ADMIN_OID)
USER_TOKEN = backend.token_serializer.dumps(USER_OID)
backend.register_device(CID, "DESKTOP-WORD")
backend.get_claiming_devices = lambda: {CID: {"claimed_at": "", "owner_name": "张三"}}
backend.get_claiming_device_ids = lambda: [CID]


def _online(flag=True):
    backend.printer_clients.clear()
    if flag:
        backend.printer_clients[CID] = {
            "sid": "sid-word", "heartbeat": datetime.now(), "connected_at": datetime.now()}


# ==================== ④ is_admin_uploader（行为）====================
section("④ 后端 is_admin_uploader：admin / super_admin 都算，普通用户不算")

_up = backend.is_admin_uploader
check("admin 上传 → True", _up(ADMIN_OID) is True, repr(_up(ADMIN_OID)))
check("★ super_admin 上传 → True（它有自己的 openid，不保证在 ADMIN_OPENIDS 里）",
      _up(SUPER_OID) is True, repr(_up(SUPER_OID)))
check("普通用户上传 → False", _up(USER_OID) is False, repr(_up(USER_OID)))
check("空 / None → False（fail-closed）",
      _up("") is False and _up(None) is False)

# ==================== ④b 页数分析也按「上传者」放行 COM ====================
section("④b 页数分析请求下发的 uploader_is_admin（决定分析用 LO 还是 Word/WPS）")

# 现场（2026-10-28 21:40，管理员成员C）：分析走 LibreOffice 报「云端来源：Office 强制
# LibreOffice」，打印却按管理员例外走 Word ⇒ 同一份文件两套引擎，页数对不上。
# 旧口径「页数分析永远不传 allow_cloud_com」的理由是"上传时还不知道订单归属"，
# 而 2026-10-28 起判定只看上传者，`files.openid` 在分析请求那一刻就已经知道。

class _FakeSio:
    def __init__(self):
        self.sent = []

    def emit(self, event, payload=None, to=None):
        self.sent.append({"event": event, "payload": payload, "to": to})


def _seed_upload(file_id, openid):
    """造一行「本次上传自己的副本」（S2-05：每次上传各自一行，openid 就是上传者）。"""
    p = os.path.join(tmp, f"{file_id}.doc")
    with open(p, "wb") as f:
        f.write(b"\xd0\xcf\x11\xe0fake-doc")
    conn = backend.get_db()
    conn.execute(
        "INSERT OR REPLACE INTO files (id, original_name, saved_name, path, size, created_at,"
        " page_count, page_count_verified, md5, openid) VALUES (?,?,?,?,?,?,?,?,?,?)",
        (file_id, "附件5.doc", "附件5.doc", p, os.path.getsize(p),
         datetime.now().strftime("%Y-%m-%d %H:%M:%S"), 0, 0, f"md5-{file_id}", openid),
    )
    conn.commit()
    conn.close()


def _analyze_payload(file_id, openid):
    _seed_upload(file_id, openid)
    _online(True)
    fake = _FakeSio()
    orig_sio = backend.socketio
    backend.socketio = fake
    try:
        backend._last_page_analysis_push.clear()
        backend.request_page_analysis(file_id, "附件5.doc", prefer_client=CID)
    finally:
        backend.socketio = orig_sio
    hits = [s for s in fake.sent if s["event"] == "analyze_page_count"]
    return hits[0]["payload"] if hits else {}


_p_admin = _analyze_payload("file-admin-doc", ADMIN_OID)
_p_user = _analyze_payload("file-user-doc", USER_OID)
_p_super = _analyze_payload("file-super-doc", SUPER_OID)
_p_empty = _analyze_payload("file-empty-doc", "")

check("★ 管理员上传的 .doc → analyze_page_count 带 uploader_is_admin=True（分析走 Word/WPS）",
      _p_admin.get("uploader_is_admin") is True, repr(_p_admin.get("uploader_is_admin")))
check("★ super_admin 上传 → True（与 is_admin_uploader 同一口径，不漏超管）",
      _p_super.get("uploader_is_admin") is True, repr(_p_super.get("uploader_is_admin")))
check("★ 顾客上传的 .doc 不再下发本地分析（2026-12 迁回服务端 LibreOffice）",
      _p_user == {}, repr(_p_user))
check("openid 为空（历史数据）同样不下发本地分析（fail-closed）",
      _p_empty == {}, repr(_p_empty))
check("回归：载荷其余字段不变（file_id / download_url / source_md5 / file_name）",
      _p_admin.get("file_id") == "file-admin-doc"
      and bool(_p_admin.get("download_url"))
      and _p_admin.get("file_name") == "附件5.doc"
      and "source_md5" in _p_admin, str(sorted(_p_admin)))

# ==================== ⑤ 开关删干净：端点 / 镜像 / 下发字段 ====================
section("⑤ 旧开关确实删干净（端点 404 / 无镜像 / 列表不不再下发 cloud_word_*）")

_forbidden = ["printer_cloud_word", "_cloud_word_state_of", "_set_cloud_word_state",
              "_cloud_word_toggle_problem", "CLOUD_WORD_ENGINES",
              "set_cloud_word_engine", "cloud_word_state"]
_still = [n for n in _forbidden if hasattr(backend, n)]
check("★ 后端不再有云端 Word 引擎镜像 / 闸门 / 事件名等符号", not _still, str(_still))

client = backend.app.test_client()
_online(True)
r = client.post("/api/printer/cloud_word_engine",
                json={"client_id": CID, "engine": "admin_self_com"},
                headers={"Authorization": f"Bearer {ADMIN_TOKEN}"})
check("★ POST /api/printer/cloud_word_engine 已删除（404，不是 200/500）",
      r.status_code == 404, f"status={r.status_code}")

_dev = (client.get("/api/claiming_devices").get_json() or {}).get("devices") or []
_d0 = next((d for d in _dev if d.get("client_id") == CID), {})
check("★ /api/claiming_devices 不再下发 cloud_word_* 字段",
      not [k for k in _d0 if str(k).startswith("cloud_word")], str(sorted(_d0)))
check("回归：攒批开关字段仍在（没被顺手删掉）",
      all(k in _d0 for k in ("stack_mode", "stack_busy", "stack_can_toggle", "stack_reason")),
      str(sorted(_d0)))

# ==================== ⑥ 三端静态接线 ====================
section("⑥ 三端静态接线（本地工具 / 后端两条通道 / 小程序 / APP）")

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
app_src = read_backend_tree_text()
cc_src = open(os.path.join(REPO, "local_print_tool", "cloud_client.py"), encoding="utf-8").read()
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gui_src = read_gui_tree_text().replace("_GUI.", "")
conv_src = open(os.path.join(REPO, "local_print_tool", "converter.py"), encoding="utf-8").read()
cfg_src = open(os.path.join(REPO, "local_print_tool", "printer_config.py"), encoding="utf-8").read()
mp_js = open(os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.js"),
             encoding="utf-8").read()
mp_wxml = open(os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.wxml"),
               encoding="utf-8").read()
mp_wxss = open(os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.wxss"),
               encoding="utf-8").read()
apk_app = open(os.path.join(REPO, "mobile_apps", "android_app", "www", "app.js"),
               encoding="utf-8").read()
apk_css = open(os.path.join(REPO, "mobile_apps", "android_app", "www", "styles.css"),
               encoding="utf-8").read()


def _p_backend_push(src):
    return 'task_msg["uploader_is_admin"] = _APP._file_uploader_is_admin(file_id)' in src


def _p_backend_pull(src):
    return '"uploader_is_admin": _APP._file_uploader_is_admin(task.get("file_id") or ""),' in src


def _gui_allow_body(src):
    """取出 `_cloud_com_allowed` 的函数体（到下一个 `def ` 为止），供谓词与变异共用。

    判定"订单类型是否参与"时必须**先去掉注释与 docstring**：方法的 docstring 里会写
    到 `admin_self_print`（解释为什么不再看它），拿原文判定会误红。
    """
    m = re.search(r"def _cloud_com_allowed\(self,\s*job\).*?\n(?=\s{4}def )", src, re.S)
    if not m:
        return ""
    body = re.sub(r'""".*?"""', "", m.group(0), flags=re.S)
    return "\n".join(ln for ln in body.splitlines() if not ln.strip().startswith("#"))


def _p_gui_allow(src):
    """放行位：纯函数 + **只看上传者**（不看订单类型、没有任何策略参数）。"""
    body = _gui_allow_body(src)
    return (bool(body)
            and "cloud_word_com_allowed(getattr(job, \"uploader_is_admin\", False))" in body
            and "admin_self_print" not in body
            and "self._cloud_word_engine" not in src)


def _p_gui_preconvert(src):
    return bool(re.search(r"allow_cloud_com=cloud_word_com_allowed\(\s*\n\s*"
                          r"getattr\(task,\s*'uploader_is_admin',\s*False\)\)", src))


def _p_doc_cache_guard(src):
    """`.doc` 缓存身份缺陷的守卫：放行 COM + 缓存无引擎身份 ⇒ 不采纳既有缓存。

    按位置切片而不是正则：条件本身跨行且带括号（`(".doc", ".docx")`），正则会被内层右括号
    提前截断，谓词就成了恒真。
    """
    i = src.find("_skip_cache_for_com")
    if i < 0:
        return False
    chunk = src[i:i + 500]
    return ("_com_allowed" in chunk and "not _cache_identity_known" in chunk
            and "_cache_identity_known = bool(cache_engine)" in src
            and 'cached_pdf = ""' in src)


check("★ 后端：socket push 通道用 is_admin_uploader 算 uploader_is_admin",
      _p_backend_push(app_src))
check("★ 后端：HTTP pull 通道用 is_admin_uploader 算 uploader_is_admin",
      _p_backend_pull(app_src))
check("★ 本地工具：放行位走纯函数、只读「上传者」一个位（订单类型不参与）",
      _p_gui_allow(gui_src))
check("本地工具：云端任务预转换只按上传者给 allow_cloud_com", _p_gui_preconvert(gui_src))
check("★ 本地工具：`.doc` 的「无引擎身份缓存」不再挡住 COM（2026-10-28 修的缺陷）",
      _p_doc_cache_guard(gui_src))
# 2026-12：新增 Markdown 页数分析写入「按 md_engine 隔离」的打印缓存（与 Office 无关；
# Office 分析产物仍然不写缓存，否则 .doc 的 LO 版本会被打印路径复用）。
# 现在两处：.pdf 下载处 + md 引擎隔离缓存处。
check("★ 页数分析路径不再把 Office 产物写进打印缓存（.doc 的 LO 版本会被打印路径复用）",
      cc_src.count("self._save_pdf_to_cache(") == 2
      and "engine=_cache_engine" in cc_src,
      f"出现 {cc_src.count('self._save_pdf_to_cache(')} 次（.pdf 下载 + md 引擎隔离缓存）")


def _p_backend_analysis(src):
    """页数分析载荷按文件上传者算 uploader_is_admin（publisher 文件按管理员算）。"""
    return '"uploader_is_admin": _APP._file_uploader_is_admin(file_id),' in src


def _p_analysis_com(src):
    """分析侧把 allow_cloud_com 真的传给 converter（不是只读出字段不用）。"""
    return ("from_cloud=True, allow_cloud_com=bool(allow_cloud_com))" in src
            and "allow_cloud_com=allow_cloud_com)" in src)   # _spawn → _analyze 的透传


def _p_analysis_cache_guard(src):
    """放行 COM 时 `.doc` / `.docx` 不采纳「引擎身份不明」的既有缓存。

    2026-11-25：`.doc` 也纳入隔离（WPS 生成的 .doc 页码是页脚文本框，Word 渲染会丢数字），
    分析侧改为**下载后按内容推断引擎**再查缓存；推断不出且放行 COM ⇒ 跳过重转。
    """
    return ('if source_md5 and ext not in _CACHE_ENGINE_ISOLATED_EXTS:' in src
            and '_cache_engine = self._infer_cache_engine(temp_dl, ext)' in src
            and 'bool(allow_cloud_com) and ext in _CACHE_ENGINE_ISOLATED_EXTS and not _cache_engine' in src
            and 'self._get_cached_pdf(source_md5, "", _cache_engine)' in src)


# 日志去重（取消 / 收到任务 / 下载完成）不在本脚本，见 tests/verify_cloud_log_dedup.py


check("★ 后端：页数分析下发 uploader_is_admin（按 files.openid = 该副本的上传者）",
      _p_backend_analysis(app_src))
check("★ 本地工具：页数分析把 allow_cloud_com 透传到 converter.convert",
      _p_analysis_com(cc_src))
check("★ 本地工具：放行 COM 时 .doc 跳过无引擎身份的既有缓存（与打印侧同口径）",
      _p_analysis_cache_guard(cc_src))
check("本地工具：安全口径默认值 False（converter 闸门仍在）",
      "if from_cloud and ext in COM_OFFICE_EXTS and not allow_cloud_com:" in conv_src
      and "allow_cloud_com: bool = False" in conv_src)
check("本地工具：cloud_client 仍下发 / 落地 uploader_is_admin",
      '"uploader_is_admin"' in cc_src and "self.uploader_is_admin" in cc_src)
check("本地工具：gui / cloud_client 不再有任何开关接线",
      not any(k in gui_src for k in ("_cloud_word_policy", "_report_cloud_word_state",
                                     "_on_remote_cloud_word_engine", "cloud_word_engine"))
      and "cloud_word" not in cc_src)
check("printer_config：不再定义白名单 / 规范化函数",
      "CLOUD_WORD_ENGINES" not in cfg_src
      and "normalize_cloud_word_engine" not in cfg_src
      and "def cloud_word_com_allowed(" in cfg_src)

check("★ 小程序：设备卡不再有「☁ LO / ☁ Word」开关",
      "cloud_word" not in mp_wxml and "onToggleCloudWord" not in mp_wxml
      and "cloud_word_engine" not in mp_js
      and "/api/printer/cloud_word_engine" not in mp_js)
check("★ APP：设备卡不再有「☁ LO / ☁ Word」开关",
      "cloud_word" not in apk_app and "toggleCloudWord" not in apk_app
      and "cloudWordToggleBtnHtml" not in apk_app)
check("两端样式里也没有该按钮的残留（.device-word-btn）",
      "device-word-btn" not in mp_wxss and "device-word-btn" not in apk_css)
check("回归：攒批开关两端都还在（别把设备卡整块删了）",
      "onToggleStackMode" in mp_wxml and "toggleStackMode" in apk_app
      and "/api/printer/stack_mode" in mp_js and "/api/printer/stack_mode" in apk_app)

# ==================== ⑦ 判据自证（变异必须变红）====================
section("⑦ 判据自证（防恒真守卫）")

_mut = app_src.replace('task_msg["uploader_is_admin"] = _APP._file_uploader_is_admin(file_id)',
                       'task_msg["uploader_is_admin"] = (_APP.compute_role(o_row["openid"] or "") == "admin")')
check("B1 push 通道退回 compute_role(...)=='admin'（漏掉 super_admin）→ 判据变红",
      _mut != app_src and not _p_backend_push(_mut))

_mut = app_src.replace('"uploader_is_admin": _APP._file_uploader_is_admin(task.get("file_id") or ""),',
                       '"uploader_is_admin": False and _APP._file_uploader_is_admin(task.get("file_id") or ""),')
check("B2 pull 通道恒 False（管理员单永远进不了 COM）→ 判据变红",
      _mut != app_src and not _p_backend_pull(_mut))

_mut = gui_src.replace('cloud_word_com_allowed(getattr(job, "uploader_is_admin", False))',
                       "True")
check("B3 放行位恒 True（顾客上传也进 COM）→ 判据变红",
      _mut != gui_src and not _p_gui_allow(_mut))

_mut = gui_src.replace(
    'cloud_word_com_allowed(getattr(job, "uploader_is_admin", False))',
    ('cloud_word_com_allowed(getattr(job, "admin_self_print", False), '
     'getattr(job, "uploader_is_admin", False))'))
check("B4 把订单类型判据塞回放行位（旧口径复活）→ 判据变红",
      _mut != gui_src and not _p_gui_allow(_mut))

_mut = gui_src.replace(
    'cloud_word_com_allowed(getattr(job, "uploader_is_admin", False))',
    'cloud_word_com_allowed("libreoffice", getattr(job, "uploader_is_admin", False))')
check("B5 把「本机策略」参数塞回放行位（开关复活）→ 判据变红",
      _mut != gui_src and not _p_gui_allow(_mut))

_mut = gui_src.replace(
    '_skip_cache_for_com = (_com_allowed and ext in (".doc", ".docx")',
    '_skip_cache_for_com = (False and ext in (".doc", ".docx")')
check("B8 去掉「无引擎身份缓存」闸门（.doc 又会被 LO 产物顶掉）→ 判据变红",
      _mut != gui_src and not _p_doc_cache_guard(_mut))

_mut = app_src.replace('"uploader_is_admin": _APP._file_uploader_is_admin(file_id),', "False,")
check("B9 分析载荷恒 False（管理员文档的分析永远走 LO）→ 判据变红",
      _mut != app_src and not _p_backend_analysis(_mut))

_mut = cc_src.replace("from_cloud=True, allow_cloud_com=bool(allow_cloud_com))",
                      "from_cloud=True)")
check("B10 分析侧不传 allow_cloud_com（退回\"页数分析永远走 LO\"）→ 判据变红",
      _mut != cc_src and not _p_analysis_com(_mut))

_mut = cc_src.replace('bool(allow_cloud_com) and ext in _CACHE_ENGINE_ISOLATED_EXTS and not _cache_engine',
                      'bool(allow_cloud_com) and False and not _cache_engine')
check("B11 分析侧不跳过「引擎身份不明」的缓存（回报错引擎的页数）→ 判据变红",
      _mut != cc_src and not _p_analysis_cache_guard(_mut))

_mut = mp_wxml.replace('<text class="device-state',
                       '<view catchtap="onToggleCloudWord">☁ LO</view>\n              <text class="device-state',
                       1)
check("B6 小程序把「☁ LO」开关加回来 → 移动端判据变红",
      _mut != mp_wxml and ("cloud_word" in _mut or "onToggleCloudWord" in _mut))

# 行为面：纯函数对同一组输入必须给出稳定、可区分的结果（不是恒 True / 恒 False）
_pairs = [((True,), True), ((False,), False)]
check("B7 纯函数对相同输入稳定且可区分（排除恒真/恒假实现）",
      all(cloud_word_com_allowed(*a) is w for a, w in _pairs)
      and cloud_word_com_allowed(True) != cloud_word_com_allowed(False))

print("\n" + "=" * 56)
print("云端 Word 隐式规则验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
shutil.rmtree(tmp, ignore_errors=True)
sys.exit(0 if ok_all else 1)
