/* APP「提交打印」分段滑块点击错位验收（真实页面 + 真实指针点击/拖动）
 *
 * 线上录屏（Screenrecording_20261230_013222.mp4）：同一张图片卡片里，
 * 用户点的是下一行「方向」的 横向/竖向，滑过去的却是上一行「颜色」的蓝色滑块；
 * 「方向」自己那行只有文字变白、蓝色底块不动，直到下次点「颜色」整表重绘才跳回正确位置。
 *
 * 根因：.img-ori-slider / .img-ori-toggle / .duplex-toggle 被两行共用，而 setOrientation/setDuplex
 * 用 card.querySelector('.img-ori-slider' | '.duplex-slider') 取到的是卡片里第一个（颜色 / 对照）滑块。
 * 拖动路径 bindToggleDrags 的 syncValue 又按 toggle.classList 判类型，把 颜色/对照 行的拖动
 * 派发给了 setOrientation/setDuplex。
 *
 * 本脚本只分析像素几何：每个选项的居中线（geo）与蓝色滑块实际中心线（sliderCx）的偏差。
 * 用法: node other/tests/verify_app_print_seg_slider.mjs
 */
import { createRequire } from 'node:module';
import http from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize } from 'node:path';

const require = createRequire(import.meta.url);
const { chromium } = require('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright');

const REPO = 'D:/打印机项目';
const APP_DIR = `${REPO}/mobile_apps/android_app/www`;
const CHROME = 'C:/Program Files/Google/Chrome/Application/chrome.exe';
const MIME = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.png': 'image/png' };
const MOCK = { success: true, token: 'tok', openid: 'dev_test', nickname: 't', role: 'admin', devices: [], orders: [], online: true, active: true, claiming_devices: [] };

let failures = 0;
const check = (name, cond, detail) => { if (!cond) failures++; console.log(`[${cond ? 'PASS' : 'FAIL'}] ${name}` + (detail ? `  -- ${detail}` : '')); };

const server = http.createServer(async (req, res) => {
  const url = req.url.split('?')[0];
  if (url.startsWith('/api/')) {
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' });
    res.end(JSON.stringify(MOCK));
    return;
  }
  const rel = normalize(url === '/' ? '/index.html' : url).replace(/^[\\/]+/, '');
  try {
    const body = await readFile(join(APP_DIR, rel));
    res.writeHead(200, { 'Content-Type': MIME[extname(rel)] || 'application/octet-stream' });
    res.end(body);
  } catch { res.writeHead(404); res.end('nf'); }
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const port = server.address().port;

const browser = await chromium.launch({ executablePath: CHROME });
const context = await browser.newContext({ viewport: { width: 430, height: 932 }, deviceScaleFactor: 2, hasTouch: true, isMobile: true });
const page = await context.newPage();
const pageErrors = [];
page.on('pageerror', (e) => pageErrors.push(String(e && e.message || e)));
await page.addInitScript((base) => {
  try {
    window.__HN_TEST_BASE_URL__ = base;
    localStorage.setItem('hn_privacy_agreed_v1', '1');
  } catch (e) {}
}, `http://127.0.0.1:${port}`);
await page.route('**/api/**', (route) => route.request().url().startsWith(`http://127.0.0.1:${port}`)
  ? route.continue()
  : route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(MOCK) }));
await page.goto(`http://127.0.0.1:${port}/index.html`, { waitUntil: 'load' });
await page.waitForFunction(() => typeof printState !== 'undefined' && typeof renderFileList === 'function' && !!document.getElementById('fileList'), null, { timeout: 15000 });

