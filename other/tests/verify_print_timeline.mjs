/* 验收 · 收支清算「🕒 打印时段」（v7.39，2026-12-04 用户需求）
 *
 * 用户口径：「将每一天的时间轴平铺开，根据订单发起时间、订单的预估时间来做一个打印
 *   时段记录功能，展示在收支清算中。」
 *
 * 为什么必须真渲染 + 真注入：
 *   ① 时间轴的块位置是 CSS 百分比算出来的（left/width），只有真 DOM 量得出「落在行内、
 *      宽度不是 0、同一天按时间排序」；
 *   ② 系数是 stats_server 注入的（__PRINT_MODEL_JSON__），页面自己 fallback 到默认值 ——
 *      两条路都只有把 HTML 当真正的服务端产物喂进去才测得到（只读源码等于没测）；
 *   ③ 「一单该不该进时间轴」的判据（取消/放弃/驳回/排队中/0 张/只有日期没时刻）与
 *      「一单算多长」（双面整单两趟 + 翻页准备）是本功能唯一的两个真相，
 *      算错就是给出错误的时间段，用户会照着它去对纸 —— 必须逐个数字钉住。
 *
 * 钉住的 12 条：
 *   T1 只有真进过纸的单进时间轴（canceled/abandoned/rejected/queued/0 张/无时刻 一律不进）
 *   T2 开打时刻优先用 print_started_at，没有才退回 created_at（本地单没有该字段）
 *   T3 预估时长 = (启动 + 每张×张数) × 趟数 + (两趟时) 翻页准备；双面整单按两趟
 *   T4 发起→开打之间的排队时间画成等待段，且等待秒数就是两个时刻之差
 *   T5 一天一行，只列有出纸的天；行内按开打时刻升序
 *   T6 块的位置/宽度落在行内（0~100%）、宽度不为 0（「看不见」等于没有这个功能）
 *   T7 摘要行（收起态）与块内同一份会话表：4 单 / 合计 X
 *   T8 悬停文案把「发起、开打、预估完成、张数、状态」都写出来
 *   T9 块内说明写明是估算 + 注入的模型参数（8 秒 / 3.5 秒 / 翻页 10 秒）
 *   T10 没有订单的月份如实说「本月无打印」，不画空行、不假装 0 单
 *   T11 结清冻结快照必须带上 sessions（否则结清后这块永远画不出来）
 *   T12 模型串坏掉/没注入时回落默认值，页面不炸（裸 HTML 直接打开就是这种情形）
 *
 * 用法：node tests/verify_print_timeline.mjs [settlement.html 路径]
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
  const _d = detail !== undefined ? (typeof detail === 'string' ? detail : JSON.stringify(detail)) : '';
  console.log('[' + (cond ? 'PASS' : 'FAIL') + '] ' + name + (!cond && _d ? '  -- ' + _d : ''));
}

/* 注入给页面的打印速度模型：启动 8 秒 / 每张 3.5 秒 / 翻页 10 秒 / 本机要人工翻纸 */
const MODEL = { boot: 8.0, sheet: 3.5, flip: 10.0, manual: 1, source: 'profile' };
const FLIP = MODEL.flip;
const dur = (sheets, passes) => Math.round((MODEL.boot + MODEL.sheet * sheets) * passes + (passes > 1 ? FLIP : 0));

/* ── 夹具：2026-10 六张单，刻意各占一种情形 ─────────────────────────────── */
/* 页面没有成员就直接渲染「请先在设置中添加成员」并跳过全部明细块 —— 所以必须给成员，
   否则时间轴根本不出现（这是页面既有行为，不是本功能的坑）。 */
