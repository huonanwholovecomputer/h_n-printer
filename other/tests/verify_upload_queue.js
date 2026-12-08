/* eslint-disable */
/**
 * 上传队列验收（小程序）：同时最多 2 条上传，其余排队
 *
 * 现场（2026-12-08）：闫承翰一次选 4~5 个 2.5~3.5 MB 的 Word，小程序把**全部文件同时**发出去。
 * 弱网下带宽被切成 5 份 ⇒ 单条跑满客户端超时；5 条并发连接还顶到边缘的每 IP 连接数（429）。
 * 现在改成队列：同一时刻只有 UPLOAD_CONCURRENCY（=2）条在传，其余卡片显示「等待上传…」。
 *
 * 本脚本钉住的四条（都属于"错了会静默卡死/放开并发"的地方）：
 *  ① 并发上限真的生效：一次选 5 个文件只发 2 条 wx.uploadFile；
 *  ② 名额**恰好**释放一次：success 里 stopFileUploadTimer 与 task.complete 都会来让名额，
 *     若不幂等就会多放一条 ⇒ 实际并发变成 3~4 条（本脚本用"挂起条数"能直接抓到）；
 *  ③ 任意结局都要放行：success / fail / 删除在传文件（abort）都必须把下一个顶上来，
 *     否则卡片永远停在「等待上传…」，用户以为程序卡了；
 *  ④ wxml 必须有排队态文案（否则排队期间显示"上传中… 0%"＝看起来卡在 0%）。
 *
 * 用真实 pages/index/index.js + 桩 wx 驱动，不复制一份队列实现。
 * 用法：node tests/verify_upload_queue.js
 */
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const REPO = path.resolve(__dirname, '..', '..');
const MP_DIR = path.join(REPO, 'mobile_apps', 'h_n_print');
const MP_JS = path.join(MP_DIR, 'pages', 'index', 'index.js');
const MP_WXML = path.join(MP_DIR, 'pages', 'index', 'index.wxml');

// utils/pages.js 必须真的装进来（index.js require 它；假导出会让本脚本假红/假绿）
const __PAGES_EXPORTS = (() => {
  const src = fs.readFileSync(path.join(MP_DIR, 'utils', 'pages.js'), 'utf8');
  const m = { exports: {} };
  new Function('module', 'exports', src)(m, m.exports);
  if (typeof m.exports.countPagesInRange !== 'function') {
    throw new Error('utils/pages.js 未导出 countPagesInRange');
  }
  return m.exports;
})();

let failures = 0;
function check(name, cond, detail) {
  if (!cond) failures++;
  console.log(`[${cond ? 'PASS' : 'FAIL'}] ${name}` + (detail ? `  -- ${detail}` : ''));
}
function section(t) { console.log('\n================ ' + t + ' ================'); }

function setByPath(obj, key, val) {
  const m = key.match(/^([A-Za-z0-9_$]+)((\[\d+\]|\.[A-Za-z0-9_$]+)*)$/);
  if (!m) { obj[key] = val; return; }
  const parts = m[2].match(/\[\d+\]|\.[A-Za-z0-9_$]+/g) || [];
  if (!parts.length) { obj[m[1]] = val; return; }
  let cur = obj[m[1]];
  if (cur === undefined || cur === null) { obj[m[1]] = cur = {}; }
  for (let i = 0; i < parts.length; i++) {
    const p = parts[i];
    const isLast = i === parts.length - 1;
    const k = p[0] === '[' ? Number(p.slice(1, -1)) : p.slice(1);
    if (isLast) { cur[k] = val; return; }
    cur = cur[k];
    if (cur === undefined || cur === null) throw new Error('bad path ' + key);
  }
}

