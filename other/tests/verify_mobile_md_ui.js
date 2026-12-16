/* eslint-disable */
/**
 * 验收：微信小程序 Markdown 引擎选择 + 渲染预览（implementation_plan P3+P4 小程序侧）
 *
 * 纯 Node 执行真实源码（零外部依赖）：
 *   A. 引擎 4 档 / 默认 auto / 仅 .md 显示引擎行 / 新增与重印恢复路径字段齐全
 *   B. 接单设备 md_engines 置灰不支持档位、点击 toast「当前设备未安装该引擎」、
 *      切换设备后失效引擎自动回退 auto 并重新分析
 *   C. 切换引擎重置 analyzing/previewReady 并带 md_engine+target_client_id 重新轮询；
 *      轮询解析 preview_ready/preview_pages；旧引擎迟到回报丢弃；md 纳入离线判定
 *   D. 卡片高度几何：_fileCardHeightRpx 计入 66rpx，且与 index.wxss 引擎行规则一致
 *   E. 提交订单每文件携带 md_engine（非 md 为空串）
 *   F. 下单后查看：订单详情/我的文件/管理用户订单 md 预览 URL 带 engine、
 *      引擎标签展示（非空且非 auto）、走多页 swiper + preview_viewer 全屏
 *   G. 下单前预览：.md「排版效果/源码」两态；在线已上传默认排版效果；
 *      preview_ready 回来前 shimmer 骨架 +「正在生成排版预览…」，回来自动切真图；
 *      点击全屏 z 档 1024 走 preview_viewer.js；源码保留 2MB/20000 字截断；
 *      离线/未上传顶部提示「本地打印工具离线，暂以源码预览」并自动显示源码
 *   H. 仅 fileId 无本地 path 的 .md 允许预览；非 md（txt/csv）原逻辑不变
 *
 * 运行：node other/tests/verify_mobile_md_ui.js（exit 0 = 全部通过）
 */
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const REPO = path.resolve(__dirname, '..', '..');
const MP = path.join(REPO, 'mobile_apps', 'h_n_print');
const read = (rel) => fs.readFileSync(path.join(MP, rel), 'utf8');

const IDX_JS = read('pages/index/index.js');
const IDX_WXML = read('pages/index/index.wxml');
const IDX_WXSS = read('pages/index/index.wxss');
const APP_WXSS = read('app.wxss');
const ME_JS = read('pages/me/me.js');
const ME_WXML = read('pages/me/me.wxml');
const ME_WXSS = read('pages/me/me.wxss') + '\n' + read('pages/me/myfile-detail.wxss');
const UO_JS = read('pages/user-orders/user-orders.js');
const UO_WXML = read('pages/user-orders/user-orders.wxml');
const CARD = require(path.join(MP, 'utils', 'file_detail_card.js'));
const PREVIEW_VIEWER_SRC = read('utils/preview_viewer.js');

let failures = 0;
let passes = 0;
function check(name, cond, detail) {
  if (cond) passes++; else failures++;
  console.log('[' + (cond ? 'PASS' : 'FAIL') + '] ' + name + (detail ? '  -- ' + detail : ''));
}
function section(t) { console.log('\n================ ' + t + ' ================'); }

/* ---------- 通用工具 ---------- */
function setByPath(obj, key, val) {
  const parts = key.replace(/\[(\w+)\]/g, '.$1').split('.');
  let cur = obj;
  for (let i = 0; i < parts.length - 1; i++) {
    const p = parts[i];
    if (cur[p] == null) cur[p] = /^\d+$/.test(parts[i + 1]) ? [] : {};
    cur = cur[p];
  }
  cur[parts[parts.length - 1]] = val;
}
function makeSetData(page) {
  return function (patch, cb) {
    Object.keys(patch || {}).forEach((k) => setByPath(this.data, k, patch[k]));
    if (typeof cb === 'function') cb();
  };
}

const PAGES_MOD = (() => {
  const src = read('utils/pages.js');
  const m = { exports: {} };
  new Function('module', 'exports', src)(m, m.exports);
  return m.exports;
})();

function makeBaseGlobals() {
  return {
    console: { log() {}, warn() {}, error: console.error },
    JSON, Math, Date, Object, Array, String, Number, Boolean, Error, Promise, Set, Map, RegExp,
    parseInt, parseFloat, isNaN, encodeURIComponent, decodeURIComponent,
  };
}

/* ---------- 小程序 index.js 真实代码加载（桩环境，可控定时器） ---------- */
function loadIndexPage(opts) {
  const options = opts || {};
  const requests = [];
  const toasts = [];
  const readFiles = [];
  const previewImages = [];
  const openDocs = [];
  const timers = { intervals: {}, nextId: 1 };
  let component = null;
  let readData = '';
  const pvStub = { open() {}, touchStart() {}, touchMove() {}, touchEnd() {}, touchCancel() {}, close() {}, page() {} };
  let pvModule = { initialData: () => ({ pv: {} }) };
  const fsStub = {
    readFile: (o) => {
      readFiles.push(o);
      if (o && o.success) o.success({ data: typeof sandbox.__readData === 'function' ? sandbox.__readData(o) : readData });
    },
    copyFile: (o) => { if (o && o.success) o.success({}); },
  };
  const pendingUpload = [];
  const sandbox = Object.assign(makeBaseGlobals(), {
    __requests: requests, __toasts: toasts, __readFiles: readFiles, __pendingUpload: pendingUpload,
    __readData: () => options.readData || '',
    setTimeout: (fn) => { return timers.nextId++; },
    clearTimeout: () => {},
    setInterval: (fn) => {
      const id = timers.nextId++;
      timers.intervals[id] = fn;
      return id;
    },
    clearInterval: (id) => { delete timers.intervals[id]; },
    __timers: timers,
    require: (dep) => {
      if (dep.indexOf('utils/pages') >= 0) return PAGES_MOD;
      if (dep.indexOf('utils/order_stats') >= 0) return { fallbackSheets: () => 1 };
      if (dep.indexOf('utils/config') >= 0) return { CONFIG: { BASE_URL: 'https://example.test' } };
      if (dep.indexOf('utils/request') >= 0) {
        return {
          request: (o) => { requests.push(o); },
          createPollScheduler: () => ({ start() {}, stop() {} }),
        };
      }
      if (dep.indexOf('back_guard') >= 0) return { leave() { return false; }, closeTopLayer() { return false; } };
      if (dep.indexOf('preview_viewer') >= 0) return pvModule;
      throw new Error('unexpected require: ' + dep);
    },
    Component: (cfg) => { component = cfg; },
    Page: (cfg) => { if (!component) component = cfg; },
    getApp: () => ({ globalData: { isDarkMode: false, themeMode: 'light' }, on() {}, off() {} }),
    wx: {
      getStorageSync: (k) => (k === 'token' ? 'tok' : (k === 'isDarkMode' ? false : '')),
      setStorageSync() {}, removeStorageSync() {},
      getWindowInfo: () => ({ windowWidth: 375, windowHeight: 800, statusBarHeight: 20 }),
      getSystemInfoSync: () => ({ windowWidth: 375, windowHeight: 800, platform: 'devtools', statusBarHeight: 20 }),
      createSelectorQuery: () => {
        const q = {
          select: () => q, selectAll: () => q,
          boundingClientRect: () => q, scrollOffset: () => q,
          exec: (cb) => { cb && cb([[], null, { scrollTop: 0 }]); },
          in: function () { return q; },
        };
        return q;
      },
      nextTick: (fn) => fn && fn(),
      showToast: (o) => { toasts.push(o && o.title); },
      showModal: () => {},
      showLoading: () => {}, hideLoading: () => {},
      setClipboardData: (o) => { if (o && o.success) o.success({}); },
      uploadFile: (o) => { pendingUpload.push(o); return { abort() {}, onProgressUpdate() {} }; },
      previewImage: (o) => { previewImages.push(o); },
      openDocument: (o) => { openDocs.push(o); },
      getFileSystemManager: () => fsStub,
      env: { USER_DATA_PATH: 'wxfile://usr' },
      chooseMessageFile: (o) => {
        if (typeof sandbox.__chooseFiles !== 'undefined') {
          if (o.success) o.success({ tempFiles: sandbox.__chooseFiles });
        }
        if (o.complete) o.complete();
      },
      hideKeyboard() {}, setBackgroundColor() {}, switchTab() {},
    },
  });
  // 真实 preview_viewer.js（需要 wx.getWindowInfo / statusBarHeight）
  if (options.realPreviewViewer !== false) {
    const wxForPv = sandbox.wx;
    pvModule = new Function('wx', 'module', PREVIEW_VIEWER_SRC + '\nreturn module.exports;')(wxForPv, { exports: {} });
  } else {
    pvModule = {
      initialData: () => ({ pv: {} }),
      open: (...args) => { sandbox.__pvOpen = args; },
      close() {}, touchStart() {}, touchMove() {}, touchEnd() {}, touchCancel() {},
      page() {},
    };
  }
  sandbox.global = sandbox;
  sandbox.globalThis = sandbox;
  vm.createContext(sandbox);
  const extra = '\n;globalThis.__mdExports = {' +
    ' _fileCardHeightRpx: (typeof _fileCardHeightRpx === "function") ? _fileCardHeightRpx : null,' +
    ' MD_ENGINE_ROW_RPX: (typeof MD_ENGINE_ROW_RPX !== "undefined") ? MD_ENGINE_ROW_RPX : null,' +
    ' MD_ENGINE_VALUES: (typeof MD_ENGINE_VALUES !== "undefined") ? MD_ENGINE_VALUES : null,' +
    ' _fileCardTypeKey: (typeof _fileCardTypeKey === "function") ? _fileCardTypeKey : null' +
    '};';
  vm.runInContext(IDX_JS + extra, sandbox, { filename: 'index.js' });
  if (!component) throw new Error('index.js 未暴露 Component');
  const page = Object.assign({}, component.methods);
  page.data = JSON.parse(JSON.stringify(component.data || {}));
  page.setData = makeSetData(page);
  page._scheduleMeasure = () => {};
  page.getTabBar = () => null;
  page._pollTimers = {};
  page._uploadTimers = {};
  page._uploadQueue = [];
  page._uploadActive = 0;
  page._fileUidSeq = 0;
  page._deviceChosenByUser = false;
  page._deviceOrderJustSaved = false;
  sandbox.__page = page;
  sandbox.__exports = sandbox.__mdExports;
  sandbox.__component = component;
  return sandbox;
}

