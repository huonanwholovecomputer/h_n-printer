/* 验收 · v7.51「纸库管理」真浏览器 UI 渲染与多选批量转移交互（Playwright）
 *
 * 覆盖：
 *   1. 进入「纸库管理」tab，一键初始化公用纸库 + 新建独立纸库 + 切换默认归属优先级（成员优先 ↔ 设备优先）；
 *   2. 「手动记账 → 采购支出」表头升级「所属打印机 / 纸库」，A4 纸行出现纸库下拉并可切换；
 *   3. 「纸库管理」页勾选多条订单（含 Shift 连选）→ 批量转移到目标纸库 → 校验订单数与张数变化 + 恢复默认；
 *   4. 「云端数据 → 订单明细」开启「📦 批量转纸库」模式 → 勾选转移 → 退出后恢复零额外列；
 *   5. 「收支清算」逐笔采购分摊表与长期耗材摊销表显示按纸库张数与纸库标签。
 *
 * 用法：node other/tests/verify_paper_pools_ui.mjs
 */
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const require_ = createRequire(import.meta.url);
let chromium;
try {
  ({ chromium } = require_('playwright'));
} catch {
  ({ chromium } = require_('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
}

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const REPO = path.resolve(__dirname, '..', '..');
const HTML = path.join(REPO, 'local_print_tool', 'finance', 'settlement.html');
const SRC = fs.readFileSync(HTML, 'utf8');

let okAll = true;
function chk(name, cond, detail = '') {
  if (cond) console.log(`  [PASS] ${name}`);
  else { okAll = false; console.log(`  [FAIL] ${name}${detail ? '  -- ' + detail : ''}`); }
}

const ORDERS_2027_01 = [
  { order_id: 501, order_number: 'HN20270105-0001', openid: 'local', owner_name: '成员A', source: 'local',
    status: 'sent', created_at: '2027-01-05 10:00:00', received_client: 'DEV-A', received_label: '成员A的设备',
    total_price: 30, files_count: 1, total_page_count: 100, total_sheet_count: 100,
    files: [{ file_name: '讲义A1.pdf', status: 'sent', copies: 1, page_count: 100, effective_pages: 100,
              total_pages: 100, sheets: 100, total_sheets: 100, duplex: 'off', total_price: 30 }] },
  { order_id: 502, order_number: 'HN20270106-0002', openid: 'local', owner_name: '成员A', source: 'local',
    status: 'sent', created_at: '2027-01-06 11:00:00', received_client: 'DEV-A', received_label: '成员A的设备',
    total_price: 60, files_count: 1, total_page_count: 200, total_sheet_count: 200,
    files: [{ file_name: '讲义A2.pdf', status: 'sent', copies: 1, page_count: 200, effective_pages: 200,
              total_pages: 200, sheets: 200, total_sheets: 200, duplex: 'off', total_price: 60 }] },
  { order_id: 503, order_number: 'HN20270107-0003', openid: 'local', owner_name: '成员B', source: 'local',
    status: 'sent', created_at: '2027-01-07 12:00:00', received_client: 'DEV-B', received_label: '成员B的设备',
    total_price: 90, files_count: 1, total_page_count: 300, total_sheet_count: 300,
    files: [{ file_name: '讲义B1.pdf', status: 'sent', copies: 1, page_count: 300, effective_pages: 300,
              total_pages: 300, sheets: 300, total_sheets: 300, duplex: 'off', total_price: 90 }] },
];

let savedConfig = {
  config: {
    members: [
      { id: 'mA', name: '成员A', color: '#4472C4' },
      { id: 'mB', name: '成员B', color: '#548235' },
      { id: 'mC', name: '成员C', color: '#ED7D31' },
    ],
    purchaseBasis: 'usage',
    paperPools: [],
    orderPaperPoolMap: {},
    paperPoolPriority: 'member',
    printers: [],
    passwords: { score: '', expense: '', income: '', transfer: '', settings: '', auth: '', orderstatus: '', orderprinter: '' },
  },
  records: {
    expenses: [
      { id: 'e_pub', date: '2027-01-01', item: '公用A4纸', kind: 'paper', units: 1000, amount: 100, payer: 'mC' },
      { id: 'e_b', date: '2027-01-01', item: '成员B自购A4纸', kind: 'paper', units: 1000, amount: 100, payer: 'mB' },
    ],
    income: [], scores: [], transfers: [], settled: {}
  },
  notes: {},
  meta: { version: 1 }
};
let rev = 1;

function startServer() {
  return new Promise((resolve) => {
    const srv = http.createServer((req, res) => {
      const u = new URL(req.url, 'http://127.0.0.1');
      if (u.pathname === '/' || u.pathname === '/settlement.html') {
        res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
        return res.end(SRC.replaceAll('__FINANCE_MODE__', 'cloud').replaceAll('__LAUNCH_TOKEN__', 'test-tok'));
      }
      if (u.pathname === '/chart.umd.min.js') {
        res.writeHead(200, { 'Content-Type': 'application/javascript' });
        return res.end('window.Chart = function(){ this.destroy=function(){}; };');
      }
      const json = (obj) => {
        res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' });
        res.end(JSON.stringify(obj));
      };
      if (u.pathname === '/api/health') return json({ ok: true, cloud: true });
      if (u.pathname === '/api/local/finance_auth/status') {
        return json({ ok: true, needs_setup: [], read_only: false, integrity: 'ok' });
      }
      if (u.pathname === '/api/local/finance_auth/verify') {
        return json({ ok: true, success: true, session_token: 'tok-test' });
      }
      if (u.pathname === '/api/local/data') {
        if (req.method === 'DELETE') return json({ success: true });
        return json({ success: true, data: null });
      }
      if (u.pathname === '/api/proxy/finance/config') {
        if (req.method === 'POST') {
          let body = '';
          req.on('data', (c) => body += c);
          req.on('end', () => {
            try { const d = JSON.parse(body); if (d && d.data) savedConfig = d.data; } catch {}
            rev++;
            json({ success: true, server_version: rev });
          });
          return;
        }
        return json({ success: true, data: savedConfig, server_version: rev });
      }
      if (u.pathname === '/api/proxy/printer/devices') {
        return json({ success: true, devices: [
          { client_id: 'DEV-A', device_name: 'DEV-A', owner_name: '成员A' },
          { client_id: 'DEV-B', device_name: 'DEV-B', owner_name: '成员B' },
        ] });
      }
      if (u.pathname === '/api/proxy/admin/statistics/months') {
        return json({ success: true, data: { months: ['2027-01'] } });
      }
      if (u.pathname === '/api/proxy/admin/statistics/revenue') {
        return json({ success: true, data: {
          orders: ORDERS_2027_01,
          revenue_summary: { total_revenue: 180, total_pages: 600, total_orders: 3 },
          by_user: []
        } });
      }
      if (u.pathname === '/api/local/external_prints') return json({ success: true, items: [] });
      return json({ success: true, data: {} });
    });
    srv.listen(0, '127.0.0.1', () => resolve({ srv, port: srv.address().port }));
  });
}

(async () => {
  const { srv, port } = await startServer();
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1400, height: 900 } });
    page.on('pageerror', (e) => console.error('[PAGEERROR]', e.message));
    await page.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => typeof window.renderPaperPools === 'function' && window.STORE && window.STORE.config && window.STORE.config.members.some(m => m.id === 'mB'));

    // Pre-unlock expense module (same session as password unlock)
    await page.evaluate(() => {
      window.FINANCE_SESSION = 'tok-test';
      window.unlocked.expense = true;
      window.unlocked.waste = true;
      window.currentKey = '2027-01';
      window._scopeTime = { mode: 'month', month: '2027-01' };
      window.switchTab('paper');
    });
    await page.waitForFunction(() => document.querySelector('#tab-paper h2'));

    // 1. Initialize default pool + add second independent pool for mB
    await page.click('#tab-paper button:has-text("一键初始化公用纸库")');
    await page.waitForFunction(() => window.getPaperPools().length === 1);
    await page.click('#tab-paper button:has-text("+ 新建纸库")');
    await page.waitForFunction(() => window.getPaperPools().length === 2);

    await page.evaluate(() => {
      const pools = window.getPaperPools();
      pools[0].name = '公用纸库';
      pools[0].default_members = ['mA', 'mC'];
      pools[0].default_clients = ['DEV-A'];
      pools[1].name = '成员B纸库';
      pools[1].default_members = ['mB'];
      pools[1].default_clients = ['DEV-B'];
      pools[1].effective_from = '2027-01-01';
      // Bind e_b expense to pools[1]
      const eb = window.STORE.records.expenses.find(e => e.id === 'e_b');
      if (eb) eb.paper_pool_id = pools[1].id;
      window.save();
      window.invalidateUsage();
      window.renderPaperPools();
    });
    await page.waitForFunction(() => document.querySelectorAll('#paperOrdersSection tbody tr').length === 3);

    // Toggle priority radio -> device -> member
    await page.click('#tab-paper input[name="ppPriority"][value="device"]');
    const priDev = await page.evaluate(() => window.getPaperPoolPriority());
    chk('① 可切换默认归属优先级为「按接单设备优先」', priDev === 'device', priDev);
    await page.click('#tab-paper input[name="ppPriority"][value="member"]');
    const priMem = await page.evaluate(() => window.getPaperPoolPriority());
    chk('① 可切换回「按订单归属成员优先」', priMem === 'member', priMem);

    // 2. Check Entry tab shows「所属打印机 / 纸库」and dropdown for A4 paper
    await page.evaluate(() => window.switchTab('entry'));
    await page.waitForFunction(() => document.querySelectorAll('#tab-entry table.exp-table thead th').length >= 7);
    const entrySnap = await page.evaluate(() => {
      const sels = [...document.querySelectorAll('#tab-entry select[onchange^="updExpPaperPool"]')];
      return {
        ths: [...document.querySelectorAll('#tab-entry table.exp-table thead th')].map(t => t.textContent.trim()),
        poolSels: sels.length,
        vals: sels.map(s => s.value),
        bId: window.getPaperPools()[1].id
      };
    });
    chk('② 手动记账采购表头升级为「所属打印机 / 纸库」，A4 纸行出现纸库下拉且正确回显已选纸库',
      entrySnap.ths.includes('所属打印机 / 纸库') && entrySnap.poolSels === 2
      && entrySnap.vals[0] === '' && entrySnap.vals[1] === entrySnap.bId,
      JSON.stringify(entrySnap));

    // 3. Multi-select in Paper Pool tab & batch transfer 2 orders (501 & 502 = 300 sheets) to 成员B纸库
    await page.evaluate(() => window.switchTab('paper'));
    await page.waitForFunction(() => document.querySelectorAll('#paperOrdersSection tbody tr').length === 3);
    const chks = page.locator('#paperOrdersSection tbody input.pp-chk');
    await chks.nth(0).click();
    await chks.nth(1).click({ modifiers: ['Shift'] });
    await page.waitForSelector('.pp-batch-bar');
    const barTxt = await page.locator('.pp-batch-bar').textContent();
    chk('③ 纸库管理页多选（含 Shift 连选）弹出批量转移条并统计 2 单 · 300 张纸',
      barTxt.includes('2') && barTxt.includes('300'), barTxt);

    const bPoolId = await page.evaluate(() => window.getPaperPools()[1].id);
    await page.selectOption('.pp-batch-bar select', bPoolId);
    await page.click('.pp-batch-bar button:has-text("批量转移到该纸库")');
    await page.waitForFunction(() => Object.keys(window.STORE.config.orderPaperPoolMap || {}).length === 2);
    const mapAfter = await page.evaluate(() => window.STORE.config.orderPaperPoolMap);
    chk('③ 批量转移落库：订单 501 与 502 写入 orderPaperPoolMap',
      mapAfter['501'] === bPoolId && mapAfter['502'] === bPoolId, JSON.stringify(mapAfter));

    // 4. Reset order 501 back via「云端数据 → 订单明细」批量转纸库模式
    await page.evaluate(() => window.switchTab('cloud'));
    await page.waitForSelector('#cloud-orders');
    const colsBefore = await page.locator('#cloud-orders table.order-table thead th').count();
    await page.click('#cloud-orders button:has-text("批量转纸库")');
    const colsBatch = await page.locator('#cloud-orders table.order-table thead th').count();
    chk('④ 云端订单明细支持开启「批量转纸库」模式（关闭时不占列，开启 +1 勾选列）',
      colsBatch === colsBefore + 1, `before=${colsBefore}, batch=${colsBatch}`);

    await page.locator('#cloud-orders tbody tr.order-row input.pp-chk').nth(0).click();
    await page.waitForSelector('#cloud-orders .pp-batch-bar');
    await page.click('#cloud-orders .pp-batch-bar button:has-text("恢复默认归属")');
    await page.waitForFunction(() => Object.keys(window.STORE.config.orderPaperPoolMap || {}).length === 1);
    const mapAfterReset = await page.evaluate(() => window.STORE.config.orderPaperPoolMap);
    chk('④ 订单明细批量「恢复默认归属」清除人工覆盖（仅留 1 单）',
      !mapAfterReset['501'] && mapAfterReset['502'] === bPoolId, JSON.stringify(mapAfterReset));

    await page.click('#cloud-orders button:has-text("退出转纸库")');
    const colsExit = await page.locator('#cloud-orders table.order-table thead th').count();
    chk('④ 退出批量模式恢复原列数', colsExit === colsBefore, `exit=${colsExit}`);

    // 5. Dashboard renders per-pool amortization & itemized share
    await page.evaluate(() => window.switchTab('dash'));
    await page.waitForFunction(() => {
      const el = document.querySelector('#consumableSection');
      return el && el.textContent.includes('按纸库摊销');
    });
    const dashTxt = await page.locator('#tab-dash').textContent();
    chk('⑤ 收支清算页显示按纸库摊销与「按纸库张·成员B纸库 / 公用纸库」逐笔分摊',
      dashTxt.includes('按纸库张·公用纸库') && dashTxt.includes('按纸库张·成员B纸库') && dashTxt.includes('各纸库本月耗纸'),
      dashTxt.slice(0, 300));

    // 6. Zero-lot paper pool warning in both Paper Pool card & Dashboard amortization section
    await page.evaluate(() => {
      window.STORE.records.expenses = window.STORE.records.expenses.filter(e => e.id !== 'e_b');
      window.save();
      window.renderDash();
    });
    await page.waitForFunction(() => {
      const el = document.querySelector('#consumableSection');
      return el && el.textContent.includes('没有对应库存');
    });
    const dashZeroTxt = await page.locator('#consumableSection').textContent();
    chk('⑥ 零批次纸库在「收支清算 → 长期耗材摊销」显式弹出未计摊销警告（500 张）',
      dashZeroTxt.includes('纸库「成员B纸库」本月有 500 张用纸没有对应库存'), dashZeroTxt.slice(0, 300));

    await page.evaluate(() => window.switchTab('paper'));
    await page.waitForFunction(() => {
      const el = document.querySelector('#tab-paper .pp-grid');
      return el && el.textContent.includes('未计摊销');
    });
    const cardZeroTxt = await page.locator('#tab-paper .pp-grid').textContent();
    chk('⑥ 零批次纸库在「纸库管理」概览卡显示「暂无 A4 纸采购批次」与「未计摊销 500 张」标签',
      cardZeroTxt.includes('暂无 A4 纸采购批次') && cardZeroTxt.includes('未计摊销 500 张'), cardZeroTxt);

    // 7. A4 paper bidirectional live gray prediction (qty <-> amount) + delete restores + click/Enter accept
    await page.evaluate(() => window.switchTab('entry'));
    await page.waitForSelector('#tab-entry table.exp-table');
    await page.click('#tab-entry button:has-text("+ 添加采购项")');
    const newId = await page.evaluate(() => {
      const list = window.STORE.records.expenses;
      return list[list.length - 1].id;
    });
    await page.evaluate((id) => {
      const sel = [...document.querySelectorAll('#tab-entry select')]
        .find(s => (s.getAttribute('onchange') || '').includes(`updExpType('${id}'`));
      sel.value = 'paper';
      sel.dispatchEvent(new Event('change', { bubbles: true }));
    }, newId);
    await page.waitForSelector(`#exp-units-${newId}`);

    const uLoc = page.locator(`#exp-units-${newId}`);
    const aLoc = page.locator(`#exp-amount-${newId}`);
    const initAmtVal = await aLoc.inputValue();
    chk('⑦ 新建 A4 纸行金额初始为空串（不塞 "0" 挡住灰色预测）', initAmtVal === '', JSON.stringify(initAmtVal));

    // Forward: fill quantity 500 -> amount shows gray 50.00 (ref unit = 100 / 1000 = 0.10)
    await uLoc.fill('500');
    const fwdSnap = await page.evaluate((id) => {
      const u = document.getElementById('exp-units-' + id);
      const a = document.getElementById('exp-amount-' + id);
      const an = document.getElementById('exp-amt-note-' + id);
      const ur = u.getBoundingClientRect(), ar = a.getBoundingClientRect();
      return { aVal: a.value, aPh: a.placeholder, aNote: an ? an.textContent.trim() : '',
               dy: Math.abs((ur.top + ur.height / 2) - (ar.top + ar.height / 2)) };
    }, newId);
    chk('⑦ 填数量 500 → 金额框实时显示灰色预测 50.00、下方提示可点填入且同行垂直对齐',
      fwdSnap.aVal === '' && fwdSnap.aPh === '50.00' && fwdSnap.aNote.includes('预测 ¥50.00') && fwdSnap.dy <= 2,
      JSON.stringify(fwdSnap));

    // Type custom amount -> prediction note hides; clear -> prediction reappears
    await aLoc.fill('60');
    const typedSnap = await page.evaluate((id) => ({
      aNote: (document.getElementById('exp-amt-note-' + id) || {}).textContent.trim(),
      qNote: (document.getElementById('exp-qty-note-' + id) || {}).textContent.trim()
    }), newId);
    await aLoc.fill('');
    const clearedSnap = await page.evaluate((id) => {
      const a = document.getElementById('exp-amount-' + id);
      const an = document.getElementById('exp-amt-note-' + id);
      return { aVal: a.value, aPh: a.placeholder, aNote: an ? an.textContent.trim() : '' };
    }, newId);
    chk('⑦ 输入金额时预测提示收起并实时算单价；清空后灰色预测 50.00 重新出现',
      typedSnap.aNote === '' && typedSnap.qNote.includes('¥0.1200/张')
      && clearedSnap.aVal === '' && clearedSnap.aPh === '50.00' && clearedSnap.aNote.includes('预测 ¥50.00'),
      JSON.stringify({ typedSnap, clearedSnap }));

    // Click「填入」to accept predicted amount
    await page.click(`#exp-amt-note-${newId} .exp-pred-link`);
    const acceptedAmt = await page.evaluate((id) => {
      const r = window.STORE.records.expenses.find(x => x.id === id);
      return { dom: document.getElementById('exp-amount-' + id).value, saved: r && r.amount };
    }, newId);
    chk('⑦ 点击「填入」将预测金额 50.00 写入输入框并落库',
      acceptedAmt.dom === '50.00' && acceptedAmt.saved === 50, JSON.stringify(acceptedAmt));

    // Reverse: clear quantity, enter amount 30 -> quantity shows gray 300; Enter accepts 300
    await uLoc.fill('');
    await aLoc.fill('30');
    const revSnap = await page.evaluate((id) => {
      const u = document.getElementById('exp-units-' + id);
      const qn = document.getElementById('exp-qty-note-' + id);
      return { uVal: u.value, uPh: u.placeholder, qNote: qn ? qn.textContent.trim() : '' };
    }, newId);
    chk('⑦ 反向：填金额 30 → 数量框实时显示灰色预测 300 及可点填入提示',
      revSnap.uVal === '' && revSnap.uPh === '300' && revSnap.qNote.includes('预测 300 张'),
      JSON.stringify(revSnap));

    await uLoc.focus();
    await page.keyboard.press('Enter');
    const acceptedQty = await page.evaluate((id) => {
      const r = window.STORE.records.expenses.find(x => x.id === id);
      return { dom: document.getElementById('exp-units-' + id).value, saved: r && r.units };
    }, newId);
    chk('⑦ 空数量框按回车一键采纳灰色预测 300 并落库',
      acceptedQty.dom === '300' && acceptedQty.saved === 300, JSON.stringify(acceptedQty));
  } finally {
    await browser.close();
    srv.close();
  }
  console.log('\n' + '='.repeat(64));
  console.log('纸库管理真浏览器 UI 验收: ' + (okAll ? '全部通过 ✅' : '存在失败 ❌'));
  process.exit(okAll ? 0 : 1);
})();