/** 加载真实 index.js；wx.uploadFile 换成一个可手动结算的桩。 */
function loadPage() {
  const src = fs.readFileSync(MP_JS, 'utf8');
  let pageConfig = null;
  const picked = [];
  const tasks = [];          // [{ opts, path, aborted, settled }]
  const toasts = [];
  const sandbox = {
    console: { log() {}, warn: console.warn, error: console.error },
    JSON, Math, Date, Object, Array, String, Number, Boolean, Error, Promise, Set, Map,
    parseInt, parseFloat, isNaN,
    setTimeout, clearTimeout, setInterval, clearInterval,
    require: (p) => {
      if (p.indexOf('utils/pages') >= 0) return __PAGES_EXPORTS;
      if (p.indexOf('utils/config') >= 0) return { CONFIG: { BASE_URL: 'https://example.test' } };
      if (p.indexOf('utils/request') >= 0) return { request: () => {}, createPollScheduler: () => ({}) };
      if (p.indexOf('back_guard') >= 0) return { leave() { return false; }, closeTopLayer() { return false; } };
      throw new Error('unexpected require: ' + p);
    },
    Page: (cfg) => { pageConfig = cfg; },
    Component: (cfg) => { pageConfig = cfg; },
    getApp: () => ({ globalData: { isDarkMode: false, themeMode: 'light' } }),
    wx: {
      getStorageSync: () => 'tok', setStorageSync() {}, removeStorageSync() {},
      setBackgroundColor() {}, switchTab() {}, showLoading() {}, hideLoading() {},
      showToast: (o) => { toasts.push(o && o.title); },
      getWindowInfo: () => ({ windowWidth: 375, windowHeight: 800 }),
      getSystemInfoSync: () => ({ windowWidth: 375, windowHeight: 800, platform: 'devtools' }),
      createSelectorQuery: () => ({
        select: () => ({ boundingClientRect() { return this; }, scrollOffset() { return this; } }),
        selectAll: () => ({ boundingClientRect() { return this; } }),
        in: function () { return this; }, exec(cb) { cb && cb([[], null, { scrollTop: 0 }]); },
      }),
      nextTick: (fn) => setTimeout(fn, 0),
      chooseMessageFile: (o) => {
        if (picked.length && o && o.success) o.success({ tempFiles: picked.slice() });
        if (o && o.complete) o.complete();
      },
      uploadFile: (opts) => {
        const t = { opts, path: opts.filePath, aborted: false, settled: false, progressCb: null };
        tasks.push(t);
        const task = {
          abort() {
            t.aborted = true;
            t.settled = true;
            // 真机 abort 的时序：先 fail（errMsg uploadFile:fail abort），再 complete
            if (opts.fail) opts.fail({ errMsg: 'uploadFile:fail abort' });
            if (opts.complete) opts.complete();
          },
          onProgressUpdate(cb) { t.progressCb = cb; },
        };
        return task;
      },
    },
  };
  sandbox.global = sandbox;
  sandbox.globalThis = sandbox;
  vm.createContext(sandbox);
  vm.runInContext(src, sandbox, { filename: 'index.js' });

  const page = Object.assign({}, pageConfig, pageConfig.methods);
  page.data = JSON.parse(JSON.stringify(pageConfig.data || {}));
  page.setData = function (patch, cb) {
    Object.keys(patch || {}).forEach(k => setByPath(this.data, k, patch[k]));
    if (cb) cb();
  };
  page._scheduleMeasure = () => {};
  page.getTabBar = () => null;
  page._uploadTimers = {};
  page._uploadQueue = [];
  page._uploadActive = 0;
  page._pollTimers = {};
  page._fileUidSeq = 0;
  page.data.userRole = 'admin';
  sandbox.__pick = (files) => { picked.length = 0; files.forEach(f => picked.push(f)); };
  return { page, sandbox, tasks, toasts };
}

