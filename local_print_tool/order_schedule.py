# -*- coding: utf-8 -*-
"""暂停接单时间段规则引擎（纯 Python，零 Qt 依赖）。

把「是否接打印订单」和「是否在后台提供云端转换服务」拆成两个正交能力后，本模块只负责
前者里的**时间维度**：多条每周时段、跨午夜、手动覆盖、本时段临时恢复，以及给界面用的
预计恢复时间。不读写配置、不联网、不弹 UI —— 只需传入配置 dict 与当前时间。

配置结构（`print_config.json` 的 `cloud_order_schedule`）：

    {
      "enabled": true,
      "pause_policy": "queue_on_server",
      "manual_override": {"mode": "none|force_pause|force_resume",
                          "until": "2026-12-17 08:00:00" 或 "",
                          "reason": "..."},
      "rules": [
        {"id": "night-quiet", "name": "夜间不接单", "enabled": true,
         "days": [1, 2, 3, 4, 5, 6, 7], "start": "22:30", "end": "08:00"}
      ]
    }

`days` 用 ISO 星期（1=周一 … 7=周日）。跨午夜规则（start > end）的「次日凌晨段」归属于
**开始那一天**的星期：周五 23:00~08:00 在周六 02:00 仍命中，周六 23:00 不命中。
start == end 视为该日全天（00:00~24:00）暂停。

手动覆盖优先级高于定时规则：
  · force_pause：until 空 = 一直暂停到手动恢复；until 非空 = 到期自动失效；
  · force_resume：本时段临时恢复（until 应为当前暂停时段的结束时刻），到期自动失效，
    下一时段照旧暂停。
配置里的过期手动覆盖不会被本模块改写（纯函数），调用方可用
`normalize_schedule(cfg, now)` 清掉过期项后再落盘。
"""
from __future__ import annotations

from dataclasses import dataclass, asdict
from datetime import datetime, timedelta
import re
import uuid

_DAYS_ALL = (1, 2, 3, 4, 5, 6, 7)
_TIME_RE = re.compile(r"^\s*([01]?\d|2[0-3]):([0-5]\d)\s*$")
_VALID_MODES = ("none", "force_pause", "force_resume")


@dataclass
class PauseState:
    """一次评估的结果（给 UI / 上报 / 测试用）。"""
    paused: bool = False
    source: str = ""              # "schedule" | "manual" | "force_resume" | ""
    rule_id: str = ""
    rule_name: str = ""
    until_iso: str = ""           # 预计恢复时刻 "%Y-%m-%d %H:%M:%S"；空 = 无自动恢复（手动暂停）
    until_text: str = ""          # 界面展示用（"08:00" / "明日 08:00" / "手动恢复"）
    reason: str = ""
    active_rule_names: list[str] | None = None

    def to_dict(self) -> dict:
        d = asdict(self)
        d["active_rule_names"] = list(self.active_rule_names or [])
        return d


def _bool(v, default=False) -> bool:
    if isinstance(v, bool):
        return v
    if v is None:
        return default
    s = str(v).strip().lower()
    if s in ("1", "true", "yes", "on"):
        return True
    if s in ("0", "false", "no", "off"):
        return False
    return default


def _parse_hhmm(s):
    m = _TIME_RE.match(str(s or ""))
    if not m:
        return None
    return int(m.group(1)) * 60 + int(m.group(2))


def _parse_until(s) -> datetime | None:
    txt = str(s or "").strip()
    if not txt:
        return None
    txt = txt.replace("T", " ")
    for fmt in ("%Y-%m-%d %H:%M:%S", "%Y-%m-%d %H:%M"):
        try:
            return datetime.strptime(txt, fmt)
        except ValueError:
            continue
    # 兼容带时区/毫秒的 ISO（去掉尾巴，按本地时间理解）
    try:
        dt = datetime.fromisoformat(txt)
        if dt.tzinfo is not None:
            dt = dt.astimezone().replace(tzinfo=None)
        return dt
    except ValueError:
        return None