/* 装载 3 张卡片：图片 A、图片 B（验证只影响被点的那张卡）、多页多份 PDF（验证 对照/模式 两行同病） */
await page.evaluate(() => {
  const mkImg = (uid, name) => ({
    _uid: uid, name, size: 907674, file: new File(['x'], 'a.jpg'),
    fileId: 'F' + uid, uploading: false, progress: 100, failed: false, copies: 1, pageRange: '',
    rangeLines: [{ value: '', error: '' }], duplex: 'off', imageOrientation: 'auto',
    entering: false, removing: false, excelWarning: false, unsupportedFormat: false,
    isImage: true, pageCount: 1, pageCountStatus: '', singlePage: true, sizeDisplay: '886.4',
    colorMode: 'grayscale', collate: true, pagesPerSheet: 1, mdEngine: 'auto',
  });
  const doc = {
    _uid: 3, name: 'doc.pdf', size: 12345, file: new File(['x'], 'doc.pdf'),
    fileId: 'F3', uploading: false, progress: 100, failed: false, copies: 2, pageRange: '',
    rangeLines: [{ value: '', error: '' }], duplex: 'off', imageOrientation: 'auto',
    entering: false, removing: false, excelWarning: false, unsupportedFormat: false,
    isImage: false, pageCount: 4, pageCountStatus: 'confirmed', singlePage: false, sizeDisplay: '12.0',
    colorMode: 'grayscale', collate: true, pagesPerSheet: 1, mdEngine: 'auto',
    excludeBlankTail: false, simplexEnabled: false, simplexPages: '', simplexLines: [{ value: '', error: '' }],
    simplexEditing: false, simplexFocusLine: -1,
  };
  printState.selectedFiles = [mkImg(1, 'img-a.jpg'), mkImg(2, 'img-b.jpg'), doc];
  renderFileList();
});
await page.waitForTimeout(900);

async function probe(cardIdx, action) {
  return page.evaluate(({ cardIdx, action }) => {
    const card = document.querySelectorAll('#fileList .file-card')[cardIdx];
    if (!card) return { error: 'no card ' + cardIdx };
    const opt = card.querySelector('[data-action="' + action + '"]');
    if (!opt) return { error: 'no option ' + action };
    const row = opt.closest('.control-row');
    const toggle = opt.parentElement;
    const slider = row.querySelector('.duplex-slider, .img-ori-slider');
    if (!slider) return { error: 'no slider in row ' + action };
    const tr = toggle.getBoundingClientRect();
    const sr = slider.getBoundingClientRect();
    const opts = Array.from(toggle.querySelectorAll('[data-value]'));
    const active = opts.filter(o => o.classList.contains('opt-active')).map(o => o.getAttribute('data-value'));
    const geo = {};
    opts.forEach(o => { const r = o.getBoundingClientRect(); geo[o.getAttribute('data-value')] = r.left + r.width / 2 - tr.left; });
    return { active, sliderCx: sr.left + sr.width / 2 - tr.left, toggleW: tr.width, geo, sliderClass: slider.className };
  }, { cardIdx, action });
}
const fmt = (p) => p.error ? p.error : `active=[${p.active}] sliderCx=${p.sliderCx.toFixed(1)} geo=${Object.entries(p.geo).map(([k, v]) => k + ':' + v.toFixed(1)).join(' ')}`;
function aligned(p, modelValue) {
  if (p.error) return false;
  const target = p.geo[modelValue];
  return typeof target === 'number' && Math.abs(p.sliderCx - target) <= 5;
}
async function state() {
  return page.evaluate(() => printState.selectedFiles.map(f => ({
    ori: f.imageOrientation, color: f.colorMode, duplex: f.duplex, collate: f.collate,
  })));
}
const cardLoc = (i) => page.locator('#fileList .file-card').nth(i);

/* ── A. 点「方向」行（录屏主现场）：只有本卡片的 方向 滑块移动；颜色行纹丝不动 ── */
console.log('\n== A. 点击「方向」行的 横向/竖向/自动 ==');
let st0 = await state();
check('A0 初始：两张图片颜色=灰度/方向=自动，PDF 模式=单面/对照=对照',
  st0[0].color === 'grayscale' && st0[0].ori === 'auto' && st0[1].ori === 'auto' && st0[2].duplex === 'off' && st0[2].collate === true,
  JSON.stringify(st0));
for (const [val, label] of [['landscape', '横向'], ['portrait', '竖向'], ['auto', '自动']]) {
  await cardLoc(0).locator(`[data-action="ori"][data-value="${val}"]`).tap();
  await page.waitForTimeout(450);
  const st = await state();
  const oriP = await probe(0, 'ori');
  const colP = await probe(0, 'color-mode');
  check(`A1 点方向「${label}」：模型 imageOrientation=${val}，colorMode 仍为 grayscale`, st[0].ori === val && st[0].color === 'grayscale', `ori=${st[0].ori} color=${st[0].color}`);
  check(`A2 点方向「${label}」：方向行蓝块吸附到「${label}」且 active 只有它`, (oriP.active || []).join(',') === val && aligned(oriP, val), fmt(oriP));
  check(`A3 点方向「${label}」：颜色行滑块仍在「灰度」、active 仍是灰度（没有替别人滑动）`,
    aligned(colP, 'grayscale') && (colP.active || []).join(',') === 'grayscale', fmt(colP));
}

