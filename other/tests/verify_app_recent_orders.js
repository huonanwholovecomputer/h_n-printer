/* eslint-disable */
/**
 * APP「全站订单台账」（原最近订单）验收（2026-12 升级）
 */
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const REPO = path.resolve(__dirname, '..', '..');
const APP_WWW = path.join(REPO, 'mobile_apps', 'android_app', 'www');
const APP_ME = path.join(APP_WWW, 'me.js');
const APP_HTML = path.join(APP_WWW, 'index.html');
const APP_JS = path.join(APP_WWW, 'app.js');
const ROS_JS = path.join(APP_WWW, 'recent-orders.js');
const CSS_PATH = path.join(APP_WWW, 'styles.css');

let failures = 0;
function check(name, cond, detail) {
  if (!cond) failures++;
  console.log(`[${cond ? 'PASS' : 'FAIL'}] ${name}` + (detail ? '  -- ' + detail : ''));
}
function section(title) { console.log('\n================ ' + title + ' ================'); }

const meJs = fs.readFileSync(APP_ME, 'utf8');
const html = fs.readFileSync(APP_HTML, 'utf8');
const appJs = fs.readFileSync(APP_JS, 'utf8');
const rosJs = fs.readFileSync(ROS_JS, 'utf8');
const css = fs.readFileSync(CSS_PATH, 'utf8');

section('一、index.html / me.js / app.js / styles.css 接线');
const renderSrc = meJs.slice(meJs.indexOf('function renderRecentOrders'), meJs.indexOf('function _clampRecentOrdersLimit'));
check('me.js 入口卡调 openRecentOrdersView + 文案「查看全站订单」',
      /recent-orders-entry[\s\S]{0,800}openRecentOrdersView\(\)/.test(renderSrc)
      && renderSrc.indexOf('查看全站订单') >= 0);

const viewStart = html.indexOf('id="view-recent-orders"');
const viewEnd = html.indexOf('<!-- ===== Tab 栏');
const viewHtml = viewStart > 0 && viewEnd > viewStart ? html.slice(viewStart, viewEnd) : '';
check('index.html 含全站订单容器 id（速览/搜索/筛选/列表/加载更多/无权限）',
      ['roNoPermission', 'roSection', 'roSummary', 'roSummaryText', 'roRefresh',
       'roSearchInput', 'roSearchClear', 'roFilters', 'roList', 'roLoadMoreWrap',
       'roLoadMoreBtn', 'roEndHint'].every((id) => viewHtml.indexOf('id="' + id + '"') >= 0));
check('app.js 注册滚动引擎 + initRecentOrdersView + 返回键收起 ro-sheet-mask',
      /\[\s*'recentOrders'\s*,\s*'scroller-recent-orders'\s*,\s*'scrollContentRecentOrders'\s*\]/.test(appJs)
      && /initRecentOrdersView\(\)/.test(appJs)
      && /closeRoSheetsIfOpen\(\)/.test(appJs));
check('styles.css 含新台账样式 + 展开 grid 动画 + 底部弹层 px 尺寸',
      ['.ro-kpi-bar {', '.ro-search-wrap {', '.ro-pill {', '.ro-detail-grid {', '.ro-sheet-mask {']
        .every((s) => css.indexOf(s) >= 0));

function loadModule() {
  const statusMapSrc = (appJs.match(/const ORDER_STATUS_MAP = \{[\s\S]*?\};/) || [''])[0];
  const statusCls = (() => {
    const s = meJs.indexOf('function orderStatusClass(status)');
    const e = meJs.indexOf('\n}', s);
    return s >= 0 && e > s ? meJs.slice(s, e + 2) : '';
  })();
  const prelude = `
    const state = { role: 'admin' };
    const meState = { orders: [], recentOrders: [], recentOrderRows: [], recentOrdersLimit: 10 };
    const els = {};
    function mkEl(id) {
      const cls = {};
      return {
        id, innerHTML: '', textContent: '', value: '', style: { display: '' }, dataset: {},
        classList: {
          toggle(n, on) { cls[n] = !!on; }, add(n) { cls[n] = true; },
          remove(n) { delete cls[n]; }, contains(n) { return !!cls[n]; },
        },
        addEventListener() {}, closest() { return null; }, querySelector() { return null; },
      };
    }
    const bodyChildren = [];
    const document = {
      documentElement: mkEl('html'),
      body: {
        classList: mkEl('body').classList,
        appendChild(el) { el.parentNode = this; bodyChildren.push(el); },
        removeChild(el) { const i = bodyChildren.indexOf(el); if (i >= 0) bodyChildren.splice(i, 1); },
      },
      createElement() { return mkEl('div'); },
      getElementById(id) { if (!els[id]) els[id] = mkEl(id); return els[id]; },
      querySelectorAll() { return []; },
      addEventListener() {},
    };
    let apiCalls = [];
    let nextResponder = null;
    const views = [];
    const copied = [];
    const toasts = [];
    async function api(path, opts) {
      apiCalls.push({ path, opts });
      return nextResponder ? nextResponder(path, opts) : { status: 200, data: { success: true, total: 0, orders: [] } };
    }
    function showView(id, title) { views.push({ id, title }); }
    function showToast(m) { toasts.push(m); }
    function measureAll() {}
    function copyText(text, msg) { copied.push({ text, msg }); }
    function openStatusReasonPop() {}
    function closeStatusReasonPop() {}
    function closePricePop() {}
    function escHtml(s) {
      return String(s == null ? '' : s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
    }
    function buildPriceSimpleText(o) { return (o && o.order_number ? o.order_number + ' — ' : '') + '¥' + Number(o.total_price || 0).toFixed(2); }
    function buildPriceDetailText(o) { return '计费明细\\n💰合计: ¥' + Number(o.total_price || 0).toFixed(2); }
    function getPriceRules() { return Promise.resolve({ simplex_price: 0.3, duplex_price: 0.4 }); }
    function isReasonStatus(status) { return ['failed', 'timeout', 'canceled', 'rejected', 'abandoned'].indexOf(status) >= 0; }
    const scrollEngines = { recentOrders: { y: 300, maxY: 240, measure() {}, scrollTo() {} } };
    ${statusMapSrc}
    ${statusCls}
  `;
  const harness = `
    globalThis.__H = {
      roState, els, bodyChildren,
      calls: () => apiCalls, copied: () => copied, toasts: () => toasts, views: () => views,
      reset() { apiCalls = []; copied.length = 0; toasts.length = 0; views.length = 0; },
      setRole(r) { state.role = r; },
      setResponder(fn) { nextResponder = fn; },
      openRecentOrdersView, loadRecentOrdersView, roDecorate, roRowHTML,
      roCopySimple, roCopyDetail, roOpenFixSheet, roSubmitFixStatus,
      roResetFilters, closeRoSheetsIfOpen,
    };
  `;
  const sandbox = { console, Math, JSON, Date, Object, Array, String, Number, Boolean, isFinite, isNaN, parseInt, parseFloat, Promise, setTimeout, clearTimeout, encodeURIComponent };
  sandbox.globalThis = sandbox;
  vm.createContext(sandbox);
  vm.runInContext(prelude + '\n' + rosJs + '\n' + harness, sandbox, { filename: 'recent-orders(web)' });
  return vm.runInContext('__H', sandbox);
}

