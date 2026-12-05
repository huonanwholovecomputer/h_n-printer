#!/usr/bin/env node
/* verify_mobile_fonts_page.mjs — 云端字体库「移动端只读页」（P2）结构 + 行为验收
 *
 * 纯 Node（fs/path/vm），不需要浏览器、不需要打包、不联网。退出码 0 = 全绿。
 *
 * 判据口味（other/tests/判据写法约定.md）：
 *   - 结构事实：页面四件套 / 容器 / 路由注册 / 脚本引用 / 端点字面量 / 禁止下载的调用面；
 *   - 行为事实：把两端的纯函数（统计文案、状态映射、筛选）真跑一遍看输出，而不是 grep 中文文案；
 *   - 末尾变异自证：把输入故意改坏，同一 audit() 必须变红 —— 判据必须证明自己会红。
 */

import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const REPO = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const MINI = path.join(REPO, 'mobile_apps', 'h_n_print');
const APP = path.join(REPO, 'mobile_apps', 'android_app', 'www');

const MINI_FONT_DIR = path.join(MINI, 'pages', 'fonts');
const MINI_PAGE_FILES = ['fonts.js', 'fonts.wxml', 'fonts.wxss', 'fonts.json'];

const P = {
  miniJs: path.join(MINI_FONT_DIR, 'fonts.js'),
  miniWxml: path.join(MINI_FONT_DIR, 'fonts.wxml'),
  miniWxss: path.join(MINI_FONT_DIR, 'fonts.wxss'),
  miniJson: path.join(MINI_FONT_DIR, 'fonts.json'),
  appJson: path.join(MINI, 'app.json'),
  meWxml: path.join(MINI, 'pages', 'me', 'me.wxml'),
  meJs: path.join(MINI, 'pages', 'me', 'me.js'),
  aIndex: path.join(APP, 'index.html'),
  aFonts: path.join(APP, 'fonts.js'),
  aApp: path.join(APP, 'app.js'),
  aCss: path.join(APP, 'styles.css'),
};

const ENDPOINT = '/api/fonts/public';
const MINI_ROUTE = 'pages/fonts/fonts';
const TAG_CLASSES = ['tag-ok', 'tag-subset', 'tag-mismatch'];
const STATUSES = ['ok', 'subset', 'mismatch'];

/* 只读页绝不允许出现下载/保存字体文件的调用面。注意 download_count / downloadsText
   是**统计字段**，不是下载动作，所以这里只钉真正的下载 API 与 <a download>。 */
