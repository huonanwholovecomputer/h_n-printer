/* www/station-console.js — 小型打印主机控制台（Android/Capacitor 端 · 与主机控制台同级同步）
 *
 * 接口（管理员 Bearer 登录态，station_api D2 双通道鉴权）：
 *   GET  /api/station/list       POST /api/station/claim
 *   POST /api/station/pause      POST /api/station/resume
 *   POST /api/station/register   POST /api/station/command
 */

const SC_POLL_INTERVAL_MS = 3000;
const SC_SLIDER_ANIM_MS = 380;
const SC_DUPLEX_KEYS = ['none', 'auto', 'manual'];
const SC_DUPLEX_META = { none: '仅单面', auto: '自动双面', manual: '手动双面' };
const SC_DUPLEX_OPTIONS = [
  { key: 'none', label: '仅单面' },
  { key: 'auto', label: '自动双面' },
  { key: 'manual', label: '手动双面' },
];

const scState = {
  stations: [],
  loading: false,
  busyKey: '',
  error: '',
  updatedAt: '',
  pollTimer: null,
  active: false,
  dragCtx: null,
  lastDragEndAt: 0,
  sliderAnimUntil: 0,
  deferRenderTimer: null,
};

function _scFmtClock() {
  const d = new Date();
  const p = n => String(n).padStart(2, '0');
  return p(d.getHours()) + ':' + p(d.getMinutes()) + ':' + p(d.getSeconds());
}

function _scHasPendingCmd(st, cmd, matchKey, matchVal) {
  const list = Array.isArray(st && st.pending_commands) ? st.pending_commands : [];
  return list.some(c => c && c.command === cmd && String(c[matchKey] || '') === String(matchVal || ''));
}

function openStationConsolePage() {
  scState.active = true;
  showView('stationConsolePage', '🖥 小型主机控制台');
  loadStationConsoleList(false);
  startStationConsolePoll();
}

function startStationConsolePoll() {
  stopStationConsolePoll();
  if (!scState.active) return;
  scState.pollTimer = setInterval(() => {
    const page = document.getElementById('stationConsolePage');
    if (!scState.active || !page || page.style.display === 'none') {
      stopStationConsolePoll();
      return;
    }
    if (scState.dragCtx || Date.now() < scState.sliderAnimUntil) return;
    loadStationConsoleList(true);
  }, SC_POLL_INTERVAL_MS);
}

function stopStationConsolePoll() {
  if (scState.pollTimer) {
    clearInterval(scState.pollTimer);
    scState.pollTimer = null;
  }
  if (scState.deferRenderTimer) {
    clearTimeout(scState.deferRenderTimer);
    scState.deferRenderTimer = null;
  }
}

function _scResyncScroller() {
  if (typeof scrollEngines !== 'undefined' && scrollEngines.stationConsole) {
    setTimeout(() => {
      try { scrollEngines.stationConsole.refresh(); } catch (e) { /* ignore */ }
    }, 30);
  }
}

/* 在位驱动已有 DOM 滑块节点平滑过渡，避免 innerHTML 重建把 CSS 弹性动画吞掉 */
function _scAnimateTrack(stationId, kind, newIdx) {
  const listEl = document.getElementById('scStationList');
  if (!listEl) return;
  const tracks = listEl.querySelectorAll('[data-sc-toggle]');
  for (let i = 0; i < tracks.length; i++) {
    const track = tracks[i];
    if (track.getAttribute('data-sc-toggle') !== kind) continue;
    if (track.getAttribute('data-sid') !== String(stationId)) continue;
    const slider = track.querySelector('.sc-slider');
    const opts = track.querySelectorAll('.sc-opt');
    track.setAttribute('data-idx', String(newIdx));
    if (slider) {
      slider.classList.remove('dragging');
      // 强制浏览器先读一次当前布局，确保从旧位置触发 cubic-bezier 弹性过渡
      void slider.offsetWidth;
      slider.style.transform = 'translateX(' + (newIdx * 100) + '%)';
    }
    for (let j = 0; j < opts.length; j++) {
      opts[j].classList.toggle('opt-active', j === newIdx);
    }
    scState.sliderAnimUntil = Date.now() + SC_SLIDER_ANIM_MS;
    break;
  }
}