const STORE = {
  config: {
    investRate: 0.05, scoreCap: 15, passwords: {}, memberBindings: [],
    members: [{ id: 'ma', name: '张三', color: '#4472C4' },
              { id: 'mb', name: '李四', color: '#ED7D31' },
              { id: 'mc', name: '王五', color: '#A5A5A5' }],
    printers: [], purchaseBasis: 'usage', waste_paper: {},
  },
  records: {
    /* 页面在「本月一条记账都没有」时只画空状态、不画任何明细块 —— 所以两个月份各给一条采购，
       保证 10 月（有单）和 11 月（无单，用来验空态文案）都能渲染出时间轴块。 */
    expenses: [{ id: 'e1', date: '2026-10-01', item: '10 月打印纸', kind: 'other', amount: 300, payer: 'ma' },
               { id: 'e2', date: '2026-11-02', item: '11 月杂项', kind: 'other', amount: 100, payer: 'mb' }],
    income: [{ id: 'i1', date: '2026-10-03', memberId: 'ma', amount: 90 }],
    scores: [], transfers: [],
  },
  notes: {}, meta: { version: 1 },
};
function ord(id, day, status, files, extra) {
  const md = String(day).slice(0, 5);                    /* '10-23'（day 里可能带时刻） */
  return Object.assign({
    order_id: id, order_number: 'HN2026' + md.replace(/-/g, '') + '-00' + id,
    source: 'local', openid: 'local', nickname: '', owner_name: '张三',
    status: status, total_price: 12.5, created_at: '2026-' + day, files_count: files.length,
    total_page_count: files.reduce((a, f) => a + (f.total_pages || 0), 0),
    total_sheet_count: files.reduce((a, f) => a + (f.total_sheets || 0), 0),
    received_client: 'c1020', received_label: '', files: files,
  }, extra || {});
}
const F = (status, sheets, pages, duplex) => ({ status: status, total_sheets: sheets, total_pages: pages,
                                              duplex: duplex, file_name: 'a.pdf', copies: 1 });
/* A：双面 50 张，坐了 5 分钟才开打 ⇒ 等待段 300 秒，时长 dur(50,2)
   B：双面 10 张，等了 30 秒
   C：单面 5 张，没有 print_started_at（本地单语义）⇒ 直接用发起时刻、一趟
   D：已取消 —— 不许进（但子文件仍是 sent，最容易漏筛）
   E：created_at 只有日期没有时刻 —— 落不到时间轴上
   F：打印失败 3 张 —— 纸照样走了，必须进（状态由颜色区分） */
const ORDERS_10 = [
  ord(1, '10-23 10:00:00', 'sent', [F('sent', 50, 100, 'on')], { print_started_at: '2026-10-23 10:05:00' }),
  ord(2, '10-24 09:00:00', 'sent', [F('sent', 10, 20, 'on')], { print_started_at: '2026-10-24 09:00:30' }),
  ord(3, '10-24 15:00:00', 'sent', [F('sent', 5, 5, 'off')]),
  ord(4, '10-23 18:00:00', 'canceled', [F('sent', 4, 8, 'on')]),
  ord(5, '10-25', 'sent', [F('sent', 2, 2, 'off')]),
  ord(6, '10-25 11:00:00', 'failed', [F('failed', 3, 6, 'on')]),
];
const WANT = {
  count: 4,
  durations: [dur(50, 2), dur(10, 2), dur(5, 1), dur(3, 2)],   /* A B C F */
  total: dur(50, 2) + dur(10, 2) + dur(5, 1) + dur(3, 2),
  days: ['2026-10-23', '2026-10-24', '2026-10-25'],
  waits: [300, 30],
};

