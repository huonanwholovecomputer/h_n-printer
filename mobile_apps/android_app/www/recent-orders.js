/* ============================================================
   全站订单台账（管理员）—— 独立子视图（2026-12 升级，与小程序同源）
   ------------------------------------------------------------
   放开查看全部历史订单（去掉最近 N 条截断），支持：
     · 顶部紧凑速览条（命中单数 / 收益 / 进行中 & 异常快捷筛选）
     · 搜索（订单号 / 文件名 / 归属人 / 备注）+ 状态 / 时间 / 来源筛选胶囊
     · 按日分组（今天 / 昨天 / MM-DD）+ 上拉加载更多
     · 点击卡片就地平滑展开文件明细、接单设备、附加服务、备注与人工订正留痕
     · 管理员快捷操作：复制价格 / 复制详细价格（复用 me.js 唯一口径）/ 终态状态订正
       （POST /api/admin/mobile_order_status，硬规矩 6：仅开放终态）
   ============================================================ */

const RO_PER_PAGE = 20;
const RO_FIXABLE_STATUSES = ['sent', 'failed', 'abandoned', 'canceled', 'rejected', 'timeout'];
const RO_STATUS_TABS = [
  { key: 'all', label: '全部' },
  { key: 'active', label: '进行中' },
  { key: 'abnormal', label: '异常' },
  { key: 'sent', label: '已完成' },
];
const RO_DATE_TABS = [
  { key: 'all', label: '全部时间' },
  { key: 'today', label: '今日' },
  { key: '7d', label: '近7天' },
  { key: 'month', label: '本月' },
];
const RO_SOURCE_TABS = [
  { key: 'all', label: '全部来源' },
  { key: 'cloud', label: '云端' },
  { key: 'local', label: '本地' },
];

const roState = {
  orders: [],
  page: 1,
  perPage: RO_PER_PAGE,
  total: 0,
  allTotal: 0,
  totalPages: 0,
  hasMore: false,
  loading: false,
  loadingMore: false,
  loaded: false,
  noPermission: false,
  q: '',
  status: 'all',
  date: 'all',
  source: 'all',
  expandedId: '',
  unmasked: {},
  summary: { total_orders: 0, revenue_sum: 0, abnormal_count: 0, active_count: 0 },
  reqSeq: 0,
  fixSaving: false,
};

let _roSearchTimer = null;
let _roSheetEl = null;

function roHasActiveFilter() {
  return !!(
    (roState.q && roState.q.trim()) ||
    roState.status !== 'all' ||
    roState.date !== 'all' ||
    roState.source !== 'all'
  );
}

function roMoney(n) {
  return (Math.round((Number(n) || 0) * 100) / 100).toFixed(2);
}

function roTodayStr(offsetDays) {
  const d = new Date();
  if (offsetDays) d.setDate(d.getDate() + offsetDays);
  return d.getFullYear() + '-' + String(d.getMonth() + 1).padStart(2, '0') + '-' + String(d.getDate()).padStart(2, '0');
}

function roDateKey(v) {
  const m = String(v == null ? '' : v).trim().match(/^(\d{4}-\d{2}-\d{2})/);
  return m ? m[1] : '未知日期';
}

function roDateLabel(key) {
  if (!key || key === '未知日期') return '未知日期';
  const today = roTodayStr(0);
  if (key === today) return '今天 · ' + key.slice(5);
  if (key === roTodayStr(-1)) return '昨天 · ' + key.slice(5);
  if (key.slice(0, 4) === today.slice(0, 4)) return key.slice(5);
  return key;
}

function roShortTime(v) {
  const s = String(v == null ? '' : v).trim();
  const m = s.match(/^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})/);
  return m ? m[2] + '-' + m[3] + ' ' + m[4] + ':' + m[5] : s;
}

function roTimeHM(v) {
  const m = String(v == null ? '' : v).trim().match(/^\d{4}-\d{2}-\d{2}[T ](\d{2}):(\d{2})/);
  return m ? (m[1] + ':' + m[2]) : String(v || '');
}

function roShortDevice(lbl) {
  const s = String(lbl || '').trim();
  if (!s) return '';
  const idx = s.indexOf('（');
  const base = idx > 0 ? s.slice(0, idx).trim() : s;
  return base.length > 14 ? base.slice(0, 14) + '…' : base;
}

