/* 验收 · 收支清算 v7.10 两个钱相关需求的**真实渲染**（需求 A 硒鼓所属打印机 / 需求 B 废纸）
 *
 * 为什么必须真浏览器：这两条需求的落点都是「渲染出来的表格 + 可编辑的输入框 + 保存链路」：
 *   ① 「所属打印机」列只有在有耗材行时才出现（表头/列数/单元格文案是渲染结果）；
 *   ② 废纸格是 contenteditable 之外的 <input>，改完要经 oninput/onchange → updWastePaper → save()
 *      → POST /api/proxy/finance/config 真正落库，再重绘成「正常 N + 废 M 张」；
 *   ③ 切换月份要看对应月的人工值（不是内存里的旧值）；
 *   ④ 非法输入必须不落库、弹错、恢复有效值；
 *   ⑤ v7.32：真键盘边打边存 + 「输入到一半被 renderDash() 整块重画」时值和光标都不能丢
 *      （现场报「填了被覆盖 / 没传回云端」，B12–B17 就是这条路径）。
 * 这些都只有真渲染 + 真请求能回答。
 *
 * 做法：起本地 HTTP 服务（静态文件来自 local_print_tool/finance/，/api/** 全部打桩，
 * 绝不发外网请求），Playwright 打开 settlement.html，按场景逐条断言：
 *   A 基线：用纸统计 / 长期耗材摊销 两个区块的数字、废纸预估与人工值、接口带了 status；
 *   B 编辑废纸：改 → 落库 → 重绘；清空 → 删格；填 0 → 与留空不同；非法输入 → 不落库；
 *     B*（v7.32）真键盘：边打边存 → 输入中被 renderDash() 重画 → 值与光标都在 → 接着敲 → 失焦收尾；
 *   C 采购支出表：「所属打印机」列只在耗材行出现，硒鼓行是下拉且选中了台账里的机器；
 *   D 切换月份：11 月读 11 月的人工值/预估，切回 10 月值复原。
 *
 * 用法：node tests/verify_money_features_render.mjs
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
const OUT_DIR = path.join(ROOT, '截图展示', 'v7.10_钱相关需求');
const STAMP = new Date().toISOString().replace(/[:.]/g, '-').replace('T', '_').slice(0, 19);

let bad = 0, total = 0;
function chk(name, cond, detail) {
  total++;
  if (!cond) bad++;
  console.log('[' + (cond ? 'PASS' : 'FAIL') + '] ' + name + (!cond && detail !== undefined ? '  -- ' + detail : ''));
}

/* ── 夹具 ───────────────────────────────────────────────────────────────── */
const P1020 = { id: 'p1020', name: 'HP LaserJet 1020', model: 'HP LaserJet 1020',
                client_id: 'c1020', price: 0, life_pages: 0, life_mode: 'estimated',
                status: 'active', billing: 'team', owner: 'shared' };
const PM232 = { id: 'pm232', name: 'HP LaserJet MFP M232-M237', model: 'HP LaserJet MFP M232-M237',
                client_id: 'cm232', price: 0, life_pages: 0, life_mode: 'estimated',
                status: 'active', billing: 'team', owner: 'shared' };

const STORE = {
  config: {
    investRate: 0.05, scoreCap: 15, passwords: {}, memberBindings: {},
    members: [{ id: 'ma', name: '张三', color: '#4472C4' },
              { id: 'mb', name: '李四', color: '#ED7D31' }],
    printers: [P1020, PM232],
    purchaseBasis: 'equal',
    /* 10 月：李四填了 8 张人工废纸，张三留空（用预估） */
    waste_paper: { '2026-10': { mb: 8 } },
  },
  records: {
    expenses: [
      /* 硒鼓，指定给 M232（需求 A 的核心数据） */
      { id: 'e2', date: '2026-10-22', item: 'M232 硒鼓', kind: 'toner',
        units: 3000, amount: 128.98, payer: 'ma', printer_id: 'pm232' },
      /* A4纸：不分机器 */
      { id: 'e1', date: '2026-10-01', item: 'A4纸一箱', kind: 'paper', units: 1000, amount: 100, payer: 'ma' },
      /* 普通采购：不该有「所属打印机」下拉 */
      { id: 'e3', date: '2026-10-05', item: '文件夹', kind: 'other', amount: 20, payer: 'mb' },
      /* 11 月：只为让月份下拉里有 11 月 */
      { id: 'e4', date: '2026-11-02', item: '11月A4纸', kind: 'paper', units: 500, amount: 50, payer: 'ma' },
    ],
    /* 2026-11-15：代收收入去掉了日期列（记录归属当前结算月），留一条记录验渲染 */
    income: [{ id: 'i1', date: '2026-10-22', memberId: 'ma', amount: 377.6 }],
    scores: [], transfers: [],
  },
  notes: {}, meta: { version: 1 },
};

function ord(id, who, status, day, cid, files, price) {
  return { order_id: id, order_number: 'HN2026' + day.slice(0, 2) + day.slice(3, 5) + '-00' + id,
           source: 'local', openid: 'local', nickname: '', owner_name: who,
           status: status, total_price: price, created_at: '2026-' + day + ' 10:00:00',
           files_count: files.length, total_page_count: files.reduce((a, f) => a + f.total_pages, 0),
           total_sheet_count: files.reduce((a, f) => a + f.total_sheets, 0),
           received_client: cid, received_label: '', files: files };
}
/* 10 月订单（**全部排在硒鼓采购日 10-22 之后**：老口径「采购日之前的用量不算这批」，
   排在前面会让本月摊销变成 0，验收就测不到按机摊销了）：
   · 张三 sent 3 张（1020 打，6 页）
   · 李四 sent 2 张（M232 打，4 页）
   · 张三 failed 5 张（没产出 ⇒ 废纸预估 5）
   · 李四 canceled 3 张（人工值 8 覆盖掉）
   11 月订单：张三 sent 4 张、李四 failed 6 张（11 月预估 6，没人填人工值） */
const ORDERS_10 = [
  ord(1, '张三', 'sent', '10-23', 'c1020', [{ status: 'sent', total_sheets: 3, total_pages: 6 }], 1.8),
  ord(2, '李四', 'sent', '10-24', 'cm232', [{ status: 'sent', total_sheets: 2, total_pages: 4 }], 1.2),
  ord(3, '张三', 'failed', '10-25', 'cm232', [{ status: 'failed', total_sheets: 5, total_pages: 10 }], 3.0),
  ord(4, '李四', 'canceled', '10-26', 'c1020', [{ status: 'canceled', total_sheets: 3, total_pages: 6 }], 1.8),
];
const ORDERS_11 = [
  ord(5, '张三', 'sent', '11-03', 'c1020', [{ status: 'sent', total_sheets: 4, total_pages: 8 }], 2.4),
  ord(6, '李四', 'failed', '11-04', 'cm232', [{ status: 'failed', total_sheets: 6, total_pages: 12 }], 3.6),
];

