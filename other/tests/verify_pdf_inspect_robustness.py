#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""verify_pdf_inspect_robustness.py — pdf.inspect 稳健矩阵验收（第二班 D）。

判据（脚本 exit code 即判定；每一条都要求「结构化结果 / 不抛异常 / 不挂死」）：
  1. 中文目录名 + 中文文件名（%TEMP%\\页数测试\\第三页.pdf）⇒ 页数/横向页正确，path 原样回显；
  2. 空格路径（my documents\\a b.pdf）⇒ 正常出页数；
  3. >260 长路径（总长 > 300，逐级嵌套生成）的 C:\\ 写法 ⇒ 结构化；
  4. >260 长路径的 \\\\?\\C:\\ 写法 ⇒ 正常出页数，path 原样回显（不被归一化）；
  5. 现存 UNC 路径（\\\\localhost\\C$\\...）⇒ 正常出页数，限时内返回；
  6. 不存在的 UNC 共享 ⇒ NOT_FOUND 或条目级 TIMEOUT（stat 受每份 timeoutSeconds 预算约束；
     不得卡死、也不得变成整条请求 TIMEOUT）；
  7. 0 字节 PDF ⇒ CORRUPT，pages=null；
  8. 假 PDF（.pdf 扩展名 + 200 字节垃圾）⇒ CORRUPT；
  9. 加密 PDF（AES-256，user_pw）⇒ ENCRYPTED + encrypted=true + pages=null；
 10. 损坏 PDF（合法头部 + 截断中段）⇒ CORRUPT；
 11. 超 2000 页（2001 页）：默认 maxPages ⇒ TOO_MANY_PAGES（pages 仍回真实页数）；
     显式 maxPages=2001 ⇒ 成功且横向页照扫（上限可覆盖、不误伤）；
 12. 混合批（好/坏/目录/相对路径/不存在交错）⇒ 条数、顺序、逐条隔离都不串；
 13. 连跑 50 轮 ⇒ 50 轮全部正确；引擎子进程句柄数与工作集第 1 轮 vs 第 50 轮无明显增长
     （阈值见 THRESHOLDS，实测值会打印）；
 14. 引擎中途被杀 ⇒ 调用方在限时内拿到 ENGINE_DIED（带 stderr/退出码）而不是挂死；
     重启新引擎后调用恢复；收尸后本脚本登记过的引擎进程一个不剩（含按命令行含
     engine_cli 过滤的孤儿检查）；
 15. stat 超预算（D2）：os.path.exists 人为睡 3s + 预算 0.5s ⇒ 条目级 TIMEOUT 且 ~0.5s 返回
     （反证：预算 10s 时同路径正常出页数），证明坏 UNC 不会再拖成整条请求 TIMEOUT。

「失败注入清单」在最后打印：每个对抗样本的 期望错误码 → 实测错误码 对照。

不联网、不碰打印机；所有子进程都在 finally 里收尸；临时目录（含 >260 长路径目录）
结束后清空。文件名 verify_ 前缀，会被 other/tests/run_all.py 自动发现。

