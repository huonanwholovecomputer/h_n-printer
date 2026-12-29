#!/usr/bin/env node
/**
 * 阶段 4 验收：Android App + 微信小程序「小型打印主机控制台」双端同级同步契约校验。
 *
 * 检查：
 *   1. Android App 与微信小程序语法解析正常（node --check 等价 / vm.Script）；
 *   2. 双端均接入全部同级控制端点（/api/station/list、claim、pause、resume、register、command）；
 *   3. 双端均支持 start_print（开始出纸）、flip_confirm（翻纸继续第 2 趟）、flip_skip（跳过进补救）；
 *   4. 双端均在「我」页管理员区块挂载入口、小程序 app.json 登记页面、Android index.html/app.js 挂载视图与滚动器；
 *   5. Android 端关闭页面时停止轮询（防后台泄露）、小程序端 pageLifetimes.hide/detached 停止轮询；
 *   6. 深色模式样式覆盖 .theme-dark。
 */
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const REPO = path.resolve(__dirname, '..', '..');

const ANDROID_DIR = path.join(REPO, 'mobile_apps', 'android_app', 'www');
const MP_DIR = path.join(REPO, 'mobile_apps', 'h_n_print');

let PASS = 0;
let FAIL = 0;
const FAILED = [];

function check(name, cond, detail = '') {
  if (cond) {
    PASS++;
    console.log(`  [PASS] ${name}`);
  } else {
    FAIL++;
    FAILED.push(name);
    console.log(`  [FAIL] ${name}${detail ? ' :: ' + detail : ''}`);
  }
}

function read(p) {
  return fs.readFileSync(p, 'utf8');
}

function syntaxOk(filePath) {
  try {
    new vm.Script(read(filePath), { filename: filePath });
    return true;
  } catch (e) {
    return String(e);
  }
}

console.log('\n== 1. Android App 小型主机控制台 ==');
const andJsPath = path.join(ANDROID_DIR, 'station-console.js');
const andCssPath = path.join(ANDROID_DIR, 'station-console.css');
const andHtmlPath = path.join(ANDROID_DIR, 'index.html');
const andAppPath = path.join(ANDROID_DIR, 'app.js');

check('Android station-console.js 语法合法', syntaxOk(andJsPath) === true, syntaxOk(andJsPath));
check('Android app.js 语法合法', syntaxOk(andAppPath) === true, syntaxOk(andAppPath));

const andJs = read(andJsPath);
const andCss = read(andCssPath);
const andHtml = read(andHtmlPath);
const andApp = read(andAppPath);

const requiredApis = [
  '/api/station/list',
  '/api/station/claim',
  '/api/station/pause',
  '/api/station/resume',
  '/api/station/register',
  '/api/station/command',
];
check('Android 接入全部 6 条同级控制面 API',
  requiredApis.every(u => andJs.includes(u)),
  requiredApis.filter(u => !andJs.includes(u)));

const requiredCmds = ['start_print', 'flip_confirm', 'flip_skip'];
check('Android 支持开始出纸 / 翻纸继续第 2 趟 / 跳过补救 3 条指令',
  requiredCmds.every(c => andJs.includes(c)),
  requiredCmds.filter(c => !andJs.includes(c)));

check('Android index.html 挂载管理员入口、视图容器、CSS 与 JS',
  andHtml.includes('id="btnStationConsole"')
  && andHtml.includes('openStationConsolePage()')
  && andHtml.includes('id="stationConsolePage"')
  && andHtml.includes('id="scroller-station-console"')
  && andHtml.includes('station-console.css')
  && andHtml.includes('station-console.js'));

check('Android app.js 注册滚动器、初始化与返回停轮询',
  andApp.includes("'stationConsole', 'scroller-station-console', 'scrollContentStationConsole'")
  && andApp.includes('initStationConsolePage')
  && andApp.includes('stopStationConsolePoll'));

check('Android 样式复用全局主题变量、cqw 字号体系并覆盖 .theme-dark 与玻璃滑块',
  andCss.includes('var(--bg-card)')
  && andCss.includes('3.84cqw')
  && andCss.includes('.sc-toggle')
  && andCss.includes('.sc-slider')
  && andCss.includes('.theme-dark .sc-toggle')
  && andCss.includes('.theme-dark .sc-flip-title'));

check('Android 滑块点击采用在位动画（_scAnimateTrack + skipPreRender 防重建吞动画）',
  andJs.includes('_scAnimateTrack')
  && andJs.includes('skipPreRender')
  && andJs.includes('sliderAnimUntil'));

const andGlobalCss = read(path.join(ANDROID_DIR, 'styles.css'));
check('Android 全局深色模式已提亮且 .role-actions 有纵向间距防重叠',
  andGlobalCss.includes('--bg-primary: #1F1F22')
  && andGlobalCss.includes('--bg-card: #28282C')
  && /\.role-actions\s*\{[^}]*flex-direction:\s*column[^}]*gap:/s.test(andGlobalCss));

