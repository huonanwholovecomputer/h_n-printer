/* 验收 · 「收支清算 → 字体库」P2（统计报表 + 别名学习）
 *
 * 需求（用户原话要点）：
 *   ① 字体表上方加统计区：7 / 30 / 90 天下拉 + 「⟳ 刷新统计」+ 4 张 KPI
 *      （窗口内下载 / 总下载 / 字体库占用 / 待处理需求）+ 近 N 天柱状图（纯 div，不引图表库）
 *      + 「下载最多的字体」「下载最多的设备」两张小表；
 *   ② 字体表加「别名」列，按钮「✎ 别名」→ 输入弹窗 → 完整数组提交 update；≤8 与非空前端校验，
 *      服务端 success:false 时把 message 显示出来；
 *   ③ 需求表只给 status=wanted 的行加「🔗 绑定」→ 选字体弹窗 → bind；wants_updated 为 0 提示
 *      「该需求已被处理」；
 *   ④ 进 tab、改状态 / 别名 / 绑定 / 删除后都刷新统计；统计失败只在统计区落一行错误，不动字体表；
 *   ⑤ 文案不许 markdown 星号，引用用中文「」。
 *
 * 为什么用「静态断言 + vm 桩」而不是 Playwright：
 *   本仓库的 Playwright 套件要起本地 http 打桩服务才能打开结算页，本脚本要的是「不联网、
 *   不装浏览器也能在 CI/run_all 里跑红」的那一层。所以：
 *     · 接口字面量、days 档位、容器 id、按钮 data-*、提交字段 —— 直接读源码断言（改坏了必红）；
 *     · fmtBytes / 统计渲染函数 —— 用 vm 建一个最小上下文执行真函数，喂样例 JSON 看会不会抛、
 *       看数字与 title 格式对不对（比 grep 强，比浏览器便宜）。
 *   真浏览器上的「点一下真的动」由 verify_settlement_search_ime.mjs 那一层负责（它断言 pageErrors 为 0）。
 *
 * 用法：node other/tests/verify_fonts_admin_p2_ui.mjs
 * exit 0 = 全部通过。
 */
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const PAGE = path.join(HERE, '..', '..', 'local_print_tool', 'finance', 'settlement.html');

let bad = 0, total = 0;
function chk(name, cond, detail) {
  total++;
  if (!cond) bad++;
  console.log(`[${cond ? 'PASS' : 'FAIL'}] ${name}` + (!cond && detail !== undefined ? `  -- ${detail}` : ''));
}

if (!fs.existsSync(PAGE)) {
  console.log(`[FAIL] 找不到页面：${PAGE}`);
  process.exit(1);
}
const src = fs.readFileSync(PAGE, 'utf8');
console.log(`页面：${PAGE}（${src.length} 字符）`);

/* ---------- 抠出 P2 统计块（机器标记，改块位置不影响本脚本） ---------- */
const BEGIN = '/* ===== FONTS-P2-STATS-BEGIN =====';
const END = '/* ===== FONTS-P2-STATS-END ===== */';
const bi = src.indexOf(BEGIN);
const ei = src.indexOf(END);
chk('P2 统计块起止标记都在', bi >= 0 && ei > bi, `begin=${bi} end=${ei}`);
const block = (bi >= 0 && ei > bi) ? src.slice(bi, ei + END.length) : '';
chk('P2 统计块不是空壳', block.length > 2000, `len=${block.length}`);

/* 字体库整段（从 _fontsState 到 renderAuth）：别名/绑定/刷新调用都在这一段里 */
const fStart = src.indexOf('var _fontsState = {');
const fEnd = src.indexOf('function renderAuth()');
const fontsRegion = (fStart >= 0 && fEnd > fStart) ? src.slice(fStart, fEnd) : '';
chk('字体库代码段可定位（_fontsState → renderAuth）', fontsRegion.length > 20000, `len=${fontsRegion.length}`);