def _fmt_dt(dt: datetime | None) -> str:
    return dt.strftime("%Y-%m-%d %H:%M:%S") if isinstance(dt, datetime) else ""


def normalize_schedule(raw) -> dict:
    """把任意（旧/手改/坏）配置归一成结构可靠、字段齐全的 dict。"""
    src = raw if isinstance(raw, dict) else {}
    enabled = _bool(src.get("enabled"), True)
    policy = str(src.get("pause_policy") or "queue_on_server").strip()
    if policy not in ("queue_on_server",):
        policy = "queue_on_server"
    mo = src.get("manual_override") if isinstance(src.get("manual_override"), dict) else {}
    mode = str(mo.get("mode") or "none").strip().lower()
    if mode not in _VALID_MODES:
        mode = "none"
    until_raw = str(mo.get("until") or "").strip()
    until_dt = _parse_until(until_raw)
    until = _fmt_dt(until_dt) if until_dt else ""
    if mode == "none":
        until = ""
    manual = {
        "mode": mode,
        "until": until,
        "reason": str(mo.get("reason") or "").strip()[:120],
    }
    rules_out = []
    seen_ids = set()
    for idx, r in enumerate(src.get("rules") or []):
        if not isinstance(r, dict):
            continue
        start = _parse_hhmm(r.get("start"))
        end = _parse_hhmm(r.get("end"))
        if start is None or end is None:
            continue
        days = []
        for d in (r.get("days") if isinstance(r.get("days"), (list, tuple)) else []):
            try:
                di = int(d)
            except (TypeError, ValueError):
                continue
            if 1 <= di <= 7 and di not in days:
                days.append(di)
        days.sort()
        rid = str(r.get("id") or "").strip()[:64] or f"rule-{uuid.uuid4().hex[:8]}"
        while rid in seen_ids:
            rid = f"{rid}-{idx}"
        seen_ids.add(rid)
        rules_out.append({
            "id": rid,
            "name": str(r.get("name") or "").strip()[:60] or "未命名时段",
            "enabled": _bool(r.get("enabled"), True),
            "days": days,
            "start": f"{start // 60:02d}:{start % 60:02d}",
            "end": f"{end // 60:02d}:{end % 60:02d}",
        })
    return {
        "enabled": enabled,
        "pause_policy": policy,
        "manual_override": manual,
        "rules": rules_out,
    }


def _rule_windows(rule: dict, center: datetime):
    """生成某条规则在 center 前后几天的暂停区间 [(start_dt, end_dt), ...]。"""
    start = _parse_hhmm(rule.get("start"))
    end = _parse_hhmm(rule.get("end"))
    days = set(int(d) for d in (rule.get("days") or []) if str(d).isdigit())
    if start is None or end is None or not days:
        return []
    out = []
    base = center.date()
    # 覆盖 center 前 1 天到后 8 天，足够判定连续覆盖区间（最长每天连续）
    for off in range(-1, 9):
        d = base + timedelta(days=off)
        if d.isoweekday() not in days:
            continue
        if start == end:
            s = datetime.combine(d, datetime.min.time())
            e = s + timedelta(days=1)
        elif start < end:
            s = datetime.combine(d, datetime.min.time()) + timedelta(minutes=start)
            e = datetime.combine(d, datetime.min.time()) + timedelta(minutes=end)
        else:
            s = datetime.combine(d, datetime.min.time()) + timedelta(minutes=start)
            e = (datetime.combine(d, datetime.min.time())
                 + timedelta(days=1, minutes=end))
        out.append((s, e))
    return out


def _active_windows(rules, now: datetime):
    active = []
    for rule in rules:
        if not rule.get("enabled", True):
            continue
        for s, e in _rule_windows(rule, now):
            if s <= now < e:
                active.append((s, e, rule))
                break
    return active