function roDecorate(o) {
  const src = o || {};
  const total = Math.round((Number(src.total_price) || 0) * 100) / 100;
  const files = (src.files || []).map(f => {
    const fCopies = Number(f.copies) || 1;
    const fPages = Number(f.total_pages != null ? f.total_pages : f.page_count) || 0;
    const fSheets = Number(f.total_sheets != null ? f.total_sheets : f.sheet_count) || 0;
    const fDup = f.duplex === 'on' ? '双面' : '单面';
    const parts = [fCopies + '份', fDup, fPages + '页'];
    if (fSheets > 0) parts.push(fSheets + '张');
    if (f.page_range) parts.push('范围:' + f.page_range);
    const fst = f.status || '';
    return Object.assign({}, f, {
      priceDisplay: roMoney(f.total_price),
      metaText: parts.join(' · '),
      statusText: (fst && fst !== src.status) ? (ORDER_STATUS_MAP[fst] || fst) : '',
    });
  });
  const fileCount = Number(src.file_count) || files.length || 0;
  const pageCount = Number(src.page_count) || 0;
  const sheetCount = Number(src.sheet_count) || 0;
  const firstFile = files[0] ? files[0].file_name : '';
  const fileSummary = firstFile
    ? (files.length > 1 ? firstFile + ' 等 ' + files.length + ' 份' : firstFile)
    : (fileCount + ' 份文件');
  const statParts = [pageCount + ' 页'];
  if (sheetCount > 0) statParts.push(sheetCount + ' 张');
  const svc = [];
  if (Number(src.delivery_enabled)) svc.push('派送' + (src.delivery_location ? '（' + src.delivery_location + '）' : ''));
  if (Number(src.urgency_price) > 0 || (src.urgency && src.urgency !== 'normal')) svc.push('加急');
  if (Number(src.cover_page)) svc.push('封面');

  const isLocal = src.source === 'local';
  const status = src.status || '';
  const fixable = typeof src.fixable === 'boolean'
    ? src.fixable
    : (RO_FIXABLE_STATUSES.indexOf(status) >= 0);

  return Object.assign({}, src, {
    id: src.order_id,
    total_price: total,
    priceDisplay: total.toFixed(2),
    price_pending: !!src.price_pending,
    owner: src.owner || src.owner_masked || '—',
    ownerText: src.owner_masked || src.owner || '—',
    dateKey: roDateKey(src.created_at),
    timeShort: roShortTime(src.created_at),
    timeHM: roTimeHM(src.created_at),
    files,
    fileSummary,
    statText: statParts.join(' · '),
    isLocal,
    sourceLabel: isLocal ? '本地' : '云端',
    receivedShort: roShortDevice(src.received_label),
    serviceText: svc.join(' · '),
    fixable,
  });
}

function openRecentOrdersView() {
  if (typeof closeStatusReasonPop === 'function') closeStatusReasonPop();
  if (typeof closePricePop === 'function') closePricePop();
  closeRoSheetsIfOpen();
  roState.orders = [];
  roState.page = 1;
  roState.perPage = RO_PER_PAGE;
  roState.total = 0;
  roState.allTotal = 0;
  roState.totalPages = 0;
  roState.hasMore = false;
  roState.loading = false;
  roState.loadingMore = false;
  roState.loaded = false;
  roState.q = '';
  roState.status = 'all';
  roState.date = 'all';
  roState.source = 'all';
  roState.expandedId = '';
  roState.unmasked = {};
  roState.summary = { total_orders: 0, revenue_sum: 0, abnormal_count: 0, active_count: 0 };
  const role = state.role;
  roState.noPermission = !(role === 'admin' || role === 'super_admin');
  const noPerm = document.getElementById('roNoPermission');
  const section = document.getElementById('roSection');
  if (noPerm) noPerm.style.display = roState.noPermission ? '' : 'none';
  if (section) section.style.display = roState.noPermission ? 'none' : '';
  const inp = document.getElementById('roSearchInput');
  if (inp) inp.value = '';
  const clr = document.getElementById('roSearchClear');
  if (clr) clr.style.display = 'none';
  const list = document.getElementById('roList');
  if (list) list.innerHTML = '';
  const sum = document.getElementById('roSummary');
  if (sum) sum.style.display = 'none';
  const lm = document.getElementById('roLoadMoreWrap');
  if (lm) lm.style.display = 'none';
  const end = document.getElementById('roEndHint');
  if (end) end.style.display = 'none';
  renderRoFilters();
  showView('view-recent-orders', '全站订单');
  if (!roState.noPermission) loadRecentOrdersView({ reset: true });
}