console.log('\n== 2. 微信小程序 小型主机控制台 ==');
const mpJsPath = path.join(MP_DIR, 'pages', 'station-console', 'station-console.js');
const mpWxmlPath = path.join(MP_DIR, 'pages', 'station-console', 'station-console.wxml');
const mpWxssPath = path.join(MP_DIR, 'pages', 'station-console', 'station-console.wxss');
const mpJsonPath = path.join(MP_DIR, 'pages', 'station-console', 'station-console.json');
const mpAppJsonPath = path.join(MP_DIR, 'app.json');
const mpMeWxmlPath = path.join(MP_DIR, 'pages', 'me', 'me.wxml');
const mpMeJsPath = path.join(MP_DIR, 'pages', 'me', 'me.js');

check('小程序 station-console.js 语法合法', syntaxOk(mpJsPath) === true, syntaxOk(mpJsPath));
check('小程序 me.js 语法合法', syntaxOk(mpMeJsPath) === true, syntaxOk(mpMeJsPath));

const mpJs = read(mpJsPath);
const mpWxml = read(mpWxmlPath);
const mpWxss = read(mpWxssPath);
const mpAppJson = JSON.parse(read(mpAppJsonPath));
const mpPageJson = JSON.parse(read(mpJsonPath));
const mpMeWxml = read(mpMeWxmlPath);
const mpMeJs = read(mpMeJsPath);

check('小程序 app.json 已登记 pages/station-console/station-console',
  Array.isArray(mpAppJson.pages) && mpAppJson.pages.includes('pages/station-console/station-console'));
check('小程序页面 json 声明 custom 导航栏与 navigation-bar 组件',
  mpPageJson.navigationStyle === 'custom' && mpPageJson.usingComponents && mpPageJson.usingComponents['navigation-bar']);

check('小程序接入全部 6 条同级控制面 API',
  requiredApis.every(u => mpJs.includes(u)),
  requiredApis.filter(u => !mpJs.includes(u)));

check('小程序支持开始出纸 / 翻纸继续第 2 趟 / 跳过补救 3 条指令',
  requiredCmds.every(c => mpJs.includes(c)),
  requiredCmds.filter(c => !mpJs.includes(c)));

check('小程序携带管理员 Authorization: Bearer 鉴权且页面隐藏/卸载停止轮询',
  mpJs.includes("'Bearer ' + token") && mpJs.includes('hide()') && mpJs.includes('detached()') && mpJs.includes('_stopPoll()'));

check('小程序 WXML 具备待翻纸提示、启停接单、暂停恢复、双面/起打切换、开始出纸按钮',
  mpWxml.includes('onFlipConfirm')
  && mpWxml.includes('onFlipSkip')
  && mpWxml.includes('onToggleClaim')
  && mpWxml.includes('onTogglePause')
  && mpWxml.includes('onSetDuplex')
  && mpWxml.includes('onSetAutoStart')
  && mpWxml.includes('onStartPrint'));

check('小程序「我」页挂载管理员入口与跳转方法',
  mpMeWxml.includes('onOpenStationConsole')
  && mpMeJs.includes("'/pages/station-console/station-console'"));

check('小程序 WXSS 复用全局主题变量并覆盖 .theme-dark 与玻璃滑块',
  mpWxss.includes('var(--bg-card)')
  && mpWxss.includes('.sc-toggle')
  && mpWxss.includes('.sc-slider')
  && mpWxss.includes('.theme-dark .sc-toggle')
  && mpWxss.includes('.theme-dark .sc-flip-title'));

const mpAppWxss = read(path.join(MP_DIR, 'app.wxss'));
const mpMeWxss = read(path.join(MP_DIR, 'pages', 'me', 'me.wxss'));
const mpAppJs = read(path.join(MP_DIR, 'app.js'));
const mpTabJs = read(path.join(MP_DIR, 'custom-tab-bar', 'index.js'));
check('小程序全局深色模式已提亮且 .role-actions 有纵向间距防重叠',
  mpAppWxss.includes('--bg-primary: #1F1F22')
  && mpAppWxss.includes('--bg-card: #28282C')
  && /\.role-actions\s*\{[^}]*flex-direction:\s*column[^}]*gap:/s.test(mpMeWxss));

check('小程序「我的文件/云端字体库/查看全站订单」含主题渐变过渡',
  mpMeWxss.includes('.page-root .myfiles-entry')
  && mpMeWxss.includes('.page-root .recent-orders-entry'));

check('小程序主题切换与切页同步 custom-tab-bar 的 dark 状态',
  mpAppJs.includes('getTabBar') && mpAppJs.includes('dark: isDark')
  && mpTabJs.includes('this.data.dark !== dark')
  && mpMeJs.includes('dark: !!result.isDarkMode'));

console.log(`\n---- 汇总：PASS ${PASS} / FAIL ${FAIL} ----`);
if (FAIL > 0) {
  console.log('失败项：' + FAILED.join('; '));
  process.exit(1);
}
console.log('全部通过');
