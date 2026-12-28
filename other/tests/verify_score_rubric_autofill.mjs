/* 验收 · v7.52「服务贡献评分准则弹窗 + 打印业务/采购自动算分」（Playwright 真浏览器）
 *
 * 覆盖：
 *   1. 点击「📖 评分准则」弹出规则速查弹窗（含总则 / 打印业务公式 / 采购分档 / 研发裁量）且可正常关闭；
 *   2. 代收金额未填时选择「打印业务」→ 显示「数据缺失」且不自动写分；无采购记录时选择「采购」→ 显示「数据缺失」；
 *   3. 录入代收金额（302.90 / 1119.20 / 35.50，与 2026-12 实测同比例）→ 切「打印业务」自动填入 3.12 / 11.52 / 0.37；
 *   4. 录入采购支出（成员A 关键耗材硒鼓 → 0.50；成员B 多笔普通耗材 → 0.50；成员C 单笔普通耗材 → 0.10）→ 切「采购」自动填入对应分档；
 *   5. 后续修改代收金额后提示出现「↻ 填入」与顶部「⚡ 一键更新自动分」，点击一键同步后分值与总分徽标即时更新。
 *
 * 用法：node other/tests/verify_score_rubric_autofill.mjs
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

let savedConfig = {
  config: {
    scoreCap: 15, investRate: 0.05, purchaseBasis: 'usage',
    members: [
      { id: 'mA', name: '成员A', color: '#4472C4' },
      { id: 'mB', name: '成员B', color: '#548235' },
      { id: 'mC', name: '成员C', color: '#ED7D31' },
    ],
    printers: [], paperPools: [], orderPrinterMap: {}, orderPaperPoolMap: {},
    passwords: { score: '', expense: '', income: '', transfer: '', settings: '', auth: '', orderstatus: '', orderprinter: '' },
  },
  records: {
    expenses: [],
    income: [],
    scores: [
      { id: 'sa1', date: '2026-12-15', memberId: 'mA', item: '新服务项', score: 0 },
      { id: 'sa2', date: '2026-12-15', memberId: 'mA', item: '新服务项', score: 0 },
      { id: 'sb1', date: '2026-12-15', memberId: 'mB', item: '新服务项', score: 0 },
      { id: 'sb2', date: '2026-12-15', memberId: 'mB', item: '新服务项', score: 0 },
      { id: 'sc1', date: '2026-12-15', memberId: 'mC', item: '新服务项', score: 0 },
      { id: 'sc2', date: '2026-12-15', memberId: 'mC', item: '新服务项', score: 0 },
    ],
    transfers: [], settled: {}
  },
  notes: {}, meta: { version: 1 }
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
      const json = (obj) => { res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(obj)); };
      if (u.pathname === '/api/health') return json({ ok: true, cloud: true });
      if (u.pathname === '/api/local/finance_auth/status') return json({ ok: true, needs_setup: [], read_only: false, integrity: 'ok' });
      if (u.pathname === '/api/local/data') return json({ success: true, data: null });
      if (u.pathname === '/api/proxy/finance/config') {
        if (req.method === 'POST') {
          let body = ''; req.on('data', c => body += c);
          req.on('end', () => { try { const d = JSON.parse(body); if (d && d.data) savedConfig = d.data; } catch {} rev++; json({ success: true, server_version: rev }); });
          return;
        }
        return json({ success: true, data: savedConfig, server_version: rev });
      }
      return json({ success: true, data: { months: ['2026-12'], orders: [] } });
    });
    srv.listen(0, '127.0.0.1', () => resolve({ srv, port: srv.address().port }));
  });
}

(async () => {
  const { srv, port } = await startServer();
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1400, height: 900 } });
    page.on('pageerror', (e) => { okAll = false; console.error('[PAGEERROR]', e.message); });
    await page.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => window.STORE && window.STORE.config && window.STORE.config.members.some(m => m.id === 'mC'));

    await page.evaluate(() => {
      window.FINANCE_SESSION = 'tok-test';
      window.unlocked.score = true;
      window.unlocked.income = true;
      window.unlocked.expense = true;
      window.currentKey = '2026-12';
      window.switchTab('entry');
    });
    await page.waitForSelector('button:has-text("评分准则")');

    // 1. Rubric modal opens and contains key sections, then closes cleanly
    await page.click('button:has-text("评分准则")');
    await page.waitForSelector('#scoreRubricModal');
    const modalTxt = await page.locator('#scoreRubricModal').textContent();
    chk('① 点击「📖 评分准则」弹出规则速查弹窗，含总则 / 打印业务公式 / 采购 0.5 分 / 研发裁量',
      modalTxt.includes('总则') && modalTxt.includes('× 15') && modalTxt.includes('0.50 分') && modalTxt.includes('应用开发与维护'),
      modalTxt.slice(0, 160));
    await page.click('#scoreRubricModal button:has-text("知道了")');
    const closed = await page.locator('#scoreRubricModal').count();
    chk('① 点击「知道了」关闭评分准则弹窗', closed === 0);

    // 2. Missing income / missing expense -> shows「数据缺失」and does NOT auto-fill a fake score
    await page.evaluate(() => {
      window.updScoreType('sa1', 'print');
      window.updScoreType('sa2', 'purchase');
    });
    const missSnap = await page.evaluate(() => ({
      h1: document.getElementById('scoreAutoHint-sa1')?.textContent || '',
      h2: document.getElementById('scoreAutoHint-sa2')?.textContent || '',
      s1: window.STORE.records.scores.find(s => s.id === 'sa1')?.score,
      s2: window.STORE.records.scores.find(s => s.id === 'sa2')?.score,
    }));
    chk('② 未填代收金额时选「打印业务」显示「数据缺失」且分值保持 0',
      missSnap.h1.includes('数据缺失') && missSnap.s1 === 0, JSON.stringify(missSnap));
    chk('② 无采购记录时选「采购」显示「数据缺失」且分值保持 0',
      missSnap.h2.includes('数据缺失') && missSnap.s2 === 0, JSON.stringify(missSnap));

    // 3. Fill real-world ratio income (302.90 / 1119.20 / 35.50) -> Print score auto-fills 3.12 / 11.52 / 0.37
    await page.evaluate(() => {
      window.STORE.records.income = [
        { id: 'iA', date: '2026-12-15', memberId: 'mA', amount: 302.90 },
        { id: 'iB', date: '2026-12-15', memberId: 'mB', amount: 1119.20 },
        { id: 'iC', date: '2026-12-15', memberId: 'mC', amount: 35.50 },
      ];
      window.updScoreType('sa1', 'print');
      window.updScoreType('sb1', 'print');
      window.updScoreType('sc1', 'print');
    });
    const printScores = await page.evaluate(() => ({
      mA: window.STORE.records.scores.find(s => s.id === 'sa1')?.score,
      mB: window.STORE.records.scores.find(s => s.id === 'sb1')?.score,
      mC: window.STORE.records.scores.find(s => s.id === 'sc1')?.score,
    }));
    chk('③ 填入代收金额后选「打印业务」精确自动填入 3.12 / 11.52 / 0.37',
      printScores.mA === 3.12 && printScores.mB === 11.52 && printScores.mC === 0.37,
      JSON.stringify(printScores));

    // 4. Fill expenses: mA key consumable (toner) -> 0.5; mB multi ordinary -> 0.5; mC single ordinary -> 0.1
    await page.evaluate(() => {
      window.STORE.records.expenses = [
        { id: 'eA', date: '2026-12-02', item: '硒鼓采购', kind: 'toner', units: 4000, amount: 119, payer: 'mA' },
        { id: 'eB1', date: '2026-12-10', item: '风琴包', kind: 'other', units: 0, amount: 15.23, payer: 'mB' },
        { id: 'eB2', date: '2026-12-11', item: '订书机', kind: 'other', units: 0, amount: 19.80, payer: 'mB' },
        { id: 'eC1', date: '2026-12-12', item: '订书针', kind: 'other', units: 0, amount: 6.65, payer: 'mC' },
      ];
      window.updScoreType('sa2', 'purchase');
      window.updScoreType('sb2', 'purchase');
      window.updScoreType('sc2', 'purchase');
    });
    const purScores = await page.evaluate(() => ({
      mA: window.STORE.records.scores.find(s => s.id === 'sa2')?.score,
      mB: window.STORE.records.scores.find(s => s.id === 'sb2')?.score,
      mC: window.STORE.records.scores.find(s => s.id === 'sc2')?.score,
      totA: document.getElementById('scoreTotal-mA')?.textContent,
      totB: document.getElementById('scoreTotal-mB')?.textContent,
      totC: document.getElementById('scoreTotal-mC')?.textContent,
    }));
    chk('④ 填入采购后选「采购」精确自动填入：关键耗材 0.5 / 多笔普通 0.5 / 单笔普通 0.1 且总分同步',
      purScores.mA === 0.5 && purScores.mB === 0.5 && purScores.mC === 0.1
      && purScores.totA === '总分 3.62' && purScores.totB === '总分 12.02' && purScores.totC === '总分 0.47',
      JSON.stringify(purScores));

    // 5. Alignment geometry check: hint sub-row does NOT misalign inputs in the main row!
    const align = await page.evaluate(() => {
      const tr = document.querySelector('#tab-entry .entry-score-card tr.has-score-hint');
      if (!tr) return null;
      const txt = tr.querySelector('input[type="text"]').getBoundingClientRect();
      const num = tr.querySelector('input[type="number"]').getBoundingClientRect();
      const del = tr.querySelector('button.danger').getBoundingClientRect();
      const wrap = tr.closest('.table-wrap');
      const cy = (r) => r.top + r.height / 2;
      return {
        dTextNum: Math.abs(cy(txt) - cy(num)),
        dDelNum: Math.abs(cy(del) - cy(num)),
        numW: num.width,
        overflowX: wrap ? (wrap.scrollWidth - wrap.clientWidth) : 0,
      };
    });
    chk('④b 说明子行不导致主行错位且不裁切右侧删除按钮（中心线差 ≤ 2px，得分框 ≥ 72px，无横向溢出）',
      align && align.dTextNum <= 2 && align.dDelNum <= 2 && align.numW >= 72 && align.overflowX <= 1,
      JSON.stringify(align));

    if (process.env.SCORE_SHOT_PATH) {
      await page.evaluate(() => {
        document.documentElement.setAttribute('data-theme', 'dark');
        const h2 = [...document.querySelectorAll('#tab-entry h2')].find(x => x.textContent.includes('服务贡献评分'));
        if (h2) h2.closest('.section').scrollIntoView({ block: 'start' });
      });
      await page.locator('#tab-entry .section:has(h2:has-text("服务贡献评分"))').screenshot({ path: process.env.SCORE_SHOT_PATH });
    }

    // 6. Update income -> hint shows「↻ 填入」-> click「⚡ 一键更新自动分」recalculates all
    await page.evaluate(() => {
      window.updInc('iA', 'amount', 500);
      window.updInc('iB', 'amount', 500);
      window.updInc('iC', 'amount', 500);
    });
    const syncHint = await page.locator('#scoreAutoHint-sa1').textContent();
    chk('⑤ 修改代收金额后自动项实时提示「↻ 填入 5」',
      syncHint.includes('填入 5'), syncHint);
    await page.click('button:has-text("一键更新自动分")');
    const afterSync = await page.evaluate(() => ({
      mA: window.STORE.records.scores.find(s => s.id === 'sa1')?.score,
      mB: window.STORE.records.scores.find(s => s.id === 'sb1')?.score,
      mC: window.STORE.records.scores.find(s => s.id === 'sc1')?.score,
    }));
    chk('⑤ 点击「⚡ 一键更新自动分」三人打印分同步更新为 5 / 5 / 5',
      afterSync.mA === 5 && afterSync.mB === 5 && afterSync.mC === 5,
      JSON.stringify(afterSync));
  } finally {
    await browser.close();
    srv.close();
  }
  console.log('\n' + '='.repeat(64));
  console.log('评分准则弹窗与自动算分（v7.52）验收: ' + (okAll ? '全部通过 ✅' : '存在失败 ❌'));
  process.exit(okAll ? 0 : 1);
})();
