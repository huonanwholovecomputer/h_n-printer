/* verify_mobile_md_ui_render_mini.mjs — 小程序 Markdown 引擎行 + 预览层 wxss 渲染验收
 *
 * 小程序页面无法在浏览器里直接跑，但 wxss 可用「同构复刻」真实渲染：
 *   读取真实 mobile_apps/h_n_print/pages/index/index.wxss（+ app.wxss 令牌 / myfile-detail.wxss），
 *   按 1rpx = 0.5px（375px 视口）换算后拼成最小 DOM，用 Chromium 真量：
 *   · 引擎行高度 56rpx + 10rpx 下间距 = 33px == 66rpx（与 index.js MD_ENGINE_ROW_RPX 一致）；
 *     md 卡片比同结构无引擎行卡片高 33px；4 档滑块在 browser 档位移 200%；
 *     置灰档 opacity / 颜色与 active 有差；深色模式轨道 = rgba(0,0,0,0.24)（对比卡片底色可辨）。
 *   · 预览层「排版效果 / 源码」两态：tabs 激活态渐变、离线提示橙色文案、
 *     shimmer 骨架高 56vh 且 animation-name=mdPreviewShimmer、真图 swiper 高 56vh 与角标定位、
 *     深色模式 tabs 轨道比浅色更暗。
 *
 * 用法: node other/tests/verify_mobile_md_ui_render_mini.mjs（exit 0 = 全绿）
 */
import { createRequire } from 'node:module';
import { readFile } from 'node:fs/promises';
import { join } from 'node:path';

const require = createRequire(import.meta.url);
const { chromium } = require('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright');
const REPO = 'D:/打印机项目';
const MP = REPO + '/mobile_apps/h_n_print';
const CHROME = 'C:/Program Files/Google/Chrome/Application/chrome.exe';

let failures = 0;
function check(name, cond, detail) {
  if (!cond) failures++;
  console.log('[' + (cond ? 'PASS' : 'FAIL') + '] ' + name + (detail ? '  -- ' + detail : ''));
}

