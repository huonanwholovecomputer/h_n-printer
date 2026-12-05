#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收 · 开源仓库脱敏闸门

为什么有它（2026-12 复盘）：
  · 2026-11-17 四份根目录内部文档被 `git add -A` 带进公开仓库，filter-branch 重写 482 个提交；
  · 2026-12-04 历史重写只换了真实姓名/设备 ID（554 提交 / 37 标签），服务器 IP、私钥路径仍在；
  · 2026-12-05 再重写 588 个提交才把 IP/私钥路径洗掉。
  三次都不是“不会写规则”，而是规则只活在 `.gitignore` 注释和人的记忆里，没有在提交那一刻执行。
  本脚本把规则变成可执行判据：**block 命中就 exit 1，提交被 Git 自己拦下**。

口径：
  · 开源仓库默认公开。真实公网 IP、私钥块/私钥路径、个人绝对路径、真实 token 前缀、
    手机号/openid/邮箱/身份证 —— block。
  · 测试夹具里的 `TEST-TOKEN` / `mock-token` / `CHANGE-ME...` / `example.com` 等占位符 ——
    只 warn（`--strict` 才计失败），避免把 330 个验收脚本全卡死。
  · `/home/printer-backend`、`root@` 属于部署拓扑，README/DEPLOY 有意公开 —— 只 warn。
  · `docs/` 与 `mobile_apps/docs/` 是本地过程材料（截图目录除外）；tracked 即 block，
    这是 2026-10-16 / 2026-11-17 两次事故的同一条根因：`docs/*.md` 盖不住子目录。

用法：
    python other/tests/verify_repo_redaction.py                  # 全仓 + 全部提交消息 + 未跟踪文件
    python other/tests/verify_repo_redaction.py --staged         # 只查暂存区（pre-commit 用）
    python other/tests/verify_repo_redaction.py --message-file .git/COMMIT_EDITMSG
    python other/tests/verify_repo_redaction.py --strict         # warn 也算失败
    python other/tests/verify_repo_redaction.py --self-test      # 判据自检 + 改坏必红

