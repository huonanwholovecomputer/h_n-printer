# -*- coding: utf-8 -*-
"""Behavioral verification for color_mode (grayscale / bw / color), independent color pricing,
and cloud backend + local order recording."""
from __future__ import annotations

import json
import os
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
BACKEND = os.path.join(ROOT, "mobile_apps", "printer-backend")
os.environ.setdefault("HN_NO_DEVICE_TOKEN_ROTATE", "1")

sys.path.insert(0, LOCAL_TOOL)
import printer_config as pc  # noqa: E402
import pricing_cache  # noqa: E402

fails: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    if cond:
        print(f"[PASS] {name}")
    else:
        fails.append(f"{name}: {detail}")
        print(f"[FAIL] {name}" + (f" ({detail})" if detail else ""))


# 1. Local config & pricing model
check("default color_simplex_price is 0.4", abs(pc.PrinterConfig().color_simplex_price - 0.4) < 1e-9)
check("default color_duplex_price is 0.6", abs(pc.PrinterConfig().color_duplex_price - 0.6) < 1e-9)
check("normalize_color_mode accepts valid values",
      pc.normalize_color_mode("grayscale") == "grayscale"
      and pc.normalize_color_mode("bw") == "bw"
      and pc.normalize_color_mode("color") == "color"
      and pc.normalize_color_mode("COLOR") == "color"
      and pc.normalize_color_mode("invalid") == "grayscale")

c_gray, f_gray = pc.calc_cost(4, 1, "on", 0.3, 0.4, color_mode="grayscale", color_simplex_price=0.4, color_duplex_price=0.6)
c_bw, f_bw = pc.calc_cost(4, 1, "on", 0.3, 0.4, color_mode="bw", color_simplex_price=0.4, color_duplex_price=0.6)
c_col, f_col = pc.calc_cost(4, 1, "on", 0.3, 0.4, color_mode="color", color_simplex_price=0.4, color_duplex_price=0.6)
check("grayscale and bw use B&W pricing (4p duplex = 0.80)", abs(c_gray - 0.8) < 1e-9 and abs(c_bw - 0.8) < 1e-9,
      f"gray={c_gray} bw={c_bw}")
check("color uses color pricing (4p duplex = 1.20)", abs(c_col - 1.2) < 1e-9, f"col={c_col} formula={f_col}")

c_col_odd, _ = pc.calc_cost(5, 2, "on", 0.3, 0.4, color_mode="color", color_simplex_price=0.4, color_duplex_price=0.6)
check("color odd duplex with copies (5p x 2 = (2*0.6 + 1*0.4)*2 = 3.20)",
      abs(c_col_odd - 3.2) < 1e-9, f"got={c_col_odd}")

c_col_1p, _ = pc.calc_cost(1, 1, "on", 0.3, 0.4, color_mode="color", color_simplex_price=0.4, color_duplex_price=0.6)
check("color 1-page hard gate uses color simplex (0.40)", abs(c_col_1p - 0.4) < 1e-9, f"got={c_col_1p}")

job = pc.PrintJob(file_path="doc.pdf", color_mode="color", collate=False, pages_per_sheet=4)
job2 = pc.PrintJob.from_dict(job.to_dict())
check("PrintJob round-trips color_mode, collate, pages_per_sheet",
      job2.color_mode == "color" and job2.collate is False and job2.pages_per_sheet == 4)

cfg = pc.PrinterConfig(color_simplex_price=0.5, color_duplex_price=0.8)
cfg2 = pc.PrinterConfig.from_dict(cfg.to_dict())
check("PrinterConfig round-trips color prices",
      abs(cfg2.color_simplex_price - 0.5) < 1e-9 and abs(cfg2.color_duplex_price - 0.8) < 1e-9)

with tempfile.TemporaryDirectory(prefix="hn_pcache_") as td:
    saved = pricing_cache.save(td, {"simplex_price": 0.3, "duplex_price": 0.4,
                                    "color_simplex_price": 0.45, "color_duplex_price": 0.75})
    loaded = pricing_cache.load(td)
    check("pricing_cache persists color prices",
          saved is not None and loaded is not None
          and abs(loaded.get("color_simplex_price", 0) - 0.45) < 1e-9
          and abs(loaded.get("color_duplex_price", 0) - 0.75) < 1e-9, str(loaded))

# 2. Cloud backend Flask + SQLite integration
sys.path.insert(0, BACKEND)
import app as backend_app  # noqa: E402