/* ── 桩服务 ─────────────────────────────────────────────────────────────── */
const posts = [];       // 保存请求体（断言「有没有真的落库」）
const revenueHits = []; // 用量查询（断言 status 参数把失败终态单也拉回来了）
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
          try { posts.push(JSON.parse(b)); } catch (e) { posts.push({ raw: b }); }
          json(res, { success: true, server_version: posts.length + 1 });
        });
      }
      return json(res, { success: true, data: STORE });
    }
    if (p === '/api/local/finance_auth/status') {
      return json(res, { success: true, modules: {}, needs_setup: [],
                         session: { active: false, modules: [], expires_in: 0 },
                         session_ttl: 1800, read_only: false, integrity: 'ok' });
    }
    /* 解锁：真页面里 save() 没有 finance_session 会把写操作挂起（_pendingSave），
       所以渲染验收必须先拿到会话，否则「改废纸 → 落库」根本不会发请求。 */
    if (p === '/api/local/finance_auth/unlock') {
      let b = '';
      req.on('data', (c) => { b += c; });
      return req.on('end', () => {
        let mod = 'expense';
        try { mod = JSON.parse(b).module || 'expense'; } catch (e) {}
        json(res, { success: true, code: 'ok', message: '',
                    session: 'test-session-' + mod, expires_in: 1800,
                    modules: ['expense', 'income', 'transfer', 'settings', 'score', 'auth',
                              'orderstatus', 'orderprinter'],
                    stored_hash: null });
      });
    }
    if (p === '/api/proxy/pricing') {
      return json(res, { success: true, data: { simplex_price: 0.3, duplex_price: 0.4,
        cover_page_price: 0.1, delivery_percentages: {}, urgency_prices: {} } });
    }
    if (p === '/api/proxy/admin/statistics/months') {
      return json(res, { success: true, data: { months: [{ month: '2026-10' }, { month: '2026-11' }] } });
    }
    if (p === '/api/proxy/admin/statistics/revenue') {
      const start = u.searchParams.get('start_date') || '';
      const status = u.searchParams.get('status') || '';
      revenueHits.push({ start, status });
      const month = start.slice(0, 7);
      const orders = month === '2026-11' ? ORDERS_11 : ORDERS_10;
      return json(res, { success: true, data: { period: {}, revenue_summary: {}, by_user: [], orders } });
    }
    if (p === '/api/local/orders') return json(res, { success: true, data: { orders: [] } });
    if (p === '/api/local/data') return json(res, { success: true, data: null });
    if (p === '/api/local/bindings') return json(res, { success: true, data: {} });
    if (p === '/api/local/external_prints') return json(res, { success: true, orders: [], count: 0, skipped: 0,
      simplex_price: 0.3, duplex_price: 0.4, owner_name: '' });
    return json(res, { success: true, data: null });
  }
  const file = p === '/' ? 'settlement.html' : p.replace(/^\//, '');
  const fp = file === 'settlement.html' ? HTML_PATH : path.join(FINANCE, file);
  if (!fs.existsSync(fp) || fs.statSync(fp).isDirectory()) { res.writeHead(404); return res.end('not found'); }
  const ext = path.extname(fp);
  res.writeHead(200, { 'Content-Type': ext === '.html' ? 'text/html; charset=utf-8'
    : ext === '.js' ? 'application/javascript; charset=utf-8' : 'application/octet-stream' });
  res.end(fs.readFileSync(fp));
});

const port = await new Promise((r) => server.listen(0, '127.0.0.1', () => r(server.address().port)));
const BASE = 'http://127.0.0.1:' + port;
fs.mkdirSync(OUT_DIR, { recursive: true });

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1600, height: 1200 }, deviceScaleFactor: 1 });
const pageErrors = [];
const externalReq = [];
page.on('pageerror', (e) => pageErrors.push(e.message));
page.on('request', (r) => { if (!r.url().startsWith(BASE) && !r.url().startsWith('data:')) externalReq.push(r.url()); });

/* 打开页面 → 拿会话（否则 save() 被挂起，永远不发请求）→ 切到指定月份 → 等「用纸统计」渲染完 */
async function openDash(month) {
  const want = month || '2026-10';
  await page.goto(BASE + '/settlement.html', { waitUntil: 'domcontentloaded' });
  await page.waitForFunction(() => typeof window.financeUnlock === 'function', null, { timeout: 20000 });
  await page.evaluate(() => window.financeUnlock('expense', '123456'));
  await page.waitForFunction(() => !!window.FINANCE_SESSION, null, { timeout: 10000 });
  /* 页面启动时把 currentKey 取成「最新有记录的月」= 2026-11，这里显式切到要验的月 */
  await page.evaluate((k) => { window.switchTab('dash'); window.onSelMonth(k); }, want);
  await page.waitForFunction((k) => window.currentKey === k && document.querySelector('#paperStatsSection'), want, { timeout: 20000 });
  await page.waitForFunction(() => {
    const sec = document.querySelector('#paperStatsSection');
    return sec && sec.querySelectorAll('tbody tr').length >= 2 && !sec.querySelector('.loading-spin');
  }, null, { timeout: 20000 });
  /* 摊销区块要多等一拍（它要等「最早采购月 → 本月」全部月份的用量） */
  await page.waitForTimeout(600);
}

/* 切 tab 走 switchTab()，不经鼠标：页面在保存/加载期间会盖一层 #blockOverlay 挡点击 */
async function goTab(name) {
  await page.evaluate((n) => {
    const ov = document.querySelector('#blockOverlay');
    if (ov) ov.classList.remove('show');
    window.switchTab(n);
  }, name);
  await page.waitForTimeout(300);
}
async function goMonth(key) {
  await page.evaluate((k) => { window.switchTab('dash'); window.onSelMonth(k); }, key);
  await page.waitForFunction((k) => window.currentKey === k && document.querySelector('#paperStatsSection'), key, { timeout: 20000 });
  await page.waitForFunction(() => {
    const sec = document.querySelector('#paperStatsSection');
    return sec && sec.querySelectorAll('tbody tr').length >= 2 && !sec.querySelector('.loading-spin');
  }, null, { timeout: 20000 });
  await page.waitForTimeout(600);
}
/* 等保存请求真的发出（save() 有 250ms 防抖，再走 _saveToServer） */
async function waitPostsAtLeast(n, timeoutMs) {
  const t0 = Date.now();
  while (posts.length < n && Date.now() - t0 < (timeoutMs || 8000)) await page.waitForTimeout(100);
  return posts.length;
}

