/* 验收 · 结算页 v7.15 订单明细交互（Node + VM 内真实执行 settlement.html 内联 JS）
 *
 * 覆盖四件事（都要求「真跑代码」，不是 grep 源码）：
 *   #4 订单明细搜索：文件名 / 备注、大小写不敏感、命中片段 <mark class="hit">、XSS 必须转义、
 *      搜索只影响列表（_cloudFilteredOrders 仍是全量口径，KPI/图表/页脚不受影响）；
 *   #9 状态 tooltip 三支：manual_status_by（谁在什么时候标记成什么）→ status_reason → 通用文案；
 *      timeout=超时（琥珀色 class / 中文名）；applyOrderStatus 请求体带 by 且成功后本地落地标记人；
 *   #5 价格复制格式：单行 `{订单号} — ¥{金额}`（em dash 两侧空格）；详细复制逐字复刻本地打印工具
 *      （订单号 / 14 短横线 / 计费明细 / 每文件三行 / 可选附加服务费 / 14 短横线 / 💰合计）；
 *   标记人下拉：默认成员名单第一个，localStorage 记住上次选择，名单变了要退回第一个。
 *
 * 用法：node tests/verify_settlement_order_ux.js [settlement.html 路径]
 * exit 0 = 全部通过。
 */
const fs = require('fs'), vm = require('vm'), path = require('path');
const HTML_PATH = process.argv[2] || path.join(__dirname, '..', '..', 'local_print_tool', 'finance', 'settlement.html');
const html = fs.readFileSync(HTML_PATH, 'utf8');
const scripts = [...html.matchAll(/<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)<\/script>/g)].map(m => m[1]);
const js = scripts.join('\n;\n');

function symbolQ(k) { return typeof k === 'symbol'; }
function stub() {
  const store = {};
  return new Proxy(function () {}, {
    get(t, k) {
      if (k === 'innerHTML' || k === 'textContent' || k === 'value') return store[k] || '';
      if (k === 'classList') return { add() {}, remove() {}, contains() { return false; }, toggle() {} };
      if (k === 'style') return {};
      if (k === 'dataset') return {};
      if (k === 'children') return [];
      if (k === 'files') return [];
      if (k === Symbol.toPrimitive) return () => '';
      if (k === 'toString' || k === 'valueOf') return () => '';
      if (symbolQ(k)) return undefined;
      return stub();
    },
    set(t, k, v) { store[k] = v; return true; },
    apply() { return stub(); },
  });
}
function proxied(fn) {
  return new Proxy({}, {
    get(t, k) {
      if (k === Symbol.toPrimitive) return () => '';
      if (k === 'toString' || k === 'valueOf') return () => '';
      if (symbolQ(k) || k === 'then' || k === 'toJSON') return undefined;
      if (fn[k]) return fn[k];
      return stub();
    },
    set() { return true; },
  });
}
const els = {};
const documentProto = {
  querySelector: (s) => (els[s] = els[s] || stub()),
  querySelectorAll: () => [],
  getElementById: (id) => (els['#' + id] = els['#' + id] || stub()),
  createElement: () => stub(),
  createTextNode: () => stub(),
  addEventListener: () => {},
  removeEventListener: () => {},
  readyState: 'complete',
  documentElement: stub(),
  head: stub(),
  body: stub(),
};
const document = proxied(documentProto);
const LS = {};
const storage = {
  getItem: (k) => (Object.prototype.hasOwnProperty.call(LS, k) ? LS[k] : null),
  setItem: (k, v) => { LS[k] = String(v); },
  removeItem: (k) => { delete LS[k]; },
};
const windowProto = {
  matchMedia: () => ({ matches: false, addEventListener() {}, removeEventListener() {} }),
  addEventListener: () => {},
  removeEventListener: () => {},
  location: { search: '', hash: '', href: 'http://localhost/', origin: 'http://localhost' },
  innerWidth: 1400, innerHeight: 900, devicePixelRatio: 1,
  localStorage: storage, sessionStorage: storage, document: document,
};
const sandbox = {
  console, Math, JSON, Object, Array, String, Number, Boolean, Date, RegExp, Error, Promise,
  Set, Map, WeakMap, isNaN, isFinite, parseFloat, parseInt, encodeURIComponent, decodeURIComponent,
  setTimeout, clearTimeout, setInterval, clearInterval,
  requestAnimationFrame: (f) => { try { f(0); } catch (e) {} return 0; },
  cancelAnimationFrame: () => {},
  document: document,
  window: proxied(windowProto),
  localStorage: storage,
  sessionStorage: storage,
  location: windowProto.location,
  navigator: { userAgent: 'node', clipboard: {} },
  fetch: () => Promise.resolve({ json: () => Promise.resolve({ success: false }), ok: true }),
  getComputedStyle: () => ({ colorScheme: 'light', getPropertyValue: () => '' }),
  FINANCE_MODE: 'cloud',
};
sandbox.globalThis = sandbox;
sandbox.self = sandbox;
vm.createContext(sandbox);
try {
  vm.runInContext(js, sandbox, { filename: 'settlement.js' });
} catch (e) {
  console.log('LOAD_FAIL: ' + e.message);
  process.exit(2);
}
console.log('LOAD_OK');