function _roQueryString(page) {
  const qs = ['page=' + page, 'per_page=' + roState.perPage];
  const q = (roState.q || '').trim();
  if (q) qs.push('q=' + encodeURIComponent(q));
  if (roState.status && roState.status !== 'all') qs.push('status=' + encodeURIComponent(roState.status));
  if (roState.date && roState.date !== 'all') qs.push('date=' + encodeURIComponent(roState.date));
  if (roState.source && roState.source !== 'all') qs.push('source=' + encodeURIComponent(roState.source));
  return '/api/admin/recent_orders?' + qs.join('&');
}

async function loadRecentOrdersView(opts) {
  const o = typeof opts === 'boolean' ? { reset: true, silent: opts } : (opts || { reset: true });
  const reset = o.reset !== false;
  const silent = !!o.silent;
  const list = document.getElementById('roList');
  if (!reset && (roState.loadingMore || roState.loading || !roState.hasMore)) return;

  const seq = ++roState.reqSeq;
  const reqPage = reset ? 1 : (roState.page + 1);
  if (reset) {
    roState.loading = true;
    roState.loadingMore = false;
    if (!silent && list) {
      list.innerHTML = '<view class="status-box"><text class="status-text">加载中...</text></view>';
    }
  } else {
    roState.loadingMore = true;
    renderRoFooter();
  }

  try {
    const r = await api(_roQueryString(reqPage));
    if (seq !== roState.reqSeq) return;
    if (r.status === 200 && r.data && r.data.success) {
      const d = r.data;
      const incoming = (d.orders || []).map(roDecorate);
      const rawTotal = Number(d.total);
      const total = isFinite(rawTotal) && rawTotal >= 0 ? rawTotal : incoming.length;
      const rawAll = Number(d.all_total);
      const allTotal = isFinite(rawAll) && rawAll >= 0 ? rawAll : total;
      const totalPages = Math.max(1, Math.ceil(total / roState.perPage));
      const merged = reset ? incoming : _roMergeOrders(roState.orders, incoming);

      roState.orders = merged;
      roState.page = reqPage;
      roState.total = total;
      roState.allTotal = allTotal;
      roState.totalPages = totalPages;
      roState.hasMore = reqPage < totalPages && merged.length < total;
      roState.summary = d.summary || { total_orders: total, revenue_sum: 0, abnormal_count: 0, active_count: 0 };
      roState.loaded = true;
      roState.loading = false;
      roState.loadingMore = false;
      meState.recentOrderRows = roState.orders;
      renderRecentOrdersView();
      return;
    } else if (reset && !silent && list) {
      list.innerHTML = '<view class="status-box"><text class="status-text">'
        + escHtml((r.data && r.data.message) || '加载失败') + '</text></view>';
    }
  } catch (e) {
    if (seq !== roState.reqSeq) return;
    if (reset && !silent && list) {
      list.innerHTML = '<view class="status-box"><text class="status-text">网络错误</text></view>';
    } else if (!reset && typeof showToast === 'function') {
      showToast('加载更多失败');
    }
  }
  roState.loading = false;
  roState.loadingMore = false;
  meState.recentOrderRows = roState.orders;
  renderRoFooter();
  measureAll(150);
}

function _roMergeOrders(prev, incoming) {
  const seen = {};
  const out = [];
  (prev || []).forEach(o => { const k = String(o.order_id); if (!seen[k]) { seen[k] = 1; out.push(o); } });
  (incoming || []).forEach(o => { const k = String(o.order_id); if (!seen[k]) { seen[k] = 1; out.push(o); } });
  return out;
}

function renderRoFilters() {
  const box = document.getElementById('roFilters');
  if (!box) return;
  const pill = (group, item, cur) =>
    `<view class="ro-pill ${cur === item.key ? 'is-on' : ''}" data-ro-filter="${group}" data-key="${item.key}">${escHtml(item.label)}</view>`;
  let h = '<view class="ro-filter-row">';
  h += RO_STATUS_TABS.map(it => pill('status', it, roState.status)).join('');
  h += '<view class="ro-pill-divider"></view>';
  h += RO_DATE_TABS.map(it => pill('date', it, roState.date)).join('');
  h += '<view class="ro-pill-divider"></view>';
  h += RO_SOURCE_TABS.map(it => pill('source', it, roState.source)).join('');
  if (roHasActiveFilter()) h += '<view class="ro-pill ro-pill-reset" data-ro-reset="1">重置</view>';
  h += '</view>';
  box.innerHTML = h;
}