const dashSnap = () => page.evaluate(() => {
  const sec = document.querySelector('#paperStatsSection');
  const rows = [...(sec ? sec.querySelectorAll('tbody tr') : [])].map((tr) => {
    const tds = [...tr.children];
    const inp = tr.querySelector('input.inp-waste');
    return {
      who: (tds[0] ? tds[0].textContent.trim() : ''),
      normal: (tds[1] ? tds[1].textContent.trim() : ''),
      value: inp ? inp.value : null,
      placeholder: inp ? inp.getAttribute('placeholder') : null,
      total: (tds[3] ? tds[3].textContent.trim() : ''),
      src: (tds[4] ? tds[4].textContent.trim() : ''),
    };
  });
  const amort = document.querySelector('#consumableSection');
  const amThs = [...(amort ? amort.querySelectorAll('thead th') : [])].map((t) => t.textContent.trim());
  const amRows = [...(amort ? amort.querySelectorAll('tbody tr') : [])].map((tr) => [...tr.children].map((td) => td.textContent.trim()));
  return {
    title: sec ? sec.querySelector('h2').textContent.trim() : '',
    rows,
    foot: sec ? [...sec.querySelectorAll('tr.tfoot td')].map((td) => td.textContent.trim()) : [],
    memo: sec ? (sec.lastElementChild ? sec.lastElementChild.textContent : '') : '',
    amThs, amRows,
    toasts: [...document.querySelectorAll('#toastWrap .toast')].map((t) => t.textContent.trim()),
    currentKey: window.currentKey,
  };
});

const lastPost = () => {
  const b = posts[posts.length - 1];
  return b && b.data ? b.data : null;
};
const wasteOf = (month, mid) => {
  const d = lastPost();
  const wp = d && d.config && d.config.waste_paper;
  return wp && wp[month] && Object.prototype.hasOwnProperty.call(wp[month], mid) ? wp[month][mid] : null;
};
const setWaste = async (memberName, val) => {
  await page.evaluate(({ name, v }) => {
    const rows = [...document.querySelectorAll('#paperStatsSection tbody tr')];
    const tr = rows.find((r) => (r.children[0] || {}).textContent.trim() === name);
    const inp = tr.querySelector('input.inp-waste');
    inp.value = v;
    inp.dispatchEvent(new Event('change', { bubbles: true }));
  }, { name: memberName, v: val });
  /* save() → 250ms 防抖 → POST；等够再断言 */
  await page.waitForTimeout(1200);
};

/* ══════════════════════════════════════════════════════════════
   A. 基线：用纸统计 + 长期耗材摊销
   ══════════════════════════════════════════════════════════════ */
console.log('\n════ A. 基线渲染 ════');
await openDash('2026-10');
let snap = await dashSnap();
const rowOf = (s, who) => s.rows.find((r) => r.who === who) || {};
const zhang = rowOf(snap, '张三'), li = rowOf(snap, '李四');

chk('A1 页面出现「🧻 用纸统计」区块', snap.title.indexOf('用纸统计') >= 0, snap.title);
chk('A2 张三留空 ⇒ 废纸格是空的、placeholder = 预估 5',
    zhang.value === '' && zhang.placeholder === '5', JSON.stringify(zhang));
chk('A3 张三合计文案 = 「正常 3 + 废 5 张」（用户原话 xx+xx张）',
    zhang.total === '正常 3 + 废 5 张', zhang.total);
chk('A4 张三废纸来源标「预估」', zhang.src === '预估', zhang.src);
chk('A5 李四填了 8 ⇒ value=8、合计「正常 2 + 废 8 张」、来源「人工」',
    li.value === '8' && li.total === '正常 2 + 废 8 张' && li.src === '人工', JSON.stringify(li));
chk('A6 合计行：正常 5 + 废 13 张（3+2 正常 / 5+8 废纸）',
    (snap.foot[0] || '') === '合计' && (snap.foot[3] || '').replace(/\s+/g, ' ') === '正常 5 + 废 13 张',
    JSON.stringify(snap.foot));
chk('A7 说明文案写明废纸计入本月用纸量、A4纸摊销按它算',
    snap.memo.indexOf('计入本月用纸量') >= 0 && snap.memo.indexOf('A4 纸摊销') >= 0);
chk('A8 用量接口带上了 status 参数（否则拉不到「已取消/放弃打印」的失败单）',
    revenueHits.length > 0 && revenueHits.some((h) => /canceled/.test(h.status) && /failed/.test(h.status)),
    JSON.stringify(revenueHits.slice(0, 2)));

/* 长期耗材摊销（需求 A 的展示层） */
chk('A9 摊销表头新增「所属打印机」列', snap.amThs.indexOf('所属打印机') >= 0, JSON.stringify(snap.amThs));
const tonerRow = snap.amRows.find((r) => r[0] && r[0].indexOf('硒鼓') >= 0) || [];
/* 2026-11-15 口径变更：硒鼓页数 = 该机出纸页数 + 「打印失败」单没打出来的页数。
   本夹具里 M232 10 月 sent 2 单共 4 页，另有一单 failed（total_pages 10）⇒ 4 + 10 = 14 页。 */
/* 19 等效页 = 4（李四 sent 4 页，没采集覆盖率 ⇒ 1 页 = 1 等效页）
   + 10（张三 failed 单没打出来的磨损页）
   + 5（李四人工废纸 8 张 − 预估 3 张 = 5 张差额，按「废纸补记硒鼓磨损」每张 1 等效页计入）。
   v7.34 起硒鼓的计量单位是「等效页 @5%」，不再是物理页数。 */
chk('A10 硒鼓行的归属格写明「🖨 HP LaserJet MFP M232-M237 / 按该机本月 19 等效页摊」',
    (tonerRow[1] || '').indexOf('HP LaserJet MFP M232-M237') >= 0 && (tonerRow[1] || '').indexOf('按该机本月 19 等效页摊') >= 0,
    JSON.stringify(tonerRow.slice(0, 2)));
chk('A10b 用纸统计标题带「废纸补记硒鼓磨损」开关（默认开 = 旧口径，那 5 张差额就靠它进来）',
    await page.evaluate(() => {
      const box = document.querySelector('#paperStatsSection input[onchange*="setWasteWear"]');
      return !!box && box.checked
        && (box.parentElement.textContent || '').indexOf('废纸补记硒鼓磨损') >= 0;
    }));
chk('A11 本月摊销按「这台机 19 等效页」算：¥128.98 × 19 / 3000 = ¥0.82',
    (tonerRow[8] || '').indexOf('0.82') >= 0, tonerRow[8]);
chk('A12 摊销行文案写明按哪台机摊（v7.34 起计量单位是等效页 @5%）',
    (await page.evaluate(() => document.body.innerText)).indexOf('硒鼓摊销（按 HP LaserJet MFP M232-M237 本月 19 等效页 @5%）') >= 0,
    '未在页面文案里找到按机摊销行');
chk('A12b 摊销区块明说这段页数含失败单磨损（10 页）且取消/放弃不计',
    (await page.evaluate(() => document.body.innerText)).indexOf('本月另有 10 页来自没打出来的失败单') >= 0,
    '未找到失败单磨损提示行');