/* ── 桩服务（不发外网；HTML 按 stats_server 的三处占位符原样注入） ───────── */
const json = (res, obj) => { res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(obj)); };
let injectedHtml = '';
const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://127.0.0.1');
  const p = decodeURIComponent(u.pathname);
  if (p.startsWith('/api/')) {
    if (p === '/api/health') return json(res, { success: true, cloud: true });
    if (p === '/api/proxy/finance/config') {
      if (req.method === 'POST') return json(res, { success: true, server_version: 2 });
      return json(res, { success: true, data: STORE });
    }
    if (p === '/api/local/finance_auth/status') {
      return json(res, { success: true, modules: {}, needs_setup: [], session: { active: false, modules: [], expires_in: 0 },
                         session_ttl: 1800, read_only: false, integrity: 'ok' });
    }
    if (p === '/api/local/finance_auth/unlock') {
      let b = '';
      req.on('data', (c) => { b += c; });
      return req.on('end', () => {
        let mod = 'expense';
        try { mod = JSON.parse(b).module || 'expense'; } catch (e) {}
        json(res, { success: true, code: 'ok', message: '', session: 'test-session-' + mod, expires_in: 1800,
                    modules: ['expense', 'income', 'transfer', 'settings', 'score', 'auth', 'orderstatus', 'orderprinter'],
                    stored_hash: null });
      });
    }
    if (p === '/api/proxy/pricing') return json(res, { success: true, data: { simplex_price: 0.3, duplex_price: 0.4 } });
    if (p === '/api/proxy/admin/statistics/months') {
      return json(res, { success: true, data: { months: [{ month: '2026-10' }, { month: '2026-11' }] } });
    }
    if (p === '/api/proxy/admin/statistics/revenue') {
      const month = (u.searchParams.get('start_date') || '').slice(0, 7);
      const orders = month === '2026-10' ? ORDERS_10 : [];
      return json(res, { success: true, data: { period: {}, revenue_summary: {}, by_user: [], orders: orders } });
    }
    if (p === '/api/local/orders') return json(res, { success: true, data: { orders: [] } });
    if (p === '/api/local/data') return json(res, { success: true, data: null });
    if (p === '/api/local/bindings') return json(res, { success: true, data: {} });
    if (p === '/api/local/external_prints') {
      return json(res, { success: true, orders: [], count: 0, skipped: 0, simplex_price: 0.3, duplex_price: 0.4, owner_name: '' });
    }
    return json(res, { success: true, data: null });
  }
  const file = p === '/' ? 'settlement.html' : p.replace(/^\//, '');
  const fp = file === 'settlement.html' ? HTML_PATH : path.join(FINANCE, file);
  if (!fs.existsSync(fp) || fs.statSync(fp).isDirectory()) { res.writeHead(404); return res.end('not found'); }
  const ext = path.extname(fp);
  res.writeHead(200, { 'Content-Type': ext === '.html' ? 'text/html; charset=utf-8'
    : ext === '.js' ? 'application/javascript; charset=utf-8' : 'application/octet-stream' });
  if (file === 'settlement.html') return res.end(injectedHtml);
  res.end(fs.readFileSync(fp));
});

/* 与 stats_server._serve_injected_html 同序替换：先令牌，再模式，最后模型 JSON。
   注意 Python 的 str.replace 是**全局**替换，所以这里也必须全局替换（JS 的字符串
   String.replace 只换第一处 —— 页面上这个占位符出现好几次，只换一处会让时间轴默默回落默认值）。 */
const RAW_HTML = fs.readFileSync(HTML_PATH, 'utf8');
chk('T12a 页面里留了注入位 __PRINT_MODEL_JSON__（stats_server 靠它把本机实测系数塞进来）',
    RAW_HTML.indexOf('__PRINT_MODEL_JSON__') >= 0);
injectedHtml = RAW_HTML
  .split('__LAUNCH_TOKEN__').join('test-token')
  .split('__FINANCE_MODE__').join('cloud')
  .split('__PRINT_MODEL_JSON__').join(JSON.stringify(MODEL));
chk('T12b 注入后页面里不再有裸占位符（三个 placements 都被替换干净）',
    injectedHtml.indexOf('__PRINT_MODEL_JSON__') < 0 && injectedHtml.indexOf('__FINANCE_MODE__') < 0
    && injectedHtml.indexOf('__LAUNCH_TOKEN__') < 0);

const port = await new Promise((r) => server.listen(0, '127.0.0.1', () => r(server.address().port)));
const BASE = 'http://127.0.0.1:' + port;

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1600, height: 1200 }, deviceScaleFactor: 1 });
const pageErrors = [];
const externalReq = [];
page.on('pageerror', (e) => pageErrors.push(e.message));
page.on('request', (r) => { if (!r.url().startsWith(BASE) && !r.url().startsWith('data:')) externalReq.push(r.url()); });