function renderRoSummary() {
  const bar = document.getElementById('roSummary');
  const items = document.getElementById('roSummaryText');
  if (!bar || !items) return;
  if (!roState.loaded) { bar.style.display = 'none'; return; }
  bar.style.display = '';
  const s = roState.summary || {};
  const rev = roMoney(s.revenue_sum || 0);
  const act = Number(s.active_count) || 0;
  const abn = Number(s.abnormal_count) || 0;
  let h = `<view class="ro-kpi-chip"><text class="ro-kpi-val">${roState.total}</text><text class="ro-kpi-lbl">单</text></view>`;
  h += '<view class="ro-kpi-sep"></view>';
  h += `<view class="ro-kpi-chip"><text class="ro-kpi-val ro-kpi-money">¥${rev}</text><text class="ro-kpi-lbl">收益</text></view>`;
  if (act > 0) {
    h += `<view class="ro-kpi-badge ro-kpi-active ${roState.status === 'active' ? 'is-on' : ''}" data-ro-qstatus="active">进行中 ${act}</view>`;
  }
  if (abn > 0) {
    h += `<view class="ro-kpi-badge ro-kpi-abnormal ${roState.status === 'abnormal' ? 'is-on' : ''}" data-ro-qstatus="abnormal">异常 ${abn}</view>`;
  }
  items.innerHTML = h;
}

function roDetailHTML(o) {
  const filesHtml = (o.files || []).map(f => {
    const stTag = f.statusText ? `<text class="ro-file-st ${orderStatusClass(f.status)}">${escHtml(f.statusText)}</text>` : '';
    const reasonHtml = f.reject_reason ? `<text class="ro-file-reason">原因：${escHtml(f.reject_reason)}</text>` : '';
    return `<view class="ro-file-item">
      <view class="ro-file-top">
        <text class="ro-file-name">${escHtml(f.file_name || '未命名文件')}</text>
        ${stTag}
      </view>
      <view class="ro-file-sub">
        <text class="ro-file-meta">${escHtml(f.metaText || '')}</text>
        <text class="ro-file-price">${f.is_free ? '免费' : ('¥' + escHtml(f.priceDisplay || '0.00'))}</text>
      </view>
      ${reasonHtml}
    </view>`;
  }).join('');

  const infoRows = [];
  infoRows.push(['下单时间', o.created_at || '—']);
  if (o.received_label) infoRows.push(['接单设备', o.received_label]);
  if (o.serviceText) infoRows.push(['附加服务', o.serviceText]);
  if (o.remark) infoRows.push(['订单备注', o.remark]);
  if (o.manual_status_by) {
    const reasonTxt = typeof orderStatusReasonText === 'function' ? orderStatusReasonText(o) : (o.manual_status_by + ' 已订正');
    infoRows.push(['人工订正', reasonTxt]);
  }
  const infoHtml = infoRows.map(r =>
    `<view class="ro-info-row"><text class="ro-info-k">${escHtml(r[0])}</text><text class="ro-info-v">${escHtml(r[1])}</text></view>`
  ).join('');

  const oid = escHtml(String(o.order_id));
  const priceActs = o.price_pending ? '' : (
    `<view class="ro-act-btn" data-ro-act="copy-simple" data-oid="${oid}">复制价格</view>` +
    `<view class="ro-act-btn" data-ro-act="copy-detail" data-oid="${oid}">详细价格</view>`
  );
  const fixAct = o.fixable
    ? `<view class="ro-act-btn is-pri" data-ro-act="fix-status" data-oid="${oid}">订正状态</view>`
    : `<view class="ro-act-btn is-disabled" data-ro-act="fix-disabled" data-oid="${oid}">进行中不可订正</view>`;

  return `<view class="ro-detail-divider"></view>
    <view class="ro-detail-sec-title">文件明细（${(o.files || []).length}）</view>
    <view class="ro-files">${filesHtml}</view>
    <view class="ro-info-grid">${infoHtml}</view>
    <view class="ro-actions">${priceActs}${fixAct}</view>`;
}

