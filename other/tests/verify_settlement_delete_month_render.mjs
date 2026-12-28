/* 验收 · v7.43「删除本月」真渲染（2026-12-17 用户截图 2026年7月）
 *
 * 现场：结算月份下拉里有「2026年7月」，可它一条记账都没有，历史页也不列它。
 * 根因：config.periods['2026-07'] = 07-01 ~ 08-23 是它在 allMonthKeys() 里的唯一来源，
 * 旧 delMonth 只删流水/转账/备注 ⇒ 删完它照样留在下拉里。
 *
 * v7.53 追加（2026-12-28 现场 2026年8月）：夹具里放一条 08-24 的评分——
 *   它落在 9 月区间 08-24 ~ 09-30 里，绝不能把「2026-08」撑成下拉里的空月份（旧写法会）。
 *
 * 验收（真实 settlement.html + 桩接口 + Playwright，绝不发外网）：
 *   ① 夹具里 2026-07 没有任何流水，仅凭自定义结算区间出现在月份下拉里；
 *   ② 月份栏「改区间」旁边有「🗑 删除本月」按钮，记账页的月份栏也有；
 *   ③ 点删除 ⇒ 二次确认框写明「本月没有…流水」「自定义结算区间 2026-07-01 ~ 2026-08-23」
 *      「按自然月归属」「云端订单与打印记录不会删除」；
 *   ④ 确认后：下拉不再有 2026-07、STORE.config.periods 不再有它、其他月份区间与流水原样保留；
 *      保存请求真的发出（POST 的 data 里也没有 2026-07 的区间）；当前月不是被删月；
 *   ⑤ 全流程 0 个 JS 报错、0 个外网请求。
 *
 * 用法：node other/tests/verify_settlement_delete_month_render.mjs
 * exit 0 = 全部通过。
 */
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const require_ = createRequire(import.meta.url);
const { chromium } = require_('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright');

const HERE = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.join(HERE, '..', '..');
const FINANCE = path.join(ROOT, 'local_print_tool', 'finance');
const HTML_PATH = process.argv[2] || path.join(FINANCE, 'settlement.html');

let bad = 0, total = 0;
function chk(name, cond, detail) {
  total++;
  if (!cond) bad++;
  console.log('[' + (cond ? 'PASS' : 'FAIL') + '] ' + name + (!cond && detail !== undefined ? '  -- ' + detail : ''));
}

/* 夹具：2026-07 没有任何流水 / 备注 / 转账 / 冻结；它只由 periods 撑着。
   06 与 09 各有一条采购，用来证明删 7 月不会误伤别的月。waste 也是只给 7 月一份。 */
function makeStore() {
  return {
    config: {
      investRate: 0.05, scoreCap: 15, passwords: {}, memberBindings: [],
      members: [{ id: 'ma', name: '成员A', color: '#4472C4' },
                { id: 'mb', name: '成员B', color: '#ED7D31' }],
      printers: [], purchaseBasis: 'equal',
      periods: {
        '2026-06': { start: '2026-06-01', end: '2026-06-30' },
        '2026-07': { start: '2026-07-01', end: '2026-08-23' },
        '2026-09': { start: '2026-08-24', end: '2026-09-30' },
      },
      waste_paper: { '2026-07': { ma: 2 }, '2026-09': { mb: 1 } },
    },
    records: {
      expenses: [
        { id: 'e1', date: '2026-06-15', item: '6月纸', kind: 'other', amount: 10, payer: 'ma' },
        { id: 'e2', date: '2026-09-05', item: '9月纸', kind: 'other', amount: 20, payer: 'mb' },
      ],
      /* v7.53：08-24 的评分按结算区间归 9 月，旧 allMonthKeys 按自然月会撑出「2026年8月」 */
      income: [], scores: [{ id: 's1', date: '2026-08-24', memberId: 'ma', item: '服务', score: 2 }],
      transfers: [], settled: {},
    },
    notes: {}, meta: { version: 1 },
  };
}
let STORE = makeStore();
const posts = [];
const json = (res, obj) => { res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(obj)); };