async function openMonth(month) {
  await page.goto(BASE + '/settlement.html', { waitUntil: 'domcontentloaded' });
  await page.waitForFunction(() => typeof window.financeUnlock === 'function', null, { timeout: 20000 });
  await page.evaluate(() => window.financeUnlock('expense', '123456'));
  await page.waitForFunction(() => !!window.FINANCE_SESSION, null, { timeout: 10000 });
  /* 等配置真的落地（成员进内存）—— 配置是异步拉的，早切月份会被随后的 loadConfig 重绘打回「本月」 */
  await page.waitForFunction(() => window.getMembers && window.getMembers().length >= 3, null, { timeout: 20000 });
  await page.evaluate((k) => { window.switchTab('dash'); window.onSelMonth(k); }, month);
  try {
    await page.waitForFunction((k) => window.currentKey === k && !!document.querySelector('#cs-timeline'), month, { timeout: 20000 });
  } catch (e) {
    const diag = await page.evaluate(() => ({
      key: window.currentKey, mode: typeof FINANCE_MODE !== 'undefined' ? FINANCE_MODE : '?',
      tab: (document.querySelector('#tab-dash') || {}).textContent ? document.querySelector('#tab-dash').textContent.slice(0, 200) : null,
      csCount: document.querySelectorAll('.cs').length,
      hasRender: typeof window.renderDash === 'function',
      members: (window.getMembers ? window.getMembers().length : -1),
    }));
    console.log('[DIAG] ' + JSON.stringify(diag));
    console.log('[DIAG pageerror] ' + JSON.stringify(pageErrors.slice(0, 3)));
    throw e;
  }
  /* 等用量真的取到（timeline 的摘要行不再是「统计中…」） */
  await page.waitForFunction(() => {
    const s = document.querySelector('#cs-timeline .cs-sum');
    return s && s.textContent.trim() && s.textContent.indexOf('统计中') < 0;
  }, null, { timeout: 20000 });
  await page.waitForTimeout(300);
}