function roRowHTML(o) {
  const oid = escHtml(String(o.order_id));
  const isOpen = String(roState.expandedId) === String(o.order_id);
  const stLabel = ORDER_STATUS_MAP[o.status] || o.status || '';
  const statusCls = orderStatusClass(o.status);
  const tappable = typeof isReasonStatus === 'function' && isReasonStatus(o.status);
  const statusHtml = !stLabel ? '' : (tappable
    ? `<text class="order-status ${statusCls} status-reason-tap" data-ro-status="${oid}">${escHtml(stLabel)} ⓘ</text>`
    : `<text class="order-status ${statusCls}">${escHtml(stLabel)}</text>`);
  const ownerShown = roState.unmasked[String(o.order_id)] ? o.owner : o.ownerText;
  const priceHtml = o.price_pending
    ? '<text class="ro-price-pending">待定</text>'
    : `<text class="ro-price-tap" data-ro-price="${oid}">¥${o.priceDisplay}</text>`;
  const deviceHtml = o.receivedShort ? `<text class="ro-device">🖨 ${escHtml(o.receivedShort)}</text>` : '';

  return `<view class="ro-row ${isOpen ? 'is-expanded' : ''}" data-ro-card="${oid}">
      <view class="ro-row-line1">
        <text class="ro-order-no">${escHtml(o.order_number || ('#' + o.order_id))}</text>
        <text class="ro-src-badge ${o.isLocal ? 'is-local' : 'is-cloud'}">${escHtml(o.sourceLabel)}</text>
        ${o.is_admin_print ? '<text class="ro-self-badge">自打</text>' : ''}
        ${statusHtml}
      </view>
      <view class="ro-row-line2">
        <view class="ro-meta-left">
          <text class="ro-owner" data-ro-owner="${oid}">👤 ${escHtml(ownerShown)}</text>
          ${deviceHtml}
        </view>
        <text class="ro-time">${escHtml(o.timeHM)}</text>
      </view>
      <view class="ro-row-line3">
        <view class="ro-stat-wrap">
          <text class="ro-file-lead">${escHtml(o.fileSummary)}</text>
          <text class="ro-stat">${escHtml(o.statText)}</text>
        </view>
        <view class="ro-right-wrap">
          ${priceHtml}
          <text class="ro-chevron ${isOpen ? 'is-open' : ''}">⌄</text>
        </view>
      </view>
      <view class="ro-detail-grid ${isOpen ? 'is-open' : ''}" data-ro-detail="${oid}">
        <view class="ro-detail-inner">${isOpen ? roDetailHTML(o) : ''}</view>
      </view>
    </view>`;
}

function renderRoFooter() {
  const lmWrap = document.getElementById('roLoadMoreWrap');
  const lmBtn = document.getElementById('roLoadMoreBtn');
  const end = document.getElementById('roEndHint');
  const endTxt = document.getElementById('roEndHintText');
  if (!roState.orders.length) {
    if (lmWrap) lmWrap.style.display = 'none';
    if (end) end.style.display = 'none';
    return;
  }
  if (roState.loadingMore) {
    if (lmWrap) lmWrap.style.display = '';
    if (lmBtn) lmBtn.textContent = '正在加载更多…';
    if (end) end.style.display = 'none';
  } else if (roState.hasMore) {
    if (lmWrap) lmWrap.style.display = '';
    if (lmBtn) lmBtn.textContent = '加载更多（已显示 ' + roState.orders.length + ' / ' + roState.total + ' 条）';
    if (end) end.style.display = 'none';
  } else {
    if (lmWrap) lmWrap.style.display = 'none';
    if (end) end.style.display = '';
    if (endTxt) endTxt.textContent = '— 已显示全部 ' + roState.total + ' 条订单 —';
  }
}

function renderRecentOrdersView() {
  renderRoSummary();
  renderRoFilters();
  const list = document.getElementById('roList');
  if (!list) return;
  if (!roState.orders.length) {
    const filtered = roHasActiveFilter();
    list.innerHTML = `
      <view class="empty-state">
        <view class="empty-illustration"><text class="empty-icon">🗂</text></view>
        <text class="empty-title">${filtered ? '没有匹配的订单' : '还没有订单'}</text>
        <text class="empty-desc">${filtered ? '试试切换筛选条件或清空搜索词。' : '全站云端与本地打印订单会按时间倒序展示在这里。'}</text>
        ${filtered ? '<view class="ro-empty-reset" data-ro-reset="1">清空筛选</view>' : ''}
      </view>`;
  } else {
    const groups = [];
    const map = {};
    roState.orders.forEach(o => {
      const dk = o.dateKey || roDateKey(o.created_at);
      if (!map[dk]) { map[dk] = { key: dk, label: roDateLabel(dk), items: [] }; groups.push(map[dk]); }
      map[dk].items.push(o);
    });
    list.innerHTML = groups.map(g =>
      `<view class="ro-date-head"><text class="ro-date-label">${escHtml(g.label)}</text><text class="ro-date-count">${g.items.length} 单</text></view>` +
      g.items.map(roRowHTML).join('')
    ).join('');
  }
  renderRoFooter();
  measureAll(150);
}

