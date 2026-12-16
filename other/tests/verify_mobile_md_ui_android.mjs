/**
 * verify_mobile_md_ui_android.mjs — Android App（Capacitor WebView）Markdown 引擎选择与渲染预览验收
 *
 * 覆盖 implementation_plan.md 的 P3+P4 Android 部分：
 *   A. 首页文件卡片「引擎」行：仅 .md 显示；四档 自动/wkhtml/浏览器/Pandoc（auto/wkhtmltopdf/browser/pandoc）
 *   B. 按当前选中接单设备上报的 md_engines 置灰不可用档位；点击灰项 toast「当前设备未安装该引擎」；
 *      无设备/未上报 ⇒ 仅 auto；切换连接设备若当前引擎不可用 → 自动回退 auto 并重新分析
 *   C. 切换引擎：重置 analyzing / previewReady=false，重新轮询 /api/file_page 带 md_engine + target_client_id；
 *      响应 preview_ready / preview_pages 写回文件状态并刷新价格快照/预览
 *   D. 卡片高度动态测量（新增引擎行后仍正常测量/滚动）
 *   E. 提交订单每个文件项携带 md_engine（md=所选引擎，非 md=''）
 *   F. 下单后：我的文件 / 订单详情 md 走 /api/file_preview 多页图 swiper/全屏查看器；预览 URL 带 engine
 *      （我的文件用 file.md_engine；订单详情用 order_files.md_engine）；engine 非空且非 auto 展示标签
 *   G. 下单前预览：.md 弹层顶部「排版效果 / 源码」两态；设备在线+已上传默认排版效果（p 档 + engine，
 *      点击全屏 z 档 1024）；未就绪显示 shimmer +「正在生成排版预览…」，previewReady 后自动切真图；
 *      源码保留本地读文本（20000 字截断）；离线/未上传提示「本地打印工具离线，暂以源码预览」并自动展示源码
 *
 * 用法: node other/tests/verify_mobile_md_ui_android.mjs   （exit 0 = 全部通过）
 * 依赖: Playwright（本机 codex runtime）+ Chrome；不可用时打印 [HN-SKIP] 并 exit 0。
 */
import { createRequire } from 'node:module';
import http from 'node:http';
import zlib from 'node:zlib';
import { readFile, mkdir } from 'node:fs/promises';
import { extname, join, normalize } from 'node:path';

const REPO = 'D:/打印机项目';
const APP_DIR = `${REPO}/mobile_apps/android_app/www`;
const SHOTS = `${REPO}/截图展示/Markdown引擎预览`;
const CHROME = 'C:/Program Files/Google/Chrome/Application/chrome.exe';

let failures = 0;
function check(name, cond, detail) {
  if (!cond) failures++;
  console.log(`[${cond ? 'PASS' : 'FAIL'}] ${name}` + (detail ? `  -- ${detail}` : ''));
}

/* ============================================================
   一、静态断言（源码接线）
   ============================================================ */
console.log('\n=== 静态断言（源码接线） ===');
const printJs = await readFile(`${APP_DIR}/print.js`, 'utf8');
const meJs = await readFile(`${APP_DIR}/me.js`, 'utf8');
const appJs = await readFile(`${APP_DIR}/app.js`, 'utf8');
const indexHtml = await readFile(`${APP_DIR}/index.html`, 'utf8');
const stylesCss = await readFile(`${APP_DIR}/styles.css`, 'utf8');

check('A 四档引擎清单 auto/wkhtmltopdf/browser/pandoc',
  /const MD_ENGINE_CHOICES = \['auto', 'wkhtmltopdf', 'browser', 'pandoc'\];/.test(printJs));
check('A 四档标签 自动 / wkhtml / 浏览器 / Pandoc',
  /MD_ENGINE_LABELS = \{ auto: '自动', wkhtmltopdf: 'wkhtml', browser: '浏览器', pandoc: 'Pandoc' \}/.test(printJs));
check('A 新建文件默认 mdEngine=auto（并带 previewReady/previewPages 状态）',
  /mdEngine: 'auto'/.test(printJs) && /previewReady: false/.test(printJs) && /previewPages: 0/.test(printJs));
