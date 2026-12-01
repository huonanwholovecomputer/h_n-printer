/**
 * 移动端（Android APP / Capacitor WebView）文件列表「集合卡片」的**渲染验收**
 *
 * 为什么需要它：`verify_mobile_order_bundle.py` 只能证明「源码里的判断逻辑对」，
 * 证明不了「卡片真的画成什么样」——集合头会不会压在文件名上、折叠时成员是不是真的消失、
 * 排序按钮行在不在卡片底部。本脚本用 Playwright + 真实的 `www/styles.css` +
 * 真实的 `www/print.js`（只加两行导出钩子）渲染文件区，量**真实几何**并截图。
 *
 * 判据：
 *   ① 3 个文件（前两个同集合）渲染出 3 张卡片，首张有集合头，文案「📎 集合 1（2 个文件）」
 *   ② 集合头在首张卡片内部的最上方（几何上：head.top < 第一行内容.top）
 *   ③ 折叠后：集合头仍在、后两个成员 `display:none`（点高度真的塌下去）
 *   ④ 每张卡片都有排序行（上移 / 下移 / 置顶 三个按钮），首张「上移/置顶」为灰、末张「下移」为灰
 *   ⑤ `moveFileBlock(2, 'top')` 后：第三个文件变成第一张卡片（顺序真的改了），集合仍连续
 *   ⑥ 卡片高度不塌陷：每张卡片 clientHeight > 100
 *
 * 截图输出到 截图展示/文件列表集合/（列表_展开.png / 列表_折叠.png / 列表_移动后.png）。
 *
 * 用法: node other/tests/verify_mobile_bundle_render.mjs      （exit 0 = 全部通过）
 *      run_all.py 默认跳过（需 Playwright / 真实浏览器）。
 */
import { createRequire } from 'node:module';
import { readFile, writeFile, mkdir } from 'node:fs/promises';

const require = createRequire(import.meta.url);
const { chromium } = require('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright');

const REPO = 'D:/打印机项目';
const WWW = `${REPO}/mobile_apps/android_app/www`;
const SHOTS = `${REPO}/截图展示/文件列表集合`;
const CHROME = 'C:/Program Files/Google/Chrome/Application/chrome.exe';

const results = [];
function check(name, ok, detail = '') {
  results.push({ name, ok: !!ok, detail });
  console.log(`${ok ? '[PASS]' : '[FAIL]'} ${name}${detail ? ' — ' + detail : ''}`);
}

const FILE_SECTION = `
<view class="page-root">
  <view class="card file-section" id="fileSection">
    <view class="section-header inline-header">
      <view class="section-header-bar"></view>
      <text class="section-header-title">打印文件</text>
      <text class="section-header-badge" id="fileCount" style="display:none">0</text>
    </view>
    <view class="file-list-scroll" id="fileListScroll">
      <view id="fileList"></view>
    </view>
    <button class="add-file-btn" id="addFileBtn"><text class="add-icon">+</text><text id="addFileBtnText">选择打印文件</text></button>
    <input type="file" id="fileInput" style="display:none" multiple>
  </view>
</view>`;

const STUBS = `
window.esc = function (s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
  return ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]; }); };
window.escHtml = window.esc;
window.showToast = function () {};
// app.js 提供（真实页面里先加载 app.js）；这里只做空转，量高由本脚本自己算
window.measureAll = function () {};
window.API_BASE = '';
window.Capacitor = window.Capacitor || { Plugins: {}, isNativePlatform: function () { return false; } };
`;

const HOOKS = `
// 渲染验收专用导出钩子（不改变任何行为，只是把闭包里的东西挂出来）
window.__P = {
  printState: printState,
  renderFileList: renderFileList,
  _recomputeBundles: _recomputeBundles,
  moveFileBlock: moveFileBlock,
  toggleBundleCollapse: toggleBundleCollapse,
};
`;

function seedScript(files) {
  return `
window.__P.printState.selectedFiles = ${JSON.stringify(files)};
window.__P._recomputeBundles(window.__P.printState.selectedFiles);
window.__P.renderFileList();
`;
}

