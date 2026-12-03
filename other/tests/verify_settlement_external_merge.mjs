/* 验收 · 云端口径「外部监视单合并 + 切月往返」竞态（2026-12-02 修 v7.36）
 *
 * 现场问题（用户 m00313 要求全面检查收支清算页时发现，已用真浏览器复现）：
 *   ① 外部监视单（/api/local/external_prints）与云端收益（revenue）并行取，谁先到看网络；
 *      外部单先到、云端后到时，旧代码把外部单挂在 _externalPending，但下一次
 *      _startExternalMerge 一进来就把它清空 ⇒ 外部单丢失（金额 ¥7.80 变 ¥4.80 之类）。
 *   ② 缓存命中分支直接 return，既不清 _cloudLoading，也不补一次外部合并 ⇒
 *      「11 月（慢）→ 立刻点回 10 月（缓存）」后页面永久停在「正在从云端获取数据…」。
 *   ③ 新口径请求在飞时 _cloudData 仍指向旧口径对象，外部单先到时会被并进旧口径缓存
 *      （跨月污染），切回去能看到别的月的单。
 *
 * 判据（全部用真浏览器 + 本地打桩，绝不发外网）：
 *   A 首载（外部 10ms 先到、云端 50ms 后到）：外部单必须在，且只出现一次；
 *   B 切到慢月（1200ms）后 150ms 内切回缓存月：loading 必须已收、页面上不许留 spinner、
 *     数据显示缓存月的数据、外部单只有一条；
 *   C 慢月最终返回：必须正常出数（loading 收、hero 有数据），且不许混入缓存月的数据；
 *   D 强制刷新（外部先到、云端后到）：外部单仍然只出现一次（合并幂等，不重复计）。
 *
 * 变异自证（MUTATE=legacy）：把修复点还原成旧行为后再跑，B/C 必须转红。
 *   用法：node other/tests/verify_settlement_external_merge.mjs
 *         MUTATE=legacy node other/tests/verify_settlement_external_merge.mjs   # 期望 exit 1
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
const FINANCE = path.join(HERE, '..', '..', 'local_print_tool', 'finance');
const HTML_PATH = path.join(FINANCE, 'settlement.html');

let SRC = fs.readFileSync(HTML_PATH, 'utf8');
/* 变异自证：还原两处修复（缓存命中不清 loading / 新口径不置空 _cloudData），
   只改服务出去的那份，不动源码。 */
const MUTATE = String(process.env.MUTATE || '').trim();
if (MUTATE === 'legacy') {
  const before = SRC;
  SRC = SRC.replace(/ *_cloudLoading = false;\s*\/\/ v7\.36：命中缓存必须收掉 loading[^\n]*\n/, '\n');
  SRC = SRC.replace(/ *_cloudData = null;\s*\/\/ v7\.36：新口径在飞时不许保留旧口径数据[^\n]*\n/, '\n');
  SRC = SRC.replace(/ *_cloudData = null;\s*\/\/ v7\.36：本地\/云端共用一个 _cloudData[^\n]*\n/, '\n');
  if (SRC === before) {
    console.error('✗ 变异锚点没命中（源码已变，请同步本测试的 MUTATE 规则）');
    process.exit(2);
  }
}

/* ── 打桩数据：10 月快（50ms）/ 11 月慢（1200ms）；外部单 10ms → 永远先于云端到 ── */
const MEMBERS = [{ id: 'ma', name: '张三', color: '#e05' }];
const ORDERS = {
  '2026-10': [{
    order_id: 11, order_number: 'HN20261001-001', source: 'wechat', openid: 'o1',
    status: 'sent', created_at: '2026-10-03 10:00:00', total_price: 1.20, files_count: 1,
    total_page_count: 4, total_sheet_count: 2,
    files: [{ file_name: 'o.pdf', status: 'sent', total_price: 1.20, page_count: 4, duplex: 'on',
      copies: 1, effective_pages: 4, total_pages: 4, total_sheets: 2 }],
  }],
  '2026-11': [{
    order_id: 21, order_number: 'HN20261101-001', source: 'wechat', openid: 'o1',
    status: 'sent', created_at: '2026-11-03 10:00:00', total_price: 3.00, files_count: 1,
    total_page_count: 8, total_sheet_count: 4,
    files: [{ file_name: 'n.pdf', status: 'sent', total_price: 3.00, page_count: 8, duplex: 'on',
      copies: 1, effective_pages: 8, total_pages: 8, total_sheets: 4 }],
  }],
};
const EXT = [{
  order_id: 'ext:12:2026-10-10 09:00:00', created_at: '2026-10-10 09:00:00', status: 'sent',
  owner_name: '李四', total_price: 2.00,
  files: [{ file_name: 'x.pdf', page_count: 2, effective_pages: 2, total_pages: 2,
    total_sheets: 1, duplex: 'off', status: 'sent', copies: 1 }],
}];
const EXT_ID = 'ext:12:2026-10-10 09:00:00';