/* ── B. 点第 2 张图片卡片的「方向·竖向」：只影响第 2 张，第 1 张不受影响 ── */
console.log('\n== B. 点击第 2 张卡片的「方向·竖向」 ==');
await cardLoc(1).locator('[data-action="ori"][data-value="portrait"]').tap();
await page.waitForTimeout(450);
{
  const st = await state();
  const oriP = await probe(1, 'ori');
  const colP = await probe(1, 'color-mode');
  const oriP0 = await probe(0, 'ori');
  const colP0 = await probe(0, 'color-mode');
  check('B1 第 2 张：imageOrientation=portrait、colorMode=grayscale；第 1 张不受影响', st[1].ori === 'portrait' && st[1].color === 'grayscale' && st[0].ori === 'auto' && st[0].color === 'grayscale', JSON.stringify(st));
  check('B2 第 2 张：方向行蓝块吸附「竖向」，颜色行仍在「灰度」', (oriP.active || []).join(',') === 'portrait' && aligned(oriP, 'portrait') && aligned(colP, 'grayscale'), `${fmt(oriP)} | ${fmt(colP)}`);
  check('B3 第 1 张：两行蓝块都仍在原位（灰度 / 自动）', aligned(colP0, 'grayscale') && aligned(oriP0, 'auto'), `${fmt(colP0)} | ${fmt(oriP0)}`);
}

/* ── C. 「颜色」行：点击就地滑动，拖动只改颜色、不许改写 imageOrientation ── */
console.log('\n== C1. 点击「颜色」行：灰度 → 纯黑白 → 彩色 → 灰度 ==');
for (const [val, label] of [['bw', '纯黑白'], ['color', '彩色'], ['grayscale', '灰度']]) {
  await cardLoc(0).locator(`[data-action="color-mode"][data-value="${val}"]`).tap();
  await page.waitForTimeout(450);
  const st = await state();
  const colP = await probe(0, 'color-mode');
  const oriP = await probe(0, 'ori');
  check(`C0-1 点颜色「${label}」：colorMode=${val}，方向仍为 auto`, st[0].color === val && st[0].ori === 'auto', `color=${st[0].color} ori=${st[0].ori}`);
  check(`C0-2 点颜色「${label}」：颜色滑块吸附「${label}」，方向行仍在「自动」`,
    (colP.active || []).join(',') === val && aligned(colP, val) && (oriP.active || []).join(',') === 'auto' && aligned(oriP, 'auto'), `${fmt(colP)} | ${fmt(oriP)}`);
}
console.log('\n== C2. 拖动「颜色」行（灰度 → 彩色） ==');
async function dragInRow(cardIdx, action, fromVal, toVal) {
  const from = cardLoc(cardIdx).locator(`[data-action="${action}"][data-value="${fromVal}"]`);
  const to = cardLoc(cardIdx).locator(`[data-action="${action}"][data-value="${toVal}"]`);
  await to.scrollIntoViewIfNeeded();
  await page.waitForTimeout(150);
  const a = await from.boundingBox();
  const b = await to.boundingBox();
  if (!a || !b) throw new Error(`boundingBox 取不到 ${action} ${fromVal}->${toVal}`);
  await page.mouse.move(a.x + a.width / 2, a.y + a.height / 2);
  await page.mouse.down();
  await page.mouse.move(b.x + b.width / 2, b.y + b.height / 2, { steps: 10 });
  await page.waitForTimeout(80);
  await page.mouse.up();
  await page.waitForTimeout(520);
}
await dragInRow(0, 'color-mode', 'grayscale', 'color');
{
  const st = await state();
  const colP = await probe(0, 'color-mode');
  const oriP = await probe(0, 'ori');
  check('C1 拖颜色行：colorMode=color，imageOrientation 仍为 auto（不被写成 color）', st[0].color === 'color' && st[0].ori === 'auto', `color=${st[0].color} ori=${st[0].ori}`);
  check('C2 拖颜色行：颜色滑块吸附「彩色」，方向行滑块仍在「自动」', (colP.active || []).join(',') === 'color' && aligned(colP, 'color') && aligned(oriP, 'auto'), `${fmt(colP)} | ${fmt(oriP)}`);
}