const mkFile = (uid, name, bundleId) => ({
  _uid: uid,
  name,
  file: { name },
  sizeDisplay: '12',
  fileId: 100,
  pageCount: 2,
  pageCountStatus: 'done',
  uploading: false,
  failed: false,
  progress: 100,
  copies: 1,
  duplex: 'simplex',
  rangeLines: [{ value: '', error: '' }],
  rangeEditing: false,
  focusLine: -1,
  pageRange: '',
  simplexEnabled: false,
  simplexLines: [{ value: '', error: '' }],
  simplexPages: '',
  isImage: false,
  imageOrientation: 'portrait',
  excelWarning: false,
  unsupportedFormat: false,
  entering: false,
  removing: false,
  bundleId: bundleId || '',
  bundleLabel: '',
});

(async () => {
  await mkdir(SHOTS, { recursive: true });
  const css = await readFile(`${WWW}/styles.css`, 'utf8');
  const js = await readFile(`${WWW}/print.js`, 'utf8');

  const html = `<!doctype html><html><head><meta charset="utf-8">
<style>${css}</style>
<style>html,body{margin:0;padding:0;background:#f5f6f8}body{width:390px}
.page-root{padding:8px}</style>
</head><body>${FILE_SECTION}
<script>${STUBS}</script>
<script>${js}</script>
<script>${HOOKS}</script>
</body></html>`;

  const browser = await chromium.launch({ executablePath: CHROME, headless: true });
  const page = await browser.newPage({ viewport: { width: 390, height: 900 }, deviceScaleFactor: 2 });
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e && e.message ? e.message : e)));
  await page.setContent(html, { waitUntil: 'load' });

  // ── ① 展开态 ───────────────────────────────────────────────
  await page.evaluate(seedScript([
    mkFile('u1', '合同.pdf', 'b1'),
    mkFile('u2', '附件.pdf', 'b1'),
    mkFile('u3', '报价单.pdf', ''),
  ]));
  await page.waitForTimeout(120);

  const cards1 = await page.$$eval('#fileList .file-card', (els) => els.map((e) => ({
    cls: e.className,
    h: Math.round(e.getBoundingClientRect().height),
    head: (e.querySelector('.bundle-head') ? e.querySelector('.bundle-head').textContent.replace(/\s+/g, ' ').trim() : ''),
    orderBtns: Array.from(e.querySelectorAll('.file-order-btn')).map((b) => b.textContent.trim()),
    name: (e.querySelector('.file-name') ? e.querySelector('.file-name').textContent.trim() : ''),
  })));

  check('① 3 个文件渲染出 3 张卡片', cards1.length === 3, `实际 ${cards1.length}`);
  check('①b 首张卡片有集合头且文案正确',
    cards1[0] && cards1[0].head.includes('集合 1') && cards1[0].head.includes('2 个文件'),
    cards1[0] && cards1[0].head);
  check('①c 有集合头的是首张（文件名可见）', cards1[0] && cards1[0].name === '合同.pdf', cards1[0] && cards1[0].name);

  const headGeometry = await page.evaluate(() => {
    const card = document.querySelector('#fileList .file-card');
    if (!card) return null;
    const head = card.querySelector('.bundle-head');
    const top = card.querySelector('.file-card-top');
    if (!head || !top) return null;
    const hb = head.getBoundingClientRect();
    const tb = top.getBoundingClientRect();
    return { headTop: hb.top, headBottom: hb.bottom, topTop: tb.top, headH: hb.height };
  });
  check('② 集合头在首行内容上方（几何）',
    !!headGeometry && headGeometry.headBottom <= headGeometry.topTop + 1 && headGeometry.headH > 10,
    headGeometry ? `headBottom=${Math.round(headGeometry.headBottom)} topTop=${Math.round(headGeometry.topTop)}` : 'no head');

  check('④ 每张卡片都有排序行（3 个按钮）',
    cards1.every((c) => c.orderBtns.length === 3),
    JSON.stringify(cards1.map((c) => c.orderBtns)));

  const disabled1 = await page.evaluate(() => {
    const cards = Array.from(document.querySelectorAll('#fileList .file-card'));
    const first = cards[0];
    const last = cards[cards.length - 1];
    const cls = (el) => (el ? el.className : '');
    return {
      firstUp: !!first && cls(first.querySelector('[data-action="move-up"]')).includes('file-order-btn-disabled'),
      firstTop: !!first && cls(first.querySelector('[data-action="move-top"]')).includes('file-order-btn-disabled'),
      firstDown: !!first && cls(first.querySelector('[data-action="move-down"]')).includes('file-order-btn-disabled'),
      lastDown: !!last && cls(last.querySelector('[data-action="move-down"]')).includes('file-order-btn-disabled'),
    };
  });
  check('④b 首张「上移/置顶」灰、末张「下移」灰',
    disabled1.firstUp && disabled1.firstTop && disabled1.lastDown && !disabled1.firstDown,
    JSON.stringify(disabled1));

  check('⑥ 卡片高度不塌陷（>100px）', cards1.every((c) => c.h > 100), JSON.stringify(cards1.map((c) => c.h)));
  await page.screenshot({ path: `${SHOTS}/列表_展开.png`, fullPage: true });

  // ── ③ 折叠态 ───────────────────────────────────────────────
  const collapsed = await page.evaluate(() => {
    window.__P.toggleBundleCollapse('b1');
    window.__P.renderFileList();
    const cards = Array.from(document.querySelectorAll('#fileList .file-card'));
    return cards.map((c) => ({
      hidden: getComputedStyle(c).display === 'none',
      h: Math.round(c.getBoundingClientRect().height),
      head: !!c.querySelector('.bundle-head'),
    }));
  });
  await page.waitForTimeout(80);
  const collapsed2 = await page.evaluate(() => Array.from(document.querySelectorAll('#fileList .file-card')).map((c) => ({
    hidden: getComputedStyle(c).display === 'none',
    h: Math.round(c.getBoundingClientRect().height),
    head: !!c.querySelector('.bundle-head'),
    name: (c.querySelector('.file-name') ? c.querySelector('.file-name').textContent.trim() : ''),
  })));
  check('③ 折叠后成员真的不占位（display:none）',
    collapsed2.length === 3 && !collapsed2[0].hidden && collapsed2[1].hidden,
    JSON.stringify(collapsed2.map((c) => ({ n: c.name, hidden: c.hidden }))));
  check('③b 折叠后集合头仍在', collapsed2[0].head === true);
  await page.screenshot({ path: `${SHOTS}/列表_折叠.png`, fullPage: true });

  // ── ⑤ 移动后 ───────────────────────────────────────────────
  const moved = await page.evaluate(() => {
    window.__P.toggleBundleCollapse('b1');
    const ok = window.__P.moveFileBlock(2, 'top');
    const cards = Array.from(document.querySelectorAll('#fileList .file-card'));
    return {
      ok: ok,
      order: cards.map((c) => (c.querySelector('.file-name') ? c.querySelector('.file-name').textContent.trim() : '')),
      bundleIds: window.__P.printState.selectedFiles.map((f) => f.bundleId || ''),
    };
  });
  await page.waitForTimeout(80);
  check('⑤ 「置顶」把第三个文件搬到首位',
    moved.ok && moved.order[0] === '报价单.pdf',
    JSON.stringify(moved.order));
  check('⑤b 集合成员仍连续',
    moved.bundleIds.filter(Boolean).length === 2
      && moved.bundleIds[1] === moved.bundleIds[2] && !moved.bundleIds[0],
    JSON.stringify(moved.bundleIds));
  await page.screenshot({ path: `${SHOTS}/列表_移动后.png`, fullPage: true });

  const realErrors = errors.filter((e) => !/Failed to fetch|NetworkError|api\//i.test(e));
  check('⑦ 渲染期间没有 JS 异常', realErrors.length === 0, realErrors.slice(0, 3).join(' | '));

  await browser.close();

  const bad = results.filter((r) => !r.ok);
  console.log(`\n${bad.length === 0 ? '[OK]' : '[FAIL]'} 集合卡片渲染验收：${results.length - bad.length}/${results.length} 通过`);
  console.log(`截图：${SHOTS}`);
  process.exit(bad.length === 0 ? 0 : 1);
})().catch((e) => {
  console.error('[FAIL] 脚本自身异常：', e);
  process.exit(1);
});