const paperRow = snap.amRows.find((r) => r[0] && r[0].indexOf('A4纸') >= 0) || [];
chk('A13 A4纸行仍按全队用纸量摊（不被打印机归属污染）',
    (paperRow[1] || '').indexOf('A4纸按全队') >= 0, JSON.stringify(paperRow.slice(0, 2)));
chk('A14 没有 JS 报错', pageErrors.length === 0, JSON.stringify(pageErrors));
chk('A15 没有发外网请求', externalReq.length === 0, JSON.stringify(externalReq.slice(0, 3)));

await page.screenshot({ path: path.join(OUT_DIR, 'A_基线_用纸统计与摊销_' + STAMP + '.png'), fullPage: true });

/* ── v7.33：废纸格按「订单明细状态列那把 🔒」的规矩上锁 ──────────────────────
   现场（2026-11-26 12:47）用户拍下那条「🔒 需要解锁后才能写入云端」的提示，
   回了一句「我并没有看到在哪里能够解锁」。原因：废纸格是全页唯一没有锁守卫的
   可编辑格，页面上也确实没有任何解锁入口。v7.33 照订单明细的做法补上：
   标题右侧一枚 .st-lock 的 🔒，锁定态格子 readonly、点一下就地弹密码框。 */
console.log('\n════ A*. v7.33 废纸格的锁 ════');
/* 桩后端给了「采购支出」会话 ⇒ unlocked.waste 一开始就是 true（这正是会话恢复别名
   那条逻辑生效的表现）。要量锁定态，先手动回到未解锁，等一下再放开。 */
await page.evaluate(() => { window.unlocked.waste = false; window.renderDash(); });
await page.waitForTimeout(300);
const lockState = () => page.evaluate(() => {
  const h2 = document.querySelector('#paperStatsSection h2');
  const btn = h2 && h2.querySelector('.st-lock');
  const inp = document.querySelector('#paperStatsSection tr[data-wmid="ma"] input.inp-waste');
  return {
    hasBtn: !!btn,
    btnText: btn ? btn.textContent.trim() : null,
    btnOn: btn ? btn.className.indexOf('on') >= 0 : null,
    btnClick: btn ? (btn.getAttribute('onclick') || '') : '',
    inpReadonly: inp ? inp.readOnly : null,
    inpClass: inp ? inp.className : null,
    inpClick: inp ? (inp.getAttribute('onclick') || '') : '',
  };
});
let lk = await lockState();
chk('A16 v7.33 锁定态：废纸格带 locked 类且 readOnly = true（不再让人一头写进虚空）',
    lk.inpReadonly === true && /locked/.test(lk.inpClass || ''), JSON.stringify(lk));
chk('A17 v7.33 「用纸统计」标题右侧有那把锁（.st-lock，初始是 🔒 未解锁）',
    lk.hasBtn === true && lk.btnText === '🔒' && lk.btnOn === false && /toggleWasteLock\(\)/.test(lk.btnClick),
    JSON.stringify(lk));
chk('A18 v7.33 锁定态格子点一下就弹密码框（onclick = wasteAskUnlock，用户要的「在哪解锁」就是这里）',
    /wasteAskUnlock\(\)/.test(lk.inpClick), JSON.stringify(lk));

const nPostsLock = posts.length;
const stBeforeLock = await page.evaluate(() => JSON.stringify(window.STORE.config.waste_paper || {}));
/* 用 DOM click 而不是鼠标坐标：这一格常被上方吸顶的分区标题挡住，真指针点不到，
   但用户真正触发的是 onclick 那一句，等价。 */
await page.evaluate(() => document.querySelector('#paperStatsSection tr[data-wmid="ma"] input.inp-waste').click());
await page.waitForTimeout(300);
const lockModal = await page.evaluate(() => {
  const m = document.querySelector('#modalRoot .modal-backdrop');
  return {
    open: !!m,
    title: m ? (m.querySelector('h3') || {}).textContent || '' : '',
    body: m ? m.textContent : '',
    canCancel: m ? !!m.querySelector('[data-act="cancel"]') : false,
  };
});
chk('A19 v7.33 弹的是「解锁采购支出」（复用采购支出那个密码，不新开密码模块）',
    lockModal.open === true && lockModal.title.indexOf('解锁采购支出') >= 0, JSON.stringify(lockModal).slice(0, 300));
chk('A20 v7.33 弹窗里写明为什么共用这个密码（废纸张数直接决定 A4 纸摊销金额）',
    lockModal.body.indexOf('与「采购支出」共用同一个密码') >= 0, lockModal.body.slice(0, 260));
if (lockModal.canCancel) {
  await page.evaluate(() => document.querySelector('#modalRoot .modal-backdrop [data-act="cancel"]').click());
} else {
  await page.keyboard.press('Escape');
}
await page.waitForTimeout(600);
const stAfterLock = await page.evaluate(() => JSON.stringify(window.STORE.config.waste_paper || {}));
chk('A21 v7.33 点「取消」不发任何写请求、也不改 STORE（锁是真的锁，不是只长得像）',
    posts.length === nPostsLock && stAfterLock === stBeforeLock,
    JSON.stringify({ posts: posts.length, before: nPostsLock, same: stAfterLock === stBeforeLock }));

/* 解锁（真密码在桩后端里，这里直接放开标志位，等价于解锁成功后的状态） */
await page.evaluate(() => { window.unlocked.waste = true; window.renderDash(); });
await page.waitForTimeout(400);
lk = await lockState();
chk('A22 v7.33 解锁后：格子 readOnly = false、锁变 🔓（.st-lock.on）',
    lk.inpReadonly === false && lk.btnOn === true && lk.btnText === '🔓' && !/locked/.test(lk.inpClass || ''),
    JSON.stringify(lk));
chk('A23 v7.33 锁定期间没有 JS 报错', pageErrors.length === 0, JSON.stringify(pageErrors));

/* ══════════════════════════════════════════════════════════════
   B. 编辑废纸：落库 / 清空 / 填 0 / 非法输入
   ══════════════════════════════════════════════════════════════ */
console.log('\n════ B. 废纸格可编辑并落库 ════');
const nPosts0 = posts.length;
await setWaste('张三', '12');
await waitPostsAtLeast(nPosts0 + 1);
chk('B1 改张三废纸 = 12 ⇒ 真的 POST 落库到 waste_paper[2026-10].ma',
    posts.length > nPosts0 && wasteOf('2026-10', 'ma') === 12, JSON.stringify(wasteOf('2026-10', 'ma')));
snap = await dashSnap();
let z2 = rowOf(snap, '张三');
chk('B2 重绘后合计 = 「正常 3 + 废 12 张」、来源变「人工」',
    z2.total === '正常 3 + 废 12 张' && z2.src === '人工', JSON.stringify(z2));
chk('B3 李四的人工值不受影响（同一次保存里仍带 8）', wasteOf('2026-10', 'mb') === 8);

