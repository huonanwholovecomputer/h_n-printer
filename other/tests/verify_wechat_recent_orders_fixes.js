/* eslint-disable */
/**
 * 微信小程序「全站订单台账」（原 recent-orders）升级验收（2026-12）
 *
 * 覆盖：
 *   1) 放开查看全部历史订单（去掉「最近 N 条」上限截断）+ 加载更多（onLoadMore）
 *   2) 搜索与多维筛选（q / status / date / source / reset）+ 按日分组（groupedOrders）
 *   3) 点击卡片展开文件明细 + 归属人就地切换 + 简略/详细价格复制（复用 utils/price_copy.js）
 *   4) 管理员终态订正（POST /api/admin/mobile_order_status，非终态禁用）
 *   5) 原 #2（返回只播淡入）、#3（深色气泡在遮罩内）、#4（manual_status_by 原因文案三分支）全部保持
 */
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const REPO = process.env.MP_ROOT ? path.resolve(process.env.MP_ROOT) : path.resolve(__dirname, '..', '..');
const RO_JS = path.join(REPO, 'mobile_apps', 'h_n_print', 'pages', 'recent-orders', 'recent-orders.js');
const RO_WXML = path.join(REPO, 'mobile_apps', 'h_n_print', 'pages', 'recent-orders', 'recent-orders.wxml');
const ME_JS = path.join(REPO, 'mobile_apps', 'h_n_print', 'pages', 'me', 'me.js');
const PRICE_COPY = path.join(REPO, 'mobile_apps', 'h_n_print', 'utils', 'price_copy.js');
const PAGES_MOD = path.join(REPO, 'mobile_apps', 'h_n_print', 'utils', 'pages.js');

let failures = 0;
function check(name, cond, detail) {
  if (!cond) failures++;
  console.log(`[${cond ? 'PASS' : 'FAIL'}] ${name}` + (detail ? '  -- ' + detail : ''));
}
function section(t) { console.log('\n================ ' + t + ' ================'); }

function setByPath(obj, key, val) {
  const m = key.match(/^([A-Za-z0-9_$]+)((\[\d+\]|\.[A-Za-z0-9_$]+)*)$/);
  if (!m) { obj[key] = val; return; }
  const parts = m[2].match(/\[\d+\]|\.[A-Za-z0-9_$]+/g) || [];
  if (!parts.length) { obj[m[1]] = val; return; }
  let cur = obj[m[1]];
  if (cur === undefined || cur === null) { obj[m[1]] = cur = {}; }
  for (let i = 0; i < parts.length; i++) {
    const p = parts[i];
    const isLast = i === parts.length - 1;
    const k = p[0] === '[' ? Number(p.slice(1, -1)) : p.slice(1);
    if (isLast) { cur[k] = val; return; }
    cur = cur[k];
  }
}

const PAGES_EXPORTS = (() => {
  const m = { exports: {} };
  new Function('module', 'exports', 'require', fs.readFileSync(PAGES_MOD, 'utf8'))(m, m.exports, () => ({}));
  return m.exports;
})();

const PRICE_COPY_EXPORTS = (() => {
  const m = { exports: {} };
  new Function('module', 'exports', 'require', fs.readFileSync(PRICE_COPY, 'utf8'))(m, m.exports, (dep) => {
    if (dep === './pages') return PAGES_EXPORTS;
    throw new Error('unexpected dep in price_copy: ' + dep);
  });
  return m.exports;
})();