async function loadStationConsoleList(silent) {
  if (scState.loading) return;
  scState.loading = true;
  if (!silent && scState.stations.length === 0) renderStationConsole();
  try {
    const r = await api('/api/station/list', { method: 'GET' });
    if (r.status === 200 && r.data && r.data.success) {
      scState.stations = Array.isArray(r.data.stations) ? r.data.stations : [];
      scState.error = '';
      scState.updatedAt = _scFmtClock();
    } else {
      scState.error = (r.data && r.data.message) || ('加载失败（HTTP ' + r.status + '）');
    }
  } catch (e) {
    scState.error = (e && e.message) || '网络错误，请稍后重试';
  } finally {
    scState.loading = false;
    renderStationConsole();
  }
}

async function _scPost(path, body, busyKey, okMsg, opts) {
  if (scState.busyKey) return;
  const skipPreRender = !!(opts && opts.skipPreRender);
  scState.busyKey = busyKey;
  if (!skipPreRender) renderStationConsole();
  try {
    const r = await api(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    });
    if (r.status >= 200 && r.status < 300 && r.data && r.data.success) {
      const dup = r.data.duplicate ? '（已同步去重）' : '';
      showToast((okMsg || r.data.message || '操作成功') + dup);
      await loadStationConsoleList(true);
    } else {
      showToast((r.data && r.data.message) || ('操作失败（HTTP ' + r.status + '）'));
      // 失败时回滚乐观 UI
      await loadStationConsoleList(true);
    }
  } catch (e) {
    showToast((e && e.message) || '网络异常');
    await loadStationConsoleList(true);
  } finally {
    scState.busyKey = '';
    renderStationConsole();
  }
}

function scToggleClaim(stationId, currentClaiming) {
  if (currentClaiming) {
    showConfirm(
      '停止接单',
      '确认关闭 ' + stationId + ' 的云端接单？关闭后工作台与移动端将看不到此主机。',
      '停止接单',
      '#FF3B30',
      () => _scPost('/api/station/claim', { station_id: stationId, enable: false }, 'claim:' + stationId, '已关闭接单')
    );
  } else {
    _scPost('/api/station/claim', { station_id: stationId, enable: true }, 'claim:' + stationId, '已启用接单');
  }
}

function scTogglePause(stationId, currentPaused) {
  if (currentPaused) {
    _scPost('/api/station/resume', { station_id: stationId }, 'pause:' + stationId, '已恢复接单');
  } else {
    showConfirm(
      '暂停接单',
      '确认暂停 ' + stationId + '？暂停期间保留在接单列表中，但不再领取新任务。',
      '暂停接单',
      '#FF9500',
      () => _scPost('/api/station/pause', { station_id: stationId, reason: '移动端手动暂停', mode: 'soft' }, 'pause:' + stationId, '已暂停接单')
    );
  }
}

function scSetDuplex(stationId, duplex) {
  const newIdx = SC_DUPLEX_KEYS.indexOf(duplex);
  if (newIdx < 0 || scState.busyKey) return;
  const st = scState.stations.find(s => s && s.station_id === stationId);
  const curDup = st && st.capabilities ? String(st.capabilities.duplex || 'none').toLowerCase() : '';
  if (curDup === duplex) return;
  // 在位驱动滑块弹性滑动，不重建 DOM
  if (st) st.capabilities = Object.assign({}, st.capabilities || {}, { duplex });
  _scAnimateTrack(stationId, 'duplex', newIdx);
  _scPost(
    '/api/station/register',
    { station_id: stationId, capabilities: { duplex } },
    'dup:' + stationId,
    '双面能力已切为「' + (SC_DUPLEX_META[duplex] || duplex) + '」',
    { skipPreRender: true }
  );
}