with tempfile.TemporaryDirectory(prefix="hn_color_be_") as td:
    orig_db = backend_app.DATABASE
    orig_udb = backend_app.USER_DATABASE
    orig_upload = backend_app.UPLOAD_DIR
    backend_app.DATABASE = os.path.join(td, "orders.db")
    backend_app.USER_DATABASE = os.path.join(td, "users.db")
    backend_app.UPLOAD_DIR = os.path.join(td, "uploads")
    try:
        os.environ["HN_DRILL_MODE"] = "1"
        backend_app.init_db()
        conn = backend_app.get_db()
        cols = {r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()}
        conn.close()
        check("order_files has color_mode, is_collated, pages_per_sheet columns",
              {"color_mode", "is_collated", "pages_per_sheet"}.issubset(cols), str(cols))

        bp_bw = backend_app.calculate_price(4, "on", color_mode="grayscale",
                                            prices=(0.3, 0.4), color_prices=(0.4, 0.6))
        bp_col = backend_app.calculate_price(4, "on", color_mode="color",
                                             prices=(0.3, 0.4), color_prices=(0.4, 0.6))
        bp_nup = backend_app.calculate_price(8, "on", color_mode="color",
                                             prices=(0.3, 0.4), color_prices=(0.4, 0.6), pages_per_sheet=4)
        check("backend calculate_price matches local calc_cost for bw/color/nup",
              abs(bp_bw - 0.8) < 1e-9 and abs(bp_col - 1.2) < 1e-9 and abs(bp_nup - 0.6) < 1e-9,
              f"bw={bp_bw} col={bp_col} nup={bp_nup}")

        client = backend_app.app.test_client()
        r_get = client.get("/api/pricing")
        p_json = r_get.get_json() or {}
        check("GET /api/pricing exposes color_simplex_price & color_duplex_price",
              r_get.status_code == 200 and p_json.get("success")
              and float(p_json["pricing"].get("color_simplex_price", 0)) > 0
              and float(p_json["pricing"].get("color_duplex_price", 0)) > 0, str(p_json))

        # Local order upload with color_mode + revenue stats aggregation
        orig_tok = backend_app.PRINTER_TOKEN
        backend_app.PRINTER_TOKEN = "test-tok-color-verify"
        try:
            r_loc = client.post(
                "/api/local_orders",
                headers={"X-Printer-Token": "test-tok-color-verify"},
                json={
                    "order_number": "HN20261229-9901",
                    "status": "sent",
                    "created_at": "2026-12-29 10:00:00",
                    "total_price": 1.60,
                    "owner_name": "MemberA",
                    "is_admin_print": False,
                    "files": [
                        {"file_name": "poster.pdf", "copies": 1, "page_count": 4,
                         "cost": 1.20, "duplex": "on", "page_range": "",
                         "color_mode": "color", "collate": True, "pages_per_sheet": 1},
                        {"file_name": "notes.pdf", "copies": 1, "page_count": 2,
                         "cost": 0.40, "duplex": "on", "page_range": "",
                         "color_mode": "bw", "collate": False, "pages_per_sheet": 1},
                    ],
                },
            )
            check("POST /api/local_orders stores color_mode/collate/pages_per_sheet",
                  r_loc.status_code == 200 and (r_loc.get_json() or {}).get("success") is True,
                  str(r_loc.get_json()))

            r_rev = client.get(
                "/api/admin/statistics/revenue?start_date=2026-12-29&end_date=2026-12-29",
                headers={"X-Printer-Token": "test-tok-color-verify"},
            )
            rev = ((r_rev.get_json() or {}).get("data") or {})
            rs = rev.get("revenue_summary") or {}
            orders = rev.get("orders") or []
            check("revenue_summary aggregates color_pages, color_sheets, color_revenue, bw_pages",
                  r_rev.status_code == 200
                  and rs.get("color_pages") == 4 and rs.get("color_sheets") == 2
                  and abs(float(rs.get("color_revenue", 0)) - 1.20) < 1e-6
                  and rs.get("bw_pages") == 2 and rs.get("bw_sheets") == 1,
                  str(rs))
            check("revenue order & file entries carry color_mode, collate, pages_per_sheet, has_color",
                  len(orders) == 1 and orders[0].get("has_color") is True
                  and orders[0]["files"][0].get("color_mode") == "color"
                  and orders[0]["files"][1].get("color_mode") == "bw"
                  and orders[0]["files"][1].get("collate") is False,
                  str(orders))
        finally:
            backend_app.PRINTER_TOKEN = orig_tok
    finally:
        backend_app.DATABASE = orig_db
        backend_app.USER_DATABASE = orig_udb
        backend_app.UPLOAD_DIR = orig_upload
        os.environ.pop("HN_DRILL_MODE", None)

print(f"\nSummary: {len(fails)} failures")
sys.exit(1 if fails else 0)