await setWaste('张三', '');
await waitPostsAtLeast(nPosts0 + 2);
chk('B4 清空张三 ⇒ 这一格从 config 里删掉（不再是 12）',
    wasteOf('2026-10', 'ma') === null, JSON.stringify(wasteOf('2026-10', 'ma')));
snap = await dashSnap();
z2 = rowOf(snap, '张三');
chk('B5 清空后回到预估：placeholder=5、合计「正常 3 + 废 5 张」、来源「预估」',
    z2.value === '' && z2.placeholder === '5' && z2.total === '正常 3 + 废 5 张' && z2.src === '预估',
    JSON.stringify(z2));

await setWaste('张三', '0');
await waitPostsAtLeast(nPosts0 + 3);
chk('B6 填 0 ⇒ 落库成 0（与留空不同）', wasteOf('2026-10', 'ma') === 0, JSON.stringify(wasteOf('2026-10', 'ma')));
snap = await dashSnap();
z2 = rowOf(snap, '张三');
chk('B7 填 0 后合计「正常 3 + 废 0 张」、来源「人工」',
    z2.value === '0' && z2.total === '正常 3 + 废 0 张' && z2.src === '人工', JSON.stringify(z2));

const nPosts1 = posts.length;
/* 非法输入走**函数直调**：要测的是 updWastePaper 的校验分支本身（弹错 + 标红 + 不落库），
   而不是「浏览器替我们把字母吃掉了」。v7.32 起这一格是 type="text" + inputmode="numeric"
   （type="number" 不支持 selection API，重画还原焦点会把光标放到数字最前面），
   所以这里直调函数，模拟「oninput 把 abc 递进来」那一刻。 */
await page.evaluate(() => window.updWastePaper('ma', 'abc'));
await page.waitForTimeout(600);
snap = await dashSnap();
chk('B8 非法输入（文字）⇒ 弹错、不落库',
    snap.toasts.some((t) => t.indexOf('废纸张数要填非负整数') >= 0) && posts.length === nPosts1,
    JSON.stringify(snap.toasts) + ' posts=' + (posts.length - nPosts1));
chk('B9 非法输入后那一格恢复成有效值 0（不留在 abc）',
    rowOf(snap, '张三').value === '0', JSON.stringify(rowOf(snap, '张三')));
await page.evaluate(() => window.updWastePaper('ma', '-5'));
await page.waitForTimeout(600);
snap = await dashSnap();
chk('B10 负数同样不落库，值仍是 0',
    posts.length === nPosts1 && rowOf(snap, '张三').value === '0', JSON.stringify(rowOf(snap, '张三')));
chk('B11 编辑过程中始终没有 JS 报错', pageErrors.length === 0, JSON.stringify(pageErrors));

await page.screenshot({ path: path.join(OUT_DIR, 'B_废纸落库后_' + STAMP + '.png'), fullPage: true });

/* ── v7.32：真键盘 + 「输入过程中被重画」这条现场路径 ────────────────────────
   现场报的是「填了被覆盖 / 根本没传回云端」。根因：整块用纸统计由 renderDash() 的
   innerHTML 重建，而废纸格从前只在 change（失焦）落库 —— 输入到一半来一次重画
   （用量取回、耗材补取、上一次编辑触发的重画），input 被换掉，浏览器不给被移除的
   元素补发 change ⇒ 刚敲的字当场消失、也没进 STORE。上面的 B1–B10 都用
   `inp.value = v; dispatchEvent(change)` 直调，**绕过了这条路径**，所以一直是绿的。
   下面用真键盘输入 + 主动 renderDash() 复现它。 */
console.log('\n════ B*. v7.32 输入中重画不丢值（真键盘） ════');
const WASTE_INP = '#paperStatsSection tr[data-wmid="ma"] input.inp-waste';
const stWaste = () => page.evaluate(() => (window.STORE.config.waste_paper['2026-10'] || {}).ma);

await page.focus(WASTE_INP);
await page.keyboard.press('Control+A');
await page.keyboard.type('37');
chk('B12 真键盘输入（还没失焦）就已即时落库：STORE.waste_paper[2026-10].ma = 37',
    (await stWaste()) === 37, await stWaste());

/* 模拟「异步回调抢重画」：正在输入的这一格必须原样活下来 */
await page.evaluate(() => window.renderDash());
await page.waitForTimeout(250);
const keep = await page.evaluate(() => {
  const a = document.activeElement;
  const row = document.querySelector('#paperStatsSection tr[data-wmid="ma"] input.inp-waste');
  return {
    rowVal: row ? row.value : null,
    activeMid: a && a.getAttribute ? a.getAttribute('data-mid') : null,
    activeVal: a && a.value,
    stored: (window.STORE.config.waste_paper['2026-10'] || {}).ma,
  };
});
chk('B13 输入中被 renderDash() 整块重画后，那一格的值还是 37（不再被吞）',
    keep.rowVal === '37', JSON.stringify(keep));
chk('B14 重画后焦点与光标仍在同一格（data-mid=ma，能接着敲）',
    keep.activeMid === 'ma' && keep.activeVal === '37', JSON.stringify(keep));

await page.keyboard.type('5');
chk('B15 重画后能接着敲：375 立即落库（光标位置也是对的）',
    (await stWaste()) === 375, await stWaste());

/* 失焦 → 收尾重算（作废用量缓存 + 整页重画）；值必须还是最后一次输入 */
await page.keyboard.press('Tab');
await page.waitForTimeout(1600);
chk('B16 失焦收尾重算后仍以最后一次输入为准：POST 里是 375',
    wasteOf('2026-10', 'ma') === 375, JSON.stringify(wasteOf('2026-10', 'ma')));
chk('B17 v7.32 全程没有 JS 报错', pageErrors.length === 0, JSON.stringify(pageErrors));

/* ══════════════════════════════════════════════════════════════
   C. 采购支出表：「所属打印机」列
   ══════════════════════════════════════════════════════════════ */
console.log('\n════ C. 采购支出「所属打印机」列 ════');
await goTab('entry');
await page.waitForFunction(() => document.querySelector('table.exp-table'), null, { timeout: 15000 });
await page.waitForTimeout(300);
const expSnap = await page.evaluate(() => {
  const tb = document.querySelector('table.exp-table');
  const ths = [...tb.querySelectorAll('thead th')].map((t) => t.textContent.trim());
  const rows = [...tb.querySelectorAll('tbody tr')].map((tr) => {
    const tds = [...tr.children];
    const sel = tr.querySelector('select[onchange*="updExpPrinter"]');
    return {
      item: (tds[1] ? (tds[1].querySelector('input') || {}).value : '') || (tds[1] ? tds[1].textContent.trim() : ''),
      kind: (tds[2] ? (tds[2].querySelector('select') || {}).value : ''),
      cellText: tds[4] ? tds[4].textContent.trim() : '',
      cellTitle: tds[4] ? ((tds[4].querySelector('.exp-qty-note') || {}).title || '') : '',
      hasSelect: !!sel,
      selValue: sel ? sel.value : null,
      opts: sel ? [...sel.options].map((o) => o.value + '=' + o.textContent.trim()) : [],
    };
  });
  return { ths, rows, hasQtyClass: tb.className.indexOf('has-qty') >= 0 };
});
chk('C1 有耗材行 ⇒ 表头多出「所属打印机」与「实测页数」，列数 9（日期/项目/类型/数量/所属打印机/实测页数/金额/代付人/✕）',
    expSnap.ths.indexOf('所属打印机') >= 0 && expSnap.ths.indexOf('实测页数') >= 0
    && expSnap.ths.length === 9, JSON.stringify(expSnap.ths));