退出码：0 = 无 block；1 = 有 block（或 --strict 下有 warn）。
"""
from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys
import tempfile
from dataclasses import dataclass
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
BLOCK = "BLOCK"
WARN = "WARN"

PRIVATE_KEY_RE = re.compile(rb"-----BEGIN (?:RSA |OPENSSH |EC |DSA )?PRIVATE KEY-----")
PRIVATE_KEY_TEXT_RE = re.compile(r"-----BEGIN (?:RSA |OPENSSH |EC |DSA )?PRIVATE KEY-----")
SELF_PATH = "other/tests/verify_repo_redaction.py"
IP_RE = re.compile(r"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])")
PHONE_RE = re.compile(r"(?<!\d)1[3-9]\d{9}(?!\d)")
EMAIL_RE = re.compile(r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")
OPENID_RE = re.compile(r"\bo[A-Za-z0-9_-]{27}\b")
SECRET_PREFIX_RE = re.compile(
    r"\b(?:sk-[A-Za-z0-9]{16,}|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}"
    r"|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{30,}|xox[baprs]-[A-Za-z0-9-]{10,})"
)
SECRET_ASSIGN_RE = re.compile(
    r"(?i)(?<![?&])\b(password|passwd|pwd|secret|token|api[_-]?key|appsecret|access[_-]?key"
    r"|client[_-]?secret)\b\s*[:=]\s*['\"]([^'\"\r\n]{6,})['\"]"
)
USER_HOME_RE = re.compile(r"C:\\Users\\([^\\\s\"']+)")
KEY_PATH_RE = re.compile(
    r"(?i)(?:[A-Za-z]:[\\/]|/(?:home|root|users)/)[^\s\"'<>]*\.(?:pem|key|ppk|p12|pfx)\b"
)
ID_KEY_RE = re.compile(r"(?i)\b(?:id_rsa|id_ed25519|deploy_key_\d{6,})\b")
PERSONAL_DIR_RE = re.compile(r"个人网站[\\/]")
SERVER_PATH_RE = re.compile(r"/home/printer-backend|root@")

# 公网但无保密价值：文档示例 / 公共 DNS / TEST-NET / 基准网段
ALLOWED_PUBLIC_IPS = {
    "1.2.3.4", "8.8.8.8", "8.8.4.4", "1.1.1.1", "114.114.114.114",
}
ALLOWED_EMAIL_DOMAINS = {
    "example.com", "example.invalid", "users.noreply.github.com",
    "hn.local", "local",
}
PLACEHOLDER_MARKERS = (
    "change", "your", "test", "mock", "fake", "example", "dummy", "sample",
    "placeholder", "probe", "staging", "xxx", "<", ">", "__", "123456",
    "password", "token", "secret",
)
TEST_PATH_PREFIXES = ("other/tests/", "other/tools/staging/", "mobile_apps/android_app/tools/")
LOCKFILE_NAMES = {"pnpm-lock.yaml", "package-lock.json", "yarn.lock"}
VENDOR_PATH_MARKERS = ("local_print_tool/assets/katex/",)


@dataclass(frozen=True)
class Finding:
    rule: str
    severity: str
    path: str
    line: int
    text: str


def _git(*args: str) -> bytes:
    return subprocess.run(
        ["git", *args], cwd=str(ROOT), capture_output=True, check=False
    ).stdout


def _decode(data: bytes) -> str:
    if data.startswith(b"\xff\xfe") or data.startswith(b"\xfe\xff"):
        return data.decode("utf-16", "replace")
    return data.decode("utf-8", "replace")


def _is_test_path(path: str) -> bool:
    return path.startswith(TEST_PATH_PREFIXES)


def _is_vendor_or_lock(path: str) -> bool:
    name = Path(path).name
    return name in LOCKFILE_NAMES or path.startswith(VENDOR_PATH_MARKERS)


def _is_public_ip(value: str) -> bool:
    if value in ALLOWED_PUBLIC_IPS:
        return False
    try:
        parts = [int(p) for p in value.split(".")]
    except ValueError:
        return False
    if len(parts) != 4 or any(p > 255 for p in parts):
        return False
    a, b = parts[0], parts[1]
    if a in (0, 10, 127, 255):
        return False
    if a == 192 and b == 168:
        return False
    if a == 172 and 16 <= b <= 31:
        return False
    if a == 169 and b == 254:
        return False
    if a == 100 and 64 <= b <= 127:
        return False
    if a == 198 and b in (18, 19, 51):
        return False
    if a == 203 and b == 0 and parts[2] == 113:
        return False
    if a == 192 and b == 0 and parts[2] == 2:
        return False
    return True


def _is_placeholder(value: str) -> bool:
    low = value.strip().lower()
    if any(marker in low for marker in PLACEHOLDER_MARKERS):
        return True
    # 纯变量插值 / 单字符 / 明显不是凭据的短串
    return len(low) < 6 or low.startswith(("$", "{{", "%"))


def _add(findings: list[Finding], rule: str, severity: str, path: str,
         line_no: int, line: str) -> None:
    text = line.strip()
    if len(text) > 220:
        text = text[:217] + "..."
    findings.append(Finding(rule, severity, path, line_no, text))


def scan_text(text: str, path: str, disabled: set[str] | None = None) -> list[Finding]:
    disabled = disabled or set()
    findings: list[Finding] = []
    if path == SELF_PATH:
        return findings
    test_path = _is_test_path(path)
    vendor = _is_vendor_or_lock(path)

    for line_no, line in enumerate(text.splitlines(), 1):
        if "public_ip" not in disabled:
            for match in IP_RE.finditer(line):
                ip = match.group()
                if not _is_public_ip(ip):
                    continue
                parts = [int(p) for p in ip.split(".")]
                low = line.lower()
                if all(p <= 20 for p in parts) or any(
                    marker in low for marker in ("fileversion", "productversion", "md5", "sha256")
                ):
                    continue
                _add(findings, "public_ip", BLOCK, path, line_no, line)
                break

        if "private_key" not in disabled and PRIVATE_KEY_TEXT_RE.search(line):
            _add(findings, "private_key", BLOCK, path, line_no, line)

        if "key_path" not in disabled and not any(
            marker in line for marker in ("你", "<USER>", "someuser", "xxx")
        ):
            if KEY_PATH_RE.search(line) or ID_KEY_RE.search(line) or PERSONAL_DIR_RE.search(line):
                _add(findings, "key_path", BLOCK, path, line_no, line)

        if "user_home_path" not in disabled:
            for match in USER_HOME_RE.finditer(line):
                name = match.group(1)
                if name.lower() not in {
                    "你", "user", "username", "<user>", "xxx", "someuser",
                    "administrator", "public", "default", "%username%",
                }:
                    _add(findings, "user_home_path", BLOCK, path, line_no, line)
                    break

        if "secret_prefix" not in disabled and SECRET_PREFIX_RE.search(line):
            _add(findings, "secret_prefix", BLOCK, path, line_no, line)

        if "secret_assign" not in disabled:
            match = SECRET_ASSIGN_RE.search(line)
            if match:
                value = match.group(2)
                if not _is_placeholder(value) and not any(
                    marker in value for marker in ("+", "encodeURIComponent", "getStorageSync", "${")
                ):
                    severity = WARN if test_path or vendor else BLOCK
                    _add(findings, "secret_assign", severity, path, line_no, line)

        if not test_path and not vendor:
            if "phone" not in disabled and PHONE_RE.search(line):
                _add(findings, "phone", BLOCK, path, line_no, line)
            if "openid" not in disabled and OPENID_RE.search(line):
                _add(findings, "openid", BLOCK, path, line_no, line)
            if "email" not in disabled and EMAIL_RE.search(line):
                for match in EMAIL_RE.finditer(line):
                    domain = match.group().rsplit("@", 1)[-1].lower()
                    if domain not in ALLOWED_EMAIL_DOMAINS:
                        _add(findings, "email", BLOCK, path, line_no, line)
                        break

        if "server_topology" not in disabled and SERVER_PATH_RE.search(line):
            _add(findings, "server_topology", WARN, path, line_no, line)

    return findings


def check_path(path: str, staged: bool = False) -> list[Finding]:
    findings: list[Finding] = []
    norm = path.replace("\\", "/")
    name = Path(norm).name

    if (norm.startswith("docs/") and not norm.startswith("docs/screenshots/")) or \
            norm.startswith("mobile_apps/docs/"):
        findings.append(Finding("internal_doc_tracked", BLOCK, path, 0,
                                "内部过程文档不应入库（docs/ 只留本地；截图目录除外）"))

    sensitive_names = {".env", "station_config.json", "print_config.json",
                       "user_bindings.json", "devices.json", "printer_claim.json",
                       "station_ledger.sqlite3"}
    if name in sensitive_names or \
            (name == "config.py" and norm == "mobile_apps/printer-backend/config.py") or \
            name.endswith((".pem", ".key", ".p12", ".pfx", ".sqlite3")):
        findings.append(Finding("sensitive_filename", BLOCK, path, 0, name))

    if staged and not _git("ls-files", "--error-unmatch", "--", path).strip():
        if subprocess.run(["git", "check-ignore", "-q", "--", path], cwd=str(ROOT)).returncode == 0:
            findings.append(Finding("ignored_file_staged", BLOCK, path, 0,
                                    "暂存了一个被 .gitignore 忽略的文件（git add -f？）"))
    return findings


def scan_file_bytes(data: bytes, path: str) -> list[Finding]:
    if b"\x00" in data[:4096]:
        # 二进制（图片/安装包）不逐行扫；只查私钥块这一种高置信特征
        if PRIVATE_KEY_RE.search(data):
            return [Finding("private_key", BLOCK, path, 0, "二进制文件内含私钥块")]
        return []
    return scan_text(_decode(data), path)


def _read_worktree(path: str) -> bytes | None:
    full = ROOT / path
    try:
        if full.stat().st_size > 2 * 1024 * 1024:
            return None
        return full.read_bytes()
    except OSError:
        return None


def _staged_bytes(path: str) -> bytes | None:
    proc = subprocess.run(["git", "show", f":{path}"], cwd=str(ROOT), capture_output=True)
    if proc.returncode != 0 or len(proc.stdout) > 2 * 1024 * 1024:
        return None
    return proc.stdout


def scan_tracked() -> list[Finding]:
    findings: list[Finding] = []
    files = [p for p in _git("ls-files", "-z").split(b"\x00") if p]
    for raw in files:
        path = raw.decode("utf-8", "replace")
        findings.extend(check_path(path))
        data = _read_worktree(path)
        if data is not None:
            findings.extend(scan_file_bytes(data, path))
    return findings


def scan_untracked() -> list[Finding]:
    findings: list[Finding] = []
    out = _git("status", "--porcelain=v1", "-z", "--untracked-files=all")
    for entry in out.split(b"\x00"):
        if not entry.startswith(b"?? "):
            continue
        path = entry[3:].decode("utf-8", "replace")
        data = _read_worktree(path)
        if data is not None:
            findings.extend(scan_file_bytes(data, path))
    return findings


def scan_staged() -> list[Finding]:
    findings: list[Finding] = []
    out = _git("diff", "--cached", "--name-only", "-z", "--diff-filter=ACMR")
    for raw in out.split(b"\x00"):
        if not raw:
            continue
        path = raw.decode("utf-8", "replace")
        findings.extend(check_path(path, staged=True))
        data = _staged_bytes(path)
        if data is not None:
            findings.extend(scan_file_bytes(data, path))
    return findings


def scan_messages() -> list[Finding]:
    findings: list[Finding] = []
    out = _git("log", "--all", "--format=%H%x1f%B%x1e")
    for chunk in out.split(b"\x1e"):
        if not chunk.strip():
            continue
        text = chunk.decode("utf-8", "replace")
        commit, _, body = text.partition("\x1f")
        for finding in scan_text(body, f"<commit {commit[:8]}>"):
            findings.append(finding)
    return findings


def scan_message_file(path: str) -> list[Finding]:
    try:
        text = Path(path).read_text(encoding="utf-8", errors="replace")
    except OSError as exc:
        return [Finding("message_unreadable", WARN, path, 0, str(exc))]
    return scan_text(text, f"<commit-message {Path(path).name}>")


def _summary(findings: list[Finding], strict: bool, quiet: bool) -> int:
    blocks = [f for f in findings if f.severity == BLOCK]
    warns = [f for f in findings if f.severity == WARN]
    if not quiet:
        for f in blocks:
            print(f"[BLOCK] {f.rule:20s} {f.path}:{f.line}: {f.text}")
        seen = set()
        shown = 0
        for f in warns:
            key = (f.rule, f.path)
            if key in seen:
                continue
            seen.add(key)
            if shown < 8:
                print(f"[WARN ] {f.rule:20s} {f.path}:{f.line}: {f.text}")
                shown += 1
        if len(seen) > shown:
            print(f"[WARN ] ... 其余 {len(seen) - shown} 条 warn 省略（按 (rule,path) 去重）")
        print(f"\n汇总：block {len(blocks)} 条，warn {len(seen)} 条。")
    if blocks:
        print("结果：FAIL —— 有 block 命中，按 CLAUDE.md 硬规矩 17 处理后再提交。")
        return 1
    if strict and warns:
        print("结果：FAIL（--strict）—— warn 也必须清零。")
        return 1
    print("结果：PASS —— 未发现应阻断的脱敏项。")
    return 0


def self_test() -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    ip = ".".join(["82", "156", "66", "18"])
    drive = "D:"
    personal = "个人网站"
    key_marker = "-----BEGIN " + "PRIVATE " + "KEY-----"
    user = "C:" + "\\" + "Users" + "\\" + "张三"
    cases = [
        (f"host={ip}", "public_ip", BLOCK),
        (key_marker, "private_key", BLOCK),
        (f"key={drive}\\{personal}\\deploy.pem", "key_path", BLOCK),
        (f"home={user}", "user_home_path", BLOCK),
        ("token='CHANGE-ME-LOCAL-TOKEN'", None, None),
        ("password='GoodPass2026'", "secret_assign", WARN),
    ]
    failed: list[str] = []
    for text, rule, severity in cases:
        got = scan_text(text, "other/tests/self_test.py")
        if rule is None:
            if got:
                failed.append(f"占位符被误报：{text} -> {got}")
            continue
        matched = [f for f in got if f.rule == rule and f.severity == severity]
        if not matched:
            failed.append(f"未命中：{text} 期望 {rule}/{severity}，实际 {got}")
    # 改坏必红：关掉 public_ip 规则后必须不再命中
    mutated = scan_text(f"host={ip}", "other/tests/self_test.py", disabled={"public_ip"})
    if any(f.rule == "public_ip" for f in mutated):
        failed.append("变异失败：disabled={'public_ip'} 仍然命中")

    path_cases = [
        ("docs/overnight/STATE.md", "internal_doc_tracked"),
        ("mobile_apps/printer-backend/config.py", "sensitive_filename"),
        ("docs/screenshots/cloud-settlement.jpg", None),
        ("other/tests/verify_repo_redaction.py", None),
    ]
    for path, expected in path_cases:
        got = check_path(path)
        if expected is None:
            if got:
                failed.append(f"路径误报：{path} -> {got}")
        elif not any(f.rule == expected for f in got):
            failed.append(f"路径未命中：{path} 期望 {expected}，实际 {got}")

    for item in failed:
        print("FAIL  " + item)
    print(f"自检：{len(cases) + 1 + len(path_cases)} 项，{len(failed)} 条 FAIL")
    return 1 if failed else 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="开源仓库脱敏闸门")
    parser.add_argument("--staged", action="store_true", help="只查暂存区")
    parser.add_argument("--message-file", default="", help="只查提交消息文件")
    parser.add_argument("--strict", action="store_true", help="warn 也算失败")
    parser.add_argument("--quiet", action="store_true")
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args(argv)

    if args.self_test:
        return self_test()

    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    findings: list[Finding] = []
    if args.message_file:
        findings.extend(scan_message_file(args.message_file))
    elif args.staged:
        findings.extend(scan_staged())
    else:
        findings.extend(scan_tracked())
        findings.extend(scan_untracked())
        findings.extend(scan_messages())

    return _summary(findings, args.strict, args.quiet)


if __name__ == "__main__":
    sys.exit(main())