function scSetAutoStart(stationId, autoStart) {
  if (scState.busyKey) return;
  const val = !!autoStart;
  const newIdx = val ? 0 : 1;
  const st = scState.stations.find(s => s && s.station_id === stationId);
  if (st && (st.auto_start !== false) === val) return;
  if (st) {
    st.auto_start = val;
    st.capabilities = Object.assign({}, st.capabilities || {}, { auto_start: val });
  }
  _scAnimateTrack(stationId, 'start', newIdx);
  _scPost(
    '/api/station/register',
    { station_id: stationId, auto_start: val, capabilities: { auto_start: val } },
    'startmode:' + stationId,
    val ? '已切为「无人值守自动出纸」' : '已切为「人工点开始出纸」',
    { skipPreRender: true }
  );
}

function scSendStartPrint(stationId, taskId, orderId) {
  _scPost(
    '/api/station/command',
    { station_id: stationId, command: 'start_print', task_id: Number(taskId) || 0, order_id: Number(orderId) || 0, source: 'mobile' },
    'start:' + taskId,
    '已下发「开始出纸」指令'
  );
}

function scSendFlipConfirm(stationId, taskId, orderId, batchId) {
  _scPost(
    '/api/station/command',
    { station_id: stationId, command: 'flip_confirm', task_id: Number(taskId) || 0, order_id: Number(orderId) || 0, batch_id: String(batchId || ''), source: 'mobile' },
    'flip:' + batchId,
    '已确认翻纸，主机开始第 2 趟'
  );
}

function scSendFlipSkip(stationId, taskId, orderId, batchId) {
  showConfirm(
    '跳过第 2 趟',
    '确认跳过本批第 2 趟？（不会判失败，将记入半成品补救台账）',
    '跳过进补救',
    '#FF9500',
    () => _scPost(
      '/api/station/command',
      { station_id: stationId, command: 'flip_skip', task_id: Number(taskId) || 0, order_id: Number(orderId) || 0, batch_id: String(batchId || ''), reason: '移动端跳过第 2 趟', source: 'mobile' },
      'skip:' + batchId,
      '已跳过第 2 趟，记入半成品补救'
    )
  );
}

function _scBadgeInfo(st) {
  if (st.status === 'fault') return { text: '故障停机', cls: 'sc-badge-err' };
  if (!st.online) return { text: '离线', cls: 'sc-badge-muted' };
  if (st.paused) return { text: '已暂停', cls: 'sc-badge-warn' };
  if (st.claiming) return { text: '在线 · 接单中', cls: 'sc-badge-ok' };
  return { text: '在线 · 未接单', cls: 'sc-badge-warn' };
}

