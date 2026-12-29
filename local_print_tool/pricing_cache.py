"""云端定价的本地兜底缓存（2026-12-02 现场）。

云端 `/api/pricing`（服务端 `pricing.json`）是单面价/双面价/首页费/派送百分比/加急价的
**唯一权威**。可它以前只落在 `print_config.json` 里，而那份配置一旦被截断/退回出厂默认
（2026-12-02 成员B那台机就是 0 字节 → 默认值 0.2/0.3），离线时本地就按 0.2/0.3 计价，
与云端 0.3/0.4 对不上账。

这里把「上一次成功从云端拿到的价格」单独存一份在数据目录，与 print_config 解耦：

- GUI 每次云端同步成功 → `save()` 覆盖写入（原子写）；
- 云端连不上 / 本地模式且本地收支配置里没有价格时 → `load()` 拿这份兜底；
- 只要云端成功同步过一次，断网后的价格就还停在那一次的版本上，不会跳回出厂默认。

文件很小（几百字节），只存计价字段，不存任何凭据。
"""

from __future__ import annotations

import json
import logging
import os
import tempfile
from datetime import datetime

logger = logging.getLogger(__name__)

CACHE_NAME = "pricing_cache.json"

# 与 gui._sync_pricing 接受的字段一致：五个标量价 + 两张映射表
SCALAR_FIELDS = ("simplex_price", "duplex_price", "color_simplex_price", "color_duplex_price", "cover_page_price")
MAP_FIELDS = ("delivery_percentages", "urgency_prices")


def cache_path(data_dir: str) -> str:
    """缓存文件路径（数据根目录，与 print_config.json 同级）。"""
    return os.path.join(str(data_dir), CACHE_NAME)


def normalize(pricing) -> dict:
    """只收计价字段，并做与 GUI 同步时一致的类型校验；没有有效字段就返回空 dict。

    单面价/双面价必须 > 0（0 或负数会被当成填错，不能拿来计价）；首页费允许 0
    —— 云端把封面费设成 0 是「封面免费」，是有效配置，不能被当成缺省丢掉。
    映射表必须是「键→数字」的字典（空表也收，表示云端确实清空了该地点）。
    """
    out: dict = {}
    if not isinstance(pricing, dict):
        return out
    for key in SCALAR_FIELDS:
        val = pricing.get(key)
        if not isinstance(val, (int, float)) or isinstance(val, bool):
            continue
        num = float(val)
        if num < 0 or (num == 0 and key != "cover_page_price"):
            continue
        out[key] = num
    for key in MAP_FIELDS:
        raw = pricing.get(key)
        if not isinstance(raw, dict):
            continue
        clean = {}
        for k, v in raw.items():
            if isinstance(v, (int, float)) and not isinstance(v, bool):
                clean[str(k)] = float(v)
        if clean:
            out[key] = clean
    return out


def load(data_dir: str):
    """读上次成功同步的云端价格；文件不存在/损坏/没有有效字段时返回 None。"""
    path = cache_path(data_dir)
    if not os.path.exists(path):
        return None
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, ValueError, UnicodeDecodeError) as e:
        logger.warning("价格兜底缓存读取失败（按没有缓存处理）: %s", e)
        return None
    if not isinstance(data, dict):
        return None
    pricing = normalize(data.get("pricing"))
    return pricing or None


def save(data_dir: str, pricing, source: str = "cloud"):
    """把一次成功拿到的云端价格写进兜底缓存（原子写）。

    返回写入的归一化价格（没有有效字段返回 None，且**不覆盖**旧缓存 ——
    宁可留上一版好价格，也不要用空内容把兜底抹掉）。
    """
    clean = normalize(pricing)
    if not clean:
        return None
    payload = {
        "pricing": clean,
        "source": str(source or "cloud"),
        "fetched_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
    }
    path = cache_path(data_dir)
    tmp_path = ""
    try:
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        fd, tmp_path = tempfile.mkstemp(dir=os.path.dirname(path) or ".",
                                        prefix=".pricing_cache_", suffix=".tmp")
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            json.dump(payload, f, ensure_ascii=False, indent=2)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp_path, path)
        tmp_path = ""
        return clean
    except OSError as e:
        logger.warning("价格兜底缓存写入失败（不影响本次同步）: %s", e)
        return None
    finally:
        if tmp_path:
            try:
                os.remove(tmp_path)
            except OSError:
                pass


def load_with_meta(data_dir: str):
    """读缓存并带回同步时间/来源（GUI 日志里用）；没有缓存返回 None。"""
    path = cache_path(data_dir)
    if not os.path.exists(path):
        return None
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, ValueError, UnicodeDecodeError):
        return None
    if not isinstance(data, dict):
        return None
    pricing = normalize(data.get("pricing"))
    if not pricing:
        return None
    return {
        "pricing": pricing,
        "source": str(data.get("source") or "cloud"),
        "fetched_at": str(data.get("fetched_at") or ""),
    }