function mkIndexFile(over) {
  return Object.assign({
    _uid: 0, name: 'a.md', size: 1024, path: 'wxfile://tmp/a.md', sizeDisplay: '1.0',
    fileId: 'F1', uploading: false, progress: 100, failed: false, copies: 1,
    pageRange: '', rangeLines: [{ value: '', error: '' }], duplex: 'on', imageOrientation: 'auto',
    entering: false, removing: false, excelWarning: false, unsupportedFormat: false,
    isImage: false, pageCount: 0, pageCountStatus: 'analyzing', singlePage: false,
    rangeFocusLine: -1, rangeEditing: false, excludeBlankTail: true,
    simplexEnabled: false, simplexLines: [{ value: '', error: '' }], simplexFocusLine: -1,
    simplexEditing: false, simplexPages: '',
    isMd: true, mdEngine: 'auto', previewReady: false, previewPages: 0,
  }, over || {});
}
function mkDevice(over) {
  return Object.assign({
    client_id: 'devA', label: '一号打印机', online: true, md_engines: ['auto', 'wkhtmltopdf', 'browser'],
    pin: false, pin_index: null, stack_view: null, stack_mode: null, stack_pending: false,
  }, over || {});
}
function lastReq(sandbox) { return sandbox.__requests[sandbox.__requests.length - 1]; }
function reqsOf(sandbox, needle) {
  return sandbox.__requests.filter((r) => String(r.url || '').indexOf(needle) >= 0);
}
function respond(opt, data, statusCode) {
  if (!opt || typeof opt.success !== 'function') throw new Error('no success handler');
  opt.success({ statusCode: statusCode == null ? 200 : statusCode, data: data });
}
function fireIntervals(sandbox) {
  Object.keys(sandbox.__timers.intervals).forEach((id) => {
    const fn = sandbox.__timers.intervals[id];
    if (fn) fn();
  });
}

/* ============================================================
   A. 引擎档位 / 默认 auto / 仅 md 显示引擎行 / 创建路径
   ============================================================ */
section('A. 引擎 4 档、默认 auto、仅 .md 显示引擎行');