/* 去注释（只用于「文案里不许有 markdown 星号」「代码里不许出现裸 /api/fonts/」这两类检查） */
function stripComments(text) {
  let out = text.replace(/\/\*[\s\S]*?\*\//g, '');
  out = out.split('\n').map((line) => {
    const t = line.trimStart();
    return (t.startsWith('//') || t.startsWith('*')) ? '' : line;
  }).join('\n');
  return out;
}

/* ---------- P1 回归：原有入口与写操作还在 ---------- */
chk('导航按钮 data-tab="fonts" 还在', src.includes('data-tab="fonts"'));
chk('容器 id="tab-fonts" 还在', src.includes('id="tab-fonts"'));
chk('updateFontStatus 还在', src.includes('function updateFontStatus('));
chk('deleteFont 还在', src.includes('function deleteFont('));

/* ---------- ① 统计区 ---------- */
chk('统计端点写全量字面量（含 ?days=）', block.includes("'/api/proxy/fonts/admin/stats?days=' + days"),
  '必须写成 fontsFetch(\'/api/proxy/fonts/admin/stats?days=\' + days)，变量拼接会让 hardening 漏判');
chk('days 档位 = 7 / 30 / 90', /FONTS_STATS_DAYS\s*=\s*\[7,\s*30,\s*90\]/.test(block));
chk('默认窗口 30 天', /statsDays:\s*30/.test(fontsRegion));
chk('时间范围下拉 id="fontsStatsDays"', block.includes('id="fontsStatsDays"'));
chk('下拉 onchange 走 onFontStatsDays', block.includes('onchange="onFontStatsDays(this.value)"'));
chk('刷新按钮「⟳ 刷新统计」', block.includes('⟳ 刷新统计') && block.includes('onclick="refreshFontStats()"'));
chk('KPI 容器 id="fontsStatsKpi"', block.includes('id="fontsStatsKpi"'));
const kpiCalls = (block.match(/_fontsKpi\(/g) || []).length;
chk('KPI 四张卡（窗口内下载 / 总下载 / 库占用 / 待处理需求）',
  kpiCalls >= 4 && block.includes('窗口内下载') && block.includes('总下载')
  && block.includes('字体库占用') && block.includes('待处理需求'), `_fontsKpi 调用 ${kpiCalls} 次`);
chk('窗口内下载取 downloads.total', block.includes('fmtInt(dl.total || 0)'));
chk('总下载取 library.downloads', block.includes('fmtInt(lib.downloads || 0)'));
chk('库占用走 fmtBytes(library.total_bytes)', block.includes('fmtBytes(lib.total_bytes'));
chk('待处理需求取 wants.by_status.wanted', block.includes('wants.by_status.wanted'));
chk('柱状图容器 id="fontsStatsChart"', block.includes('id="fontsStatsChart"'));
chk('柱状图纯 div（fonts-bar / fonts-bar-col）',
  block.includes('class="fonts-bars"') && block.includes('class="fonts-bar-col"') && block.includes('class="fonts-bar"'));
chk('柱子 title 格式「日期 N 次」', block.includes("esc(date + ' ' + c + ' 次')"));
chk('柱子只用内联高度百分比（无 canvas / svg）', /style="height:' \+ pct \+ '%"/.test(block) && !/<canvas/i.test(block));
chk('「下载最多的字体」表容器 id="fontsStatsTopFonts"', block.includes('id="fontsStatsTopFonts"'));
chk('「下载最多的设备」表容器 id="fontsStatsTopDevices"', block.includes('id="fontsStatsTopDevices"'));
chk('小表读 downloads.by_font / downloads.by_device',
  block.includes('_fontsTopFontTable(dl.by_font)') && block.includes('_fontsTopDeviceTable(dl.by_device)'));
chk('统计错误行 id="fontsStatsError" + 失败文案', block.includes('id="fontsStatsError"') && block.includes('统计读取失败'));
chk('统计区与字体表解耦（渲染函数不碰 fontTableWrap）', !block.includes('fontTableWrap'));
chk('统计错误不影响表格（错误行自带说明）', /字体列表与需求表不受影响/.test(block));
chk('统计区改窗口时丢弃旧数据（防串台）',
  /st\.statsDays !== days/.test(block) && /st\.stats = null/.test(block));
chk('P2 文案用中文「」（不出现 markdown 星号）',
  block.includes('「') && !stripComments(block).includes('**'));
chk('字体库代码段（去注释）没有 markdown 星号', !stripComments(fontsRegion).includes('**'),
  '注释里允许 **（历史遗留），渲染出去的文案里不行');

/* ---------- ② 别名 ---------- */
chk('字体表表头有「别名」列', /<th class="l">别名<\/th>/.test(fontsRegion));
chk('别名列只显示前 2 个 + 总数', fontsRegion.includes('aliases.slice(0, 2)') && /共 ' \+ aliases\.length/.test(fontsRegion));
chk('别名按钮「✎ 别名」', fontsRegion.includes('✎ 别名') && fontsRegion.includes('data-font-alias='));
chk('别名按钮走委托分派 editFontAliases', /closest\('\[data-font-alias\]'\)/.test(fontsRegion) && fontsRegion.includes('editFontAliases(alias.getAttribute'));
chk('别名字符集与后端 _FONTS_ALIAS_RE 同口径',
  /\\u4e00-\\u9fff\]\{1,64\}/.test(fontsRegion), '前端校验必须和 app.py 的 _FONTS_ALIAS_RE 一致（不含空格）');
chk('别名弹窗带输入框 id="fontAliasInput"', fontsRegion.includes('id="fontAliasInput"'));
chk('别名前端校验：非法项 / 超过 8 个', fontsRegion.includes('parsed.bad') && /parsed\.list\.length > 8/.test(fontsRegion));
chk('别名提交完整数组（aliases）', fontsRegion.includes("fontsFetch('/api/proxy/fonts/admin/update'")
  && fontsRegion.includes('aliases: parsed.list'));
chk('服务端 success:false 的 message 回显到弹窗',
  fontsRegion.includes('_fontsReopenAliases(id, text, msg)') && fontsRegion.includes('r.res.message'));

/* ---------- ③ 绑定 ---------- */
chk('绑定按钮「🔗 绑定」', fontsRegion.includes('🔗 绑定') && fontsRegion.includes('data-want-bind='));
chk('绑定按钮只出现在 status=wanted 的行', /w\.status === 'wanted'/.test(fontsRegion));
chk('绑定端点写全量字面量', fontsRegion.includes("fontsFetch('/api/proxy/fonts/admin/bind'"));
chk('绑定提交 { key, font_id }', /body: \{\s*key:\s*key,\s*font_id:\s*fid\s*\}/.test(fontsRegion));
chk('选择字体的下拉 id="fontBindSel"', fontsRegion.includes('id="fontBindSel"'));
chk('wants_updated 为 0 提示「该需求已被处理」', fontsRegion.includes('wants_updated') && fontsRegion.includes('该需求已被处理'));

/* ---------- ④ 刷新时机 ---------- */
const trueCalls = (fontsRegion.match(/_loadFontStats\(true\)/g) || []).length;
chk('四类写操作 + 手动刷新都刷统计（_loadFontStats(true) ≥ 5 处）', trueCalls >= 5, `实际 ${trueCalls} 处`);
for (const [label, anchor] of [
  ['updateFontStatus 成功后刷新统计', 'updateFontStatus'],
  ['deleteFont 成功后刷新统计', 'deleteFont'],
  ['editFontAliases 成功后刷新统计', 'editFontAliases'],
  ['bindFontWant 成功后刷新统计', 'bindFontWant'],
]) {
  const i = fontsRegion.indexOf('function ' + anchor + '(');
  const seg = i >= 0 ? fontsRegion.slice(i, i + 2600) : '';
  chk(label, seg.includes('_loadFontStats(true)'));
}
chk('进入 tab 时统计懒加载（renderFonts 里 _loadFontStats(false)）',
  /function renderFonts\(\)[\s\S]*?_loadFontStats\(false\)/.test(fontsRegion));
chk('进入 tab 一定刷一次（switchTab 的 fonts 分支调 _fontsEnterStats，且它把缓存标过期）',
  /name === 'fonts'\)\s*\{\s*renderFonts\(\);\s*_fontsEnterStats\(\)/.test(src)
  && /function _fontsEnterStats\(\)[\s\S]*?statsFetchedAt = 0[\s\S]*?_loadFontStats\(false\)/.test(fontsRegion));
chk('手动「🔄 刷新」连统计一起刷', /function refreshFonts\(\)[\s\S]{0,400}?_loadFontStats\(true\)/.test(fontsRegion));
chk('统计 60s 内不重复拉（缓存窗口）', /Date\.now\(\) - st\.statsFetchedAt < 60000/.test(block));

/* ---------- 卫生：路径拼接 / 裸端点 / 图表库 ---------- */
chk('没有把 /api/proxy/fonts/admin/ 拼成变量',
  !/['"`]\/api\/proxy\/fonts\/admin\/['"`]\s*\+/.test(src), "禁止 '/api/proxy/fonts/admin/' + x 这种写法");
const codeOnly = stripComments(src);
chk('代码里没有裸 /api/fonts/（必须走 /api/proxy 代理）', !codeOnly.includes('/api/fonts/'),
  '只在注释里提到云端原生路径是允许的');
chk('P2 统计块没有引外部图表库',
  !/new Chart|chart\.umd|echarts|cdn\.|<canvas/i.test(block), '柱状图必须是纯 div');
chk('统计/别名/绑定三个端点都出现且都带 /api/proxy 前缀',
  ['stats?days=', 'update', 'bind'].every((s) => src.includes("'/api/proxy/fonts/admin/" + s)));

/* ---------- vm 桩：真函数跑一遍，证明不抛、数字/标题格式对 ---------- */
function extractFn(text, name) {
  const idx = text.indexOf('function ' + name + '(');
  if (idx < 0) return null;
  const open = text.indexOf('{', idx);
  if (open < 0) return null;
  let depth = 0, str = null, line = false, blk = false;
  for (let j = open; j < text.length; j++) {
    const ch = text[j], nx = text[j + 1];
    if (line) { if (ch === '\n') line = false; continue; }
    if (blk) { if (ch === '*' && nx === '/') { blk = false; j++; } continue; }
    if (str) { if (ch === '\\') { j++; continue; } if (ch === str) str = null; continue; }
    if (ch === '/' && nx === '/') { line = true; j++; continue; }
    if (ch === '/' && nx === '*') { blk = true; j++; continue; }
    if (ch === '"' || ch === "'" || ch === '`') { str = ch; continue; }
    if (ch === '{') depth++;
    else if (ch === '}') { depth--; if (depth === 0) return text.slice(idx, j + 1); }
  }
  return null;
}

const NEEDED = ['fmtBytes', '_fontsStatsLbl', '_fontsBarsHTML', '_fontsTopFontTable',
  '_fontsTopDeviceTable', '_fontsStatsBodyHTML', '_renderFontsStats'];
const fns = {};
for (const name of NEEDED) fns[name] = extractFn(src, name);
chk('统计相关函数都能从源码里整段取出', NEEDED.every((n) => typeof fns[n] === 'string' && fns[n].length > 40),
  NEEDED.filter((n) => !fns[n]).join(', '));

if (NEEDED.every((n) => fns[n])) {
  const sample = {
    success: true, generated_at: '2026-11-30T04:00:00', days: 30, since: '2026-11-01',
    downloads: {
      total: 42,
      by_day: [{ date: '2026-11-01', count: 3 }, { date: '2026-11-02', count: 0 }],
      by_font: [{ id: 'f1', family: '思源黑体', count: 9 }],
      by_device: [{ client_id: 'R7000-1', count: 5 }],
    },
    wants: { by_status: { wanted: 4, available: 7, unfixable: 0, exempt: 1 }, top: [] },
    library: { fonts: 12, total_bytes: 1536 * 1024 * 1024, downloads: 300, by_status: {}, by_license: {} },
  };
  const program = [
    'var FONTS_STATS_DAYS = [7, 30, 90];',
    "var FONTS_STATS_LBL = { 7: '近 7 天', 30: '近 30 天', 90: '近 90 天' };",
    'function esc(s) { return String(s == null ? "" : s).replace(/&/g, "&amp;").replace(/</g, "&lt;")',
    '  .replace(/>/g, "&gt;").replace(/"/g, "&quot;").replace(/\'/g, "&#39;"); }',
    'function fmtInt(n) { n = +n || 0; return String(Math.round(n)).replace(/\\B(?=(\\d{3})+(?!\\d))/g, ","); }',
    "function _fontsKpi(cls, ico, num, lbl, sub) { return '<div class=\"kpi-card ' + cls + '\"><div class=\"kpi-ico\">'",
    "  + ico + '</div><div class=\"num\">' + num + '</div><div class=\"lbl\">' + lbl + '</div><div class=\"sub\">' + sub + '</div></div>'; }",
    'var SAMPLE = ' + JSON.stringify(sample) + ';',
    'var _fontsState = { statsDays: 30, stats: SAMPLE, statsLoading: false, statsError: "", statsPending: false };',
    "var _fmtStamp = function () { return '2026-11-30 12:00:00'; };",
    'var __el = {};',
    "function $(sel) { if (!__el[sel]) __el[sel] = { innerHTML: '', textContent: '' }; return __el[sel]; }",
    fns.fmtBytes, fns._fontsStatsLbl, fns._fontsBarsHTML, fns._fontsTopFontTable,
    fns._fontsTopDeviceTable, fns._fontsStatsBodyHTML, fns._renderFontsStats,
    'var R = {};',
    'R.fmt = [fmtBytes(0), fmtBytes(512), fmtBytes(2048), fmtBytes(1536 * 1024 * 1024), fmtBytes(3 * 1024 * 1024 * 1024)];',
    'R.lbl = [_fontsStatsLbl(7), _fontsStatsLbl(30), _fontsStatsLbl(90), _fontsStatsLbl(365)];',
    'R.body = _fontsStatsBodyHTML();',
    'try { _renderFontsStats(); R.renderBody = __el["#fontsStatsBody"].innerHTML; R.renderStamp = __el["#fontsStatsStamp"].textContent; }',
    'catch (e) { R.renderErr = String((e && e.message) || e); }',
    '_fontsState.stats = null; _fontsState.statsLoading = true; R.loadingHtml = _fontsStatsBodyHTML();',
    '_fontsState.statsLoading = false; _fontsState.statsError = "HTTP 500"; R.errorHtml = _fontsStatsBodyHTML();',
    '_fontsState.statsError = ""; R.emptyHtml = _fontsStatsBodyHTML();',
    'R.barsEmpty = _fontsBarsHTML([]);',
    'R.barsNull = _fontsBarsHTML(null);',
    'R.bars = _fontsBarsHTML([{ date: "2026-11-01", count: 3 }, { date: "2026-11-02", count: 0 }, { date: "2026-11-03", count: 1 }]);',
    'R.topEmpty = _fontsTopFontTable(null);',
    'R.devEmpty = _fontsTopDeviceTable(undefined);',
    'globalThis.__R = R;',
  ].join('\n');

  let R = null, vmErr = '';
  try {
    const sandbox = {};
    vm.createContext(sandbox);
    vm.runInContext(program, sandbox, { timeout: 5000 });
    R = sandbox.__R;
  } catch (e) {
    vmErr = String((e && e.stack) || e);
  }
  chk('vm 桩执行统计函数不抛', R !== null, vmErr.slice(0, 400));
  if (R) {
    chk('fmtBytes 边界：0 / 512 B / 2 KB / GB',
      R.fmt[0] === '0 B' && R.fmt[1] === '512 B' && R.fmt[2] === '2.00 KB'
      && / GB$/.test(R.fmt[3]) && / GB$/.test(R.fmt[4]), JSON.stringify(R.fmt));
    chk('fmtBytes 不吐 NaN / undefined', R.fmt.every((s) => typeof s === 'string' && !/NaN|undefined/.test(s)),
      JSON.stringify(R.fmt));
    chk('窗口文案 7/30/90 正确', R.lbl[0].includes('7') && R.lbl[1].includes('30') && R.lbl[2].includes('90'),
      JSON.stringify(R.lbl));
    chk('统计渲染函数不抛（DOM 桩）', R.renderErr === undefined, R.renderErr);
    chk('渲染出 4 张 KPI 卡', (String(R.body).match(/kpi-card/g) || []).length === 4);
    chk('KPI 数字对得上（42 / 300 / 4）',
      R.body.includes('>42<') && R.body.includes('>300<') && (R.body.match(/>4</g) || []).length >= 1);
    chk('库占用格式化成 1.50 GB', R.body.includes('1.50 GB'));
    chk('柱子 title = 「日期 N 次」', R.body.includes('title="2026-11-01 3 次"'));
    chk('零下载的那天也画出列（高度 0，不塌）', R.body.includes('title="2026-11-02 0 次"'));
    chk('两张小表渲染出字体名与设备 id', R.body.includes('思源黑体') && R.body.includes('R7000-1'));
    chk('_renderFontsStats 写入 #fontsStatsBody / #fontsStatsStamp',
      String(R.renderBody).includes('fontsStatsKpi') && String(R.renderStamp).includes('数据时间'));
    chk('加载态 / 错误态 / 空态各有一句话',
      R.loadingHtml.includes('统计加载中') && R.errorHtml.includes('统计读取失败')
      && R.emptyHtml.includes('刷新统计'));
    chk('空数据不抛：by_day / by_font / by_device 缺省都给出空态文案',
      /没有下载记录/.test(R.barsEmpty) && /没有下载记录/.test(R.barsNull)
      && /没有字体下载记录/.test(R.topEmpty) && /没有设备下载记录/.test(R.devEmpty));
    chk('柱子高度是百分比字符串', /class="fonts-bar" style="height:\d+(\.\d+)?%"/.test(R.bars));
  }
}

/* ---------- 汇总 ---------- */
console.log(`\n${bad === 0 ? '✅ 全部通过' : '❌ 有失败项'}：${total - bad}/${total}`);
process.exit(bad === 0 ? 0 : 1);