function _scRenderStationCard(st) {
  const sid = String(st.station_id || '');
  const sidEsc = escHtml(sid);
  const nameEsc = escHtml(st.name || sid);
  const ownerEsc = st.owner_name ? ('归属 ' + escHtml(st.owner_name)) : '未绑定所有者';
  const caps = st.capabilities || {};
  const duplex = SC_DUPLEX_KEYS.includes(String(caps.duplex || 'none').toLowerCase())
    ? String(caps.duplex || 'none').toLowerCase()
    : 'none';
  const duplexIdx = SC_DUPLEX_KEYS.indexOf(duplex);
  const autoStart = st.auto_start !== false;
  const startIdx = autoStart ? 0 : 1;
  const badge = _scBadgeInfo(st);
  const busy = !!scState.busyKey;

  let flipHtml = '';
  const af = st.awaiting_flip;
  if (af && af.batch_id) {
    const flipSent = _scHasPendingCmd(st, 'flip_confirm', 'batch_id', af.batch_id);
    flipHtml =
      '<view class="sc-flip-banner">' +
        '<view class="sc-flip-title">🖐 待人工翻纸 · 等待第 2 趟确认</view>' +
        '<view class="sc-flip-meta">文件：' + escHtml(af.file_name || '双面文件') + ' · 预计 ' + (Number(af.sheets_expected) || 0) + ' 张纸</view>' +
        '<view class="sc-flip-actions">' +
          '<button class="sc-btn sc-btn-ok sc-btn-flex" data-sc-action="flip_confirm" data-sid="' + sidEsc + '" data-tid="' + (Number(af.task_id) || 0) + '" data-oid="' + (Number(af.order_id) || 0) + '" data-bid="' + escHtml(af.batch_id) + '"' + (busy || flipSent ? ' disabled' : '') + '>' +
            (flipSent ? '已下发，等待主机执行…' : '▶ 翻纸完成 · 继续打第 2 趟') +
          '</button>' +
          '<button class="sc-btn sc-btn-warn" data-sc-action="flip_skip" data-sid="' + sidEsc + '" data-tid="' + (Number(af.task_id) || 0) + '" data-oid="' + (Number(af.order_id) || 0) + '" data-bid="' + escHtml(af.batch_id) + '"' + (busy ? ' disabled' : '') + '>跳过</button>' +
        '</view>' +
      '</view>';
  }

  const dupOptsHtml = SC_DUPLEX_OPTIONS.map(opt => {
    const active = duplex === opt.key ? ' opt-active' : '';
    return '<view class="sc-opt sc-opt-3' + active + '" data-sc-action="set_duplex" data-sid="' + sidEsc + '" data-val="' + opt.key + '">' + opt.label + '</view>';
  }).join('');

  const qList = Array.isArray(st.queue_preview) ? st.queue_preview : [];
  let queueHtml = '';
  if (qList.length === 0) {
    queueHtml = '<view class="sc-queue-empty">当前无待打任务</view>';
  } else {
    queueHtml = qList.map(q => {
      const tid = Number(q.task_id) || 0;
      const oid = Number(q.order_id) || 0;
      const sent = _scHasPendingCmd(st, 'start_print', 'task_id', tid);
      const modeTag = q.waiting_start ? '待开始' : (q.auto_print === false ? '人工起打' : '自动');
      const modeCls = (q.waiting_start || q.auto_print === false) ? 'sc-qtag-warn' : 'sc-qtag-info';
      return (
        '<view class="sc-queue-row">' +
          '<view class="sc-queue-info">' +
            '<view class="sc-queue-file">' + escHtml(q.file_name || '未命名文件') + '</view>' +
            '<view class="sc-queue-sub">' +
              escHtml(q.order_number || ('#' + oid)) + ' · ' + (Number(q.copies) || 1) + '份 · ' + (q.simplex ? '单面' : '双面') +
              ' <text class="sc-qtag ' + modeCls + '">' + modeTag + '</text>' +
            '</view>' +
          '</view>' +
          '<button class="sc-btn sc-btn-ok sc-btn-sm" data-sc-action="start_print" data-sid="' + sidEsc + '" data-tid="' + tid + '" data-oid="' + oid + '"' + (busy || sent ? ' disabled' : '') + '>' +
            (sent ? '已下发…' : '▶ 开始出纸') +
          '</button>' +
        '</view>'
      );
    }).join('');
  }

  return (
    '<view class="sc-card">' +
      '<view class="sc-card-head">' +
        '<view class="sc-head-left">' +
          '<view class="sc-name">' + nameEsc + '</view>' +
          '<view class="sc-sub">' + sidEsc + ' · ' + ownerEsc + '</view>' +
        '</view>' +
        '<text class="sc-badge ' + badge.cls + '">' + badge.text + '</text>' +
      '</view>' +
      flipHtml +
      '<view class="sc-action-row">' +
        '<button class="sc-btn ' + (st.claiming ? 'sc-btn-danger' : 'sc-btn-ok') + ' sc-btn-flex" data-sc-action="toggle_claim" data-sid="' + sidEsc + '" data-cur="' + (st.claiming ? '1' : '0') + '"' + (busy ? ' disabled' : '') + '>' +
          (st.claiming ? '⏹ 停止接单' : '🟢 启用接单') +
        '</button>' +
        '<button class="sc-btn ' + (st.paused ? 'sc-btn-ok' : 'sc-btn-warn') + ' sc-btn-flex" data-sc-action="toggle_pause" data-sid="' + sidEsc + '" data-cur="' + (st.paused ? '1' : '0') + '"' + (busy ? ' disabled' : '') + '>' +
          (st.paused ? '▶ 恢复接单' : '⏸ 暂停接单') +
        '</button>' +
      '</view>' +
      '<view class="sc-setting-row">' +
        '<text class="sc-setting-label">双面能力</text>' +
        '<view class="sc-toggle" data-sc-toggle="duplex" data-sid="' + sidEsc + '" data-count="3" data-idx="' + duplexIdx + '">' +
          '<view class="sc-slider sc-slider-3" style="transform:translateX(' + (duplexIdx * 100) + '%);"></view>' +
          dupOptsHtml +
        '</view>' +
      '</view>' +
      '<view class="sc-setting-row">' +
        '<text class="sc-setting-label">起打模式</text>' +
        '<view class="sc-toggle" data-sc-toggle="start" data-sid="' + sidEsc + '" data-count="2" data-idx="' + startIdx + '">' +
          '<view class="sc-slider sc-slider-2" style="transform:translateX(' + (startIdx * 100) + '%);"></view>' +
          '<view class="sc-opt sc-opt-2' + (autoStart ? ' opt-active' : '') + '" data-sc-action="set_autostart" data-sid="' + sidEsc + '" data-val="1">无人值守自动</view>' +
          '<view class="sc-opt sc-opt-2' + (!autoStart ? ' opt-active' : '') + '" data-sc-action="set_autostart" data-sid="' + sidEsc + '" data-val="0">人工点开始</view>' +
        '</view>' +
      '</view>' +
      '<view class="sc-queue-box">' +
        '<view class="sc-queue-head">待打队列（' + (Number(st.queue_depth) || 0) + ' 单）</view>' +
        queueHtml +
      '</view>' +
    '</view>'
  );
}