function loadRecentPage(opts) {
  const o = opts || {};
  const src = fs.readFileSync(RO_JS, 'utf8');
  let cfg = null;
  const store = Object.assign({ token: 'tk-1', userRole: 'admin' }, o.store || {});
  const calls = { requests: [], toasts: [], clipboard: [] };
  let responder = o.responder || null;

  const sandbox = {
    console: { log() {}, warn() {}, error() {} },
    JSON, Math, Date, Object, Array, String, Number, Boolean, Error, Promise, Set, Map,
    parseInt, parseFloat, isFinite, isNaN,
    setTimeout: (fn) => { try { fn(); } catch (e) {} return 1; },
    clearTimeout() {}, setInterval() {}, clearInterval() {},
    require: (p) => {
      if (p.indexOf('utils/config') >= 0) return { CONFIG: { BASE_URL: 'https://example.test' } };
      if (p.indexOf('utils/request') >= 0) {
        return {
          request: (opt) => {
            calls.requests.push(opt);
            const r = responder && responder(opt);
            if (r) {
              if (opt.success) opt.success(r);
              if (opt.complete) opt.complete(r);
            }
          },
        };
      }
      if (p.indexOf('utils/price_copy') >= 0) return PRICE_COPY_EXPORTS;
      if (p.indexOf('back_guard') >= 0) return { leave() { return false; }, closeTopLayer() { return false; } };
      throw new Error('unexpected require: ' + p);
    },
    Component: (c) => { cfg = c; },
    Page: (c) => { cfg = c; },
    getApp: () => ({ globalData: { isDarkMode: true } }),
    wx: {
      getStorageSync: (k) => (k in store ? store[k] : ''),
      setStorageSync: (k, v) => { store[k] = v; },
      removeStorageSync: (k) => { delete store[k]; },
      showToast: (x) => calls.toasts.push(x),
      showModal() {},
      setClipboardData: (x) => { calls.clipboard.push(x.data); if (x.success) x.success(); },
      getWindowInfo: () => ({ windowWidth: 375, windowHeight: 667 }),
      getSystemInfoSync: () => ({ windowWidth: 375, windowHeight: 667 }),
      createSelectorQuery: () => ({
        select() { return this; },
        boundingClientRect() { return this; },
        exec(cb) { cb && cb([{ top: 100, bottom: 140, left: 200, right: 300, width: 100, height: 500 }]); },
      }),
      nextTick: (fn) => fn(),
    },
  };
  sandbox.global = sandbox;
  sandbox.globalThis = sandbox;
  vm.createContext(sandbox);
  vm.runInContext(src, sandbox, { filename: 'recent-orders.js' });
  const page = Object.assign({}, cfg, cfg.methods, cfg.lifetimes || {});
  page.pageLifetimes = cfg.pageLifetimes || {};
  page.data = JSON.parse(JSON.stringify(cfg.data || {}));
  page.setData = function (patch, cb) {
    Object.keys(patch || {}).forEach((k) => setByPath(this.data, k, patch[k]));
    if (cb) cb();
  };
  page.createSelectorQuery = sandbox.wx.createSelectorQuery;
  page._initScrollEngine = () => {};
  return { page, calls, store, enter() { page.attached(); } };
}

function makeOrders(page, perPage, total) {
  const rows = [];
  for (let i = 0; i < perPage; i++) {
    const idx = (page - 1) * perPage + i;
    if (idx >= total) break;
    const day = idx < 3 ? '2026-12-27' : '2026-12-26';
    rows.push({
      order_id: 1000 + idx,
      order_number: 'HN-' + (1000 + idx),
      owner: '张三',
      owner_masked: '张*',
      created_at: day + ' 10:00:00',
      file_count: 1,
      page_count: 2,
      sheet_count: 1,
      files: [{
        file_name: '合同' + idx + '.pdf',
        copies: 1,
        page_count: 2,
        total_pages: 2,
        effective_pages: 2,
        sheet_count: 1,
        total_sheets: 1,
        duplex: 'on',
        page_range: '',
        total_price: 0.4,
        status: 'sent',
      }],
      total_price: 0.4,
      status: 'sent',
      fixable: true,
      source: idx % 2 === 0 ? 'wechat' : 'local',
      received_label: '测试设备（dev-1）',
      remark: idx === 0 ? '加急装订' : '',
      is_admin_print: false,
      status_reason: '',
      manual_status_by: '',
      manual_status_at: '',
    });
  }
  if (page === 1 && rows.length > 1) {
    rows[1].status = 'canceled';
    rows[1].manual_status_by = '张管理员';
    rows[1].manual_status_at = '2026-11-01 09:00:00';
  }
  if (page === 1 && rows.length > 2) {
    rows[2].status = 'failed';
    rows[2].status_reason = '打印机断线';
  }
  if (page === 1 && rows.length > 3) {
    rows[3].status = 'printing';
    rows[3].fixable = false;
  }
  return rows;
}