/* ── D. 多份 PDF：点「模式·双面」与「对照」，各自只滑自己那一行 ── */
console.log('\n== D. 多份 PDF：点击「模式·双面」 ==');
await cardLoc(2).locator('[data-action="duplex"][data-value="on"]').tap();
await page.waitForTimeout(450);
{
  const st = await state();
  const dupP = await probe(2, 'duplex');
  const colP = await probe(2, 'collate');
  check('D1 点模式「双面」：duplex=on，collate 仍为 true', st[2].duplex === 'on' && st[2].collate === true, `duplex=${st[2].duplex} collate=${st[2].collate}`);
  check('D2 点模式「双面」：模式行蓝块吸附「双面」，对照行仍在「对照 1,2,3」', (dupP.active || []).join(',') === 'on' && aligned(dupP, 'on') && (colP.active || []).join(',') === '1' && aligned(colP, '1'), `${fmt(dupP)} | ${fmt(colP)}`);
}
console.log('\n== D3. 点击「对照·非对照」再点回「对照」 ==');
await cardLoc(2).locator('[data-action="collate"][data-value="0"]').tap();
await page.waitForTimeout(450);
{
  const st = await state();
  const dupP = await probe(2, 'duplex');
  const colP = await probe(2, 'collate');
  check('D3-1 点对照「非对照」：collate=false，duplex 仍为 on', st[2].collate === false && st[2].duplex === 'on', `collate=${st[2].collate} duplex=${st[2].duplex}`);
  check('D3-2 点对照「非对照」：对照行蓝块吸附「非对照」，模式行仍在「双面」', (colP.active || []).join(',') === '0' && aligned(colP, '0') && aligned(dupP, 'on'), `${fmt(colP)} | ${fmt(dupP)}`);
}
await cardLoc(2).locator('[data-action="collate"][data-value="1"]').tap();
await page.waitForTimeout(450);
{
  const st = await state();
  const colP = await probe(2, 'collate');
  check('D3-3 点回「对照」：collate=true，蓝块回到「对照 1,2,3」', st[2].collate === true && (colP.active || []).join(',') === '1' && aligned(colP, '1'), `${fmt(colP)}`);
}

/* ── E. 拖动「对照」行：只改 collate，不许把 duplex 写成 '0'/'1' ── */
console.log('\n== E. 拖动「对照」行（对照 1,2,3 → 非对照 1,1,1） ==');
await dragInRow(2, 'collate', '1', '0');
{
  const st = await state();
  const dupP = await probe(2, 'duplex');
  const colP = await probe(2, 'collate');
  check('E1 拖对照行：collate=false，duplex 仍为 on', st[2].collate === false && st[2].duplex === 'on', `collate=${st[2].collate} duplex=${st[2].duplex}`);
  check('E2 拖对照行：对照行蓝块吸附「非对照」，模式行仍在「双面」', (colP.active || []).join(',') === '0' && aligned(colP, '0') && aligned(dupP, 'on'), `${fmt(colP)} | ${fmt(dupP)}`);
}

/* ── F. 拖动「模式」行：双面 → 单面，只动模式行 ── */
console.log('\n== F. 拖动「模式」行（双面 → 单面） ==');
await dragInRow(2, 'duplex', 'on', 'off');
{
  const st = await state();
  const dupP = await probe(2, 'duplex');
  const colP = await probe(2, 'collate');
  check('F1 拖模式行：duplex=off，collate 仍为 false', st[2].duplex === 'off' && st[2].collate === false, `duplex=${st[2].duplex} collate=${st[2].collate}`);
  check('F2 拖模式行：模式行蓝块吸附「单面」，对照行仍在「非对照」', (dupP.active || []).join(',') === 'off' && aligned(dupP, 'off') && aligned(colP, '0'), `${fmt(dupP)} | ${fmt(colP)}`);
}

check('G 页面全程无未捕获 JS 异常', pageErrors.length === 0, pageErrors.slice(0, 3).join(' | '));

await browser.close();
server.close();
console.log('\n' + '='.repeat(52));
console.log('APP 打印页分段滑块错位验收:', failures === 0 ? '全部通过 ✅' : `存在 ${failures} 项失败 ❌`);
process.exit(failures ? 1 : 0);