const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://x');
  const p = decodeURIComponent(u.pathname);
  if (p.startsWith('/api/')) {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    const send = (o, delay) => { setTimeout(() => res.end(JSON.stringify(o)), delay || 0); };
    if (p === '/api/proxy/finance/config') {
      return send({ success: true, data: { config: { members: MEMBERS, printers: [], purchaseBasis: 'usage' }, records: { expenses: [], income: [], scores: [], transfers: [] } } });
    }
    if (p === '/api/proxy/admin/statistics/months') {
      return send({ success: true, data: { months: [{ month: '2026-11' }, { month: '2026-10' }] } });
    }
    if (p === '/api/proxy/admin/statistics/revenue') {
      const st = u.searchParams.get('start_date') || '';
      if (st.startsWith('2026-11')) return send({ success: true, data: { orders: ORDERS['2026-11'] } }, 1200);
      return send({ success: true, data: { orders: ORDERS['2026-10'] } }, 50);
    }
    if (p === '/api/local/external_prints') return send({ success: true, orders: EXT }, 10);
    if (p === '/api/local/finance_auth/unlock') return send({ success: true, modules: ['expense'], session: 's' }, 0);
    if (p === '/api/local/orders') return send({ success: true, orders: [] }, 0);
    return send({ success: true, data: null, modules: {}, needs_setup: [], session: { active: false }, integrity: 'ok' });
  }
  const f = p === '/' ? 'settlement.html' : p.slice(1);
  if (f === 'settlement.html') {
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    return res.end(SRC);
  }
  const fp = path.join(FINANCE, f);
  if (!fs.existsSync(fp)) { res.writeHead(404); return res.end('nf'); }
  res.writeHead(200, { 'Content-Type': 'application/javascript; charset=utf-8' });
  res.end(fs.readFileSync(fp));
});

const fails = [];
function ok(cond, msg) { if (!cond) fails.push(msg); else console.log('  ✓ ' + msg); }

const port = await new Promise(r => server.listen(0, '127.0.0.1', () => r(server.address().port)));
const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
const pageErrors = [];
page.on('pageerror', e => pageErrors.push(e.message));
await page.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'domcontentloaded' });
await page.waitForFunction(() => typeof window.financeUnlock === 'function');
await page.evaluate(() => window.financeUnlock('expense', '123456'));
await page.waitForTimeout(300);
await page.evaluate(() => window.switchTab('cloud'));

async function snap() {
  return page.evaluate(() => ({
    ids: ((window._cloudData && window._cloudData.orders) || []).map(o => String(o.order_id) + '|' + o.source),
    loading: !!window._cloudLoading,
    key: window._scopeDataKey,
    spinner: !!document.querySelector('#tab-cloud .loading-spin'),
    hero: [...document.querySelectorAll('#tab-cloud .hero-card .num')].map(n => n.getAttribute('data-count') || n.textContent.trim()),
    tabText: (document.querySelector('#tab-cloud').innerText || '').slice(0, 400),
  }));
}
const count = (arr, v) => arr.filter(x => x === v).length;

/* ── A 首载：外部单 10ms 先到、云端 50ms 后到 ── */
await page.evaluate(() => window.onScopeTimeChange('m:2026-10'));
await page.waitForTimeout(1000);
let s = await snap();
ok(s.ids.length === 2, 'A1 首载应同时有云端单与外部单（实际 ' + s.ids.join(', ') + '）');
ok(count(s.ids, EXT_ID + '|external') === 1, 'A2 外部单出现且只出现一次');
ok(s.loading === false && s.spinner === false, 'A3 首载结束后 loading 必须收掉');

/* ── B 慢月 → 150ms 内切回缓存月 ── */
await page.evaluate(() => window.onScopeTimeChange('m:2026-11'));
await page.waitForTimeout(150);
await page.evaluate(() => window.onScopeTimeChange('m:2026-10'));
await page.waitForTimeout(3000);
s = await snap();
ok(s.loading === false, 'B1 切回缓存月后 loading 必须已收（否则永久转圈）');
ok(s.spinner === false, 'B2 页面不许残留 spinner');
ok(s.key === '2026-10-01_2026-10-31', 'B3 当前口径必须回到 10 月');
ok(s.ids.indexOf('11|wechat') >= 0, 'B4 缓存月自己的单必须在');
ok(count(s.ids, EXT_ID + '|external') === 1, 'B5 外部单必须仍在且只有一条（不许被清空/重复）');

/* ── C 慢月最终返回：正常出数，且不混入缓存月数据 ── */
await page.evaluate(() => window.onScopeTimeChange('m:2026-11'));
await page.waitForTimeout(2400);
s = await snap();
ok(s.loading === false, 'C1 慢月返回后 loading 必须收掉');
ok(s.hero.length >= 3 && s.hero[0] === '500', 'C2 11 月 hero 必须出数（3.00 + 外部 2.00 = ¥5.00，实得 data-count=' + s.hero[0] + '）');
ok(s.ids.indexOf('11|wechat') < 0, 'C3 11 月不许混入 10 月的单（跨口径污染）');
ok(s.key === '2026-11-01_2026-11-30', 'C4 当前口径必须是 11 月');

/* ── D 强制刷新：外部单先到、云端后到，合并必须幂等 ── */
await page.evaluate(() => window.fetchScopeData(true));
await page.waitForTimeout(2200);
s = await snap();
ok(count(s.ids, EXT_ID + '|external') === 1, 'D1 强制刷新后外部单仍只有一条（合并幂等，不重复计）');
ok(s.loading === false, 'D2 强制刷新后 loading 收掉');

ok(pageErrors.length === 0, 'E1 全程零 JS 异常（' + pageErrors.join(' | ') + '）');

await browser.close();
server.close();

if (fails.length) {
  console.error('\n✗ 失败 ' + fails.length + ' 项：');
  fails.forEach(f => console.error('  - ' + f));
  process.exit(1);
}
console.log('\n✓ 全部通过（外部单合并 / 切月往返 / 强制刷新）');