chk('C2 表头顺序：数量之后紧跟所属打印机',
    expSnap.ths.indexOf('所属打印机') === expSnap.ths.indexOf('数量') + 1, JSON.stringify(expSnap.ths));
const tRow = expSnap.rows.find((r) => r.kind === 'toner') || {};
chk('C3 硒鼓行有下拉，且选中台账里的 M232',
    tRow.hasSelect && tRow.selValue === 'pm232', JSON.stringify(tRow));
chk('C4 下拉选项 = 未指定 + 台账两台机（1020 / M232）',
    tRow.opts && tRow.opts.length === 3 && tRow.opts[0].indexOf('未指定') >= 0
    && tRow.opts.some((o) => o.indexOf('HP LaserJet 1020') >= 0)
    && tRow.opts.some((o) => o.indexOf('HP LaserJet MFP M232-M237') >= 0), JSON.stringify(tRow.opts));
chk('C5 硒鼓格小字结论「按这台机等效页摊」，机器名口径在 title 里（整串会挤爆本格）',
    (tRow.cellText || '').indexOf('按这台机等效页摊') >= 0
    && (tRow.cellTitle || '').indexOf('只按「HP LaserJet MFP M232-M237」本月等效页摊') >= 0,
    tRow.cellText + ' | title=' + tRow.cellTitle);
const pRow = expSnap.rows.find((r) => r.kind === 'paper') || {};
chk('C6 A4纸行没有下拉，显示 — 并写明「按全队用纸量摊」',
    !pRow.hasSelect && (pRow.cellText || '').indexOf('按全队用纸量摊') >= 0, JSON.stringify(pRow));
chk('C7 普通采购行也没有下拉', !(expSnap.rows.find((r) => r.kind === 'other') || {}).hasSelect);
chk('C8 表格带 has-qty 类（数量/打印机格的小字绝对定位靠它留 padding）', expSnap.hasQtyClass);

/* C8a/C8b：2026-12-04 用户截图框住的那一格 ——
   · 「页」曾经没被 .exp-qty-line 包住，表格按 84px 输入框算列宽 ⇒ 单位被挤到第二行、
     变成孤零零一个大字，整行还比别的行高（measured: cellH 91.3 → 72）；
   · 填了实测页数后失焦重绘必须回显：monthFromRecords 的白名单漏了 actual_pages/rated_pages
     ⇒ 格子里永远是空、小字永远是「标称 X 页」，填了跟没填一样。 */
const actualCell = () => page.evaluate(() => {
  const tds = [...document.querySelectorAll('table.exp-table tbody td')];
  const td = tds.find((c) => {
    const i = c.querySelector('input[title]');
    return i && (i.title || '').indexOf('等效页数') >= 0;
  });
  if (!td) return null;
  const inp = td.querySelector('input');
  const unit = td.querySelector('.exp-unit');
  const note = td.querySelector('.exp-qty-note');
  const ir = inp.getBoundingClientRect(), ur = unit ? unit.getBoundingClientRect() : null;
  const cy = ir.top + ir.height / 2;
  return {
    inLine: !!td.querySelector('.exp-qty-line'),
    sameLine: !!ur && Math.abs((ur.top + ur.height / 2) - cy) <= 2,
    cellH: +td.getBoundingClientRect().height.toFixed(1),
    unitW: ur ? +ur.width.toFixed(1) : null,
    value: inp.value,
    note: note ? note.textContent.trim() : '',
    noteFits: note ? note.scrollWidth <= note.clientWidth + 1 : null,
  };
});
const ac0 = await actualCell();
chk('C8a 实测页数格：单位「页」与输入框同一行（.exp-qty-line 不换行 flex，垂直中心差 ≤ 2px）',
    !!ac0 && ac0.inLine && ac0.sameLine && ac0.unitW !== null && ac0.unitW < 20,
    JSON.stringify(ac0));
chk('C8b 实测页数格没有被小字撑高（与同行其它格等高，不再出现孤字顶高）',
    !!ac0 && ac0.cellH <= 76, JSON.stringify(ac0 && { cellH: ac0.cellH }));

await page.evaluate(() => { window.unlocked.expense = true; window.updExpActualPages('e2', 7053); });
await page.waitForTimeout(700);
const ac1 = await actualCell();
chk('C8c 填了实测页数 7053 ⇒ 重绘后输入框仍显示 7053（monthFromRecords 不再丢 actual_pages）',
    !!ac1 && ac1.value === '7053', JSON.stringify(ac1));
chk('C8d 填了实测页数后小字给出「标称 N / 差额」（夹具：标称 3,000、实测 7,053 ⇒ +4,053），且不溢出',
    !!ac1 && /^标称 [\d,]+ \/ (一致|[+−][\d,]+)$/.test(ac1.note) && /[+−]4,053$/.test(ac1.note)
    && ac1.noteFits !== false,
    JSON.stringify(ac1 && { note: ac1.note, fits: ac1.noteFits }));
/* 清回去，后面的归属/摊销断言仍按「没填实测」的口径算 */
await page.evaluate(() => { window.updExpActualPages('e2', 0); });
await page.waitForTimeout(700);

/* 改归属：解锁 expense 后换一台机 ⇒ 落库 printer_id（需求 A 的可编辑入口） */
const nPosts2 = posts.length;
const changed = await page.evaluate(() => {
  window.unlocked.expense = true;
  window.renderEntry();
  const tb = document.querySelector('table.exp-table');
  if (!tb) return false;
  const tr = [...tb.querySelectorAll('tbody tr')].find((r) => r.querySelector('select[onchange*="updExpPrinter"]'));
  if (!tr) return false;
  const sel = tr.querySelector('select[onchange*="updExpPrinter"]');
  sel.value = 'p1020';
  sel.dispatchEvent(new Event('change', { bubbles: true }));
  return true;
});
await waitPostsAtLeast(nPosts2 + 1);
const d2 = lastPost();
const expRow = d2 && d2.records && d2.records.expenses.find((x) => x.id === 'e2');
chk('C9 把硒鼓改指 1020 ⇒ 落库 printer_id=p1020',
    changed && posts.length > nPosts2 && expRow && expRow.printer_id === 'p1020',
    JSON.stringify(expRow && expRow.printer_id));