function _roFindOrder(orderId) {
  const k = String(orderId);
  return (roState.orders || []).find(o => String(o.order_id) === k) || null;
}

function roToggleExpand(orderId) {
  const prevId = String(roState.expandedId || '');
  const nextId = prevId === String(orderId) ? '' : String(orderId);
  roState.expandedId = nextId;

  // 就地切 class + grid 0fr↔1fr 过渡，不整表重建
  const list = document.getElementById('roList');
  if (!list) return;
  if (prevId) {
    const prevCard = list.querySelector('[data-ro-card="' + prevId + '"]');
    if (prevCard) {
      prevCard.classList.remove('is-expanded');
      const chev = prevCard.querySelector('.ro-chevron');
      if (chev) chev.classList.remove('is-open');
      const dg = prevCard.querySelector('[data-ro-detail]');
      if (dg) dg.classList.remove('is-open');
    }
  }
  if (nextId) {
    const curCard = list.querySelector('[data-ro-card="' + nextId + '"]');
    const o = _roFindOrder(nextId);
    if (curCard && o) {
      const dg = curCard.querySelector('[data-ro-detail]');
      const inner = dg ? dg.querySelector('.ro-detail-inner') : null;
      if (inner && !inner.innerHTML) inner.innerHTML = roDetailHTML(o);
      curCard.classList.add('is-expanded');
      const chev = curCard.querySelector('.ro-chevron');
      if (chev) chev.classList.add('is-open');
      if (dg) { void dg.offsetWidth; dg.classList.add('is-open'); }
    }
  }
  setTimeout(() => measureAll(80), 260);
}

function roOwnerTap(orderId, el) {
  const k = String(orderId);
  const o = _roFindOrder(k);
  if (!o) return;
  roState.unmasked[k] = !roState.unmasked[k];
  if (el) el.textContent = '👤 ' + (roState.unmasked[k] ? o.owner : o.ownerText);
}

function roCopySimple(orderId) {
  const o = _roFindOrder(orderId);
  if (!o || o.price_pending) return;
  const text = typeof buildPriceSimpleText === 'function' ? buildPriceSimpleText(o) : ('¥' + o.priceDisplay);
  copyText(text, '已复制价格');
}

function roCopyDetail(orderId) {
  const o = _roFindOrder(orderId);
  if (!o || o.price_pending) return;
  if (typeof getPriceRules === 'function' && typeof buildPriceDetailText === 'function') {
    getPriceRules().then(rules => {
      copyText(buildPriceDetailText(o, rules), '已复制详细价格');
    });
  } else if (typeof buildPriceDetailText === 'function') {
    copyText(buildPriceDetailText(o, null), '已复制详细价格');
  } else {
    roCopySimple(orderId);
  }
}

function closeRoSheetsIfOpen() {
  if (_roSheetEl && _roSheetEl.parentNode) _roSheetEl.parentNode.removeChild(_roSheetEl);
  _roSheetEl = null;
}

function roOpenPriceSheet(orderId) {
  const o = _roFindOrder(orderId);
  if (!o || o.price_pending) return;
  closeRoSheetsIfOpen();
  const mask = document.createElement('div');
  mask.className = 'ro-sheet-mask' + (document.documentElement.classList.contains('theme-dark') || document.body.classList.contains('theme-dark') ? ' theme-dark' : '');
  const preview = typeof buildPriceSimpleText === 'function' ? buildPriceSimpleText(o) : ('¥' + o.priceDisplay);
  mask.innerHTML =
    '<div class="ro-sheet">' +
      '<div class="ro-sheet-head">' +
        '<div class="ro-sheet-title">' + escHtml((o.order_number || ('订单 #' + o.order_id)) + ' · ¥' + o.priceDisplay) + '</div>' +
        '<div class="ro-sheet-sub">选择复制格式（与本地打印工具一致）</div>' +
      '</div>' +
      '<div class="ro-sheet-opt" data-sheet-act="simple">' +
        '<div class="ro-sheet-opt-title">复制价格</div>' +
        '<div class="ro-sheet-opt-desc">' + escHtml(preview) + '</div>' +
      '</div>' +
      '<div class="ro-sheet-opt" data-sheet-act="detail">' +
        '<div class="ro-sheet-opt-title">复制详细价格</div>' +
        '<div class="ro-sheet-opt-desc">含逐文件份数、单双面、算式与合计</div>' +
      '</div>' +
      '<div class="ro-sheet-cancel" data-sheet-act="cancel">取消</div>' +
    '</div>';
  mask.addEventListener('click', (e) => {
    const act = e.target.closest('[data-sheet-act]');
    if (!act) {
      if (e.target === mask) closeRoSheetsIfOpen();
      return;
    }
    const k = act.dataset.sheetAct;
    closeRoSheetsIfOpen();
    if (k === 'simple') roCopySimple(o.order_id);
    else if (k === 'detail') roCopyDetail(o.order_id);
  });
  document.body.appendChild(mask);
  _roSheetEl = mask;
}