const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://127.0.0.1');
  const p = decodeURIComponent(u.pathname);
  if (p.startsWith('/api/')) {
    if (p === '/api/health') return json(res, { success: true, cloud: true });
    if (p === '/api/proxy/finance/config') {
      if (req.method === 'POST') {
        let b = '';
        req.on('data', (c) => { b += c; });
        return req.on('end', () => {
          let parsed = { raw: b };
          try { parsed = JSON.parse(b); } catch (e) {}
          posts.push(parsed);
          try { STORE = parsed.data; } catch (e) {}
          return json(res, { success: true, server_version: posts.length + 1 });
        });
      }
      return json(res, { success: true, data: STORE, server_version: 1 });
    }
    if (p === '/api/local/finance_auth/status') {
      return json(res, { success: true, modules: {}, needs_setup: [],
        session: { active: false, modules: [], expires_in: 0 },
        session_ttl: 1800, read_only: false, integrity: 'ok' });
    }
    if (p === '/api/local/finance_auth/unlock') {
      let b = '';
      req.on('data', (c) => { b += c; });
      return req.on('end', () => {
        let mod = 'expense';
        try { mod = JSON.parse(b).module || 'expense'; } catch (e) {}
        return json(res, { success: true, code: 'ok', message: '', session: 'test-session-' + mod,
          expires_in: 1800, modules: ['expense', 'income', 'transfer', 'settings', 'score', 'auth',
            'orderstatus', 'orderprinter'], stored_hash: null });
      });
    }
    if (p === '/api/proxy/pricing') {
      return json(res, { success: true, data: { simplex_price: 0.3, duplex_price: 0.4,
        cover_page_price: 0.1, delivery_percentages: {}, urgency_prices: {} } });
    }
    if (p === '/api/proxy/admin/statistics/months') {
      return json(res, { success: true, data: { months: [{ month: '2026-06' }, { month: '2026-09' }] } });
    }
    if (p === '/api/proxy/admin/statistics/revenue') {
      return json(res, { success: true, data: { period: {}, revenue_summary: {}, by_user: [], orders: [] } });
    }
    if (p === '/api/local/orders') return json(res, { success: true, data: { orders: [] } });
    if (p === '/api/local/data') return json(res, { success: true, data: null });
    if (p === '/api/local/bindings') return json(res, { success: true, data: {} });
    if (p === '/api/local/external_prints') {
      return json(res, { success: true, orders: [], count: 0, skipped: 0,
        simplex_price: 0.3, duplex_price: 0.4, owner_name: '' });
    }
    return json(res, { success: true, data: null });
  }
  const file = p === '/' ? 'settlement.html' : p.replace(/^\//, '');
  const fp = file === 'settlement.html' ? HTML_PATH : path.join(FINANCE, file);
  if (!fp.startsWith(FINANCE) || !fs.existsSync(fp) || fs.statSync(fp).isDirectory()) {
    res.writeHead(404); return res.end('not found');
  }
  const ext = path.extname(fp);
  res.writeHead(200, { 'Content-Type': ext === '.html' ? 'text/html; charset=utf-8'
    : ext === '.js' ? 'application/javascript; charset=utf-8' : 'application/octet-stream' });
  res.end(fs.readFileSync(fp));
});

const port = await new Promise((r) => server.listen(0, '127.0.0.1', () => r(server.address().port)));
const BASE = 'http://127.0.0.1:' + port;
const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1400, height: 1000 }, deviceScaleFactor: 1 });
const pageErrors = [];
const externalReq = [];
page.on('pageerror', (e) => pageErrors.push(e.message));
page.on('request', (r) => { if (!r.url().startsWith(BASE) && !r.url().startsWith('data:')) externalReq.push(r.url()); });