function renderStationConsole() {
  const statsEl = document.getElementById('scStatsText');
  const listEl = document.getElementById('scStationList');
  if (!listEl) return;

  if (statsEl) {
    const n = scState.stations.length;
    const onlineCnt = scState.stations.filter(s => s && s.online).length;
    statsEl.textContent = scState.updatedAt
      ? ('共 ' + n + ' 台主机 · ' + onlineCnt + ' 台在线 · 更新 ' + scState.updatedAt)
      : '正在同步小型打印主机状态…';
  }

  // 若滑块弹性动画正在播放，延后整树重绘以免截断过渡
  const animLeft = scState.sliderAnimUntil - Date.now();
  if (animLeft > 0 && listEl.children.length > 0 && scState.stations.length > 0) {
    if (scState.deferRenderTimer) clearTimeout(scState.deferRenderTimer);
    scState.deferRenderTimer = setTimeout(() => {
      scState.deferRenderTimer = null;
      renderStationConsole();
    }, animLeft + 24);
    return;
  }

  if (scState.loading && scState.stations.length === 0) {
    listEl.innerHTML = '<view class="sc-state">正在读取小型主机状态…</view>';
    _scResyncScroller();
    return;
  }
  if (scState.error && scState.stations.length === 0) {
    listEl.innerHTML = '<view class="sc-state sc-state-err">' + escHtml(scState.error) + '</view>';
    _scResyncScroller();
    return;
  }
  if (scState.stations.length === 0) {
    listEl.innerHTML = '<view class="sc-state">暂未发现已接入的小型打印主机</view>';
    _scResyncScroller();
    return;
  }

  listEl.innerHTML = scState.stations.map(_scRenderStationCard).join('');
  _scResyncScroller();
}