function roOpenFixSheet(orderId) {
  const o = _roFindOrder(orderId);
  if (!o) return;
  if (!o.fixable) {
    if (typeof showToast === 'function') showToast('进行中订单不可订正，请等终态');
    return;
  }
  closeRoSheetsIfOpen();
  const mask = document.createElement('div');
  mask.className = 'ro-sheet-mask' + (document.documentElement.classList.contains('theme-dark') || document.body.classList.contains('theme-dark') ? ' theme-dark' : '');
  const grid = RO_FIXABLE_STATUSES.map(st => {
    const cur = o.status === st;
    const lbl = ORDER_STATUS_MAP[st] || st;
    const cls = orderStatusClass(st);
    return `<div class="ro-fix-item ${cur ? 'is-current' : ''}" data-fix-st="${st}">` +
      `<span class="order-status ${cls}">${escHtml(lbl)}</span>` +
      (cur ? '<span class="ro-fix-cur">当前</span>' : '') +
      '</div>';
  }).join('');
  mask.innerHTML =
    '<div class="ro-sheet">' +
      '<div class="ro-sheet-head">' +
        '<div class="ro-sheet-title">订正订单状态 · ' + escHtml(o.order_number || ('#' + o.order_id)) + '</div>' +
        '<div class="ro-sheet-sub">仅允许终态之间订正；订正会同步写入子任务并记录操作人</div>' +
      '</div>' +
      '<div class="ro-fix-grid">' + grid + '</div>' +
      '<div class="ro-sheet-cancel" data-fix-cancel="1">取消</div>' +
    '</div>';
  mask.addEventListener('click', (e) => {
    if (e.target === mask || e.target.closest('[data-fix-cancel]')) {
      if (!roState.fixSaving) closeRoSheetsIfOpen();
      return;
    }
    const item = e.target.closest('[data-fix-st]');
    if (!item || roState.fixSaving) return;
    roSubmitFixStatus(o.order_id, item.dataset.fixSt);
  });
  document.body.appendChild(mask);
  _roSheetEl = mask;
}

async function roSubmitFixStatus(orderId, newStatus) {
  const o = _roFindOrder(orderId);
  if (!o) return;
  if (o.status === newStatus) { closeRoSheetsIfOpen(); return; }
  roState.fixSaving = true;
  try {
    const r = await api('/api/admin/mobile_order_status', {
      method: 'POST',
      body: JSON.stringify({ order_id: o.order_id, status: newStatus }),
    });
    if (r.status === 200 && r.data && r.data.success) {
      o.status = newStatus;
      o.manual_status_by = r.data.manual_status_by || '';
      o.manual_status_at = r.data.manual_status_at || '';
      o.files = (o.files || []).map(f => Object.assign({}, f, { status: newStatus, statusText: '' }));
      closeRoSheetsIfOpen();
      renderRecentOrdersView();
      if (typeof showToast === 'function') showToast('已订正为' + (ORDER_STATUS_MAP[newStatus] || newStatus));
    } else if (typeof showToast === 'function') {
      showToast((r.data && r.data.message) || '订正失败');
    }
  } catch (e) {
    if (typeof showToast === 'function') showToast('网络错误，订正失败');
  }
  roState.fixSaving = false;
}

function roScrollToTop() {
  const engine = scrollEngines && scrollEngines.recentOrders;
  if (!engine) return;
  engine.measure();
  if (engine.maxY <= 0 || engine.y <= 2) return;
  engine.scrollTo(0, 220);
}

