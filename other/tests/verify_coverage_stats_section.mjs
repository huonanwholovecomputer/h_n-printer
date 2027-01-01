#!/usr/bin/env node
/**
 * verify_coverage_stats_section.mjs —— 覆盖率 P3 验收（结算页「覆盖率与耗材」）
 *
 * 钉住 docs/开发计划_覆盖率采集与理论页数耗材口径_2026-12-02.md §6.2 + §3：
 *   A1 本月概览四件套：均覆盖率 / 等效页 / 总页数 / 估算页占比，全部由 usage 现算；
 *   A2 均覆盖率 = 等效页 × 5 ÷ 总页数（等效页 = Σ覆盖率 / 5%）—— 不是库里的平均列；
 *   A3 按打印机：归属到机台、显示余量（联动长期耗材台账的 remainingUnits）；
 *   A4 按成员：每人的等效页与均覆盖率；
 *   A5 趋势：最近日期的逐日等效页；
 *   A6 估算占比 > 10% 时必须给出「按 5% 估算」提示（不许静默当实测）；
 *   A7 变异自证：分子改用物理页（不是等效页）⇒ 概览立刻变 400 / 5.00%（验收能红）。
 *   A8 v7.40：这一块在标题栏是**独立标签页**（收支清算里不再有它，也不再有折叠壳）；
 *   A12 逐日明细表与趋势/概览同源（逐日页数 / 等效页 / 估算占比 / 失败单磨损 + 合计）；
 *   A13 「🔄 重新统计」真的清缓存重取一次（不是只重绘）。
 *   A14 v7.42：新增「订单 → 覆盖率」逐单表 —— 一行一单（页数 / 采集页 / 估算页 / 均覆盖率 / 等效页），
 *          失败单不进表，表尾合计与「本月概览」同一个数；
 *   A15 v7.42：点开「N 份文件」就地展开逐文件覆盖率（默认收起、只展开点的那一单；
 *          展开行是 colspan 里的 grid ⇒ 展开时每一列零位移，照订单明细的做法）；
 *   A16 v7.42：逐单/逐文件覆盖率进结清快照（_usageSummaryForSnapshot 之后还认得出来）。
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
const SRC = fs.readFileSync(path.join(FINANCE, 'settlement.html'), 'utf8');

const now = new Date();
const CUR = new Date(now.getFullYear(), now.getMonth(), 1);
const CUR_MONTH = `${CUR.getFullYear()}-${String(CUR.getMonth() + 1).padStart(2, '0')}`;
const PURCHASE_DAY = `${CUR_MONTH}-01`;
const DAY1 = `${CUR_MONTH}-06`;
const DAY2 = `${CUR_MONTH}-07`;
const DAY1_LABEL = DAY1.slice(5);   // 页面按 MM-DD 显示，月份取当前月而不是写死 12 月
const DAY2_LABEL = DAY2.slice(5);

/* 夹具：
   订单1（成员A，200 页，全采集）等效 10 页；订单2（成员B，200 页，未采集）估算 200 等效；
   订单3（成员B，失败 50 页）只进磨损（估算，不计正常用量）。
   ⇒ 正常页数 400、等效页 210、估算 200 ⇒ 均覆盖率 210×5/400 = 2.62%、估算占比 95.24%。
   硒鼓：rated_pages 2000，本月用掉 210 等效 + 50 页失败单磨损（1:1 估算）⇒ 余量约 1740 等效页。 */
const STORE = {
  config: {
    investRate: 0.05, scoreCap: 15, passwords: {},
    members: [{ id: 'ma', name: '成员A', color: '#4472C4' }, { id: 'mb', name: '成员B', color: '#548235' }],
    orderPrinterMap: {}, purchaseBasis: 'usage',
    printers: [{ id: '101', name: 'HP LaserJet 1020', status: 'active' }],
  },
  records: {
    expenses: [
      { id: 'e1', date: PURCHASE_DAY, item: '硒鼓 CF248A', amount: 100, payer: 'ma', kind: 'toner',
        units: 2000, rated_pages: 2000, rated_pages_source: 'manual', ref_coverage: 5, printer_id: '101' },
    ],
    income: [], transfers: [], scores: [], wastePaper: {},
  },
  notes: {}, meta: { version: 2 },
};