await goTab('dash');
await page.waitForTimeout(800);
snap = await dashSnap();
const tonerRow2 = snap.amRows.find((r) => r[0] && r[0].indexOf('硒鼓') >= 0) || [];
chk('C10 改指 1020 后摊销改用 1020 的 6 等效页（不是 M232 的 4 页）',
    (tonerRow2[1] || '').indexOf('按该机本月 6 等效页摊') >= 0
    && (await page.evaluate(() => document.body.innerText)).indexOf('硒鼓摊销（按 HP LaserJet 1020 本月 6 等效页 @5%）') >= 0,
    JSON.stringify(tonerRow2.slice(0, 2)));
/* 改回，避免影响后面的月度断言 */
await page.evaluate(() => {
  window.unlocked.expense = true;
  window.STORE.records.expenses.find((x) => x.id === 'e2').printer_id = 'pm232';
  window.save();
  window.renderDash();
});
await page.waitForTimeout(600);

/* ══════════════════════════════════════════════════════════════
   D. 切换月份：读对应月的人工值 / 预估
   ══════════════════════════════════════════════════════════════ */
console.log('\n════ D. 切换月份 ════');
await goMonth('2026-11');
snap = await dashSnap();
const novZhang = rowOf(snap, '张三'), novLi = rowOf(snap, '李四');
chk('D1 11 月张三：正常 4 张、废纸 0（11 月没有失败单）',
    novZhang.normal === '4 张' && novZhang.total === '正常 4 + 废 0 张', JSON.stringify(novZhang));
chk('D2 11 月李四：留空（人工值只有 10 月那份）⇒ placeholder = 11 月自己的预估 6',
    novLi.value === '' && novLi.placeholder === '6', JSON.stringify(novLi));
chk('D3 11 月李四来源「预估」（绝不能沿用 10 月的 8 张人工值）',
    novLi.src === '预估' && novLi.total === '正常 0 + 废 6 张', JSON.stringify(novLi));

await goMonth('2026-10');
snap = await dashSnap();
chk('D4 切回 10 月：李四的人工值 8 还在（按月存，不串月）',
    rowOf(snap, '李四').value === '8' && rowOf(snap, '李四').total === '正常 2 + 废 8 张',
    JSON.stringify(rowOf(snap, '李四')));

await page.screenshot({ path: path.join(OUT_DIR, 'D_切换月份_' + STAMP + '.png'), fullPage: true });

/* ══════════════════════════════════════════════════════════════
   F. 代收收入：日期列已删，改成与「服务贡献评分」一致的左右两列
   （2026-11-15 用户要求：「日期是没有价值的，直接删掉日期一列，
     然后改为服务贡献评分这里的这种两侧对齐的布局」）
   ══════════════════════════════════════════════════════════════ */
console.log('\n════ F. 代收收入两列布局 ════');
await goTab('entry');
await page.waitForTimeout(800);
const inc = await page.evaluate(() => {
  const secs = [...document.querySelectorAll('.section')];
  const sec = secs.find((s) => { const h = s.querySelector('h2'); return h && h.textContent.indexOf('代收收入') >= 0; });
  if (!sec) return { found: false };
  const ths = [...sec.querySelectorAll('thead th')].map((t) => t.textContent.trim());
  const rows = [...sec.querySelectorAll('tbody tr')].map((tr) => ({
    tags: [...tr.querySelectorAll('select,input')].map((e) => e.tagName.toLowerCase()),
    amountType: (tr.querySelector('input[type=number]') || {}).type || '',
    amount: (tr.querySelector('input[type=number]') || {}).value || '',
  }));
  return { found: true, ths, dateInputs: sec.querySelectorAll('input[type=date]').length, rows };
});
chk('F1 代收收入区块仍存在', !!inc.found);
chk('F2 日期列已删除：表头只有「成员 / 金额（元） / 删除」',
    inc.found && inc.ths.length === 3 && inc.ths[0] === '成员' && inc.ths[1] === '金额（元）'
    && inc.ths.indexOf('日期') < 0, JSON.stringify(inc.ths));
chk('F3 区块内一个日期输入框都没有（记录归属当前结算月）', inc.dateInputs === 0, String(inc.dateInputs));
chk('F4 每行只有「成员下拉 + 金额输入」两个控件（左右两列，和评分表同构）',
    inc.rows.length === 1 && inc.rows[0].tags.length === 2
    && inc.rows[0].tags[0] === 'select' && inc.rows[0].amountType === 'number',
    JSON.stringify(inc.rows));
chk('F5 金额读数仍是那条记录（377.6）', inc.rows.length === 1 && inc.rows[0].amount === '377.6',
    JSON.stringify(inc.rows[0] && inc.rows[0].amount));
await page.evaluate(() => {
  const secs = [...document.querySelectorAll('.section')];
  const sec = secs.find((s) => { const h = s.querySelector('h2'); return h && h.textContent.indexOf('代收收入') >= 0; });
  if (sec) sec.scrollIntoView();
});
await page.waitForTimeout(300);
await page.screenshot({ path: path.join(OUT_DIR, 'F_代收收入两列布局_' + STAMP + '.png'), fullPage: true });

/* ══════════════════════════════════════════════════════════════
   G. 日期选择器统一：结算区间 / 累计起算日都用自绘日历，不再有原生面板
   （2026-12-04 用户：「日期选择器统一一下，这还有这种默认日期选择器的遗漏」——
     原生 input[type=date] 的面板不跟主题、年月日顺序也跟口径栏那套不一样。）
   ══════════════════════════════════════════════════════════════ */
console.log('\n════ G. 日期选择器统一 ════');
const modalState = () => page.evaluate(() => {
  const card = document.querySelector('#modalRoot .modal-card');
  if (!card) return null;
  const fields = [...card.querySelectorAll('.date-field')].map((el) => ({
    forId: el.getAttribute('data-df-for'),
    txt: (el.querySelector('.df-txt') || {}).textContent || '',
    ph: !!(el.querySelector('.df-txt') || {}).classList?.contains('placeholder'),
  }));
  return {
    native: card.querySelectorAll('input[type=date]').length,
    hidden: [...card.querySelectorAll('input[type=hidden]')].map((i) => ({ id: i.id, value: i.value })),
    fields,
  };
});
const calState = () => page.evaluate(() => {
  const r = document.getElementById('trendCalRoot');
  if (!r || getComputedStyle(r).display === 'none') return { open: false };
  return {
    open: true,
    pop: r.className.indexOf('cal-pop') >= 0,
    inBody: r.parentElement === document.body,
    z: +getComputedStyle(r).zIndex,
    sel: [...r.querySelectorAll('.cal-day.sel')].map((d) => (d.getAttribute('data-date') || '').slice(0, 7)),
    btns: [...r.querySelectorAll('.cal-foot button')].map((b) => b.textContent.trim()),
  };
});