用法：python other/tests/verify_pdf_inspect_robustness.py
"""

from __future__ import annotations

import json
import os
import pathlib
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import uuid

ROOT = pathlib.Path(__file__).resolve().parents[2]
PYTHON = sys.executable or "python"
ENGINE_ARGV = [PYTHON, "-m", "local_print_tool.engine_cli"]

# 超预算保护：任何一条请求超过它就算「挂死」（正常最慢的是坏 UNC 的 SMB 超时，实测 ~4s）
RECV_TIMEOUT_S = 45.0
# 坏 UNC 允许的墙钟上限（SMB 超时因机器而异；超过它按「卡住」判红）
BAD_UNC_LIMIT_S = 20.0

# 50 轮增长阈值（实测基线：引擎句柄 102 → 102，私有 45.3MB → 45.3MB，工作集 44.4MB → 44.4MB）
THRESHOLDS = {
    "engine_handles_delta": 20,           # 句柄数增长上限
    "engine_private_delta_mb": 16.0,      # 私有内存增长上限（MiB；工作集会被 OS 裁剪，只作证据）
}

PASSED: list[str] = []
FAILED: list[tuple[str, str]] = []
INJECTIONS: list[tuple[str, str, str, bool]] = []


class CheckFailure(AssertionError):
    """某条判据不成立。"""


class EngineDied(RuntimeError):
    """引擎在应答前退出（stdout 关闭）。"""

    def __init__(self, message, exit_code, stderr):
        super().__init__(message)
        self.exit_code = exit_code
        self.stderr = stderr


def expect(condition, message):
    if not condition:
        raise CheckFailure(message)


def expect_equal(actual, expected, what):
    if actual != expected:
        raise CheckFailure(f"{what}: 期望 {expected!r}，实际 {actual!r}")


def note(message):
    print(f"      NOTE {message}")


# ============================================================
# 引擎子进程驱动：一行一帧 + 后台读线程（Windows 管道不能 select，超时靠队列）
# ============================================================
class Engine:
    def __init__(self, argv=None):
        self.argv = list(argv or ENGINE_ARGV)
        env = dict(os.environ)
        env["PYTHONUTF8"] = "1"
        env["PYTHONIOENCODING"] = "utf-8"
        self.proc = subprocess.Popen(
            self.argv,
            cwd=str(ROOT),
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
        )
        self._frames: queue.Queue = queue.Queue()
        self._stderr: list[bytes] = []
        threading.Thread(target=self._pump_stdout, args=(self.proc.stdout,), daemon=True).start()
        threading.Thread(target=self._pump_stderr, args=(self.proc.stderr,), daemon=True).start()
        self._closed = False

    def _pump_stdout(self, stream):
        try:
            for line in stream:
                self._frames.put(line)
        except Exception:
            pass
        finally:
            self._frames.put(None)

    def _pump_stderr(self, stream):
        try:
            for line in stream:
                self._stderr.append(line)
        except Exception:
            pass

    def stderr_tail(self, limit=800):
        text = b"".join(self._stderr).decode("utf-8", "replace")
        return text[-limit:]

    def send(self, payload):
        data = (json.dumps(payload, ensure_ascii=False) + "\n").encode("utf-8")
        try:
            self.proc.stdin.write(data)
            self.proc.stdin.flush()
        except (BrokenPipeError, OSError, ValueError) as exc:
            # 管道已断（进程死了）：按 ENGINE_DIED 处理，绝不让调用方挂死
            exit_code = self.proc.poll()
            if exit_code is None:
                try:
                    exit_code = self.proc.wait(timeout=2)
                except subprocess.TimeoutExpired:
                    exit_code = None
            raise EngineDied(
                f"写请求时引擎已死（rc={exit_code}；stderr: {self.stderr_tail()!r}）",
                exit_code,
                self.stderr_tail(),
            ) from exc

    def recv(self, timeout=RECV_TIMEOUT_S):
        try:
            line = self._frames.get(timeout=timeout)
        except queue.Empty:
            raise TimeoutError(
                f"{timeout:.1f}s 内没有响应帧（可能挂死；stderr: {self.stderr_tail()!r}）"
            )
        if line is None:
            exit_code = self.proc.poll()
            if exit_code is None:
                # 管道 EOF 与进程退出之间可能有几毫秒窗口：别把「已死」误判成 rc=None
                try:
                    exit_code = self.proc.wait(timeout=2)
                except subprocess.TimeoutExpired:
                    exit_code = None
            raise EngineDied(
                f"引擎在应答前退出（rc={exit_code}；stderr: {self.stderr_tail()!r}）",
                exit_code,
                self.stderr_tail(),
            )
        return json.loads(line.decode("utf-8"))

    def call(self, op, args=None, timeout=RECV_TIMEOUT_S):
        request_id = uuid.uuid4().hex
        self.send({"v": 1, "id": request_id, "op": op, "args": args or {}})
        response = self.recv(timeout=timeout)
        expect_equal(response.get("id"), request_id, "响应 id 必须原样回显")
        expect_equal(response.get("v"), 1, "响应 v")
        return response

    def ping(self, timeout=RECV_TIMEOUT_S):
        response = self.call("ping", timeout=timeout)
        expect(response.get("ok") is True, f"ping 应成功，实际 {response!r}")
        return response["result"]

    def inspect(self, paths, timeout=RECV_TIMEOUT_S, **budget):
        args = {"paths": list(paths)}
        args.update(budget)
        response = self.call("pdf.inspect", args, timeout=timeout)
        if response.get("ok") is not True:
            raise CheckFailure(f"pdf.inspect 整条请求应 ok:true（逐条成败），实际 {response!r}")
        result = response.get("result")
        expect(isinstance(result, dict), f"pdf.inspect result 必须是对象，实际 {result!r}")
        items = result.get("items")
        expect(isinstance(items, list), f"pdf.inspect result.items 必须是数组，实际 {items!r}")
        expect_equal(len(items), len(paths), "items 条数必须等于 paths 条数")
        return items

    def kill(self):
        try:
            self.proc.kill()
        except Exception:
            pass

    def close(self):
        """关 stdin（EOF ⇒ 引擎退出 0）→ 超时 terminate → 最后 kill。绝不留孤儿。"""
        if self._closed:
            return
        self._closed = True
        try:
            if self.proc.stdin and not self.proc.stdin.closed:
                self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            try:
                self.proc.wait(timeout=3)
            except subprocess.TimeoutExpired:
                pass


# ============================================================
# 对抗样本：全部现场用 PyMuPDF 生成（真字节，不手写 PDF）
# ============================================================
def make_pdf(pymupdf, path, pages, landscape=0, encrypt=False):
    """生成 pages 页 PDF；landscape 指定的前 N 页为横向。"""
    directory = os.path.dirname(path)
    if directory:
        os.makedirs(directory, exist_ok=True)
    doc = pymupdf.open()
    for index in range(pages):
        if index < landscape:
            doc.new_page(width=842, height=595)
        else:
            doc.new_page(width=595, height=842)
    if encrypt:
        doc.save(path, encryption=pymupdf.PDF_ENCRYPT_AES_256, owner_pw="owner", user_pw="user")
    else:
        doc.save(path)
    doc.close()
    return path


def win_long_path(path):
    """给普通路径加 \\\\?\\ 前缀；UNC（\\\\server\\share）加 \\\\?\\UNC\\ 前缀。"""
    absolute = os.path.abspath(path)
    if absolute.startswith("\\\\?\\"):
        return absolute
    if absolute.startswith("\\\\"):
        return "\\\\?\\UNC\\" + absolute[2:]
    return "\\\\?\\" + absolute


def build_long_path(root):
    """逐级嵌套到总长 > 300，返回 (目录, 是否用 \\\\?\\ 前缀创建)。"""
    deep = os.path.join(root, "长路径_depth")
    index = 0
    while len(deep) < 310:
        deep = os.path.join(deep, "d%02d_%s" % (index, "x" * 12))
        index += 1
    prefixed = False
    try:
        os.makedirs(deep)
    except OSError:
        os.makedirs(win_long_path(deep))
        prefixed = True
    return deep, prefixed


def build_unc_dir(root):
    """把临时目录映射成 \\\\localhost\\盘符$\\... 或 \\\\localhost\\Users\\...；不可达返回 None。"""
    drive, tail = os.path.splitdrive(os.path.abspath(root))
    candidates = []
    if drive:
        candidates.append("\\\\localhost\\%s$%s" % (drive.rstrip(":"), tail))
    if tail.lower().startswith("\\users\\"):
        candidates.append("\\\\localhost\\Users" + tail)
    for candidate in candidates:
        try:
            if os.path.isdir(candidate):
                return candidate
        except OSError:
            continue
    return None


class Samples:
    """一次生成、所有判据共用；路径全部绝对路径。"""

    def __init__(self, pymupdf, root):
        self.root = root
        self.chinese_dir = os.path.join(root, "页数测试")
        self.chinese = make_pdf(pymupdf, os.path.join(self.chinese_dir, "第三页.pdf"), 3, landscape=1)
        self.spaces = make_pdf(pymupdf, os.path.join(root, "my documents", "a b.pdf"), 1)
        self.encrypted = make_pdf(pymupdf, os.path.join(root, "enc.pdf"), 1, encrypt=True)
        self.zero = os.path.join(root, "zero.pdf")
        open(self.zero, "wb").close()
        self.fake = os.path.join(root, "fake.pdf")
        with open(self.fake, "wb") as handle:
            handle.write(b"not a pdf " * 20)  # 200 字节垃圾

        full = make_pdf(pymupdf, os.path.join(root, "full.pdf"), 5)
        with open(full, "rb") as handle:
            data = handle.read()
        self.corrupt = os.path.join(root, "corrupt.pdf")
        with open(self.corrupt, "wb") as handle:
            handle.write(data[: len(data) // 3])  # 合法头 + 截断中段

        self.big = make_pdf(pymupdf, os.path.join(root, "big2001.pdf"), 2001)

        # >260 长路径：优先用普通写法落盘（本机 LongPathsEnabled=1）；失败退回 \\?\ 写法
        self.long_dir, self.long_prefixed_create = build_long_path(root)
        self.long_plain = os.path.join(self.long_dir, "l 长.pdf")
        self.long_prefixed = win_long_path(self.long_plain)
        self.long_plain_materialized = True
        if self.long_prefixed_create:
            make_pdf(pymupdf, self.long_prefixed, 2, landscape=1)
            self.long_plain_materialized = False
        else:
            try:
                make_pdf(pymupdf, self.long_plain, 2, landscape=1)
            except OSError:
                make_pdf(pymupdf, self.long_prefixed, 2, landscape=1)
                self.long_plain_materialized = False

        # UNC：现存共享（管理员/个人共享）+ 不存在的共享
        self.unc_dir = build_unc_dir(root)
        self.unc_pdf = None
        if self.unc_dir is not None:
            self.unc_pdf = os.path.join(self.unc_dir, "unc sample.pdf")
            try:
                make_pdf(pymupdf, self.unc_pdf, 4)
            except OSError as exc:
                note(f"无法在 UNC 共享里落盘（{exc}）—— 只测不存在的 UNC")
                self.unc_dir = None
                self.unc_pdf = None
        self.bad_unc = "\\\\localhost\\hn-pdf-robust-no-such-share-%s\\x.pdf" % uuid.uuid4().hex[:8]
        self.bad_unc_prefixed = "\\\\?\\UNC\\localhost\\%s$\\hn-pdf-robust-nope-%s.pdf" % (
            os.path.splitdrive(os.path.abspath(root))[0].rstrip(":"),
            uuid.uuid4().hex[:8],
        )
        self.missing = os.path.join(root, "missing.pdf")


# ============================================================
# 断言小工具
# ============================================================
ALLOWED_ITEM_CODES = {
    "NOT_PDF", "DIRECTORY", "NOT_FOUND", "BAD_PATH", "TOO_LARGE",
    "TOO_MANY_PAGES", "ENCRYPTED", "TIMEOUT", "CORRUPT", "ERROR",
}


def structural(item, expected_path, where):
    """每条 item 的形状：path 回显、pages 是 int|null、landscapePages 升序、error 形状合法。"""
    expect(isinstance(item, dict), f"{where}: item 必须是对象，实际 {item!r}")
    expect_equal(item.get("path"), expected_path, f"{where}: path 必须原样回显")
    pages = item.get("pages")
    expect(pages is None or (isinstance(pages, int) and pages >= 0), f"{where}: pages 必须是 int|null，实际 {pages!r}")
    landscape = item.get("landscapePages")
    expect(isinstance(landscape, list), f"{where}: landscapePages 必须是数组，实际 {landscape!r}")
    expect(all(isinstance(page, int) for page in landscape), f"{where}: landscapePages 元素必须是 int")
    expect_equal(landscape, sorted(landscape), f"{where}: landscapePages 必须升序")
    expect(isinstance(item.get("encrypted"), bool), f"{where}: encrypted 必须是 bool，实际 {item.get('encrypted')!r}")
    elapsed = item.get("elapsedMs")
    expect(isinstance(elapsed, int) and elapsed >= 0, f"{where}: elapsedMs 必须是非负整数，实际 {elapsed!r}")
    error = item.get("error")
    if error is not None:
        expect(isinstance(error, dict), f"{where}: error 必须是对象或 null，实际 {error!r}")
        expect(error.get("code") in ALLOWED_ITEM_CODES, f"{where}: 未知 item 级错误码 {error.get('code')!r}")
        expect(
            isinstance(error.get("message"), str) and error["message"].strip(),
            f"{where}: error.message 必须是非空字符串，实际 {error.get('message')!r}",
        )
    return item


def failure_code(item):
    error = item.get("error")
    return None if error is None else error.get("code")


def expect_ok(item):
    expect(
        item.get("error") is None,
        f"应成功，实际 error={item.get('error')!r}",
    )
    expect(isinstance(item.get("pages"), int), f"成功项必须给 pages，实际 {item.get('pages')!r}")


def expect_failure(item, expected_code):
    expect_equal(failure_code(item), expected_code, "item 级错误码")
    expect(item.get("pages") is None, f"错误项 pages 应为 null，实际 {item.get('pages')!r}")


def record_injection(name, expected, actual):
    INJECTIONS.append((name, expected, actual, expected == actual))


def record_injection_any(name, allowed, actual):
    """期望值是一组合法码时用这个（例如坏 UNC 的 NOT_FOUND / TIMEOUT）。"""
    INJECTIONS.append((name, "|".join(sorted(allowed)), actual, actual in allowed))


# ============================================================
# 进程指标 / 孤儿检查（psutil 优先；没有 psutil 用 Win32 API 兜底）
# ============================================================
def proc_metrics(pid):
    """返回 (句柄数, 工作集字节, 私有内存字节|None)。"""
    try:
        import psutil
        with psutil.Process(pid).oneshot():
            process = psutil.Process(pid)
            memory = process.memory_info()
            return (
                int(process.num_handles()),
                int(memory.rss),
                int(getattr(memory, "private", None)) if getattr(memory, "private", None) is not None else None,
            )
    except ImportError:
        pass

    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    psapi = ctypes.WinDLL("psapi", use_last_error=True)
    process_query_limited = 0x1000
    process_vm_read = 0x0010
    handle = kernel32.OpenProcess(process_query_limited | process_vm_read, False, int(pid))
    expect(handle, f"OpenProcess({pid}) 失败（error={ctypes.get_last_error()}）")
    try:
        handle_count = wintypes.DWORD(0)
        expect(kernel32.GetProcessHandleCount(handle, ctypes.byref(handle_count)),
               f"GetProcessHandleCount({pid}) 失败")

        class PROCESS_MEMORY_COUNTERS(ctypes.Structure):
            _fields_ = [
                ("cb", wintypes.DWORD),
                ("PageFaultCount", wintypes.DWORD),
                ("PeakWorkingSetSize", ctypes.c_size_t),
                ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
                ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t),
                ("PeakPagefileUsage", ctypes.c_size_t),
            ]

        counters = PROCESS_MEMORY_COUNTERS()
        counters.cb = ctypes.sizeof(counters)
        expect(psapi.GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb),
               f"GetProcessMemoryInfo({pid}) 失败")
        return int(handle_count.value), int(counters.WorkingSetSize), None
    finally:
        kernel32.CloseHandle(handle)


def engine_cli_pids():
    """进程表里命令行含 engine_cli 的 python 进程（含 launcher 桩与真解释器）。"""
    try:
        import psutil
    except ImportError:
        psutil = None
    pids = set()
    if psutil is not None:
        for proc in psutil.process_iter(["pid", "name", "cmdline"]):
            try:
                name = str(proc.info.get("name") or "").lower()
                cmdline = proc.info.get("cmdline") or []
            except Exception:
                continue
            if "python" not in name:
                continue
            if any("engine_cli" in str(part) for part in cmdline):
                pids.add(int(proc.info["pid"]))
        return pids

    # 无 psutil：退回 PowerShell（只读查询，不联网；必须按 python.exe 过滤，
    # 否则 powershell 自己的命令行里也含 engine_cli 字样）
    command = (
        "Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | "
        "Where-Object { $_.CommandLine -like '*engine_cli*' } | "
        "Select-Object -ExpandProperty ProcessId"
    )
    try:
        completed = subprocess.run(
            ["powershell", "-NoProfile", "-NonInteractive", "-Command", command],
            capture_output=True, text=True, timeout=30,
        )
        for line in completed.stdout.splitlines():
            line = line.strip()
            if line.isdigit():
                pids.add(int(line))
    except Exception:
        pass
    return pids


def pid_alive(pid):
    try:
        import psutil
        return psutil.pid_exists(int(pid)) and psutil.Process(int(pid)).status() != psutil.STATUS_ZOMBIE
    except ImportError:
        pass
    except Exception:
        return False
    # fallback：tasklist
    try:
        completed = subprocess.run(
            ["tasklist", "/FI", f"PID eq {int(pid)}", "/NH"],
            capture_output=True, text=True, timeout=15,
        )
        return str(int(pid)) in completed.stdout
    except Exception:
        return False


def wait_pid_gone(pid, timeout=5.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if not pid_alive(pid):
            return True
        time.sleep(0.05)
    return not pid_alive(pid)


# ============================================================
# 判据实现（ctx: dict，含 samples / tracked engines）
# ============================================================
# 中途杀引擎要「有请求真的在飞」：不赌 SMB 超时（会被系统负缓存成 0ms），
# 用同协议的中转进程把 pdf.inspect 的某条特殊路径挂住，杀它才是确定性的。
STALL_PROXY_SOURCE = '''#!/usr/bin/env python3
"""pdf.inspect 稳健矩阵用的停顿中转：协议与真引擎一致，仅「paths 含 STALL」永不回帧。"""
import json
import sys
import time

sys.path.insert(0, sys.argv[1])          # local_print_tool/
import engine_cli                        # noqa: E402

for raw in sys.stdin.buffer:
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        text = ""
    request = None
    try:
        request = json.loads(text)
    except Exception:
        pass
    stalled = (
        isinstance(request, dict)
        and request.get("op") == "pdf.inspect"
        and isinstance((request.get("args") or {}).get("paths"), list)
        and "STALL" in (request.get("args") or {}).get("paths")
    )
    if stalled:
        time.sleep(3600)                 # 等调用方杀
        continue
    response = engine_cli.handle_line(text)
    if response is None:
        continue
    sys.stdout.buffer.write(
        (json.dumps(response, ensure_ascii=False, separators=(",", ":")) + "\\n").encode("utf-8")
    )
    sys.stdout.buffer.flush()
'''


def start_engine(ctx):
    """起一个引擎登记进 ctx（收尾/孤儿检查都按这张表来），返回 (engine, ping)。"""
    engine = Engine()
    ctx["engines"].append(engine)
    ctx["tracked_pids"].add(engine.proc.pid)
    ping = engine.ping()
    ctx["tracked_pids"].add(ping["pid"])
    return engine, ping


def check_chinese_path(ctx):
    samples = ctx["samples"]
    engine = ctx["engine"]
    item = structural(engine.inspect([samples.chinese])[0], samples.chinese, "中文路径")
    expect_ok(item)
    expect_equal(item["pages"], 3, "中文路径 pages")
    expect_equal(item["landscapePages"], [1], "中文路径 landscapePages")
    expect_equal(item["encrypted"], False, "中文路径 encrypted")


def check_space_path(ctx):
    samples = ctx["samples"]
    item = structural(ctx["engine"].inspect([samples.spaces])[0], samples.spaces, "空格路径")
    expect_ok(item)
    expect_equal(item["pages"], 1, "空格路径 pages")


def check_long_path_plain(ctx):
    samples = ctx["samples"]
    item = structural(ctx["engine"].inspect([samples.long_plain])[0], samples.long_plain, ">260 长路径 C:\\ 写法")
    expect(len(samples.long_plain) > 260, f"样本本身必须 > 260 字符，实际 {len(samples.long_plain)}")
    if item.get("error") is None:
        expect_equal(item["pages"], 2, ">260 长路径 pages")
        expect_equal(item["landscapePages"], [1], ">260 长路径 landscapePages")
    else:
        # 普通写法在「未开启长路径支持」的机器上由 OS 判不存在，引擎给结构化 NOT_FOUND 也合规；
        # 但样本必须真的存在（用 \\?\ 写法验证过），否则是样本构造失败
        expect_equal(failure_code(item), "NOT_FOUND", ">260 长路径（无前缀）的失败码")
        note("本机普通 >260 路径不可达（LongPathsEnabled 未开），已由 \\\\?\\ 写法覆盖真实文件")


def check_long_path_prefixed(ctx):
    samples = ctx["samples"]
    item = structural(
        ctx["engine"].inspect([samples.long_prefixed])[0],
        samples.long_prefixed,
        ">260 长路径 \\\\?\\ 写法",
    )
    expect_ok(item)
    expect_equal(item["pages"], 2, ">260 \\\\?\\ pages")
    expect_equal(item["landscapePages"], [1], ">260 \\\\?\\ landscapePages")
    expect(item["path"].startswith("\\\\?\\"), "path 必须原样回显 \\\\?\\ 前缀（不许被归一化）")


def check_unc_existing(ctx):
    samples = ctx["samples"]
    if samples.unc_pdf is None:
        note("本机没有可写 UNC 共享（非管理员？）—— 跳过现存 UNC 成功断言，改为只测不存在的 UNC")
        item = structural(
            ctx["engine"].inspect([samples.bad_unc])[0], samples.bad_unc, "不存在 UNC（退化路径）"
        )
        expect_equal(failure_code(item), "NOT_FOUND", "不存在 UNC 错误码")
        return
    started = time.monotonic()
    item = structural(ctx["engine"].inspect([samples.unc_pdf])[0], samples.unc_pdf, "现存 UNC")
    elapsed = time.monotonic() - started
    expect_ok(item)
    expect_equal(item["pages"], 4, "现存 UNC pages")
    expect(elapsed < BAD_UNC_LIMIT_S, f"现存 UNC 耗时 {elapsed:.1f}s 超过 {BAD_UNC_LIMIT_S:.0f}s")


def check_unc_missing(ctx):
    """不存在的 UNC：stat 必须在每份 timeoutSeconds 预算内收敛成条目级错误。

    注（2026-12-12 D2 起）：stat 走 `_stat_with_budget`，坏共享的 SMB 超时（实测首次 4.11s）
    不再拖住主线程 —— 默认 2s 预算下这一条现在报 **TIMEOUT**；命中系统负缓存后（0 ms）
    仍会报 NOT_FOUND。判据因此接受两种码，但**必须限时返回、不得挂死**。
    """
    samples = ctx["samples"]
    started = time.monotonic()
    paths = [samples.bad_unc, samples.bad_unc_prefixed]
    items = ctx["engine"].inspect(paths, timeout=BAD_UNC_LIMIT_S + 15)
    elapsed = time.monotonic() - started
    for item, path in zip(items, paths):
        structural(item, path, f"不存在的 UNC {path}")

    allowed = {"NOT_FOUND", "TIMEOUT"}
    code_first = failure_code(items[0])
    code_second = failure_code(items[1])
    record_injection_any("不存在的 UNC 共享", allowed, code_first)
    record_injection_any("不存在的 UNC（\\\\?\\UNC 写法）", allowed, code_second)
    expect(code_first in allowed, f"不存在 UNC 错误码应为 {sorted(allowed)}，实际 {code_first!r}")
    expect(code_second in allowed, f"不存在 UNC（\\\\?\\\\UNC）错误码应为 {sorted(allowed)}，实际 {code_second!r}")
    expect(items[0].get("pages") is None, "不存在 UNC pages 必须为 null")
    expect(
        elapsed < 8.0,
        f"不存在 UNC 必须限时返回（每份 2s 预算，两份 ≤4s）：实测 {elapsed:.1f}s",
    )
    print(f"      INFO 不存在 UNC 实测 {elapsed:.2f}s → {code_first} / {code_second}（逐条错误，非整条请求 TIMEOUT）")


def check_zero_byte(ctx):
    samples = ctx["samples"]
    item = structural(ctx["engine"].inspect([samples.zero])[0], samples.zero, "0 字节 PDF")
    record_injection("0 字节 PDF", "CORRUPT", failure_code(item))
    expect_failure(item, "CORRUPT")
    expect_equal(item["encrypted"], False, "0 字节 PDF encrypted")


def check_fake_pdf(ctx):
    samples = ctx["samples"]
    item = structural(ctx["engine"].inspect([samples.fake])[0], samples.fake, "假 PDF")
    record_injection("假 PDF（200 字节垃圾）", "CORRUPT", failure_code(item))
    expect_failure(item, "CORRUPT")


def check_encrypted(ctx):
    samples = ctx["samples"]
    item = structural(ctx["engine"].inspect([samples.encrypted])[0], samples.encrypted, "加密 PDF")
    record_injection("加密 PDF", "ENCRYPTED", failure_code(item))
    expect_failure(item, "ENCRYPTED")
    expect_equal(item["encrypted"], True, "加密 PDF encrypted")


def check_corrupt(ctx):
    samples = ctx["samples"]
    item = structural(ctx["engine"].inspect([samples.corrupt])[0], samples.corrupt, "损坏 PDF")
    record_injection("损坏 PDF（截断中段）", "CORRUPT", failure_code(item))
    expect_failure(item, "CORRUPT")


def check_too_many_pages(ctx):
    samples = ctx["samples"]
    engine = ctx["engine"]
    started = time.monotonic()
    item = structural(engine.inspect([samples.big], timeout=30)[0], samples.big, "2001 页（默认上限）")
    elapsed = time.monotonic() - started
    record_injection("2001 页（默认 maxPages=2000）", "TOO_MANY_PAGES", failure_code(item))
    expect_equal(failure_code(item), "TOO_MANY_PAGES", "超页数上限错误码")
    expect_equal(item["pages"], 2001, "超页数上限时 pages 仍应回真实页数")
    expect_equal(item["landscapePages"], [], "超页数上限时不应扫描横向页")
    expect(elapsed < 10, f"2001 页判定耗时 {elapsed:.1f}s 过长")

    # 上限可覆盖：maxPages=2001 ⇒ 2001 页应被接受并逐页扫描
    started = time.monotonic()
    item = structural(
        engine.inspect([samples.big], maxPages=2001, timeout=30)[0], samples.big, "2001 页（maxPages=2001）"
    )
    elapsed = time.monotonic() - started
    expect_ok(item)
    expect_equal(item["pages"], 2001, "maxPages=2001 pages")
    expect_equal(item["landscapePages"], [], "maxPages=2001 landscapePages")
    expect(elapsed < 15, f"2001 页全扫耗时 {elapsed:.1f}s 过长")


def check_mixed_batch(ctx):
    samples = ctx["samples"]
    good = samples.chinese
    missing = samples.missing
    relative = "相对路径 不存在.pdf"   # 故意相对：引擎必须逐条 BAD_PATH，不整条失败
    paths = [
        good,
        samples.zero,
        samples.spaces,
        samples.fake,
        missing,
        samples.chinese_dir,
        samples.encrypted,
        relative,
    ]
    items = ctx["engine"].inspect(paths, timeout=30)
    for item, path in zip(items, paths):
        structural(item, path, f"混合批 {os.path.basename(path) or path}")

    expect_ok(items[0]); expect_equal(items[0]["pages"], 3, "混合批[0] pages")
    record_injection("混合批：0 字节", "CORRUPT", failure_code(items[1]))
    expect_failure(items[1], "CORRUPT")
    expect_ok(items[2]); expect_equal(items[2]["pages"], 1, "混合批[2] pages")
    record_injection("混合批：假 PDF", "CORRUPT", failure_code(items[3]))
    expect_failure(items[3], "CORRUPT")
    record_injection("混合批：不存在", "NOT_FOUND", failure_code(items[4]))
    expect_failure(items[4], "NOT_FOUND")
    record_injection("混合批：目录", "DIRECTORY", failure_code(items[5]))
    expect_failure(items[5], "DIRECTORY")
    record_injection("混合批：加密", "ENCRYPTED", failure_code(items[6]))
    expect_failure(items[6], "ENCRYPTED")
    record_injection("混合批：相对路径", "BAD_PATH", failure_code(items[7]))
    expect_failure(items[7], "BAD_PATH")


def check_fifty_runs(ctx):
    samples = ctx["samples"]
    engine, ping = start_engine(ctx)
    ping_pid = ping["pid"]
    try:
        pdf = samples.chinese
        rounds_ok = 0
        engine_first = None
        engine_last = None
        started = time.monotonic()
        for round_index in range(1, 51):
            item = structural(engine.inspect([pdf, pdf, pdf, samples.spaces])[0], pdf, "50 轮")
            expect_ok(item)
            expect_equal(item["pages"], 3, "50 轮 pages")
            rounds_ok += 1
            if round_index == 1:
                # 第 1 轮必须在请求之后测：PyMuPDF 在 pdf.inspect 里惰性 import，
                # 把它算进增长会把一次性加载（~34 MB）误报成泄漏。
                engine_first = proc_metrics(ping_pid)
            elif round_index == 50:
                engine_last = proc_metrics(ping_pid)
        elapsed = time.monotonic() - started
        expect_equal(rounds_ok, 50, "50 轮成功次数")

        handles_1, ws_1, private_1 = engine_first
        handles_50, ws_50, private_50 = engine_last
        handles_delta = handles_50 - handles_1
        private_delta_mb = (
            (private_50 - private_1) / (1024 * 1024) if private_1 is not None else None
        )
        ws_delta_mb = (ws_50 - ws_1) / (1024 * 1024)
        print(
            "      INFO 引擎子进程（pid=%d）第 1 轮: 句柄 %d / 私有 %s / 工作集 %.1f MB；"
            "第 50 轮: 句柄 %d / 私有 %s / 工作集 %.1f MB；Δ句柄 %+d / Δ私有 %s / Δ工作集 %+.1f MB；"
            "50 轮总耗时 %.2fs"
            % (
                ping_pid, handles_1,
                "n/a" if private_1 is None else "%.1f MB" % (private_1 / 1048576),
                ws_1 / 1048576,
                handles_50,
                "n/a" if private_50 is None else "%.1f MB" % (private_50 / 1048576),
                ws_50 / 1048576,
                handles_delta,
                "n/a" if private_delta_mb is None else "%+.1f MB" % private_delta_mb,
                ws_delta_mb,
                elapsed,
            )
        )
        expect(
            handles_delta <= THRESHOLDS["engine_handles_delta"],
            f"引擎句柄增长 {handles_delta} 超过阈值 {THRESHOLDS['engine_handles_delta']}"
            f"（{handles_1} → {handles_50}）",
        )
        # 有私有内存口径就按它判（工作集会被 OS 裁剪，只作证据）；没有则退回工作集
        delta_mb = private_delta_mb if private_delta_mb is not None else ws_delta_mb
        what = "私有内存" if private_delta_mb is not None else "工作集"
        expect(
            delta_mb <= THRESHOLDS["engine_private_delta_mb"],
            f"引擎{what}增长 {delta_mb:+.1f} MB 超过阈值 {THRESHOLDS['engine_private_delta_mb']} MB",
        )
        assert engine.proc.poll() is None, "50 轮后引擎进程应仍存活"
    finally:
        engine.close()


def check_killed_engine_then_restart(ctx):
    """杀引擎 → 限时内 ENGINE_DIED（带退出码/stderr）→ 重启恢复 → 无孤儿。

    分三段：
      ① 中途杀：请求在飞时杀 python 进程（STALL 中转保证请求真的在飞）；
      ② 空闲杀：进程已死后再调用 ⇒ 立刻结构化 ENGINE_DIED，不挂死；
      ③ 重启：新引擎照常工作，且被杀 pid 已从进程表消失。
    """
    samples = ctx["samples"]
    proxy_path = os.path.join(samples.root, "engine_cli_stall_proxy.py")
    with open(proxy_path, "w", encoding="utf-8") as handle:
        handle.write(STALL_PROXY_SOURCE)

    # ---- ① 中途杀 ----
    victim = Engine([PYTHON, proxy_path, str(ROOT / "local_print_tool")])
    ctx["engines"].append(victim)
    ctx["tracked_pids"].add(victim.proc.pid)
    victim_pid = victim.ping()["pid"]
    ctx["tracked_pids"].add(victim_pid)

    inflight = {}
    inflight_done = threading.Event()

    def _inflight():
        try:
            victim.inspect(["STALL"], timeout=30)
            inflight["result"] = "answered"
        except EngineDied as exc:
            inflight["died"] = exc
        except Exception as exc:  # 脚本自身的看门狗超时也要如实记录
            inflight["other"] = exc
        finally:
            inflight_done.set()

    threading.Thread(target=_inflight, daemon=True).start()
    time.sleep(0.3)  # 让请求真的进入引擎（STALL 路径会一直阻塞）
    started = time.monotonic()
    victim.kill()  # 中途杀（不是先关 stdin）
    inflight_done.wait(timeout=10)
    elapsed = time.monotonic() - started
    expect(inflight_done.is_set(), "引擎被杀后调用方挂死（10s 内没有任何结果）")
    expect("died" in inflight, f"应得 ENGINE_DIED，实际 {inflight!r}")
    died = inflight["died"]
    expect(elapsed < 8, f"引擎被杀后 {elapsed:.1f}s 才收尾，超过 8s")
    expect(isinstance(died.exit_code, int), f"ENGINE_DIED 必须带退出码，实际 {died.exit_code!r}")
    expect(isinstance(died.stderr, str), "ENGINE_DIED 必须带 stderr 字段")
    print(
        f"      INFO 中途杀：{elapsed * 1000:.0f}ms 内收尾 ENGINE_DIED rc={died.exit_code} "
        f"stderr={'<empty>' if not died.stderr.strip() else died.stderr!r}"
    )
    victim.close()

    # ---- ② 空闲杀：进程已死再调用，也必须限时内结构化报错（不许挂死） ----
    idle = Engine()
    ctx["engines"].append(idle)
    ctx["tracked_pids"].add(idle.proc.pid)
    idle_pid = idle.ping()["pid"]
    ctx["tracked_pids"].add(idle_pid)
    idle.kill()
    expect(wait_pid_gone(idle_pid, 5), f"被杀引擎 {idle_pid} 应在 5s 内从进程表消失")
    started = time.monotonic()
    try:
        idle.inspect([samples.chinese], timeout=10)
    except EngineDied as exc:
        elapsed = time.monotonic() - started
        expect(isinstance(exc.exit_code, int), f"ENGINE_DIED 必须带退出码，实际 {exc.exit_code!r}")
        expect(elapsed < 3, f"对已死引擎的调用 {elapsed:.1f}s 才返回，超过 3s")
        print(f"      INFO 空闲杀：{elapsed * 1000:.0f}ms 内返回 ENGINE_DIED rc={exc.exit_code}")
    else:
        raise CheckFailure("引擎已死，调用应报 ENGINE_DIED，实际成功")
    idle.close()

    # ---- ③ 重启新引擎 ⇒ 调用恢复 ----
    restarted, restarted_ping = start_engine(ctx)
    try:
        restarted_pid = restarted_ping["pid"]
        expect(restarted_pid != victim_pid, "重启后应是一个新引擎进程")
        item = structural(restarted.inspect([samples.chinese])[0], samples.chinese, "重启后")
        expect_ok(item)
        expect_equal(item["pages"], 3, "重启后 pages")
        expect(wait_pid_gone(victim_pid, 5), f"被杀引擎 {victim_pid} 应已从进程表消失")
    finally:
        restarted.close()
        expect(wait_pid_gone(restarted.proc.pid, 5), "关闭并收尸后引擎进程仍存活")


# ============================================================
# 收尾：孤儿进程 + 临时目录清理
# ============================================================
def check_stat_budget(ctx):
    """stat 本身必须在 timeoutSeconds 预算内（坏 UNC 的 os.path.exists 实测可阻塞 4~25s）。

    直接在本进程 import engine_cli 并把 os.path.exists 换成「睡 3 秒」，预算 0.5s：
    调用必须 ~0.5s 返回逐条 TIMEOUT，而不是等满 3 秒（更不能把整条请求拖成客户端 TIMEOUT）。
    反证：同一路径给 10s 预算时必须正常出页数 —— 防止「一律 TIMEOUT」也算通过。
    """
    import importlib

    import pymupdf

    if str(ROOT) not in sys.path:
        sys.path.insert(0, str(ROOT))
    cli = importlib.import_module("local_print_tool.engine_cli")

    target = ctx["samples"].spaces
    real_exists = cli.os.path.exists

    def slow_exists(path):
        time.sleep(3.0)
        return real_exists(path)

    cli.os.path.exists = slow_exists
    try:
        began = time.monotonic()
        item = cli._inspect_one_pdf(target, 200 * 1024 * 1024, 2000, 0.5, pymupdf)
        elapsed = time.monotonic() - began
    finally:
        cli.os.path.exists = real_exists

    expect(item["error"] is not None, "stat 超预算时应返回结构化错误，实际成功")
    expect_equal(item["error"]["code"], "TIMEOUT", "stat 超预算的错误码")
    expect(
        elapsed < 1.5,
        f"stat 超预算应在 ~0.5s 内返回，实测 {elapsed:.2f}s（预算没起作用？）",
    )
    record_injection("stat 阻塞 3s + 预算 0.5s", "TIMEOUT", item["error"]["code"])
    item_ok = cli._inspect_one_pdf(target, 200 * 1024 * 1024, 2000, 10.0, pymupdf)
    expect(item_ok["error"] is None, f"预算充足时不应报错：{item_ok['error']}")
    expect_equal(item_ok["pages"], 1, "预算充足时的页数")


def check_orphans(ctx):
    """本脚本登记过的引擎进程，收尸后一个不剩；按命令行含 engine_cli 过滤报告全局计数。"""
    # 先把所有还开着的引擎（含贯穿前面判据的主引擎）关掉收尸，再查进程表
    for engine in ctx["engines"]:
        try:
            engine.close()
        except Exception:
            pass
    alive = []
    for engine in ctx["engines"]:
        try:
            if engine.proc.poll() is None:
                alive.append(engine.proc.pid)
        except Exception:
            pass
    expect(not alive, f"收尸后仍存活的引擎子进程: {alive}")

    current = engine_cli_pids()
    baseline = ctx["baseline_engine_pids"]
    leaked = sorted(pid for pid in current - baseline if pid in ctx["tracked_pids"])
    expect(not leaked, f"按命令行含 engine_cli 过滤，本脚本的引擎进程仍残留: {leaked}")
    plot = sorted(pid for pid in current - baseline if pid not in ctx["tracked_pids"])
    print(
        "      INFO 孤儿检查：基线 engine_cli 进程 %d 个；收尾后 %d 个；"
        "本脚本登记 pid %s 全部不在表中；非本脚本新增 %d 个%s"
        % (
            len(baseline),
            len(current),
            sorted(ctx["tracked_pids"]) or "[]",
            len(plot),
            "（可能是并行 agent 的引擎）" if plot else "",
        )
    )


def cleanup_temp(samples):
    r"""清空临时目录；>260 的长路径目录用 \\?\ 前缀删。"""
    if samples is None:
        return
    try:
        shutil.rmtree(win_long_path(samples.long_dir), ignore_errors=True)
    except Exception:
        pass
    try:
        shutil.rmtree(samples.root, ignore_errors=True)
    except Exception:
        pass
    try:
        if os.path.isdir(samples.root):
            # 再试一次 \\?\ 前缀（长路径残留时普通写法可能失败）
            shutil.rmtree(win_long_path(samples.root), ignore_errors=True)
    except Exception:
        pass
    if os.path.isdir(samples.root):
        note(f"临时目录未能完全清空（留给系统清理）：{samples.root}")


# ============================================================
# main
# ============================================================
CHECKS = [
    ("中文目录+文件名", check_chinese_path),
    ("空格路径", check_space_path),
    (">260 长路径（C:\\ 写法）", check_long_path_plain),
    (">260 长路径（\\\\?\\ 写法）", check_long_path_prefixed),
    ("UNC 现存共享", check_unc_existing),
    ("UNC 不存在的共享", check_unc_missing),
    ("0 字节 PDF", check_zero_byte),
    ("假 PDF（200 字节垃圾）", check_fake_pdf),
    ("加密 PDF", check_encrypted),
    ("损坏 PDF（截断）", check_corrupt),
    ("超 2000 页 + maxPages 覆盖", check_too_many_pages),
    ("混合批逐条隔离", check_mixed_batch),
    ("连跑 50 轮（句柄/工作集不增长）", check_fifty_runs),
    ("引擎中途被杀 → ENGINE_DIED → 重启成功", check_killed_engine_then_restart),
    ("stat 超预算（坏 UNC 形态）", check_stat_budget),
    ("孤儿进程清理", check_orphans),
]


def main(argv=None):
    started = time.monotonic()
    if not (ROOT / "local_print_tool" / "engine_cli.py").exists():
        print(f"FAIL 引擎不存在：{ROOT / 'local_print_tool' / 'engine_cli.py'}")
        return 1
    try:
        import pymupdf
    except Exception as exc:
        print(f"FAIL 无法 import pymupdf（生成样本必需）：{type(exc).__name__}: {exc}")
        return 1

    print(f"repo   = {ROOT}")
    print(f"python = {PYTHON}")
    print(f"engine = {' '.join(ENGINE_ARGV)} (cwd={ROOT})")
    print(f"pymupdf= {getattr(pymupdf, 'version', ('?',))}")
    baseline_engine_pids = engine_cli_pids()
    print(f"基线 engine_cli 进程数 = {len(baseline_engine_pids)} {sorted(baseline_engine_pids)}")
    print("")

    temp_root = tempfile.mkdtemp(prefix="hn-pdf-robust-")
    ctx = {
        "engine": None,
        "engines": [],
        "tracked_pids": set(),
        "baseline_engine_pids": baseline_engine_pids,
        "samples": None,
    }
    samples = None
    try:
        samples = Samples(pymupdf, temp_root)
        ctx["samples"] = samples
        print(f"样本目录 = {samples.root}")
        print(
            f"  长路径样本 len={len(samples.long_plain)}（>260：{len(samples.long_plain) > 260}，"
            f"普通写法可落盘：{samples.long_plain_materialized}）"
        )
        print(f"  UNC dir = {samples.unc_dir!r}")
        print("")

        engine, ping = start_engine(ctx)
        ctx["engine"] = engine
        print(f"引擎 pid = {ping['pid']}（launcher {engine.proc.pid}），apiVersion={ping.get('apiVersion')}")
        print("")

        for name, fn in CHECKS:
            check_started = time.monotonic()
            try:
                fn(ctx)
            except CheckFailure as exc:
                FAILED.append((name, str(exc)))
                print(f"FAIL {name}\n      {exc}")
            except Exception as exc:
                FAILED.append((name, f"{type(exc).__name__}: {exc}"))
                print(f"FAIL {name}\n      {type(exc).__name__}: {exc}")
            else:
                PASSED.append(name)
                print(f"PASS {name}  ({time.monotonic() - check_started:.2f}s)")
            for extra in ctx["engines"]:
                try:
                    if extra.proc.poll() is None and extra is not ctx["engine"]:
                        extra.kill()
                except Exception:
                    pass
    finally:
        for extra in ctx["engines"]:
            try:
                extra.close()
            except Exception:
                pass
        cleanup_temp(samples)

    elapsed = time.monotonic() - started
    print("")
    print(f"失败注入清单（对抗样本 → 期望 → 实测）：")
    if INJECTIONS:
        for name, expected, actual, ok in INJECTIONS:
            print(f"  [{'OK' if ok else 'MISMATCH'}] {name}: 期望 {expected} → 实测 {actual}")
    else:
        print("  （本轮没有走到注入点）")
    print("")
    print(f"汇总: PASS {len(PASSED)} / FAIL {len(FAILED)} / 共 {len(CHECKS)}，耗时 {elapsed:.1f}s")
    if FAILED:
        print("失败用例清单：")
        for name, reason in FAILED:
            print(f"  ✗ {name} — {reason}")
        return 1
    print("ALL PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