let bad = 0;
function chk(name, cond, detail) {
  if (!cond) bad++;
  console.log('[' + (cond ? 'PASS' : 'FAIL') + '] ' + name + (!cond && detail !== undefined ? '  -- ' + detail : ''));
}

/* ==================== 注入数据 ==================== */
const ORDERS = [
  /* 1：正常单，两个文件（1 个双面 2 页 ¥0.40；1 个单面 2 份 ¥0.60），订单实收 ¥2.00 → 派送费 ¥1.00 */
  { order_id: 1, order_number: 'HN20261103-0001', source: 'local', openid: 'local', owner_name: '甲成员',
    status: 'sent', total_price: 2.00, files_count: 2, created_at: '2026-11-03 09:00:00',
    delivery_enabled: 1, delivery_percentage: 100,
    remark: '加急 电桥 实验报告',
    files: [
      { id: 11, file_name: '电桥法测电阻.pdf', copies: 1, page_count: 2, duplex: 'on', page_range: '',
        total_price: 0.40, effective_pages: 2, status: 'sent' },
      { id: 12, file_name: '作业.docx', copies: 2, page_count: 1, duplex: 'off', page_range: '1',
        total_price: 0.60, effective_pages: 1, status: 'failed', status_reason: '纸张卡住' } ] },
  /* 2：人工订正过的取消单（tooltip 第一支） */
  { order_id: 2, order_number: 'HN20261102-0002', source: 'local', openid: 'local', owner_name: '甲成员',
    status: 'canceled', total_price: 1.00, files_count: 1, created_at: '2026-11-02 09:00:00',
    manual_status_by: '乙成员', manual_status_at: '2026-11-02T09:30:00',
    files: [{ id: 21, file_name: '取消.pdf', copies: 1, page_count: 1, duplex: 'on',
      total_price: 1.00, effective_pages: 1, status: 'canceled' }] },
  /* 3：超时单（新状态） */
  { order_id: 3, order_number: 'HN20261102-0003', source: 'local', openid: 'local', owner_name: '甲成员',
    status: 'timeout', total_price: 0.30, files_count: 1, created_at: '2026-11-02 08:00:00',
    files: [{ id: 31, file_name: '超时.pdf', copies: 1, page_count: 1, duplex: 'off',
      total_price: 0.30, effective_pages: 1, status: 'timeout' }] },
  /* 4：后端 status_reason（tooltip 第二支） */
  { order_id: 4, order_number: 'HN20261101-0004', source: 'local', openid: 'local', owner_name: '甲成员',
    status: 'failed', total_price: 0.30, files_count: 1, created_at: '2026-11-01 08:00:00',
    status_reason: '打印机离线', files: [] },
  /* 5：备注里带 HTML（搜索命中的那段必须被转义，不能当标签执行）；带一个文件才会渲染备注行 */
  { order_id: 5, order_number: 'HN20261101-0005', source: 'local', openid: 'local', owner_name: '甲成员',
    status: 'sent', total_price: 0.30, files_count: 1, created_at: '2026-11-01 07:00:00',
    remark: '<img src=x onerror=alert(1)>电桥',
    files: [{ id: 51, file_name: 'note.pdf', copies: 1, page_count: 1, duplex: 'off',
      total_price: 0.30, effective_pages: 1, status: 'sent' }] },
];
sandbox.__ORDERS = ORDERS;

vm.runInContext(`
  STORE = { config: { members: [{ id: 'ma', name: '甲成员', color: '#4472C4' },
                               { id: 'mb', name: '乙成员', color: '#ED7D31' }],
                      memberBindings: [], passwords: {} },
            records: { expenses: [], income: [], scores: [], transfers: [] }, notes: {}, meta: {} };
  _cloudData = { orders: __ORDERS };
  _cloudStatusFilter = 'all'; _scopeMembers = null; _scopeSources = null;
  _ordersPage = 1; _ordersPerPage = 20; _cloudExpanded = {}; _ordersSearch = '';
`, sandbox);