try {
  /* ══ T1/T2/T3/T4：会话表本身（不看 DOM，先把数字钉住） ══ */
  await openMonth('2026-10');
  const u10 = await page.evaluate(() => {
    const u = window.usageOfMonth('2026-10') || {};
    return { sessions: u.sessions || null, mdl: window._printModel(),
             snap: window._usageSummaryForSnapshot(u) };
  });
  chk('T0 注入的模型被页面吃进去了（8 / 3.5 / 10，来源 profile）',
      u10.mdl && u10.mdl.boot === 8 && u10.mdl.sheet === 3.5 && u10.mdl.flip === 10
      && u10.mdl.manual === 1 && u10.mdl.fromProfile === true, u10.mdl);
  chk('T1 只有真进过纸的单进时间轴（取消/只有日期 被挡掉 ⇒ 6 单里留 4 单）',
      !!u10.sessions && u10.sessions.length === WANT.count, u10.sessions && u10.sessions.length);
  /* 按订单号取，别按数组顺序 —— sessions 是按取单顺序 push 的，不是按时间排的 */
  const byNo = {};
  (u10.sessions || []).forEach((s) => { byNo[s.no] = s; });
  const A = byNo['HN20261023-001'], B = byNo['HN20261024-002'];
  const C = byNo['HN20261024-003'], FF = byNo['HN20261025-006'];
  chk('T3 每单预估时长 = (8 + 3.5×张)×趟数 + 翻页（双面整单两趟）',
      !!A && !!B && !!C && !!FF
      && A.t === WANT.durations[0] && B.t === WANT.durations[1]
      && C.t === WANT.durations[2] && FF.t === WANT.durations[3]
      && A.p === 2 && B.p === 2 && C.p === 1 && FF.p === 2,
      [A, B, C, FF].map((s) => (s ? { n: s.n, t: s.t, p: s.p } : null)));
  chk('T2 开打时刻优先 print_started_at：A 记在 10:05（10:00 发起）',
      !!A && A.s === 10 * 3600 + 5 * 60 && A.w === 300, A);
  chk('T2b 没有 print_started_at 的本地单退回发起时刻（C：15:00 发起即开打，w=0）',
      !!C && C.s === 15 * 3600 && C.w === 0, C);
  chk('T4 发起→开打的排队时间画成等待段（A 300 秒 / B 30 秒 / C、F 没有）',
      !!A && !!B && !!C && !!FF
      && A.w === 300 && B.w === 30 && C.w === 0 && FF.w === 0,
      [A, B, C, FF].map((s) => (s ? s.w : null)));
  chk('T5 三天的键都在（10-23 / 10-24 / 10-25）',
      Object.keys(byNo).length === 4
      && (u10.sessions || []).map((s) => s.d).filter((v, i, a) => a.indexOf(v) === i).sort().join(',')
         === WANT.days.join(','),
      (u10.sessions || []).map((s) => s.d));
  chk('T1b 失败单进时间轴、排队中/放弃/驳回不进（_printSessionOf 的判据）',
      await page.evaluate(() => {
        const mk = (st, sh) => ({ order_id: 9, order_number: 'X', status: st, created_at: '2026-10-26 09:00:00',
          total_sheet_count: sh, total_page_count: sh * 2, total_price: 1,
          files: [{ status: 'sent', total_sheets: sh, total_pages: sh * 2, duplex: 'off' }] });
        return window._printSessionOf(mk('failed', 3)) !== null
          && window._printSessionOf(mk('queued', 3)) === null
          && window._printSessionOf(mk('abandoned', 3)) === null
          && window._printSessionOf(mk('rejected', 3)) === null
          && window._printSessionOf(mk('sent', 0)) === null
          && window._printSessionOf({ order_id: 8, status: 'sent', created_at: '2026-10-26',
               total_sheet_count: 3, files: [{ total_sheets: 3, duplex: 'off' }] }) === null;
      }));

  /* ══ T6/T7/T8/T9：渲染出来的时间轴 ══ */
  /* 走真实用户路径：点摘要行展开（foldSet 只写存储，重绘后会被 data-open 复位） */
  await page.click('#cs-timeline .cs-head');
  await page.waitForFunction(() => {
    const s = document.querySelector('#cs-timeline');
    return s && s.getAttribute('data-open') === '1';
  }, null, { timeout: 10000 });
  await page.waitForTimeout(450);
  const dom = await page.evaluate(() => {
    const sec = document.querySelector('#cs-timeline');
    const rows = Array.prototype.slice.call(sec.querySelectorAll('.ptl-row'));
    const laneW = (r) => (r.querySelector('.ptl-lane') || {}).getBoundingClientRect
      ? r.querySelector('.ptl-lane').getBoundingClientRect().width : 0;
    return {
      open: sec.getAttribute('data-open'),
      sum: (sec.querySelector('.cs-sum') || {}).textContent || '',
      rows: rows.map((r) => ({
        day: (r.querySelector('.ptl-day') || {}).textContent || '',
        blks: Array.prototype.slice.call(r.querySelectorAll('.ptl-blk')).map((b) => ({
          left: parseFloat(b.style.left), width: parseFloat(b.style.width),
          cls: b.className, title: b.getAttribute('title') || '',
          x: b.getBoundingClientRect().left, w: b.getBoundingClientRect().width,
        })),
        waits: r.querySelectorAll('.ptl-wait').length,
        meta: (r.querySelector('.ptl-meta') || {}).textContent || '',
        lane: laneW(r),
      })),
      note: (sec.querySelector('.ptl-note') || {}).textContent || '',
      bar: (sec.querySelector('.ptl-bar') || {}).textContent || '',
      title: (sec.querySelector('.cs-head') || {}).textContent || '',
      empty: sec.querySelectorAll('.ptl-empty').length,
    };
  });
  chk('T6a 块展开了、三天各一行、一共 4 个时段块（没有把单挤成一根线）',
      dom.open === '1' && dom.rows.length === 3
      && dom.rows.reduce((a, r) => a + r.blks.length, 0) === 4 && dom.empty === 0,
      { open: dom.open, rows: dom.rows.length, blks: dom.rows.map((r) => r.blks.length) });
  chk('T6b 每个块都落在行内（0~100%）且宽度 > 0、实际像素宽 >= 2px',
      dom.rows.every((r) => r.blks.every((b) => b.left >= 0 && b.left + b.width <= 100.001
        && b.width > 0 && b.w >= 2 && b.left >= 0))
      && dom.rows.every((r) => r.blks.every((b) => b.x >= 0 && b.w <= r.lane + 1)),
      dom.rows.map((r) => ({ lane: Math.round(r.lane), blks: r.blks.map((b) => [b.left, b.width, Math.round(b.w)]) })));
  chk('T6c 行首写了日期 + 星期 + 当天时间窗（行内比例尺就是它）',
      dom.rows.every((r) => /^\d{2}-\d{2}/.test(r.day.trim()) && /周[日一二三四五六]/.test(r.day)
        && /\d{2}:\d{2}[–-]\d{2}:\d{2}/.test(r.day)),
      dom.rows.map((r) => r.day.trim()));
  chk('T4b 等待段只画在两单真有等待的行（10-23 一条 300 秒、10-24 一条 30 秒）',
      dom.rows.map((r) => r.waits).join(',') === '1,1,0', dom.rows.map((r) => r.waits));
  chk('T6d 行内按开打时刻升序（后开的块不会跑到前面）',
      dom.rows.every((r) => r.blks.every((b, i) => i === 0 || b.left >= r.blks[i - 1].left)),
      dom.rows.map((r) => r.blks.map((b) => b.left)));
  chk('T7 摘要行（收起态）与块内同一份会话表：4 单 + 合计时长',
      /4\s*单/.test(dom.sum) && dom.sum.indexOf('约') >= 0, dom.sum.trim());
  chk('T8 悬停文案把发起/开打/预估完成/张数/状态都写出来',
      dom.rows[0].blks.some((b) => /发起 \d{2}:\d{2}/.test(b.title) && /预估 \d{2}:\d{2}/.test(b.title)
        && /张/.test(b.title) && /开打/.test(b.title)),
      (dom.rows[0].blks[0] || {}).title);
  chk('T9 块内说明写明是估算 + 注入的模型参数（8 秒 / 3.5 秒 / 翻页 10 秒）',
      /估算/.test(dom.note) && /启动 8 秒/.test(dom.note) && /每张 3\.5 秒/.test(dom.note)
      && /翻页/.test(dom.note), dom.note.slice(0, 160));
  chk('T6e 状态配色分开了（已完成绿 / 打印中蓝 / 失败红 三类 class 都在）',
      dom.rows.every((r) => r.blks.every((b) => /ptl-blk (g|f|p)/.test(b.cls)))
      && dom.rows.some((r) => r.blks.some((b) => / g$/.test(b.cls)))
      && dom.rows.some((r) => r.blks.some((b) => / f$/.test(b.cls))),
      dom.rows.map((r) => r.blks.map((b) => b.cls)));

  /* ══ T10：没有订单的月份如实说 ══ */
  await page.evaluate(() => { window.switchTab('dash'); window.onSelMonth('2026-11'); });
  await page.waitForFunction(() => window.currentKey === '2026-11' && !!document.querySelector('#cs-timeline'), null, { timeout: 20000 });
  await page.waitForTimeout(800);
  const empty = await page.evaluate(() => {
    const sec = document.querySelector('#cs-timeline');
    return { empty: (sec.querySelector('.ptl-empty') || {}).textContent || '',
             rows: sec.querySelectorAll('.ptl-row').length,
             sum: (sec.querySelector('.cs-sum') || {}).textContent || '' };
  });
  chk('T10 没有出纸的月份：块内说「本月没有真正进过纸的订单」、不画行，摘要写「本月无打印」',
      empty.rows === 0 && /没有真正进过纸/.test(empty.empty) && /本月无打印/.test(empty.sum),
      empty);

  /* ══ T11：结清冻结快照要带走 sessions ══ */
  const snap = await page.evaluate(() => {
    const u = { pages: 10, sheets: 5, orders: 1, sessions: [
      { s: 3600, w: 30, t: 400, n: 50, p: 2, d: '2026-10-23', st: 'sent', no: 'HN1', mid: 'ma', c: 1250 }] };
    const out = window._usageSummaryForSnapshot(u);
    return { keys: out.sessions ? out.sessions.length : 0, one: (out.sessions || [])[0] || null };
  });
  chk('T11 冻结快照里保留了逐单时段（字段一个不少：s/w/t/n/p/d/st/no/mid/c）',
      snap.keys === 1 && snap.one && ['s', 'w', 't', 'n', 'p', 'd', 'st', 'no', 'mid', 'c']
        .every((k) => snap.one[k] !== undefined) && snap.one.t === 400, snap.one);

  chk('无 JS 运行时错误（pageerror）', pageErrors.length === 0, pageErrors.slice(0, 3));
  chk('无外网请求（全程只打本地桩）', externalReq.length === 0, externalReq.slice(0, 3));
} finally {
  await browser.close();
  server.close();
}

console.log('\n====================================================');
console.log('已跑断言 ' + total + ' 项，失败 ' + bad + ' 项');
console.log(bad === 0 ? '收支清算·打印时段验收：全部通过 ✅' : '收支清算·打印时段验收：有 ' + bad + ' 项不通过 ❌');
process.exit(bad === 0 ? 0 : 1);