const controlsSrc = (printJs.match(/function fileControlsHTML[\s\S]*?\n\}/) || [''])[0];
check('A 仅 .md 渲染「引擎」行（fileControlsHTML 内 isMdFileName 守卫 + 四档 data-action=md-engine）',
  /if \(isMdFileName\(f\.name\)\) \{[\s\S]{0,700}md-engine-toggle/.test(controlsSrc) &&
  /data-action="md-engine"/.test(controlsSrc) && /MD_ENGINE_LABELS\[e\]/.test(controlsSrc));
check('A 分段控件样式与深色轨道补齐',
  /\.md-engine-toggle \{/.test(stylesCss) &&
  /\.theme-dark \.md-engine-toggle \{[\s\S]{0,120}rgba\(0, 0, 0, 0\.24\)/.test(stylesCss));
check('B 不可用引擎点击提示「当前设备未安装该引擎」',
  printJs.includes("showToast('当前设备未安装该引擎')"));
check('B 设备可用引擎读取 claiming_devices.md_engines，无设备/未上报只回 auto',
  /function mdEnginesForCurrentDevice\(\)/.test(printJs) && /dev\.md_engines/.test(printJs) &&
  /if \(!id\) return \['auto'\];/.test(printJs) && /if \(!dev\) return \['auto'\];/.test(printJs));
check('B 切换接单设备触发 reconcileMdEnginesForDevice（app.js 两处：加载设备 + 点击设备）',
  (appJs.match(/reconcileMdEnginesForDevice\(\)/g) || []).length >= 2);
check('C 切换引擎重置 analyzing/previewReady=false 并重启轮询',
  /function applyMdEngineChange\(f, engine\)[\s\S]{0,500}f\.previewReady = false;[\s\S]{0,500}f\.pageCountStatus = 'analyzing';[\s\S]{0,500}startPageCountPoll\(f, f\.fileId\)/.test(printJs));
check('C 页数轮询带 md_engine 与 target_client_id',
  /function startPageCountPoll\(f, fileId\)[\s\S]{0,2500}md_engine=/.test(printJs) && /target_client_id=/.test(printJs));
check('C 轮询写回 preview_ready / preview_pages 并刷新预览',
  /f\.previewReady = r\.data\.preview_ready === true;/.test(printJs) &&
  /f\.previewPages = Number\(r\.data\.preview_pages\) \|\| 0;/.test(printJs) &&
  /refreshMdPreviewIfOpen\(f\)/.test(printJs));
check('C md 纳入依赖本地分析的离线判定（needLocal 含 md）',
  /const needLocal = isMd \|\| fext === 'doc'/.test(printJs));
check('E 提交订单每文件项带 md_engine（md=所选引擎，非 md 空串）',
  /md_engine: isMdFileName\(f\.name\) \? mdEngineOf\(f\) : ''/.test(printJs));
check('F/G 预览 URL 仅 wkhtmltopdf/browser/pandoc 带 engine，auto/空不带',
  /const MD_PREVIEW_ENGINES = \['wkhtmltopdf', 'browser', 'pandoc'\];/.test(printJs) &&
  /if \(eng\) url \+= '&engine=' \+ encodeURIComponent\(eng\);/.test(printJs));
check('G 预览弹层顶部「排版效果 / 源码」两态切换 markup',
  /id="previewMdBar"/.test(indexHtml) && /id="previewMdTabRender"[^>]*>排版效果</.test(indexHtml) &&
  /id="previewMdTabSource"[^>]*>源码</.test(indexHtml) && /id="previewMdOfflineTip"[^>]*>本地打印工具离线，暂以源码预览</.test(indexHtml));
check('G 排版效果：骨架文案「正在生成排版预览…」/ 多页图 p 档 / 全屏 z 档',
  printJs.includes('正在生成排版预览…') &&
  /mdPreviewPageUrl\(f, p, 'p'\)/.test(printJs) &&
  /mdPreviewPageUrl\(f, p, 'z'\)/.test(printJs) &&
  /openLocalPreviewViewer\(urls, idx, f\.name/.test(printJs));
check('G 离线/未上传提示文案「本地打印工具离线，暂以源码预览」并自动展示源码',
  printJs.includes('本地打印工具离线，暂以源码预览') &&
  /_previewMdMode = canRender \? 'render' : 'source'/.test(printJs));
check('F 我的文件 md 预览 URL 带 engine（decorateMyFile）',
  /if \(previewUrl && mdEngineParam\) previewUrl \+= '&engine=' \+ encodeURIComponent\(mdEngineParam\);/.test(meJs));
check('F 我的文件/订单详情显示引擎标签（非空且非 auto）',
  /myfileKv\('引擎', f\.mdEngineLabel\)/.test(meJs) &&
  /引擎：\$\{esc\(_mdLabel\)\}/.test(meJs) &&
  /const mdEngineLabelMap = \{ wkhtmltopdf: 'wkhtml', browser: '浏览器', pandoc: 'Pandoc' \};/.test(meJs));
check('F 订单详情 md 预览 URL 用 order_files.md_engine 覆盖',
  /got\.md_engine = rowFile\.md_engine \|\| '';[\s\S]{0,120}got = decorateMyFile\(got\);/.test(meJs));
check('F 订单详情/我的文件 md 仍走多页图 <img>（myfile-preview）而非源码 <pre>',
  /'<img class="myfile-preview"'/.test(meJs) && /previewUrl: previewUrl/.test(meJs));
check('F /info 核对按引擎带 engine 参数',
  /const infoPath = '\/api\/file_preview\/' \+ encodeURIComponent\(String\(fileId\)\) \+ '\/info' \+/.test(meJs) &&
  /'\?engine=' \+ encodeURIComponent\(eng\)/.test(meJs));
check('深色滑轨原有规则保留（防回归）',
  /\.theme-dark \.duplex-toggle,\s*\.theme-dark \.img-ori-toggle \{[\s\S]{0,160}rgba\(0, 0, 0, 0\.24\)/.test(stylesCss));

/* ============================================================
   二、真实渲染（Playwright + 真实 www 源码 + 桩后端）
   ============================================================ */
let chromium;
try {
  const require = createRequire(import.meta.url);
  ({ chromium } = require('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
} catch (e) {
  if (failures) { console.log(`\n❌ 静态断言失败 ${failures} 项`); process.exit(1); }
  console.log('[HN-SKIP] 未安装 Playwright，跳过真实渲染部分');
  process.exit(0);
}

/* ── 1×彩色 PNG 预览图（真实解码用，320×480） ── */
const CRC_TABLE = (() => {
  const t = new Uint32Array(256);
  for (let n = 0; n < 256; n++) {
    let c = n;
    for (let k = 0; k < 8; k++) c = (c & 1) ? (0xEDB88320 ^ (c >>> 1)) : (c >>> 1);
    t[n] = c >>> 0;
  }
  return t;
})();
function crc32(buf) {
  let c = 0xFFFFFFFF;
  for (let i = 0; i < buf.length; i++) c = CRC_TABLE[(c ^ buf[i]) & 0xFF] ^ (c >>> 8);
  return (c ^ 0xFFFFFFFF) >>> 0;
}
function pngChunk(type, data) {
  const len = Buffer.alloc(4); len.writeUInt32BE(data.length, 0);
  const body = Buffer.concat([Buffer.from(type, 'ascii'), data]);
  const crc = Buffer.alloc(4); crc.writeUInt32BE(crc32(body), 0);
  return Buffer.concat([len, body, crc]);
}
function makePreviewPng(w = 320, h = 480) {
  const raw = Buffer.alloc((w * 3 + 1) * h);
  for (let y = 0; y < h; y++) {
    const off = y * (w * 3 + 1);
    raw[off] = 0;
    for (let x = 0; x < w; x++) {
      const p = off + 1 + x * 3;
      const band = Math.floor(y / (h / 3));
      raw[p] = [58, 96, 148][band] + Math.floor((x / w) * 60);
      raw[p + 1] = [120, 168, 210][band] - Math.floor((x / w) * 20);
      raw[p + 2] = [210, 236, 246][band];
    }
  }
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(w, 0); ihdr.writeUInt32BE(h, 4);
  ihdr[8] = 8; ihdr[9] = 2;
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
    pngChunk('IHDR', ihdr), pngChunk('IDAT', zlib.deflateSync(raw, { level: 6 })), pngChunk('IEND', Buffer.alloc(0)),
  ]);
}
const PREVIEW_PNG = makePreviewPng();

/* ── 桩数据 ── */
let DEVICES = [
  { client_id: 'dev_a', label: '一号打印设备', online: true, md_engines: ['auto', 'wkhtmltopdf', 'browser'], pin: false, pin_index: null, auto_duplex: true, stack_mode: false, stack_busy: false, stack_can_toggle: false, stack_reason: '', order_paused: false },
  { client_id: 'dev_b', label: '二号打印设备', online: true, md_engines: ['auto', 'pandoc'], pin: false, pin_index: null, auto_duplex: true, stack_mode: false, stack_busy: false, stack_can_toggle: false, stack_reason: '', order_paused: false },
];
let PAGE_RESP = { page_count: 3, preview_ready: true, preview_pages: 3 };
const pagePollLog = [];
const infoLog = [];
const previewLog = [];
const submitBodies = [];
const ORDER_MD_ENGINE = 'pandoc';
const MYFILE_MD_ENGINE = 'browser';
const FILEDETAIL_MD_ENGINE = 'wkhtmltopdf';

const ORDER = {
  id: 2001, order_number: 'HN20261216-0001', status: 'sent', source: 'wechat',
  file_summary: '说明.md', total_pages: 3, total_copies: 1, total_sheets: 2,
  created_at: '2026-12-16 12:00:00', print_started_at: '2026-12-16 12:01:00',
  received_label: '一号打印设备', remark: '', is_admin_print: 0,
  urgency: '低', urgency_price: 0, cover_page: 0, cover_page_price: 0,
  delivery_enabled: 0, delivery_location: '1号楼北楼', delivery_percentage: 0,
  total_price: 1.2,
  files: [
    { id: 11, file_id: 'md1', file_name: '说明.md', original_name: '说明.md', copies: 1,
      page_count: 3, page_range: '', duplex: 'on', status: 'sent', total_price: 1.2,
      md_engine: ORDER_MD_ENGINE, effective_pages: 3, sheets: 2, total_sheets: 2 },
  ],
};
const MY_FILE_BASE = {
  file_id: 'md1', original_name: '说明.md', size: 2048, page_count: 3,
  created_at: '2026-12-16 12:00:00', retention_hours: 24, retention_mode: 'server',
  retention_label: '保留 24 小时', auto_delete_at: '', in_active_order: false,
  order_id: 2001, order_number: 'HN20261216-0001', has_preview: true,
  preview_pages: 3, preview_url: '/api/file_preview/md1', md_engine: MYFILE_MD_ENGINE,
};
const FILEDETAIL_FILE = Object.assign({}, MY_FILE_BASE, { md_engine: FILEDETAIL_MD_ENGINE });
const MOCK = {
  success: true, token: 'tok', openid: 'dev_test', nickname: '测试用户', role: 'user',
  is_super_admin: false, devices: [], orders: [], files: [], users: [], admins: [], keys: [],
  total: 0, count: 0, online: true, active: true,
};

const MIME = {
  '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8', '.png': 'image/png', '.svg': 'image/svg+xml',
  '.json': 'application/json', '.jpg': 'image/jpeg',
};
function readBody(req) {
  return new Promise((resolve) => {
    let raw = '';
    req.on('data', (c) => { raw += c; });
    req.on('end', () => resolve(raw));
  });
}

const server = http.createServer(async (req, res) => {
  const u = new URL(req.url, 'http://localhost');
  const path = u.pathname;
  const json = (obj, code = 200) => {
    res.writeHead(code, { 'Content-Type': 'application/json; charset=utf-8' });
    res.end(JSON.stringify(obj));
  };
  if (path.startsWith('/api/')) {
    if (path === '/api/claiming_devices') {
      return json({ success: true, devices: DEVICES, pin_order: [] });
    }
    if (path === '/api/printer_status') {
      return json({ success: true, online: true, active: true, take_orders_online: true, printer_ready: true });
    }
    if (path === '/api/me') {
      return json({ success: true, role: 'user', is_super_admin: false, openid: 'dev_test', nickname: '测试用户', license_info: null });
    }
    if (path === '/api/profile') return json({ success: true, nickname: '测试用户', avatar_url: '' });
    if (path === '/api/pricing') {
      return json({
        success: true,
        pricing: {
          simplex_price: 0.3, duplex_price: 0.4, cover_page_price: 0.1,
          delivery_locations: ['1号楼北楼'], delivery_percentages: { '1号楼北楼': 0 },
          urgency_levels: ['低'], urgency_prices: { '低': 0 },
        },
      });
    }
    if (path.startsWith('/api/retention_config')) {
      return json({ success: true, max_retention_hours: 168, server_retention_hours: 168 });
    }
    if (path === '/api/orders') {
      return json({ success: true, total: 1, page: 1, per_page: 10, orders: [JSON.parse(JSON.stringify(ORDER))] });
    }
    if (path === '/api/my_files') {
      return json({ success: true, total: 1, page: 1, per_page: 20, files: [JSON.parse(JSON.stringify(MY_FILE_BASE))] });
    }
    if (path === '/api/file_detail/md1') {
      return json({ success: true, file: JSON.parse(JSON.stringify(FILEDETAIL_FILE)) });
    }
    if (path.startsWith('/api/file_preview/') && path.endsWith('/info')) {
      const engine = u.searchParams.get('engine') || '';
      infoLog.push({ path, engine });
      return json({ success: true, pages: 3, rendered: 3, engine, page_count: 3 });
    }
    if (path.startsWith('/api/file_preview/')) {
      previewLog.push({ path, search: u.search });
      if (u.searchParams.get('token') !== 'stub-token') return json({ success: false, message: '未登录' }, 401);
      res.writeHead(200, { 'Content-Type': 'image/png' });
      res.end(PREVIEW_PNG);
      return;
    }
    if (path.startsWith('/api/file_page/')) {
      const fileId = decodeURIComponent(path.slice('/api/file_page/'.length));
      const mdEngine = u.searchParams.get('md_engine') || '';
      const target = u.searchParams.get('target_client_id') || '';
      pagePollLog.push({ fileId, mdEngine, target, resp: Object.assign({}, PAGE_RESP) });
      // 延迟响应：让测试能观察到「analyzing / previewReady=false」的中间态
      setTimeout(() => {
        json({
          success: true, page_count: PAGE_RESP.page_count, verified: true,
          printer_online: true, preview_ready: PAGE_RESP.preview_ready,
          preview_pages: PAGE_RESP.preview_pages, md_engine: mdEngine,
        });
      }, 220);
      return;
    }
    if (path === '/api/submit_order') {
      const raw = await readBody(req);
      let body = null;
      try { body = JSON.parse(raw || '{}'); } catch (e) { body = null; }
      submitBodies.push(body);
      const files = ((body && body.files) || []).map((f, i) => ({
        file_id: f.file_id, file_name: f.file, copies: f.copies, page_count: 3,
        page_count_verified: true, duplex: f.duplex, page_range: f.page_range,
        simplex_pages: f.simplex_pages || '', md_engine: f.md_engine || '',
        total_price: 0.6, total_sheets: 2, effective_pages: 3, sheets: 2,
      }));
      return json({
        success: true, order_number: 'HN20261216-0099', order_id: 3001,
        files, data: { delivery_enabled: 0, urgency: '低', cover_page: 0 },
      });
    }
    if (path === '/api/local_order_thumb/info') return json({ success: true, pages: 0 });
    return json(MOCK);
  }
  const rel = normalize(path === '/' ? 'index.html' : path).replace(/^[\\/]+/, '');
  try {
    const body = await readFile(join(APP_DIR, rel));
    res.writeHead(200, { 'Content-Type': MIME[extname(rel)] || 'application/octet-stream' });
    res.end(body);
  } catch (e) {
    res.writeHead(404); res.end('not found');
  }
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const BASE = `http://127.0.0.1:${server.address().port}`;
await mkdir(SHOTS, { recursive: true });

const browser = await chromium.launch({ executablePath: CHROME });
const context = await browser.newContext({ viewport: { width: 390, height: 844 }, deviceScaleFactor: 2 });
const page = await context.newPage();
const foreign = [];
page.on('request', (r) => {
  const u = r.url();
  if (!u.startsWith(BASE) && !u.startsWith('data:') && !u.startsWith('blob:')) foreign.push(u);
});
page.on('pageerror', (e) => console.log('  [pageerror] ' + e.message));
page.on('console', (m) => { if (m.type() === 'error') console.log('  [console.error] ' + m.text()); });

await page.addInitScript((base) => {
  try {
    window.__HN_TEST_BASE_URL__ = base;
    localStorage.clear();
    localStorage.setItem('hn_token', 'stub-token');
    localStorage.setItem('hn_theme_mode', 'light');
    localStorage.setItem('hn_nickname', '测试用户');
    localStorage.setItem('hn_privacy_agreed_v1', '1');
    localStorage.setItem('hn_retention_hours_v1', '0');
  } catch (e) { /* 忽略 */ }
}, BASE);
await page.route('**/api/**', (route) => {
  if (route.request().url().startsWith(BASE)) return route.continue();
  return route.fulfill({ status: 200, contentType: 'application/json; charset=utf-8', body: JSON.stringify(MOCK) });
});

await page.goto(`${BASE}/index.html`, { waitUntil: 'load' });
await page.waitForFunction(
  () => typeof printState !== 'undefined' && typeof renderFileList === 'function'
    && document.querySelectorAll('#deviceList .device-item').length >= 2,
  null, { timeout: 15000 });
await page.waitForTimeout(600);
await page.addStyleTag({ content: '*,*::before,*::after{animation:none!important;transition:none!important}' });

console.log('\n=== 渲染验收：首页文件卡片「引擎」行 + 设备能力置灰 ===');
await page.evaluate(() => {
  const mk = (over) => Object.assign({
    _uid: 1, name: 'a.txt', size: 2048, file: null, fileId: 'txt1', uploading: false, progress: 100,
    failed: false, copies: 1, pageRange: '', rangeLines: [{ value: '', error: '' }], duplex: 'on',
    imageOrientation: 'auto', mdEngine: 'auto', previewReady: false, previewPages: 0,
    isImage: false, excelWarning: false, unsupportedFormat: false,
    pageCount: 2, pageCountStatus: 'confirmed', singlePage: false,
    entering: false, removing: false, sizeDisplay: '2.0',
  }, over || {});
  const mdText = '# 标题\n正文内容\n第三行';
  printState.selectedFiles = [
    mk({ _uid: 1, name: 'README.md', fileId: 'md1', mdEngine: 'auto', pageCount: 0,
      pageCountStatus: 'analyzing', file: new File([mdText], 'README.md', { type: 'text/markdown' }) }),
    mk({ _uid: 2, name: 'notes.txt', fileId: 'txt1', pageCount: 2, pageCountStatus: 'confirmed',
      file: new File(['hello'], 'notes.txt', { type: 'text/plain' }) }),
  ];
  printState._lastOrderResult = {
    success: true, order_number: 'HN20261216-0099',
    files: [{ file_id: 'md1', file_name: 'README.md', copies: 1, page_count: 0, page_count_verified: false, duplex: 'on', page_range: '' }],
    data: { delivery_enabled: 0, urgency: '低', cover_page: 0 },
  };
  renderFileList();
});
await page.waitForTimeout(350);

const cardInfo = await page.evaluate(() => {
  const cards = [...document.querySelectorAll('#fileList .file-card')];
  const mdCard = cards[0];
  const txtCard = cards[1];
  const opts = mdCard ? [...mdCard.querySelectorAll('.md-engine-opt')] : [];
  return {
    selected: selectedDeviceId,
    mdToggle: !!mdCard.querySelector('.md-engine-toggle'),
    txtToggle: !!(txtCard && txtCard.querySelector('.md-engine-toggle')),
    opts: opts.map(o => ({
      value: o.dataset.value,
      label: o.textContent.trim(),
      disabled: o.classList.contains('md-engine-opt-disabled'),
      active: o.classList.contains('opt-active'),
    })),
    cardH: mdCard ? mdCard.getBoundingClientRect().height : 0,
    engineH: mdCard ? mdCard.querySelector('.md-engine-toggle').getBoundingClientRect().height : 0,
    scrollH: parseFloat(document.getElementById('fileListScroll').style.height) || 0,
  };
});
check('B 默认选中的设备为 dev_a（在线优先）', cardInfo.selected === 'dev_a', cardInfo.selected);
check('A md 卡片显示 4 档引擎控件，txt 卡片不显示',
  cardInfo.mdToggle && !cardInfo.txtToggle && cardInfo.opts.length === 4 && cardInfo.opts.map(o => o.label).join('/') === '自动/wkhtml/浏览器/Pandoc',
  JSON.stringify(cardInfo.opts.map(o => o.label)));
check('A 默认选中 auto',
  cardInfo.opts[0].active && cardInfo.opts[0].value === 'auto', JSON.stringify(cardInfo.opts.map(o => o.value + ':' + o.active)));
check('B 设备未安装的 Pandoc 置灰，其余可用',
  cardInfo.opts.map(o => o.value).join(',') === 'auto,wkhtmltopdf,browser,pandoc' &&
  !cardInfo.opts[0].disabled && !cardInfo.opts[1].disabled && !cardInfo.opts[2].disabled && cardInfo.opts[3].disabled,
  JSON.stringify(cardInfo.opts.map(o => o.value + ':' + (o.disabled ? '灰' : '亮'))));
check('D 新增引擎行后卡片高度/列表滚动高度正常测量',
  cardInfo.cardH > 0 && cardInfo.engineH > 0 && cardInfo.scrollH > 0,
  `cardH=${cardInfo.cardH.toFixed(1)} engineH=${cardInfo.engineH.toFixed(1)} scrollH=${cardInfo.scrollH.toFixed(1)}`);
await page.screenshot({ path: join(SHOTS, '01-首页引擎行.png'), clip: { x: 0, y: 120, width: 390, height: 520 } });

/* ── 深色模式引擎轨道（与其它分段控件同款内凹轨道） ── */
await page.evaluate(() => {
  document.body.classList.add('theme-dark');
  document.querySelectorAll('.modal-mask').forEach(m => m.classList.add('theme-dark'));
});
await page.waitForTimeout(60);
const darkRail = await page.evaluate(() => {
  const el = document.querySelector('#fileList .md-engine-toggle');
  return el ? getComputedStyle(el).backgroundColor : '';
});
check('深色模式：.md-engine-toggle 轨道为内凹深色 rgba(0,0,0,0.24)',
  /rgba\(0, 0, 0, 0\.24\)/.test(darkRail), darkRail);
await page.evaluate(() => {
  document.body.classList.remove('theme-dark');
  document.querySelectorAll('.modal-mask').forEach(m => m.classList.remove('theme-dark'));
});
await page.waitForTimeout(60);

/* ── 点击灰项：toast + 不切换 ── */
await page.locator('#fileList .file-card').first().locator('.md-engine-opt[data-value="pandoc"]').click();
await page.waitForTimeout(120);
const grayClick = await page.evaluate(() => ({
  toast: (document.getElementById('toast') || {}).textContent || '',
  toastShown: !!(document.getElementById('toast') && document.getElementById('toast').classList.contains('show')),
  engine: printState.selectedFiles[0].mdEngine,
}));
check('B 点击灰项 → toast「当前设备未安装该引擎」且引擎不变',
  grayClick.toastShown && grayClick.toast.includes('当前设备未安装该引擎') && grayClick.engine === 'auto',
  JSON.stringify(grayClick));

/* ── 切换引擎：重置状态 + 轮询带 md_engine/target_client_id + 写回 preview ── */
await page.locator('#fileList .file-card').first().locator('.md-engine-opt[data-value="browser"]').click();
await page.waitForTimeout(60);
const switching = await page.evaluate(() => {
  const f = printState.selectedFiles[0];
  return { engine: f.mdEngine, status: f.pageCountStatus, previewReady: f.previewReady, pageCount: f.pageCount };
});
check('C 切换引擎后立即重置 analyzing / previewReady=false',
  switching.engine === 'browser' && switching.status === 'analyzing' && switching.previewReady === false,
  JSON.stringify(switching));
await page.waitForFunction(() => {
  const f = printState.selectedFiles[0];
  return f.pageCount === 3 && f.pageCountStatus === 'confirmed' && f.previewReady === true;
}, null, { timeout: 5000 });
const afterPoll = await page.evaluate(() => {
  const f = printState.selectedFiles[0];
  const snap = printState._lastOrderResult && printState._lastOrderResult.files[0];
  return { engine: f.mdEngine, pageCount: f.pageCount, previewReady: f.previewReady, previewPages: f.previewPages,
           snapPages: snap && snap.page_count, snapVerified: snap && snap.page_count_verified };
});
const pollBrowser = pagePollLog.filter(x => x.fileId === 'md1' && x.mdEngine === 'browser' && x.target === 'dev_a');
check('C 轮询请求带 md_engine=browser 与 target_client_id=dev_a', pollBrowser.length >= 1, JSON.stringify(pagePollLog.map(x => ({ e: x.mdEngine, t: x.target }))));
check('C 响应 page_count/preview_ready/preview_pages 写回文件并刷新价格快照',
  afterPoll.engine === 'browser' && afterPoll.pageCount === 3 && afterPoll.previewReady === true && afterPoll.previewPages === 3 &&
  afterPoll.snapPages === 3 && afterPoll.snapVerified === true, JSON.stringify(afterPoll));

/* ── 切换设备：browser 在 dev_b 不可用 → 回退 auto 并重新分析（带新设备） ── */
await page.locator('#deviceList .device-item[data-id="dev_b"]').click();
await page.waitForTimeout(70);
const afterSwitchNow = await page.evaluate(() => {
  const f = printState.selectedFiles[0];
  return { selected: selectedDeviceId, engine: f.mdEngine, status: f.pageCountStatus, previewReady: f.previewReady };
});
check('B 切换连接设备 → 不支持的 browser 自动回退 auto 并重置 analyzing/previewReady',
  afterSwitchNow.selected === 'dev_b' && afterSwitchNow.engine === 'auto' &&
  afterSwitchNow.status === 'analyzing' && afterSwitchNow.previewReady === false,
  JSON.stringify(afterSwitchNow));
await page.waitForFunction(() => {
  const f = printState.selectedFiles[0];
  return f.pageCount === 3 && f.previewReady === true && f.pageCountStatus === 'confirmed';
}, null, { timeout: 5000 });
await page.waitForTimeout(100);
const afterSwitch = await page.evaluate(() => {
  const card = document.querySelector('#fileList .file-card');
  const opts = [...card.querySelectorAll('.md-engine-opt')].map(o => ({
    value: o.dataset.value, disabled: o.classList.contains('md-engine-opt-disabled'), active: o.classList.contains('opt-active'),
  }));
  return { opts };
});
const pollAutoDevB = pagePollLog.filter(x => x.fileId === 'md1' && x.mdEngine === 'auto' && x.target === 'dev_b');
check('B 回退后按 auto + dev_b 重新发起页数/预览轮询', pollAutoDevB.length >= 1,
  JSON.stringify(pagePollLog.slice(-3).map(x => ({ e: x.mdEngine, t: x.target }))));
check('B 设备切换后灰度档位随新设备重绘（dev_b 支持 pandoc、不支持 browser/wkhtml）',
  afterSwitch.opts.find(o => o.value === 'pandoc').disabled === false &&
  afterSwitch.opts.find(o => o.value === 'browser').disabled === true &&
  afterSwitch.opts.find(o => o.value === 'wkhtmltopdf').disabled === true &&
  afterSwitch.opts.find(o => o.value === 'auto').active === true,
  JSON.stringify(afterSwitch.opts));

/* ── 设备未上报 md_engines ⇒ 只有 auto 可用 ── */
await page.evaluate(() => {
  selectedDeviceId = 'dev_a';
  claimingDevices = claimingDevices.map(d => d.client_id === 'dev_a' ? Object.assign({}, d, { md_engines: undefined }) : d);
  reconcileMdEnginesForDevice();
  renderFileList();
});
await page.waitForTimeout(80);
const unreported = await page.evaluate(() => {
  const opts = [...document.querySelectorAll('#fileList .file-card .md-engine-opt')];
  return opts.map(o => ({ v: o.dataset.value, d: o.classList.contains('md-engine-opt-disabled') }));
});
check('B 设备未上报 md_engines ⇒ 仅 auto 可用，其余三档置灰',
  unreported.find(o => o.v === 'auto').d === false &&
  unreported.filter(o => o.v !== 'auto').every(o => o.d === true), JSON.stringify(unreported));
// 恢复设备能力
await page.evaluate(() => {
  claimingDevices = claimingDevices.map(d => d.client_id === 'dev_a'
    ? Object.assign({}, d, { md_engines: ['auto', 'wkhtmltopdf', 'browser'] }) : d);
  selectedDeviceId = 'dev_a';
  reconcileMdEnginesForDevice();
  renderFileList();
});

console.log('\n=== 渲染验收：下单前 .md 预览（排版效果 / 源码 / 离线回退 / 全屏） ===');
// 选 wkhtmltopdf 并等页数/预览就绪（3 页）
await page.locator('#fileList .file-card').first().locator('.md-engine-opt[data-value="wkhtmltopdf"]').click();
await page.waitForFunction(() => {
  const f = printState.selectedFiles[0];
  return f.mdEngine === 'wkhtmltopdf' && f.pageCount === 3 && f.previewReady === true && f.previewPages === 3;
}, null, { timeout: 5000 });
await page.waitForTimeout(80);
// 打开预览
await page.locator('#fileList .file-card').first().locator('.file-preview-btn').click();
await page.waitForSelector('#previewMask', { state: 'visible', timeout: 5000 });
await page.waitForFunction(() => document.querySelectorAll('#previewBody .md-preview-page').length === 3, null, { timeout: 5000 });
await page.waitForFunction(() => {
  const img = document.querySelector('#previewBody .md-preview-page .md-preview-img');
  return img && img.complete && img.naturalWidth > 0;
}, null, { timeout: 5000 }).catch(() => {});
const previewRender = await page.evaluate(() => {
  const bar = document.getElementById('previewMdBar');
  const tip = document.getElementById('previewMdOfflineTip');
  const tabR = document.getElementById('previewMdTabRender');
  const tabS = document.getElementById('previewMdTabSource');
  const pages = [...document.querySelectorAll('#previewBody .md-preview-page')];
  const img = pages[0] ? pages[0].querySelector('.md-preview-img') : null;
  return {
    barShown: bar && bar.style.display !== 'none',
    tipHidden: !tip || tip.style.display === 'none',
    tabActive: tabR && tabR.classList.contains('is-active') && !(tabS && tabS.classList.contains('is-active')),
    tabDisabled: tabR && tabR.classList.contains('is-disabled'),
    pageCount: pages.length,
    src: img ? img.getAttribute('src') : '',
    loaded: !!(pages[0] && pages[0].classList.contains('is-loaded')),
    hasPre: !!document.querySelector('#previewBody .preview-text'),
    natural: img ? img.naturalWidth : 0,
  };
});
check('G 设备在线+已上传：默认「排版效果」，无离线提示，显示 3 页渲染图（p 档 + engine=wkhtmltopdf）',
  previewRender.barShown && previewRender.tipHidden && previewRender.tabActive && !previewRender.tabDisabled &&
  previewRender.pageCount === 3 && !previewRender.hasPre &&
  /\/api\/file_preview\/md1\?/.test(previewRender.src) && /token=stub-token/.test(previewRender.src) &&
  /[?&]page=1/.test(previewRender.src) && /[?&]size=p(&|$)/.test(previewRender.src) &&
  /[?&]engine=wkhtmltopdf(&|$)/.test(previewRender.src) && previewRender.natural > 0,
  JSON.stringify(previewRender));
await page.screenshot({ path: join(SHOTS, '02-排版效果预览.png') });

/* ── 点排版图 → 全屏查看器（z 档 1024 + engine） ── */
await page.locator('#previewBody .md-preview-page').first().click();
await page.waitForFunction(() => {
  const m = document.getElementById('pfvMask');
  return m && getComputedStyle(m).display !== 'none';
}, null, { timeout: 5000 });
await page.waitForTimeout(150);
const fullscreen = await page.evaluate(() => ({
  src: document.getElementById('pfvImg').getAttribute('src') || '',
  count: (document.getElementById('pfvCount') || {}).textContent || '',
  title: (document.getElementById('pfvTitle') || {}).textContent || '',
}));
check('G 点排版效果页 → 全屏查看器（#pfvMask），z 档 1024 + engine=wkhtmltopdf，多页 1 / 3',
  /[?&]size=z(&|$)/.test(fullscreen.src) && /[?&]engine=wkhtmltopdf(&|$)/.test(fullscreen.src) &&
  /[?&]page=1(&|$)/.test(fullscreen.src) && fullscreen.count.trim() === '1 / 3' && fullscreen.title === 'README.md',
  JSON.stringify(fullscreen));
await page.evaluate(() => closePreviewViewer());
await page.waitForTimeout(120);

/* ── 切换「源码」tab → 本地读文本 <pre> ── */
await page.locator('#previewMdTabSource').click();
await page.waitForFunction(() => {
  const pre = document.querySelector('#previewBody .preview-text');
  return pre && pre.textContent.includes('# 标题');
}, null, { timeout: 4000 });
const sourceTab = await page.evaluate(() => {
  const pre = document.querySelector('#previewBody .preview-text');
  const tabS = document.getElementById('previewMdTabSource');
  const tabR = document.getElementById('previewMdTabRender');
  return {
    text: pre ? pre.textContent : '',
    sourceActive: tabS && tabS.classList.contains('is-active'),
    renderInactive: tabR && !tabR.classList.contains('is-active'),
    imgCount: document.querySelectorAll('#previewBody .md-preview-page').length,
  };
});
check('G 源码 tab：保留本地读文本 <pre>（不请求后端取内容），排版图卸载',
  sourceTab.text.includes('正文内容') && sourceTab.sourceActive && sourceTab.renderInactive && sourceTab.imgCount === 0,
  JSON.stringify(sourceTab));

/* ── 渲染中：骨架 + 文案；轮询 previewReady 后自动切真图 ── */
PAGE_RESP = { page_count: 3, preview_ready: false, preview_pages: 0 };
await page.evaluate(() => {
  const f = printState.selectedFiles[0];
  f.previewReady = false;
  setMdPreviewTab('render');
});
await page.waitForTimeout(80);
const pendingUi = await page.evaluate(() => ({
  hasPending: !!document.querySelector('#previewBody .md-preview-pending'),
  text: (document.querySelector('#previewBody .md-preview-pending-text') || {}).textContent || '',
  shimmer: document.querySelectorAll('#previewBody .myfile-preview-shimmer').length,
  imgCount: document.querySelectorAll('#previewBody .md-preview-img').length,
}));
check('G previewReady=false：shimmer 骨架 +「正在生成排版预览…」',
  pendingUi.hasPending && pendingUi.text === '正在生成排版预览…' && pendingUi.shimmer >= 1 && pendingUi.imgCount === 0,
  JSON.stringify(pendingUi));
PAGE_RESP = { page_count: 3, preview_ready: true, preview_pages: 3 };
await page.evaluate(() => {
  const f = printState.selectedFiles[0];
  stopPageCountPoll(f);
  startPageCountPoll(f, f.fileId);
});
await page.waitForFunction(() => document.querySelectorAll('#previewBody .md-preview-page').length === 3, null, { timeout: 6000 });
const autoSwitched = await page.evaluate(() => ({
  pendingGone: !document.querySelector('#previewBody .md-preview-pending'),
  pages: document.querySelectorAll('#previewBody .md-preview-page').length,
  previewReady: printState.selectedFiles[0].previewReady,
}));
check('G 轮询收到 previewReady 后自动从骨架切到真图',
  autoSwitched.pendingGone && autoSwitched.pages === 3 && autoSwitched.previewReady === true,
  JSON.stringify(autoSwitched));

/* ── 离线/未上传：提示 + 自动源码 ── */
await page.evaluate(() => closePreview());
await page.waitForTimeout(250);
DEVICES = DEVICES.map(d => Object.assign({}, d, { online: false }));
await page.evaluate(() => {
  claimingDevices = claimingDevices.map(d => Object.assign({}, d, { online: false }));
});
await page.locator('#fileList .file-card').first().locator('.file-preview-btn').click();
await page.waitForSelector('#previewMask', { state: 'visible', timeout: 5000 });
await page.waitForFunction(() => {
  const pre = document.querySelector('#previewBody .preview-text');
  return pre && pre.textContent.includes('# 标题');
}, null, { timeout: 4000 });
const offlineUi = await page.evaluate(() => {
  const tip = document.getElementById('previewMdOfflineTip');
  const tabS = document.getElementById('previewMdTabSource');
  const tabR = document.getElementById('previewMdTabRender');
  return {
    tipShown: tip && tip.style.display !== 'none',
    tipText: tip ? tip.textContent.trim() : '',
    sourceActive: tabS && tabS.classList.contains('is-active'),
    renderDisabled: tabR && tabR.classList.contains('is-disabled'),
    hasPre: !!document.querySelector('#previewBody .preview-text'),
    imgCount: document.querySelectorAll('#previewBody .md-preview-img').length,
  };
});
check('G 设备离线：提示「本地打印工具离线，暂以源码预览」并自动展示源码（不带排版图）',
  offlineUi.tipShown && offlineUi.tipText === '本地打印工具离线，暂以源码预览' &&
  offlineUi.sourceActive && offlineUi.renderDisabled && offlineUi.hasPre && offlineUi.imgCount === 0,
  JSON.stringify(offlineUi));
await page.screenshot({ path: join(SHOTS, '03-离线回退源码.png') });
await page.evaluate(() => closePreview());
await page.waitForTimeout(250);
// 恢复在线 + 提交前置：md 引擎选 browser
DEVICES = DEVICES.map(d => Object.assign({}, d, { online: true }));
await page.evaluate(() => {
  claimingDevices = claimingDevices.map(d => Object.assign({}, d, { online: true }));
  renderFileList();
});

console.log('\n=== 渲染验收：提交载荷 md_engine ===');
await page.locator('#fileList .file-card').first().locator('.md-engine-opt[data-value="browser"]').click();
await page.waitForFunction(() => {
  const f = printState.selectedFiles[0];
  return f.mdEngine === 'browser' && f.previewReady === true;
}, null, { timeout: 5000 });
await page.evaluate(() => { doSubmit(false); });
for (let i = 0; i < 40 && !submitBodies.length; i++) await page.waitForTimeout(50);
const submitBody = submitBodies[0] || {};
const mdItem = (submitBody.files || []).find(f => f.file === 'README.md');
const txtItem = (submitBody.files || []).find(f => f.file === 'notes.txt');
check('E 提交订单：每个文件项都携带 md_engine 字段',
  Array.isArray(submitBody.files) && submitBody.files.length === 2 &&
  submitBody.files.every(f => Object.prototype.hasOwnProperty.call(f, 'md_engine')),
  JSON.stringify((submitBody.files || []).map(f => ({ file: f.file, md_engine: f.md_engine }))));
check('E md 文件提交所选引擎 browser，非 md 提交空串',
  !!mdItem && mdItem.md_engine === 'browser' && !!txtItem && txtItem.md_engine === '',
  JSON.stringify({ md: mdItem && mdItem.md_engine, txt: txtItem && txtItem.md_engine }));
await page.evaluate(() => { closeModal('successModal'); });
await page.waitForTimeout(250);

console.log('\n=== 渲染验收：「我」页订单详情 / 我的文件 md 多页预览 + engine 标签 ===');
await page.evaluate(() => { switchTab('me'); });
await page.waitForFunction(() => {
  const p = document.getElementById('page-me');
  const list = document.getElementById('orderList');
  return p && p.style.display !== 'none' && list && list.querySelectorAll('.order-card').length > 0;
}, null, { timeout: 15000 });
await page.waitForTimeout(1500);

// 展开订单卡 → 文件行显示引擎标签
for (let i = 0; i < 3; i++) {
  await page.evaluate(() => document.querySelector('#orderList .order-card').click());
  try {
    await page.waitForFunction(() => document.querySelectorAll('#orderList .order-card-detail.detail-expanded').length === 1, null, { timeout: 1200 });
    break;
  } catch (e) { /* 并发重渲染收起了，再点一次 */ }
}
await page.waitForTimeout(300);
const orderRow = await page.evaluate(() => {
  const row = document.querySelector('#orderList .detail-file-row');
  return { text: row ? row.textContent.replace(/\s+/g, ' ') : '', fid: row ? row.dataset.orderFile : '' };
});
check('F 订单详情文件行展示引擎标签（order_files.md_engine=pandoc → 引擎：Pandoc）',
  orderRow.fid === 'md1' && orderRow.text.includes('说明.md') && orderRow.text.includes('引擎：Pandoc'),
  orderRow.text.slice(0, 120));

// 我的文件：md 走 <img> 多页预览 + engine=browser + 标签
await page.evaluate(() => openMyFiles());
await page.waitForFunction(() => document.querySelectorAll('#myFilesList .myfile-row').length >= 1, null, { timeout: 8000 });
await page.locator('#myFilesList .myfile-row[data-file-id="md1"] .myfile-head').click();
await page.waitForFunction(() => {
  const d = document.querySelector('#myFilesList .myfile-detail-card');
  return d && d.querySelector('img.myfile-preview');
}, null, { timeout: 5000 });
await page.waitForFunction(() => {
  const img = document.querySelector('#myFilesList .myfile-detail-card img.myfile-preview');
  return img && img.complete && img.naturalWidth > 0;
}, null, { timeout: 5000 }).catch(() => {});
await page.waitForTimeout(400);
const myFileUi = await page.evaluate(() => {
  const card = document.querySelector('#myFilesList .myfile-detail-card');
  const img = card ? card.querySelector('img.myfile-preview') : null;
  const meta = document.querySelector('#myFilesList .myfile-row[data-file-id="md1"] .myfile-meta');
  return {
    src: img ? img.getAttribute('src') : '',
    hasPre: card ? !!card.querySelector('.preview-text') : false,
    text: card ? card.textContent.replace(/\s+/g, ' ') : '',
    meta: meta ? meta.textContent : '',
    loaded: !!(img && img.complete && img.naturalWidth > 0),
  };
});
check('F 我的文件 md 详情走 /api/file_preview 多页 <img>（不是源码 <pre>）',
  /\/api\/file_preview\/md1\?/.test(myFileUi.src) && /[?&]page=1/.test(myFileUi.src) &&
  /[?&]size=p/.test(myFileUi.src) && /[?&]engine=browser(&|$)/.test(myFileUi.src) &&
  !myFileUi.hasPre && myFileUi.loaded, JSON.stringify(myFileUi));
check('F 我的文件展示引擎标签（file.md_engine=browser → 引擎/浏览器）',
  myFileUi.text.includes('引擎') && myFileUi.text.includes('浏览器') && myFileUi.meta.includes('引擎：浏览器'),
  myFileUi.meta);
await page.screenshot({ path: join(SHOTS, '04-我的文件md预览.png') });

// 订单文件详情弹窗：用 order_files.md_engine=pandoc 覆盖 file_detail 的 wkhtmltopdf
await page.evaluate(() => closeModal('myFilesModal'));
await page.waitForTimeout(250);
await page.evaluate(() => {
  const row = document.querySelector('#orderList .detail-file-row');
  row.click();
});
await page.waitForFunction(() => {
  const m = document.getElementById('myFileDetailModal');
  const b = document.getElementById('myFileDetailBody');
  return m && getComputedStyle(m).display !== 'none' && b && b.querySelector('img.myfile-preview');
}, null, { timeout: 8000 });
await page.waitForFunction(() => {
  const img = document.querySelector('#myFileDetailBody img.myfile-preview');
  return img && img.complete && img.naturalWidth > 0;
}, null, { timeout: 5000 }).catch(() => {});
await page.waitForTimeout(500);
const orderModalUi = await page.evaluate(() => {
  const body = document.getElementById('myFileDetailBody');
  const img = body ? body.querySelector('img.myfile-preview') : null;
  return {
    src: img ? img.getAttribute('src') : '',
    loaded: !!(img && img.complete && img.naturalWidth > 0),
    text: body ? body.textContent.replace(/\s+/g, ' ') : '',
    hasPre: body ? !!body.querySelector('.preview-text') : false,
  };
});
check('F 订单文件详情弹窗：预览 URL 用 order_files.md_engine=pandoc（覆盖 file_detail 的 wkhtmltopdf）',
  /\/api\/file_preview\/md1\?/.test(orderModalUi.src) && /[?&]engine=pandoc(&|$)/.test(orderModalUi.src) &&
  !/[?&]engine=wkhtmltopdf(&|$)/.test(orderModalUi.src) && !orderModalUi.hasPre && orderModalUi.loaded,
  JSON.stringify(orderModalUi));
check('F 订单文件详情弹窗展示引擎标签（引擎：Pandoc）',
  orderModalUi.text.includes('引擎') && orderModalUi.text.includes('Pandoc'), orderModalUi.text.slice(0, 120));
const infoPandoc = infoLog.filter(x => x.engine === 'pandoc');
const infoBrowser = infoLog.filter(x => x.engine === 'browser');
check('F /info 核对分别按我的文件（browser）与订单（pandoc）引擎请求',
  infoBrowser.length >= 1 && infoPandoc.length >= 1,
  JSON.stringify(infoLog.map(x => x.engine)));

// 订单弹窗里点缩略图 → 全屏查看器仍用 order 的 engine=pandoc + z 档
await page.evaluate(() => {
  const slide = document.querySelector('#myFileDetailBody .myfile-preview-slide');
  if (slide) slide.click();
});
await page.waitForFunction(() => {
  const m = document.getElementById('pfvMask');
  return m && getComputedStyle(m).display !== 'none';
}, null, { timeout: 5000 });
await page.waitForTimeout(150);
const orderFull = await page.evaluate(() => ({
  src: document.getElementById('pfvImg').getAttribute('src') || '',
  count: (document.getElementById('pfvCount') || {}).textContent || '',
}));
check('F 订单详情全屏查看器走 z 档且保留 engine=pandoc',
  /[?&]size=z(&|$)/.test(orderFull.src) && /[?&]engine=pandoc(&|$)/.test(orderFull.src) && orderFull.count.trim() === '1 / 3',
  JSON.stringify(orderFull));
await page.evaluate(() => closePreviewViewer());
await page.waitForTimeout(120);

await browser.close();
server.close();
check('全程未触碰生产/外部网络（BASE_URL 已隔离到本地桩）', foreign.length === 0, foreign.slice(0, 3).join(', '));

console.log('\n' + '='.repeat(56));
console.log('Android Markdown 引擎与渲染预览验收:', failures === 0 ? '全部通过 ✅' : `存在 ${failures} 项失败 ❌`);
console.log('截图目录: ' + SHOTS);
process.exit(failures ? 1 : 0);