def _all_windows(rules, now: datetime):
    """所有启用规则在 now 前后几天的区间（用于把「当前区间 + 后续相接区间」合并算恢复点）。"""
    out = []
    for rule in rules:
        if not rule.get("enabled", True):
            continue
        for s, e in _rule_windows(rule, now):
            out.append((s, e, rule))
    return out


def _merged_end(windows, now: datetime) -> datetime | None:
    """包含 now 的连续覆盖链的最远结束时刻（合并相邻/重叠区间）。"""
    if not windows:
        return None
    spans = sorted((s, e) for s, e, _r in windows)
    cur_end = None
    # 找到覆盖 now 的区间链：先合并全部并查 now 所在区间
    merged = []
    for s, e in spans:
        if merged and s <= merged[-1][1]:
            if e > merged[-1][1]:
                merged[-1] = (merged[-1][0], e)
        else:
            merged.append((s, e))
    for s, e in merged:
        if s <= now < e:
            cur_end = e
            break
    if cur_end is None:
        # 理论上不会发生；兜底取最小正结束
        ends = [e for _s, e, _r in windows if e > now]
        cur_end = min(ends) if ends else None
    # 继续向后合并与 cur_end 相接的区间（合并表已做，这里再扫原始 spans 防漏）
    changed = True
    while changed:
        changed = False
        for s, e in spans:
            if s <= cur_end < e:
                cur_end = e
                changed = True
    return cur_end


def _format_until(end: datetime | None, now: datetime) -> str:
    if end is None:
        return ""
    if end.date() == now.date():
        return end.strftime("%H:%M")
    if end.date() == (now.date() + timedelta(days=1)):
        return "明日 " + end.strftime("%H:%M")
    return end.strftime("%m-%d %H:%M")


def evaluate_pause_state(cfg, now: datetime | None = None) -> PauseState:
    """评估此刻是否暂停接单。cfg 可为原始配置（内部先归一）。"""
    if now is None:
        now = datetime.now()
    c = normalize_schedule(cfg)
    mo = c["manual_override"]
    mode = mo["mode"]
    until_dt = _parse_until(mo["until"])
    if mode == "force_pause":
        if not mo["until"] or (until_dt and now < until_dt):
            reason = mo.get("reason") or "手动暂停接单"
            return PauseState(
                paused=True, source="manual", rule_name=reason,
                until_iso=_fmt_dt(until_dt),
                until_text=_format_until(until_dt, now) if until_dt else "手动恢复",
                reason=reason, active_rule_names=[])
        # 过期的 force_pause 当作无手动覆盖
        mode = "none"
    if mode == "force_resume" and until_dt and now < until_dt:
        # 本时段临时恢复：不暂停；把当前命中的定时规则名带回去便于提示
        active = _active_windows(c["rules"], now) if c["enabled"] else []
        names = sorted({r.get("name") or "未命名时段" for _s, _e, r in active})
        return PauseState(
            paused=False, source="force_resume", rule_name="、".join(names[:3]),
            until_iso=_fmt_dt(until_dt),
            until_text=_format_until(until_dt, now),
            reason=mo.get("reason") or "本时段临时恢复接单",
            active_rule_names=names)

    if not c["enabled"]:
        return PauseState(paused=False)
    all_windows = _all_windows(c["rules"], now)
    active = [(s, e, r) for s, e, r in all_windows if s <= now < e]
    if not active:
        return PauseState(paused=False)
    end = _merged_end(all_windows, now)
    names = []
    for _s, _e, r in active:
        nm = r.get("name") or "未命名时段"
        if nm not in names:
            names.append(nm)
    first_rule = active[0][2]
    return PauseState(
        paused=True, source="schedule",
        rule_id=first_rule.get("id", ""),
        rule_name=first_rule.get("name", "") or "未命名时段",
        until_iso=_fmt_dt(end),
        until_text=_format_until(end, now),
        reason="暂停接单时段「%s」" % (first_rule.get("name") or "未命名时段"),
        active_rule_names=names)