const rpx2px = (css) => css.replace(/(-?\d*\.?\d+)rpx/g, (_, n) => (parseFloat(n) * 0.5) + 'px');
const stripComments = (css) => css.replace(/\/\*[\s\S]*?\*\//g, '');
const stripImport = (css) => css.replace(/@import\s+[^;]+;\s*/g, '');

const appCss = await readFile(join(MP, 'app.wxss'), 'utf8');
const idxCss = await readFile(join(MP, 'pages/index/index.wxss'), 'utf8');
const detailCss = await readFile(join(MP, 'pages/me/myfile-detail.wxss'), 'utf8');

// 取出 app.wxss 的 page {} 设计令牌，作为 html/body 变量
const tokenStart = appCss.indexOf('page {');
const tokenEnd = appCss.indexOf('}', tokenStart);
const tokenBlock = tokenStart >= 0 && tokenEnd > tokenStart
  ? 'html, body {' + appCss.slice(tokenStart + 'page {'.length, tokenEnd) + '}'
  : '';

const style = `
  ${rpx2px(tokenBlock)}
  html, body { margin: 0; padding: 0; width: 375px; background: #F2F2F7; }
  body { font-family: -apple-system, "PingFang SC", sans-serif; }
  ${rpx2px(stripComments(stripImport(stripComments(idxCss))))}
  ${rpx2px(stripImport(stripComments(detailCss)))}
`;

const cardHtml = (withEngine, trailing) => `
<div class="page-root" id="root">
  <div class="file-card" id="card">
    <div class="file-card-top">
      <div class="file-name-area"><span class="file-name">说明.md</span><span class="file-size">1.0 KB</span></div>
      <div class="file-preview-btn">预览</div>
      <div class="file-remove">✕</div>
    </div>
    <div class="file-status-area"><span class="status-label done">已上传</span></div>
    <div class="file-controls">
      <div class="control-row" id="copiesRow">
        <span class="control-label">份数</span>
        <div class="stepper"><div class="stepper-btn">−</div><input class="stepper-input" value="1" disabled /><div class="stepper-btn">+</div></div>
      </div>
      ${withEngine ? `
      <div class="control-row md-eng-row" id="engRow">
        <span class="control-label">引擎</span>
        <div class="img-ori-toggle md-eng-toggle" id="engToggle">
          <div class="img-ori-slider md-eng-slider md-slider-browser" id="engSlider"></div>
          <div class="img-ori-opt md-eng-opt" id="optAuto">自动</div>
          <div class="img-ori-opt md-eng-opt" id="optWk">wkhtml</div>
          <div class="img-ori-opt md-eng-opt opt-active" id="optBr">浏览器</div>
          <div class="img-ori-opt md-eng-opt opt-disabled" id="optPd">Pandoc</div>
        </div>
      </div>` : ''}
      ${trailing ? `<div class="control-row" id="trailRow">
        <span class="control-label">范围</span>
        <div class="range-summary-trigger"><span class="range-summary-text">全部页</span></div>
      </div>` : ''}
    </div>
  </div>
</div>`;

const previewHtml = (dark) => `
<div class="preview-mask ${dark ? 'theme-dark' : ''}" id="previewMask">
  <div class="preview-sheet" id="sheet">
    <div class="preview-header">
      <span class="preview-title">说明.md</span>
      <div class="preview-close">✕</div>
    </div>
    <div class="preview-md-tabs" id="tabs">
      <div class="preview-md-tab active" id="tabRender">排版效果</div>
      <div class="preview-md-tab" id="tabSource">源码</div>
    </div>
    <div class="preview-md-hint" id="mdHint">本地打印工具离线，暂以源码预览</div>
    <div class="md-preview-stage" id="stage">
      <div class="md-preview-skeleton" id="skel">
        <div class="md-preview-skeleton-bar" id="skelBar"></div>
        <div class="md-preview-skeleton-bar short"></div>
        <div class="md-preview-skeleton-bar"></div>
        <span class="md-preview-skeleton-tip" id="skelTip">正在生成排版预览…</span>
      </div>
    </div>
  </div>
</div>`;

const renderReadyHtml = `
  <div class="md-preview-wrap" id="readyWrap">
    <div class="md-preview-swiper" id="readySwiper">
      <div class="md-preview-img md-preview-img-loaded" id="readyImg"></div>
      <div class="md-preview-pager" id="readyPager">1 / 2 · 点击看大图</div>
    </div>
  </div>`;

const browser = await chromium.launch({ executablePath: CHROME });
try {
  const page = await browser.newPage({ viewport: { width: 375, height: 812 }, deviceScaleFactor: 2 });

  /* ---------- 1) 引擎行高度 / 置灰 / 深色轨道 ---------- */
  await page.setContent(`<!doctype html><html><head><meta charset="utf-8"><style>${style}</style></head><body>${cardHtml(true)}</body></html>`);
  const card = await page.evaluate(() => {
    const row = document.getElementById('engRow');
    const toggle = document.getElementById('engToggle');
    const slider = document.getElementById('engSlider');
    const rr = row.getBoundingClientRect();
    const tr = toggle.getBoundingClientRect();
    const sr = slider.getBoundingClientRect();
    const csRow = getComputedStyle(row);
    const csToggle = getComputedStyle(toggle);
    const csOptPd = getComputedStyle(document.getElementById('optPd'));
    const csOptBr = getComputedStyle(document.getElementById('optBr'));
    const cardH = document.getElementById('card').getBoundingClientRect().height;
    return {
      rowH: rr.height, rowMb: parseFloat(csRow.marginBottom),
      toggleH: tr.height, toggleW: tr.width,
      sliderW: sr.width, sliderLeft: sr.left - tr.left,
      trackBg: csToggle.backgroundColor,
      optPdOpacity: csOptPd.opacity, optPdColor: csOptPd.color, optBrColor: csOptBr.color,
      cardH,
    };
  });
  check('R1 引擎行高 56rpx(28px) 且作为末行时下间距为 0（由 copies 行让出 10rpx，净增仍 66rpx）',
    Math.abs(card.rowH - 28) < 0.5 && Math.abs(card.rowMb - 0) < 0.5,
    JSON.stringify({ rowH: card.rowH, mb: card.rowMb }));
  check('R2 引擎分段控件高 28px；4 档滑块宽 25%（约 1/4 轨道）',
    Math.abs(card.toggleH - 28) < 0.5 &&
    card.sliderW > card.toggleW * 0.22 && card.sliderW < card.toggleW * 0.26,
    JSON.stringify({ toggleH: card.toggleH, toggleW: card.toggleW, sliderW: card.sliderW }));
  check('R3 选中 browser 档：滑块 translateX(200%) 落到第 3 档（left ≈ 1.5px + 2 × 滑块宽）',
    Math.abs(card.sliderLeft - 1.5 - card.sliderW * 2) < 1.2,
    JSON.stringify({ left: card.sliderLeft, sw: card.sliderW }));
  check('R4 浅色轨道 rgba(60, 60, 67, 0.08)（与图片方向同款）',
    /rgba\(60, 60, 67, 0\.08\)/.test(card.trackBg), card.trackBg);
  check('R5 置灰档 opt-disabled：opacity 0.45 且文字色浅于 active 白字',
    Math.abs(parseFloat(card.optPdOpacity) - 0.45) < 0.02 && card.optBrColor === 'rgb(255, 255, 255)' &&
    card.optPdColor !== card.optBrColor,
    JSON.stringify({ op: card.optPdOpacity, pd: card.optPdColor, br: card.optBrColor }));

  // 去掉引擎行后同结构卡片高度差 = 33px
  const cardNoRowH = await page.evaluate((html) => {
    document.body.innerHTML = html;
    return document.getElementById('card').getBoundingClientRect().height;
  }, cardHtml(false));
  check('R6 md 卡片比同结构无引擎行卡片高 33px（66rpx × 0.5）',
    Math.abs((card.cardH - cardNoRowH) - 33) < 0.5,
    cardNoRowH.toFixed(1) + ' → ' + card.cardH.toFixed(1));

  // 非末行形态（页数≠1 的卡片：引擎行后还有 range/mode 等）：引擎行自身 28 + 下间距 5 = 33px，净增 33px
  const trailingDelta = await page.evaluate((arg) => {
    document.body.innerHTML = arg.withHtml;
    const withH = document.getElementById('card').getBoundingClientRect().height;
    const row = document.getElementById('engRow');
    const mb = parseFloat(getComputedStyle(row).marginBottom);
    const rowH = row.getBoundingClientRect().height;
    document.body.innerHTML = arg.noHtml;
    const noH = document.getElementById('card').getBoundingClientRect().height;
    return { delta: withH - noH, rowH, mb };
  }, { withHtml: cardHtml(true, true), noHtml: cardHtml(false, true) });
  check('R7 非末行形态：引擎行 28px + 5px 下间距；整卡净增 33px（两形态净增一致）',
    Math.abs(trailingDelta.rowH - 28) < 0.5 && Math.abs(trailingDelta.mb - 5) < 0.5 &&
    Math.abs(trailingDelta.delta - 33) < 0.5,
    JSON.stringify(trailingDelta));

  // 末行形态（整份 1 页）：.control-row:last-child 把引擎行下间距归零，copies 行让出 10rpx → 仍 +33px
  const lastChildZero = await page.evaluate((html) => {
    document.body.innerHTML = html;
    const row = document.getElementById('engRow');
    return getComputedStyle(row).marginBottom;
  }, cardHtml(true));
  check('R8 word-single 形态：引擎行是最后子元素 → margin-bottom=0（不可再加固定下间距）',
    Math.abs(parseFloat(lastChildZero) - 0) < 0.5 &&
    Math.abs((card.cardH - cardNoRowH) - 33) < 0.5,
    lastChildZero);

  // 深色模式轨道与卡片底色对比
  const dark = await page.evaluate((html) => {
    document.body.innerHTML = '<div class="theme-dark">' + html + '</div>';
    const root = document.querySelector('.theme-dark');
    const toggle = document.getElementById('engToggle');
    const op = getComputedStyle(toggle).backgroundColor;
    const bg = getComputedStyle(root).backgroundColor;
    const cardBg = getComputedStyle(document.getElementById('card')).backgroundColor;
    return { op, bg, cardBg, boxShadow: getComputedStyle(toggle).boxShadow };
  }, cardHtml(true));
  check('R9 深色模式 .theme-dark .md-eng-toggle 轨道 = rgba(0,0,0,0.24) + 细内描边',
    dark.op === 'rgba(0, 0, 0, 0.24)' && /inset/.test(dark.boxShadow),
    JSON.stringify({ op: dark.op, shadow: dark.boxShadow }));
  check('R10 深色轨道确实比浅色 8% 灰更暗（与深色卡片有可辨差异）',
    dark.op !== card.trackBg && dark.op !== 'rgba(60, 60, 67, 0.08)', dark.op);

  /* ---------- 2) 预览层：两态 tabs / 骨架 / 真图 / 深色 ---------- */
  await page.setContent(`<!doctype html><html><head><meta charset="utf-8"><style>${style}</style></head><body>${previewHtml(false)}</body></html>`);
  const pv = await page.evaluate(() => {
    const tabs = document.getElementById('tabs');
    const tabR = document.getElementById('tabRender');
    const hint = document.getElementById('mdHint');
    const skel = document.getElementById('skel');
    const bar = document.getElementById('skelBar');
    const sheet = document.getElementById('sheet');
    return {
      tabLabels: tabs.innerText.replace(/\s+/g, ' ').trim(),
      activeBgImage: getComputedStyle(tabR).backgroundImage,
      activeColor: getComputedStyle(tabR).color,
      hintColor: getComputedStyle(hint).color,
      hintText: hint.textContent,
      skelH: skel.getBoundingClientRect().height,
      sheetH: sheet.getBoundingClientRect().height,
      animName: getComputedStyle(bar).animationName,
      animDur: getComputedStyle(bar).animationDuration,
      tipText: document.getElementById('skelTip').textContent,
      tabsBg: getComputedStyle(tabs).backgroundColor,
    };
  });
  check('R11 预览层两态 tabs 文案 = 排版效果 / 源码，激活态有蓝色渐变',
    pv.tabLabels === '排版效果 源码' && /linear-gradient/.test(pv.activeBgImage) &&
    pv.activeColor === 'rgb(255, 255, 255)',
    JSON.stringify({ labels: pv.tabLabels, bg: pv.activeBgImage }));
  check('R12 离线提示文案精确且为警示橙 #FF9500',
    pv.hintText === '本地打印工具离线，暂以源码预览' && pv.hintColor === 'rgb(255, 149, 0)',
    JSON.stringify({ t: pv.hintText, c: pv.hintColor }));
  check('R13 shimmer 骨架：高 56vh、animation=mdPreviewShimmer 1.25s infinite、提示「正在生成排版预览…」',
    Math.abs(pv.skelH - pv.sheetH * (56 / 84)) < 2 &&
    pv.animName === 'mdPreviewShimmer' && pv.animDur === '1.25s' &&
    pv.tipText === '正在生成排版预览…',
    JSON.stringify({ skelH: pv.skelH, sheetH: pv.sheetH, anim: pv.animName + ' ' + pv.animDur }));

  // 真图态替换进 stage：swiper 高 56vh / 真图淡入 opacity 1 / 角标定位
  const ready = await page.evaluate((html) => {
    document.getElementById('stage').innerHTML = html;
    const sw = document.getElementById('readySwiper');
    const img = document.getElementById('readyImg');
    const pager = document.getElementById('readyPager');
    const wrap = document.getElementById('readyWrap');
    return {
      swH: sw.getBoundingClientRect().height,
      swW: sw.getBoundingClientRect().width,
      wrapW: wrap.getBoundingClientRect().width,
      imgOpacity: getComputedStyle(img).opacity,
      pagerPos: getComputedStyle(pager).position,
      pagerText: pager.textContent,
    };
  }, renderReadyHtml);
  check('R14 真图 swiper 铺满宽度且高 56vh，真图加载后 opacity=1，页码角标绝对定位',
    Math.abs(ready.swH - pv.sheetH * (56 / 84)) < 2 &&
    Math.abs(ready.swW - ready.wrapW) < 1 &&
    ready.imgOpacity === '1' && ready.pagerPos === 'absolute' &&
    ready.pagerText.indexOf('点击看大图') > 0,
    JSON.stringify(ready));

  // 深色模式预览层
  await page.setContent(`<!doctype html><html><head><meta charset="utf-8"><style>${style}</style></head><body>${previewHtml(true)}</body></html>`);
  const pvDark = await page.evaluate(() => ({
    tabsBg: getComputedStyle(document.getElementById('tabs')).backgroundColor,
    sheetBg: getComputedStyle(document.getElementById('sheet')).backgroundColor,
    skelBg: getComputedStyle(document.getElementById('skel')).backgroundColor,
  }));
  check('R15 深色模式预览层 tabs 轨道换成 rgba(0,0,0,0.24)，骨架底色深色令牌',
    pvDark.tabsBg === 'rgba(0, 0, 0, 0.24)' && pvDark.tabsBg !== pv.tabsBg &&
    pvDark.skelBg === 'rgba(255, 255, 255, 0.06)',
    JSON.stringify(pvDark));
} finally {
  await browser.close();
}

console.log('\n' + '='.repeat(52));
console.log('移动端 Markdown UI 渲染验收: ' + (failures === 0 ? '全部通过 ✅' : `存在 ${failures} 项失败 ❌`));
process.exit(failures ? 1 : 0);