function initStationConsolePage() {
  const refBtn = document.getElementById('scRefreshBtn');
  if (refBtn && !refBtn._scBound) {
    refBtn._scBound = true;
    refBtn.addEventListener('click', () => loadStationConsoleList(false));
  }
  const listEl = document.getElementById('scStationList');
  if (listEl && !listEl._scBound) {
    listEl._scBound = true;
    listEl.addEventListener('click', ev => {
      if (Date.now() - scState.lastDragEndAt < 300) return;
      const target = ev.target && ev.target.closest ? ev.target.closest('[data-sc-action]') : null;
      if (!target || target.disabled) return;
      const act = target.getAttribute('data-sc-action');
      const sid = target.getAttribute('data-sid') || '';
      if (!sid) return;
      if (act === 'toggle_claim') scToggleClaim(sid, target.getAttribute('data-cur') === '1');
      else if (act === 'toggle_pause') scTogglePause(sid, target.getAttribute('data-cur') === '1');
      else if (act === 'set_duplex') scSetDuplex(sid, target.getAttribute('data-val') || 'none');
      else if (act === 'set_autostart') scSetAutoStart(sid, target.getAttribute('data-val') === '1');
      else if (act === 'start_print') scSendStartPrint(sid, target.getAttribute('data-tid'), target.getAttribute('data-oid'));
      else if (act === 'flip_confirm') scSendFlipConfirm(sid, target.getAttribute('data-tid'), target.getAttribute('data-oid'), target.getAttribute('data-bid'));
      else if (act === 'flip_skip') scSendFlipSkip(sid, target.getAttribute('data-tid'), target.getAttribute('data-oid'), target.getAttribute('data-bid'));
    });

    // 滑块触摸跟手拖动（对齐全站滑块体验）
    listEl.addEventListener('touchstart', ev => {
      if (scState.busyKey) return;
      const track = ev.target && ev.target.closest ? ev.target.closest('[data-sc-toggle]') : null;
      const touch = ev.touches && ev.touches[0];
      if (!track || !touch) return;
      const slider = track.querySelector('.sc-slider');
      const rect = track.getBoundingClientRect();
      if (!slider || !rect.width) return;
      const count = Number(track.getAttribute('data-count')) || 2;
      const curIdx = Number(track.getAttribute('data-idx')) || 0;
      scState.dragCtx = {
        track, slider,
        kind: track.getAttribute('data-sc-toggle'),
        sid: track.getAttribute('data-sid') || '',
        count, curIdx,
        width: rect.width,
        startX: touch.clientX,
        startY: touch.clientY,
        moved: false,
        pct: curIdx * 100,
      };
    }, { passive: true });

    listEl.addEventListener('touchmove', ev => {
      const ctx = scState.dragCtx;
      const touch = ev.touches && ev.touches[0];
      if (!ctx || !touch) return;
      const dx = touch.clientX - ctx.startX;
      const dy = touch.clientY - ctx.startY;
      if (!ctx.moved && Math.abs(dy) > Math.abs(dx) && Math.abs(dy) > 8) {
        scState.dragCtx = null;
        return;
      }
      if (Math.abs(dx) < 6) return;
      ctx.moved = true;
      ctx.slider.classList.add('dragging');
      const slotW = ctx.width / ctx.count;
      const pct = Math.max(0, Math.min((ctx.count - 1) * 100, ctx.curIdx * 100 + (dx / slotW) * 100));
      ctx.pct = pct;
      ctx.slider.style.transform = 'translateX(' + pct + '%)';
    }, { passive: true });

    const finishDrag = () => {
      const ctx = scState.dragCtx;
      scState.dragCtx = null;
      if (!ctx || !ctx.moved) return;
      scState.lastDragEndAt = Date.now();
      ctx.slider.classList.remove('dragging');
      const targetIdx = Math.max(0, Math.min(ctx.count - 1, Math.round(ctx.pct / 100)));
      if (targetIdx === ctx.curIdx) {
        void ctx.slider.offsetWidth;
        ctx.slider.style.transform = 'translateX(' + (targetIdx * 100) + '%)';
        scState.sliderAnimUntil = Date.now() + SC_SLIDER_ANIM_MS;
        return;
      }
      if (ctx.kind === 'duplex') scSetDuplex(ctx.sid, SC_DUPLEX_KEYS[targetIdx]);
      else scSetAutoStart(ctx.sid, targetIdx === 0);
    };
    listEl.addEventListener('touchend', finishDrag);
    listEl.addEventListener('touchcancel', finishDrag);
  }
}
