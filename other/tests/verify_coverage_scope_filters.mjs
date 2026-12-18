/* 验收 · v7.44 覆盖率与耗材页的成员 / 来源筛选（2026-12-17 用户截图）
 *
 * 用户要求：覆盖率与耗材页框选的月份栏要像「云端数据」口径栏一样，可以选择成员和来源。
 *
 * 钉住的判据：
 *   F1 覆盖率页月份栏出现「成员（可多选）」「来源（可多选）」两个下拉（idp='-c'，不与云端口径栏撞 id）；
 *   F2 下拉浮层正常展开、在卡片之上、勾选后不自动收起；
 *   F3 只看成员A：本月概览 / 按打印机 / 按成员 / 趋势 / 逐日 / 订单→覆盖率 / 本周卡 全部只剩成员A的数；
 *      「订单 → 覆盖率」表尾合计与概览同一个数（等效 105 / 200 页）；
 *   F4 再叠加来源=APP：只剩「成员A + APP」的那一单（等效 100 / 100 页 / 5.00%）；
 *   F5 只按来源筛选：成员回「全部成员」时，APP 只剩 APP 的 300 页，wechat 只剩 100 页（含失败单磨损 50）；
 *   F6 失效保护：原始订单未取到时显示「筛选统计中 / 取不到」，不拿全月数字冒充筛选结果；
 *   F7 全选恢复：成员与来源都回到「全部」时，数字与未筛选时逐项一致（400 页 / 等效 125 / 1.56%）；
 *   F8 全程零 JS 异常。
 *
 * 环境：只打本地桩（127.0.0.1），绝不发外网请求。
 */
import { createRequire } from 'node:module';
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';

const require_ = createRequire(import.meta.url);
const { chromium } = require_('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright');

const ROOT = path.resolve(import.meta.dirname, '..', '..');
const FINANCE = path.join(ROOT, 'local_print_tool', 'finance');