const ORDER = {
  order_id: 101,
  order_number: 'HN20261227-0001',
  owner: '<b>张三</b>',
  owner_masked: '张*',
  created_at: '2026-12-27 10:05:31',
  file_count: 2,
  page_count: 5,
  sheet_count: 3,
  files: [
    { file_name: '报销单.pdf', copies: 1, total_pages: 5, total_sheets: 3, duplex: 'on', total_price: 1.2, status: 'failed' },
  ],
  total_price: 1.2,
  status: 'failed',
  fixable: true,
  source: 'local',
  received_label: '成员A的设备（dev-1）',
  remark: '双面装订',
  is_admin_print: false,
};

const tick = () => new Promise((r) => setTimeout(r, 0));

(async () => {
  const H = loadModule();
  section('二、行为验证（权限 / 全量加载 / 筛选 / 复制 / 终态订正）');

  H.setRole('user');
  H.reset();
  H.openRecentOrdersView();
  check('非管理员显示无权限空态且不发请求', H.roState.noPermission === true && H.calls().length === 0);

  H.setRole('admin');
  H.setResponder((p, opts) => {
    if (p === '/api/admin/mobile_order_status') {
      return { status: 200, data: { success: true, status: 'sent', manual_status_by: '管理员A', manual_status_at: '2026-12-27 20:40:00' } };
    }
    return {
      status: 200,
      data: {
        success: true, total: 35, all_total: 35, page: 1, per_page: 20, total_pages: 2, has_more: true,
        summary: { total_orders: 35, revenue_sum: 88.5, abnormal_count: 3, active_count: 1 },
        orders: [ORDER],
      },
    };
  });
  H.reset();
  H.openRecentOrdersView();
  await tick();
  check('管理员进入即拉第 1 页且标题「全站订单」',
        H.calls().length === 1 && H.calls()[0].path === '/api/admin/recent_orders?page=1&per_page=20'
        && H.views()[0].title === '全站订单');
  check('渲染含来源徽标(本地)、设备名、首文件名、按日分组头、转义真名',
        H.els.roList.innerHTML.indexOf('本地') >= 0
        && H.els.roList.innerHTML.indexOf('成员A的设备') >= 0
        && H.els.roList.innerHTML.indexOf('报销单.pdf') >= 0
        && H.els.roList.innerHTML.indexOf('ro-date-head') >= 0
        && H.els.roList.innerHTML.indexOf('<b>张三</b>') < 0);
  check('顶部速览渲染收益 ¥88.50 + 异常 3',
        H.els.roSummaryText.innerHTML.indexOf('¥88.50') >= 0
        && H.els.roSummaryText.innerHTML.indexOf('异常 3') >= 0);

  H.roCopySimple(101);
  check('简略价格复制格式一致', H.copied()[0].text === 'HN20261227-0001 — ¥1.20');
  H.roCopyDetail(101);
  await tick();
  check('详细价格复制走 buildPriceDetailText', /计费明细/.test(H.copied()[1].text));

  H.roOpenFixSheet(101);
  check('终态订单打开订正底栏', H.bodyChildren.length === 1);
  await H.roSubmitFixStatus(101, 'sent');
  check('提交终态订正后更新本地状态并关闭底栏',
        H.roState.orders[0].status === 'sent' && H.roState.orders[0].manual_status_by === '管理员A'
        && H.bodyChildren.length === 0);

  console.log('\n' + (failures === 0 ? '✅ 全部通过' : `❌ ${failures} 项失败`));
  process.exit(failures === 0 ? 0 : 1);
})();