/** 结算一条上传：成功（返回 file_id + 页数）。 */
function succeed(t, id) {
  if (!t || t.settled) return;
  t.settled = true;
  t.opts.success({ statusCode: 200, data: JSON.stringify({ file_id: id || 'fid', page_count: 3 }) });
  if (t.opts.complete) t.opts.complete();
}
/** 结算一条上传：失败（默认按超时）。 */
function fail(t, errMsg) {
  if (!t || t.settled) return;
  t.settled = true;
  t.opts.fail({ errMsg: errMsg || 'uploadFile:fail timeout' });
  if (t.opts.complete) t.opts.complete();
}

const running = (tasks) => tasks.filter(t => !t.settled && !t.aborted).length;
const queuedNames = (page) => page.data.selectedFiles.filter(f => f.queued).map(f => f.name);

(async () => {
  /* ---------------- 静态：上限常量与排队态文案 ---------------- */
  section('静态：并发上限 2 + wxml 排队态');
  const jsSrc = fs.readFileSync(MP_JS, 'utf8');
  const wxml = fs.readFileSync(MP_WXML, 'utf8');
  const m = jsSrc.match(/const\s+UPLOAD_CONCURRENCY\s*=\s*(\d+)/);
  check('UPLOAD_CONCURRENCY = 2', !!m && Number(m[1]) === 2, m ? m[1] : '未找到常量');
  check('启动时初始化队列与在传计数',
        /this\._uploadQueue\s*=\s*\[\]/.test(jsSrc) && /this\._uploadActive\s*=\s*0/.test(jsSrc));
  check('wxml 有「等待上传…」排队态（否则排队时显示 0% 像卡住）',
        /item\.queued\s*\?\s*'等待上传…'\s*:\s*'上传中…'/.test(wxml));

  /* ---------------- 5 个文件：只起 2 条 ---------------- */
  section('一次选 5 个文件 ⇒ 只发 2 条 wx.uploadFile');
  const { page, sandbox, tasks, toasts } = loadPage();
  sandbox.__pick([
    { name: 'A.docx', size: 2848680, path: '/tmp/A.docx' },
    { name: 'B.docx', size: 2476542, path: '/tmp/B.docx' },
    { name: 'C.docx', size: 3496972, path: '/tmp/C.docx' },
    { name: 'D.docx', size: 884414, path: '/tmp/D.docx' },
    { name: 'E.docx', size: 521307, path: '/tmp/E.docx' },
  ]);
  page.onChooseFile();
  check('5 张卡片都进了列表', page.data.selectedFiles.length === 5,
        String(page.data.selectedFiles.length));
  check('只发出 2 条上传（其余排队）', tasks.length === 2, `tasks=${tasks.length}`);
  check('在传计数 = 2', page._uploadActive === 2, String(page._uploadActive));
  check('排队的 3 个卡片 queued=true、且在传的 2 个 queued=false',
        queuedNames(page).length === 3 && page.data.selectedFiles.filter(f => !f.queued).length === 2,
        '排队=' + JSON.stringify(queuedNames(page)));
  check('排队卡片仍在 uploading=true（提交按钮据此挡住）',
        page.data.selectedFiles.every(f => f.uploading));
  check('前两条就是队列里的前两个文件（FIFO）',
        tasks[0].path === '/tmp/A.docx' && tasks[1].path === '/tmp/B.docx',
        tasks.map(t => t.path).join(','));

  /* ---------------- success：名额恰好让一次 ---------------- */
  section('第 1 条成功 ⇒ 顶上来正好 1 条（名额幂等）');
  succeed(tasks[0], 'fid-A');
  check('多发出且仅多发出 1 条', tasks.length === 3, `tasks=${tasks.length}`);
  check('在传计数仍是 2（没被 complete 二次放行）', page._uploadActive === 2,
        String(page._uploadActive));
  check('新起来的是第 3 个文件 C', tasks[2].path === '/tmp/C.docx', tasks[2].path);
  check('A 卡片已落定（fileId 写入、不再 uploading/queued）',
        page.data.selectedFiles[0].fileId === 'fid-A'
        && !page.data.selectedFiles[0].uploading
        && !page.data.selectedFiles[0].queued,
        JSON.stringify({ id: page.data.selectedFiles[0].fileId,
                         up: page.data.selectedFiles[0].uploading }));

  /* ---------------- fail：一样要放行 ---------------- */
  section('第 2 条超时失败 ⇒ 顶上来第 4 个，且卡片可重试');
  fail(tasks[1], 'uploadFile:fail timeout');
  check('发出第 4 条（B 失败也放行）', tasks.length === 4, `tasks=${tasks.length}`);
  check('在传计数仍是 2', page._uploadActive === 2, String(page._uploadActive));
  check('B 卡片标 failed、uploading=false',
        page.data.selectedFiles[1].failed === true
        && page.data.selectedFiles[1].uploading === false);
  check('B 的超时给了可读提示', toasts.some(t => /上传超时/.test(String(t))),
        JSON.stringify(toasts));

  /* ---------------- 删除在传文件：abort 也要放行 ---------------- */
  section('删除一个"正在传"的文件 ⇒ abort 后顶上来第 5 个');
  const before = tasks.length;
  const busyIdx = page.data.selectedFiles.findIndex(f => f.uploading && !f.queued);
  page.onRemoveFile({ currentTarget: { dataset: { index: busyIdx } } });
  check('删掉的是在传的那张（' + busyIdx + '）', busyIdx >= 0, String(busyIdx));
  check('发出第 5 条（删除在传文件也要放行）', tasks.length === before + 1,
        `${before} → ${tasks.length}`);
  check('在传计数仍是 2', page._uploadActive === 2, String(page._uploadActive));
  await new Promise(r => setTimeout(r, 700));   // 等退场动画把卡片真正移出列表

  /* ---------------- 全部跑完：计数归零 ---------------- */
  section('全部结算完 ⇒ 队列空、在传 0、没有卡片停在 uploading');
  let guard = 0;
  while (tasks.some(t => !t.settled) && guard++ < 50) {
    const t = tasks.find(x => !x.settled);
    succeed(t, 'fid-' + guard);
  }
  check('队列已空', page._uploadQueue.length === 0, String(page._uploadQueue.length));
  check('在传计数归零', page._uploadActive === 0, String(page._uploadActive));
  const alive = page.data.selectedFiles.filter(f => !f.removing);
  check('没有卡片停在 uploading/queued',
        alive.every(f => !f.uploading && !f.queued),
        JSON.stringify(alive.map(f => `${f.name}:${f.uploading}/${f.queued}`)));

  /* ---------------- 重试：失败卡片重新排队 ---------------- */
  section('失败卡片点「重试」⇒ 重新入队并立即开传');
  const { page: p2, sandbox: s2, tasks: t2 } = loadPage();
  s2.__pick([{ name: 'X.docx', size: 2848680, path: '/tmp/X.docx' }]);
  p2.onChooseFile();
  fail(t2[0], 'uploadFile:fail timeout');
  check('失败后没有在传', p2._uploadActive === 0, String(p2._uploadActive));
  p2.onRetryUpload({ currentTarget: { dataset: { index: 0 } } });
  check('重试立刻发出新的一条', t2.length === 2, `tasks=${t2.length}`);
  check('重试那条在传计数 = 1', p2._uploadActive === 1, String(p2._uploadActive));
  succeed(t2[1], 'fid-X');
  check('重试成功后计数归零、卡片带 fileId',
        p2._uploadActive === 0 && p2.data.selectedFiles[0].fileId === 'fid-X',
        JSON.stringify({ a: p2._uploadActive, id: p2.data.selectedFiles[0].fileId }));

  console.log('\n========================================================');
  console.log(failures ? `上传队列验收: ${failures} 项失败 ❌` : '上传队列验收: 全部通过 ✅');
  process.exit(failures ? 1 : 0);
})().catch((e) => {
  console.error('脚本异常:', e);
  process.exit(2);
});
