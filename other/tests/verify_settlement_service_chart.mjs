/* 验收 · 云端「⚡ 附加服务构成」口径（2026-12-02 修 v7.36）
 *
 * 修前三个口径错：
 *   ① 派送收益 = 订单总额 × 百分比（总额里已含派送/加急/封面费 ⇒ 每单多算 附加费×pct）；
 *      后端实际按「有效子任务费小计 sub_sum × pct」收费。
 *   ② 加急/封面不判状态 ⇒ 已取消/失败的订单也贡献「收益」；封面不乘封面页数
 *      （后端 cover_fee = price × cover_page，接口下发 bool 时按 1 份算并标「估算」）。
 *   ③ 饼图「N 单」取 fagg（含取消单），悬停收益却只算有效单 ⇒ 同一张图两种口径。
 *
 * 判据（真浏览器 + 本地打桩）：
 *   · 1 张有效单 + 1 张同参数取消单 ⇒ 图例只计 1 单，收益 = 加急 2.00 / 派送 0.24 / 封面 1.00；
 *   · 取消单的 5.00 加急、20% 派送、3 页封面一律不得出现。
 * 变异自证（MUTATE=legacy）：还原旧算法后再跑必须转红。
 *   用法：node other/tests/verify_settlement_service_chart.mjs
 *         MUTATE=legacy node other/tests/verify_settlement_service_chart.mjs   # 期望 exit 1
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
let SRC = fs.readFileSync(path.join(FINANCE, 'settlement.html'), 'utf8');

const MUTATE = String(process.env.MUTATE || '').trim();
if (MUTATE === 'legacy') {
  const before = SRC;
  SRC = SRC.replace(
    "svcRev['派送'] += Math.round(_serviceBaseCents(o) * ((o.delivery_percentage || 0) / 100));",
    "svcRev['派送'] += Math.round(_orderMoney(o, true).record * ((o.delivery_percentage || 0) / 100));");
  SRC = SRC.replace("if (_EXCLUDE_STATUS[o.status]) return;   // v7.36：取消/放弃/打回/失败的整单不谈收益\n", "");
  SRC = SRC.replace(
    "svcRev['封面'] += parseCents(o.cover_page_price || 0) * Math.max(1, parseInt(o.cover_page_count, 10) || 1);",
    "svcRev['封面'] += parseCents(o.cover_page_price || 0);");
  if (SRC === before) {
    console.error('✗ 变异锚点没命中（源码已变，请同步本测试的 MUTATE 规则）');
    process.exit(2);
  }
}

const ff = (n, pr) => ({ file_name: n, status: 'sent', total_price: pr, page_count: 4, duplex: 'on',
  copies: 1, effective_pages: 4, total_pages: 4, total_sheets: 2 });
const base = { source: 'wechat', openid: 'o1', files_count: 2, total_page_count: 8, total_sheet_count: 4 };
const FEE = { urgency: '高', urgency_price: 2, delivery_enabled: true, delivery_percentage: 10,
  cover_page: true, cover_page_price: 0.5, cover_page_count: 2 };
const ORDERS = [
  { ...base, ...FEE, order_id: 21, order_number: 'HN21', status: 'sent', created_at: '2026-11-03 10:00:00',
    total_price: 4.90, files: [ff('a.pdf', 1.2), ff('b.pdf', 1.2)] },
  { ...base, ...FEE, order_id: 22, order_number: 'HN22', status: 'canceled', created_at: '2026-11-04 10:00:00',
    total_price: 9.99, urgency_price: 5, delivery_percentage: 20, cover_page_price: 1, cover_page_count: 3,
    files: [ff('c.pdf', 1.2), ff('d.pdf', 1.2)] },
];

const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://x');
  const p = decodeURIComponent(u.pathname);
  const json = (o) => { res.writeHead(200, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(o)); };
  if (p.startsWith('/api/')) {
    if (p === '/api/proxy/finance/config') return json({ success: true, data: { config: { members: [{ id: 'ma', name: '张三' }], printers: [] }, records: {} } });
    if (p === '/api/proxy/admin/statistics/months') return json({ success: true, data: { months: [{ month: '2026-11' }] } });
    if (p === '/api/proxy/admin/statistics/revenue') return json({ success: true, data: { orders: ORDERS } });
    if (p === '/api/local/external_prints') return json({ success: true, orders: [] });
    if (p === '/api/local/finance_auth/unlock') return json({ success: true, modules: ['expense'], session: 's' });
    if (p === '/api/local/orders') return json({ success: true, orders: [] });
    return json({ success: true, data: null, modules: {}, needs_setup: [], session: { active: false } });
  }
  if (p === '/settlement.html' || p === '/') {
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    return res.end(SRC);
  }
  const fp = path.join(FINANCE, p.slice(1));
  if (fs.existsSync(fp) && fs.statSync(fp).isFile()) {
    const ext = path.extname(fp);
    res.writeHead(200, { 'Content-Type': ext === '.js' ? 'application/javascript' : ext === '.css' ? 'text/css' : 'application/octet-stream' });
    return res.end(fs.readFileSync(fp));
  }
  res.writeHead(404); res.end('nf');
});

const fails = [];
const ok = (c, m) => { if (!c) fails.push(m); else console.log('  ✓ ' + m); };

const port = await new Promise(r => server.listen(0, '127.0.0.1', () => r(server.address().port)));
const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
const errs = [];
page.on('pageerror', e => errs.push(e.message));
await page.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'domcontentloaded' });
await page.waitForFunction(() => typeof window.financeUnlock === 'function');
await page.evaluate(() => window.financeUnlock('expense', '123456'));
await page.waitForTimeout(400);
await page.evaluate(() => { window.switchTab('cloud'); window.onScopeTimeChange('m:2026-11'); onCloudChartView('ops'); });
await page.waitForTimeout(2500);

const out = await page.evaluate(() => {
  const ch = window._cloudCharts['cloud-chart-svc'];
  if (!ch) return { labels: [], tips: [] };
  const labels = ch.data.labels.slice();
  const tips = labels.map((_, i) => ch.options.plugins.tooltip.callbacks.label({ dataIndex: i }));
  return { labels, tips };
});

ok(out.labels.length === 3, '① 取消单不参与：只剩 加急/派送/封面 三项（实际 ' + out.labels.join(' | ') + '）');
ok(out.tips.includes('加急 1单 · 收益贡献 ¥2.00'), '② 加急只算有效单 ¥2.00');
ok(out.tips.includes('派送 1单 · 收益贡献 ¥0.24'), '③ 派送按文件费小计 2.40×10% = ¥0.24（不是总额 4.90×10%）');
ok(out.tips.includes('封面 1单 · 收益贡献 ¥1.00'), '④ 封面 0.50×2 页 = ¥1.00（不是 0.50×1）');
const joined = out.tips.join(' | ');
ok(joined.indexOf('¥5.00') < 0 && joined.indexOf('¥0.98') < 0 && joined.indexOf('¥3.00') < 0,
  '⑤ 取消单的加急 5.00 / 派送 0.98 / 封面 3.00 一个都不许出现（' + joined + '）');
ok(errs.length === 0, '⑥ 零 JS 异常（' + errs.join(' | ') + '）');

await browser.close();
server.close();
if (fails.length) {
  console.error('\n✗ 失败 ' + fails.length + ' 项：');
  fails.forEach(f => console.error('  - ' + f));
  process.exit(1);
}
console.log('\n✓ 附加服务构成口径验收通过');