function standardResponder(total) {
  return (opt) => {
    if (opt.url.indexOf('/api/pricing') >= 0) {
      return { statusCode: 200, data: { success: true, pricing: { simplex_price: 0.3, duplex_price: 0.4 } } };
    }
    if (opt.url.indexOf('/api/admin/mobile_order_status') >= 0) {
      return {
        statusCode: 200,
        data: {
          success: true,
          order_id: opt.data.order_id,
          status: opt.data.status,
          manual_status_by: '管理员A',
          manual_status_at: '2026-12-27 20:30:00',
        },
      };
    }
    if (opt.url.indexOf('/api/admin/recent_orders') >= 0) {
      return {
        statusCode: 200,
        data: {
          success: true,
          orders: makeOrders(opt.data.page, opt.data.per_page, total),
          total,
          all_total: total,
          page: opt.data.page,
          per_page: opt.data.per_page,
          total_pages: Math.ceil(total / opt.data.per_page),
          has_more: opt.data.page * opt.data.per_page < total,
          summary: { total_orders: total, revenue_sum: 12.8, abnormal_count: 2, active_count: 1 },
        },
      };
    }
    throw new Error('unexpected request: ' + opt.url);
  };
}

section('一、放开全量历史订单 + 上拉加载 + 按日分组');
{
  const h = loadRecentPage({ responder: standardResponder(25) });
  h.enter();
  const p = h.page;
  check('首屏直接拉全量列表（不再被 recent_orders_limit 截断）',
        h.calls.requests.length === 1 && h.calls.requests[0].url.indexOf('/api/admin/recent_orders') >= 0);
  check('第 1 页加载 20 条、totalOrders=25、hasMore=true',
        p.data.orders.length === 20 && p.data.totalOrders === 25 && p.data.hasMore === true,
        `${p.data.orders.length}/${p.data.totalOrders}/${p.data.hasMore}`);
  check('按日分组 groupedOrders 生效（2 组）', p.data.groupedOrders.length === 2,
        JSON.stringify(p.data.groupedOrders.map((g) => g.dateKey)));
  check('顶部速览统计同步（收益 ¥12.80 / 异常 2 / 进行中 1）',
        p.data.summaryRevenue === '12.80' && p.data.summaryAbnormal === 2 && p.data.summaryActive === 1);
  p.onLoadMore();
  check('上拉加载更多合并第 2 页 → 共 25 条、hasMore=false',
        p.data.orders.length === 25 && p.data.hasMore === false && p.data.currentPage === 2);
}