/* ==================== #4 搜索：命中 / 高亮 / 转义 / 口径隔离 ==================== */
console.log('--- #4 搜索：文件名与备注、大小写、高亮、XSS ---');
vm.runInContext(`_ordersSearch = '作业'; __H1 = _currentOrderList().map(function (o) { return o.order_id; });`, sandbox);
chk('搜文件名「作业」只命中订单 1', JSON.stringify(sandbox.__H1) === '[1]', JSON.stringify(sandbox.__H1));

vm.runInContext(`_ordersSearch = '电桥'; __H2 = _currentOrderList().map(function (o) { return o.order_id; });`, sandbox);
chk('搜「电桥」同时命中文件名（订单1）与备注（订单5）',
  JSON.stringify(sandbox.__H2) === '[1,5]', JSON.stringify(sandbox.__H2));

vm.runInContext(`_ordersSearch = 'DOCX'; __H3 = _currentOrderList().map(function (o) { return o.order_id; });`, sandbox);
chk('大小写不敏感（DOCX 命中 .docx）', JSON.stringify(sandbox.__H3) === '[1]', JSON.stringify(sandbox.__H3));

vm.runInContext(`_ordersSearch = '查无此单'; __H4 = _currentOrderList().length;`, sandbox);
chk('无命中时列表为空（空态由渲染层处理）', sandbox.__H4 === 0, String(sandbox.__H4));

vm.runInContext(`
  _ordersSearch = '电桥';
  __SEARCH_HTML = _renderOrderListHTML();
  __ALL_COUNT = _cloudFilteredOrders().length;
`, sandbox);
const sh = sandbox.__SEARCH_HTML;
chk('搜索不影响口径链：_cloudFilteredOrders 仍是全部 5 单', sandbox.__ALL_COUNT === 5, String(sandbox.__ALL_COUNT));
chk('命中片段包 <mark class="hit">', sh.includes('<mark class="hit">电桥</mark>'), sh.slice(0, 300));
chk('备注里的 <img onerror> 被转义（XSS 不可执行）',
  sh.includes('&lt;img src=x onerror=alert(1)&gt;') && !sh.includes('<img src=x'), sh.slice(0, 400));
chk('未命中的订单不渲染（订单 2 不在列表里）', !sh.includes('HN20261102-0002'), '');
chk('搜索框带输入即筛与清空按钮', sh.includes('id="ordersSearchInput"')
  && sh.includes('oninput="onOrdersSearch(this.value)"') && sh.includes('onOrdersSearch(&#39;&#39;)') || sh.includes("onOrdersSearch('')"));

/* 搜索与状态筛选叠加：abnormal 里没有 sent 单，所以「电桥」也搜不到订单 1 */
vm.runInContext(`
  _ordersSearch = '电桥'; _cloudStatusFilter = 'abnormal';
  __H5 = _currentOrderList().map(function (o) { return o.order_id; });
  _cloudStatusFilter = 'all'; _ordersSearch = '';
`, sandbox);
chk('搜索与状态筛选叠加（abnormal 下 sent 单不出现）', JSON.stringify(sandbox.__H5) === '[]', JSON.stringify(sandbox.__H5));

/* ==================== #9 tooltip / timeout / 标记人 ==================== */
console.log('--- #9 状态 tooltip、timeout、标记人 ---');
const tip = (oid, st) => vm.runInContext(`_statusTip(_findCloudOrder('${oid}'), ${st ? `'${st}'` : 'undefined'})`, sandbox);
chk('tooltip 第一支：谁在什么时候被标记为什么（时间截到秒、T 变空格）',
  tip('2') === '乙成员在2026-11-02 09:30:00被标记为已取消', tip('2'));
chk('tooltip 第二支：后端 status_reason', tip('4') === '失败：打印机离线', tip('4'));
chk('tooltip 第三支：通用文案', tip('3') === '当前状态：超时', tip('3'));
chk('缺时间时不出现「undefined」', tip('2', 'failed') === '乙成员在2026-11-02 09:30:00被标记为失败', tip('2', 'failed'));

chk('statusLabel(timeout) = 超时', sandbox.statusLabel('timeout') === '超时', sandbox.statusLabel('timeout'));
chk('statusClass(timeout) = st-timeout', sandbox.statusClass('timeout') === 'st-timeout', sandbox.statusClass('timeout'));
chk('图表状态色补了 timeout（琥珀 #F59E0B）',
  sandbox.CHART_COLORS && sandbox.CHART_COLORS.status && sandbox.CHART_COLORS.status.timeout === '#F59E0B',
  JSON.stringify(sandbox.CHART_COLORS && sandbox.CHART_COLORS.status));