const FORBIDDEN_DOWNLOAD = [
  { re: /wx\.downloadFile/, why: '小程序下载字体' },
  { re: /wx\.saveFile/, why: '小程序保存字体' },
  { re: /\.download\s*=/, why: '给 <a> 挂 download' },
  { re: /<a\b[^>]*\bdownload\b/i, why: '<a download> 链接' },
  { re: /downloadFile\s*\(/, why: '调用下载封装' },
];

function readText(p) {
  try {
    return fs.readFileSync(p, 'utf8');
  } catch (e) {
    return '';
  }
}

/* ───────────── 沙箱：把两端脚本真加载一遍（Component / DOM 均打桩） ───────────── */

function fakeElement(id) {
  const el = {
    id,
    innerHTML: '',
    textContent: '',
    value: '',
    style: {},
    dataset: {},
    _wired: false,
    classList: { toggle() {}, add() {}, remove() {}, contains() { return false; } },
    addEventListener() {},
    querySelectorAll() { return []; },
    closest() { return null; },
  };
  return el;
}

function fakeDocument() {
  const els = new Map();
  return {
    els,
    getElementById(id) {
      if (!els.has(id)) els.set(id, fakeElement(id));
      return els.get(id);
    },
    querySelectorAll() { return []; },
    createElement() { return fakeElement('__created__'); },
  };
}

/** 小程序页面：Component({...}) 打桩并捕获配置，最大程度还原 wx 环境 */
function loadMini(src) {
  const captured = { opts: null };
  const sandbox = {
    console: { log() {}, warn() {}, error() {} },
    wx: {
      getStorageSync() { return false; },
      setStorageSync() {},
      showToast() {},
      navigateTo() {},
      navigateBack() {},
    },
    getApp() { return { globalData: { isDarkMode: false } }; },
    Component(opts) { captured.opts = opts; return opts; },
    require(p) {
      if (String(p).indexOf('request') >= 0) {
        return { request() {}, createPollScheduler() { return {}; }, POLL_BACKOFF_FACTOR: 2, POLL_BACKOFF_MAX_MS: 1000 };
      }
      return { CONFIG: { BASE_URL: 'https://example.invalid' } };
    },
  };
  const ctx = vm.createContext(sandbox);
  new vm.Script(src, { filename: 'mini/pages/fonts/fonts.js' }).runInContext(ctx);
  return { ctx, component: captured.opts };
}

/** Android 页面：全局函数式脚本，DOM 用假元素 */
function loadAndroid(src) {
  const doc = fakeDocument();
  const sandbox = {
    console: { log() {}, warn() {}, error() {} },
    document: doc,
    esc(s) { return String(s == null ? '' : s); },
    escHtml(s) { return String(s == null ? '' : s); },
    showView() {},
    hideView() {},
    measureAll() {},
    api: async () => ({ status: 500, data: null }),
  };
  const ctx = vm.createContext(sandbox);
  new vm.Script(src, { filename: 'www/fonts.js' }).runInContext(ctx);
  return { ctx, doc };
}

function safe(fn) {
  try {
    return { ok: true, value: fn() };
  } catch (e) {
    return { ok: false, error: String((e && e.message) || e).slice(0, 120) };
  }
}

/* 让「统计 / 状态映射 / 筛选」在沙箱里真跑：返回可读结果 */
function behaviorProbe(res) {
  const out = {};
  const mini = safe(() => loadMini(res.mini.js));
  const andro = safe(() => loadAndroid(res.aFonts));
  out.miniLoaded = mini.ok;
  out.miniLoadError = mini.error || '';
  out.androLoaded = andro.ok;
  out.androLoadError = andro.error || '';

  const counts = { fonts: 3, downloads: 10, total_bytes: 5 * 1024 * 1024 };

  if (mini.ok && mini.value.component) {
    out.miniComponent = mini.value.component;
    out.miniStats = safe(() => vm.runInContext(
      'statsTextOf(' + JSON.stringify(counts) + ', [])', mini.value.ctx)).value;
    out.miniTags = safe(() => STATUSES.map((st) => vm.runInContext(
      'decorate(' + JSON.stringify({ status: st, family: 'Probe' }) + ').statusCls',
      mini.value.ctx))).value;
    // 筛选：真调 _applyFilter（setData 打桩合并进 data）
    out.miniFilter = safe(() => {
      const cfg = mini.value.component;
      const fake = {
        _all: [
          vm.runInContext('decorate(' + JSON.stringify({ id: 1, family: 'Alpha Grotesk', status: 'ok' }) + ')', mini.value.ctx),
          vm.runInContext('decorate(' + JSON.stringify({ id: 2, family: 'Beta Serif', status: 'subset', aliases: ['贝塔'] }) + ')', mini.value.ctx),
        ],
        data: JSON.parse(JSON.stringify(cfg.data)),
        setData(o) { Object.assign(this.data, o); },
        _scheduleMeasure() {},
      };
      const run = (keyword, status) => {
        fake.data.keyword = keyword;
        fake.data.statusFilter = status;
        cfg.methods._applyFilter.call(fake);
        return fake.data.visible.length;
      };
      return {
        all: run('', 'all'),
        onlySubset: run('', 'subset'),
        byAlias: run('贝塔', 'all'),
        byFamily: run('beta', 'all'),
        noMatch: run('zzzz', 'all'),
        emptyTitleWhenNoMatch: fake.data.emptyTitle,
      };
    }).value;
  }

  if (andro.ok) {
    out.androStats = safe(() => vm.runInContext(
      'fontsStatsText(' + JSON.stringify(counts) + ', [])', andro.value.ctx)).value;
    out.androTags = safe(() => STATUSES.map((st) => vm.runInContext(
      'decorateFont(' + JSON.stringify({ status: st, family: 'Probe' }) + ').statusCls',
      andro.value.ctx))).value;
    out.androFilter = safe(() => vm.runInContext(`
      fontsState.all = [
        decorateFont({ id: 1, family: 'Alpha Grotesk', status: 'ok', size: 1048576, download_count: 2 }),
        decorateFont({ id: 2, family: 'Beta Serif', status: 'subset', aliases: ['贝塔'], size: 5242880, download_count: 7 })
      ];
      function probe(keyword, status) {
        fontsState.keyword = keyword;
        fontsState.status = status;
        applyFontsFilter();
        return fontsState.visible.length;
      }
      ({ all: probe('', 'all'), onlySubset: probe('', 'subset'), byAlias: probe('贝塔', 'all'),
         byFamily: probe('beta', 'all'), noMatch: probe('zzzz', 'all'),
         emptyTitleWhenNoMatch: (renderFonts(), (document.getElementById('fontsList').innerHTML.indexOf('fonts-empty') >= 0)),
         html: (fontsState.keyword = '', fontsState.status = 'all', applyFontsFilter(),
                document.getElementById('fontsList').innerHTML) })
    `, andro.value.ctx)).value;
  }

  return out;
}

function probeOf(p, key, fallback) {
  return (p && p[key] !== undefined) ? p[key] : fallback;
}

/* ───────────── 核心判据（纯函数：输入是已读好的文本 + 存在性，方便变异自证） ───────────── */

function audit(res) {
  const out = [];
  const add = (name, ok, detail) => out.push({ name, ok: !!ok, detail: detail || '' });
  const has = (s) => typeof s === 'string' && s.length > 0;
  const text = (s) => (typeof s === 'string' ? s : '');
  const probe = res.probe || behaviorProbe(res);

  /* 1) 小程序页面四件套 */
  for (const f of MINI_PAGE_FILES) {
    add('小程序页面文件存在：' + f, !!(res.exists && res.exists.has(f)), '');
  }
  add('小程序 fonts.js 非空', text(res.mini.js).length > 200, `${text(res.mini.js).length} chars`);
  add('小程序 fonts.wxml 非空', text(res.mini.wxml).length > 200, `${text(res.mini.wxml).length} chars`);
  add('小程序 fonts.wxss 非空', text(res.mini.wxss).length > 200, `${text(res.mini.wxss).length} chars`);
  // 2026-12-05 现场：本页漏了 .container（其他页面各自在 wxss 里定义），搜索框/卡片全部贴边。
  const miniContainer = /\.container\s*\{([^}]*)\}/.exec(text(res.mini.wxss));
  add('小程序 fonts.wxss 定义了 .container 且左右留 32rpx 页面边距',
    !!miniContainer && /padding\s*:[^;]*32rpx/.test(miniContainer[1]),
    miniContainer ? miniContainer[1].replace(/\s+/g, ' ').trim().slice(0, 80) : '缺少 .container');

  /* 2) fonts.json 是合法 JSON 且挂了 navigation-bar（与其它二级页一致） */
  let miniJson = null;
  try {
    miniJson = JSON.parse(text(res.mini.json));
  } catch (e) {
    miniJson = null;
  }
  add('小程序 fonts.json 可解析', !!miniJson, miniJson ? '' : 'JSON.parse 失败');
  add('小程序 fonts.json 使用 navigation-bar 组件',
    !!miniJson && !!miniJson.usingComponents && String(miniJson.usingComponents['navigation-bar'] || '').length > 0,
    miniJson ? JSON.stringify(miniJson.usingComponents || {}) : '无 usingComponents');

  /* 3) app.json 注册 pages/fonts/fonts */
  let appJson = null;
  try {
    appJson = JSON.parse(text(res.appJson));
  } catch (e) {
    appJson = null;
  }
  const pages = (appJson && Array.isArray(appJson.pages)) ? appJson.pages : [];
  add('app.json 可解析且含 pages 数组', !!appJson && pages.length > 0, appJson ? `pages=${pages.length}` : 'JSON.parse 失败');
  add('app.json 注册了 ' + MINI_ROUTE, pages.indexOf(MINI_ROUTE) >= 0, pages.indexOf(MINI_ROUTE) >= 0 ? '' : pages.join(','));

  /* 4) 「我」页入口：WXML 有 bindtap，JS 有方法且导航到该路由 */
  const meWxml = text(res.meWxml);
  add('「我」页 WXML 有字体库入口 bindtap', /bindtap\s*=\s*"onOpenFontsPage"/.test(meWxml), '');
  add('「我」页入口行复用 .myfiles-entry 样式类', /class="myfiles-entry"[^>]*bindtap="onOpenFontsPage"/.test(meWxml), '');

  const meJs = text(res.meJs);
  add('「我」页 JS 定义了 onOpenFontsPage', /onOpenFontsPage\s*\(\s*\)\s*\{/.test(meJs), '');
  add('「我」页导航目标是 /pages/fonts/fonts',
    meJs.indexOf("'/pages/fonts/fonts'") >= 0 || meJs.indexOf('"/pages/fonts/fonts"') >= 0, '');
  add('「我」页走带返回标记的 _navigateWithAnimation',
    /_navigateWithAnimation\(\s*'\/pages\/fonts\/fonts'\s*\)/.test(meJs), '');

  /* 5) 两端 JS 语法（编译一次，确保 vm 层面的解析没问题） */
  const syntaxOk = (src, name) => {
    try {
      new vm.Script(src, { filename: name });
      return true;
    } catch (e) {
      return false;
    }
  };
  const miniJs = text(res.mini.js);
  const aFonts = text(res.aFonts);
  add('小程序 fonts.js 语法可编译', has(miniJs) && syntaxOk(miniJs, 'fonts.js'), 'vm.Script');
  add('Android fonts.js 语法可编译', has(aFonts) && syntaxOk(aFonts, 'www/fonts.js'), 'vm.Script');

  /* 6) 沙箱加载（真执行一遍顶层代码；小程序侧 Component 打桩） */
  add('小程序 fonts.js 可在沙箱加载', probeOf(probe, 'miniLoaded', false) === true, probeOf(probe, 'miniLoadError', ''));
  add('Android fonts.js 可在沙箱加载', probeOf(probe, 'androLoaded', false) === true, probeOf(probe, 'androLoadError', ''));
  add('小程序 Component 配置含 _applyFilter 方法',
    !!(probe && probe.miniComponent && probe.miniComponent.methods && typeof probe.miniComponent.methods._applyFilter === 'function'), '');

  /* 7) 端点字面量（机器契约常量） —— 两端都必须直连公开端点 */
  add('小程序字体页请求 ' + ENDPOINT, miniJs.indexOf(ENDPOINT) >= 0, '');
  add('Android 字体页请求 ' + ENDPOINT, aFonts.indexOf(ENDPOINT) >= 0, '');

  /* 8) 统计文案：真跑函数，读的是 counts.fonts / counts.downloads / counts.total_bytes */
  const wantStats = (s) => typeof s === 'string' && s.indexOf('3') >= 0 && s.indexOf('10') >= 0 && s.indexOf('5.0 MB') >= 0;
  add('小程序统计文案读出 3 个字体 / 10 次 / 5.0 MB', wantStats(probeOf(probe, 'miniStats', '')), String(probeOf(probe, 'miniStats', '')));
  add('Android 统计文案读出 3 个字体 / 10 次 / 5.0 MB', wantStats(probeOf(probe, 'androStats', '')), String(probeOf(probe, 'androStats', '')));

  /* 9) 状态码映射：ok/subset/mismatch → tag-ok/tag-subset/tag-mismatch（真跑 decorate） */
  const tagsOk = (arr) => Array.isArray(arr) && arr.length === 3 && arr.every((v, i) => v === TAG_CLASSES[i]);
  add('小程序 状态映射 ok/subset/mismatch → 三枚徽标类', tagsOk(probeOf(probe, 'miniTags', null)), JSON.stringify(probeOf(probe, 'miniTags', null)));
  add('Android 状态映射 ok/subset/mismatch → 三枚徽标类', tagsOk(probeOf(probe, 'androTags', null)), JSON.stringify(probeOf(probe, 'androTags', null)));

  /* 10) 搜索/筛选行为：全量 / 按状态 / 按别名 / 按族名 / 无匹配 */
  const filterOk = (f) => !!f && f.all === 2 && f.onlySubset === 1 && f.byAlias === 1 &&
    f.byFamily === 1 && f.noMatch === 0 && !!f.emptyTitleWhenNoMatch;
  const miniFilter = probeOf(probe, 'miniFilter', null);
  const androFilter = probeOf(probe, 'androFilter', null);
  add('小程序筛选行为正确（状态/别名/族名/无匹配）', filterOk(miniFilter), JSON.stringify(miniFilter));
  add('Android 筛选行为正确（状态/别名/族名/无匹配）',
    !!androFilter && androFilter.all === 2 && androFilter.onlySubset === 1 &&
    androFilter.byAlias === 1 && androFilter.byFamily === 1 && androFilter.noMatch === 0 &&
    androFilter.emptyTitleWhenNoMatch === true, JSON.stringify(androFilter && {
      all: androFilter.all, onlySubset: androFilter.onlySubset, byAlias: androFilter.byAlias,
      byFamily: androFilter.byFamily, noMatch: androFilter.noMatch, empty: androFilter.emptyTitleWhenNoMatch,
    }));

  /* 11) 搜索覆盖 full_name / ps_name / aliases（decorate 的 searchText 真的把这几个字段拼进去） */
  const searchFieldsOk = (src) => /full_name/.test(src) && /ps_name/.test(src) && /aliases/.test(src);
  add('两端视图模型把 full_name/ps_name/aliases 纳入搜索',
    searchFieldsOk(miniJs) && searchFieldsOk(aFonts), '');

  /* 12) 只读：任何下载/保存调用面都不许出现（页面文件 + 两枚 JS + Android 容器段） */
  const candidates = [
    ['小程序 fonts.js', miniJs],
    ['小程序 fonts.wxml', text(res.mini.wxml)],
    ['Android fonts.js', aFonts],
    ['Android index.html 字体页', extractFontsPage(text(res.aIndex))],
  ];
  for (const [label, src] of candidates) {
    const hit = FORBIDDEN_DOWNLOAD.find((f) => f.re.test(src));
    add(label + ' 无下载/保存调用面', !hit, hit ? `命中 ${hit.why}` : '');
  }

  /* 13) Android：容器 + 滚动引擎注册 + 初始化调用 + 样式 */
  const aIndex = text(res.aIndex);
  add('Android index.html 有 #fontsPage 容器', /id="fontsPage"/.test(aIndex), '');
  add('Android index.html 有 #scroller-fonts', /id="scroller-fonts"/.test(aIndex), '');
  add('Android index.html 有 #scrollContentFonts', /id="scrollContentFonts"/.test(aIndex), '');
  add('Android index.html 引用 fonts.js', /<script\s+src="fonts\.js"><\/script>/.test(aIndex), '');
  add('Android 「我」页入口调用 openFontsPage()', /onclick="openFontsPage\(\)"/.test(aIndex), '');

  const aApp = text(res.aApp);
  add('app.js 注册字体页滚动引擎', /'fonts'\s*,\s*'scroller-fonts'\s*,\s*'scrollContentFonts'/.test(aApp), '');
  add('app.js initApp 调用 initFontsPage',
    /typeof\s+initFontsPage\s*===\s*'function'/.test(aApp) && /initFontsPage\(\)/.test(aApp), '');

  const aCss = text(res.aCss);
  add('styles.css 有字体页卡片样式', /#fontsPage\s+\.fonts-card\s*\{/.test(aCss), '');
  add('styles.css 有深色模式覆盖', /\.theme-dark\s+#fontsPage\s+\.fonts-card\s*\{/.test(aCss), '');
  add('styles.css 有徽标三态',
    /#fontsPage\s+\.tag-ok\s*\{/.test(aCss) &&
    /#fontsPage\s+\.tag-subset\s*\{/.test(aCss) &&
    /#fontsPage\s+\.tag-mismatch\s*\{/.test(aCss), '');

  /* 14) 两端都必须能自己表达「加载中 / 空 / 失败重试」 */
  const miniWxml = text(res.mini.wxml);
  add('小程序 WXML 三态齐备',
    /loadError/.test(miniWxml) && /fonts-state|fonts-spinner/.test(miniWxml) && /fonts-empty/.test(miniWxml), '');
  add('Android fonts.js 三态齐备',
    /fonts-state/.test(aFonts) && /fonts-empty/.test(aFonts) && /fontsRetry|loadFonts\(\)/.test(aFonts), '');

  return out;
}

/* 截取 index.html 里 #fontsPage 那一段（只在这段里查禁用调用，避免误伤整页其它下载功能） */
function extractFontsPage(html) {
  const src = typeof html === 'string' ? html : '';
  const start = src.indexOf('id="fontsPage"');
  if (start < 0) return '';
  const scriptAt = src.indexOf('<script src="app.js">', start);
  return src.slice(start, scriptAt > start ? scriptAt : src.length);
}

/* ───────────── 读真实文件 ───────────── */

function collect() {
  const exists = new Set();
  for (const f of MINI_PAGE_FILES) {
    if (fs.existsSync(path.join(MINI_FONT_DIR, f))) exists.add(f);
  }
  const mini = {
    js: readText(P.miniJs),
    wxml: readText(P.miniWxml),
    wxss: readText(P.miniWxss),
    json: readText(P.miniJson),
  };
  const res = {
    exists,
    mini,
    appJson: readText(P.appJson),
    meWxml: readText(P.meWxml),
    meJs: readText(P.meJs),
    aIndex: readText(P.aIndex),
    aFonts: readText(P.aFonts),
    aApp: readText(P.aApp),
    aCss: readText(P.aCss),
  };
  res.probe = behaviorProbe(res);
  return res;
}

function report(rows) {
  let failures = 0;
  for (const r of rows) {
    if (r.ok) {
      console.log(`[PASS] ${r.name}`);
    } else {
      failures += 1;
      console.log(`[FAIL] ${r.name}${r.detail ? ' — ' + r.detail : ''}`);
    }
  }
  return failures;
}

/* ───────────── 变异自证：改坏输入，audit 必须变红 ───────────── */

function mutationSelfCheck(base) {
  const cloneBase = () => {
    const copy = { ...base };
    copy.exists = new Set(base.exists);
    copy.probe = null; // 让 audit 重新跑行为探针
    return copy;
  };
  const refreshProbe = (r) => { r.probe = behaviorProbe(r); return r; };

  const cases = [
    {
      name: '删掉小程序端点字面量',
      run: () => refreshProbe((() => { const r = cloneBase(); r.mini.js = r.mini.js.split(ENDPOINT).join('/api/__mutated__'); return r; })()),
      name_check: '小程序字体页请求 ' + ENDPOINT,
    },
    {
      name: '删掉 app.json 的页面注册',
      run: () => {
        const r = cloneBase();
        const j = JSON.parse(r.appJson);
        j.pages = j.pages.filter((p) => p !== MINI_ROUTE);
        r.appJson = JSON.stringify(j);
        return r;
      },
      name_check: 'app.json 注册了 ' + MINI_ROUTE,
    },
    {
      name: '删掉 Android #fontsPage 容器',
      run: () => { const r = cloneBase(); r.aIndex = r.aIndex.replace('id="fontsPage"', 'id="__mutated__"'); return r; },
      name_check: 'Android index.html 有 #fontsPage 容器',
    },
    {
      name: '给小程序字体页塞一个 wx.downloadFile',
      run: () => { const r = cloneBase(); r.mini.js += '\nwx.downloadFile({ url: "x" })\n'; return r; },
      name_check: '小程序 fonts.js 无下载/保存调用面',
    },
    {
      name: '把 subset 状态映射改坏（→ tag-unknown）',
      run: () => { const r = cloneBase(); r.mini.js = r.mini.js.replace(/subset\s*:/, 'subsetX:'); return r; },
      name_check: '小程序 状态映射 ok/subset/mismatch → 三枚徽标类',
    },
    {
      name: '把统计口径改坏（丢掉 total_bytes）',
      run: () => { const r = cloneBase(); r.mini.js = r.mini.js.replace(/counts\.total_bytes/g, 'counts.nope'); return r; },
      name_check: '小程序统计文案读出 3 个字体 / 10 次 / 5.0 MB',
    },
    {
      name: '把 Android 筛选逻辑改坏（忽略状态）',
      run: () => { const r = cloneBase(); r.aFonts = r.aFonts.replace(/if\s*\(status !== 'all' && f\.status !== status\)\s*return false;?/, ''); return r; },
      name_check: 'Android 筛选行为正确（状态/别名/族名/无匹配）',
    },
  ];

  let bad = 0;
  for (const c of cases) {
    const rows = audit(c.run());
    const hit = rows.find((x) => x.name === c.name_check);
    if (hit && !hit.ok) {
      console.log(`[PASS] 变异自证：${c.name} → 判据变红`);
    } else {
      bad += 1;
      console.log(`[FAIL] 变异自证：${c.name} → 判据没变红（这条判据是假的）`);
    }
  }
  return bad;
}

/* ───────────── main ───────────── */

const base = collect();
console.log('== 云端字体库移动端只读页（P2）结构 + 行为验收 ==\n');
let failures = report(audit(base));
console.log('\n== 变异自证（判据必须能红） ==');
failures += mutationSelfCheck(base);

console.log('');
if (failures === 0) {
  console.log('✅ 全部通过');
  process.exit(0);
} else {
  console.log(`❌ ${failures} 项失败`);
  process.exit(1);
}