section('二、搜索筛选 + 展开明细 + 价格复制 + 终态订正');
{
  const h = loadRecentPage({ responder: standardResponder(6) });
  h.enter();
  const p = h.page;

  p.onSelectStatusFilter({ currentTarget: { dataset: { key: 'abnormal' } } });
  const lastStatusReq = h.calls.requests[h.calls.requests.length - 1];
  check('状态筛选带 status=abnormal', lastStatusReq.data.status === 'abnormal');

  p.onSelectDateFilter({ currentTarget: { dataset: { key: 'today' } } });
  const lastDateReq = h.calls.requests[h.calls.requests.length - 1];
  check('时间筛选带 date=today', lastDateReq.data.date === 'today');

  p.onSelectSourceFilter({ currentTarget: { dataset: { key: 'local' } } });
  const lastSrcReq = h.calls.requests[h.calls.requests.length - 1];
  check('来源筛选带 source=local', lastSrcReq.data.source === 'local');

  p.onSearchInput({ detail: { value: '合同0' } });
  const lastQReq = h.calls.requests[h.calls.requests.length - 1];
  check('搜索词带 q=合同0', lastQReq.data.q === '合同0');

  p.onResetFilters();
  const resetReq = h.calls.requests[h.calls.requests.length - 1];
  check('重置清空全部筛选项', !resetReq.data.q && !resetReq.data.status && !resetReq.data.date && !resetReq.data.source);

  p.onToggleOrderExpand({ currentTarget: { dataset: { id: 1000 } } });
  check('点击卡片展开 expandedId=1000', p.data.expandedId === 1000);
  p.onToggleOrderExpand({ currentTarget: { dataset: { id: 1000 } } });
  check('再点收起 expandedId=""', p.data.expandedId === '');

  p.onPriceCopy({ currentTarget: { dataset: { id: 1000 } } });
  check('简略价格复制格式正确', h.calls.clipboard[0] === 'HN-1000 — ¥0.40', h.calls.clipboard[0]);

  p.onDetailPriceCopy({ currentTarget: { dataset: { id: 1000 } } });
  check('详细价格复制复用 price_copy.js（含计费明细 + 文件名 + 💰合计）',
        /计费明细/.test(h.calls.clipboard[1] || '') && /合同0\.pdf/.test(h.calls.clipboard[1] || '') && /💰合计: ¥0\.40/.test(h.calls.clipboard[1] || ''));

  // 非终态（printing）拦截
  p.onOpenFixSheet({ currentTarget: { dataset: { id: 1003 } } });
  check('进行中订单（fixable=false）不弹出订正弹层', p.data.showFixSheet === false);

  // 终态订正
  p.onOpenFixSheet({ currentTarget: { dataset: { id: 1002 } } });
  check('终态订单弹出订正弹层', p.data.showFixSheet === true && p.data.fixTargetId === 1002);
  p.onSubmitFixStatus({ currentTarget: { dataset: { status: 'sent' } } });
  const fixed = p.data.orders.find((o) => o.order_id === 1002);
  check('订正后就地更新状态与人工留痕',
        fixed && fixed.status === 'sent' && fixed.manual_status_by === '管理员A' && p.data.showFixSheet === false);
}

section('三、原因文案三分支 + 返回只播淡入 + 深色气泡与标签平衡');
{
  const h = loadRecentPage({ responder: standardResponder(5) });
  h.enter();
  const rows = h.page.data.orders;
  const byId = (id) => rows.filter((r) => r.order_id === id)[0] || {};
  check('第一支：{标记人}在{时间}被标记为{状态}',
        byId(1001).statusReasonText === '张管理员在2026-11-01 09:00:00被标记为已取消',
        byId(1001).statusReasonText);
  check('第二支：后端 status_reason', byId(1002).statusReasonText === '打印机断线');
  check('第三支：兜底文案', byId(1000).statusReasonText === '该订单未提供具体原因');

  const meNoComment = fs.readFileSync(ME_JS, 'utf8').replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:'"\\])\/\/[^\n]*/g, '$1');
  check('入口 onOpenRecentOrders 仍走 _navigateWithAnimation（返回纯淡入）',
        /onOpenRecentOrders\s*\([^)]*\)\s*\{[\s\S]{0,400}_navigateWithAnimation\(\s*'\/pages\/recent-orders\/recent-orders'\s*\)/.test(meNoComment));

  const bare = fs.readFileSync(RO_WXML, 'utf8').replace(/<!--[\s\S]*?-->/g, '');
  check('原因气泡是 .theme-dark 遮罩子节点',
        /class="ro-pop-mask \{\{isDarkMode \? 'theme-dark' : ''\}\}"/.test(bare)
        && bare.indexOf('class="ro-pop ') > bare.indexOf('class="ro-pop-mask'));
  const tagRe = /<(\/?)([a-zA-Z][\w-]*)((?:[^>"']|"[^"]*"|'[^']*')*?)(\/?)>/g;
  const stack = [];
  let ok = true;
  let m;
  while ((m = tagRe.exec(bare))) {
    if (m[4] === '/') continue;
    if (m[1] === '/') {
      if (stack.pop() !== m[2]) { ok = false; break; }
    } else {
      stack.push(m[2]);
    }
  }
  check('WXML 标签闭合平衡', ok && stack.length === 0, 'unclosed=' + stack.join(','));
}

console.log('\n====================================================');
console.log(failures === 0 ? '「全站订单台账（小程序）」验收: 全部通过 ✅' : `「全站订单台账（小程序）」验收: ${failures} 项失败 ❌`);
process.exit(failures === 0 ? 0 : 1);