def normalize_schedule_for_save(cfg, now: datetime | None = None) -> dict:
    """保存前清理过期的手动覆盖（force_pause 到期 / force_resume 到期 → none）。"""
    if now is None:
        now = datetime.now()
    c = normalize_schedule(cfg)
    mo = c["manual_override"]
    if mo["mode"] in ("force_pause", "force_resume"):
        until_dt = _parse_until(mo["until"])
        if until_dt is not None and now >= until_dt:
            c["manual_override"] = {"mode": "none", "until": "", "reason": ""}
        elif mo["mode"] == "force_pause" and not mo["until"]:
            pass  # 手动暂停至恢复：保留
        elif mo["mode"] == "force_resume" and not until_dt:
            c["manual_override"] = {"mode": "none", "until": "", "reason": ""}
    return c


def set_manual_pause(cfg, *, minutes: int | None = None,
                     until: datetime | None = None, reason: str = "") -> dict:
    """返回一份设了 force_pause 的新配置；minutes=None 且 until=None = 暂停至手动恢复。"""
    c = normalize_schedule(cfg)
    if until is None and minutes:
        until = datetime.now() + timedelta(minutes=int(minutes))
    c["manual_override"] = {
        "mode": "force_pause",
        "until": _fmt_dt(until) if until else "",
        "reason": (reason or "手动暂停接单")[:120],
    }
    return c


def set_manual_resume(cfg, now: datetime | None = None) -> dict:
    """返回一份设了手动恢复/临时恢复的新配置。

    当前暂停来自定时规则 ⇒ force_resume（到本时段结束自动失效，下一时段照旧暂停）；
    来自手动暂停 ⇒ 清掉覆盖（回到按规则自动）；未暂停时也清手动覆盖。
    """
    if now is None:
        now = datetime.now()
    c = normalize_schedule(cfg)
    state = evaluate_pause_state(c, now)
    if state.paused and state.source == "schedule" and state.until_iso:
        c["manual_override"] = {
            "mode": "force_resume",
            "until": state.until_iso,
            "reason": "本时段临时恢复接单",
        }
    else:
        c["manual_override"] = {"mode": "none", "until": "", "reason": ""}
    return c


def describe_state(cfg, now: datetime | None = None) -> str:
    """给状态栏/托盘/日志用的一句话。"""
    if now is None:
        now = datetime.now()
    s = evaluate_pause_state(cfg, now)
    if not s.paused:
        if s.source == "force_resume":
            return "正常接单（本时段临时恢复，%s 后按规则）" % (s.until_text or "到期")
        return "正常接单"
    when = s.until_text or "手动恢复"
    return "暂停接单（仅作转换）· 命中「%s」· 预计 %s 恢复" % (
        s.rule_name or "定时规则", when)


def next_transition(cfg, now: datetime | None = None, horizon_days: int = 8):
    """找下一次状态变化（暂停 ⇄ 恢复 / 预计恢复时刻变化）。

    返回 `(datetime, PauseState, changed_bool)`；horizon 内没有变化返回
    `(None, None, False)`。按分钟粒度扫描（时段规则最小粒度就是分钟）。
    """
    if now is None:
        now = datetime.now()
    c = normalize_schedule(cfg)
    cur = evaluate_pause_state(c, now)
    start = now.replace(second=0, microsecond=0) + timedelta(minutes=1)
    paused = bool(cur.paused)
    until = cur.until_iso
    total = max(1, int(horizon_days)) * 24 * 60
    for i in range(total):
        t = start + timedelta(minutes=i)
        st = evaluate_pause_state(c, t)
        if bool(st.paused) != paused or st.until_iso != until:
            return t, st, bool(st.paused) != paused
    return None, None, False