{
  const wxmlBlock = (IDX_WXML.match(/<view wx:if="\{\{item\.isMd\}\}" class="control-row md-eng-row">[\s\S]*?<\/view>\s*<\/view>\s*<\/view>/) || [''])[0];
  check('A1 引擎行仅在 item.isMd 时渲染', /<view wx:if="\{\{item\.isMd\}\}" class="control-row md-eng-row">/.test(IDX_WXML));
  check('A2 引擎行 4 档值齐全（auto/wkhtmltopdf/browser/pandoc）',
    ['auto', 'wkhtmltopdf', 'browser', 'pandoc'].every((v) =>
      new RegExp('class="img-ori-opt md-eng-opt [^"]*"[^>]*data-index="\\{\\{index\\}\\}" data-value="' + v + '"').test(IDX_WXML)),
    (IDX_WXML.match(/data-value="(auto|wkhtmltopdf|browser|pandoc)"/g) || []).join(','));
  check('A3 4 档短标签为 自动 / wkhtml / 浏览器 / Pandoc',
    /data-value="auto">自动<\/view>/.test(IDX_WXML) &&
    /data-value="wkhtmltopdf">wkhtml<\/view>/.test(IDX_WXML) &&
    /data-value="browser">浏览器<\/view>/.test(IDX_WXML) &&
    /data-value="pandoc">Pandoc<\/view>/.test(IDX_WXML));
  check('A4 引擎控件使用 img-ori-toggle 体系（与图片方向一致）',
    /class="img-ori-toggle md-eng-toggle"/.test(IDX_WXML) &&
    /class="img-ori-slider md-eng-slider /.test(IDX_WXML) &&
    /class="img-ori-opt md-eng-opt /.test(IDX_WXML));
  check('A5 非 md 卡片不渲染引擎行（仅 wx:if=item.isMd 一处）',
    (IDX_WXML.match(/class="control-row md-eng-row"/g) || []).length === 1);
  check('A6 wxss：引擎行高度 56rpx（间距沿用 control-row 规则，两形态净增 66rpx 见 D 段/渲染验收）',
    /\.control-row\.md-eng-row \{[^}]*height:\s*56rpx;/.test(IDX_WXSS));
  check('A7 wxss：4 档滑块宽 25% + 位移 0/100/200/300%',
    /\.md-eng-slider \{[^}]*width:\s*calc\(25% - 3rpx\);/.test(IDX_WXSS) &&
    /\.md-eng-slider\.md-slider-wkhtmltopdf \{[^}]*translateX\(100%\)/.test(IDX_WXSS) &&
    /\.md-eng-slider\.md-slider-browser \{[^}]*translateX\(200%\)/.test(IDX_WXSS) &&
    /\.md-eng-slider\.md-slider-pandoc \{[^}]*translateX\(300%\)/.test(IDX_WXSS));
  check('A8 深色模式：.theme-dark .md-eng-toggle 内凹轨道（index.wxss + app.wxss）',
    /\.theme-dark \.md-eng-toggle \{[^}]*rgba\(0, 0, 0, 0\.24\)/.test(IDX_WXSS) &&
    /\.theme-dark \.md-eng-toggle \{[^}]*rgba\(0, 0, 0, 0\.24\)/.test(APP_WXSS) &&
    /\.theme-dark \.md-eng-opt \{[^}]*var\(--text-secondary\)/.test(IDX_WXSS) &&
    /\.theme-dark \.md-eng-opt\.opt-disabled \{[^}]*var\(--gray3\)/.test(IDX_WXSS));
  check('A9 置灰档位样式（.md-eng-opt.opt-disabled）', /\.md-eng-opt\.opt-disabled \{[^}]*var\(--text-quaternary\)/.test(IDX_WXSS));

  const sb = loadIndexPage();
  const page = sb.__page;
  check('A10 模块常量 4 档顺序与默认列表一致',
    sb.__exports.MD_ENGINE_VALUES.join(',') === 'auto,wkhtmltopdf,browser,pandoc' &&
    sb.__exports.MD_ENGINE_ROW_RPX === 66,
    JSON.stringify(sb.__exports.MD_ENGINE_VALUES) + ' / ' + sb.__exports.MD_ENGINE_ROW_RPX);

  // 新增路径：onChooseFile 选中 .md / .txt
  sb.__chooseFiles = [
    { name: '笔记.md', size: 2048, path: 'wxfile://tmp/a.md' },
    { name: '备注.txt', size: 128, path: 'wxfile://tmp/b.txt' },
  ];
  page.onChooseFile();
  const added = page.data.selectedFiles || [];
  check('A11 新增文件：.md 默认 auto + isMd=true + previewReady=false/previewPages=0',
    added.length === 2 && added[0].isMd === true && added[0].mdEngine === 'auto' &&
    added[0].previewReady === false && added[0].previewPages === 0,
    JSON.stringify(added.map((f) => ({ n: f.name, isMd: f.isMd, eng: f.mdEngine, pr: f.previewReady }))));
  check('A12 新增文件：非 md 不标 isMd（不显示引擎行）',
    added[1] && added[1].isMd === false);

  // 重印恢复路径
  const sb2 = loadIndexPage();
  const p2 = sb2.__page;
  p2._restoreReprintFiles({
    duplex: 'on',
    files: [
      { file_name: '旧笔记.md', file_id: 'R1', size: 1000, copies: 1, page_count: 0, page_range: '', md_engine: 'browser' },
      { file_name: '旧文档.pdf', file_id: 'R2', size: 1000, copies: 1, page_count: 3, page_range: '', md_engine: '' },
    ],
  });
  const rest = p2.data.selectedFiles || [];
  check('A13 重印恢复：.md 带回 order_files.md_engine（browser）且预览未就绪',
    rest[0] && rest[0].isMd === true && rest[0].mdEngine === 'browser' &&
    rest[0].previewReady === false && rest[0].previewPages === 0,
    rest[0] ? JSON.stringify({ isMd: rest[0].isMd, eng: rest[0].mdEngine }) : 'missing');
  check('A14 重印恢复：非 md 的 mdEngine 归一为 auto',
    rest[1] && rest[1].isMd === false && rest[1].mdEngine === 'auto');
  check('A15 重印恢复的 .md 立即启动页数/预览轮询',
    reqsOf(sb2, '/api/file_page/R1').length === 1);
}

/* ============================================================
   B/C. 设备能力置灰 / 点击 toast / 切换引擎重分析 / 轮询解析 / 离线判定
   ============================================================ */
section('B/C. 设备能力置灰、切换重分析、轮询解析预览状态');

{
  const sb = loadIndexPage();
  const page = sb.__page;
  page.data.selectedFiles = [
    mkIndexFile({ _uid: 1, fileId: 'F1', mdEngine: 'auto', pageCount: 0, pageCountStatus: 'analyzing' }),
  ];
  // 设备加载：devA 可用 wkhtml+browser，pandoc 未装
  page.loadClaimingDevices();
  const devReq = lastReq(sb);
  check('B1 首页拉 /api/claiming_devices', String(devReq.url).indexOf('/api/claiming_devices') >= 0);
  respond(devReq, {
    success: true,
    devices: [
      mkDevice({ client_id: 'devA', online: true, md_engines: ['auto', 'wkhtmltopdf', 'browser'] }),
      mkDevice({ client_id: 'devB', online: true, md_engines: ['auto', 'pandoc'] }),
    ],
  });
  check('B2 选中首个在线设备 devA 且能力表置灰 pandoc',
    page.data.selectedDeviceId === 'devA' &&
    page.data.mdEngineAvail.auto === true &&
    page.data.mdEngineAvail.wkhtmltopdf === true &&
    page.data.mdEngineAvail.browser === true &&
    page.data.mdEngineAvail.pandoc === false,
    JSON.stringify(page.data.mdEngineAvail));
  check('B3 WXML 用 mdEngineAvail 给不支持的档位置灰 class',
    /!mdEngineAvail\.pandoc \? 'opt-disabled' : ''/.test(IDX_WXML) &&
    /!mdEngineAvail\.browser \? 'opt-disabled' : ''/.test(IDX_WXML) &&
    /!mdEngineAvail\.wkhtmltopdf \? 'opt-disabled' : ''/.test(IDX_WXML));

  // 点击灰项：toast 精确文案、不切换、不发起轮询
  const reqCountBefore = sb.__requests.length;
  page.onFileMdEngine({ currentTarget: { dataset: { index: 0, value: 'pandoc' } } });
  check('B4 点击未安装引擎：toast「当前设备未安装该引擎」且不改引擎',
    sb.__toasts.indexOf('当前设备未安装该引擎') >= 0 &&
    page.data.selectedFiles[0].mdEngine === 'auto' &&
    sb.__requests.length === reqCountBefore,
    'toasts=' + JSON.stringify(sb.__toasts) + ' engine=' + page.data.selectedFiles[0].mdEngine);

  // 点击可用引擎 browser → 重置 analyzing/previewReady + 带 md_engine/target_client_id 重新分析
  page.data.selectedFiles[0].pageCount = 5;
  page.data.selectedFiles[0].pageCountStatus = 'confirmed';
  page.data.selectedFiles[0].previewReady = true;
  page.data.selectedFiles[0].previewPages = 5;
  page.onFileMdEngine({ currentTarget: { dataset: { index: 0, value: 'browser' } } });
  check('B5 切换引擎：mdEngine=browser，pageCountStatus=analyzing，pageCount=0，previewReady=false',
    page.data.selectedFiles[0].mdEngine === 'browser' &&
    page.data.selectedFiles[0].pageCountStatus === 'analyzing' &&
    page.data.selectedFiles[0].pageCount === 0 &&
    page.data.selectedFiles[0].previewReady === false &&
    page.data.selectedFiles[0].previewPages === 0,
    JSON.stringify({
      eng: page.data.selectedFiles[0].mdEngine,
      st: page.data.selectedFiles[0].pageCountStatus,
      pc: page.data.selectedFiles[0].pageCount,
      pr: page.data.selectedFiles[0].previewReady,
    }));
  const poll1 = lastReq(sb);
  check('B6 切换引擎发起 /api/file_page 带 md_engine=browser 与 target_client_id=devA',
    String(poll1.url).indexOf('/api/file_page/F1?md_engine=browser&target_client_id=devA') >= 0,
    poll1.url);

  // 轮询响应：页数未验证先记录预览状态（preview_ready=false）
  let intervalCb = null;
  Object.keys(sb.__timers.intervals).forEach((id) => { if (page.data.selectedFiles[0]._uid === 1) intervalCb = sb.__timers.intervals[id]; });
  check('B7 轮询已挂定时器（5s 间隔）', typeof intervalCb === 'function');

  respond(poll1, {
    success: true, page_count: 0, verified: false, printer_online: true,
    preview_ready: false, preview_pages: 0, md_engine: 'browser',
  });
  check('B8 未就绪回报：保持 analyzing，previewReady 仍 false',
    page.data.selectedFiles[0].pageCountStatus === 'analyzing' &&
    page.data.selectedFiles[0].previewReady === false);

  // 下一次轮询（通过定时器触发）：页数确认但预览还没就绪 → 继续轮询
  intervalCb();
  const poll2 = lastReq(sb);
  respond(poll2, {
    success: true, page_count: 4, verified: true, printer_online: true,
    preview_ready: false, preview_pages: 0, md_engine: 'browser',
  });
  check('B9 页数确认但 preview_ready=false：写回 pageCount=4/confirmed 且继续轮询',
    page.data.selectedFiles[0].pageCount === 4 &&
    page.data.selectedFiles[0].pageCountStatus === 'confirmed' &&
    page.data.selectedFiles[0].previewReady === false,
    JSON.stringify({ pc: page.data.selectedFiles[0].pageCount, st: page.data.selectedFiles[0].pageCountStatus }));
  check('B10 preview_ready=false 不停止轮询（仍有定时器）', Object.keys(sb.__timers.intervals).length > 0);

  const cbStill = Object.keys(sb.__timers.intervals).map((id) => sb.__timers.intervals[id])[0];
  cbStill();
  const poll3 = lastReq(sb);
  respond(poll3, {
    success: true, page_count: 4, verified: true, printer_online: true,
    preview_ready: true, preview_pages: 3, md_engine: 'browser',
  });
  check('B11 preview_ready=true 回报写回 previewReady/previewPages 并停轮询',
    page.data.selectedFiles[0].previewReady === true &&
    page.data.selectedFiles[0].previewPages === 3 &&
    Object.keys(sb.__timers.intervals).length === 0,
    JSON.stringify({ ready: page.data.selectedFiles[0].previewReady, pages: page.data.selectedFiles[0].previewPages, timers: Object.keys(sb.__timers.intervals).length }));

  // 旧引擎迟到回报必须丢弃：先切浏览器发请求，再切 wkhtml，再让旧请求 success
  page.onFileMdEngine({ currentTarget: { dataset: { index: 0, value: 'browser' } } });
  const slowOld = lastReq(sb);
  page.onFileMdEngine({ currentTarget: { dataset: { index: 0, value: 'wkhtmltopdf' } } });
  const fresh = lastReq(sb);
  check('B12 连续切换引擎：新请求带 md_engine=wkhtmltopdf',
    String(fresh.url).indexOf('md_engine=wkhtmltopdf') >= 0 && fresh !== slowOld,
    fresh.url);
  respond(slowOld, {
    success: true, page_count: 99, verified: true, printer_online: true,
    preview_ready: true, preview_pages: 99, md_engine: 'browser',
  });
  check('B13 旧引擎迟到回报被丢弃（不覆盖新引擎页数/预览）',
    page.data.selectedFiles[0].pageCount === 0 &&
    page.data.selectedFiles[0].previewReady === false &&
    page.data.selectedFiles[0].previewPages === 0 &&
    page.data.selectedFiles[0].pageCountStatus === 'analyzing',
    JSON.stringify({ pc: page.data.selectedFiles[0].pageCount, pr: page.data.selectedFiles[0].previewReady }));

  // md 纳入依赖本地分析的离线判定：未验证且 printer_online=false → offline
  respond(fresh, {
    success: true, page_count: 0, verified: false, printer_online: false,
    preview_ready: false, preview_pages: 0, md_engine: 'wkhtmltopdf',
  });
  check('B14 md 依赖本地分析：设备离线（printer_online=false）→ pageCountStatus=offline',
    page.data.selectedFiles[0].pageCountStatus === 'offline',
    page.data.selectedFiles[0].pageCountStatus);

  // 切换接单设备到 devB（没有 browser/wkhtml，只有 pandoc）→ 当前引擎不可用自动回退 auto 并重分析
  const reqBeforeSwitch = sb.__requests.length;
  page.data.selectedFiles[0].mdEngine = 'browser';
  page.data.selectedFiles[0].pageCount = 7;
  page.data.selectedFiles[0].pageCountStatus = 'confirmed';
  page.data.selectedFiles[0].previewReady = true;
  page.onSelectDevice({ currentTarget: { dataset: { id: 'devB' } } });
  check('B15 切换接单设备：能力表切到 devB（pandoc 可用、browser/wkhtml 置灰）',
    page.data.selectedDeviceId === 'devB' &&
    page.data.mdEngineAvail.pandoc === true &&
    page.data.mdEngineAvail.browser === false &&
    page.data.mdEngineAvail.wkhtmltopdf === false &&
    page.data.mdEngineAvail.auto === true,
    JSON.stringify(page.data.mdEngineAvail));
  check('B16 新设备不支持当前引擎 → 自动回退 auto 并重新分析（重置状态 + 新轮询）',
    page.data.selectedFiles[0].mdEngine === 'auto' &&
    page.data.selectedFiles[0].pageCountStatus === 'analyzing' &&
    page.data.selectedFiles[0].pageCount === 0 &&
    page.data.selectedFiles[0].previewReady === false &&
    sb.__requests.length > reqBeforeSwitch,
    JSON.stringify({ eng: page.data.selectedFiles[0].mdEngine, st: page.data.selectedFiles[0].pageCountStatus }));
  const afterSwitch = lastReq(sb);
  check('B17 回退 auto 的轮询带 md_engine=auto 与新设备 target_client_id=devB',
    String(afterSwitch.url).indexOf('/api/file_page/F1?md_engine=auto&target_client_id=devB') >= 0,
    afterSwitch.url);

  // 无设备 / 未上报 md_engines → 只有 auto
  const sb2 = loadIndexPage();
  const p2 = sb2.__page;
  p2.loadClaimingDevices();
  respond(lastReq(sb2), {
    success: true,
    devices: [mkDevice({ client_id: 'devOld', online: true, md_engines: undefined })],
  });
  check('B18 老设备未上报 md_engines ⇒ 只有 auto 可用',
    p2.data.mdEngineAvail.auto === true &&
    p2.data.mdEngineAvail.wkhtmltopdf === false &&
    p2.data.mdEngineAvail.browser === false &&
    p2.data.mdEngineAvail.pandoc === false,
    JSON.stringify(p2.data.mdEngineAvail));
  p2.data.selectedFiles = [mkIndexFile({ _uid: 9, fileId: 'F9', mdEngine: 'auto' })];
  p2.onFileMdEngine({ currentTarget: { dataset: { index: 0, value: 'browser' } } });
  check('B19 无能力设备上点击 browser 被拒并 toast', p2.data.selectedFiles[0].mdEngine === 'auto' &&
    sb2.__toasts.indexOf('当前设备未安装该引擎') >= 0);

  const sb3 = loadIndexPage();
  sb3.__page.loadClaimingDevices();
  respond(lastReq(sb3), { success: true, devices: [] });
  check('B20 无设备 ⇒ 只有 auto', sb3.__page.data.mdEngineAvail.browser === false &&
    sb3.__page.data.mdEngineAvail.auto === true);
}

/* ============================================================
   D. 卡片高度几何（JS 常量 × CSS 规则）
   ============================================================ */
section('D. 卡片高度几何：md 引擎行计入每项类型且与 wxss 一致');

{
  const sb = loadIndexPage();
  const height = sb.__exports._fileCardHeightRpx;
  const base = { size: 1024, path: '', copies: 1, pageRange: '', rangeLines: [{ value: '', error: '' }],
    duplex: 'on', imageOrientation: 'auto', excelWarning: false, unsupportedFormat: false,
    isImage: false, singlePage: false, rangeFocusLine: -1, rangeEditing: false };
  const types = [
    ['word-grid', { pageCount: 10, pageCountStatus: 'confirmed', singlePage: false }],
    ['word-grid-single', { pageCount: 10, pageCountStatus: 'confirmed', singlePage: true, pageRange: '5' }],
    ['word-text', { pageCount: 0, pageCountStatus: 'analyzing', singlePage: false }],
    ['word-text-single', { pageCount: 0, pageCountStatus: 'analyzing', singlePage: true, pageRange: '5' }],
    ['word-single', { pageCount: 1, pageCountStatus: 'confirmed', singlePage: true }],
  ];
  let allOk = true;
  const diffs = {};
  for (const [key, over] of types) {
    const hMd = height(Object.assign({}, base, over, { name: 'doc.md', isMd: true }));
    const hTxt = height(Object.assign({}, base, over, { name: 'doc.txt', isMd: false }));
    diffs[key] = +(hMd - hTxt).toFixed(2);
    if (Math.abs((hMd - hTxt) - 66) > 0.001) allOk = false;
  }
  check('D1 md 卡片高度 = 同类型非 md + 66rpx（word-grid/word-grid-single/word-text/word-text-single/word-single）',
    allOk, JSON.stringify(diffs));
  check('D2 高度常量 MD_ENGINE_ROW_RPX === 66', sb.__exports.MD_ENGINE_ROW_RPX === 66);
  check('D3 引擎行高 56rpx；间距沿用 .control-row 10rpx + :last-child 0（word-single/其余类型净增都是 66rpx）',
    /\.control-row\.md-eng-row \{[^}]*height:\s*56rpx;/.test(IDX_WXSS) &&
    !/\.control-row\.md-eng-row \{[^}]*margin-bottom/.test(IDX_WXSS) &&
    /\.control-row \{[^}]*margin-bottom:\s*10rpx;/.test(IDX_WXSS) &&
    /\.control-row:last-child \{[^}]*margin-bottom:\s*0;/.test(IDX_WXSS));
  // 滚动几何实时差：单张 md vs 单张 txt 列表高度差 = 66rpx * (375/750) = 33px
  const page = sb.__page;
  page.data.selectedFiles = [Object.assign({}, base, types[0][1], { _uid: 1, name: 'doc.txt', isMd: false, mdEngine: 'auto' })];
  page._recalcFileListHeight();
  const h1 = page._fileListPx;
  page.data.selectedFiles = [Object.assign({}, base, types[0][1], { _uid: 2, name: 'doc.md', isMd: true, mdEngine: 'auto' })];
  page._recalcFileListHeight();
  const h2 = page._fileListPx;
  check('D4 _recalcFileListHeight 对 md 卡片多算 66rpx（375 屏宽 → +33px）',
    Math.abs((h2 - h1) - 33) < 0.01, h1 + ' → ' + h2);
  check('D5 非 md 各类型高度不变（仍为 FILE_CARD_HEIGHT_RPX 原值）',
    Math.abs(height(Object.assign({}, base, types[4][1], { name: 'doc.txt', isMd: false })) - 311.0) < 0.001 ||
    height(Object.assign({}, base, types[4][1], { name: 'doc.txt', isMd: false })) === 311.0);
}

/* ============================================================
   E. 提交订单载荷每文件带 md_engine
   ============================================================ */
section('E. 提交订单载荷带 md_engine');

{
  const sb = loadIndexPage();
  const page = sb.__page;
  page.data.privacyAgreed = true;
  page.data.submitting = false;
  page.data.selectedDeviceId = 'devA';
  page.data.claimingDevices = [mkDevice({ client_id: 'devA', online: true })];
  page.data.selectedFiles = [
    mkIndexFile({ _uid: 11, fileId: 'F11', name: 'a.md', mdEngine: 'browser', pageCount: 4, pageCountStatus: 'confirmed' }),
    mkIndexFile({ _uid: 12, fileId: 'F12', name: 'b.md', mdEngine: 'auto', pageCount: 2, pageCountStatus: 'confirmed' }),
    mkIndexFile({ _uid: 13, fileId: 'F13', name: 'c.txt', isMd: false, mdEngine: 'auto', pageCount: 1, pageCountStatus: 'confirmed' }),
  ];
  page._doSubmit(true);
  const submit = reqsOf(sb, '/api/submit_order')[0];
  check('E1 提交请求已发出', !!submit && submit.method === 'POST');
  const files = submit ? (submit.data.files || []) : [];
  check('E2 每文件项都携带 md_engine 字段',
    files.length === 3 && files.every((f) => Object.prototype.hasOwnProperty.call(f, 'md_engine')),
    JSON.stringify(files.map((f) => f && f.md_engine)));
  check('E3 md 文件携带所选引擎（browser / auto），非 md 携带空串',
    files[0] && files[0].md_engine === 'browser' &&
    files[1] && files[1].md_engine === 'auto' &&
    files[2] && files[2].md_engine === '',
    JSON.stringify(files.map((f) => [f.file, f.md_engine])));
}

/* ============================================================
   F. 下单后查看：file_detail_card / me / user-orders
   ============================================================ */
section('F. 下单后查看：md 多页 swiper + engine 参数 + 引擎标签');

{
  // F1 file_detail_card.js
  const dec = CARD.decorate({
    file_id: 'F20', original_name: '说明.md', size: 2048, page_count: 2,
    has_preview: true, preview_url: '/api/file_preview/F20', preview_pages: 2,
    md_engine: 'browser', order_number: 'HN20261216-0001',
  }, { baseUrl: 'https://api.test', token: 'tok' });
  check('F1 file_detail_card.decorate：md 预览 URL 带 size=p/fmt=webp/engine=browser',
    dec.previewShots.length === 1 &&
    dec.previewShots[0].url === 'https://api.test/api/file_preview/F20?token=tok&page=1&size=p&fmt=webp&engine=browser',
    dec.previewShots[0] && dec.previewShots[0].url);
  check('F2 file_detail_card.decorate：previewUrl 同样带 engine；标签「引擎：浏览器」',
    dec.previewUrl.indexOf('&engine=browser') > 0 && dec.engineText === '引擎：浏览器' && dec.mdEngine === 'browser',
    dec.previewUrl + ' / ' + dec.engineText);
  const decAuto = CARD.decorate({
    file_id: 'F21', original_name: 'a.md', has_preview: true,
    preview_url: '/api/file_preview/F21', md_engine: 'auto',
  }, { baseUrl: 'https://api.test', token: 'tok' });
  check('F3 md_engine=auto/空：不拼 engine 参数、不显示引擎标签',
    decAuto.previewShots[0].url.indexOf('engine=') < 0 && decAuto.engineText === '');
  const decForce = CARD.decorate({
    file_id: 'F22', original_name: 'a.md', has_preview: true,
    preview_url: '/api/file_preview/F22', md_engine: 'browser',
  }, { baseUrl: 'https://api.test', token: 'tok', mdEngine: 'pandoc' });
  check('F4 订单详情可显式指定 order_files.md_engine 覆盖文件最近引擎',
    decForce.previewShots[0].url.indexOf('&engine=pandoc') > 0 && decForce.engineText === '引擎：Pandoc');
  const sht = CARD.shots('https://api.test', 'tok', 'F23', 3, 0, [], 'webp', 'wkhtmltopdf');
  check('F5 shots() 多页 URL 全部带 engine 且保留懒加载',
    sht.shots.length === 3 && sht.shots.every((s) => s.url.indexOf('&engine=wkhtmltopdf') > 0) &&
    sht.shots[0].ready && sht.shots[1].ready && sht.shots[2].ready === false);
  check('F6 非 md（docx）不带 engine 参数（行为不变）',
    CARD.decorate({ file_id: 'F24', original_name: 'a.docx', has_preview: true,
      preview_url: '/api/file_preview/F24', md_engine: 'browser' },
    { baseUrl: 'https://api.test', token: 'tok' }).previewShots[0].url.indexOf('engine=') < 0);
  const loc = CARD.localDetail({ file_name: '笔记.md', file_name2: '笔记.md', md_engine: 'browser', copies: 1 }, 'local');
  check('F7 本地单 localDetail 也返回引擎标签', loc.engineText === '引擎：浏览器');

  // 模板：me.wxml myfileDetailCard 用 swiper + 图片 + 全屏 bindtap；含 engineText；无源码文本模式
  check('F8 myfileDetailCard：md 走 /api/file_preview 多页 swiper + 全屏查看器',
    /<template name="myfileDetailCard">[\s\S]*?class="myfile-preview-swiper"[\s\S]*?bindchange="onMyFilePreviewChange"/.test(ME_WXML) &&
    /<template name="myfileDetailCard">[\s\S]*?class="myfile-preview [\s\S]*?bindtap="onOpenMyFilePreview"/.test(ME_WXML) &&
    /<template name="myfileDetailCard">[\s\S]*?\{\{f\.engineText\}\}/.test(ME_WXML));
  check('F9 me.wxml / user-orders.wxml 订单文件行展示 mdEngineText 引擎标签',
    /class="detail-file-row"[\s\S]{0,1400}?\{\{f\.mdEngineText\}\}/.test(ME_WXML) &&
    /class="detail-file-row"[\s\S]{0,1400}?\{\{f\.mdEngineText\}\}/.test(UO_WXML));
  check('F10 me.js / user-orders.js 下单后预览不使用文本源码模式（无 readFile/getFileSystemManager）',
    !/getFileSystemManager|readFile/.test(ME_JS) && !/getFileSystemManager|readFile/.test(UO_JS));
  check('F11 样式：.myfile-engine-tag / .detail-file-engine 定义且带深色覆盖',
    /\.myfile-engine-tag \{[^}]*var\(--blue\)/.test(ME_WXSS) &&
    /\.theme-dark \.myfile-engine-tag \{[^}]*var\(--blue-light\)/.test(ME_WXSS) &&
    /\.detail-file-engine \{[^}]*var\(--blue\)/.test(ME_WXSS));
}

/* ---------- 通用：加载 me.js / user-orders.js 真实页面代码 ---------- */
function loadComponentPage(rel, options) {
  const opts = options || {};
  const requests = [];
  const toasts = [];
  const readFiles = [];
  let component = null;
  const sandbox = Object.assign(makeBaseGlobals(), {
    __requests: requests, __toasts: toasts, __readFiles: readFiles,
    setTimeout: () => 1, clearTimeout: () => {},
    setInterval: () => 1, clearInterval: () => {},
    require: (dep) => {
      if (dep.indexOf('utils/config') >= 0) return { CONFIG: { BASE_URL: opts.baseUrl || 'https://api.test' } };
      if (dep.indexOf('utils/request') >= 0) {
        return {
          request: (o) => { requests.push(o); },
          createPollScheduler: () => ({ start() {}, stop() {} }),
        };
      }
      if (dep.indexOf('utils/pages') >= 0) return PAGES_MOD;
      if (dep.indexOf('utils/order_stats') >= 0) return { fallbackSheets: () => 1 };
      if (dep.indexOf('utils/price_copy') >= 0) return { createPriceRulesGetter: () => () => ({}) };
      if (dep.indexOf('utils/avatar_crop') >= 0) return { fit: () => ({}), clamp: (x) => x, cropRect: () => ({}), zoomAt: () => 1 };
      if (dep.indexOf('back_guard') >= 0) return { leave() { return false; }, closeTopLayer() { return false; } };
      if (dep.indexOf('utils/file_detail_card') >= 0) return CARD;
      if (dep.indexOf('preview_viewer') >= 0) return pvViewer;
      throw new Error('unexpected require: ' + dep);
    },
    Component: (cfg) => { component = cfg; },
    Page: (cfg) => { if (!component) component = cfg; },
    getApp: () => ({ globalData: { isDarkMode: false, themeMode: 'light', openid: 'o1' }, on() {}, off() {} }),
    wx: {
      getStorageSync: (k) => (k === 'token' ? 'tok' : (k === 'isDarkMode' ? false : '')),
      setStorageSync() {}, removeStorageSync() {},
      getWindowInfo: () => ({ windowWidth: 375, windowHeight: 667, statusBarHeight: 47 }),
      getSystemInfoSync: () => ({ windowWidth: 375, windowHeight: 667, platform: 'devtools', statusBarHeight: 47 }),
      createSelectorQuery: () => {
        const q = { select: () => q, selectAll: () => q, boundingClientRect: () => q,
          scrollOffset: () => q, exec: (cb) => { cb && cb([null, null, { scrollTop: 0 }]); } };
        return q;
      },
      nextTick: (fn) => fn && fn(),
      showToast: (o) => toasts.push(o && o.title),
      showModal: () => {}, showLoading: () => {}, hideLoading: () => {},
      setClipboardData: () => {}, previewImage: () => {},
      createSelectorQuery: () => { const q = { select: () => q, boundingClientRect: () => q, exec: () => {} }; return q; },
    },
  });
  const pvViewer = new Function('wx', 'module', PREVIEW_VIEWER_SRC + '\nreturn module.exports;')(sandbox.wx, { exports: {} });
  sandbox.global = sandbox;
  sandbox.globalThis = sandbox;
  vm.createContext(sandbox);
  vm.runInContext(read(rel), sandbox, { filename: rel });
  if (!component) throw new Error(rel + ' 未暴露 Component');
  const page = Object.assign({}, component.methods);
  page.data = Object.assign({}, component.data || {});
  if (options && options.data) Object.assign(page.data, options.data);
  // 嵌套路径 setData 桩
  page.setData = function (patch, cb) {
    Object.keys(patch || {}).forEach((k) => setByPath(this.data, k, patch[k]));
    if (typeof cb === 'function') cb();
  };
  return { sandbox, page, requests };
}

{
  // F12 me.js：我的文件 decorate + 全屏 + 订单文件详情强制用 order_files.md_engine
  const me = loadComponentPage('pages/me/me.js');
  const page = me.page;
  const mdItem = page._decorateMyFile({
    file_id: 'F30', original_name: '我的笔记.md', size: 2048, page_count: 3,
    has_preview: true, preview_url: '/api/file_preview/F30', preview_pages: 2,
    md_engine: 'browser', order_number: 'HN20261216-0002',
  });
  check('F12 me.js _decorateMyFile：我的文件用 file.md_engine 拼预览 URL',
    mdItem.mdEngine === 'browser' &&
    mdItem.previewShots[0].url === 'https://api.test/api/file_preview/F30?token=tok&page=1&size=p&fmt=webp&engine=browser' &&
    mdItem.engineText === '引擎：浏览器',
    mdItem.previewShots[0] && mdItem.previewShots[0].url);
  // 模拟展开：_prepareMyFilePreview 发 /info?token=&engine=browser，且补片 URL 带 engine
  page.setData({ myFiles: [mdItem], myFilesDetailId: 'F30' });
  let appliedPatch = null;
  page._prepareMyFilePreview(mdItem, (p) => { appliedPatch = p; });
  const infoReq = me.requests[me.requests.length - 1];
  check('F13 me.js /info 请求带 engine=browser',
    String(infoReq.url).indexOf('/api/file_preview/F30/info?token=tok&engine=browser') >= 0,
    infoReq.url);
  check('F14 me.js 展开切片 URL 带 size=p/fmt=webp/engine=browser（多页）',
    appliedPatch && appliedPatch.previewShots.length === 2 &&
    appliedPatch.previewShots.every((s) => s.url.indexOf('size=p') > 0 && s.url.indexOf('engine=browser') > 0),
    appliedPatch ? appliedPatch.previewShots[0].url : 'no patch');
  respond(infoReq, { success: true, pages: 3, rendered: 3, engine: 'browser', page_count: 3 });
  check('F15 /info 返回 3 页 → 切片补到 3 页且保留 engine',
    appliedPatch.previewShots.length === 3 &&
    appliedPatch.previewShots[2].url.indexOf('page=3&size=p&fmt=webp&engine=browser') > 0);
  page._patchMyFile('F30', () => appliedPatch);
  page.onOpenMyFilePreview({ currentTarget: { dataset: { id: 'F30', scope: 'list', index: 0 } } });
  check('F16 我的文件点图全屏：pv 打开且 z 档 URL 带 engine=browser',
    page.data.pv.visible === true && page.data.pv.urls.length === 3 &&
    page.data.pv.urls.every((u) => u.indexOf('size=z') > 0 && u.indexOf('engine=browser') > 0) &&
    page.data.pv.engine === 'browser',
    page.data.pv.urls[0]);
  page.onPvImageError();
  check('F17 全屏 WebP 失败退回 JPEG 时仍保留 engine=browser',
    page.data.pv.fmt === 'jpeg' &&
    page.data.pv.urls.every((u) => u.indexOf('fmt=jpeg') > 0 && u.indexOf('engine=browser') > 0));

  // 订单详情：order_files.md_engine（pandoc）覆盖 /api/file_detail 的 md_engine（browser）
  page.data.orders = [{
    id: 7, order_number: 'HN20261216-0007',
    files: [{ file_id: 'F31', file_name: '订单笔记.md', md_engine: 'pandoc', copies: 1, page_count: 2 }],
  }];
  page.onOpenOrderFileDetail({ currentTarget: { dataset: { id: 'F31', oid: 7, findex: 0 } } });
  const detailReq = me.requests.filter((r) => String(r.url).indexOf('/api/file_detail/F31') >= 0)[0];
  check('F18 订单文件详情拉 /api/file_detail/F31', !!detailReq);
  respond(detailReq, {
    success: true,
    file: {
      file_id: 'F31', original_name: '订单笔记.md', size: 2048, page_count: 2,
      has_preview: true, preview_url: '/api/file_preview/F31', preview_pages: 2,
      md_engine: 'browser', order_number: 'HN20261216-0007',
    },
  });
  check('F19 订单详情预览用 order_files.md_engine=pandoc（不是文件最近引擎 browser）',
    page.data.fileDetail && page.data.fileDetail.mdEngine === 'pandoc' &&
    page.data.fileDetail.engineText === '引擎：Pandoc' &&
    page.data.fileDetail.previewShots.every((s) => s.url.indexOf('&engine=pandoc') > 0),
    page.data.fileDetail ? page.data.fileDetail.previewShots[0].url : 'no fileDetail');

  // F20 _normalizeOrderRow：订单文件行引擎标签
  const sbMe = loadComponentPage('pages/me/me.js', {});
  // me.js 的 _normalizeOrderRow 是模块级函数：通过源码再跑一次带导出
  const m2 = { exports: {} };
  const tmpSandbox = Object.assign(makeBaseGlobals(), {
    setTimeout: () => 1, clearTimeout: () => {}, setInterval: () => 1, clearInterval: () => {},
    require: (dep) => {
      if (dep.indexOf('utils/config') >= 0) return { CONFIG: { BASE_URL: 'https://api.test' } };
      if (dep.indexOf('utils/request') >= 0) return { request: () => {}, createPollScheduler: () => ({ start() {}, stop() {} }) };
      if (dep.indexOf('utils/pages') >= 0) return PAGES_MOD;
      if (dep.indexOf('utils/order_stats') >= 0) return { fallbackSheets: () => 1 };
      if (dep.indexOf('utils/price_copy') >= 0) return { createPriceRulesGetter: () => () => ({}) };
      if (dep.indexOf('utils/avatar_crop') >= 0) return {};
      if (dep.indexOf('back_guard') >= 0) return { leave() { return false; } };
      return {};
    },
    Component: () => {},
    getApp: () => ({ globalData: { isDarkMode: false, themeMode: 'light' } }),
    wx: {
      getStorageSync: () => '', getWindowInfo: () => ({ windowWidth: 375, windowHeight: 667 }),
      getSystemInfoSync: () => ({ windowWidth: 375, windowHeight: 667 }),
    },
  });
  tmpSandbox.global = tmpSandbox;
  vm.createContext(tmpSandbox);
  vm.runInContext(ME_JS + '\n;globalThis.__n = (typeof _normalizeOrderRow === "function") ? _normalizeOrderRow : null;', tmpSandbox);
  const norm = tmpSandbox.__n({
    files: [
      { file_name: 'a.md', md_engine: 'browser' },
      { file_name: 'b.md', md_engine: 'auto' },
      { file_name: 'c.md', md_engine: '' },
      { file_name: 'd.pdf', md_engine: 'pandoc' },
    ],
  });
  check('F20 订单文件行：browser 显示「引擎：浏览器」，auto/空/非 md 不显示',
    norm.files[0].mdEngineText === '引擎：浏览器' &&
    norm.files[1].mdEngineText === '' &&
    norm.files[2].mdEngineText === '' &&
    norm.files[3].mdEngineText === '',
    JSON.stringify(norm.files.map((f) => f.mdEngineText)));
}

{
  // user-orders（管理员用户订单卡）
  const uo = loadComponentPage('pages/user-orders/user-orders.js');
  const page = uo.page;
  page.data.orders = [{
    id: 9, order_number: 'HN20261216-0009',
    files: [{ file_id: 'F40', file_name: '管理笔记.md', md_engine: 'browser', copies: 1, page_count: 2 }],
  }];
  page.onOpenOrderFileDetail({ currentTarget: { dataset: { id: 'F40', oid: 9, findex: 0 } } });
  const detailReq = uo.requests.filter((r) => String(r.url).indexOf('/api/file_detail/F40') >= 0)[0];
  check('F21 管理员用户订单：拉文件详情', !!detailReq);
  respond(detailReq, {
    success: true,
    file: {
      file_id: 'F40', original_name: '管理笔记.md', size: 1024, page_count: 2,
      has_preview: true, preview_url: '/api/file_preview/F40', preview_pages: 2,
      md_engine: 'auto', order_number: 'HN20261216-0009',
    },
  });
  check('F22 管理员用户订单卡详情：用订单行 md_engine=browser 拼预览与标签',
    page.data.fileDetail && page.data.fileDetail.mdEngine === 'browser' &&
    page.data.fileDetail.engineText === '引擎：浏览器' &&
    page.data.fileDetail.previewShots[0].url.indexOf('&engine=browser') > 0,
    page.data.fileDetail ? page.data.fileDetail.previewShots[0].url : 'no fileDetail');
  const infoReq2 = uo.requests.filter((r) => String(r.url).indexOf('/info?token=') >= 0).pop();
  check('F23 管理员用户订单详情 /info 带 engine=browser',
    !!infoReq2 && String(infoReq2.url).indexOf('/api/file_preview/F40/info?token=tok&engine=browser') >= 0,
    infoReq2 && infoReq2.url);
  respond(infoReq2, { success: true, pages: 3, rendered: 3, engine: 'browser', page_count: 3 });
  check('F24 管理员用户订单详情多页补片保留 engine（3 页）',
    page.data.fileDetail.previewShots.length === 3 &&
    page.data.fileDetail.previewShots.every((s) => s.url.indexOf('&engine=browser') > 0));
  page.onOpenMyFilePreview({ currentTarget: { dataset: { index: 0 } } });
  check('F25 管理员用户订单卡全屏用 z 档 + engine',
    page.data.pv.visible === true && page.data.pv.urls.length === 3 &&
    page.data.pv.urls.every((u) => u.indexOf('size=z') > 0 && u.indexOf('engine=browser') > 0),
    page.data.pv.urls[0]);

  // _normalizeOrderRow 模块级（user-orders）
  const tmp = Object.assign(makeBaseGlobals(), {
    setTimeout: () => 1, clearTimeout: () => {}, setInterval: () => 1, clearInterval: () => {},
    require: (dep) => {
      if (dep.indexOf('utils/config') >= 0) return { CONFIG: { BASE_URL: 'https://api.test' } };
      if (dep.indexOf('utils/request') >= 0) return { request: () => {}, createPollScheduler: () => ({ start() {}, stop() {} }) };
      if (dep.indexOf('utils/pages') >= 0) return PAGES_MOD;
      if (dep.indexOf('utils/order_stats') >= 0) return { fallbackSheets: () => 1 };
      if (dep.indexOf('utils/price_copy') >= 0) return { createPriceRulesGetter: () => () => ({}) };
      if (dep.indexOf('utils/file_detail_card') >= 0) return CARD;
      if (dep.indexOf('back_guard') >= 0) return { leave() { return false; } };
      return {};
    },
    Component: () => {},
    getApp: () => ({ globalData: { isDarkMode: false, themeMode: 'light' } }),
    wx: { getStorageSync: () => '', getWindowInfo: () => ({ windowWidth: 375, windowHeight: 667 }), getSystemInfoSync: () => ({ windowWidth: 375, windowHeight: 667 }) },
  });
  tmp.global = tmp;
  vm.createContext(tmp);
  vm.runInContext(UO_JS + '\n;globalThis.__n = (typeof _normalizeOrderRow === "function") ? _normalizeOrderRow : null;', tmp);
  const norm = tmp.__n({ files: [{ file_name: 'x.md', md_engine: 'pandoc' }, { file_name: 'y.md', md_engine: 'auto' }] });
  check('F26 管理员订单行：pandoc 显示「引擎：Pandoc」，auto 不显示',
    norm.files[0].mdEngineText === '引擎：Pandoc' && norm.files[1].mdEngineText === '');
}

/* ============================================================
   G/H. 下单前预览：md 两态 / 骨架 / 真图 / 全屏 / 离线回退 / 仅 fileId / 非 md 不变
   ============================================================ */
section('G/H. 下单前预览：排版效果/源码、全屏、离线回退、仅 fileId');

{
  const wxmlPreview = IDX_WXML.slice(IDX_WXML.indexOf('class="preview-mask'), IDX_WXML.indexOf('<template is="previewViewer"'));
  check('G1 模板：.md 顶部有「排版效果 / 源码」两态切换（仅 previewIsMd 渲染）',
    /<view wx:if="\{\{previewIsMd\}\}" class="preview-md-tabs">/.test(wxmlPreview) &&
    /data-mode="render">排版效果<\/view>/.test(wxmlPreview) &&
    /data-mode="source">源码<\/view>/.test(wxmlPreview));
  check('G2 模板：离线提示文案「本地打印工具离线，暂以源码预览」',
    /previewIsMd && previewOfflineHint/.test(wxmlPreview) &&
    IDX_JS.indexOf('本地打印工具离线，暂以源码预览') >= 0);
  check('G3 模板：排版效果是真图 swiper + 点击全屏 bindtap，骨架文案「正在生成排版预览…」',
    /<swiper class="md-preview-swiper"/.test(wxmlPreview) &&
    /bindtap="onOpenMdPreviewFull"/.test(wxmlPreview) &&
    /正在生成排版预览…/.test(wxmlPreview) &&
    /class="md-preview-skeleton"/.test(wxmlPreview));
  check('G4 模板：全屏层挂 preview_viewer 模板并接入返回键守卫',
    /<import src="\.\.\/me\/preview-viewer\.wxml" \/>/.test(IDX_WXML) &&
    /<template is="previewViewer" data="\{\{pv: pv\}\}" \/>/.test(IDX_WXML) &&
    /pv\.visible \|\| showPreview/.test(IDX_WXML) &&
    /flag: 'pv\.visible', close: 'onPvClose'/.test(IDX_JS));
  check('G5 wxss：骨架 shimmer / 真图淡入 / 多页 swiper / 深色样式齐全',
    /\.md-preview-skeleton-tip \{/.test(IDX_WXSS) &&
    /@keyframes mdPreviewShimmer/.test(IDX_WXSS) &&
    /\.md-preview-img \{[\s\S]*?transition:\s*opacity 220ms ease;/.test(IDX_WXSS) &&
    /\.md-preview-swiper \{[\s\S]*?height:\s*56vh;/.test(IDX_WXSS) &&
    /\.theme-dark \.preview-md-tabs \{/.test(IDX_WXSS));
  check('G6 index.wxss 引入 myfile-detail.wxss（全屏 .pv-* 样式与手势库共用一份）',
    IDX_WXSS.indexOf('@import "../me/myfile-detail.wxss";') === 0 &&
    /\.pv-mask\s*\{/.test(ME_WXSS));

  // 在线设备 + 已上传 + 预览未就绪：默认排版效果，骨架 → 轮询 preview_ready 自动切真图
  const sb = loadIndexPage({ readData: '# 标题\n正文内容' });
  const page = sb.__page;
  page.data.claimingDevices = [mkDevice({ client_id: 'devA', online: true, md_engines: ['auto', 'wkhtmltopdf', 'browser'] })];
  page.data.selectedDeviceId = 'devA';
  page.data.mdEngineAvail = { auto: true, wkhtmltopdf: true, browser: true, pandoc: false };
  page.data.selectedFiles = [
    mkIndexFile({
      _uid: 21, name: '说明.md', path: 'wxfile://tmp/d.md', fileId: 'F60',
      mdEngine: 'browser', previewReady: false, previewPages: 0,
      pageCount: 0, pageCountStatus: 'analyzing', size: 1024,
    }),
  ];
  page.onPreviewFile({ currentTarget: { dataset: { index: 0 } } });
  check('G7 在线+已上传的 .md 默认打开「排版效果」且显示骨架',
    page.data.showPreview === true && page.data.previewIsMd === true &&
    page.data.previewMode === 'render' && page.data.previewOfflineHint === '' &&
    page.data.previewMdReady === false && page.data.previewMdLoading === true,
    JSON.stringify({ mode: page.data.previewMode, ready: page.data.previewMdReady, hint: page.data.previewOfflineHint }));
  const pollReq = lastReq(sb);
  check('G8 打开未就绪 .md 会自动拉起带 md_engine 的轮询',
    String(pollReq.url).indexOf('/api/file_page/F60?md_engine=browser&target_client_id=devA') >= 0,
    pollReq.url);
  check('G9 排版效果默认不读本地源码（不触发 readFile）', sb.__readFiles.length === 0);
  respond(pollReq, {
    success: true, page_count: 3, verified: true, printer_online: true,
    preview_ready: false, preview_pages: 0, md_engine: 'browser',
  });
  check('G10 预览未就绪：仍停留在骨架（previewMdReady=false）',
    page.data.previewMdReady === false && page.data.previewMdLoading === true);
  const cb = Object.keys(sb.__timers.intervals).map((id) => sb.__timers.intervals[id])[0];
  cb();
  const pollReq2 = lastReq(sb);
  respond(pollReq2, {
    success: true, page_count: 3, verified: true, printer_online: true,
    preview_ready: true, preview_pages: 2, md_engine: 'browser',
  });
  check('G11 收到 preview_ready 后自动切真图：2 页 shots 带 p 档 + engine + webp',
    page.data.previewMdReady === true && page.data.previewMdLoading === false &&
    page.data.previewMdShots.length === 2 &&
    page.data.previewMdShots[0].url === 'https://example.test/api/file_preview/F60?token=tok&page=1&size=p&fmt=webp&engine=browser' &&
    page.data.previewMdShots[1].url.indexOf('page=2&size=p&fmt=webp&engine=browser') > 0 &&
    page.data.previewMdShots.every((s) => s.url.indexOf('&engine=browser') > 0),
    page.data.previewMdShots[0] && page.data.previewMdShots[0].url);
  check('G12 页数与预览写回文件（pageCount=3 / previewReady=true / previewPages=2）',
    page.data.selectedFiles[0].pageCount === 3 &&
    page.data.selectedFiles[0].previewReady === true &&
    page.data.selectedFiles[0].previewPages === 2);

  // 点击真图 → 全屏 z 档 1024，经 preview_viewer.js（双击放大/捏合/滑页由真实库里实现）
  page.onOpenMdPreviewFull({ currentTarget: { dataset: { index: 1, page: 2 } } });
  check('G13 点击真图全屏：z 档 1024 + engine + preview_viewer 打开且停在第 2 页',
    page.data.pv.visible === true && page.data.pv.count === 2 && page.data.pv.index === 1 &&
    page.data.pv.urls.length === 2 &&
    page.data.pv.urls[0] === 'https://example.test/api/file_preview/F60?token=tok&page=1&size=z&fmt=webp&engine=browser' &&
    page.data.pv.urls[1].indexOf('page=2&size=z&fmt=webp&engine=browser') > 0 &&
    page.data.pv.engine === 'browser',
    page.data.pv.urls[0]);
  // 全屏层手势确实走 preview_viewer.js：双击放大 2.5 倍
  page.onPvTouchStart({ touches: [{ clientX: 100, clientY: 200 }] });
  page.onPvTouchEnd({ touches: [], changedTouches: [{ clientX: 100, clientY: 200 }] });
  page.onPvTouchStart({ touches: [{ clientX: 100, clientY: 200 }] });
  page.onPvTouchEnd({ touches: [], changedTouches: [{ clientX: 100, clientY: 200 }] });
  check('G14 全屏手势走 preview_viewer.js（双击放大到 2.5 倍）',
    Math.abs(Number(page.data.pv.scale) - 2.5) < 0.01, 'scale=' + page.data.pv.scale);
  page.onPvImageError();
  check('G15 全屏 WebP → JPEG 回退保留 z 档与 engine',
    page.data.pv.fmt === 'jpeg' && page.data.pv.urls.every((u) => u.indexOf('size=z') > 0 && u.indexOf('fmt=jpeg') > 0 && u.indexOf('engine=browser') > 0));
  page.onPvClose();
  check('G16 关闭全屏层 pv.visible=false', page.data.pv.visible === false);

  // 切到「源码」：保留本地读取 + 20000 字截断
  sb.__readData = () => 'x'.repeat(20050);
  page.onPreviewMdMode({ currentTarget: { dataset: { mode: 'source' } } });
  check('G17 切到源码：本地 readFile 读取 md 文件，截断到 20000 字并标记',
    page.data.previewMode === 'source' && sb.__readFiles.length === 1 &&
    sb.__readFiles[0].filePath === 'wxfile://tmp/d.md' &&
    page.data.previewText.length === 20000 && page.data.previewTruncated === true,
    'len=' + (page.data.previewText || '').length);
  check('G18 源码态 WXML 仍复用原 scroll-view preview-body / preview-text 结构',
    /<scroll-view class="preview-body" scroll-y>/.test(wxmlPreview) &&
    /<text class="preview-text" user-select="true">\{\{previewText\}\}<\/text>/.test(wxmlPreview));
  // 切回排版效果：已有真图直接显示、不重新读源码
  const readBefore = sb.__readFiles.length;
  page.onPreviewMdMode({ currentTarget: { dataset: { mode: 'render' } } });
  check('G19 切回排版效果：复用已就绪真图（不重复读取源码）',
    page.data.previewMode === 'render' && page.data.previewMdReady === true &&
    page.data.previewMdShots.length === 2 && sb.__readFiles.length === readBefore);
  page.onClosePreview();
  check('G20 关闭预览层清空 md 预览状态与文本',
    page.data.showPreview === false && page.data.previewIsMd === false &&
    page.data.previewText === '' && page.data.previewMdShots.length === 0 &&
    page.data.previewMdReady === false);

  // 离线设备 → 源码 + 顶部提示
  const sbOff = loadIndexPage({ readData: '# 离线md' });
  const pOff = sbOff.__page;
  pOff.data.claimingDevices = [mkDevice({ client_id: 'devA', online: false, md_engines: ['auto', 'browser'] })];
  pOff.data.selectedDeviceId = 'devA';
  pOff.data.selectedFiles = [mkIndexFile({
    _uid: 31, name: '离线.md', path: 'wxfile://tmp/off.md', fileId: 'F61',
    mdEngine: 'auto', previewReady: true, previewPages: 2, size: 100,
  })];
  pOff.onPreviewFile({ currentTarget: { dataset: { index: 0 } } });
  check('G21 接单设备离线：顶部提示「本地打印工具离线，暂以源码预览」并自动展示源码',
    pOff.data.previewMode === 'source' &&
    pOff.data.previewOfflineHint === '本地打印工具离线，暂以源码预览' &&
    sbOff.__readFiles.length === 1 && pOff.data.previewText === '# 离线md',
    JSON.stringify({ mode: pOff.data.previewMode, hint: pOff.data.previewOfflineHint }));
  pOff.onPreviewMdMode({ currentTarget: { dataset: { mode: 'render' } } });
  check('G22 离线时点「排版效果」保持源码并 toast 同一提示',
    pOff.data.previewMode === 'source' &&
    sbOff.__toasts.indexOf('本地打印工具离线，暂以源码预览') >= 0);

  // 已上传但设备在线、文件未上传（无 fileId）→ 同样提示并自动源码
  const sbNoUp = loadIndexPage({ readData: '本地内容' });
  const pNoUp = sbNoUp.__page;
  pNoUp.data.claimingDevices = [mkDevice({ client_id: 'devA', online: true })];
  pNoUp.data.selectedDeviceId = 'devA';
  pNoUp.data.selectedFiles = [mkIndexFile({
    _uid: 32, name: '未上传.md', path: 'wxfile://tmp/n.md', fileId: null, mdEngine: 'auto', size: 10,
  })];
  pNoUp.onPreviewFile({ currentTarget: { dataset: { index: 0 } } });
  check('G23 未上传（无 fileId）：提示并自动源码',
    pNoUp.data.previewMode === 'source' &&
    pNoUp.data.previewOfflineHint === '本地打印工具离线，暂以源码预览' &&
    sbNoUp.__readFiles.length === 1 && pNoUp.data.previewText === '本地内容');

  // 仅 fileId 没有本地 path 的 .md（云端重印）：在线且已上传 → 允许打开排版效果（不再 toast 拦截）
  const sbCloud = loadIndexPage({ readData: '' });
  const pCloud = sbCloud.__page;
  pCloud.data.claimingDevices = [mkDevice({ client_id: 'devA', online: true })];
  pCloud.data.selectedDeviceId = 'devA';
  pCloud.data.selectedFiles = [mkIndexFile({
    _uid: 33, name: '云端笔记.md', path: '', fileId: 'F63', mdEngine: 'pandoc',
    previewReady: true, previewPages: 2, pageCount: 2, pageCountStatus: 'confirmed', size: 100,
  })];
  pCloud.onPreviewFile({ currentTarget: { dataset: { index: 0 } } });
  check('H1 仅有 fileId（无本地 path）的 .md 允许预览并默认排版效果（不 toast 拦截）',
    pCloud.data.showPreview === true && pCloud.data.previewMode === 'render' &&
    pCloud.data.previewMdReady === true && pCloud.data.previewMdShots.length === 2 &&
    pCloud.data.previewMdShots[0].url.indexOf('&engine=pandoc') > 0 &&
    sbCloud.__toasts.length === 0 && sbCloud.__readFiles.length === 0,
    JSON.stringify({ show: pCloud.data.showPreview, mode: pCloud.data.previewMode, toasts: sbCloud.__toasts }));
  // 但缺 path 且缺 fileId 的 md 仍拦截
  pCloud.onClosePreview();
  pCloud.data.selectedFiles = [mkIndexFile({ _uid: 34, name: '失效.md', path: '', fileId: null, isMd: true })];
  pCloud.onPreviewFile({ currentTarget: { dataset: { index: 0 } } });
  check('H2 md 既无 path 也无 fileId：仍 toast 已失效，不打开预览',
    pCloud.data.showPreview === false && sbCloud.__toasts.indexOf('文件已失效，请重新选择') >= 0);

  // 非 md（txt/csv）保持原行为：在线也不出现两态/骨架，直接读源码
  const sbTxt = loadIndexPage({ readData: 'a,b\n1,2' });
  const pTxt = sbTxt.__page;
  pTxt.data.claimingDevices = [mkDevice({ client_id: 'devA', online: true })];
  pTxt.data.selectedDeviceId = 'devA';
  pTxt.data.selectedFiles = [mkIndexFile({
    _uid: 35, name: '清单.csv', path: 'wxfile://tmp/list.csv', fileId: 'F65',
    isMd: false, mdEngine: 'auto', size: 10, previewReady: true, previewPages: 6,
  })];
  pTxt.onPreviewFile({ currentTarget: { dataset: { index: 0 } } });
  check('H3 非 md（csv）保持原行为：无 md 两态/骨架，直接读取文本预览',
    pTxt.data.showPreview === true && pTxt.data.previewIsMd === false &&
    pTxt.data.previewOfflineHint === '' && sbTxt.__readFiles.length === 1 &&
    pTxt.data.previewText === 'a,b\n1,2');
  // 模板：非 md 不渲染 tabs/hint/排版效果
  check('H4 WXML：两态 tabs / 离线提示 / 排版效果区全部以 previewIsMd/previewMode 为闸门',
    /wx:if="\{\{previewIsMd\}\}" class="preview-md-tabs"/.test(wxmlPreview) &&
    /wx:if="\{\{previewIsMd && previewOfflineHint\}\}"/.test(wxmlPreview) &&
    /<block wx:if="\{\{!previewIsMd \|\| previewMode === 'source'\}\}">/.test(wxmlPreview) &&
    /wx:elif="\{\{previewMode === 'render'\}\}"/.test(wxmlPreview));

  // H5 md 页数轮询离线判定（静态+动态已由 B14 覆盖）：老类型仍保留
  check('H5 轮询 needLocal 包含 md 且保留原有 doc/xls/wps/rtf 类型',
    /fext === 'wps' \|\| fext === 'et' \|\| fext === 'rtf'\s*\n?\s*\|\| fext === 'md'/.test(IDX_JS),
    'needLocal 片段未命中');
}

/* ============================================================
   汇总
   ============================================================ */
console.log('\n' + '='.repeat(52));
console.log('移动端 Markdown 引擎与渲染预览验收: ' + (failures === 0 ? '全部通过 ✅' : `存在 ${failures} 项失败 ❌`) +
  `（PASS ${passes} / FAIL ${failures}）`);
process.exit(failures ? 1 : 0);