chk('timeout 计入异常分组（总数恒等式不丢单）', (() => {
  const g = vm.runInContext(`_statusGroups({ sent: 1, timeout: 2, failed: 1 })`, sandbox);
  return g.abnormal === 3 && g.done === 1 && g.rate === 25;   // done 1 / (总数 4 - 取消 0)
})());
chk('ORDER_FIXABLE_STATUSES 含 timeout 且只含终态（v7.19：超时单可人工订正）', (() => {
  const list = vm.runInContext(`ORDER_FIXABLE_STATUSES.slice()`, sandbox);
  const terminal = ['sent', 'failed', 'abandoned', 'canceled', 'rejected', 'timeout'];
  return list.indexOf('timeout') >= 0 && list.every(s => terminal.indexOf(s) >= 0);
})(), vm.runInContext(`ORDER_FIXABLE_STATUSES.join(',')`, sandbox));

chk('标记人默认取成员名单第一个', vm.runInContext(`_manualStatusBy()`, sandbox) === '甲成员',
  vm.runInContext(`_manualStatusBy()`, sandbox));
LS['finance.manualStatusBy.v1'] = '乙成员';
chk('标记人记住上次选择（localStorage）', vm.runInContext(`_manualStatusBy()`, sandbox) === '乙成员',
  vm.runInContext(`_manualStatusBy()`, sandbox));
LS['finance.manualStatusBy.v1'] = '已离职的人';
chk('名单里没有的名字自动退回第一个', vm.runInContext(`_manualStatusBy()`, sandbox) === '甲成员',
  vm.runInContext(`_manualStatusBy()`, sandbox));
LS['finance.manualStatusBy.v1'] = '甲成员';
chk('标记人下拉列出全部成员且当前项选中',
  /<option value="甲成员" selected>/.test(vm.runInContext(`_manualBySelectHTML()`, sandbox))
  && vm.runInContext(`_manualBySelectHTML()`, sandbox).includes('乙成员'));

/* 订单行/文件行渲染里必须带 tooltip，状态标签仍是 tag */
vm.runInContext(`_ordersSearch = ''; __UX_HTML = _renderOrderListHTML();`, sandbox);
const ux = sandbox.__UX_HTML;
chk('订单行状态标签带 title=标记人文案', ux.includes('title="乙成员在2026-11-02 09:30:00被标记为已取消"'), '');
chk('文件行状态标签带 title=status_reason 文案', ux.includes('title="失败：纸张卡住"'), '');
chk('金额格可点（price-copy + openPriceMenu）',
  ux.includes('class="price-copy"') && ux.includes('openPriceMenu(event,'), '');

/* 用户列悬停提示：派送地址只在真的勾了派送时才写（v7.29）。
   现场 HN20261130-0031：小程序/本地工具提交时无条件带 delivery_location（默认「1号楼北楼」），
   开关关着时 enabled=0 但字段仍有值 ⇒ 旧写法把自取单也写成「派送：1号楼北楼」。 */
console.log('--- 用户列提示：派送只在 delivery_enabled 时出现 ---');
const addr = (o) => vm.runInContext(`_orderAddr(${JSON.stringify(o)})`, sandbox);
chk('未勾派送（enabled=0 但地点有默认值）→ 不写「派送」',
  addr({ delivery_enabled: 0, delivery_location: '1号楼北楼' }) === '',
  addr({ delivery_enabled: 0, delivery_location: '1号楼北楼' }));
chk('勾了派送 → 写「派送：地点」',
  addr({ delivery_enabled: 1, delivery_location: '图书馆' }) === '派送：图书馆',
  addr({ delivery_enabled: 1, delivery_location: '图书馆' }));
chk('派送 + 取件地址同时有 → 两段都写',
  addr({ delivery_enabled: 1, delivery_location: '图书馆', pickup_address: '1号楼202宿舍' })
    === '派送：图书馆 ／ 取件：1号楼202宿舍',
  addr({ delivery_enabled: 1, delivery_location: '图书馆', pickup_address: '1号楼202宿舍' }));
vm.runInContext(`
  __ORDERS.push({ order_id: 99, order_number: 'HN20261130-0099', source: 'wechat', openid: 'local',
    owner_name: '甲成员', status: 'sent', total_price: 3.00, files_count: 1,
    created_at: '2026-11-30 16:05:29', delivery_enabled: 0, delivery_location: '1号楼北楼',
    files: [{ id: 991, file_name: 'x.pdf', copies: 1, page_count: 1, duplex: 'off',
      total_price: 3.00, effective_pages: 1, status: 'sent' }] });
  __ADDR_HTML = _renderOrderListHTML();
  __ORDERS.pop();
`, sandbox);
chk('渲染层同判据：自取单的用户列 title 不含「派送：」但含用户名',
  /title="甲成员"/.test(sandbox.__ADDR_HTML) && !sandbox.__ADDR_HTML.includes('派送：1号楼北楼'),
  String(sandbox.__ADDR_HTML).slice(0, 300));