const now = new Date();
const pad = (n) => String(n).padStart(2, '0');
const TODAY = `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
const CUR_MONTH = `${now.getFullYear()}-${pad(now.getMonth() + 1)}`;

/* 夹具（全部发生在今天 ⇒ 同时落在本月与本周，月报与本周卡都能验证筛选）：
 *   o1 成员A / 小程序 / sent  / 100 页全采集 等效 5   ⇒ 均覆盖率 0.25%
 *   o2 成员B / APP    / sent  / 200 页全采集 等效 20  ⇒ 均覆盖率 0.50%
 *   o3 成员A / APP    / sent  / 100 页未采集 估算等效 100
 *   o4 成员B / 小程序 / failed/  50 页（只进失败单磨损，不进正常页数/逐单表）
 * 未筛选：正常页 400，等效 125，估算等效 100，估算占比 80.0%，均覆盖率 125×5/400 = 1.56%，磨损 50。
 * 成员A：页 200，等效 105，均覆盖率 2.63%，磨损 0，逐单表 2 行（o3 在前，o1 在后）。
 * 成员A + APP：页 100，等效 100，均覆盖率 5.00%，逐单表 1 行（o3）。
 * APP（全部成员）：页 300，等效 120，均覆盖率 2.00%，磨损 0，逐单表 2 行。
 * 小程序（全部成员）：页 100，等效 5，均覆盖率 0.25%，磨损 50，逐单表 1 行（o1）。
 */
const STORE = {
  config: {
    investRate: 0.05, scoreCap: 15, passwords: {},
    members: [{ id: 'ma', name: '成员A', color: '#4472C4' }, { id: 'mb', name: '成员B', color: '#548235' }],
    orderPrinterMap: {}, purchaseBasis: 'usage',
    printers: [{ id: '101', name: 'HP LaserJet 1020', status: 'active' }],
  },
  records: { expenses: [], income: [], transfers: [], scores: [], wastePaper: {} },
  notes: {}, meta: { version: 2 },
};
const ORDERS = [
  { order_id: 'o1', order_number: 'HN-A1', source: 'wechat', created_at: `${TODAY} 09:00:00`,
    openid: 'local', owner_name: '成员A', printer_id: '101', status: 'sent',
    files: [{ status: 'sent', total_pages: 100, total_sheets: 100, effective_pages: 100, page_count: 100,
              copies: 1, duplex: 'off', total_price: 30, file_name: 'a1.pdf',
              coverage_pages: 100, coverage_equiv: 5, coverage_avg: 5, coverage_source: 'gdi' }] },
  { order_id: 'o2', order_number: 'HN-B1', source: 'app', created_at: `${TODAY} 10:00:00`,
    openid: 'local', owner_name: '成员B', printer_id: '101', status: 'sent',
    files: [{ status: 'sent', total_pages: 200, total_sheets: 200, effective_pages: 200, page_count: 200,
              copies: 1, duplex: 'off', total_price: 60, file_name: 'b1.pdf',
              coverage_pages: 200, coverage_equiv: 20, coverage_avg: 10, coverage_source: 'gdi' }] },
  { order_id: 'o3', order_number: 'HN-A2', source: 'app', created_at: `${TODAY} 11:00:00`,
    openid: 'local', owner_name: '成员A', printer_id: '101', status: 'sent',
    files: [{ status: 'sent', total_pages: 100, total_sheets: 100, effective_pages: 100, page_count: 100,
              copies: 1, duplex: 'off', total_price: 30, file_name: 'a2.pdf' }] },
  { order_id: 'o4', order_number: 'HN-B2', source: 'wechat', created_at: `${TODAY} 12:00:00`,
    openid: 'local', owner_name: '成员B', printer_id: '101', status: 'failed',
    files: [{ status: 'failed', total_pages: 50, total_sheets: 50, effective_pages: 50, page_count: 50,
              copies: 1, duplex: 'off', total_price: 15, file_name: 'b2.pdf' }] },
];

const json = (res, obj) => { res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(obj)); };
let FAIL_RAW = false;

const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://127.0.0.1');
  const p = decodeURIComponent(u.pathname);
  if (!p.startsWith('/api/')) {
    if (p === '/' || p === '/settlement.html') {
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      return res.end(fs.readFileSync(path.join(FINANCE, 'settlement.html'), 'utf8'));
    }
    const file = path.join(FINANCE, p.replace(/^\//, ''));
    if (!fs.existsSync(file)) { res.writeHead(404); return res.end('not found'); }
    res.writeHead(200, { 'Content-Type': 'application/octet-stream' });
    return res.end(fs.readFileSync(file));
  }
  if (p === '/api/health') return json(res, { success: true, cloud: true });
  if (p === '/api/local/finance_auth/status') {
    return json(res, { success: true, modules: {}, needs_setup: [],
                       session: { active: false, modules: [], expires_in: 0 }, session_ttl: 1800,
                       read_only: false, integrity: 'ok' });
  }
  if (p === '/api/proxy/finance/config') {
    if (req.method === 'POST') { res.writeHead(200); res.end('{"success":true,"server_version":3}'); return; }
    return json(res, { success: true, data: STORE });
  }
  if (p === '/api/proxy/pricing') return json(res, { success: true, data: { simplex_price: 0.3, duplex_price: 0.4, cover_page_price: 0.1, delivery_percentages: {}, urgency_prices: {} } });
  if (p === '/api/proxy/admin/statistics/months') return json(res, { success: true, data: { months: [{ month: CUR_MONTH }] } });
  if (p === '/api/proxy/admin/statistics/revenue') {
    if (FAIL_RAW) return json(res, { success: false, message: 'mock failure' });
    const start = u.searchParams.get('start_date') || '';
    const end = u.searchParams.get('end_date') || '';
    const orders = ORDERS.filter((o) => { const d = o.created_at.slice(0, 10); return d >= start && d <= end; });
    return json(res, { success: true, data: { period: {}, revenue_summary: {}, by_user: [], orders } });
  }
  if (p === '/api/proxy/printer/devices') return json(res, { success: true, devices: [] });
  if (p === '/api/local/device') return json(res, { success: true, device: { client_id: 'R7000-1', device_name: 'R7000-AHP10', take_orders: false } });
  if (p === '/api/local/data') return json(res, { success: true, data: null });
  if (p === '/api/local/bindings') return json(res, { success: true, data: {} });
  return json(res, { success: true, data: null });
});

const port = await new Promise((r) => server.listen(0, '127.0.0.1', () => r(server.address().port)));
const browser = await chromium.launch({ args: [`--explicitly-allowed-ports=${port}`] });

const results = [];
const chk = (name, cond, detail) => results.push([name, !!cond, detail === undefined ? '' : String(detail)]);

async function openPage() {
  const ctx = await browser.newContext({ viewport: { width: 1500, height: 1100 }, colorScheme: 'dark', deviceScaleFactor: 1.2 });
  const page = await ctx.newPage();
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e)));
  page.on('console', (m) => { if (m.type() === 'error') errors.push('console: ' + m.text()); });
  await page.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'load' });
  await page.waitForTimeout(500);
  try {
    await page.waitForFunction(() => { try { return usageStateOfMonth(currentKey) === 'ready'; } catch (e) { return false; } }, null, { timeout: 8000 });
  } catch (e) { /* 断言会说清 */ }
  await page.click('#tabNav button[data-tab="coverage"]');
  try {
    await page.waitForFunction(() => {
      const root = document.querySelector('#coverageStatsSection');
      return !!root && !/统计中/.test(root.textContent) && !!(window._cloudData && window._cloudData.orders);
    }, null, { timeout: 8000 });
  } catch (e) { /* 同上 */ }
  await page.waitForTimeout(250);
  return { ctx, page, errors };
}

async function snapshot(page) {
  return page.evaluate(() => {
    const q = (s) => document.querySelector(s);
    const txt = (s) => { const el = q(s); return el ? el.textContent.replace(/\s+/g, ' ').trim() : ''; };
    const sum = q('#coverageStatsSection');
    const sumTxt = sum ? sum.textContent.replace(/\s+/g, ' ') : '';
    const bar = txt('#coverage-month-bar .scope-summary');
    const cov = q('#coverageByOrder');
    const covRows = cov ? Array.from(cov.querySelectorAll('tbody tr.cov-ord')).map((tr) => tr.textContent.replace(/\s+/g, ' ').trim()) : [];
    const covFoot = cov ? (() => { const f = cov.querySelector('tfoot tr'); return f ? Array.from(f.children).map((td) => td.textContent.trim()) : []; })() : [];
    const daily = q('#coverageDaily');
    const dailyRows = daily ? daily.querySelectorAll('tbody tr').length : 0;
    const weekly = (sumTxt.match(/本周 [^本]*/) || [''])[0];
    return {
      bar,
      sumTxt,
      barText: txt('#coverage-month-bar'),
      overview: (sumTxt.match(/本月概览.*?估算页占比 [\d.]+%/) || [''])[0],
      printer: (sumTxt.match(/按打印机.*?趋势（最近/) || [''])[0],
      member: (sumTxt.match(/按成员.*?趋势（最近/) || [''])[0],
      trend: (sumTxt.match(/趋势（最近.*?本周 /) || [''])[0],
      weekly,
      covRows,
      covFoot,
      dailyRows,
      ddCount: document.querySelectorAll('#coverage-month-bar .dd-btn').length,
      ddIds: Array.from(document.querySelectorAll('#coverage-month-bar .dd-panel')).map((d) => d.id),
      scopeMembers: _scopeMembers,
      scopeSources: _scopeSources,
    };
  });
}

const { ctx, page, errors } = await openPage();
const base = await snapshot(page);

/* F1：筛选条控件就位 */
chk('F1a 覆盖率页月份栏有两个多选下拉（成员 + 来源），文案与云端口径栏一致',
  base.ddCount === 2 && /成员（可多选）/.test(base.barText) && /来源（可多选）/.test(base.barText)
  && /全部成员/.test(base.barText) && /全部来源/.test(base.barText),
  JSON.stringify({ ddCount: base.ddCount, text: base.barText.slice(0, 220) }));
chk('F1b 覆盖率页的浮层用独立 id（dd-members-c / dd-sources-c），不与云端口径栏撞车',
  base.ddIds.indexOf('dd-members-c') >= 0 && base.ddIds.indexOf('dd-sources-c') >= 0, base.ddIds.join(','));
chk('F0 未筛选基线：400 页 / 等效 125 / 均覆盖率 1.56% / 逐单 3 行 / 本周 400 页',
  /等效页 125/.test(base.overview) && /总页数 400/.test(base.overview) && /均覆盖率 1\.56%/.test(base.overview)
  && base.covRows.length === 3 && /页数 400/.test(base.weekly) && /等效 125\.0 页/.test(base.weekly),
  JSON.stringify({ overview: base.overview, weekly: base.weekly, rows: base.covRows.length }));

/* F2：真实点开成员下拉 —— 浮层可见、盖在下面的卡片之上、并且不透明 */
await page.locator('#coverage-month-bar .dd-btn').first().click();
await page.waitForTimeout(200);
const panel = await page.evaluate(() => {
  const p = document.getElementById('dd-members-c');
  if (!p) return { err: 'missing' };
  const r = p.getBoundingClientRect();
  const hit = document.elementFromPoint(Math.round(r.left + r.width / 2), Math.round(r.top + Math.min(40, r.height / 2)));
  return {
    display: p.style.display,
    hitInPanel: !!(hit && hit.closest && hit.closest('#dd-members-c')),
    bg: getComputedStyle(p).backgroundColor,
    z: getComputedStyle(p).zIndex,
    opts: Array.from(p.querySelectorAll('.dd-opt')).map((l) => l.textContent.trim()),
  };
});
chk('F2a 点开「成员（可多选）」后 #dd-members-c 展开（display:block）',
  panel.display === 'block', JSON.stringify(panel));
chk('F2b 浮层画在下面的卡片之上（重叠点命中浮层）且背景不透明',
  panel.hitInPanel === true && !!panel.bg && panel.bg !== 'transparent' && !/rgba\(0, 0, 0, 0\)/.test(panel.bg),
  JSON.stringify(panel));

/* 点「清空」→ 只剩勾选成员A；此时下拉必须保持展开 */
await page.locator('#dd-members-c .dd-head button').nth(1).click();
await page.waitForTimeout(150);
const cleared = await page.evaluate(() => ({
  open: (document.getElementById('dd-members-c') || {}).style.display,
  checked: Array.from(document.querySelectorAll('#dd-members-c .dd-opt input')).map((i) => i.checked),
  members: _scopeMembers,
}));
chk('F2c 点「清空」后浮层仍展开、选项全部未勾选（空集 ⇒ 无匹配数据）',
  cleared.open === 'block' && cleared.checked.length === 2 && cleared.checked.every((c) => c === false)
  && cleared.members && Object.keys(cleared.members).length === 0, JSON.stringify(cleared));

await page.locator('#dd-members-c .dd-opt').first().locator('input').click();
await page.waitForTimeout(200);
const onlyA = await snapshot(page);
const onlyAOpen = await page.evaluate(() => (document.getElementById('dd-members-c') || {}).style.display);
chk('F3a 勾选成员A：本月概览只剩 A 的数（200 页 / 等效 105 / 2.63%）',
  /等效页 105/.test(onlyA.overview) && /总页数 200/.test(onlyA.overview) && /均覆盖率 2\.63%/.test(onlyA.overview),
  onlyA.overview);
chk('F3b 按打印机卡跟着筛（等效 105 页），按成员卡只列成员A、不出现成员B',
  /等效 105 页/.test(onlyA.printer) && /成员A：等效 105 页/.test(onlyA.member) && onlyA.member.indexOf('成员B') < 0,
  JSON.stringify({ printer: onlyA.printer, member: onlyA.member }));
chk('F3c 趋势只剩成员A打印的那一天（12-17 合计 105.0 等效），逐日明细 1 天、失败单磨损不出现（B 的失败单被筛掉）',
  /105\.0 等效/.test(onlyA.trend) && onlyA.trend.indexOf('200.0 等效') < 0 && onlyA.dailyRows === 1
  && (onlyA.sumTxt.match(/本周 [^本]*/) || [''])[0].indexOf('失败单磨损') < 0,
  JSON.stringify({ trend: onlyA.trend.slice(0, 140), dailyRows: onlyA.dailyRows }));
chk('F3d 订单 → 覆盖率只剩 2 行（HN-A2 / HN-A1），表尾合计 = 概览（200 页 / 等效 105 / 2.63%）',
  onlyA.covRows.length === 2 && onlyA.covRows[0].indexOf('HN-A2') >= 0 && onlyA.covRows[1].indexOf('HN-A1') >= 0
  && onlyA.covRows.join(' ').indexOf('HN-B1') < 0
  && onlyA.covFoot[3] === '200' && onlyA.covFoot[7] === '105' && onlyA.covFoot[6] === '2.63%', JSON.stringify(onlyA.covFoot));
chk('F3e 本周卡同样服从成员筛选（200 页 / 等效 105.0 页），口径摘要写明成员A',
  /页数 200/.test(onlyA.weekly) && /等效 105\.0 页/.test(onlyA.weekly) && /成员A/.test(onlyA.bar) && onlyA.bar.indexOf('全部成员') < 0,
  JSON.stringify({ weekly: onlyA.weekly, bar: onlyA.bar }));
chk('F3f 勾选后浮层保持展开、成员A已选中（可连续多选，不用每次重开）',
  onlyAOpen === 'block' && onlyA.scopeMembers && onlyA.scopeMembers['member:ma'] === true
  && Object.keys(onlyA.scopeMembers).length === 1, JSON.stringify({ open: onlyAOpen, sel: onlyA.scopeMembers }));

/* 收起成员下拉，打开来源下拉：清空 → 勾 APP */
await page.locator('#coverage-month-bar .dd-btn').first().click();
await page.waitForTimeout(100);
await page.locator('#coverage-month-bar .dd-btn').nth(1).click();
await page.waitForTimeout(150);
const srcPanel = await page.evaluate(() => {
  const p = document.getElementById('dd-sources-c');
  return p ? { open: p.style.display, opts: Array.from(p.querySelectorAll('.dd-opt')).map((l) => l.textContent.trim()) } : null;
});
chk('F4a 「来源（可多选）」下拉可展开，选项含小程序 / APP / 本地 / 外部监视',
  !!srcPanel && srcPanel.open === 'block' && srcPanel.opts.indexOf('APP') >= 0 && srcPanel.opts.indexOf('小程序') >= 0,
  JSON.stringify(srcPanel));
await page.locator('#dd-sources-c .dd-head button').nth(1).click();
await page.waitForTimeout(120);
await page.locator('#dd-sources-c .dd-opt').filter({ hasText: /^APP$/ }).locator('input').click();
await page.waitForTimeout(200);
const aApp = await snapshot(page);
chk('F4b 成员A + 来源 APP：只剩「成员A 的 APP 单」（100 页 / 等效 100 / 5.00%），逐单 1 行 HN-A2',
  /等效页 100/.test(aApp.overview) && /总页数 100/.test(aApp.overview) && /均覆盖率 5\.00%/.test(aApp.overview)
  && aApp.covRows.length === 1 && aApp.covRows[0].indexOf('HN-A2') >= 0
  && aApp.covFoot[3] === '100' && aApp.covFoot[7] === '100', JSON.stringify({ ov: aApp.overview, foot: aApp.covFoot }));
chk('F4c 口径摘要同时写出成员A与 APP，本周卡也只剩 100 页 / 等效 100.0 页',
  /成员A/.test(aApp.bar) && /APP/.test(aApp.bar) && /页数 100/.test(aApp.weekly) && /等效 100\.0 页/.test(aApp.weekly),
  JSON.stringify({ bar: aApp.bar, weekly: aApp.weekly }));

/* 成员回到全选（保留来源 APP）*/
await page.locator('#coverage-month-bar .dd-btn').first().click();
await page.waitForTimeout(120);
await page.locator('#dd-members-c .dd-head button').first().click();
await page.waitForTimeout(200);
const appAll = await snapshot(page);
chk('F5a 只按来源=APP（成员=全部）：300 页 / 等效 120 / 均覆盖率 2.00%，逐单 2 行',
  /等效页 120/.test(appAll.overview) && /总页数 300/.test(appAll.overview) && /均覆盖率 2\.00%/.test(appAll.overview)
  && appAll.covRows.length === 2 && /页数 300/.test(appAll.weekly) && /全部成员/.test(appAll.bar),
  JSON.stringify({ ov: appAll.overview, rows: appAll.covRows.length, bar: appAll.bar }));

/* 来源切到只选「小程序」：失败单磨损 50 必须跟着来源筛（来自成员B的小程序失败单） */
await page.locator('#coverage-month-bar .dd-btn').nth(1).click();
await page.waitForTimeout(120);
await page.locator('#dd-sources-c .dd-head button').nth(1).click();
await page.waitForTimeout(120);
await page.locator('#dd-sources-c .dd-opt').filter({ hasText: /^小程序$/ }).locator('input').click();
await page.waitForTimeout(200);
const wxAll = await snapshot(page);
chk('F5b 只按来源=小程序：100 页 / 等效 5 / 0.25%，逐单 1 行 HN-A1；本周卡带失败单磨损 50',
  /等效页 5/.test(wxAll.overview) && /总页数 100/.test(wxAll.overview) && /均覆盖率 0\.25%/.test(wxAll.overview)
  && wxAll.covRows.length === 1 && wxAll.covRows[0].indexOf('HN-A1') >= 0
  && /失败单磨损 50/.test(wxAll.weekly) && /页数 100/.test(wxAll.weekly) && /小程序/.test(wxAll.bar) && !/全部来源/.test(wxAll.bar),
  JSON.stringify({ ov: wxAll.overview, weekly: wxAll.weekly, bar: wxAll.bar }));

/* 来源全选 → 应还原未筛选基线 */
await page.locator('#dd-sources-c .dd-head button').first().click();
await page.waitForTimeout(200);
const reset = await snapshot(page);
chk('F7 成员与来源都回到「全部」后，与未筛选基线逐项一致（400 页 / 等效 125 / 1.56% / 行数 3 / 周 400 页）',
  /等效页 125/.test(reset.overview) && /总页数 400/.test(reset.overview) && /均覆盖率 1\.56%/.test(reset.overview)
  && reset.covRows.length === 3 && reset.covRows[0].indexOf('HN-B2') < 0
  && /页数 400/.test(reset.weekly) && /等效 125\.0 页/.test(reset.weekly)
  && /全部成员/.test(reset.bar) && /全部来源/.test(reset.bar) && reset.scopeMembers === null && reset.scopeSources === null,
  JSON.stringify({ ov: reset.overview, weekly: reset.weekly, bar: reset.bar }));

/* F9：已结清冻结月的筛选必须只用冻结快照自己的数（不读冻结后改过的线上订单） */
const frozen = await page.evaluate(() => {
  const keepM = _scopeMembers, keepS = _scopeSources;
  _scopeMembers = { 'member:ma': true }; _scopeSources = { app: true };
  const u = usageOfMonth(currentKey);
  const sm = window._usageSummaryForSnapshot(u);
  const f = _coverageUsageFromFrozen(currentKey, sm);
  const first = (sm.covOrders || [{}])[0];
  const out = {
    marker: sm.covFilterable,
    first: { mk: first.mk, src: first.src, pid: first.pid },
    pages: f.pages, equiv: f.equivPages, orders: f.orders, cov: f.covOrders.length,
    rows: f.covOrders.map((o) => o.no),
    byPrinter: f.equivByPrinter['101'],
  };
  /* 旧快照（covOrders 没有 fe 的成员/来源元数据、也没有 covFilterable）⇒ _coverageUsageFor 返回 undefined */
  _scopeMembers = { 'member:ma': true }; _scopeSources = null;
  STORE.records.settled = STORE.records.settled || {};
  STORE.records.settled[currentKey] = { snapshot: { result: { usage: { covOrders: [{ no: 'OLD-1', p: 10, e: 1, d: currentKey + '-01' }] } } } };
  out.legacy = _coverageUsageFor(currentKey, STORE.records.settled[currentKey].snapshot.result.usage);
  delete STORE.records.settled[currentKey];
  _scopeMembers = keepM; _scopeSources = keepS;
  return out;
});
chk('F9a 新结清快照带筛选元数据（covFilterable=1，covOrders 每条有 mk/src/pid）',
  frozen.marker === 1 && frozen.first.mk === 'member:ma' && frozen.first.src === 'wechat' && frozen.first.pid === '101',
  JSON.stringify(frozen.first));
chk('F9b 冻结月按「成员A + APP」只从快照筛：100 页 / 等效 100 / 1 单 HN-A2，打印机归属也保留',
  frozen.pages === 100 && frozen.equiv === 100 && frozen.orders === 1 && frozen.cov === 1
  && frozen.rows[0] === 'HN-A2' && frozen.byPrinter === 100, JSON.stringify(frozen));
chk('F9c 旧版结清快照（无 mk/src 元数据）筛选时返回 undefined ⇒ 页面走「旧快照不支持筛选」提示，不读线上新单',
  frozen.legacy === undefined, String(frozen.legacy));

/* F8：静态守卫 —— 来源下拉仅在云端模式出现（本地模式没有来源维度），与 _renderScopeBar 同口径 */
const SRC = fs.readFileSync(path.join(FINANCE, 'settlement.html'), 'utf8');
chk('F6 源码守卫：覆盖率口径栏来源下拉受 FINANCE_MODE !== \'local\' 门控；无原始订单时不冒充筛选结果',
  /if \(scopeIdp\) \{[\s\S]{0,260}_renderScopeDD\('members', scopeIdp\);[\s\S]{0,120}FINANCE_MODE !== 'local'[\s\S]{0,80}_renderScopeDD\('sources', scopeIdp\)/.test(SRC)
  && /if \(!raw\) return null;/.test(SRC) && /filterMissing/.test(SRC),
  '静态判据未命中');
chk('F8 全程零 JS 异常', errors.length === 0, errors.slice(0, 3).join(' | '));

await ctx.close();

/* F6b：原始订单取不到时（接口 success:false），筛选态必须明确报「没取到」，不能显示全月数字或 0 冒充 */
{
  FAIL_RAW = true;
  const ctx2 = await browser.newContext({ viewport: { width: 1500, height: 1100 }, colorScheme: 'dark' });
  const page2 = await ctx2.newPage();
  const errs2 = [];
  page2.on('pageerror', (e) => errs2.push(String(e)));
  await page2.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'load' });
  await page2.waitForTimeout(500);
  await page2.click('#tabNav button[data-tab="coverage"]');
  await page2.waitForTimeout(900);
  /* 先选成员A（即使全月用量没取到，筛选态也应给出明确空态） */
  await page2.evaluate(() => { _scopeMembers = { 'member:ma': true }; renderCoverage(); });
  await page2.waitForTimeout(200);
  const miss = await page2.evaluate(() => ({
    sum: (document.querySelector('#coverage-month-bar .scope-summary') || {}).textContent || '',
    body: (document.querySelector('#coverageStatsSection') || {}).textContent || '',
    hasCovTable: !!document.querySelector('#coverageByOrder'),
  }));
  chk('F6b 原始订单取不到时：摘要说「筛选数据未取到」，正文提示重新统计，不渲染全月/0 数据表',
    /筛选数据未取到/.test(miss.sum) && /没取到/.test(miss.body) && !miss.hasCovTable,
    JSON.stringify(miss));
  chk('F6c 失败路径零未捕获 JS 异常', errs2.length === 0, errs2.slice(0, 3).join(' | '));
  await ctx2.close();
}

await browser.close();
server.close();

const fails = results.filter((r) => !r[1]);
for (const [name, ok, detail] of results) console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name}${detail ? '  -- ' + detail.slice(0, 300) : ''}`);
console.log('\n' + '='.repeat(60));
console.log(`已跑断言 ${results.length} 项，失败 ${fails.length} 项`);
if (fails.length) { console.log('覆盖率页成员/来源筛选验收：失败 ❌'); process.exit(1); }
console.log('覆盖率页成员/来源筛选验收：全部通过 ✅');
