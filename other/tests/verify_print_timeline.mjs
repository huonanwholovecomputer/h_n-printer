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
 *   T7 摘要（筛选条上的圆角标）与块内同一份会话表：4 单 / 合计 X
 *   T8 悬停文案把「发起、开打、预估完成、张数、状态」都写出来
 *   T9 块内说明写明是估算 + 注入的模型参数（8 秒 / 3.5 秒 / 翻页 10 秒）
 *   T10 没有订单的月份如实说「本月无打印」，不画空行、不假装 0 单
 *   T11 结清冻结快照必须带上 sessions（否则结清后这块永远画不出来）
 *   T12 模型串坏掉/没注入时回落默认值，页面不炸（裸 HTML 直接打开就是这种情形）
 *   T13 v7.40：打印时段在标题栏是**独立标签页**，收支清算页里不再有这块
 *   T14 逐单明细表与时间轴同源（同样 4 单，末行合计 = 会话表合计）
 *   T15 v7.40：悬停十字线 —— 竖线 + 交汇处 00:00 时刻（按所在行的时间窗算），连续移动只改 transform 不重绘
 *   T16 v7.40：右侧合计列不再撑出卡片（110 单 · 810 张 · 2 小时 56 分），各行时间轨道左右端仍一致
 *   T17 v7.41：每行比例尺最小 1 小时 + 30 分钟整格 —— 只有一单的那天不许再被放大成巨条
 *          （现场 2026-12-11：12 张 · 2 分 33 秒 占了整行 25% 宽）
 *   T18 v7.42：逐单明细行距统一 —— 有等待的单不再多插一行（用户截图：行高一跳一跳），
 *          等待信息改成同一行的浅色后缀 + 悬停，整张表每行等高（实测像素高一致）。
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
  /* v7.40：打印时段是标题栏的独立标签页（不再是收支清算里的折叠块） */
  await page.evaluate((k) => { window.switchTab('timeline'); window.onSelMonth(k); }, month);
  try {
    await page.waitForFunction((k) => window.currentKey === k && !!document.querySelector('#timelineSection'), month, { timeout: 20000 });
  } catch (e) {
    const diag = await page.evaluate(() => ({
      key: window.currentKey, mode: typeof FINANCE_MODE !== 'undefined' ? FINANCE_MODE : '?',
      tab: (document.querySelector('#tab-timeline') || {}).textContent ? document.querySelector('#tab-timeline').textContent.slice(0, 200) : null,
      csCount: document.querySelectorAll('.cs').length,
      hasRender: typeof window.renderTimeline === 'function',
      members: (window.getMembers ? window.getMembers().length : -1),
    }));
    console.log('[DIAG] ' + JSON.stringify(diag));
    console.log('[DIAG pageerror] ' + JSON.stringify(pageErrors.slice(0, 3)));
    throw e;
  }
  /* 等用量真的取到（筛选条上的摘要不再显示「统计中…」） */
  await page.waitForFunction(() => {
    const s = document.querySelector('#timeline-month-sum');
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
  /* v7.40：独立标签页里内容是常驻展开的（不再有折叠摘要行要点击） */
  await page.waitForTimeout(450);
  const dom = await page.evaluate(() => {
    const sec = document.querySelector('#timelineSection');
    const rows = Array.prototype.slice.call(sec.querySelectorAll('.ptl-row'));
    const laneW = (r) => (r.querySelector('.ptl-lane') || {}).getBoundingClientRect
      ? r.querySelector('.ptl-lane').getBoundingClientRect().width : 0;
    return {
      sum: (document.querySelector('#timeline-month-sum') || {}).textContent || '',
      rows: rows.map((r) => ({
        day: (r.querySelector('.ptl-day') || {}).textContent || '',
        lo: parseFloat(r.getAttribute('data-lo')), hi: parseFloat(r.getAttribute('data-hi')),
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
      title: (sec.querySelector('h2') || {}).textContent || '',
      empty: sec.querySelectorAll('.ptl-empty').length,
    };
  });
  chk('T6a 三天各一行、一共 4 个时段块（没有把单挤成一根线）',
      dom.rows.length === 3
      && dom.rows.reduce((a, r) => a + r.blks.length, 0) === 4 && dom.empty === 0,
      { rows: dom.rows.length, blks: dom.rows.map((r) => r.blks.length) });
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
  chk('T7 筛选条摘要与块内同一份会话表：4 单 + 合计时长',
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

  /* ══ T17：v7.41 一行的比例尺（现场 2026-12-11：只有一单的那天被画成巨条） ══
     现场：11-14 只有一单（12 张 · 2 分 33 秒），旧口径「不足 10 分钟按 10 分钟兜底」
     ⇒ 153 / 600 = 25.5% 行宽，比 67 单那天的整段还长。现在窗口最小 1 小时 + 对齐 30 分钟。
     夹具里 10-23（376 秒一单）与 10-25（47 秒一单）都是「只有一单」的天，正好当哨兵。 */
  const narrow = dom.rows.filter((r) => r.blks.length === 1);
  chk('T17a 单日只有一单的行：比例尺（data-hi − data-lo）至少 1 小时、且是 30 分钟整格',
      narrow.length === 2 && narrow.every((r) => r.hi - r.lo >= 3600 && (r.hi - r.lo) % 1800 === 0
        && r.lo % 1800 === 0 && r.hi % 1800 === 0),
      narrow.map((r) => ({ day: r.day.trim().slice(0, 6), lo: r.lo, hi: r.hi })));
  const shortRow = narrow.filter((r) => r.day.indexOf('10-25') === 0)[0];   /* 47 秒那一单 */
  const longRow = narrow.filter((r) => r.day.indexOf('10-23') === 0)[0];    /* 376 秒那一单 */
  chk('T17b 柱宽 = 这一单时长 ÷ 行比例尺；47 秒那一单只剩 1.3% 行宽（旧口径 7.8%）且像素仍 >= 2px',
      !!shortRow && !!longRow
      && Math.abs(longRow.blks[0].width - dur(50, 2) / (longRow.hi - longRow.lo) * 100) < 0.3
      && Math.abs(shortRow.blks[0].width - dur(3, 2) / (shortRow.hi - shortRow.lo) * 100) < 0.3
      && shortRow.blks[0].width <= 3 && shortRow.blks[0].w >= 2,
      narrow.map((r) => ({ day: r.day.trim().slice(0, 5), width: r.blks[0].width,
                           px: Math.round(r.blks[0].w), span: r.hi - r.lo })));
  chk('T17c 行首写的就是这对整点时刻（19:41–19:51 那种 ⇒ 19:30–20:30，一眼看出是尺子）',
      narrow.every((r) => {
        const hh = (s) => String(Math.floor(s / 3600)).padStart(2, '0') + ':' + String(Math.floor((s % 3600) / 60)).padStart(2, '0');
        const want = hh(r.lo) + '–' + hh(r.hi);
        return r.day.indexOf(want) >= 0;
      }),
      narrow.map((r) => r.day.trim()));
  chk('T17d _ptlWindow 是唯一出口：最小 3600 秒 + 30 分钟整格 + 贴午夜也不越界',
      await page.evaluate(() => {
        const w = window._ptlWindow;
        if (typeof w !== 'function') return false;
        const a = w(19 * 3600 + 41 * 60, 19 * 3600 + 51 * 60);   /* 现场那一行 ⇒ 19:30–20:30 */
        const b = w(5, 65);                                      /* 凌晨：不许出现负数 */
        const c = w(86300, 86450);                               /* 贴午夜：不许越过 86400 */
        const ok = (r) => r[0] >= 0 && r[1] <= 86400 && r[1] - r[0] >= 3600
          && r[0] % 1800 === 0 && r[1] % 1800 === 0;
        return a[0] === 70200 && a[1] === 73800 && ok(b) && ok(c);
      }),
      await page.evaluate(() => {
        const w = window._ptlWindow;
        return { a: w(19 * 3600 + 41 * 60, 19 * 3600 + 51 * 60), b: w(5, 65), c: w(86300, 86450) };
      }));

  /* ══ T15：十字线（v7.40 用户要求：悬停一根竖线 + 交汇处写具体时刻，且不能卡顿） ══
     ① 竖线与时刻牌都出现、时刻按「鼠标所在那一行」的比例尺算（各行时间窗不同，别拿全局算）；
     ② 连续移动只改 transform 与一段文字 —— 节点不重建（重建一次就要重排整块，必然卡顿）。 */
  const spot = await page.evaluate(() => {
    const row = document.querySelectorAll('#timelineSection .ptl-row')[0];
    const l = row.querySelector('.ptl-lane').getBoundingClientRect();
    return { x: l.left + l.width * 0.35, y: l.top + l.height / 2,
             lo: +row.getAttribute('data-lo'), hi: +row.getAttribute('data-hi'), laneW: l.width,
             laneLeft: l.left, rootLeft: document.querySelector('#timelineSection .ptl-rows').getBoundingClientRect().left };
  });
  await page.mouse.move(spot.x, spot.y);
  await page.waitForTimeout(120);
  const cross = await page.evaluate((sp) => {
    const root = document.querySelector('#timelineSection .ptl-rows');
    const c = root.querySelector('.ptl-cursor'), t = root.querySelector('.ptl-cursor-time');
    const sec = sp.lo + 0.35 * (sp.hi - sp.lo);
    const want = String(Math.floor(sec / 3600)).padStart(2, '0') + ':' + String(Math.floor((sec % 3600) / 60)).padStart(2, '0');
    const m = /translate3d\(([-0-9.]+)px/.exec(c.style.transform || '');
    const mins = (s) => { const p = String(s).split(':'); return p.length === 2 ? (+p[0]) * 60 + (+p[1]) : NaN; };
    return { cursorOn: getComputedStyle(c).display !== 'none', badgeOn: getComputedStyle(t).display !== 'none',
             badge: (t.textContent || '').trim(), want: want, fmt: /^\d{2}:\d{2}$/.test((t.textContent || '').trim()),
             diffMin: Math.abs(mins(t.textContent) - mins(want)),
             lineX: m ? +m[1] : NaN, wantX: (sp.laneLeft - sp.rootLeft) + sp.laneW * 0.35 };
  }, spot);
  chk('T15a 悬停出现竖线与时刻牌，时刻按所在行的时间窗算（35% 处，±1 分钟；格式 00:00）',
      cross.cursorOn && cross.badgeOn && cross.fmt && cross.diffMin <= 1
      && Math.abs(cross.lineX - cross.wantX) <= 2, cross);
  await page.evaluate(() => { document.querySelector('#timelineSection .ptl-cursor').setAttribute('data-probe', '1'); });
  const seq = [];
  for (let i = 1; i <= 6; i++) {
    await page.mouse.move(spot.x + i * 15, spot.y);
    seq.push(await page.evaluate(() => {
      const root = document.querySelector('#timelineSection .ptl-rows');
      const c = root.querySelector('.ptl-cursor');
      return { probe: c.getAttribute('data-probe'), badge: (root.querySelector('.ptl-cursor-time').textContent || '').trim(),
               x: c.style.transform, rows: root.querySelectorAll('.ptl-row').length };
    }));
  }
  chk('T15b 连续移动只改 transform/文字（十字线节点不重建 ⇒ 不整块重绘、不卡顿；行数不变）',
      seq.every((s) => s.probe === '1') && seq.every((s) => s.rows === 3)
      && new Set(seq.map((s) => s.badge)).size > 1
      && seq.every((s, i) => i === 0 || parseFloat(s.x.split(',')[0].replace('translate3d(', '')) > parseFloat(seq[i - 1].x.split(',')[0].replace('translate3d(', ''))),
      seq.map((s) => s.badge + '@' + s.x));

  /* ══ T16：右侧合计列不再撑出卡片（现场：110 单 · 810 张 · 2 小时 56 分 被裁） ══
     直接把最长的合计文字写进去、让 _ptlFitMetaText() 重新量：列宽要被撑开，
     各行时间轨道左右端仍一致（各自 grid 用 max-content 会让轨道参差），文字不越过卡片内容区。 */
  const t16 = await page.evaluate(() => {
    const sec = document.querySelector('#timelineSection');
    const wrap = sec.querySelector('.ptl-rows');
    const meta = wrap.querySelector('.ptl-meta');
    const before = wrap.style.getPropertyValue('--ptl-meta-w');
    meta.textContent = '110 单 · 810 张 · 2 小时 56 分';
    window._ptlFitMetaText();
    const after = wrap.style.getPropertyValue('--ptl-meta-w');
    const cs = getComputedStyle(sec);
    const rightEdge = sec.getBoundingClientRect().right - parseFloat(cs.paddingRight) - parseFloat(cs.borderRightWidth);
    const lanes = Array.prototype.slice.call(wrap.querySelectorAll('.ptl-lane')).map((l) => {
      const b = l.getBoundingClientRect(); return [Math.round(b.left), Math.round(b.right)];
    });
    const metas = Array.prototype.slice.call(wrap.querySelectorAll('.ptl-meta')).map((m) => Math.round(m.getBoundingClientRect().right));
    const row = wrap.querySelector('.ptl-row');
    return { before: before, after: after,
             laneSame: lanes.every((l) => l[0] === lanes[0][0] && l[1] === lanes[0][1]), lanes: lanes[0],
             overflow: Math.max.apply(null, metas) - rightEdge,
             rowScroll: row.scrollWidth, rowClient: row.clientWidth };
  });
  chk('T16a 最长的「N 单 · N 张 · X 时间」会把合计列撑开、且各行时间轨道左右端一致',
      parseFloat(t16.after) > parseFloat(t16.before) && t16.laneSame && t16.rowScroll <= t16.rowClient + 1, t16);
  chk('T16b 合计文字不再越过卡片内容区右边界（现场被裁的那条）', t16.overflow <= 0, t16);

  /* ══ T10：没有订单的月份如实说 ══ */
  await page.evaluate(() => { window.switchTab('timeline'); window.onSelMonth('2026-11'); });
  await page.waitForFunction(() => window.currentKey === '2026-11' && !!document.querySelector('#timelineSection'), null, { timeout: 20000 });
  await page.waitForTimeout(800);
  const empty = await page.evaluate(() => {
    const sec = document.querySelector('#timelineSection');
    return { empty: (sec.querySelector('.ptl-empty') || {}).textContent || '',
             rows: sec.querySelectorAll('.ptl-row').length,
             sum: (document.querySelector('#timeline-month-sum') || {}).textContent || '' };
  });
  chk('T10 没有出纸的月份：块内说「本月没有真正进过纸的订单」、不画行，摘要写「本月无打印」',
      empty.rows === 0 && /没有真正进过纸/.test(empty.empty) && /本月无打印/.test(empty.sum),
      empty);

  /* ══ T13：v7.40 独立标签页（用户 2026-12-10 要求：不要塞在收支清算里） ══ */
  const tabs = await page.evaluate(() => {
    const btn = document.querySelector('#tabNav button[data-tab="timeline"]');
    const cov = document.querySelector('#tabNav button[data-tab="coverage"]');
    return {
      hasTlBtn: !!btn, tlText: btn ? btn.textContent.trim() : '',
      hasCovBtn: !!cov, covText: cov ? cov.textContent.trim() : '',
      hasTlPane: !!document.querySelector('#tab-timeline'),
      hasCovPane: !!document.querySelector('#tab-coverage'),
      fn: [typeof window.renderTimeline, typeof window.renderCoverage],
    };
  });
  chk('T13a 标题栏多了「🕒 打印时段」「📊 覆盖率与耗材」两个页签，且都有独立渲染函数',
      tabs.hasTlBtn && /打印时段/.test(tabs.tlText) && tabs.hasCovBtn && /覆盖率与耗材/.test(tabs.covText)
      && tabs.hasTlPane && tabs.hasCovPane && tabs.fn.join(',') === 'function,function', tabs);
  await page.evaluate(() => window.switchTab('dash'));
  await page.waitForTimeout(300);
  const dashClean = await page.evaluate(() => {
    const el = document.querySelector('#tab-dash');
    return {
      csTl: !!document.querySelector('#tab-dash #cs-timeline'),
      csCov: !!document.querySelector('#tab-dash #coverageStatsSection'),
      titleHit: (el.textContent || '').indexOf('打印时段') >= 0 || (el.textContent || '').indexOf('覆盖率与耗材') >= 0,
      csCount: document.querySelectorAll('#tab-dash .cs').length,
    };
  });
  chk('T13b 收支清算页里已经不再有这两块（也不再出现在折叠明细区里，块数 14 → 13；v7.54 新增完整转账链块）',
      dashClean.csTl === false && dashClean.csCov === false && dashClean.titleHit === false
      && dashClean.csCount === 13, dashClean);

  /* ══ T14：逐单明细表（与时间轴同源，末行合计 = 会话表合计） ══ */
  await page.evaluate(() => { window.switchTab('timeline'); window.onSelMonth('2026-10'); });
  await page.waitForFunction(() => window.currentKey === '2026-10' && !!document.querySelector('#timelineSection table tbody tr'), null, { timeout: 20000 });
  const det = await page.evaluate(() => {
    const sec = document.querySelector('#timelineSection');
    const tbody = sec.querySelector('table tbody');
    const rows = Array.prototype.slice.call(tbody ? tbody.querySelectorAll('tr') : []);
    const foot = sec.querySelector('table tfoot tr');
    return {
      n: rows.length,
      first: rows[0] ? Array.prototype.map.call(rows[0].children, (td) => td.textContent.trim()) : [],
      no: rows.map((tr) => (tr.children[1] || {}).textContent || ''),
      foot: foot ? foot.textContent.replace(/\s+/g, ' ').trim() : '',
      sumSheets: 50 + 10 + 5 + 3,
      /* v7.42：行高一致性 —— 用真实像素高量，别用「长得一样」这种眼睛判据 */
      heights: rows.map((tr) => Math.round(tr.getBoundingClientRect().height)),
      nested: rows.reduce((a, tr) => a + tr.querySelectorAll('td div').length, 0),
      /* 等待信息现在只能是「时刻格里的一个 span」（浅色后缀），不是新起一行 */
      waitSpans: rows.map((tr) => (tr.children[0] ? tr.children[0].querySelectorAll('span').length : 0)),
      waitTitle: rows.map((tr) => tr.children[0] ? (tr.children[0].getAttribute('title') || '') : ''),
    };
  });
  chk('T14a 逐单明细 4 行、按日期时刻升序（首行 = 10-23 10:05 开打那单）',
      det.n === 4 && /^10-23 10:05/.test(det.first[0] || '') && det.no[0] === 'HN20261023-001',
      det);
  chk('T14b 逐单明细末行合计 = 会话表张数合计（68 张）与实收合计',
      /合计 4 单/.test(det.foot) && det.foot.indexOf(det.sumSheets + ' 张') >= 0 && /50\.00/.test(det.foot),
      det.foot);

  /* T18（v7.42）：用户截图「这一页有严重的视觉失衡，行距需要保持一致，参考打印机折旧」——
     有等待的单（A 等了 300 秒、B 等了 30 秒）原来会在时刻下面多插一行，行高一跳一跳。
     现在所有行等高：时刻格里不许再出现子 div，等待信息是同一行的浅色后缀 + title 悬停。 */
  chk('T18a 逐单明细每行等高（实测像素高一致，±1px），不再一行两行一行一行',
      det.heights.length === 4 && Math.max.apply(null, det.heights) - Math.min.apply(null, det.heights) <= 1
      && det.heights.every((h) => h > 0), det.heights);
  chk('T18b 时刻格里没有子 div（等待信息只占一行），有等待的两单只多出一个内联 span',
      det.nested === 0 && det.waitSpans.filter((n) => n === 1).length === 2
      && det.waitSpans.filter((n) => n === 0).length === 2,
      { nested: det.nested, waitSpans: det.waitSpans });
  chk('T18c 完整文案没丢：有等待的两行带 title 悬停文案，没等待的两行没有',
      det.waitTitle.filter((t) => t && t.length >= 8).length === 2
      && det.waitTitle.filter((t) => !t).length === 2, det.waitTitle);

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