try {
  await page.goto(BASE + '/settlement.html', { waitUntil: 'domcontentloaded' });
  await page.waitForFunction(() => typeof window.financeUnlock === 'function' && typeof window.STORE === 'object', null, { timeout: 20000 });
  await page.evaluate(() => window.financeUnlock('expense', '123456'));
  await page.waitForFunction(() => !!window.FINANCE_SESSION, null, { timeout: 10000 });
  await page.waitForFunction(() => window.STORE && window.STORE.config && window.STORE.config.periods
    && window.STORE.config.periods['2026-07'], null, { timeout: 10000 });
  await page.evaluate(() => { window.switchTab('dash'); window.onSelMonth('2026-07'); });
  await page.waitForFunction(() => window.currentKey === '2026-07'
    && document.querySelector('#dash-month'), null, { timeout: 15000 });
  await page.waitForFunction(() => {
    const sec = document.querySelector('#tab-dash button');
    return sec && !document.querySelector('#blockOverlay')?.classList.contains('show');
  }, null, { timeout: 10000 });
  await page.waitForTimeout(500);

  const initial = await page.evaluate(() => {
    const sel = document.querySelector('#dash-month');
    const opts = [...sel.options].map((o) => o.value);
    const btn = [...document.querySelectorAll('#tab-dash button')].find((b) => b.textContent.indexOf('删除本月') >= 0);
    const edit = [...document.querySelectorAll('#tab-dash button')].find((b) => b.textContent.indexOf('改区间') >= 0);
    const hasPeriodWord = (window.STORE.records.expenses || []).some((r) => window.periodOf(r.date) === '2026-07');
    return { opts, btn: btn ? btn.textContent.trim() : null, edit: edit ? edit.textContent.trim() : null,
             sameRow: !!(btn && edit && btn.parentElement === edit.parentElement), hasPeriodWord };
  });
  chk('① 夹具里 2026-07 没有任何流水，却凭自定义结算区间出现在下拉里（现象复现）；08-24 的评分归 9 月、不撑出空 2026-08',
      initial.opts.indexOf('2026-07') >= 0 && initial.opts.indexOf('2026-08') < 0 && initial.hasPeriodWord === false,
      JSON.stringify(initial));
  chk('② 月份栏同时有「✏️ 改区间」与「🗑 删除本月」，并且在同一个控件行里',
      initial.edit === '✏️ 改区间' && initial.btn === '🗑 删除本月' && initial.sameRow === true,
      JSON.stringify({ edit: initial.edit, btn: initial.btn, sameRow: initial.sameRow }));

  await page.click('#tab-dash button:has-text("删除本月")');
  await page.waitForSelector('#modalRoot .modal-card', { timeout: 8000 });
  await page.waitForTimeout(150);
  const modalText = await page.evaluate(() => (document.querySelector('#modalRoot .modal-card') || {}).textContent || '');
  chk('③ 确认框写明本月没有流水、要删的区间范围与删除后果（按自然月归属 / 不动订单）',
      modalText.indexOf('确定删除「2026年7月」') >= 0
      && modalText.indexOf('本月没有采购 / 代收 / 评分 / 实际转账记录') >= 0
      && modalText.indexOf('自定义结算区间 2026-07-01 ~ 2026-08-23') >= 0
      && modalText.indexOf('按自然月归属') >= 0
      && modalText.indexOf('云端订单与打印记录不会删除') >= 0,
      modalText);

  await page.click('#modalRoot [data-act=ok]');
  await page.waitForFunction(() => window.STORE && window.STORE.config.periods
    && !window.STORE.config.periods['2026-07'], null, { timeout: 10000 });
  await page.waitForFunction(() => window.currentKey !== '2026-07' && document.querySelector('#dash-month'), null, { timeout: 10000 });
  await page.waitForTimeout(900);

  const after = await page.evaluate(() => {
    const sel = document.querySelector('#dash-month');
    return {
      opts: sel ? [...sel.options].map((o) => o.value) : [],
      currentKey: window.currentKey,
      periods: JSON.parse(JSON.stringify(window.STORE.config.periods || {})),
      waste: JSON.parse(JSON.stringify(window.STORE.config.waste_paper || {})),
      expenses: (window.STORE.records.expenses || []).map((r) => r.id + '@' + r.date),
      scores: (window.STORE.records.scores || []).map((r) => r.id + '@' + r.date),
      settledKeys: Object.keys(window.STORE.records.settled || {}),
    };
  });
  chk('④ 确认后：下拉里不再有 2026-07，当前月跳到别的月份',
      after.opts.indexOf('2026-07') < 0 && after.currentKey !== '2026-07',
      JSON.stringify(after));
  chk('⑤ STORE 里 7 月的结算区间 / 废纸值都被清掉；6、9 月的区间与流水原样保留',
      after.periods['2026-07'] === undefined && after.periods['2026-06'] && after.periods['2026-09']
      && after.waste['2026-07'] === undefined && after.waste['2026-09'] && after.waste['2026-09'].mb === 1
      && JSON.stringify(after.expenses) === JSON.stringify(['e1@2026-06-15', 'e2@2026-09-05']),
      JSON.stringify(after));
  chk('⑤b v7.53：08-24 的评分保留并归 9 月；删除 7 月后下拉里仍无空的 2026-08',
      after.scores.length === 1 && after.scores[0] === 's1@2026-08-24'
      && after.opts.indexOf('2026-09') >= 0 && after.opts.indexOf('2026-08') < 0,
      JSON.stringify(after));
  const lastPost = posts.length ? posts[posts.length - 1] : null;
  const posted = lastPost && lastPost.data ? lastPost.data : {};
  chk('⑥ 删除结果真的落库（POST 的 data 里也没有 2026-07 的区间 / 废纸）',
      !!lastPost && posted.config && posted.config.periods && posted.config.periods['2026-07'] === undefined
      && posted.config.waste_paper && posted.config.waste_paper['2026-07'] === undefined
      && posts.length >= 1,
      JSON.stringify({ n: posts.length, periods: posted.config && posted.config.periods }));

  /* 记账页的月份栏也带同一个删除入口（periodBadgeHTML 共用） */
  await page.evaluate(() => window.switchTab('entry'));
  await page.waitForTimeout(400);
  const entryBtn = await page.evaluate(() => {
    const b = [...document.querySelectorAll('#tab-entry button')].find((x) => x.textContent.indexOf('删除本月') >= 0);
    return b ? b.textContent.trim() : null;
  });
  chk('⑦ 记账页月份栏也有「🗑 删除本月」（四处月份栏共用一个 periodBadgeHTML）',
      entryBtn === '🗑 删除本月', String(entryBtn));

  chk('⑧ 全流程 0 个 JS 报错', pageErrors.length === 0, JSON.stringify(pageErrors));
  chk('⑨ 全流程 0 个外网请求', externalReq.length === 0, JSON.stringify(externalReq.slice(0, 3)));
} finally {
  await browser.close();
  server.close();
}

console.log('\n' + '='.repeat(60));
console.log('v7.43 删除本月 —— 真渲染验收: ' + (bad === 0 ? '全部通过 ✅' : bad + ' 条失败 ❌') + '  (' + total + ' 条断言)');
console.log('='.repeat(60));
process.exit(bad === 0 ? 0 : 1);
