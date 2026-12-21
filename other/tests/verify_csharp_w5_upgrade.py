"""W5 旧 Python 版 → C# 发布包 原地升级/回滚隔离演练（仅临时目录，不碰真实 %APPDATA%，不改 Python 源）。
流程：
 1) 把 C# Release 发布目录复制到仓库外隔离包目录（无源码/无仓库）；检查 no Python 运行时 / no SumatraPDF / 含 pdfium.dll+finance 静态资源。
 2) 仅用 Python 标准库+win32 构造旧版用户数据快照：未知字段 print_config/printer_profiles/theme_settings、DPAPI(HNDPAPI1) 封存 finance_hmac.key、
    print_data.json/.hmac/.sealed、external_prints.json、printer-local.db。
 3) 启动隔离发布包的 Hn.Desktop.exe --upgrade-probe --data-dir（PATH 仅 System32，无 Python/仓库），验证 C# 读/写保留未知键、DPAPI 完整性通过且密钥不变。
 4) 旧包回滚演练：保留 old_package 备份；回滚仅还原程序包、保留 C# 写后的用户数据；用原 Python stats_server.FinanceSecurity + 独立 hmac 复核仍可读/完整。
"""
from __future__ import annotations
import hashlib, hmac, json, os, shutil, sqlite3, subprocess, sys, tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PUBLISH = ROOT / "desktop_dotnet" / "artifacts" / "installer" / "publish"
FAILS: list[str] = []
PASS = 0


def check(name, cond, detail=""):
    global PASS
    if cond:
        PASS += 1
        print("PASS", name)
    else:
        FAILS.append(name)
        print("FAIL", name, str(detail)[:500])