const ORDERS = [
  { order_id: 'o1', order_number: 'HN-1', created_at: `${DAY1} 10:00:00`, openid: 'local', owner_name: '成员A',
    printer_id: '101', status: 'sent',
    files: [{ status: 'sent', total_pages: 200, total_sheets: 200, effective_pages: 200, page_count: 200,
              copies: 1, duplex: 'off', total_price: 60, file_name: 'a.pdf',
              coverage_pages: 200, coverage_equiv: 10, coverage_avg: 5, coverage_source: 'gdi' }] },
  { order_id: 'o2', order_number: 'HN-2', created_at: `${DAY2} 10:00:00`, openid: 'local', owner_name: '成员B',
    printer_id: '101', status: 'sent',
    files: [{ status: 'sent', total_pages: 200, total_sheets: 200, effective_pages: 200, page_count: 200,
              copies: 1, duplex: 'off', total_price: 60, file_name: 'b.pdf' }] },
  { order_id: 'o3', order_number: 'HN-3', created_at: `${DAY2} 11:00:00`, openid: 'local', owner_name: '成员B',
    printer_id: '101', status: 'failed',
    files: [{ status: 'failed', total_pages: 50, total_sheets: 25, effective_pages: 50, page_count: 50,
              copies: 1, duplex: 'on', total_price: 20, file_name: 'c.pdf' }] },
];

let MUTATE = null;
function makeHtml(mutate) {
  if (!mutate) return SRC;
  if (mutate === 'equiv-as-pages') {
    const re = /eqSum \+= fe\.equiv;/;
    if (!re.test(SRC)) throw new Error('变异失败：没找到 eqSum 累加（源码格式变了？）');
    return SRC.replace(re, 'eqSum += fe.pages;');
  }
  throw new Error('未知变异: ' + mutate);
}

const json = (res, obj) => { res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(obj)); };

const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://127.0.0.1');
  const p = decodeURIComponent(u.pathname);
  if (!p.startsWith('/api/')) {
    if (p === '/' || p === '/settlement.html') {
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      return res.end(makeHtml(MUTATE));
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

async function openPage(mutate) {
  MUTATE = mutate || null;
  const ctx = await browser.newContext({ viewport: { width: 1500, height: 1100 }, colorScheme: 'light', deviceScaleFactor: 1.2 });
  const page = await ctx.newPage();
  const errors = [];
  const reqs = [];
  page.on('pageerror', (e) => errors.push(String(e)));
  page.on('console', (m) => { if (m.type() === 'error') errors.push('console: ' + m.text()); });
  page.on('request', (r) => {
    if (r.url().indexOf('/admin/statistics/revenue') >= 0) reqs.push(r.url());
  });
  await page.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'load' });
  await page.waitForTimeout(500);
  /* 用量统计是异步的：等到本月 usage 就绪再切页（否则偶尔读到 loading 态）。 */
  try {
    await page.waitForFunction(() => {
      try { return usageStateOfMonth(currentKey) === 'ready'; }
      catch (e) { return false; }
    }, { timeout: 8000 });
  } catch (e) { /* 超时也继续：断言会把失败原因说清楚 */ }
  /* v7.40：覆盖率与耗材是标题栏的独立标签页，不再是收支清算里的折叠块 */
  await page.click('#tabNav button[data-tab="coverage"]');
  try {
    await page.waitForFunction(() => {
      const root = document.querySelector('#coverageStatsSection');
      return !!root && !/统计中/.test(root.textContent);
    }, { timeout: 8000 });
  } catch (e) { /* 同上：让断言报出真实原因 */ }
  await page.waitForTimeout(200);
  return { ctx, page, errors, reqs };
}