await page.evaluate(() => { window.openPeriodEditor(window.currentKey); });
await page.waitForSelector('#modalRoot .modal-card', { timeout: 8000 });
await page.waitForTimeout(250);
let ms = await modalState();
const ckMonth = await page.evaluate(() => window.currentKey);
chk('G1 结算区间弹窗里没有原生 input[type=date]（浏览器面板已移除）', !!ms && ms.native === 0, JSON.stringify(ms && ms.native));
chk('G2 起止两格都是 .date-field + 隐藏真值', !!ms && ms.fields.length === 2 && ms.hidden.length === 2,
    JSON.stringify(ms && ms.fields));

await page.click('#modalRoot .date-field[data-df-for="im-start"]');
await page.waitForTimeout(250);
let cs = await calState();
chk('G3 点日期格弹出的是主题自绘日历（.cal-pop 挂在 body、z-index 高于弹窗）',
    !!cs.open && cs.pop && cs.inBody && cs.z >= 220, JSON.stringify(cs));
chk('G4 单值日历带「清除 / 今天 / 关闭」，且高亮的正是当前开始月',
    cs.btns.length === 3 && cs.btns[0] === '清除' && cs.sel[0] === ckMonth,
    JSON.stringify({ btns: cs.btns, sel: cs.sel, want: ckMonth }));

await page.click('#trendCalRoot .cal-day[data-date="' + ckMonth + '-05"]');
await page.waitForTimeout(300);
ms = await modalState(); cs = await calState();
chk('G5 选中 5 号 ⇒ 隐藏真值写回 + 显示文本同步 + 浮层自动关闭',
    !!ms && ms.hidden[0].value === ckMonth + '-05' && ms.fields[0].txt === ckMonth + '-05' && cs.open === false,
    JSON.stringify(ms && { h: ms.hidden[0].value, t: ms.fields[0].txt, open: cs.open }));

await page.click('#modalRoot .date-field[data-df-for="im-start"]');
await page.waitForTimeout(220);
await page.click('#trendCalRoot .cal-clear');
await page.waitForTimeout(220);
ms = await modalState();
chk('G6「清除」把开始日清空回「选择日期」占位（不会写 0001-01-01）',
    !!ms && ms.hidden[0].value === '' && ms.fields[0].txt === '选择日期' && ms.fields[0].ph,
    JSON.stringify(ms && { h: ms.hidden[0].value, t: ms.fields[0].txt }));
await page.click('#modalRoot [data-act=cancel]');
await page.waitForTimeout(300);

await page.evaluate(() => { window.openPrinterAccumModal('p1020'); });
await page.waitForSelector('#modalRoot .modal-card', { timeout: 8000 });
await page.waitForTimeout(200);
const md2 = await modalState();
chk('G7 累计起算日也是同一套自绘字段（0 个原生日期框、显示「选择日期」占位）',
    !!md2 && md2.native === 0 && md2.fields.length === 1 && md2.fields[0].txt === '选择日期' && md2.fields[0].ph,
    JSON.stringify(md2 && md2.fields));
chk('G8 整页不再有任何原生日期输入框（全站只剩一套日期选择器）',
    (await page.evaluate(() => document.querySelectorAll('input[type=date]').length)) === 0,
    await page.evaluate(() => document.querySelectorAll('input[type=date]').length));
await page.click('#modalRoot [data-act=cancel]');
await page.waitForTimeout(250);

/* 采购支出「日期」列：同一套自绘日历（原生面板在深色下白底刺眼） */
await goTab('entry');
/* 解锁采购支出再点日期格：锁着时那一格只弹「请先解锁」提示，不会开日历 */
await page.evaluate(() => { window.unlocked.expense = true; window.renderEntry(); });
await page.waitForTimeout(500);
const dcell = await page.evaluate(() => {
  const tb = document.querySelector('table.exp-table');
  if (!tb) return { found: false };
  const cells = [...tb.querySelectorAll('tbody tr')].map((tr) => {
    const df = tr.querySelector('.date-field');
    const hi = tr.querySelector('input[type=hidden]');
    return df ? {
      cls: df.className,
      txt: (df.querySelector('.df-txt') || {}).textContent || '',
      hidden: hi ? hi.value : null,
      hasNative: !!tr.querySelector('input[type=date]'),
    } : { noField: true };
  });
  return { found: true, cells, native: document.querySelectorAll('input[type=date]').length };
});
chk('G9 采购支出的日期列全换成 .date-field.df-cell，整页 0 个原生日期框',
    !!dcell.found && dcell.cells.length > 0 && dcell.cells.every((c) => !c.noField
      && c.cls.indexOf('df-cell') >= 0 && !c.hasNative) && dcell.native === 0,
    JSON.stringify({ cells: dcell.cells, native: dcell.native }));

const firstDate = dcell.cells[0] && dcell.cells[0].hidden;
await page.click('table.exp-table tbody tr:first-child .date-field');
await page.waitForTimeout(250);
const cst = await page.evaluate(() => {
  const r = document.getElementById('trendCalRoot');
  if (!r || getComputedStyle(r).display === 'none') return { open: false };
  return { open: true, btns: [...r.querySelectorAll('.cal-foot button')].map((b) => b.textContent.trim()) };
});
chk('G10 点表格日期格弹出同一套日历，但页脚不给「清除」（日期决定归属月份，不能清空）',
    cst.open === true && cst.btns.indexOf('清除') < 0 && cst.btns.indexOf('今天') >= 0,
    JSON.stringify(cst));

const ckM = await page.evaluate(() => window.currentKey);
await page.click('#trendCalRoot .cal-day[data-date="' + ckM + '-20"]');
await page.waitForTimeout(800);
const after = await page.evaluate((eid) => {
  const r = window.STORE.records.expenses.find((x) => x.id === eid);
  return r ? { date: r.date } : null;
}, await page.evaluate(() => (document.querySelector('table.exp-table tbody tr input[type=hidden]') || {}).id.replace(/^exp-date-/, '')));
chk('G11 表格里选 20 号 ⇒ updExp 落库（change 事件补发）并把记录日期改成 ' + ckM + '-20',
    !!after && after.date === ckM + '-20' && after.date !== firstDate,
    JSON.stringify({ before: firstDate, after: after && after.date }));

chk('E1 全流程无 JS 报错', pageErrors.length === 0, JSON.stringify(pageErrors));
chk('E2 全流程无外网请求', externalReq.length === 0, JSON.stringify(externalReq.slice(0, 3)));

await browser.close();
server.close();

console.log('\n' + '='.repeat(60));
console.log('v7.10 钱相关需求（硒鼓归属 / 废纸）渲染验收: ' + (bad === 0 ? '全部通过 ✅' : bad + ' 条失败 ❌') + '  (' + total + ' 条断言)');
console.log('截图目录: ' + OUT_DIR);
console.log('='.repeat(60));
process.exit(bad === 0 ? 0 : 1);