function roResetFilters() {
  if (_roSearchTimer) { clearTimeout(_roSearchTimer); _roSearchTimer = null; }
  roState.q = '';
  roState.status = 'all';
  roState.date = 'all';
  roState.source = 'all';
  roState.expandedId = '';
  const inp = document.getElementById('roSearchInput');
  if (inp) inp.value = '';
  const clr = document.getElementById('roSearchClear');
  if (clr) clr.style.display = 'none';
  loadRecentOrdersView({ reset: true });
  roScrollToTop();
}

/* 兼容 app.js 退出子视图/切 tab 时的清理调用 */
function closeRoPageSizePickerIfOpen() {
  closeRoSheetsIfOpen();
}

let _roBound = false;
function initRecentOrdersView() {
  if (_roBound) return;
  _roBound = true;

  const refresh = document.getElementById('roRefresh');
  if (refresh) refresh.addEventListener('click', () => loadRecentOrdersView({ reset: true }));

  const lmBtn = document.getElementById('roLoadMoreBtn');
  if (lmBtn) lmBtn.addEventListener('click', () => loadRecentOrdersView({ reset: false }));

  const inp = document.getElementById('roSearchInput');
  const clr = document.getElementById('roSearchClear');
  if (inp) {
    inp.addEventListener('input', () => {
      roState.q = inp.value || '';
      if (clr) clr.style.display = roState.q ? '' : 'none';
      if (_roSearchTimer) clearTimeout(_roSearchTimer);
      _roSearchTimer = setTimeout(() => {
        _roSearchTimer = null;
        loadRecentOrdersView({ reset: true });
      }, 320);
    });
    inp.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        if (_roSearchTimer) { clearTimeout(_roSearchTimer); _roSearchTimer = null; }
        loadRecentOrdersView({ reset: true });
      }
    });
  }
  if (clr) {
    clr.addEventListener('click', () => {
      if (_roSearchTimer) { clearTimeout(_roSearchTimer); _roSearchTimer = null; }
      roState.q = '';
      if (inp) inp.value = '';
      clr.style.display = 'none';
      loadRecentOrdersView({ reset: true });
    });
  }

  const sum = document.getElementById('roSummaryText');
  if (sum) {
    sum.addEventListener('click', (e) => {
      const b = e.target.closest('[data-ro-qstatus]');
      if (!b) return;
      const st = b.dataset.roQstatus;
      roState.status = roState.status === st ? 'all' : st;
      roState.expandedId = '';
      loadRecentOrdersView({ reset: true });
      roScrollToTop();
    });
  }

  const filters = document.getElementById('roFilters');
  if (filters) {
    filters.addEventListener('click', (e) => {
      if (e.target.closest('[data-ro-reset]')) { roResetFilters(); return; }
      const p = e.target.closest('[data-ro-filter]');
      if (!p) return;
      const grp = p.dataset.roFilter;
      const k = p.dataset.key;
      if (roState[grp] === k) return;
      roState[grp] = k;
      roState.expandedId = '';
      loadRecentOrdersView({ reset: true });
      roScrollToTop();
    });
  }

  const list = document.getElementById('roList');
  if (list) {
    list.addEventListener('click', (e) => {
      if (e.target.closest('[data-ro-reset]')) { roResetFilters(); return; }
      const actEl = e.target.closest('[data-ro-act]');
      if (actEl) {
        e.stopPropagation();
        const act = actEl.dataset.roAct;
        const oid = actEl.dataset.oid;
        if (act === 'copy-simple') roCopySimple(oid);
        else if (act === 'copy-detail') roCopyDetail(oid);
        else if (act === 'fix-status') roOpenFixSheet(oid);
        else if (act === 'fix-disabled' && typeof showToast === 'function') showToast('进行中订单不可订正，请等终态');
        return;
      }
      const priceEl = e.target.closest('[data-ro-price]');
      if (priceEl) { e.stopPropagation(); roOpenPriceSheet(priceEl.dataset.roPrice); return; }
      const statusEl = e.target.closest('[data-ro-status]');
      if (statusEl) { e.stopPropagation(); openStatusReasonPop(statusEl, statusEl.dataset.roStatus); return; }
      const ownerEl = e.target.closest('[data-ro-owner]');
      if (ownerEl) { e.stopPropagation(); roOwnerTap(ownerEl.dataset.roOwner, ownerEl); return; }
      if (e.target.closest('[data-ro-detail]')) return;
      const cardEl = e.target.closest('[data-ro-card]');
      if (cardEl) roToggleExpand(cardEl.dataset.roCard);
    });
  }
}