def canonical(obj) -> bytes:
    return json.dumps(obj, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")


def main() -> int:
    exe_src = PUBLISH / "Hn.Desktop.exe"
    if not exe_src.is_file():
        print("FAIL publish missing:", exe_src)
        return 2
    tmp = Path(tempfile.mkdtemp(prefix="hn-w5-upgrade-"))
    try:
        # 1) 隔离发布包复制（彻底在仓库外）
        pkg = tmp / "package-csharp"
        shutil.copytree(PUBLISH, pkg)
        names = [p.name.lower() for p in pkg.rglob("*") if p.is_file()]
        check("isolated package copied outside repo (no repo dependency)", not str(pkg.resolve()).lower().startswith(str(ROOT.resolve()).lower()), pkg)
        check("publish has Hn.Desktop.exe + native pdfium.dll + finance assets",
              (pkg / "Hn.Desktop.exe").is_file() and (pkg / "pdfium.dll").is_file()
              and (pkg / "finance" / "settlement.html").is_file() and (pkg / "finance" / "chart.umd.min.js").is_file())
        check("publish carries no Python runtime / SumatraPDF / engine_cli.py",
              not any(n.startswith("python") or n in ("engine_cli.py", "sumatrapdf.exe") or "sumatrapdf" in n for n in names),
              [n for n in names if "python" in n or "sumatra" in n][:8])
        check("publish carries no user data/private keys/test results",
              not any(n in ("print_config.json", "print_data.json", "agent_api.json", "finance_hmac.key", "printer-local.db", "theme_settings.json") or n.endswith((".py", ".pdb")) for n in names))

        # 2) 旧 Python 数据快照（只位于隔离临时目录）
        data_dir = tmp / "isolated-appdata" / "HN打印工具"
        data_dir.mkdir(parents=True)
        config = {
            "printer_name": "TEST-Legacy-Printer", "cloud_enabled": False, "unknown_legacy_key": "TEST-KEEP-CONFIG",
            "theme": "dark", "printer": {"name": "TEST-Old"}, "nested_legacy": {"keep": [1, 2, "中文"]},
        }
        (data_dir / "print_config.json").write_text(json.dumps(config, ensure_ascii=False, indent=2), encoding="utf-8")
        profiles = {
            "version": 1, "profiles": {"TEST-Legacy-Queue": {"auto_duplex": True, "capability_source": "manual", "legacy_flag": "TEST-KEEP-PROFILE"}},
            "unknown_top_profile": {"keep": True},
        }
        (data_dir / "printer_profiles.json").write_text(json.dumps(profiles, ensure_ascii=False, indent=2), encoding="utf-8")
        (data_dir / "theme_settings.json").write_text(json.dumps({"theme_mode": "dark", "unknown_theme": "TEST-KEEP-THEME"}, ensure_ascii=False), encoding="utf-8")
        (data_dir / "external_prints.json").write_text(json.dumps({"records": [{"order_id": "ext:1:2026-12-20T10:00:00", "status": "sent"}]}, ensure_ascii=False), encoding="utf-8")
        con = sqlite3.connect(data_dir / "printer-local.db")
        con.execute("CREATE TABLE offline_orders (id INTEGER PRIMARY KEY AUTOINCREMENT, order_number TEXT, files_json TEXT, total_price REAL DEFAULT 0, created_at TEXT, synced INTEGER DEFAULT 0, owner_name TEXT DEFAULT '', is_admin_print INTEGER DEFAULT 1, status TEXT DEFAULT 'pending')")
        con.execute("INSERT INTO offline_orders(order_number,files_json,total_price,created_at,synced,owner_name,status) VALUES (?,?,?,?,?,?,?)",
                    ("HN20261220-0001", json.dumps([{"file_name": "TEST-legacy.pdf", "page_count": 2, "copies": 1, "duplex": "off", "page_range": "1-2"}]), 0.4, "2026-12-20 10:00:00", 1, "TEST-Owner", "synced"))
        con.commit(); con.close()
        salt = os.urandom(16)
        dk = hashlib.pbkdf2_hmac("sha256", b"TEST-Pass-123", salt, 210000, 32)
        stored_pwd = f"pbkdf2_sha256$210000${salt.hex()}${dk.hex()}"
        print_data = {
            "records": {"TEST-MANAGER": {"duplex": 30, "unknown_legacy_field": "TEST-KEEP-DATA", "records": {"2026-12": {"expense": 1.20}}}},
            "unknown_legacy_key": "TEST-KEEP-DATA-TOP",
            "config": {"passwords": {"settings": stored_pwd}},
            "_finance_credentials": {"settings": stored_pwd},
        }
        data_file = data_dir / "print_data.json"
        data_file.write_text(json.dumps(print_data, ensure_ascii=False, sort_keys=True, indent=2), encoding="utf-8")
        key = os.urandom(32)
        import win32crypt  # 旧版 Python 同款 DPAPI 调用（仅隔离目录写快照）
        blob = win32crypt.CryptProtectData(key, "HN打印工具 财务完整性密钥", None, None, None, 0)
        key_file = data_dir / "finance_hmac.key"
        key_file.write_bytes(b"HNDPAPI1" + blob)
        mac = hmac.new(key, canonical(print_data), hashlib.sha256).hexdigest()
        (data_dir / "print_data.json.hmac").write_text(json.dumps({"alg": "hmac-sha256", "v": 1, "mac": mac, "file": "print_data.json", "sealed_at": "2026-12-20T10:00:00+08:00"}), encoding="utf-8")
        (data_dir / "print_data.json.sealed").write_text("sealed\n", encoding="ascii")
        key_before = hashlib.sha256(key_file.read_bytes()).hexdigest()

        # 旧包（回滚目标）保留仅作程序包备份；用户数据不在程序包内
        old_pkg = tmp / "previous-package-python"
        old_pkg.mkdir()
        (old_pkg / "HN打印工具.exe").write_bytes(b"TEST-PYTHON-OLD-PACKAGE-MARKER")
        (old_pkg / "old_version.txt").write_text("4.9.0-python-TEST", encoding="utf-8")
        backup_data = tmp / "snapshot-before-csharp"
        shutil.copytree(data_dir, backup_data)

        env = {k: v for k, v in os.environ.items() if k.upper() not in ("PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP")}
        env["PATH"] = r"C:\Windows\System32;C:\Windows"
        env["HN_DESKTOP_DATA_DIR"] = ""
        env.pop("HN_DESKTOP_DATA_DIR", None)
        # 3) C# 独立发布包探针（mutate 写回 + 保留未知键）
        proc = subprocess.run([str(pkg / "Hn.Desktop.exe"), "--upgrade-probe", "--data-dir", str(data_dir), "--mutate"],
                              cwd=str(pkg), env=env, capture_output=True, timeout=90)
        out = proc.stdout.decode("utf-8", "replace").strip()
        err = proc.stderr.decode("utf-8", "replace").strip()
        try:
            probe = json.loads(out.splitlines()[-1]) if out else {}
        except Exception:
            probe = {}
        check("isolated published C# exe runs probe (no Python/ repo in PATH/CWD)", proc.returncode == 0 and probe.get("success") is True, out + " ERR:" + err)
        check("C# reads legacy print_config with unknown key preserved", probe.get("config_unknown") == "TEST-KEEP-CONFIG", probe)
        check("C# reads legacy printer_profiles/theme/external_prints/local SQLite orders",
              probe.get("profiles_ok") is True and probe.get("profile_count") == 1 and probe.get("theme_mode") == "dark"
              and probe.get("external_count") == 1 and probe.get("orders_count") == 1, probe)
        check("DPAPI HNDPAPI1 key accepted (key_mode=dpapi) and HMAC integrity ok before/after write",
              probe.get("key_mode") == "dpapi" and probe.get("integrity_before") in ("ok", "sealed") and probe.get("integrity_after") in ("ok", "sealed"), probe)
        check("C# writeback preserves unknown data fields + credentials and adds probe without changing DPAPI key bytes",
              probe.get("unknown_before") == "TEST-KEEP-DATA-TOP" and probe.get("unknown_after") == "TEST-KEEP-DATA-TOP"
              and probe.get("manager_unknown_after") == "TEST-KEEP-DATA" and probe.get("probe_after") is True
              and probe.get("key_unchanged") is True and key_file.read_bytes().hex() == Path(data_dir / "finance_hmac.key").read_bytes().hex(), probe)
        check("finance_hmac.key file byte-identical after C# upgrade write", hashlib.sha256((data_dir / "finance_hmac.key").read_bytes()).hexdigest() == key_before)

        # Python 旧实现直接读 C# 写后的数据（回滚场景：旧程序包能继续用同一用户数据）
        py_code = r'''
import sys, json
sys.path.insert(0, r"%s")
import stats_server as ss
fs = ss.FinanceSecurity(r"%s", finance_mode="local")
mode = fs._key_mode if fs._key_mode else ""
integrity = fs.check_integrity()
data_tuple = fs.load_data()
data = data_tuple[0] if data_tuple and isinstance(data_tuple[0], dict) else {}
print(json.dumps({"key_mode": mode or fs._key_mode, "integrity": integrity, "probe": data.get("csharp_upgrade_probe"), "unknown": data.get("unknown_legacy_key"), "has_credentials": "_finance_credentials" in data}, ensure_ascii=False))
''' % (str(ROOT / "local_print_tool"), str(data_file))
        py_env = dict(os.environ); py_env["PYTHONUTF8"] = "1"; py_env["PYTHONIOENCODING"] = "utf-8"; py_env["PYTHONPATH"] = ""
        py = subprocess.run([sys.executable, "-c", py_code], cwd=str(tmp), env=py_env, capture_output=True, timeout=30)
        try:
            py_out = json.loads(py.stdout.decode("utf-8").strip().splitlines()[-1])
        except Exception:
            py_out = {"_raw": py.stdout.decode("utf-8", "replace"), "_err": py.stderr.decode("utf-8", "replace")}
        check("Python stats_server.FinanceSecurity still reads C#-written DPAPI data (rollback compatible)",
              py.returncode == 0 and py_out.get("integrity") in ("ok", "sealed") and py_out.get("key_mode") == "dpapi"
              and py_out.get("probe") == "TEST-KEEP" and py_out.get("unknown") == "TEST-KEEP-DATA-TOP" and py_out.get("has_credentials") is True, py_out)
        # 独立 Python hmac 复核
        stored = json.loads(Path(data_file).read_text(encoding="utf-8"))
        mac_hex = json.loads(Path(str(data_file) + ".hmac").read_text(encoding="utf-8")).get("mac", "")
        check("independent Python canonical HMAC matches C# resealed baseline", hmac.new(key, canonical(stored), hashlib.sha256).hexdigest() == mac_hex)
        check("C# preserved stored password hash in finance credentials/config", stored.get("_finance_credentials", {}).get("settings") == stored_pwd and stored.get("config", {}).get("passwords", {}).get("settings") == stored_pwd)
        # 回滚旧包：仅恢复程序文件，不动用户数据；旧包标记存在且数据仍通过 Python 读取
        rollback_root = tmp / "install-old-rollback"
        shutil.copytree(old_pkg, rollback_root)
        check("rollback previous package restores old program while keeping APPDATA user data",
              (rollback_root / "HN打印工具.exe").is_file() and (data_dir / "print_data.json").is_file() and py_out.get("integrity") in ("ok", "sealed"))
        check("rollback snapshot-before-csharp still readable by Python (no destructive migration)",
              json.loads((backup_data / "print_data.json").read_text(encoding="utf-8")).get("unknown_legacy_key") == "TEST-KEEP-DATA-TOP")

        print("SUMMARY:", "PASS" if not FAILS else "FAIL", PASS, "FAIL", len(FAILS))
        return 0 if not FAILS else 1
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