/* applyOrderStatus：请求体带 by，成功后本地落地标记人（tooltip 立刻能显示） */
console.log('--- #9 订正请求体带标记人 ---');
sandbox.__BODY = null;
sandbox.__REQ = null;
vm.runInContext(`
  fetch = function (url, opts) {
    __REQ = url;
    try { __BODY = JSON.parse(opts.body); } catch (e) { __BODY = opts.body; }
    return Promise.resolve({ json: function () { return Promise.resolve({ success: true, manual_status_at: '2026-11-03 10:00:00' }); }, ok: true });
  };
  unlocked.orderstatus = true;
  applyOrderStatus('1', 'failed');
`, sandbox);
setTimeout(() => {
  chk('订正请求打到 /api/proxy/admin/order_status', String(sandbox.__REQ).includes('/api/proxy/admin/order_status'), sandbox.__REQ);
  chk('请求体含 order_id / status / by', sandbox.__BODY && String(sandbox.__BODY.order_id) === '1'
    && sandbox.__BODY.status === 'failed' && sandbox.__BODY.by === '甲成员', JSON.stringify(sandbox.__BODY));
  chk('成功后本地落地 manual_status_by / manual_status_at（优先服务器时间）',
    ORDERS[0].manual_status_by === '甲成员' && ORDERS[0].manual_status_at === '2026-11-03 10:00:00',
    JSON.stringify({ by: ORDERS[0].manual_status_by, at: ORDERS[0].manual_status_at }));
  chk('文件级也同步标记人（文件行 tooltip 与订单一致）',
    ORDERS[0].files[0].manual_status_by === '甲成员', JSON.stringify(ORDERS[0].files[0]));

  /* ==================== #5 价格复制格式 ==================== */
  console.log('--- #5 复制价格格式（与本地打印工具逐字一致）---');
  const line = vm.runInContext(`_priceLineText(_findCloudOrder('1'))`, sandbox);
  chk('单行复制 = `订单号 — ¥金额`（em dash U+2014、两侧各一空格、两位小数）',
    line === 'HN20261103-0001 \u2014 \u00a52.00', JSON.stringify(line));
  chk('单行复制不含「合计」「订单号:」等前缀', !/合计|订单号:/.test(line), line);

  const detail = vm.runInContext(`_priceDetailText(_findCloudOrder('1'))`, sandbox);
  const want = [
    '订单号: HN20261103-0001',
    '--------------',
    '计费明细',
    '--------------',
    '1. 电桥法测电阻.pdf',
    '   1x 双面 范围:全部',
    '   1张×0.40 = ¥0.40',
    '2. 作业.docx',
    '   2x 单面 范围:1',
    '   (1张×0.30)×2份 = ¥0.60',
    '附加服务费: ¥1.00',
    '--------------',
    '💰合计: ¥2.00',
  ].join('\n');
  chk('详细复制逐行一致（算式与本地 calc_cost 同形、含 3 条 14 短横线、缩进 3 空格、附加服务费在合计前）',
    detail === want, '\n--- got ---\n' + detail + '\n--- want ---\n' + want);

  const noExtra = vm.runInContext(`_priceDetailText(_findCloudOrder('2'))`, sandbox);
  chk('无附加服务费时不出现「附加服务费」行', !noExtra.includes('附加服务费'), noExtra);
  chk('无附加服务费时合计 = 订单实收', noExtra.trim().endsWith('💰合计: ¥1.00'), noExtra);
  chk('算式语法与本地一致：单面 `{n}张×{单价}`、双面 `{a}张×{DP}+{b}张×{SP}`、多份包括号', (() => {
    const single = vm.runInContext(`_fileCalc({ effective_pages: 3, copies: 1, duplex: 'off' }).formula`, sandbox);
    const multi = vm.runInContext(`_fileCalc({ effective_pages: 3, copies: 3, duplex: 'off' }).formula`, sandbox);
    const dual = vm.runInContext(`_fileCalc({ effective_pages: 3, copies: 1, duplex: 'on' }).formula`, sandbox);
    return single === '3张×0.30' && multi === '(3张×0.30)×3份' && dual === '1张×0.40+1张×0.30';
  })());

  /* 剪贴板：把 writeText 打桩，验证气泡按钮真的写进剪贴板 */
  console.log('--- #5 气泡按钮真的写剪贴板 ---');
  sandbox.__COPIED = null;
  /* 用普通对象当气泡节点：stub 的 Proxy 只认 innerHTML/value 等少数键，读 _priceOrder 会拿到新 stub */
  const __m = {
    _priceOrder: vm.runInContext(`_findCloudOrder('1')`, sandbox),
    _priceFile: null,
    _priceCents: 200,
    parentNode: null,
  };
  const origGet = documentProto.getElementById;
  documentProto.getElementById = (id) => (id === 'priceMenu' ? __m : origGet(id));
  sandbox.__COPY_ERR = null;
  try {
    vm.runInContext(`
      navigator.clipboard = { writeText: function (t) { __COPIED = t; return Promise.resolve(); } };
      copyPrice(false);
    `, sandbox);
  } catch (e) {
    sandbox.__COPY_ERR = e.message;
  }
  chk('「复制价格」写入剪贴板的正是单行格式', sandbox.__COPIED === 'HN20261103-0001 \u2014 \u00a52.00',
    JSON.stringify(sandbox.__COPIED) + (sandbox.__COPY_ERR ? ' err=' + sandbox.__COPY_ERR : ''));

  /* ============ #5a 单文件金额气泡（2026-12-04 用户截图） ============
     用户现场：点文件行的「¥0.30」弹出「HN20261204-0009 · 本文件 ¥0.30」+ 两个按钮
     （复制价格 / 复制详细价格）。要求：单个文件只交代这一个文件、只给一个按钮，
     复制出来是「订单号 + 文件名 + 价格」，不要再自己拼。 */
  console.log('--- #5a 单文件气泡：一行口径 + 只有一个按钮 ---');
  const oneLine = vm.runInContext(
    `_priceOneLine(_findCloudOrder('1'), _findCloudOrder('1').files[0], 40)`, sandbox);
  chk('单文件一行 = 订单号 · 文件名 · 金额', oneLine === 'HN20261103-0001 · 电桥法测电阻.pdf · ¥0.40', oneLine);

  sandbox.__COPIED = null;
  __m._priceFile = vm.runInContext(`_findCloudOrder('1').files[0]`, sandbox);
  __m._priceCents = 40;
  sandbox.__COPY_ERR = null;
  try {
    vm.runInContext(`copyPrice(false);`, sandbox);
  } catch (e) { sandbox.__COPY_ERR = e.message; }
  chk('单文件「复制价格」只复制这个文件的价格（= 气泡标题那一行，不是整单实收）',
    sandbox.__COPIED === 'HN20261103-0001 · 电桥法测电阻.pdf · ¥0.40',
    JSON.stringify(sandbox.__COPIED) + (sandbox.__COPY_ERR ? ' err=' + sandbox.__COPY_ERR : ''));

  const pmBody = (() => {
    const s = js.indexOf('function openPriceMenu');
    const e = js.indexOf('function copyPrice', s);
    return s >= 0 && e > s ? js.slice(s, e) : '';
  })();
  chk('单文件分支的标题只用 _priceOneLine（订单号 + 文件名 + 金额一次说完）',
    /if \(f\) \{[\s\S]*?_priceOneLine\(o, f, cents\)[\s\S]*?\} else \{/.test(pmBody), '');
  chk('单文件分支只有一个 pm-item（「复制详细价格」只在整单气泡里出现）',
    (() => {
      const fileBranch = (pmBody.match(/if \(f\) \{[\s\S]*?\} else \{/) || [''])[0];
      return (fileBranch.match(/class="pm-item"/g) || []).length === 1
        && fileBranch.indexOf('copyPrice(true)') < 0 && fileBranch.indexOf('copyPrice(false)') >= 0;
    })(), '');
  chk('单文件气泡标题限宽换行（长文件名不会把气泡撑出屏幕）', (() => {
    const fileBranch = (pmBody.match(/if \(f\) \{[\s\S]*?\} else \{/) || [''])[0];
    const css = /#priceMenu \.pm-title\.pm-title-file \{[^}]*max-width/.test(html);
    return fileBranch.indexOf('pm-title-file') >= 0 && css;
  })());
  chk('整单气泡仍是两个按钮（整单才有「详细价格」可列）', (() => {
    const elseBranch = (pmBody.match(/\} else \{[\s\S]*?\n  \}/) || [''])[0];
    return (elseBranch.match(/pm-item/g) || []).length === 2 && elseBranch.indexOf('复制详细价格') >= 0;
  })());

  /* ============ #5b 订正气泡（状态 / 类型 / 归属人）也要「滑动即收起」 ============ */
  console.log('--- #5b 订正气泡外滑动收起（与价格气泡同一套口径）---');
  /* 2026-11-18 用户现场：类型列的「接单/自打」气泡弹出后，底下表格一滚气泡就飘到别处去了。
     三个订正气泡（stMenu / tyMenu / usMenu）原本只有「点外部关闭」，没有滚动收起。 */
  const mkStMenu = () => ({
    _removed: false,
    remove() { this._removed = true; },
    contains(t) { return !!(t && t.__inMenu); },
  });
  let stMenus = {};
  documentProto.getElementById = (id) => (stMenus[id] || null);

  stMenus = { tyMenu: mkStMenu() };
  vm.runInContext('_stMenuOnScroll({ target: {} })', sandbox);
  chk('类型气泡（接单/自打）在气泡之外的滚动会收起', stMenus.tyMenu._removed);

  stMenus = { stMenu: mkStMenu() };
  vm.runInContext('_stMenuOnSlide({ target: {} })', sandbox);
  chk('状态气泡在气泡之外的滚轮 / 触控滑动会收起', stMenus.stMenu._removed);

  stMenus = { usMenu: mkStMenu() };
  vm.runInContext('_stMenuOnScroll({ target: { __inMenu: true } })', sandbox);
  chk('在归属人气泡内部滑动不收起（长名单本身要能滚）', !stMenus.usMenu._removed);

  stMenus = {};
  let stErr = null;
  try { vm.runInContext('_stMenuOnScroll({ target: {} })', sandbox); } catch (e) { stErr = e.message; }
  chk('没有气泡开着时滚动是空操作（不抛异常）', !stErr, stErr);

  const fnBody = (name) => {
    const m = js.match(new RegExp('function ' + name + '\\([^)]*\\) \\{([\\s\\S]*?)\\n\\}'));
    return m ? m[1] : '';
  };
  chk('三个订正气泡的 open 都绑定了滚动收起（漏一个 = 那个气泡照旧飘）',
    ['openOrderStatusMenu', 'openOrderTypeMenu', 'openOrderUserMenu']
      .every((n) => fnBody(n).includes('_stMenuBindScroll()')), '');
  chk('三个订正气泡的 close 都解绑了滚动收起（关掉后不该继续收监听）',
    ['closeOrderStatusMenu', 'closeOrderTypeMenu', 'closeOrderUserMenu']
      .every((n) => fnBody(n).includes('_stMenuUnbindScroll()')), '');
  chk('绑定用 capture 才能收到内层表格（.table-wrap）的滚动 —— scroll 不冒泡',
    fnBody('_stMenuBindScroll').includes("addEventListener('scroll', _stMenuOnScroll, true)"));
  chk('滚轮与触控滑动都覆盖（passive + capture）',
    fnBody('_stMenuBindScroll').includes("addEventListener('wheel', _stMenuOnSlide")
    && fnBody('_stMenuBindScroll').includes("addEventListener('touchmove', _stMenuOnSlide"));

  /* 2026-11-19 用户要求：类型 / 归属人气泡的手感要与金额气泡一致（动效 + 收起动效）。 */
  const stCss = (html.match(/\.st-menu\s*\{[^}]*\}/) || [''])[0];
  chk('.st-menu 入场用 pmIn（与金额气泡同一套关键帧）', /animation:\s*pmIn\b/.test(stCss), stCss.slice(0, 160));
  chk('.st-menu 的入场关键帧是 both 且不残留 transform', /animation:\s*pmIn[^;]*\bboth\b/.test(stCss));
  const stClosingCss = (html.match(/\.st-menu\.st-closing\s*\{[^}]*\}/) || [''])[0];
  chk('.st-menu.st-closing 播 pmOut 且不吃点击', /animation:\s*pmOut\b/.test(stClosingCss)
    && /pointer-events:\s*none/.test(stClosingCss), stClosingCss);

  chk('三个订正气泡的 close 都走 _stMenuFadeOut（不是瞬间 remove）',
    ['closeOrderStatusMenu', 'closeOrderTypeMenu', 'closeOrderUserMenu']
      .every((n) => fnBody(n).includes('_stMenuFadeOut(')));
  chk('三个订正气泡的 open 都设了 transformOrigin（从触发点长出来）',
    ['openOrderStatusMenu', 'openOrderTypeMenu', 'openOrderUserMenu']
      .every((n) => fnBody(n).includes('transformOrigin')));
  chk('open 先 _stMenuDropNow 摘掉同一 id 的残影（否则 getElementById 命中淡出中的节点）',
    ['openOrderStatusMenu', 'openOrderTypeMenu', 'openOrderUserMenu']
      .every((n) => fnBody(n).includes('_stMenuDropNow(')));
  chk('toggle 判据排除正在收起的节点（130ms 内重点标签不该被当成收起）',
    ['openOrderStatusMenu', 'openOrderTypeMenu', 'openOrderUserMenu']
      .every((n) => fnBody(n).includes('!same._stClosing')));
  chk('收起动效时长与金额气泡同为 130ms', /_stMenuFadeOut[\s\S]{0,900}?\},\s*130\);/.test(js));
  chk('开了金额气泡先收干净三个订正气泡（_stMenuCloseAll）', fnBody('openPriceMenu').includes('_stMenuCloseAll()'));
  documentProto.getElementById = origGet;

  /* ==================== #5 气泡：弹出 / 收起动效 + 气泡外滑动收起 ==================== */
  console.log('--- #5 气泡动效与气泡外滑动收起 ---');
  /* 沙箱的窗对象是 Proxy 桩，matchMedia 的 .matches 恒真 ⇒ 会走「减少动效」直删分支。
     这里显式关掉，才测得到动效分支；后面再单独测减少动效。 */
  vm.runInContext('_mqReduce = { matches: false };', sandbox);
  let cur = null;
  const menuNode = () => {
    const cls = new Set();
    const node = {
      _cls: cls,
      _removed: false,
      classList: {
        add: (c) => cls.add(c),
        remove: (c) => cls.delete(c),
        contains: (c) => cls.has(c),
      },
      contains: (t) => !!(t && t.__inMenu),
      parentNode: { removeChild: (n) => { if (n === node) node._removed = true; } },
    };
    return node;
  };
  const withMenu = (n) => { cur = n; documentProto.getElementById = (id) => (id === 'priceMenu' ? cur : origGet(id)); };

  /* 1. 关闭：先挂 .pm-closing 播收起动效，不瞬间消失 */
  withMenu(menuNode());
  const n1 = cur;
  vm.runInContext('closePriceMenu()', sandbox);
  chk('关闭时先挂 .pm-closing 播 130ms 收起动效（不是瞬间消失）',
    n1._cls.has('pm-closing') && !n1._removed);

  /* 2. 气泡之外滚动 / 滚轮 / 触控滑动都收起（真实浏览器里 scroll 不冒泡，靠 capture 收内层表格滚动） */
  withMenu(menuNode());
  const n2 = cur;
  vm.runInContext('_priceMenuOnScroll({ target: {} })', sandbox);
  chk('气泡之外的滚动会收起气泡', n2._cls.has('pm-closing'));

  withMenu(menuNode());
  const n3 = cur;
  vm.runInContext('_priceMenuOnSlide({ target: {} })', sandbox);
  chk('气泡之外的滚轮 / 触控滑动会收起气泡', n3._cls.has('pm-closing'));

  /* 3. 气泡内部的滑动不收起 */
  withMenu(menuNode());
  const n4 = cur;
  vm.runInContext('_priceMenuOnScroll({ target: { __inMenu: true } }); _priceMenuOnSlide({ target: { __inMenu: true } });', sandbox);
  chk('在气泡内部滑动不收起（inside-target 直接 return）', !n4._cls.has('pm-closing') && !n4._removed);

  /* 4. 减少动效：不做动画，直接移除 */
  vm.runInContext('_mqReduce = { matches: true };', sandbox);
  withMenu(menuNode());
  const n5 = cur;
  vm.runInContext('closePriceMenu()', sandbox);
  chk('开了「减少动效」时直接移除，不等 130ms', n5._removed && !n5._cls.has('pm-closing'));

  /* 5. 换气泡：immediate=true 立即移除（等动画会被旧定时器连新气泡一起删掉） */
  vm.runInContext('_mqReduce = { matches: false };', sandbox);
  withMenu(menuNode());
  const n6 = cur;
  vm.runInContext('closePriceMenu(true)', sandbox);
  chk('换一个气泡时旧气泡立即移除（immediate=true）', n6._removed);

  /* 6. 动效结束后节点真的从 DOM 移除（放最后：任何一次 closePriceMenu 都会清掉上一条定时器） */
  withMenu(menuNode());
  const n7 = cur;
  vm.runInContext('closePriceMenu()', sandbox);
  chk('动效期间节点仍在 DOM 里（还没有被删）', !n7._removed && n7._cls.has('pm-closing'));
  setTimeout(() => {
    chk('收起动效结束后（130ms）节点真的从 DOM 移除', n7._removed);
    documentProto.getElementById = origGet;
    console.log(bad ? ('存在失败 ❌ ' + bad + ' 项') : '全部通过 ✅');
    process.exit(bad ? 1 : 0);
  }, 260);
}, 30);