/* ───────────── 正常源码 ───────────── */
{
  const { ctx, page, errors, reqs } = await openPage(null);

  const logic = await page.evaluate(() => {
    const r = calcMonthWithUsage(currentKey);
    const am = r.amort || {};
    const lot = (am.lots || []).find((x) => x.id === 'e1');
    const root = document.querySelector('#coverageStatsSection');
    const text = root ? root.textContent.replace(/\s+/g, ' ') : '';
    return {
      hasSection: !!root,
      text,
      pages: (r.usage || {}).pages,
      equiv: (r.usage || {}).equivPages,
      lot: lot && { ratedPages: lot.ratedPages, remainingUnits: lot.remainingUnits },
      pct: (r.usage || {}).pages ? ((r.usage || {}).equivPages * 5 / (r.usage || {}).pages) : -1,
    };
  });

  chk('A0 「覆盖率与耗材」区块存在', logic.hasSection === true);
  chk('A1 本月概览：等效页 210 · 总页数 400（等效页只认 sent 子文件的覆盖率）',
    logic.equiv === 210 && logic.pages === 400, `equiv=${logic.equiv} pages=${logic.pages}`);
  chk('A2 均覆盖率 = 210×5÷400 = 2.62%（按等效页现算，不读库里的平均列）',
    /均覆盖率 2.63%/.test(logic.text), logic.text.slice(0, 240));
  chk('A2b 估算页占比 95.24%（200 估算 ÷ 210 等效）', /估算页占比 95.2%/.test(logic.text), logic.text.slice(0, 240));
  chk('A3 按打印机：HP LaserJet 1020 · 等效 210 页', /HP LaserJet 1020：均覆盖率 2.63% · 等效 210 页/.test(logic.text), logic.text.slice(0, 400));
  chk('A3b 按打印机：余量联动台账 ≈ 1,740 等效页',
    /余量约 1,740 等效页/.test(logic.text) && logic.lot && logic.lot.ratedPages === 2000, logic.text.slice(0, 500));
  chk('A4 按成员：成员A 等效 10 页 · 均覆盖率 0.25%', /成员A：等效 10 页 · 均覆盖率 0\.25%/.test(logic.text), logic.text.slice(0, 600));
  chk('A4b 按成员：成员B 等效 200 页 · 均覆盖率 5.00%', /成员B：等效 200 页 · 均覆盖率 5\.00%/.test(logic.text), logic.text.slice(0, 600));
  chk('A5 趋势：两个有打印的日期出现在逐日条形里，且带等效数',
    logic.text.includes(DAY1_LABEL) && logic.text.includes(DAY2_LABEL)
    && /10\.0 等效/.test(logic.text), logic.text.slice(-400));
  chk('A6 估算占比 > 10% ⇒ 明确提示「按 5% 估算」', /按 5% 估算/.test(logic.text) && /没有真实覆盖率数据/.test(logic.text), logic.text.slice(-300));
  /* 周报（§6.3）：本周卡 + 一键导出 Markdown（固定四块、无表情符号） */
  const wk = await page.evaluate(() => {
    const root = document.querySelector('#coverageStatsSection');
    const txt = root ? root.textContent.replace(/\s+/g, ' ') : '';
    let md = '';
    try { md = _covWeekMarkdown(); } catch (e) { md = 'ERR:' + e.message; }
    const range = _isoWeekRange(0);
    return { txt, md, key: range.key, start: range.start, end: range.end };
  });
  chk('A10 本周卡存在：ISO 周键 + 日期区间 + 「导出本周 Markdown」按钮',
    new RegExp(wk.key).test(wk.txt) && /导出本周 Markdown/.test(wk.txt)
    && /^\d{4}-\d{2}-\d{2}$/.test(wk.start) && /^\d{4}-\d{2}-\d{2}$/.test(wk.end), JSON.stringify({ key: wk.key, start: wk.start, end: wk.end }));
  chk('A11 周报 Markdown 固定四块（概览 / 按打印机 / 按成员 / 硒鼓余量）',
    /## 1\. 本周概览/.test(wk.md) && /## 2\. 按打印机/.test(wk.md) && /## 3\. 按成员/.test(wk.md)
    && /## 4\. 硒鼓余量/.test(wk.md) && /口径：等效页 = 覆盖率 \/ 5%/.test(wk.md), wk.md.slice(0, 200));
  chk('A11b 周报 Markdown 不含表情符号（可直接粘贴）',
    !/[\u{1F300}-\u{1FAFF}\u{2600}-\u{27BF}]/u.test(wk.md), (wk.md.match(/[\u{1F300}-\u{1FAFF}\u{2600}-\u{27BF}]/gu) || []).join(''));
  chk('A7 全程零 JS 异常', errors.length === 0, errors.slice(0, 3).join(' | '));

  const alarm = await page.evaluate(() => {
    const btn = document.querySelector('#tabNav button[data-tab="coverage"]');
    const sec = document.querySelector('#coverageStatsSection');
    return {
      hasBtn: !!btn && /覆盖率与耗材/.test(btn.textContent),
      active: !!btn && btn.classList.contains('on'),
      pane: !!document.querySelector('#tab-coverage'),
      inDash: !!document.querySelector('#tab-dash #coverageStatsSection'),
      folded: !!(sec && sec.classList.contains('cs')),
      hasDaily: !!document.querySelector('#coverageDaily'),
    };
  });
  chk('A8 v7.40：覆盖率与耗材是独立标签页（收支清算里不再有它，内容也不再折叠）',
      alarm.hasBtn && alarm.active && alarm.pane && !alarm.inDash && !alarm.folded,
      JSON.stringify(alarm));

  /* 逐日明细（v7.40）：与趋势/概览同源 —— 06 日 200 页全采集、07 日 200 页全估算 */
  const daily = await page.evaluate(() => {
    const root = document.querySelector('#coverageDaily');
    if (!root) return null;
    const rows = Array.prototype.slice.call(root.querySelectorAll('tbody tr'));
    const foot = root.querySelector('tfoot tr');
    return {
      n: rows.length,
      cells: rows.map((tr) => Array.prototype.map.call(tr.children, (td) => td.textContent.trim())),
      foot: foot ? foot.textContent.replace(/\s+/g, ' ').trim() : '',
    };
  });
  chk('A12a 逐日明细两天（12-06 全采集 / 12-07 全估算），页数 200 + 200，07 日失败单磨损 50',
      !!daily && daily.n === 2 && daily.cells[0][0].includes(DAY1_LABEL) && daily.cells[0][1] === '200'
      && daily.cells[1][0].includes(DAY2_LABEL) && daily.cells[1][1] === '200' && daily.cells[1][5] === '50',
      daily && daily.cells);
  chk('A12b 逐日明细：06 日均覆盖率 0.25%（10 等效）、07 日 5.00% 且估算占比 100.0%',
      !!daily && daily.cells[0][3] === '0.25%' && daily.cells[1][3] === '5.00%'
      && daily.cells[1][6] === '100.0%', daily && daily.cells);
  chk('A12c 逐日合计 = 月报口径（400 页 / 210 等效 / 2.63% / 估算 95.2% / 磨损 50）',
      !!daily && /400 页/.test(daily.foot) && /210/.test(daily.foot) && /2\.63%/.test(daily.foot)
      && /95\.2%/.test(daily.foot) && /50/.test(daily.foot), daily && daily.foot);

  /* ══ A14/A15/A16：「订单 → 覆盖率」逐单 + 逐文件（v7.42） ══
     夹具：o1 = 200 页全采集（等效 10）⇒ 0.25%；o2 = 200 页全未采集（等效 200）⇒ 5.00%；
     o3 = 失败单 50 页 —— 只进磨损，**不许**出现在这张表里。
     表尾合计必须与「本月概览」同一组数（400 页 / 210 等效 / 2.63%），两处说两个数就是漂移。
     A15c 是 2026-12-11 的现场回归：展开文件行时列宽被超长中文文件名重算，右边所有列整体位移
     （实测 21~90px）。现在照「订单明细」用固定布局 + colspan 里塞 grid，展开时每一列必须**零位移**。 */
  const cov = await page.evaluate(() => {
    const root = document.querySelector('#coverageByOrder');
    if (!root) return null;
    const rows = Array.prototype.slice.call(root.querySelectorAll('tbody tr.cov-ord'));
    const fileRows = Array.prototype.slice.call(root.querySelectorAll('tbody tr.cov-files'));
    const foot = root.querySelector('tfoot tr');
    return {
      has: true,
      n: rows.length,
      cells: rows.map((tr) => Array.prototype.map.call(tr.children, (td) => td.textContent.trim())),
      /* 展开行：一个 colspan 单元格 + 里面的 grid（结构判据，不是文案） */
      files: fileRows.map((tr) => ({
        okey: tr.getAttribute('data-okey'),
        colspan: (tr.children[0] || {}).colSpan || 0,
        open: tr.classList.contains('open'),
        display: getComputedStyle(tr).display,
        lines: Array.prototype.slice.call(tr.querySelectorAll('.cov-file-grid.cov-sub-row')).map((d) =>
          Array.prototype.map.call(d.children, (x) => x.textContent.trim())),
      })),
      foot: foot ? foot.textContent.replace(/\s+/g, ' ').trim() : '',
      footCells: foot ? Array.prototype.map.call(foot.children, (td) => td.textContent.trim()) : [],
      txt: root.textContent.replace(/\s+/g, ' '),
      /* 行高：与「订单 → 打印机」一样必须等高 */
      heights: Array.prototype.slice.call(root.querySelectorAll('tbody tr.cov-ord'))
        .map((tr) => Math.round(tr.getBoundingClientRect().height)),
      heads: Array.prototype.slice.call(root.querySelectorAll('thead th'))
        .map((th) => Math.round(th.getBoundingClientRect().left)),
      snap: (() => {
        try {
          const sm = window._usageSummaryForSnapshot(window.usageOfMonth(window.currentKey));
          return { n: (sm.covOrders || []).length, files: ((sm.covOrders || [])[0] || {}).f || null };
        } catch (e) { return { err: String(e) }; }
      })(),
    };
  });
  chk('A14a 「订单 → 覆盖率」表存在：两单各一行（最近一单在最上面），失败单不进表',
      !!cov && cov.has && cov.n === 2 && /HN-2/.test(cov.cells[0][1]) && /HN-1/.test(cov.cells[1][1])
      && cov.txt.indexOf('HN-3') < 0, cov && cov.cells);
  chk('A14b 逐单数字：HN-2 = 200 页 / 采集 — / 估算 200 / 5.00% / 等效 200；HN-1 = 200 / 200 / — / 0.25% / 10',
      !!cov && cov.cells[0][3] === '200' && cov.cells[0][4] === '—' && cov.cells[0][5].indexOf('200') === 0
      && cov.cells[0][6] === '5.00%' && cov.cells[0][7] === '200'
      && cov.cells[1][3] === '200' && cov.cells[1][4] === '200' && cov.cells[1][5] === '—'
      && cov.cells[1][6] === '0.25%' && cov.cells[1][7] === '10', cov && cov.cells);
  chk('A14c 表尾合计 = 本月概览同一个数（400 页 / 采集 200 / 估算 200 / 2.63% / 210 等效）',
      !!cov && cov.footCells[3] === '400' && cov.footCells[4] === '200' && cov.footCells[5] === '200'
      && cov.footCells[6] === '2.63%' && cov.footCells[7] === '210', cov && cov.footCells);
  chk('A14d 所有行等高（行距与「订单 → 打印机」一致，不再一行高一行矮）',
      !!cov && cov.heights.length >= 2
      && (Math.max.apply(null, cov.heights) - Math.min.apply(null, cov.heights)) <= 1,
      cov && cov.heights);
  chk('A15a 逐文件默认全部收起（display:none + 无 .open；一个月几百单不许一进页面就铺开）',
      !!cov && cov.files.length === 2
      && cov.files.every((f) => f.open === false && f.display === 'none')
      && cov.files.every((f) => f.colspan === 9), cov && cov.files);
  chk('A16 逐单/逐文件覆盖率进得了结清快照（_usageSummaryForSnapshot 之后还在）',
      !!cov && cov.snap && cov.snap.n === 2 && Array.isArray(cov.snap.files) && cov.snap.files.length === 1,
      cov && cov.snap);
  /* 点开第一单的「N 份文件」⇒ 只展开这一单的文件行，另一单仍然收起 */
  await page.click('#coverageByOrder tbody tr.cov-ord button');
  await page.waitForTimeout(200);
  const covOpen = await page.evaluate(() => {
    const root = document.querySelector('#coverageByOrder');
    const rows = Array.prototype.slice.call(root.querySelectorAll('tbody tr.cov-files'));
    return {
      open: rows.filter((r) => r.classList.contains('open')).map((r) => ({
        display: getComputedStyle(r).display === 'table-row',
        lines: Array.prototype.slice.call(r.querySelectorAll('.cov-file-grid.cov-sub-row')).map((d) =>
          Array.prototype.map.call(d.children, (x) => x.textContent.trim())) })),
      closed: rows.filter((r) => !r.classList.contains('open')).length,
      /* 展开后表头每一列的 x —— 必须与展开前完全一致（零位移） */
      heads: Array.prototype.slice.call(root.querySelectorAll('thead th'))
        .map((th) => Math.round(th.getBoundingClientRect().left)),
    };
  });
  chk('A15b 第一单展开出 b.pdf（未采集 ⇒ 5.00% / 等效 200），第二单的文件仍然收起',
      covOpen.open.length === 1 && covOpen.open[0].display
      && covOpen.open[0].lines.length === 1 && /b\.pdf/.test(covOpen.open[0].lines[0].join(' '))
      && /5\.00%/.test(covOpen.open[0].lines[0].join(' ')) && /200/.test(covOpen.open[0].lines[0].join(' '))
      && covOpen.closed === 1, JSON.stringify(covOpen));
  chk('A15c 展开文件行后每一列零位移（现场 bug：超长文件名把列宽重算，右边整体位移 21~90px）',
      !!cov && cov.heads.length === 9 && covOpen.heads.length === 9
      && cov.heads.every((x, i) => Math.abs(covOpen.heads[i] - x) <= 1),
      { before: cov && cov.heads, after: covOpen.heads });

  /* 「🔄 重新统计」（v7.40 新增控件）：必须真的清缓存重取一次，不是只重绘一遍旧数据 */
  const n0 = reqs.length;
  await page.click('#coverage-month-refresh');
  try {
    await page.waitForFunction(() => {
      const s = document.querySelector('#coverage-month-sum');
      return s && s.textContent.trim() && s.textContent.indexOf('统计中') < 0;
    }, null, { timeout: 8000 });
  } catch (e) { /* 断言会说清 */ }
  await page.waitForTimeout(400);
  const after = await page.evaluate(() => {
    const t = document.querySelector('#coverageStatsSection');
    return { txt: t ? t.textContent.replace(/\s+/g, ' ') : '', sum: (document.querySelector('#coverage-month-sum') || {}).textContent || '' };
  });
  chk('A13 「🔄 重新统计」真的重新取一次本月用量（不是只重绘）且数字不变',
      reqs.length > n0 && /均覆盖率 2\.63%/.test(after.txt) && /等效 210 页/.test(after.sum),
      JSON.stringify({ before: n0, after: reqs.length, sum: after.sum }));
  await ctx.close();
}

/* ───────────── 变异：分子改用物理页 ───────────── */
{
  const { ctx, page, errors } = await openPage('equiv-as-pages');
  const mut = await page.evaluate(() => {
    const r = calcMonthWithUsage(currentKey);
    const root = document.querySelector('#coverageStatsSection');
    return { equiv: (r.usage || {}).equivPages, text: root ? root.textContent.replace(/\s+/g, ' ') : '' };
  });
  chk('A9 变异「分子 = 物理页」后等效页变 400（验收能红）', mut.equiv === 400, mut.equiv);
  chk('A9b 变异后均覆盖率变 5.00%（等效页语义被替换）', /均覆盖率 5\.00%/.test(mut.text), mut.text.slice(0, 240));
  chk('A9c 变异页面无 JS 异常', errors.length === 0, errors.slice(0, 3).join(' | '));
  await ctx.close();
}

await browser.close();
server.close();

const fails = results.filter((r) => !r[1]);
for (const [name, ok, detail] of results) console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name}${detail ? '  -- ' + detail : ''}`);
console.log('\n' + '='.repeat(60));
console.log(`已跑断言 ${results.length} 项，失败 ${fails.length} 项`);
if (fails.length) { console.log('结算页覆盖率与耗材区块验收：失败 ❌'); process.exit(1); }
console.log('结算页覆盖率与耗材区块验收：全部通过 ✅');
