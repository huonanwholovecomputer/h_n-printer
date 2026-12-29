/* HN Cloud Print — Android App 打印流程（与小程序 index 页视觉对齐） */

// 2026-11-15：Excel（.xls/.xlsx）转为支持 —— 页数由本地打印工具转换后回报，
// 版式（纸张/缩放/页边距/打印区域）按工作簿自身的页面设置，与本地打印工具口径一致。
// 2026-12：演示文稿（.ppt/.pptx）转为支持 —— 本地打印工具用 PowerPoint / WPS 演示导出
// （云端顾客文件走 LibreOffice，每页一张幻灯片），页数与打印同源。
const SUPPORTED_EXTS = ['.pdf', '.doc', '.docx', '.wps', '.rtf', '.xls', '.xlsx', '.et',
  '.ppt', '.pptx', '.txt', '.csv', '.md',
  '.jpg', '.jpeg', '.png', '.bmp', '.gif', '.webp', '.tiff', '.tif'];
const IMAGE_EXTS = ['.jpg', '.jpeg', '.png', '.bmp', '.gif', '.webp', '.tiff', '.tif'];
const UNSUPPORTED_EXTS = ['.dwg', '.dxf'];
const MAX_FILES = 20;
const MAX_FILE_MB = 50;
const MAX_POLL_ATTEMPTS = 60;
// 2026-12：Markdown 转换引擎（与本地 converter.MD_ENGINES / 后端 order_files.md_engine 同一份清单）
const MD_ENGINE_CHOICES = ['auto', 'wkhtmltopdf', 'browser', 'pandoc'];
const MD_ENGINE_LABELS = { auto: '自动', wkhtmltopdf: 'wkhtml', browser: '浏览器', pandoc: 'Pandoc' };
const MD_PREVIEW_ENGINES = ['wkhtmltopdf', 'browser', 'pandoc'];
// 本地打印工具回传缩略图的上限（与后端 PREVIEW_MAX_PAGES=12 对齐）；更后面的页不下单前展示
const MD_PREVIEW_RENDER_CAP = 12;
// 上传超时上限（D5 最后一条）：给大文件 + 慢网留足时间，但"连上却收不到数据"时必须能退出来。
// 常量放在**本文件**（唯一使用者）：它是词法作用域，跨文件依赖 app.js 会让"单独加载本文件"的
// 守卫拿不到（历史守卫就是单独跑 print.js 的）——每个文件自带自己的超时常量，不需要垫片。
const UPLOAD_TIMEOUT_MS = 10 * 60 * 1000;

/* 兜底单价（🔴-C3）：**必须与后端 `printer-backend/pricing.json` 逐值一致**。
   /api/pricing 拿不到时就用它计价。旧值是 0.2 / 0.3（比权威低 33%/25%）——
   冷启动拉取失败时「复制价格」写进剪贴板的是**低于实收**的金额（提交时后端覆盖，
   不会多收/少收，但用户照这个数字转钱就会少给）。`pricingLoaded` 也从"只写不读"
   改为真读：未与云端同步过时，复制结果会明确提示按内置兜底单价计算。 */
const FALLBACK_SIMPLEX_PRICE = 0.3;
const FALLBACK_DUPLEX_PRICE = 0.4;
const FALLBACK_COLOR_SIMPLEX_PRICE = 0.4;
const FALLBACK_COLOR_DUPLEX_PRICE = 0.6;
const FALLBACK_COVER_PAGE_PRICE = 0.1;
const COLOR_MODE_CHOICES = ['grayscale', 'bw', 'color'];
const NUP_CHOICES = [1, 2, 4, 6, 8, 16];
const NUP_ALLOWED_EXTS = ['.pdf', '.doc', '.docx', '.docm', '.wps', '.rtf', '.odt', '.txt', '.csv', '.md', '.markdown'];

function nupAppliesFor(name) {
  const n = String(name || '').toLowerCase();
  const dot = n.lastIndexOf('.');
  return dot >= 0 && NUP_ALLOWED_EXTS.indexOf(n.slice(dot)) >= 0;
}
function normalizeColorMode(v) {
  const s = String(v || '').trim().toLowerCase();
  return COLOR_MODE_CHOICES.indexOf(s) >= 0 ? s : 'grayscale';
}
function normalizePagesPerSheet(v) {
  const n = parseInt(v, 10) || 1;
  return NUP_CHOICES.indexOf(n) >= 0 ? n : 1;
}
function nupPageCount(pages, nup) {
  const p = Math.max(0, parseInt(pages, 10) || 0);
  const n = normalizePagesPerSheet(nup);
  return (p > 0 && n > 1) ? Math.ceil(p / n) : p;
}

// 大图压缩阈值与压缩后最长边（对齐小程序"相册选择压缩图"体验）
const COMPRESS_IMAGE_THRESHOLD = 2 * 1024 * 1024; // 超过 2MB 的图片尝试压缩
const COMPRESS_MAX_SIDE = 1600;                    // 压缩后最长边上限（px）

const printState = {
  selectedFiles: [],
  pricingLoaded: false,
  deliveryEnabled: false,
  deliveryLocation: '1号楼北楼',
  deliveryLocations: ['1号楼北楼', '1号楼南楼', '图书馆', '教学楼E/F', '女生宿舍'],
  deliveryPercentages: { '1号楼北楼': 0, '1号楼南楼': 5, '图书馆': 15, '教学楼E/F': 20, '女生宿舍': 10 },
  deliveryPercent: 0,
  urgency: '低',
  urgencyOptions: ['低', '中', '高'],
  urgencyPrices: { '低': 0, '中': 0.08, '高': 0.15 },
  urgencyPrice: 0,
  coverPage: false,
  remark: '',               // 订单备注（选填，≤100 字）
  // S2-08（DS-19 / D-6 / D-7）：-1 立即删除；0 遵从服务器当前设置
  retentionHours: 0,
  retentionChoices: [{ hours: -1, label: '立即删除' }, { hours: 0, label: '遵从服务器管理' }],
  serverRetentionHours: 168,
  serverRetentionLabel: '7天后自动删除',
  retentionMaxHours: 168,
  privacyAgreed: false,
  simplexPrice: FALLBACK_SIMPLEX_PRICE,   // 黑白单面价（loadPricing 从 /api/pricing 同步，此值仅兜底）
  duplexPrice: FALLBACK_DUPLEX_PRICE,     // 黑白双面价（loadPricing 从 /api/pricing 同步，此值仅兜底）
  colorSimplexPrice: FALLBACK_COLOR_SIMPLEX_PRICE,
  colorDuplexPrice: FALLBACK_COLOR_DUPLEX_PRICE,
  coverPagePrice: FALLBACK_COVER_PAGE_PRICE,
  autoPrintEnabled: false,
  autoPrintGlow: false,
  adminPrintEnabled: false,  // 管理员自行打印（仅管理员可见）
  scheduleMode: 'now',
  scheduleDayIndex: 0,
  scheduleTime: '',
  countdownMin: 5,
  countdownSec: 0,
  submitting: false,
  _lastOrderResult: null,
  _fileListPx: 0,
  // 捆绑集合（2026-12）：多选模式开关 / 已勾选的 _uid 列表 / 折叠态（key = bundleId）
  bundleSelectMode: false,
  bundleSelection: [],
  bundleCollapsed: {},
  _wheelValues: { hour: 0, minute: 0, minuteValue: -1, cdMin: 5, cdSec: 0 },
};

/* ================= 文件身份 / 计时器归属 =================
   P1（审计 2026-12）：上传/轮询计时器与异步回调一律绑定**文件对象**（`f._uploadTimer`
   / `f._pollTimer`），不再用 `selectedFiles[idx]` 索引表。
   旧实现以索引为键，而 removeFile 用 splice 删除元素、后续元素全部前移，于是：
     · 上传进度/轮询计时器按旧下标停 → 停到别人的、把自己的留成野定时器；
     · `refreshSinglePage(idx)` / `startPageCountPoll(idx, …)` 按旧下标重查
       `selectedFiles[idx]` → 作用到**别的文件**上；页数轮询还会因 fileId 不匹配
       在首次回调即自停，该文件页数永远停在「分析中」。
   （注：`onload` 闭包持有的是文件**对象引用**，故 fileId/页数本身不会错写 ——
     实测见 tests/audit_2026_12/verify_frontend_legacy.js。）
   现统一为：文件携带稳定 `_uid`，异步回调用 `fileIndexOf(f)` 现算下标，
   文件已被删除则整份丢弃结果。 */
let _fileUidSeq = 0;
function _nextFileUid() { _fileUidSeq += 1; return _fileUidSeq; }
// 捆绑集合 id 序号（id 还需拼时间戳，见 bundleSelectedFiles）
let _bundleSeq = 0;
/** 文件对象 → 当前下标（已删除返回 -1）。异步回调必须用它现算，绝不复用闭包里的旧下标。 */
function fileIndexOf(f) { return f ? printState.selectedFiles.indexOf(f) : -1; }
/** 文件是否仍在列表中（删除后迟到的异步结果一律丢弃）。 */
function fileAlive(f) { return fileIndexOf(f) >= 0; }

/* ================= 初始化 ================= */

// S1-09：定价刷新轮询句柄（自调度，见 app.js 的 createPollScheduler）
let pricingPoll = null;

/**
 * 取轮询自调度器。正式实现是 app.js 的 createPollScheduler（页面里 app.js 先加载）；
 * 但本文件在若干**单元测试夹具**里会被单独加载（没有 app.js），此时用一个契约相同的
 * 极简兜底：一样是「上一轮落定后才排下一轮 + 失败 1.5× 退避（上限 5 分钟）+ 成功回基线」。
 * 这样"少一个全局函数"不会让页数轮询/定价轮询整个不工作。
 */
function _pollScheduler(taskFn, baseDelayMs) {
  if (typeof createPollScheduler === 'function') {
    return createPollScheduler(taskFn, baseDelayMs);
  }
  const base = Math.max(1, Number(baseDelayMs) || 5000);
  let delay = base;
  let stopped = false;
  let timer = null;
  const tick = () => {
    if (stopped) return;
    let settled = false;
    const done = (ok) => {
      if (settled) return;
      settled = true;
      if (stopped) return;
      delay = (ok === false) ? Math.min(Math.round(delay * 1.5), 300000) : base;
      timer = setTimeout(tick, delay);
    };
    try {
      const ret = taskFn(done);
      if (ret && typeof ret.then === 'function') ret.then(() => done(true), () => done(false));
    } catch (e) {
      done(false);
    }
  };
  return {
    start() { if (stopped) return; stopped = false; delay = base; tick(); },
    stop() { stopped = true; if (timer) { clearTimeout(timer); timer = null; } },
    isRunning() { return !stopped; },
  };
}

function initPrintPage() {
  setupFileInput();
  setupPrintButtons();
  loadPricing();
  loadPrivacyPrefs();       // S2-08：同意/保留期偏好从 localStorage 恢复（首次使用自动弹一次告知）
  loadRetentionOptions();   // S2-08：保留期选项以服务端口径为准（失败用本地兜底）
  setupPrivacyConsent();
  // 每 5 分钟顺带刷新定价（单双面/首页/派送/加急），保证与服务器 pricing.json 一致。
  // S1-09：自调度（上一轮落定后才排下一轮；失败 1.5× 退避、成功恢复 5 分钟基线）
  pricingPoll = _pollScheduler(async () => {
    const ok = await loadPricing();
    if (ok === false) throw new Error('pricing poll failed');
  }, 5 * 60 * 1000);
  pricingPoll.start();
  refreshPrintRoleUI();
  buildScheduleDays();
  scheduleMeasureSoon();
  pageReady();
}

function onPrintTabShown() {
  refreshPrintRoleUI();
  scheduleMeasureSoon();
}

/* ================= 文件保留与隐私（S2-08 / 2026-10-26 改为一次性告知） =================
   告知只在**首次使用**弹一次，确认后写 localStorage 永久记住（清缓存/重装才会重问）；
   之后不再常驻整张卡片、也不每单重新勾选。日常只留一行「文件保留」入口（小弹层里改保留期/重看说明）。
   保留期偏好同样持久化，下次启动沿用。提交时把最终模式随订单一起发（服务端以提交时为准），
   上传时也带一份供立即删除使用。 */
const PRIVACY_AGREE_KEY = 'hn_privacy_agreed_v1';
const PRIVACY_RETENTION_KEY = 'hn_retention_hours_v1';

function retentionLabel(hours) {
  const h = Number(hours) || 0;
  if (h < 0) return '立即删除';
  if (h === 0) return '遵从服务器管理';
  if (h < 24) return h + ' 小时';
  if (h % 24 === 0) return (h / 24) + ' 天';
  return h + ' 小时';
}

function serverRetentionLabel(hours) {
  const h = Math.max(0, Number(hours) || 0);
  if (h === 0) return '不自动删除';
  if (h % 24 === 0) return (h / 24) + '天后自动删除';
  return h + '小时后自动删除';
}

// 常驻那一行的文案：「立即删除」/「遵从服务器管理（7天后自动删除）」
function retentionEntryText(hours, serverLabel) {
  if (Number(hours) === -1) return '立即删除';
  const label = serverLabel || printState.serverRetentionLabel || '';
  return label ? ('遵从服务器管理（' + label + '）') : '遵从服务器管理';
}

// 从 localStorage 恢复「是否已同意」「保留期偏好」；首次使用（从未同意）自动弹一次告知。
function loadPrivacyPrefs() {
  let agreed = false;
  try { agreed = localStorage.getItem(PRIVACY_AGREE_KEY) === '1'; } catch (e) {}
  let hours = 0;
  try {
    const raw = localStorage.getItem(PRIVACY_RETENTION_KEY);
    if (raw === '-1' || raw === '0') hours = Number(raw);
  } catch (e) {}
  printState.privacyAgreed = agreed;
  printState.retentionHours = hours;
  renderRetentionEntry();
  if (!agreed) openPrivacySheet();
}

function renderRetentionEntry() {
  const el = document.getElementById('retentionEntryValue');
  if (el) el.textContent = retentionEntryText(printState.retentionHours);
}

function renderPrivacySheetState() {
  const btn = document.getElementById('privacyAgreeBtn');
  const footnote = document.getElementById('privacySheetFootnote');
  if (btn) btn.textContent = printState.privacyAgreed ? '完成' : '我已阅读并同意';
  if (footnote) footnote.style.display = printState.privacyAgreed ? 'none' : '';
}

function openPrivacySheet() {
  renderRetentionChips();
  renderPrivacySheetState();
  openModal('privacySheet');
}

function closePrivacySheet() {
  closeModal('privacySheet');
}

// 首次（且仅首次）确认：写 localStorage，之后永久记住（清缓存/重装才会重问）
function agreePrivacy() {
  if (!printState.privacyAgreed) {
    try { localStorage.setItem(PRIVACY_AGREE_KEY, '1'); } catch (e) {}
    printState.privacyAgreed = true;
  }
  renderPrivacySheetState();
  closePrivacySheet();
}

async function loadRetentionOptions() {
  try {
    const r = await api('/api/retention_config');
    const d = (r && r.data) || {};
    if (!(r.status === 200 && d.success)) return;
    const maxH = Number(d.max_retention_hours) || 168;
    const serverH = Number(d.server_retention_hours);
    const srv = Number.isFinite(serverH) ? Math.max(0, serverH) : 168;
    const label = serverRetentionLabel(srv);
    const choices = [{ hours: -1, label: '立即删除' },
                     { hours: 0, label: '遵从服务器管理' }];
    // 2026-10-26（用户现场）：全局保留期会被管理员随时改（9天→7天）⇒ 由 30s 轮询顺带刷新，
    // 只在值真的变了才重绘，避免每轮 innerHTML。
    const changed = JSON.stringify(choices) !== JSON.stringify(printState.retentionChoices)
      || maxH !== printState.retentionMaxHours
      || srv !== printState.serverRetentionHours
      || label !== printState.serverRetentionLabel;
    printState.retentionChoices = choices;
    printState.retentionMaxHours = maxH;
    printState.serverRetentionHours = srv;
    printState.serverRetentionLabel = label;
    if (!choices.some(c => c.hours === printState.retentionHours)) {
      printState.retentionHours = 0;
    }
    if (changed) renderRetentionChips();
    else renderRetentionEntry();
  } catch (e) { /* 保留内置两档 */ }
}

function renderRetentionChips() {
  const box = document.getElementById('retentionChips');
  if (!box) return;
  box.innerHTML = printState.retentionChoices.map(c =>
    '<view class="privacy-chip' + (c.hours === printState.retentionHours ? ' privacy-chip-active' : '') +
    '" onclick="selectRetention(' + c.hours + ')">' + escHtml(c.label) + '</view>').join('');
  const hint = document.getElementById('retentionHintText');
  if (hint) {
    hint.innerHTML =
      '<text class="privacy-retention-hint-line">立即删除：打印完成后立即从服务器删除。</text>' +
      '<text class="privacy-retention-hint-line">遵从服务器管理：遵从服务器当前设置，当前设置为“' +
      escHtml(printState.serverRetentionLabel) + '”。</text>' +
      '<text class="privacy-retention-hint-line">你也可以在「我 → 我的文件」提前删除（正在打印或排队的文件需等订单结束）。</text>';
  }
  document.querySelectorAll('.privacy-server-retention-label').forEach(node => {
    node.textContent = printState.serverRetentionLabel;
  });
  renderRetentionEntry();
  renderPrivacySheetState();
}

function selectRetention(hours) {
  const h = Number(hours) || 0;
  if (h !== -1 && h !== 0) return;
  printState.retentionHours = h;
  // 保留期偏好持久化：下次启动沿用（用户随时还能再改）
  try { localStorage.setItem(PRIVACY_RETENTION_KEY, String(h)); } catch (e) {}
  renderRetentionChips();
}

function setupPrivacyConsent() {
  const row = document.getElementById('privacyEntryRow');
  if (row && !row._wired) {
    row._wired = true;
    row.addEventListener('click', () => openPrivacySheet());
  }
  const link = document.getElementById('privacyNoticeLink');
  if (link && !link._wired) {
    link._wired = true;
    link.addEventListener('click', (e) => {
      e.stopPropagation();
      openPrivacyNotice();
    });
  }
  renderRetentionChips();
}

function openPrivacyNotice() {
  openModal('privacyNoticeModal');
}

let _printEntrancePlayed = false;

// 打印页入场调度表（锚定页面加载时刻，0s 起逐 0.1s 递增。
// 小程序端为等待元素加载额外加了 0.5s 起步延迟，APP 无此问题 → 已取消。）
const PRINT_ENTRANCE = [
  ['headerArea', 0],
  ['printerStatus', 0.1],
  ['deviceSelectCard', 0.15],   // 可接单设备：位于状态栏与文件区之间
  ['fileSection', 0.2],
  ['extParamsCard', 0.3],
  ['remarkCard', 0.35],
  ['autoPrintSection', 0.4],
  ['adminPrintSection', 0.5],
  ['privacyEntryRow', 0.55],    // 文件保留一行：夹在管理员开关与提交按钮之间（2026-11-01 补入场）
  ['submitArea', 0.6],
];

// 播放单个卡片入场：到点且可见 → 加无延迟动画类；仍隐藏（角色未加载）→ 标记待播
function playCardEntrance(el) {
  if (!el || el._entranceDone) return;
  if (el.style.display === 'none') { el._entrancePending = true; return; }
  el._entranceDone = true;
  el._entrancePending = false;
  el.classList.remove('card-preload');
  el.classList.add('entrance-play');
  // 播放结束立即移除动画类：entrance-play 是 CSS animation，残留类会在
  // 切 tab 重显（display:none→block）时重播动画 → 入场动画只允许启动时播放一次。
  const done = () => {
    el.classList.remove('entrance-play');
    el.removeEventListener('animationend', done);
  };
  el.addEventListener('animationend', done);
}

// 页面就绪：按页面加载时刻调度入场（表里逐项递增；含 deviceSelectCard 这种异步显隐的）；全部结束后清理入场类（切 tab 不重放）
function pageReady() {
  if (_printEntrancePlayed) return;
  _printEntrancePlayed = true;
  PRINT_ENTRANCE.forEach(([id, at]) => {
    const el = document.getElementById(id);
    if (!el) return;
    setTimeout(() => playCardEntrance(el), at * 1000);
  });
  // 最后一个槽位 0.6s + 动画 0.5s + 余量 → 清理，避免隐藏/重显时动画重放
  setTimeout(() => {
    document.querySelectorAll('#page-print .card-preload, #page-print .entrance-play').forEach(el => {
      // 设备卡片数据异步到达（可能晚于清理时刻）：保留待播状态，由 renderDeviceList 显示时补播
      if (el.id === 'deviceSelectCard') return;
      el._entranceDone = true;
      el._entrancePending = false;
      el.classList.remove('card-preload', 'entrance-play');
    });
  }, 2200);
}

function scheduleMeasureSoon() {
  setTimeout(() => measureAll(), 80);
  setTimeout(() => measureAll(), 400);
}

// 管理员专属卡片显示：仅切换 display；若该卡片在预定入场时刻仍隐藏（角色未加载），
// 显示时立即补播入场（无额外延迟）
function showAdminOnlySection(el) {
  if (!el) return;
  const show = state.role === 'admin';
  el.style.display = show ? '' : 'none';
  if (show && el._entrancePending) playCardEntrance(el);
}

function refreshPrintRoleUI() {
  const coverSw = document.getElementById('coverSwitch');
  const coverTag = document.getElementById('coverPriceTag');
  const coverReq = document.getElementById('coverRequiredTag');
  if (state.role === 'user') {
    printState.coverPage = true;
    coverSw.classList.add('switch-on');
    coverSw.classList.add('locked');
    coverTag.style.display = '';
    coverReq.style.display = '';
  } else {
    coverSw.classList.remove('locked');
    coverReq.style.display = 'none';
  }
  // 管理员专属卡片（无障碍打印 / 管理员自行打印）统一显示逻辑：
  // 入场由 pageReady 按加载时刻调度；此处仅切换可见性并处理"到点仍隐藏"的补播
  showAdminOnlySection(document.getElementById('autoPrintSection'));
  showAdminOnlySection(document.getElementById('adminPrintSection'));
  updateCoverPrice();
  updateScheduleUI();
}

/* ================= 文件选择 ================= */

function setupFileInput() {
  document.getElementById('addFileBtn').addEventListener('click', () => {
    if (state.role === 'guest') {
      showToast('请先兑换许可密钥后再选择文件');
      return;
    }
    document.getElementById('fileInput').click();
  });
  document.getElementById('fileInput').addEventListener('change', async (e) => {
    let compressedCount = 0;
    for (const file of e.target.files) {
      if (printState.selectedFiles.length >= MAX_FILES) {
        showToast('最多 20 个文件');
        break;
      }
      const name = file.name || '';
      const size = file.size || 0;
      if (size > MAX_FILE_MB * 1024 * 1024) {
        showToast('文件超过 50MB 限制');
        continue;
      }
      const ext = name.slice(name.lastIndexOf('.')).toLowerCase();
      if (!ext || ext === '.') { showToast('不支持的文件格式'); continue; }
      const isImage = IMAGE_EXTS.includes(ext);
      const isUnsupported = UNSUPPORTED_EXTS.includes(ext);
      if (!SUPPORTED_EXTS.includes(ext) && !isUnsupported) {
        showToast('不支持 ' + ext + ' 格式');
        continue;
      }
      // 大图自动压缩（对齐小程序"相册选择压缩图"体验）：超过 2MB 的图片先尝试 canvas 压缩，
      // 压缩失败（无法解码等）回退原文件上传，不直接拦截。
      // 注意局部变量不能叫 uploadFile（会遮蔽全局上传函数）
      let fileToUpload = file;
      let uploadSize = size;
      if (isImage && size > COMPRESS_IMAGE_THRESHOLD) {
        const cf = await compressImageFile(file);
        if (cf) { fileToUpload = cf; uploadSize = cf.size; compressedCount++; }
      }
      const fi = {
        _uid: _nextFileUid(),   // 稳定身份：异步回调按它/对象本身定位，不用索引
        name, size: uploadSize, file: fileToUpload,
        sizeDisplay: (uploadSize / 1024).toFixed(1),
        fileId: null, uploading: true, progress: 0, failed: false,
        copies: 1,
        rangeLines: [{ value: '', error: '' }],
        pageRange: '',
        // 「排除末尾空白页」/「封面单独打印」两个**每文件**开关（契约 2026-11-02）。
        // 注意：与订单级 cover_page（打印首页信息附加费）毫无关系，别复用字段/文案。
        excludeBlankTail: true,                         // 自动检测末尾空白页并排除（默认开）→ blank_tail_exclude(0/1)
        simplexEnabled: false,                          // → 提交体 simplex_pages（勾选且合法才传）
        simplexLines: [{ value: '', error: '' }],       // 多行单面页输入（与 rangeLines 同一套交互）
        simplexPages: '',                               // 校验后合并的 "1,16-23"（空 = 关闭）
        simplexFocusLine: -1,                           // 待恢复焦点的行下标（-1 = 无），重绘后消费一次
        simplexEditing: false,                          // 正在编辑（false 且已有值 → 收起成一行摘要）
        duplex: isImage ? 'off' : 'on',
        colorMode: 'grayscale',
        collate: true,
        pagesPerSheet: 1,
        imageOrientation: 'auto',
        mdEngine: 'auto',                // 仅 .md 生效：auto|wkhtmltopdf|browser|pandoc
        previewReady: false,             // 仅 .md：本地工具渲染图是否就绪（/api/file_page 回报）
        previewPages: 0,                 // 仅 .md：该引擎可预览的页数
        isImage, excelWarning: isUnsupported, unsupportedFormat: false,
        pageCount: 0, pageCountStatus: '', singlePage: false,
        entering: true, removing: false,
      };
      printState.selectedFiles.push(fi);
      // 新文件是独立项：重算一次集合派生字段（集合序号按出现顺序，可能会变）
      _recomputeBundles(printState.selectedFiles);
      renderFileList();
      updateFileBadge(true);
      uploadFile(printState.selectedFiles.length - 1);
    }
    if (compressedCount > 0) showToast(compressedCount + ' 张大图已自动压缩后上传');
    e.target.value = '';
  });
}

/* 大图压缩：canvas 缩放 + JPEG 渐进降质，目标 ≤ 2MB（对齐小程序压缩上传体验）。
   返回新 File（.jpg）或 null（解码/压缩失败，回退原文件） */
async function compressImageFile(file) {
  try {
    const bitmap = await createImageBitmap(file);
    let { width, height } = bitmap;
    const maxSide = Math.max(width, height);
    if (maxSide > COMPRESS_MAX_SIDE) {
      const ratio = COMPRESS_MAX_SIDE / maxSide;
      width = Math.max(1, Math.round(width * ratio));
      height = Math.max(1, Math.round(height * ratio));
    }
    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    const ctx = canvas.getContext('2d');
    ctx.drawImage(bitmap, 0, 0, width, height);
    if (bitmap.close) bitmap.close();
    let quality = 0.85;
    let blob = await new Promise(res => canvas.toBlob(res, 'image/jpeg', quality));
    while (blob && blob.size > COMPRESS_IMAGE_THRESHOLD && quality > 0.4) {
      quality -= 0.1;
      blob = await new Promise(res => canvas.toBlob(res, 'image/jpeg', quality));
    }
    if (blob && blob.size < file.size) {
      const newName = file.name.replace(/\.[^.]+$/, '') + '.jpg';
      return new File([blob], newName, { type: 'image/jpeg', lastModified: Date.now() });
    }
  } catch (e) { /* 解码失败（如 TIFF）→ 回退原文件 */ }
  return null;
}

/* ================= 文件列表渲染（小程序类名） ================= */

function fileCardStatusHTML(f) {
  if (f.uploading) {
    return `
      <view class="upload-row"><text class="status-label uploading">上传中…</text><text class="upload-pct">${f.progress}%</text></view>
      <view class="progress-track"><view class="progress-fill" style="width:${f.progress}%"></view></view>`;
  }
  if (f.failed) {
    return `
      <view class="file-retry-row">
        <text class="status-label failed">上传失败</text>
        <text class="file-retry-btn" data-action="retry">重试</text>
      </view>`;
  }
  if (f.excelWarning) {
    return `<text class="status-label warn">该文件类型不支持自动打印，请联系管理员</text>`;
  }
  if (f.fileId) {
    let bar = '';
    if (!f.isImage && !f.excelWarning) {
      if (f.pageCountStatus === 'analyzing') {
        bar = `<view class="page-analysis-bar"><view class="analysis-dot-pulse"></view><text class="analysis-text">正在分析页数，本地打印工具转换中…</text></view>`;
      } else if (f.pageCountStatus === 'offline') {
        bar = `<view class="page-analysis-bar offline"><text class="analysis-dot-warn">⚠</text><text class="analysis-text">本地打印工具离线，无法返回总页数</text></view>`;
      } else if (f.pageCountStatus === 'confirmed' && f.pageCount > 0) {
        bar = `<view class="page-analysis-bar confirmed"><text class="analysis-dot-done">✓</text><text class="analysis-text">共 ${f.pageCount} 页</text></view>`;
      }
    }
    return `<text class="status-label done">已上传</text>${bar}`;
  }
  return '';
}

function fileControlsHTML(f) {
  if (f.excelWarning || f.unsupportedFormat) return '';
  const _cm = normalizeColorMode(f.colorMode);
  const _nup = nupAppliesFor(f.name) ? normalizePagesPerSheet(f.pagesPerSheet) : 1;
  const _collate = f.collate !== false;
  const _showCollate = !f.isImage && (Number(f.copies) || 1) > 1 && !f.singlePage && f.pageCount !== 1;
  let html = `
    <view class="control-row">
      <text class="control-label">份数</text>
      <view class="stepper">
        <view class="stepper-btn ${f.copies <= 1 ? 'stepper-disabled' : ''}" data-action="copies-minus" data-hover="stepper-hover">−</view>
        <input class="stepper-input" type="number" min="1" max="99" value="${f.copies}" disabled>
        <view class="stepper-btn" data-action="copies-plus" data-hover="stepper-hover">+</view>
      </view>
    </view>`;
  if (_showCollate) {
    html += `
      <view class="control-row">
        <text class="control-label">对照</text>
        <view class="duplex-toggle">
          <view class="duplex-slider ${!_collate ? 'slider-right' : ''}"></view>
          <view class="duplex-opt ${_collate ? 'opt-active' : ''}" data-action="collate" data-value="1">对照 1,2,3</view>
          <view class="duplex-opt ${!_collate ? 'opt-active' : ''}" data-action="collate" data-value="0">非对照 1,1,1</view>
        </view>
      </view>`;
  }
  html += `
    <view class="control-row">
      <text class="control-label">颜色</text>
      <view class="img-ori-toggle">
        <view class="img-ori-slider ${_cm === 'bw' ? 'slider-landscape' : ''} ${_cm === 'color' ? 'slider-portrait' : ''}"></view>
        <view class="img-ori-opt ${_cm === 'grayscale' ? 'opt-active' : ''}" data-action="color-mode" data-value="grayscale">灰度</view>
        <view class="img-ori-opt ${_cm === 'bw' ? 'opt-active' : ''}" data-action="color-mode" data-value="bw">纯黑白</view>
        <view class="img-ori-opt ${_cm === 'color' ? 'opt-active' : ''}" data-action="color-mode" data-value="color">彩色</view>
      </view>
    </view>`;
  if (nupAppliesFor(f.name) && f.pageCount !== 1) {
    const nupOpts = NUP_CHOICES.map(n =>
      `<view class="nup-chip ${_nup === n ? 'nup-chip-active' : ''}" data-action="nup" data-value="${n}">${n === 1 ? '1页' : (n + '合1')}</view>`
    ).join('');
    html += `
      <view class="control-row">
        <text class="control-label">版面</text>
        <view class="nup-chips">${nupOpts}</view>
      </view>`;
  }
  // 2026-12：仅 .md 显示「引擎」一行（四档：自动 / wkhtml / 浏览器 / Pandoc）
  if (isMdFileName(f.name)) {
    const curEngine = mdEngineOf(f);
    const curPos = Math.max(0, MD_ENGINE_CHOICES.indexOf(curEngine));
    const availEngines = mdEnginesForCurrentDevice();
    const engineOpts = MD_ENGINE_CHOICES.map(e => {
      const disabled = availEngines.indexOf(e) < 0;
      return `<view class="md-engine-opt ${e === curEngine ? 'opt-active' : ''} ${disabled ? 'md-engine-opt-disabled' : ''}" data-action="md-engine" data-value="${e}">${MD_ENGINE_LABELS[e]}</view>`;
    }).join('');
    html += `
      <view class="control-row">
        <text class="control-label">引擎</text>
        <view class="md-engine-toggle">
          <view class="md-engine-slider slider-pos-${curPos}"></view>
          ${engineOpts}
        </view>
      </view>`;
  }
  if (f.isImage) {
    html += `
      <view class="control-row">
        <text class="control-label">方向</text>
        <view class="img-ori-toggle">
          <view class="img-ori-slider ${f.imageOrientation === 'landscape' ? 'slider-landscape' : ''} ${f.imageOrientation === 'portrait' ? 'slider-portrait' : ''}"></view>
          <view class="img-ori-opt ${!f.imageOrientation || f.imageOrientation === 'auto' ? 'opt-active' : ''}" data-action="ori" data-value="auto">自动</view>
          <view class="img-ori-opt ${f.imageOrientation === 'landscape' ? 'opt-active' : ''}" data-action="ori" data-value="landscape">横向</view>
          <view class="img-ori-opt ${f.imageOrientation === 'portrait' ? 'opt-active' : ''}" data-action="ori" data-value="portrait">竖向</view>
        </view>
      </view>`;
  } else if (f.pageCount !== 1) {
    const known = f.pageCountStatus === 'confirmed' && f.pageCount > 0;
    // 对齐小程序：输入区常驻渲染（页数确认后带 state-collapsed 收起过渡），摘要仅在确认后显示
    const linesMaxH = ((f.rangeLines.length) * 100 + 20) * (100 / 750);
    html += `
      <view class="control-row range-control-multi">
        <text class="control-label">范围</text>
        <view class="range-lines-wrap">
          <view class="range-unknown-warn ${known ? 'range-warn-collapsed' : ''}">⚠ 文档页数未知，若页数范围错误，该任务会直接记为"被打回"</view>
          <view class="range-inputs-state ${known ? 'state-collapsed' : ''}" style="max-height:${linesMaxH.toFixed(3)}cqw">
            ${f.rangeLines.map((line, li) => `
              <view class="range-line-row ${line.entering ? 'range-line-entering' : ''}">
                <input class="range-line-input ${line.error ? 'range-input-err' : ''}" data-action="range-line" data-line="${li}"
                  value="${escHtml(line.value)}" placeholder="请输入第${li + 1}个页面范围(如1-5或7)">
                ${line.error ? `<text class="range-err-msg range-line-err">${escHtml(line.error)}</text>` : ''}
              </view>`).join('')}
          </view>
          ${known ? `
          <view class="range-summary-trigger" data-action="open-range">
            <text class="range-summary-text ${f.pageRange ? '' : 'range-summary-all'}">${escHtml(f.pageRange ? '已选 ' + f.pageRange : '全部页')}</text>
            <text class="range-summary-arrow">›</text>
          </view>` : ''}
        </view>
      </view>`;
    // 「页码范围」下方两个每文件开关（契约 §6）。开关用独立的 data-file-sw + 专用点击监听，
    // 不接入订单级 data-sw / bindSwitchDrags 那条滑动派发链（避免误伤订单级开关）。
    const simplexOff = simplexDisabledFor(f);
    html += `
      <view class="control-row file-switch-row">
        <view class="file-switch-text">
          <text class="file-switch-title">自动检测末尾空白页并排除</text>
          <text class="file-switch-desc">出纸前由打印端检测并排除末尾连续空白页，费用按实际打印页数结算</text>
        </view>
        <view class="ios-switch file-switch ${f.excludeBlankTail ? 'switch-on' : ''}" data-file-sw="blank-tail" role="switch" aria-checked="${f.excludeBlankTail ? 'true' : 'false'}">
          <view class="switch-thumb"></view>
        </view>
      </view>
      <view class="control-row file-switch-row ${simplexOff ? 'file-switch-disabled' : ''}">
        <view class="file-switch-text">
          <text class="file-switch-title">封面单独打印</text>
          <text class="file-switch-desc">${simplexOff ? '单面打印时该功能不生效' : '填写的页按单面出纸，其余页仍按上面的模式打印'}</text>
        </view>
        <view class="ios-switch file-switch ${f.simplexEnabled && !simplexOff ? 'switch-on' : ''}" data-file-sw="simplex" role="switch" aria-checked="${f.simplexEnabled && !simplexOff ? 'true' : 'false'}">
          <view class="switch-thumb"></view>
        </view>
      </view>
      ${(f.simplexEnabled && !simplexOff)
        ? ((f.simplexEditing || !f.simplexPages)
          ? `
      <view class="simplex-editor">
        <view class="simplex-lines">
          ${(f.simplexLines || []).map((line, li) => `
            <view class="range-line-row">
              <input class="range-line-input ${line.error ? 'range-input-err' : ''}" data-action="simplex-line" data-line="${li}"
                value="${escHtml(line.value)}" placeholder="如 1 或 1,16-23">
              ${line.error ? `<text class="range-err-msg range-line-err">${escHtml(line.error)}</text>` : ''}
            </view>`).join('')}
        </view>
      </view>`
          : `
      <view class="simplex-editor">
        <view class="range-summary-trigger simplex-summary" data-action="edit-simplex">
          <text class="range-summary-text">单面页: ${escHtml(f.simplexPages)}</text>
          <text class="range-summary-arrow">›</text>
        </view>
      </view>`)
        : ''}`;
    // 对齐小程序：模式行始终渲染，单页时收起淡出（保留过渡，卡片高度平滑变化）
    html += `
      <view class="control-row mode-row ${f.singlePage ? 'mode-row-collapsed' : ''}">
        <text class="control-label">模式</text>
        <view class="duplex-toggle">
          <view class="duplex-slider ${f.duplex === 'on' ? 'slider-right' : ''}"></view>
          <view class="duplex-opt ${f.duplex === 'off' ? 'opt-active' : ''}" data-action="duplex" data-value="off">单面</view>
          <view class="duplex-opt ${f.duplex === 'on' ? 'opt-active' : ''}" data-action="duplex" data-value="on">双面</view>
        </view>
      </view>`;
  }
  return html;
}

/* 上传进度只改这两个节点，不整表重渲染：
   innerHTML 重建会让 card-entering 的入场动画每 500ms 重播一次（上传中卡片反复"展开淡入"），
   也白白重建整棵卡片 DOM（滚动时更卡）。节点还没渲染出来时退回整表渲染。 */
function updateUploadProgressDOM(f) {
  const idx = fileIndexOf(f);
  const card = document.querySelectorAll('#fileList .file-card')[idx];
  const pct = card && card.querySelector('.upload-pct');
  const fill = card && card.querySelector('.progress-fill');
  if (!pct || !fill) { renderFileList(); return; }
  pct.textContent = f.progress + '%';
  fill.style.width = f.progress + '%';
}

function renderFileList() {
  ensureFileToolbar();
  const container = document.getElementById('fileList');
  container.innerHTML = printState.selectedFiles.map((f, i) => fileCardHTML(f, i)).join('');
  // 入场动画结束后清除 entering
  if (printState.selectedFiles.some(f => f.entering)) {
    setTimeout(() => {
      let changed = false;
      printState.selectedFiles.forEach(f => { if (f.entering) { f.entering = false; changed = true; } });
      if (changed) renderFileList();
    }, 800);
  }
  recalcFileListHeight();
  bindToggleDrags();
  updateFileToolbar();
  // 单面页输入行重绘后恢复焦点/光标（整表 innerHTML 重建会丢 focus；只在本卡片可行时恢复）
  printState.selectedFiles.forEach((f, i) => {
    if (!f || !(f.simplexFocusLine >= 0)) return;
    const card = container.children[i];
    const inp = card ? card.querySelectorAll('[data-action="simplex-line"]')[f.simplexFocusLine] : null;
    f.simplexFocusLine = -1;
    if (inp) {
      try { inp.focus(); inp.setSelectionRange(inp.value.length, inp.value.length); } catch (err) {}
    }
  });
}

// 模式/方向滑块：按住拖动（拖动中跟手，松手吸附到最近档位；纯点击仍走原切换）
function bindToggleDrags() {
  document.querySelectorAll('#fileList .duplex-toggle, #fileList .img-ori-toggle').forEach(toggle => {
    if (toggle._dragBound) return;
    toggle._dragBound = true;
    const slider = toggle.querySelector('.duplex-slider, .img-ori-slider');
    if (!slider) return;
    const opts = [...toggle.querySelectorAll('[data-value]')];
    if (opts.length < 2) return;
    let pointerId = null, startX = 0, startY = 0, dragging = false, moved = false, startPx = 0, segPx = 0;
    const syncValue = (idx) => {
      const val = opts[idx].dataset.value;
      const card = toggle.closest('.file-card');
      const cardIdx = [...document.querySelectorAll('#fileList .file-card')].indexOf(card);
      if (cardIdx < 0) return;
      if (toggle.classList.contains('duplex-toggle')) setDuplex(cardIdx, val);
      else setOrientation(cardIdx, val);
    };
    toggle.addEventListener('pointerdown', (e) => {
      if (e.button !== undefined && e.button !== 0) return;
      pointerId = e.pointerId;
      try { toggle.setPointerCapture(e.pointerId); } catch (err) { /* 兼容 */ }
      startX = e.clientX; startY = e.clientY;
      dragging = true; moved = false;
      const r = toggle.getBoundingClientRect();
      segPx = r.width / opts.length;
      const cur = opts.findIndex(o => o.classList.contains('opt-active'));
      startPx = Math.max(0, cur) * segPx;
    });
    toggle.addEventListener('pointermove', (e) => {
      if (!dragging || e.pointerId !== pointerId) return;
      const dx = e.clientX - startX;
      const dy = e.clientY - startY;
      if (!moved) {
        if (Math.abs(dx) < 6 && Math.abs(dy) < 6) return;
        if (Math.abs(dx) <= Math.abs(dy)) { dragging = false; return; } // 纵向交给页面滚动
        moved = true;
        gestureBus.horizontal = true;
      }
      const r = toggle.getBoundingClientRect();
      segPx = r.width / opts.length;
      let offsetPx = Math.max(0, Math.min(r.width - segPx, startPx + dx));
      // 平滑磁力：进入磁吸区（±40% 段宽）后向档位中心施加拉力，
      // 越接近拉力越大（线性衰减），不瞬移；松手时才完全吸附
      const nearest = Math.round(offsetPx / segPx) * segPx;
      const zone = segPx * 0.40;
      const dist = nearest - offsetPx;
      if (Math.abs(dist) < zone) {
        const t = Math.abs(dist) / zone; // 0=档位中心，1=磁吸区边缘
        offsetPx += dist * (1 - t);
      }
      slider.style.transition = 'none';
      slider.style.transform = 'translateX(' + offsetPx + 'px)';
    });
    const endDrag = (e) => {
      if (!dragging) { pointerId = null; return; }
      dragging = false; pointerId = null;
      gestureBus.horizontal = false;
      if (!moved) return; // 纯点击：保留原 data-action 点击切换
      const r = toggle.getBoundingClientRect();
      segPx = r.width / opts.length;
      const offsetPx = parseFloat((/translateX\((-?[\d.]+)px\)/.exec(slider.style.transform || '') || [])[1] || '0');
      const idx = Math.max(0, Math.min(opts.length - 1, Math.round(offsetPx / segPx)));
      slider.style.transition = 'transform 0.3s cubic-bezier(0.34,1.56,0.64,1)';
      slider.style.transform = 'translateX(' + (idx * segPx) + 'px)';
      syncValue(idx);
      toggle._dragHandled = Date.now();
      // 过渡结束后清除内联 transform，交给类接管（位置一致无跳动）
      setTimeout(() => { if (slider.style.transform) slider.style.transform = ''; }, 320);
    };
    toggle.addEventListener('pointerup', endDrag);
    toggle.addEventListener('pointercancel', endDrag);
  });
}

// iOS 开关：按住拖动（thumb 跟手，松手过半吸附；纯点击仍走原 toggle）
function bindSwitchDrags() {
  const defs = [
    { id: 'coverSwitch', getOn: () => printState.coverPage || state.role === 'user', toggle: toggleCoverPage },
    { id: 'deliverySwitch', getOn: () => printState.deliveryEnabled, toggle: toggleDelivery },
    { id: 'autoPrintSwitch', getOn: () => printState.autoPrintEnabled, toggle: toggleAutoPrint },
    { id: 'adminPrintSwitch', getOn: () => printState.adminPrintEnabled, toggle: toggleAdminPrint },
  ];
  defs.forEach(def => {
    const el = document.getElementById(def.id);
    if (!el) return;
    const thumb = el.querySelector('.switch-thumb');
    if (!thumb) return;
    let pointerId = null, startX = 0, startY = 0, dragging = false, moved = false, startPx = 0, maxPx = 0;
    el.addEventListener('pointerdown', (e) => {
      if (e.button !== undefined && e.button !== 0) return;
      pointerId = e.pointerId;
      try { el.setPointerCapture(e.pointerId); } catch (err) { /* 兼容 */ }
      startX = e.clientX; startY = e.clientY;
      dragging = true; moved = false;
      // 拇指行程对齐小程序 rpx 常量（lg 开关 47rpx / 普通 35rpx，CSS --sw-px 同源），
      // 避免实测宽度与 CSS 行程不一致导致拖满后 thumb 差几 rpx 不到位
      const frame = document.querySelector('.app-frame');
      const basis = (frame && frame.clientWidth) || 375;
      maxPx = Math.max(1, Math.round((def.id === 'autoPrintSwitch' || def.id === 'adminPrintSwitch' ? 47 : 35) * basis / 750));
      startPx = def.getOn() ? maxPx : 0;
      thumb.style.setProperty('--sw-px', startPx + 'px');
      el.classList.add('sw-dragging');
    });
    el.addEventListener('pointermove', (e) => {
      if (!dragging || e.pointerId !== pointerId) return;
      const dx = e.clientX - startX;
      const dy = e.clientY - startY;
      if (!moved) {
        if (Math.abs(dx) < 6 && Math.abs(dy) < 6) return;
        if (Math.abs(dx) <= Math.abs(dy)) { // 纵向交给页面滚动
          dragging = false;
          el.classList.remove('sw-dragging');
          thumb.style.removeProperty('--sw-px');
          return;
        }
        moved = true;
        gestureBus.horizontal = true;
      }
      const px = Math.max(0, Math.min(maxPx, startPx + dx));
      thumb.style.setProperty('--sw-px', px + 'px');
    });
    const endDrag = (e) => {
      if (!dragging) { pointerId = null; return; }
      dragging = false; pointerId = null;
      gestureBus.horizontal = false;
      el.classList.remove('sw-dragging');
      if (!moved) { thumb.style.removeProperty('--sw-px'); return; } // 纯点击
      const px = parseFloat(thumb.style.getPropertyValue('--sw-px')) || startPx;
      const on = px > maxPx / 2;
      thumb.style.removeProperty('--sw-px');
      el._dragHandled = Date.now();
      if (on !== def.getOn()) def.toggle();
    };
    el.addEventListener('pointerup', endDrag);
    el.addEventListener('pointercancel', endDrag);
  });
}

// 文件列表显式高度（上限 85vh，内部滚动）——对齐小程序 scroll-view。
// 高度用 350ms/500ms easeOutCubic 补间，而非瞬间跳变；
// 动画中的卡片克隆测量"最终高度"，避免容器高度跟着展开/收起中间值跳动。
let _fileListTween = null;

function measureCardHeight(card) {
  if (!card.classList.contains('card-entering') && !card.classList.contains('card-removing')) {
    return card.offsetHeight;
  }
  const parent = card.parentElement;
  const clone = card.cloneNode(true);
  clone.classList.remove('card-entering', 'card-removing');
  clone.style.maxHeight = 'none';
  clone.style.animation = 'none';
  clone.style.position = 'absolute';
  clone.style.left = '-9999px';
  clone.style.top = '0';
  clone.style.visibility = 'hidden';
  clone.style.width = card.getBoundingClientRect().width + 'px';
  parent.appendChild(clone);
  const h = clone.offsetHeight;
  parent.removeChild(clone);
  return h;
}

function animateFileListHeight(scroll, target, duration) {
  if (_fileListTween) { clearTimeout(_fileListTween); _fileListTween = null; }
  const start = scroll.offsetHeight || 0;
  const diff = target - start;
  if (Math.abs(diff) < 1) {
    scroll.style.height = target + 'px';
    printState._fileListPx = target;
    measureAll(150);
    return;
  }
  const startTime = Date.now();
  const tick = () => {
    const t = Math.min(1, (Date.now() - startTime) / duration);
    const eased = 1 - Math.pow(1 - t, 3); // easeOutCubic：先快后慢（对齐小程序）
    scroll.style.height = Math.round(start + diff * eased) + 'px';
    if (t < 1) {
      _fileListTween = setTimeout(tick, 24);
    } else {
      _fileListTween = null;
      printState._fileListPx = target;
      measureAll(150);
    }
  };
  tick();
}

function recalcFileListHeight() {
  const scroll = document.getElementById('fileListScroll');
  if (!scroll) return;
  const list = document.getElementById('fileList');
  let h = 0;
  let removing = false;
  list.querySelectorAll('.file-card').forEach(c => {
    if (c.classList.contains('card-removing')) { removing = true; return; } // 移除中的卡片不计入
    if (c.classList.contains('bundle-hidden')) return;                     // 折叠隐藏的集合成员不占高度
    h += measureCardHeight(c) + 8;
  });
  const cap = window.innerHeight * 0.85;
  const target = Math.max(0, Math.min(cap, h));
  animateFileListHeight(scroll, target, removing ? 500 : 350);
}

// 文件数徽章动画（进入/弹跳/退场）
let _badgeTimer = null;
let _badgeCountTimer = null;
let _btnPulseTimer = null;

function scheduleBadgeClear(ms) {
  if (_badgeTimer) clearTimeout(_badgeTimer);
  _badgeTimer = setTimeout(() => {
    const badge = document.getElementById('fileCount');
    if (badge) badge.classList.remove('entering', 'bouncing');
  }, ms);
}

// 对齐小程序徽章时序：计数与动画统一延迟 0.25s（与卡片入场同步）；
// 末文件删除先播退场动画（650ms，撑到卡片移除）再隐藏；
// 首文件入场 450ms / 弹跳 400ms 清除
function updateFileBadge(isAdd) {
  const badge = document.getElementById('fileCount');
  if (!badge) return;
  const count = printState.selectedFiles.filter(f => !f.removing).length;
  if (count === 0) {
    // 末文件删除/清空：先播退场动画（对齐 mini _triggerBadgeExit）
    badge.classList.remove('entering', 'bouncing');
    badge.classList.add('exiting');
    badge.textContent = 1;
    badge.style.display = '';
    triggerBtnPulse();
    if (_badgeTimer) clearTimeout(_badgeTimer);
    _badgeTimer = setTimeout(() => {
      badge.classList.remove('exiting');
      badge.style.display = 'none';
    }, 650);
    return;
  }
  if (_badgeCountTimer) clearTimeout(_badgeCountTimer);
  _badgeCountTimer = setTimeout(() => {
    badge.style.display = '';
    badge.textContent = count;
    badge.classList.remove('exiting');
    const entering = isAdd && count === 1; // 仅首次添加播放入场，其余（含删除后）弹跳
    badge.classList.add(entering ? 'entering' : 'bouncing');
    scheduleBadgeClear(entering ? 450 : 400);
  }, 250);
  if (count === 1 && isAdd) triggerBtnPulse();
}

function triggerBtnPulse() {
  const btn = document.getElementById('addFileBtn');
  if (!btn) return;
  const text = printState.selectedFiles.length ? '添加文件' : '选择打印文件';
  document.getElementById('addFileBtnText').textContent = text;
  clearTimeout(_btnPulseTimer);
  btn.classList.add('pulsing');
  _btnPulseTimer = setTimeout(() => btn.classList.remove('pulsing'), 450);
}

/* ================= 按钮排序 / 捆绑集合 =================
   与小程序端（h_n_print）同一套语义（2026-12）：
     ① 排序用按钮：⬆ 上移 / ⬇ 下移 / ⤒ 置顶（文件数 > 1 时才出）；
     ② 同一 bundleId 的成员在 selectedFiles 里**连续存放**，移动时整块移动；
     ③ uploading 的文件不许移动（点按钮给提示：上传中的文件先别调顺序）；
     ④ 集合只剩 1 个成员时自动解散。
   实现约束：#fileList 的子节点必须**只有** .file-card —— 既有事件委托（点击/输入/失焦）
   一律用「卡片在 #fileList 里的位置」现算下标（indexOf(card.parentNode.children, card)）。
   所以集合头放在首个成员卡片**内部**，折叠成员用 .bundle-hidden 隐藏而**不删节点**。 */

/** 集合块边界：{start, end, canUp, canDown}（非集合文件 start===end）。 */
function _moveBounds(files, idx) {
  const f = files[idx];
  if (!f) return null;
  let start = idx, end = idx;
  if (f.bundleId) {
    while (start > 0 && files[start - 1] && files[start - 1].bundleId === f.bundleId) start--;
    while (end < files.length - 1 && files[end + 1] && files[end + 1].bundleId === f.bundleId) end++;
  }
  return { start, end, canUp: start > 0, canDown: end < files.length - 1 };
}

function _isBundleCollapsed(bundleId) {
  return !!(bundleId && printState.bundleCollapsed && printState.bundleCollapsed[bundleId]);
}

/** 统一重算集合派生字段：bundleFirst / bundleCount / bundleHidden / bundleLabel。
    所有会改 selectedFiles 的入口（新增 / 删除 / 捆绑 / 解绑 / 移动）末尾都必须调它。
    纯派生、可重复调用：不会改动 _uid、fileId 等既有身份字段。 */
function _recomputeBundles(files) {
  const list = Array.isArray(files) ? files : printState.selectedFiles;
  if (!printState.bundleCollapsed) printState.bundleCollapsed = {};
  const counts = {};
  list.forEach(f => {
    if (!f || !f.bundleId) return;
    counts[f.bundleId] = (counts[f.bundleId] || 0) + 1;
  });
  // 只剩 1 个成员 → 自动解散（清标记，同时丢掉折叠态，避免下次复用同 id 时是收起的）
  list.forEach(f => {
    if (!f || !f.bundleId) return;
    if (counts[f.bundleId] >= 2) return;
    const oldId = f.bundleId;
    f.bundleId = '';
    f.bundleLabel = '';
    delete printState.bundleCollapsed[oldId];
  });
  // 标签按出现顺序重排（集合 1 / 集合 2 …）；派生字段先全部清零
  const order = {};
  let seq = 0;
  list.forEach(f => {
    if (!f) return;
    f.bundleId = f.bundleId || '';   // 归一成字符串：提交体里空串 = 不属于任何集合
    f.bundleFirst = false;
    f.bundleCount = 0;
    f.bundleHidden = false;
    f.bundleCollapsed = false;
    if (!f.bundleId) { f.bundleLabel = ''; return; }
    if (!order[f.bundleId]) { seq += 1; order[f.bundleId] = seq; }
    f.bundleLabel = '集合 ' + order[f.bundleId];
  });
  const seen = {};
  list.forEach(f => {
    if (!f || !f.bundleId) return;
    if (!seen[f.bundleId]) { seen[f.bundleId] = true; f.bundleFirst = true; }
    f.bundleCount = counts[f.bundleId];
    f.bundleCollapsed = _isBundleCollapsed(f.bundleId);
    f.bundleHidden = !f.bundleFirst && f.bundleCollapsed;   // 折叠时除首个成员外全部隐藏
  });
  return list;
}

/** 上移 / 下移 / 置顶一个块（集合成员整块移动）。返回是否真的动了。 */
function moveFileBlock(idx, mode) {
  const files = printState.selectedFiles;
  const f = files[idx];
  if (!f) return false;
  const b = _moveBounds(files, idx);
  if (!b) return false;
  const block = files.slice(b.start, b.end + 1);
  if (block.some(x => x && x.uploading)) { showToast('上传中的文件先别调顺序'); return false; }
  if (mode === 'up' && !b.canUp) return false;
  if (mode === 'down' && !b.canDown) return false;
  if (mode === 'top' && b.start === 0) return false;
  if (mode === 'up') {
    const prev = _moveBounds(files, b.start - 1);
    const moved = files.splice(b.start, block.length);      // 取出整块
    files.splice(prev.start, 0, ...moved);                  // 插到上一块之前
  } else if (mode === 'down') {
    const next = _moveBounds(files, b.end + 1);
    const moved = files.splice(b.start, block.length);
    files.splice(next.end - block.length + 1, 0, ...moved); // 插到下一块之后（取出后下标回退 block.length）
  } else {
    const moved = files.splice(b.start, block.length);
    files.splice(0, 0, ...moved);
  }
  _recomputeBundles(files);
  renderFileList();
  return true;
}

function enterBundleSelectMode() {
  const usable = printState.selectedFiles.filter(f => f && !f.removing);
  if (usable.length < 2) { showToast('至少 2 个文件才能捆绑'); return; }
  printState.bundleSelectMode = true;
  printState.bundleSelection = [];
  renderFileList();
}

function exitBundleSelectMode() {
  if (!printState.bundleSelectMode && !printState.bundleSelection.length) return;
  printState.bundleSelectMode = false;
  printState.bundleSelection = [];
  renderFileList();
}

function toggleBundlePick(idx) {
  const f = printState.selectedFiles[idx];
  if (!f) return;
  const pos = printState.bundleSelection.indexOf(f._uid);
  if (pos >= 0) printState.bundleSelection.splice(pos, 1);
  else printState.bundleSelection.push(f._uid);
  // 只改这一张卡片的勾选态：整表重绘会重建 DOM（滚动位置、滑块的过渡都会跳）
  const card = document.querySelectorAll('#fileList .file-card')[idx];
  const pick = card ? card.querySelector('.file-pick') : null;
  if (pick) {
    const on = printState.bundleSelection.indexOf(f._uid) >= 0;
    pick.classList.toggle('file-pick-on', on);
    pick.textContent = on ? '✓' : '';
  }
  updateFileToolbar();
}

/** 把勾选的文件捆成集合：成员在数组里连续排好（以「最先被选中那张」的位置为起点）。 */
function bundleSelectedFiles() {
  const files = printState.selectedFiles;
  const picked = files.filter(f => printState.bundleSelection.indexOf(f._uid) >= 0 && !f.removing);
  if (picked.length < 2) { showToast('至少 2 个文件才能捆绑'); return; }
  const pickedIds = picked.map(f => f._uid);
  const bundleId = 'b_' + Date.now().toString(36) + '_' + (++_bundleSeq);
  picked.forEach(f => { f.bundleId = bundleId; });
  const rest = files.filter(f => pickedIds.indexOf(f._uid) === -1);
  const firstIdx = files.indexOf(picked[0]);
  // 插回「第一张被选卡片」原来的位置：它前面还剩多少个没被选中的文件
  const insertAt = files.slice(0, firstIdx).filter(f => pickedIds.indexOf(f._uid) === -1).length;
  files.splice(0, files.length, ...rest.slice(0, insertAt), ...picked, ...rest.slice(insertAt));
  printState.bundleSelectMode = false;
  printState.bundleSelection = [];
  _recomputeBundles(files);
  renderFileList();
  showToast('已捆成 ' + picked[0].bundleLabel + '（' + picked.length + ' 个文件）');
}

function unbindBundle(bundleId) {
  if (!bundleId) return;
  const files = printState.selectedFiles;
  let n = 0;
  files.forEach(f => {
    if (f && f.bundleId === bundleId) { f.bundleId = ''; f.bundleLabel = ''; n++; }
  });
  if (printState.bundleCollapsed) delete printState.bundleCollapsed[bundleId];
  _recomputeBundles(files);
  renderFileList();
  if (n) showToast('已解绑集合');
}

function toggleBundleCollapse(bundleId) {
  if (!bundleId) return;
  if (!printState.bundleCollapsed) printState.bundleCollapsed = {};
  if (printState.bundleCollapsed[bundleId]) delete printState.bundleCollapsed[bundleId];
  else printState.bundleCollapsed[bundleId] = true;
  _recomputeBundles(printState.selectedFiles);
  renderFileList();
}

/* ---- 文件卡片 HTML 片段（沿用原 .file-card 结构，只往里插新行） ---- */

/** 集合头：只挂在首个成员卡片内部（不新增 #fileList 子节点，下标才不变）。 */
function bundleHeaderHTML(f) {
  const collapsed = _isBundleCollapsed(f.bundleId);
  return `
        <view class="bundle-head">
          <text class="bundle-title">📎 ${esc(f.bundleLabel || '集合')}（${f.bundleCount || 1} 个文件）</text>
          <view class="bundle-actions">
            <view class="bundle-btn" data-action="bundle-fold">${collapsed ? '展开' : '折叠'}</view>
            <view class="bundle-btn bundle-btn-danger" data-action="bundle-unbind">解绑</view>
          </view>
        </view>`;
}

/** 多选模式下的勾选钮。 */
function filePickHTML(f) {
  const on = printState.bundleSelection.indexOf(f._uid) >= 0;
  return `<view class="file-pick ${on ? 'file-pick-on' : ''}" data-action="bundle-pick">${on ? '✓' : ''}</view>`;
}

/** 一行三个移动按钮（文件数 > 1 才出）；到顶/到底对应的按钮灰掉不可点。 */
function fileMoveRowHTML(f, b) {
  if (printState.selectedFiles.length <= 1) return '';
  if (!b) return '';
  return `
      <view class="file-order-row">
        <view class="file-order-btn ${b.canUp ? '' : 'file-order-btn-disabled'}" data-action="move-up">⬆ 上移</view>
        <view class="file-order-btn ${b.canDown ? '' : 'file-order-btn-disabled'}" data-action="move-down">⬇ 下移</view>
        <view class="file-order-btn ${b.canUp ? '' : 'file-order-btn-disabled'}" data-action="move-top">⤒ 置顶</view>
      </view>`;
}

/** 单张文件卡片。f 是文件对象本身，i 是它在 selectedFiles 里的真实下标。 */
function fileCardHTML(f, i) {
  const bounds = _moveBounds(printState.selectedFiles, i);
  return `
    <view class="file-card ${f.entering ? 'card-entering' : ''} ${f.removing ? 'card-removing' : ''} ${f.bundleId ? 'file-card-bundled' : ''} ${f.bundleHidden ? 'bundle-hidden' : ''}">
      ${f.bundleFirst ? bundleHeaderHTML(f) : ''}
      <view class="file-card-top">
        ${printState.bundleSelectMode && !f.removing ? filePickHTML(f) : ''}
        <view class="file-name-area" data-action="preview">
          <text class="file-name">${esc(f.name)}</text>
          <text class="file-size">${f.sizeDisplay} KB</text>
        </view>
        <view class="file-preview-btn" data-action="preview">预览</view>
        <view class="file-remove" data-action="remove">✕</view>
      </view>
      <view class="file-status-area">${fileCardStatusHTML(f)}</view>
      ${!f.excelWarning ? `<view class="file-controls">${fileControlsHTML(f)}</view>` : ''}
      ${fileMoveRowHTML(f, bounds)}
    </view>`;
}

/** 注入「🔗 捆绑集合」入口（列表上方）与多选底栏（body 末尾，不吃 #fileList 下标）。只建一次。 */
function ensureFileToolbar() {
  if (document.getElementById('bundleEntryBtn')) return;
  const section = document.getElementById('fileSection');
  const scroll = document.getElementById('fileListScroll');
  if (!section) return;
  const bar = document.createElement('view');
  bar.className = 'file-toolbar';
  bar.id = 'fileToolbar';
  bar.style.display = 'none';
  bar.innerHTML = '<view class="file-toolbar-btn" id="bundleEntryBtn" data-action="bundle-entry">🔗 捆绑集合</view>';
  if (scroll && scroll.parentNode === section) section.insertBefore(bar, scroll);
  else section.appendChild(bar);

  const selBar = document.createElement('view');
  selBar.className = 'bundle-select-bar';
  selBar.id = 'bundleSelectBar';
  selBar.style.display = 'none';
  selBar.innerHTML = `
    <text class="bundle-select-count" id="bundleSelectCount">已选 0 个</text>
    <view class="bundle-select-actions">
      <view class="bundle-select-btn bundle-select-cancel" data-action="bundle-cancel">取消</view>
      <view class="bundle-select-btn bundle-select-ok bundle-select-ok-disabled" id="bundleSelectOk" data-action="bundle-make">捆成集合</view>
    </view>`;
  document.body.appendChild(selBar);
}

/** 同步工具条 / 多选底栏的显隐与计数（每次重渲染后调用）。 */
function updateFileToolbar() {
  const bar = document.getElementById('fileToolbar');
  const selBar = document.getElementById('bundleSelectBar');
  if (!bar || !selBar) return;
  const usable = printState.selectedFiles.filter(f => f && !f.removing).length;
  // 勾选记录只保留还活着的文件（删除动画期间点过删除的记录不留残渣，计数才对得上）
  if (printState.bundleSelection.length) {
    printState.bundleSelection = printState.bundleSelection.filter(
      uid => printState.selectedFiles.some(f => f && f._uid === uid && !f.removing));
  }
  // 文件不足 2 个时多选捆绑模式没有意义，顺手退出（底部操作条随之消失）
  if (printState.bundleSelectMode && usable < 2) {
    printState.bundleSelectMode = false;
    printState.bundleSelection = [];
  }
  const picking = !!printState.bundleSelectMode;
  bar.style.display = (!picking && usable >= 2) ? '' : 'none';
  selBar.style.display = picking ? '' : 'none';
  const count = printState.bundleSelection.length;
  const countEl = document.getElementById('bundleSelectCount');
  if (countEl) countEl.textContent = '已选 ' + count + ' 个';
  const okBtn = document.getElementById('bundleSelectOk');
  if (okBtn) okBtn.classList.toggle('bundle-select-ok-disabled', count < 2);
}

/* ================= 文件操作 ================= */

function removeFile(idx) {
  const f = printState.selectedFiles[idx];
  if (!f) return;
  // 计时器按文件对象停（不再是索引表）——删除中间文件后索引会整体前移，
  // 按索引停会停到别人的计时器、把自己的计时器留成野定时器。
  stopUploadTimer(f);
  stopPageCountPoll(f);
  if (f.fileId && !(f.pageCount > 0)) {
    api('/api/cancel_page_analysis', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ file_ids: [f.fileId] }),
    }).catch(() => {});
  }
  f.removing = true;
  updateFileBadge(false); // 对齐小程序：删除时立即更新徽章（卡片退场动画并行）
  renderFileList();
  setTimeout(() => {
    const i = fileIndexOf(f);
    if (i >= 0) printState.selectedFiles.splice(i, 1);  // 现算下标，防止期间又删了别的文件
    // 集合成员被删 → 可能只剩 1 个（自动解散）/ 首个成员换人，统一重算派生字段
    const sp = printState.bundleSelection.indexOf(f._uid);
    if (sp >= 0) printState.bundleSelection.splice(sp, 1);
    _recomputeBundles(printState.selectedFiles);
    renderFileList();
  }, 500);
}

function setCopies(idx, val) {
  const f = printState.selectedFiles[idx];
  if (!f || f.excelWarning || f.unsupportedFormat) return;
  const v = parseInt(val, 10);
  if (isNaN(v)) return;
  const prevWasMulti = (Number(f.copies) || 1) > 1;
  f.copies = Math.max(1, Math.min(99, v));
  const nowMulti = f.copies > 1;
  if (prevWasMulti !== nowMulti && !f.isImage && !f.singlePage && f.pageCount !== 1) {
    renderFileList();
    return;
  }
  // 原地更新份数（不整表重绘）：整表重绘会销毁被按下的按钮，导致短按缩放动画播放不完整
  const card = document.querySelectorAll('#fileList .file-card')[idx];
  if (card) {
    const input = card.querySelector('.stepper-input');
    if (input) input.value = f.copies;
    const minus = card.querySelector('[data-action="copies-minus"]');
    if (minus) minus.classList.toggle('stepper-disabled', f.copies <= 1);
  }
}

function setColorMode(idx, val) {
  const f = printState.selectedFiles[idx];
  if (!f || f.excelWarning || f.unsupportedFormat) return;
  const cm = normalizeColorMode(val);
  if (f.colorMode === cm) return;
  f.colorMode = cm;
  renderFileList();
}

function setCollate(idx, val) {
  const f = printState.selectedFiles[idx];
  if (!f || f.excelWarning || f.unsupportedFormat) return;
  const col = (val === true || val === 1 || val === '1' || val === 'true');
  if ((f.collate !== false) === col) return;
  f.collate = col;
  renderFileList();
}

function setPagesPerSheet(idx, val) {
  const f = printState.selectedFiles[idx];
  if (!f || !nupAppliesFor(f.name)) return;
  const nup = normalizePagesPerSheet(val);
  if ((f.pagesPerSheet || 1) === nup) return;
  f.pagesPerSheet = nup;
  if (nup > 1) f.simplexEnabled = false;
  f.singlePage = computeSinglePage(f);
  if (f.singlePage) f.duplex = 'off';
  renderFileList();
}

function setDuplex(idx, val) {
  const f = printState.selectedFiles[idx];
  if (!f || f.excelWarning || f.unsupportedFormat) return;
  if (f.pageCount === 1 || f.singlePage) return;
  if (f.duplex === val) return;
  f.duplex = val;
  // 原地更新滑块与选项（整表重绘会重建元素，0.3s 滑动过渡无法播放——对齐小程序 setData 保留元素）
  const card = document.querySelectorAll('#fileList .file-card')[idx];
  if (card) {
    const slider = card.querySelector('.duplex-slider');
    if (slider) slider.classList.toggle('slider-right', val === 'on');
    card.querySelectorAll('.duplex-opt[data-action="duplex"]').forEach(opt => {
      opt.classList.toggle('opt-active', opt.dataset.value === val);
    });
  }
}

function setOrientation(idx, val) {
  const f = printState.selectedFiles[idx];
  if (!f || !f.isImage) return;
  if (f.imageOrientation === val) return;
  f.imageOrientation = val;
  // 原地更新三档滑块与选项（对齐小程序 onFileImageOrientation，保留滑动过渡）
  const card = document.querySelectorAll('#fileList .file-card')[idx];
  if (card) {
    const slider = card.querySelector('.img-ori-slider');
    if (slider) {
      slider.classList.toggle('slider-landscape', val === 'landscape');
      slider.classList.toggle('slider-portrait', val === 'portrait');
    }
    card.querySelectorAll('.img-ori-opt[data-action="ori"]').forEach(opt => {
      opt.classList.toggle('opt-active', opt.dataset.value === val);
    });
  }
}

/* ================= Markdown 转换引擎（2026-12） =================
   四档：auto / wkhtmltopdf / browser / pandoc（标签：自动 / wkhtml / 浏览器 / Pandoc）。
   · 设备可用引擎来自 /api/claiming_devices 每台设备的 md_engines；未上报/无设备只开放 auto；
   · 切换引擎后按新引擎重新轮询页数/渲染预览（请求带 md_engine + target_client_id）；
   · 切换接单设备时若当前引擎在新设备不可用 → 自动回退 auto 并重新分析。 */
function isMdFileName(name) {
  const ext = extLowerOf(name);
  return ext === 'md' || ext === 'markdown' || ext === 'mdown' || ext === 'mkd';
}

function mdEngineOf(f) {
  const e = String((f && f.mdEngine) || '').trim().toLowerCase();
  return MD_ENGINE_CHOICES.indexOf(e) >= 0 ? e : 'auto';
}

/** 当前选中接单设备上报的可用 Markdown 引擎（auto 永远可用；无设备/未上报 ⇒ 只有 auto）。 */
function mdEnginesForCurrentDevice() {
  const devices = (typeof claimingDevices !== 'undefined' && Array.isArray(claimingDevices)) ? claimingDevices : [];
  const id = (typeof selectedDeviceId !== 'undefined' && selectedDeviceId) ? selectedDeviceId : '';
  if (!id) return ['auto'];
  const dev = devices.filter(d => d && d.client_id === id)[0];
  if (!dev) return ['auto'];
  let raw = dev.md_engines;
  if (typeof raw === 'string') raw = raw.split(',');
  if (!Array.isArray(raw)) return ['auto'];
  const norm = raw.map(x => String(x || '').trim().toLowerCase());
  const out = ['auto'];
  MD_ENGINE_CHOICES.forEach(e => {
    if (e !== 'auto' && norm.indexOf(e) >= 0 && out.indexOf(e) < 0) out.push(e);
  });
  return out;
}

/** 当前选中接单设备是否在线（排版效果预览是否可用：设备在线 + 文件已上传）。 */
function selectedDeviceOnline() {
  const devices = (typeof claimingDevices !== 'undefined' && Array.isArray(claimingDevices)) ? claimingDevices : [];
  const id = (typeof selectedDeviceId !== 'undefined' && selectedDeviceId) ? selectedDeviceId : '';
  if (!id) return false;
  const dev = devices.filter(d => d && d.client_id === id)[0];
  return !!(dev && dev.online === true);
}

/** 切换引擎后的统一重置 + 重新分析（不负责重绘卡片，调用方决定）。 */
function applyMdEngineChange(f, engine) {
  if (!f) return;
  f.mdEngine = engine;
  f.previewReady = false;
  f.previewPages = 0;
  f.pageCount = 0;
  f.pageCountStatus = 'analyzing';
  f.singlePage = computeSinglePage(f);
  stopPageCountPoll(f);
  if (f.fileId && !f.uploading) startPageCountPoll(f, f.fileId);
  if (typeof refreshMdPreviewIfOpen === 'function') refreshMdPreviewIfOpen(f);
}

function setMdEngine(idx, val) {
  const f = printState.selectedFiles[idx];
  if (!f || !isMdFileName(f.name)) return;
  if (MD_ENGINE_CHOICES.indexOf(val) < 0) return;
  if (mdEnginesForCurrentDevice().indexOf(val) < 0) {
    showToast('当前设备未安装该引擎');
    return;
  }
  if (mdEngineOf(f) === val) return;
  applyMdEngineChange(f, val);
  renderFileList();
}

// 设备切换 / 设备能力刷新后调用（app.js）：当前 md 引擎在新设备不可用 → 回退 auto + 重新分析；
// 可用引擎清单变化也要重绘卡片（置灰档位跟着变）。
let _mdEngineAvailSig = '';
function reconcileMdEnginesForDevice() {
  const files = printState.selectedFiles || [];
  const avail = mdEnginesForCurrentDevice();
  const sig = avail.join(',');
  let changed = false;
  let hasMd = false;
  files.forEach(f => {
    if (!f || !isMdFileName(f.name)) return;
    hasMd = true;
    const cur = mdEngineOf(f);
    if (cur === 'auto' || avail.indexOf(cur) >= 0) return;
    applyMdEngineChange(f, 'auto');
    changed = true;
  });
  if (changed || (hasMd && _mdEngineAvailSig !== sig)) {
    _mdEngineAvailSig = sig;
    renderFileList();
  } else {
    _mdEngineAvailSig = sig;
  }
}

function retryUpload(idx) {
  const f = printState.selectedFiles[idx];
  if (!f || f.uploading) return;
  if (!f.file) {
    showToast('文件路径已失效，请重新选择');
    return;
  }
  f.uploading = true;
  f.progress = 0;
  f.fileId = null;
  f.failed = false;
  f.pageCount = 0;
  f.pageCountStatus = '';
  renderFileList();
  uploadFile(fileIndexOf(f));
}

/* ================= 上传 ================= */

/** 上传（以**文件对象**为身份，索引只在调用瞬间用于定位）。
    P1（审计 2026-12）：所有异步回调（进度定时器 / onload / onerror）只操作闭包捕获的
    文件对象 `f`，需要下标时用 fileIndexOf(f) 现算；文件已被删除则丢弃结果。
    旧实现用 `selectedFiles[idx]` 重新取，删掉中间文件后 idx 已指向另一个文件。 */
function uploadFile(idx) {
  const f = printState.selectedFiles[idx];
  if (!f || !f.file) return;
  if (!state.token) {
    ensureLogin().then(ok => { if (ok && fileAlive(f)) uploadFile(fileIndexOf(f)); });
    return;
  }
  stopUploadTimer(f);
  const entry = { realProgress: 0, xhr: null, timer: null };
  f._uploadTimer = entry;
  entry.timer = setInterval(() => {
    if (!fileAlive(f)) { stopUploadTimer(f); return; }   // 已删除 → 自停，不留野定时器
    const cur = f._uploadTimer;
    if (!cur || !cur.realProgress) return;
    if (f.progress >= cur.realProgress) return;
    const next = f.progress + Math.max(1, (cur.realProgress - f.progress) * 0.5);
    f.progress = Math.round(Math.min(next, cur.realProgress));
    updateUploadProgressDOM(f);
  }, 500);
  const xhr = new XMLHttpRequest();
  entry.xhr = xhr;
  // 上传超时上限（10 分钟）：给大文件留足时间，但"连上却收不到数据"时一定会退出来
  xhr.timeout = UPLOAD_TIMEOUT_MS;
  xhr.open('POST', BASE_URL + '/api/upload');
  xhr.setRequestHeader('Authorization', 'Bearer ' + state.token);
  const fd = new FormData();
  fd.append('file', f.file);
  // 带上当前选中的接单设备：Word/md 上传后要由某台设备下载+转 PDF 才能数页，
  // 优先让用户选的那台做（它才是订单的接管设备）；为空/离线时后端退回订单目标/任一在线接单设备
  fd.append('target_client_id', (typeof selectedDeviceId !== 'undefined' && selectedDeviceId) ? selectedDeviceId : '');
  // 2026-12：Markdown 上传时带上所选引擎（后端首轮分析即按该引擎进行；后续切换仍可重分析）
  if (isMdFileName(f.name)) fd.append('md_engine', mdEngineOf(f));
  // S2-08：带上当前保留期选择（提交时还会以最终选择再定稿一次）
  fd.append('retention_hours', String(printState.retentionHours || 0));
  xhr.upload.onprogress = (e) => {
    if (e.lengthComputable) entry.realProgress = Math.round(e.loaded / e.total * 100);
  };
  xhr.onload = () => {
    // 先保存响应，再停计时器（stopUploadTimer 会 abort xhr，abort 后 status/responseText 被清空）
    const status = xhr.status;
    const responseText = xhr.responseText;
    stopUploadTimer(f);
    if (!fileAlive(f)) return;   // 上传期间该文件已被删除 → 结果丢弃，绝不写到别的卡片上
    if (status === 401) {
      f.uploading = false;
      renderFileList();
      ensureLogin().then(ok => {
        if (ok && fileAlive(f)) {
          f.uploading = true;
          f.progress = 0;
          renderFileList();
          uploadFile(fileIndexOf(f));
        } else if (!ok) showToast('登录失败，请检查网络连接');
      });
      return;
    }
    let data = null;
    let errMsg = '';
    try { data = JSON.parse(responseText); }
    catch (e) {
      if (status === 413) errMsg = '文件过大，请压缩后再试';
      else if (status >= 500) errMsg = '服务器错误，请稍后重试';
      else errMsg = '上传失败';
    }
    const fileId = data && (data.file_id || data.id);
    if (!fileId) {
      f.uploading = false;
      f.failed = true;
      renderFileList();
      showToast(errMsg || (data && data.message) || '上传失败', 2500);
      return;
    }
    let pageCount = data.page_count || 0;
    if (f.isImage) pageCount = 1;
    f.uploading = false;
    f.progress = 100;
    f.fileId = fileId;
    f.failed = false;
    f.pageCount = pageCount;
    f.pageCountStatus = (!f.isImage) ? (pageCount > 0 ? 'confirmed' : 'analyzing') : '';
    if (!f.isImage) refreshSinglePage(fileIndexOf(f));
    // .md 即使上传响应带回历史页数也要轮询一次：拿该引擎的 preview_ready / preview_pages
    if (!f.isImage && (pageCount <= 0 || isMdFileName(f.name))) startPageCountPoll(f, fileId);
    renderFileList();
  };
  xhr.onerror = () => {
    stopUploadTimer(f);
    if (!fileAlive(f)) return;
    f.uploading = false;
    f.failed = true;
    renderFileList();
    showToast('文件上传失败');
  };
  // D5（最后一条）：上传也必须**有时间上限**。旧实现没有 timeout —— "TCP 连上但收不到数据"
  // （弱网/代理异常/校园网抖动）时 xhr 既不 onload 也不 onerror，进度条永远卡在某个百分比、
  // 卡片一直显示"上传中"，用户既不能重试也不知道发生了什么（只能杀进程）。
  // 超时判失败并给出可操作提示（与网络错误同样走 failed 态，可重试）。
  xhr.ontimeout = () => {
    stopUploadTimer(f);
    if (!fileAlive(f)) return;
    f.uploading = false;
    f.failed = true;
    renderFileList();
    showToast('上传超时（网络不稳定），请重试', 3000);
  };
  xhr.send(fd);
}

function stopUploadTimer(f) {
  const entry = f && f._uploadTimer;
  if (!entry) return;
  if (entry.timer) { clearInterval(entry.timer); entry.timer = null; }
  if (entry.xhr) { try { entry.xhr.abort(); } catch (e) { /* ok */ } entry.xhr = null; }
  f._uploadTimer = null;
}

/* ================= 页码分析轮询 ================= */

function startPageCountPoll(f, fileId) {
  stopPageCountPoll(f);
  if (!f || !fileId) return;
  // 引擎切换 / 重新上传时旧请求可能还在飞：用代次（generation）丢弃旧响应，避免旧引擎结果盖新状态
  f._pollGen = (f._pollGen || 0) + 1;
  const gen = f._pollGen;
  const isMd = isMdFileName(f.name);
  const pollEngine = isMd ? mdEngineOf(f) : '';
  let attempts = 0;
  /** 单轮：返回 true=本轮成功 / false=本轮失败（网络错误、非 2xx）→ 调度器退避 */
  const pollOnce = async () => {
    if (!fileAlive(f) || f.fileId !== fileId || f._pollGen !== gen) { stopPageCountPoll(f); return true; }
    try {
      // 每次轮询都带上当前选中的接单设备：由它做页数分析（用户中途换设备也能跟上）
      const prefer = (typeof selectedDeviceId !== 'undefined' && selectedDeviceId) ? selectedDeviceId : '';
      const qs = [];
      if (prefer) qs.push('target_client_id=' + encodeURIComponent(prefer));
      // 2026-12：Markdown 按所选引擎分析/取预览就绪状态（auto 也显式带，后端按 auto 单槽）
      if (isMd) qs.push('md_engine=' + encodeURIComponent(pollEngine));
      const r = await api('/api/file_page/' + fileId + (qs.length ? '?' + qs.join('&') : ''));
      // await 期间文件可能被删除 / 被重新上传（fileId 变了）/ 切换了引擎（代次变了）→ 丢弃本次结果
      if (!fileAlive(f) || f.fileId !== fileId || f._pollGen !== gen) { stopPageCountPoll(f); return true; }
      if (r.status === 200 && r.data && r.data.success) {
        const pc = r.data.page_count || 0;
        const verified = !!r.data.verified;
        if (isMd) {
          // 2026-12：Markdown 渲染预览就绪 / 页数（按引擎）写回文件状态，并刷新已打开的预览弹层
          const wasReady = f.previewReady === true;
          const wasPages = Number(f.previewPages) || 0;
          f.previewReady = r.data.preview_ready === true;
          f.previewPages = Number(r.data.preview_pages) || 0;
          if (wasReady !== f.previewReady || wasPages !== f.previewPages) {
            if (typeof refreshMdPreviewIfOpen === 'function') refreshMdPreviewIfOpen(f);
          }
        }
        if (pc > 0 && verified) {
          const sameConfirmed = (f.pageCountStatus === 'confirmed' && f.pageCount === pc);
          f.pageCount = pc;
          f.pageCountStatus = 'confirmed';
          if (!sameConfirmed) {
            if (pc === 1) {
              f.duplex = 'off';
              f.rangeLines = [{ value: '', error: '' }];
              f.pageRange = '';
            }
            // smooth：输入行/警告原地收起（过渡动画），摘要淡入，延时重绘
            normalizeAndValidateRangeLines(fileIndexOf(f), true);
            // 提交后才返回的页数 → 同步进提交结果快照：成功弹窗里的「复制价格」
            // 取的就是它（否则页数永远停在提交时刻的估算值，价格无效）
            applyPageCountToOrder(fileId, pc);
          }
          // .md 必须等到 preview_ready（渲染图回传）再停轮询：页数确认后继续轮询拿到预览状态
          const previewDone = (!isMd) || f.previewReady === true;
          if (previewDone) {
            stopPageCountPoll(f);
            return true;
          }
          attempts++;
          if (attempts >= MAX_POLL_ATTEMPTS) stopPageCountPoll(f);
          return true;
        }
        // v4.4：doc/docx 需要本地打印工具分析页数 → 离线时才提示黄色警告（2026-11-15 起表格 xls/xlsx、2026-12 md 同列）；
        // PDF 等后端可直接数页的类型保持「等待中」，后端未返回时正常等待即可
        const fext = (f.name || '').includes('.') ? f.name.split('.').pop().toLowerCase() : '';
        const needLocal = isMd || fext === 'doc' || fext === 'docx' || fext === 'xls' || fext === 'xlsx'
          || fext === 'ppt' || fext === 'pptx'
          || fext === 'wps' || fext === 'et' || fext === 'rtf';
        f.pageCountStatus = (r.data.printer_online || !needLocal) ? 'analyzing' : 'offline';
        attempts++;
        if (attempts >= MAX_POLL_ATTEMPTS) stopPageCountPoll(f);
        renderFileList();
        if (isMd && typeof refreshMdPreviewIfOpen === 'function') refreshMdPreviewIfOpen(f);
        return true;
      }
      return false;
    } catch (e) {
      return false;   // 网络错误 → 指数退避后再试（不再 5s 死磕）
    }
  };
  // S1-09：**自调度**（上一次请求落定后才排下一次，失败 1.5× 退避 / 上限 5 分钟），
  // 不再用 setInterval(5s) —— api() 超时是 20s，弱网下旧写法会同时堆着 4 个请求。
  f._poll = _pollScheduler(async () => {
    const ok = await pollOnce();
    if (ok === false) throw new Error('page count poll failed');
  }, 5000);
  f._poll.start();
}

function stopPageCountPoll(f) {
  if (f && f._poll) {
    f._poll.stop();
    f._poll = null;
  }
  if (f && f._pollTimer) {   // 兼容旧字段
    clearInterval(f._pollTimer);
    f._pollTimer = null;
  }
}

/* ================= 页码范围 ================= */

/* 页码范围一行输入允许的跨度上限（仅在总页数未知时兜底）。
 * 为什么需要：原先 `for (let p = start; p <= end; p++)` 完全无上限，
 * 手输 "1-999999999" 会循环 10 亿次并往 Set 里塞 10 亿个元素（内存爆 + 界面卡死）。
 * 上限取 1 万，同时保证 Math.max(...pages) 展开不会触到 V8 的参数个数上限（约 6.5 万）。 */
const RANGE_SPAN_CAP = 10000;
/* 「封面单独打印」开关打开时预填的单面页。开关本身是纯布尔 —— 只开开关不填页，
   提交体里 simplex_pages 就是空串（契约里空串 = 关闭），出纸仍按整份双面。
   2026-11-18 现场（订单 HN20261118-0017，小程序端）：顾客说开了这个功能，库里 simplex_pages 却是空的。
   默认填封面（第 1 页），顾客可改可删。小程序端同名常量在 h_n_print/pages/index/index.js。 */
const SIMPLEX_DEFAULT_PAGES = '1';

function parseSingleRange(text, total) {
  text = (text || '').trim();
  if (!text) return null;
  if (text.indexOf('-') !== -1) {
    const parts = text.split('-');
    if (parts.length !== 2) return null;
    const start = parseInt(parts[0], 10);
    const end = parseInt(parts[1], 10);
    if (isNaN(start) || isNaN(end)) return null;
    if (start >= 1 && start < end) {
      const pages = new Set();
      const t = total || 0;
      // 收窄迭代区间：结果与「全区间遍历 + 逐个过滤」完全一致，但不再空转
      // （2026-10 审查 🔴-1：实测 1e6 区间 = 115ms ⇒ 1e9 ≈ 115 秒 + 内存爆）
      const hi = t > 0 ? Math.min(end, t) : Math.min(end, start + RANGE_SPAN_CAP - 1);
      for (let p = start; p <= hi; p++) pages.add(p);
      if (t > 0 && end > t) pages.add(t + 1);   // 越界哨兵：保住「超出总页数」判据
      return pages;
    }
    return null;
  }
  const v = parseInt(text, 10);
  if (isNaN(v) || v < 1) return null;
  return new Set([v]);
}

function computeSinglePage(f) {
  if (!f) return false;
  if (f.isImage) return false;
  if (f.pageCount === 1) return true;
  const nup = nupAppliesFor(f.name) ? normalizePagesPerSheet(f.pagesPerSheet) : 1;
  const pages = new Set();
  for (const line of (f.rangeLines || [])) {
    const v = (line.value || '').trim();
    if (!v) continue;
    const parsed = parseSingleRange(v, f.pageCount || 0);
    if (parsed) parsed.forEach(p => pages.add(p));
  }
  const eff = pages.size > 0 ? pages.size : (f.pageCount || 0);
  if (eff <= 0) return false;
  return nupPageCount(eff, nup) === 1;
}

function refreshSinglePage(idx) {
  const f = printState.selectedFiles[idx];
  if (!f) return;
  f.singlePage = computeSinglePage(f);
  renderFileList();
}

/* 「封面单独打印」是否不生效（契约 §1：duplex == 'off' 或开启每版多页时不生效） */
function simplexDisabledFor(f) {
  if (!f) return true;
  if (f.isImage || f.excelWarning || f.unsupportedFormat) return true;
  if (f.pageCount === 1) return true;
  if (f.singlePage) return true;
  if (nupAppliesFor(f.name) && normalizePagesPerSheet(f.pagesPerSheet) > 1) return true;
  return (f.duplex || 'on') === 'off';
}

// 页数确认后：输入区/警告原地加收起类（CSS 过渡播放），摘要立即插入，延时整表重绘刷新文本
function ensureRangeSummary(card, f) {
  const wrap = card.querySelector('.range-lines-wrap');
  if (!wrap || card.querySelector('.range-summary-trigger')) return;
  const div = document.createElement('view');
  div.className = 'range-summary-trigger';
  div.dataset.action = 'open-range';
  div.innerHTML = `<text class="range-summary-text ${f.pageRange ? '' : 'range-summary-all'}">${escHtml(f.pageRange ? '已选 ' + f.pageRange : '全部页')}</text><text class="range-summary-arrow">›</text>`;
  wrap.appendChild(div);
}

function normalizeAndValidateRangeLines(idx, smooth) {
  const f = printState.selectedFiles[idx];
  if (!f || f.isImage || f.excelWarning || f.unsupportedFormat) return;
  const lines = f.rangeLines || [{ value: '', error: '' }];
  const maxPages = f.pageCount || 0;
  const entries = [];
  for (const line of lines) {
    const v = (line.value || '').trim();
    if (!v) continue;
    const pages = parseSingleRange(v, maxPages);
    if (pages) entries.push({ value: v, pages, error: '' });
    else entries.push({ value: v, pages: null, error: '格式错误（应为 1-5 或 7）' });
  }
  if (maxPages > 0) {
    for (const e of entries) {
      if (e.pages && Math.max(...e.pages) > maxPages) { e.error = '超出总页数 ' + maxPages; e.pages = null; }
    }
  }
  for (let i = 0; i < entries.length; i++) {
    if (!entries[i].pages) continue;
    for (let j = i + 1; j < entries.length; j++) {
      if (!entries[j].pages) continue;
      if ([...entries[i].pages].some(p => entries[j].pages.has(p))) {
        entries[i].error = '重叠: ' + entries[j].value;
        entries[j].error = '重叠: ' + entries[i].value;
        entries[i].pages = null;
        entries[j].pages = null;
      }
    }
  }
  entries.sort((a, b) => {
    if (!a.pages && !b.pages) return 0;
    if (!a.pages) return 1;
    if (!b.pages) return -1;
    return Math.min(...a.pages) - Math.min(...b.pages);
  });
  const prevSingle = f.singlePage;
  f.rangeLines = entries.map(e => ({ value: e.value, error: e.error })).concat([{ value: '', error: '' }]);
  f.pageRange = entries.filter(e => e.pages).map(e => e.value).join(',');
  f.singlePage = computeSinglePage(f);
  // 页码范围变了 ⇒ 契约 §1 的 X ⊆ S 可能不再成立，顺手重算「封面单独打印」的标红
  if (f.simplexEnabled) _normalizeAndValidateSimplexLines(f, false);
  const known = f.pageCountStatus === 'confirmed' && f.pageCount > 0;
  const singleChanged = prevSingle !== f.singlePage;
  const card = document.querySelectorAll('#fileList .file-card')[idx];
  const inputsEl = card ? card.querySelector('.range-inputs-state') : null;
  const needsCollapseAnim = known && inputsEl && !inputsEl.classList.contains('state-collapsed');
  if (smooth && card && (needsCollapseAnim || (singleChanged && !known))) {
    // 收起前先把焦点从范围输入里挪走：还在 focus 的 input 被 max-height:0 剪掉后
    // 光标仍在里面（打字进一个看不见的框），Android WebView 还可能把被裁剪的元素
    // 重新滚进可视区。小程序侧同一场景更严重 —— focused 的 <input> 是原生组件、
    // 不受裁剪，会与页数选择器重叠（见 h_n_print/pages/index/index.js: _blurRangeInputs）。
    const active = (typeof document !== 'undefined') ? document.activeElement : null;
    if (active && inputsEl && inputsEl.contains(active) && typeof active.blur === 'function') active.blur();
    // 原地切换类名，CSS 过渡正常播放（整表重绘会重建元素导致突变）
    const modeRow = card.querySelector('.mode-row');
    if (modeRow) modeRow.classList.toggle('mode-row-collapsed', f.singlePage);
    if (needsCollapseAnim) {
      const warn = card.querySelector('.range-unknown-warn');
      if (warn) warn.classList.add('range-warn-collapsed');
      inputsEl.classList.add('state-collapsed');
      ensureRangeSummary(card, f);
    }
    // 等收起过渡结束后整表重绘刷新文本/行序/高度
    setTimeout(() => renderFileList(), 320);
  } else {
    renderFileList();
  }
}

/* 「封面单独打印」多行页码：校验 + 归一化（契约 §1、§6）。
   · 格式错/超页数/两两重叠 → 与「页码范围」同一套文案（标红，不阻断他人）
   · X ⊆ S：任何一页落在页码范围之外 → 标红「不在页码范围」（契约 §1 的硬约束）
   · 合法且非空 → f.simplexPages = 各行原文 join(',')；否则 ''（提交时不传该功能）
   collapse=true（失焦路径）且合法非空时收起成摘要行，与「页码范围」同一交互。 */
function _normalizeAndValidateSimplexLines(f, collapse) {
  if (!f) return;
  const lines = f.simplexLines || [{ value: '', error: '' }];
  const maxPages = f.pageCount || 0;
  const pageSet = pageRangeSet(f.pageRange || '', maxPages);   // S（空范围 = 全部页）
  const entries = [];
  for (const line of lines) {
    const v = (line.value || '').trim();
    if (!v) continue;
    // strict：任一段非法 → null（格式错误）；probe：不按总页数收窄，好判"请求了超页的页"
    const pages = pageSetFrom(v, maxPages, true, true);
    if (!pages) { entries.push({ value: v, pages: null, error: '格式错误（应为 1-5 或 7）' }); continue; }
    if (maxPages > 0 && [...pages].some(p => p > maxPages)) {
      entries.push({ value: v, pages: null, error: '超出总页数 ' + maxPages }); continue;
    }
    if (maxPages > 0 && [...pages].some(p => !pageSet.has(p))) {
      entries.push({ value: v, pages: null, error: '不在页码范围' }); continue;
    }
    entries.push({ value: v, pages, error: '' });
  }
  for (let i = 0; i < entries.length; i++) {
    if (!entries[i].pages) continue;
    for (let j = i + 1; j < entries.length; j++) {
      if (!entries[j].pages) continue;
      if ([...entries[i].pages].some(p => entries[j].pages.has(p))) {
        entries[i].error = '重叠: ' + entries[j].value;
        entries[j].error = '重叠: ' + entries[i].value;
        entries[i].pages = null;
        entries[j].pages = null;
      }
    }
  }
  entries.sort((a, b) => {
    if (!a.pages && !b.pages) return 0;
    if (!a.pages) return 1;
    if (!b.pages) return -1;
    return Math.min(...a.pages) - Math.min(...b.pages);
  });
  f.simplexLines = entries.map(e => ({ value: e.value, error: e.error })).concat([{ value: '', error: '' }]);
  const allOk = entries.length > 0 && entries.every(e => e.pages && !e.error);
  f.simplexPages = allOk ? entries.map(e => e.value).join(',') : '';
  if (collapse && allOk) f.simplexEditing = false;
}

/* ================= 页数网格选择 ================= */

const rangePicker = { fileIndex: -1, total: 0, pages: [], selAll: false, selOdd: false, selEven: false };

function isExactOddSet(selected, total) {
  for (let n = 1; n <= total; n++) if (selected.has(n) !== (n % 2 === 1)) return false;
  return true;
}
function isExactEvenSet(selected, total) {
  for (let n = 1; n <= total; n++) if (selected.has(n) !== (n % 2 === 0)) return false;
  return true;
}

function openRangePicker(idx) {
  const f = printState.selectedFiles[idx];
  if (!f || !(f.pageCount > 0)) return;
  const total = f.pageCount;
  const selected = new Set();
  for (const line of (f.rangeLines || [])) {
    const v = (line.value || '').trim();
    if (!v) continue;
    const parsed = parseSingleRange(v, total);
    if (parsed) parsed.forEach(p => selected.add(p));
  }
  rangePicker.fileIndex = idx;
  rangePicker.total = total;
  rangePicker.pages = [];
  for (let n = 1; n <= total; n++) rangePicker.pages.push({ n, sel: selected.has(n) });
  rangePicker.selAll = selected.size === total;
  rangePicker.selOdd = isExactOddSet(selected, total);
  rangePicker.selEven = isExactEvenSet(selected, total);
  renderRangePicker();
  openModal('rangePickerModal');
}

function renderRangePicker() {
  document.getElementById('rangePickerTitle').textContent = '共 ' + rangePicker.total + ' 页';
  document.getElementById('rangePickerGrid').innerHTML = rangePicker.pages.map(p =>
    `<view class="range-picker-cell ${p.sel ? 'selected' : ''}" data-page="${p.n}">${p.n}</view>`).join('');
  document.getElementById('rangePickerAll').classList.toggle('active', rangePicker.selAll);
  document.getElementById('rangePickerOdd').classList.toggle('active', rangePicker.selOdd);
  document.getElementById('rangePickerEven').classList.toggle('active', rangePicker.selEven);
}

function toggleRangeCell(n) {
  const p = rangePicker.pages.find(x => x.n === n);
  if (!p) return;
  p.sel = !p.sel;
  const selected = new Set(rangePicker.pages.filter(x => x.sel).map(x => x.n));
  rangePicker.selAll = selected.size === rangePicker.total;
  rangePicker.selOdd = isExactOddSet(selected, rangePicker.total);
  rangePicker.selEven = isExactEvenSet(selected, rangePicker.total);
  renderRangePicker();
}

function rangePickerSelectBy(selFn) {
  rangePicker.pages = rangePicker.pages.map(p => ({ n: p.n, sel: selFn(p.n) }));
  const selected = new Set(rangePicker.pages.filter(p => p.sel).map(p => p.n));
  rangePicker.selAll = selected.size === rangePicker.total;
  rangePicker.selOdd = isExactOddSet(selected, rangePicker.total);
  rangePicker.selEven = isExactEvenSet(selected, rangePicker.total);
  renderRangePicker();
}

function confirmRangePicker() {
  const idx = rangePicker.fileIndex;
  const f = printState.selectedFiles[idx];
  if (idx < 0 || !f) { closeModal('rangePickerModal'); return; }
  const selected = rangePicker.pages.filter(p => p.sel).map(p => p.n).sort((a, b) => a - b);
  f.rangeLines = selected.map(n => ({ value: String(n), error: '' })).concat([{ value: '', error: '' }]);
  f.pageRange = selected.join(',');
  f.singlePage = computeSinglePage(f);
  closeModal('rangePickerModal');
  // 原地更新卡片摘要（不整表重绘）：重绘会重建全部元素，触发 statusFadeIn 入场动画，
  // 导致"√已上传"/页数状态文字闪烁
  const card = document.querySelectorAll('#fileList .file-card')[idx];
  if (card) {
    const summary = card.querySelector('.range-summary-text');
    if (summary) {
      summary.textContent = f.pageRange ? '已选 ' + f.pageRange : '全部页';
      summary.classList.toggle('range-summary-all', !f.pageRange);
    }
    const modeRow = card.querySelector('.mode-row');
    if (modeRow) modeRow.classList.toggle('mode-row-collapsed', !!f.singlePage);
  }
  measureAll(150);
  // 卡片高度可能变化（模式行收起），过渡结束后再次测量（对齐小程序 _recalcFileListHeight）
  setTimeout(() => measureAll(320), 340);
}

/* ================= 定价 / 附加服务 ================= */

async function loadPricing() {
  try {
    const r = await api('/api/pricing');
    if (r.status === 200 && r.data && r.data.success) {
      const p = r.data.pricing;
      if (p.simplex_price != null) printState.simplexPrice = p.simplex_price;
      if (p.duplex_price != null) printState.duplexPrice = p.duplex_price;
      if (p.color_simplex_price != null) printState.colorSimplexPrice = p.color_simplex_price;
      if (p.color_duplex_price != null) printState.colorDuplexPrice = p.color_duplex_price;
      if (p.delivery_locations) printState.deliveryLocations = p.delivery_locations;
      if (p.delivery_percentages) printState.deliveryPercentages = p.delivery_percentages;
      if (p.urgency_levels) printState.urgencyOptions = p.urgency_levels;
      if (p.urgency_prices) printState.urgencyPrices = p.urgency_prices;
      if (p.cover_page_price != null) printState.coverPagePrice = p.cover_page_price;
      printState.pricingLoaded = true;
      const pct = printState.deliveryPercentages[printState.deliveryLocation];
      if (pct != null) printState.deliveryPercent = pct;
      renderExtParams();
      return true;   // S1-09：轮询调度器据此恢复基线间隔
    }
    return false;
  } catch (e) {
    return false;    // 默认值 + 轮询退避
  }
}

function renderExtParams() {
  document.getElementById('urgencyPicker').innerHTML = printState.urgencyOptions.map(u =>
    `<view class="picker-option ${printState.urgency === u ? 'picker-selected' : ''}" data-urg="${escHtml(u)}">
       <text>${escHtml(u)}</text><text class="picker-pct">¥${Number(printState.urgencyPrices[u] || 0).toFixed(2)}</text>
     </view>`).join('');
  document.getElementById('urgencyValue').textContent = printState.urgency;
  document.getElementById('deliveryPicker').innerHTML = printState.deliveryLocations.map(loc =>
    `<view class="picker-option ${printState.deliveryLocation === loc ? 'picker-selected' : ''}" data-loc="${escHtml(loc)}">
       <text>${escHtml(loc)}</text><text class="picker-pct">${printState.deliveryPercentages[loc] || 0}%</text>
     </view>`).join('');
  document.getElementById('deliveryLocationValue').textContent = printState.deliveryLocation;
  document.getElementById('deliverySwitch').classList.toggle('switch-on', printState.deliveryEnabled);
  // 派送地点列表的展开由 .delivery-collapse.delivery-open 控制（max-height 过渡），
  // 只改 style.display 会被 max-height:0 继续折叠 —— 必须同步切换类名。
  const deliveryOptions = document.getElementById('deliveryOptions');
  if (deliveryOptions) {
    deliveryOptions.classList.toggle('delivery-open', printState.deliveryEnabled);
    deliveryOptions.style.display = '';
  }
  updateCoverPrice();
  measureAll(150);
}

let _coverPriceTimer = null;
function updateCoverPrice(animate) {
  const tag = document.getElementById('coverPriceTag');
  const sw = document.getElementById('coverSwitch');
  const on = printState.coverPage || state.role === 'user';
  sw.classList.toggle('switch-on', on);
  tag.textContent = '¥' + Number(printState.coverPagePrice).toFixed(2);
  clearTimeout(_coverPriceTimer);
  if (animate === 'on') {
    // 打开：价格标签淡入（对齐小程序 coverPriceIn 0.3s spring）
    tag.style.display = '';
    tag.classList.remove('exiting');
    tag.classList.add('entering');
    _coverPriceTimer = setTimeout(() => tag.classList.remove('entering'), 350);
  } else if (animate === 'off') {
    // 关闭：价格标签淡出（对齐小程序 coverPriceOut 0.25s），动画结束后隐藏
    tag.classList.remove('entering');
    tag.classList.add('exiting');
    _coverPriceTimer = setTimeout(() => {
      tag.classList.remove('exiting');
      tag.style.display = 'none';
    }, 300);
  } else {
    // 初始/参数渲染：无动画直接定位
    tag.classList.remove('entering', 'exiting');
    tag.style.display = on ? '' : 'none';
  }
}

function toggleCoverPage() {
  if (state.role === 'user') { showToast('普通用户必须打印首页'); return; }
  printState.coverPage = !printState.coverPage;
  updateCoverPrice(printState.coverPage ? 'on' : 'off');
}

function toggleUrgencyPicker() {
  document.getElementById('urgencyPicker').classList.toggle('picker-expanded');
  // 展开/收起有 350ms 过渡，动画完成后重新测量滚动内容高度（对齐小程序 _scheduleMeasure）
  measureAll(150);
  setTimeout(() => measureAll(400), 400);
}

function selectUrgency(urg) {
  printState.urgency = urg;
  printState.urgencyPrice = printState.urgencyPrices[urg] || 0;
  renderExtParams();
  document.getElementById('urgencyPicker').classList.remove('picker-expanded');
  measureAll(150);
  setTimeout(() => measureAll(400), 400);
}

function toggleDelivery() {
  printState.deliveryEnabled = !printState.deliveryEnabled;
  printState.deliveryPercent = printState.deliveryEnabled
    ? (printState.deliveryPercentages[printState.deliveryLocation] || 0) : 0;
  renderExtParams();
}

function toggleDeliveryPicker() {
  document.getElementById('deliveryPicker').classList.toggle('picker-expanded');
  // 展开/收起有 350ms 过渡，动画完成后重新测量滚动内容高度（对齐小程序 _scheduleMeasure）
  measureAll(150);
  setTimeout(() => measureAll(400), 400);
}

function selectDeliveryLocation(loc) {
  printState.deliveryLocation = loc;
  printState.deliveryPercent = printState.deliveryPercentages[loc] || 0;
  renderExtParams();
  document.getElementById('deliveryPicker').classList.remove('picker-expanded');
  measureAll(150);
  setTimeout(() => measureAll(400), 400);
}

/* ================= 无障碍打印 / 预约 ================= */

function toggleAutoPrint() {
  printState.autoPrintEnabled = !printState.autoPrintEnabled;
  updateScheduleUI();
  const burst = document.getElementById('lightningBurst');
  if (!burst) return;
  if (printState.autoPrintEnabled) {
    // 爆发瞬间：闪白 + 抖动 + 环形冲击波（striking 类挂容器上）
    burst.classList.remove('reset', 'active');
    burst.classList.add('striking');
    setTimeout(() => drawLightningBolts(), 30);
    setTimeout(() => {
      burst.classList.remove('striking');
      fadeOutGlow();
    }, 350);
  } else {
    // 关闭：清除全部光效
    burst.classList.remove('striking', 'active', 'reset');
    stopBreathingGlow();
    const icon = document.getElementById('autoPrintIcon');
    if (icon) icon.style.textShadow = '';
    clearBoltCanvas();
  }
}

// 管理员自行打印：自己的订单不计入收益，归属提交者（后端仅管理员角色生效）
function toggleAdminPrint() {
  printState.adminPrintEnabled = !printState.adminPrintEnabled;
  const sw = document.getElementById('adminPrintSwitch');
  if (sw) sw.classList.toggle('switch-on', printState.adminPrintEnabled);
}

let _scheduleOptionsTimer = null;
let _scheduleLeaveTimer = null;

// 模式切换：两阶段过渡（收起旧选项 260ms → 换内容 → 展开新选项），对齐小程序
function setScheduleMode(mode) {
  if (mode === printState.scheduleMode) return;
  const at = document.getElementById('scheduleAtOptions');
  const cd = document.getElementById('scheduleCountdownOptions');
  const hadOptions = printState.scheduleMode !== 'now';
  const willHaveOptions = mode !== 'now';
  if (_scheduleOptionsTimer) clearTimeout(_scheduleOptionsTimer);

  const expand = (el) => {
    el.classList.add('collapsed');
    el.style.display = '';
    void el.offsetWidth;
    el.classList.remove('collapsed');
  };
  const finish = () => {
    printState.scheduleMode = mode;
    updateScheduleValues();
    document.querySelectorAll('[data-schedule-mode]').forEach(el => {
      el.classList.toggle('active', el.dataset.scheduleMode === mode);
    });
    measureAll(150);
  };

  if (hadOptions && willHaveOptions) {
    const current = printState.scheduleMode === 'at' ? at : cd;
    current.classList.add('collapsed');
    _scheduleOptionsTimer = setTimeout(() => {
      current.style.display = 'none';
      finish();
      expand(mode === 'at' ? at : cd);
    }, 260);
  } else if (hadOptions && !willHaveOptions) {
    const current = printState.scheduleMode === 'at' ? at : cd;
    current.classList.add('collapsed');
    _scheduleOptionsTimer = setTimeout(() => {
      current.style.display = 'none';
      finish();
    }, 260);
  } else {
    finish();
    expand(mode === 'at' ? at : cd);
  }
}

function buildScheduleDays() {
  const weekNames = ['周日', '周一', '周二', '周三', '周四', '周五', '周六'];
  const labels = ['今天', '明天', '后天'];
  return labels.map((label, i) => {
    const d = new Date();
    d.setDate(d.getDate() + i);
    return label + '(' + weekNames[d.getDay()] + ')';
  });
}

function updateScheduleValues() {
  const days = buildScheduleDays();
  document.getElementById('scheduleDayValue').textContent = days[printState.scheduleDayIndex];
  document.getElementById('scheduleTimeValue').textContent = printState.scheduleTime || '选择时间';
  document.getElementById('scheduleCountdownMinValue').textContent = String(printState.countdownMin).padStart(2, '0');
  document.getElementById('scheduleCountdownSecValue').textContent = String(printState.countdownSec).padStart(2, '0');
  document.getElementById('dayPickerOptions').innerHTML = days.map((d, i) =>
    `<view class="sheet-option ${i === printState.scheduleDayIndex ? 'sheet-option-selected' : ''}" data-day="${i}">
       <text>${escHtml(d)}</text>${i === printState.scheduleDayIndex ? '<text class="sheet-option-check">✓</text>' : ''}
     </view>`).join('');
}

// 面板展开/收起动画：max-height + opacity + translateY 过渡（对齐小程序 collapsed/expanded）
function updateScheduleUI() {
  const sw = document.getElementById('autoPrintSwitch');
  sw.classList.toggle('switch-on', printState.autoPrintEnabled);
  const panel = document.getElementById('schedulePanel');
  if (printState.autoPrintEnabled) {
    if (_scheduleLeaveTimer) { clearTimeout(_scheduleLeaveTimer); _scheduleLeaveTimer = null; }
    if (!printState._scheduleExpanded) {
      printState._scheduleExpanded = true;
      // 先以 collapsed 渲染，再切 expanded 触发 CSS 过渡
      panel.classList.add('collapsed');
      panel.style.display = '';
      void panel.offsetWidth;
      panel.classList.remove('collapsed');
      // 面板展开后选项行直接就位（当前模式）
      const at = document.getElementById('scheduleAtOptions');
      const cd = document.getElementById('scheduleCountdownOptions');
      at.classList.remove('collapsed');
      cd.classList.remove('collapsed');
      if (printState.scheduleMode === 'at') { at.style.display = ''; cd.style.display = 'none'; }
      else if (printState.scheduleMode === 'countdown') { cd.style.display = ''; at.style.display = 'none'; }
      else { at.style.display = 'none'; cd.style.display = 'none'; }
    }
  } else if (printState._scheduleExpanded) {
    printState._scheduleExpanded = false;
    panel.classList.add('collapsed');
    if (_scheduleLeaveTimer) clearTimeout(_scheduleLeaveTimer);
    _scheduleLeaveTimer = setTimeout(() => { panel.style.display = 'none'; }, 320);
  }
  document.querySelectorAll('[data-schedule-mode]').forEach(el => {
    el.classList.toggle('active', el.dataset.scheduleMode === printState.scheduleMode);
  });
  updateScheduleValues();
  measureAll(150);
}

function openScheduleDayPicker() { openModal('scheduleDayModal'); }

function openScheduleTimePicker() {
  const now = new Date();
  if (printState.scheduleDayIndex === 0 && now.getHours() === 23 && now.getMinutes() >= 59) {
    showToast('今天已无可用时间，请选择明天');
    return;
  }
  openModal('scheduleTimeModal');
  buildTimeWheels();
}

function buildTimeWheels() {
  const now = new Date();
  const curHour = now.getHours();
  const curMin = now.getMinutes();
  const isToday = printState.scheduleDayIndex === 0;
  let hourStart = 0, minuteStart = 0;
  if (isToday) {
    minuteStart = curMin + 1;
    if (minuteStart > 59) { minuteStart = 0; hourStart = curHour + 1; }
    else hourStart = curHour;
  }
  const hours = [];
  for (let h = hourStart; h <= 23; h++) hours.push(String(h).padStart(2, '0'));
  const buildMinuteList = (mStart) => {
    const list = [];
    for (let m = mStart; m <= 59; m++) list.push(String(m).padStart(2, '0'));
    return list;
  };
  // 解析已有选择：按选中小时构建对应的分钟列表，得到 (hi, mi) 与分钟值
  const t = (printState.scheduleTime || '').match(/^(\d{1,2}):(\d{2})$/);
  let hi = 0, mi = 0, minuteValue = -1;
  if (t) {
    const selH = parseInt(t[1], 10);
    const selM = parseInt(t[2], 10);
    const hiCand = hours.indexOf(String(selH).padStart(2, '0'));
    if (hiCand >= 0) {
      hi = hiCand;
      minuteValue = selM;
      const mStart2 = (isToday && selH === curHour) ? minuteStart : 0;
      const list2 = buildMinuteList(mStart2);
      mi = list2.indexOf(String(selM).padStart(2, '0'));
      if (mi < 0) {
        // 保存的分钟在新列表不可用（如已过时间）→ 回退到该小时首个可用分钟
        mi = 0;
        minuteValue = parseInt(list2[0], 10);
      }
    }
  }
  printState._wheelValues.hour = hi;
  printState._wheelValues.minute = mi;
  printState._wheelValues.minuteValue = minuteValue;
  buildWheel('hourWheel', hours, hi, idx => {
    printState._wheelValues.hour = idx;
    refreshMinuteWheel(idx, hourStart, curHour, minuteStart);
  });
  refreshMinuteWheel(hi, hourStart, curHour, minuteStart);
}

function refreshMinuteWheel(hourIdx, hourStart, curHour, minuteStart) {
  const isToday = printState.scheduleDayIndex === 0;
  const selectedHour = hourStart + hourIdx;
  // 对齐小程序 _buildMinuteItems：今天且选中当前小时 → curMin+1..59；未来小时/明天 → 00-59
  const mStart = (isToday && selectedHour === curHour) ? minuteStart : 0;
  const minutes = [];
  for (let m = mStart; m <= 59; m++) minutes.push(String(m).padStart(2, '0'));
  // 换小时时保留分钟值：新列表仍包含该分钟则保持，否则回退到该小时首个可用分钟
  let mi = 0;
  const want = printState._wheelValues.minuteValue;
  if (want >= 0) {
    const idx = minutes.indexOf(String(want).padStart(2, '0'));
    if (idx >= 0) mi = idx;
  }
  printState._wheelValues.minute = mi;
  printState._wheelValues.minuteValue = parseInt(minutes[mi], 10);
  buildWheel('minuteWheel', minutes, mi, idx => {
    printState._wheelValues.minute = idx;
    printState._wheelValues.minuteValue = parseInt(minutes[idx], 10);
  });
}

// 通用滚轮：原生滚动 + 松手静止后吸附
// 索引判定用"item 中心到视口中心的距离最近"（与吸附目标同一规则），
// 不依赖间距测量，避免 offsetHeight/offsetTop 舍入在长列表累积误差导致高亮错位
//
// 2026-11-02（用户反馈：「滑动的时候阻力感太大」）根因：原来靠 CSS
// `scroll-snap-type: y mandatory` 做吸附 —— Chromium 在**每次松手**时就把惯性收敛到最近的
// 吸附点，一次手势几乎只走一格（划得越快越明显），这就是"粘手/阻力"的来源
// （`scroll-snap-stop: always` 只会更硬；`y proximity` 也仍在松手那一瞬接管惯性）。
// 现在改为**完全不做 CSS snap**：拖动与惯性 100% 交给原生滚动（轻扫即走、1:1 跟手），
// 停下之后再由 JS 平滑吸附到最近一格的中央（轻扫过 5 格就停在第 5 格）。
// 契约不变：readWheelIndex() / confirmScheduleTime() 仍按"item 中心离视口中心最近"取索引。
const WHEEL_SNAP_IDLE_MS = 140;  // 手指/惯性静止多久后吸附（太快会在惯性里截断，太慢显得没收住）
const WHEEL_SNAP_MAX_MS = 420;   // smooth 滚动兜底复位时间（环境不支持 smooth 时也要解锁）
// 2026-11-26（用户：「点击任意一个未选中的数字，那个数字会高亮，但列表不滚过去」）：
// 点某一格必须让列表真的滚到那一格。手势位移超过这个像素数就按"拖动"处理、不当作点选
// （浏览器对明显拖动的触摸本来就不派发 click，这里再兜一层，避免慢速拖动结束时误触）。
const WHEEL_TAP_MAX_MOVE = 8;
function buildWheel(wheelId, items, selectedIndex, onChange) {
  const col = document.getElementById(wheelId);
  col.innerHTML = `
    <view class="wheel-indicator"></view>
    <view class="wheel-viewport">
      <view class="wheel-items">
        ${items.map((it, i) => `<view class="wheel-item ${i === selectedIndex ? 'wheel-item-active' : ''}" data-i="${i}">${escHtml(it)}</view>`).join('')}
      </view>
    </view>`;
  const vp = col.querySelector('.wheel-viewport');
  const first = vp.querySelector('.wheel-item');
  if (!first) return;
  const nearestIndex = () => {
    const list = vp.querySelectorAll('.wheel-item');
    if (!list.length) return 0;
    const vpCenter = vp.scrollTop + vp.clientHeight / 2;
    let best = 0, bestD = Infinity;
    for (let i = 0; i < list.length; i++) {
      const c = list[i].offsetTop + list[i].offsetHeight / 2;
      const d = Math.abs(c - vpCenter);
      if (d < bestD) { bestD = d; best = i; }
    }
    return best;
  };
  // 第 i 项居中时该有的 scrollTop（与 centerItem 同一算法；布局未就绪返回 null 表示这轮跳过）
  const targetTopFor = (i) => {
    const list = vp.querySelectorAll('.wheel-item');
    const el = list[i] || list[0];
    if (!el) return null;
    const h = el.offsetHeight;
    if (!h) return null; // 布局未就绪（如弹窗还没显示），不吸附，等下一次 scroll
    return Math.max(0, el.offsetTop + h / 2 - vp.clientHeight / 2);
  };
  const centerItem = (i) => {
    const list = vp.querySelectorAll('.wheel-item');
    const el = list[i] || list[0];
    if (!el) return false;
    const h = el.offsetHeight;
    if (!h) return false; // 布局未就绪（如弹窗未显示），下一帧重试
    vp.scrollTop = Math.max(0, el.offsetTop + h / 2 - vp.clientHeight / 2);
    return true;
  };
  const scrollTo = (i) => {
    if (!centerItem(i)) requestAnimationFrame(() => scrollTo(i));
  };
  scrollTo(selectedIndex);
  let deb = null;         // onChange 去抖（原逻辑：120ms）
  let snapTimer = null;   // 静止吸附定时器
  let snapping = false;   // 吸附动画进行中（期间不再重复排吸附，避免自己和自己抢 scrollTop）
  let touching = false;   // 手指还在屏幕上（跟手优先，一律不吸附）
  const prefersReducedMotion = () =>
    !!(window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches);
  const cancelSnap = () => { if (snapTimer) { clearTimeout(snapTimer); snapTimer = null; } };
  // 吸附锁的「代次」：解锁定时器只认自己那一代。
  // 否则上一次吸附留下的 420ms 定时器会在新一轮动画（点选 or 新吸附）中途把 snapping 解开，
  // 于是 update() 排一次吸附、和正在跑的 smooth 抢 scrollTop —— 现场表现是"滚到一半被拽一下"。
  let snapGen = 0;
  const lockSnapping = () => {
    snapping = true;
    const gen = ++snapGen;
    setTimeout(() => { if (snapGen === gen) snapping = false; }, WHEEL_SNAP_MAX_MS);
  };
  const unlockSnapping = () => { snapping = false; snapGen++; };
  const snapToNearest = () => {
    snapTimer = null;
    if (touching) { unlockSnapping(); return; }   // 手指又按下去了，让位
    const idx = Math.max(0, Math.min(items.length - 1, nearestIndex()));
    const target = targetTopFor(idx);
    if (target === null || Math.abs(vp.scrollTop - target) < 0.5) { unlockSnapping(); return; }
    lockSnapping();
    try {
      vp.scrollTo({ top: target, behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
    } catch (e) {
      vp.scrollTop = target; // 老环境不支持 options 形式
    }
  };
  const scheduleSnap = () => {
    cancelSnap();
    snapTimer = setTimeout(snapToNearest, WHEEL_SNAP_IDLE_MS);
  };
  /* ---- 点选某一格：让列表真的滚过去（2026-11-26 用户反馈的第二个 bug） ----
     旧实现只有 scroll/touch 监听，点一下只会因为浏览器把手指按下当成"轻微滚动"而
     让相邻格高亮一下，列表本身不动 ⇒ 用户看到"数字亮了但没滚过去"。
     这里用事件委托接 click（每格带 data-i），走与吸附同一条路径：
     targetTopFor(i) 算落点 → smooth 滚过去 → 停稳后由 update() 收尾（高亮 + onChange）。 */
  const itemIndexFromEvent = (e) => {
    let el = e && e.target;
    while (el && el !== vp && el !== col) {
      if (el.classList && el.classList.contains && el.classList.contains('wheel-item')) {
        const raw = (el.dataset && el.dataset.i != null)
          ? el.dataset.i
          : (typeof el.getAttribute === 'function' ? el.getAttribute('data-i') : null);
        const i = parseInt(raw, 10);
        return isNaN(i) ? -1 : i;
      }
      el = el.parentNode;
    }
    return -1;
  };
  const goToIndex = (i) => {
    if (!(i >= 0 && i < items.length)) return;
    cancelSnap();
    unlockSnapping();
    const target = targetTopFor(i);
    if (target === null) {           // 布局未就绪（弹窗还没显示）：等下一帧再来
      requestAnimationFrame(() => goToIndex(i));
      return;
    }
    // 已经在正中：不必滚（同值写 scrollTop 也会让人以为"没反应"，但高亮本就对）
    if (Math.abs(vp.scrollTop - target) < 0.5) { update(); return; }
    lockSnapping();                  // 期间不要再排吸附，别自己和自己抢 scrollTop
    try {
      vp.scrollTo({ top: target, behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
    } catch (e) {
      vp.scrollTop = target;         // 老环境不支持 options 形式
    }
  };
  let touchStartX = 0, touchStartY = 0, touchMoved = false;
  const onTouchStart = (e) => {
    touching = true; unlockSnapping(); cancelSnap();
    touchMoved = false;
    const p = e && (e.touches ? e.touches[0] : e);
    touchStartX = p && typeof p.clientX === 'number' ? p.clientX : 0;
    touchStartY = p && typeof p.clientY === 'number' ? p.clientY : 0;
  };
  const onTouchMove = (e) => {
    const p = e && (e.touches ? e.touches[0] : e);
    if (!p || typeof p.clientX !== 'number') return;
    if (Math.abs(p.clientX - touchStartX) > WHEEL_TAP_MAX_MOVE
      || Math.abs(p.clientY - touchStartY) > WHEEL_TAP_MAX_MOVE) touchMoved = true;
  };
  const onTouchEnd = () => {
    touching = false;
    // 拖动结束照旧吸附；点选则在紧随其后的 click 里接管（click 会先 cancelSnap）
    if (!touchMoved) cancelSnap();
    scheduleSnap();
  };
  const update = () => {
    const idx = Math.max(0, Math.min(items.length - 1, nearestIndex()));
    vp.querySelectorAll('.wheel-item').forEach((el, i) => el.classList.toggle('wheel-item-active', i === idx));
    if (deb) clearTimeout(deb);
    deb = setTimeout(() => { if (typeof onChange === 'function') onChange(idx); }, 120);
    // 吸附只在"这段时间没有新的 scroll"之后触发：拖动/惯性每帧都有 scroll ⇒ 不会被打断
    if (!touching && !snapping) scheduleSnap();
  };
  vp.addEventListener('scroll', update, { passive: true });
  vp.addEventListener('touchstart', onTouchStart, { passive: true });
  vp.addEventListener('touchmove', onTouchMove, { passive: true });
  vp.addEventListener('touchend', onTouchEnd, { passive: true });
  vp.addEventListener('touchcancel', onTouchEnd, { passive: true });
  vp.addEventListener('click', (e) => {
    if (touchMoved) { touchMoved = false; return; }   // 刚才是拖动，不是点选
    const i = itemIndexFromEvent(e);
    if (i >= 0) goToIndex(i);
  });
}

function openScheduleCountdownPicker() {
  const cds = Array.from({ length: 60 }, (_, i) => String(i).padStart(2, '0'));
  openModal('scheduleCountdownModal');
  buildWheel('countdownMinuteWheel', cds, printState.countdownMin, idx => { printState._wheelValues.cdMin = idx; });
  buildWheel('countdownSecondWheel', cds, printState.countdownSec, idx => { printState._wheelValues.cdSec = idx; });
}

function confirmScheduleTime() {
  const hourIdx = readWheelIndex('hourWheel');
  const minuteIdx = readWheelIndex('minuteWheel');
  const hh = (document.querySelectorAll('#hourWheel .wheel-item')[hourIdx] || {}).textContent || '';
  const mm = (document.querySelectorAll('#minuteWheel .wheel-item')[minuteIdx] || {}).textContent || '';
  if (!hh || !mm) { showToast('请选择有效时间'); return; }
  printState.scheduleTime = hh + ':' + mm;
  closeModal('scheduleTimeModal');
  updateScheduleUI();
}

function confirmScheduleCountdown() {
  printState.countdownMin = readWheelIndex('countdownMinuteWheel');
  printState.countdownSec = readWheelIndex('countdownSecondWheel');
  if (printState.countdownMin === 0 && printState.countdownSec === 0) { showToast('请选择有效倒计时'); return; }
  closeModal('scheduleCountdownModal');
  updateScheduleUI();
}

// 读取滚轮当前选中索引：item 中心离视口中心最近的项（与 scroll-snap-align:center 同一规则）
function readWheelIndex(wheelId) {
  const col = document.getElementById(wheelId);
  const vp = col.querySelector('.wheel-viewport');
  const list = col.querySelectorAll('.wheel-item');
  if (!list.length) return 0;
  const vpCenter = vp.scrollTop + vp.clientHeight / 2;
  let best = 0, bestD = Infinity;
  for (let i = 0; i < list.length; i++) {
    const c = list[i].offsetTop + list[i].offsetHeight / 2;
    const d = Math.abs(c - vpCenter);
    if (d < bestD) { bestD = d; best = i; }
  }
  return best;
}

function validateSchedule() {
  if (!printState.autoPrintEnabled) return '';
  if (printState.scheduleMode === 'at') {
    const time = (printState.scheduleTime || '').trim();
    if (!time) return '请选择预约时间';
    const m = /^(\d{1,2}):(\d{2})$/.exec(time);
    if (!m) return '预约时间格式不正确';
    const hh = parseInt(m[1], 10), mm = parseInt(m[2], 10);
    if (hh > 23 || mm > 59) return '预约时间格式不正确';
    return '';
  }
  if (printState.scheduleMode === 'countdown') {
    if (printState.countdownMin > 59 || printState.countdownSec > 59) return '倒计时时长无效';
    if (printState.countdownMin === 0 && printState.countdownSec === 0) return '倒计时时长必须大于 0';
    return '';
  }
  return '';
}

function scheduleDisplayText() {
  if (!printState.autoPrintEnabled) return '';
  if (printState.scheduleMode === 'now') return '立即开始打印';
  if (printState.scheduleMode === 'at') {
    return buildScheduleDays()[printState.scheduleDayIndex] + ' ' + printState.scheduleTime + ' 开始打印';
  }
  return printState.countdownMin + ' 分 ' + printState.countdownSec + ' 秒后开始打印';
}

/* ================= 闪电 canvas + 光晕（移植小程序 index.js） ================= */

let _glowTimer = null;
let _breathTimer = null;

// 爆发后 JS 逐帧渐隐 text-shadow（30rpx/12rpx/6rpx → cqw）
function fadeOutGlow() {
  stopBreathingGlow();
  const icon = document.getElementById('autoPrintIcon');
  if (!icon) return;
  let step = 0;
  const MAX = 8;
  const tick = () => {
    if (step >= MAX) {
      icon.style.textShadow = '';
      if (printState.autoPrintEnabled) startBreathingGlow();
      return;
    }
    const t = step / MAX;
    const a = (1 - t) * (1 - t); // ease-out
    icon.style.textShadow =
      '0 0 ' + (4 * a).toFixed(3) + 'cqw rgba(255,255,255,' + a.toFixed(3) + '), ' +
      '0 0 ' + (1.6 * a).toFixed(3) + 'cqw rgba(255,229,0,' + a.toFixed(3) + '), ' +
      '0 0 ' + (0.8 * a).toFixed(3) + 'cqw rgba(255,149,0,' + a.toFixed(3) + ')';
    step++;
    _glowTimer = setTimeout(tick, 60);
  };
  tick();
}

// 呼吸光晕：ON 状态常驻（~3s 周期正弦波）
function startBreathingGlow() {
  stopBreathingGlow();
  const icon = document.getElementById('autoPrintIcon');
  if (!icon) return;
  let frame = 0;
  _breathTimer = setInterval(() => {
    frame++;
    const t = (frame % 30) / 30;
    const pulse = 0.5 + 0.5 * Math.sin(t * Math.PI * 2);
    const alpha = 0.12 + pulse * 0.58;
    const blur = (3 + pulse * 10) * 0.1333; // rpx→cqw
    icon.style.textShadow =
      '0 0 ' + (blur * 0.5).toFixed(3) + 'cqw rgba(255,255,255,' + (alpha * 0.35).toFixed(3) + '), ' +
      '0 0 ' + blur.toFixed(3) + 'cqw rgba(255,225,0,' + alpha.toFixed(3) + '), ' +
      '0 0 ' + (blur * 2).toFixed(3) + 'cqw rgba(255,180,0,' + (alpha * 0.5).toFixed(3) + ')';
  }, 100);
}

function stopBreathingGlow() {
  if (_breathTimer) { clearInterval(_breathTimer); _breathTimer = null; }
}

function clearBoltCanvas() {
  const canvas = document.getElementById('boltCanvas');
  if (canvas && canvas.getContext) {
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, canvas.width, canvas.height);
  }
}

// 递归闪电折线（中点位移 + 多级分支）——移植小程序 _paintFork
function paintFork(ctx, x1, y1, x2, y2, displace, depth, thickness) {
  if (displace < 1.5 || depth > 7) {
    ctx.beginPath();
    ctx.moveTo(x1, y1);
    ctx.lineTo(x2, y2);
    const t = thickness * (1 - depth * 0.07);
    const alpha = Math.max(0.25, t);
    const colors = [
      'rgba(255,255,255,' + alpha.toFixed(3) + ')',
      'rgba(255,235,50,' + (alpha * 0.92).toFixed(3) + ')',
      'rgba(255,200,0,' + (alpha * 0.70).toFixed(3) + ')',
      'rgba(255,150,50,' + (alpha * 0.48).toFixed(3) + ')',
    ];
    ctx.strokeStyle = colors[Math.min(depth, colors.length - 1)];
    ctx.lineCap = 'round';
    ctx.lineWidth = Math.max(0.4, thickness * (2.0 - depth * 0.18));
    ctx.stroke();
    return;
  }
  const jitter = displace * 1.2;
  const midX = (x1 + x2) / 2 + (Math.random() - 0.5) * jitter;
  const midY = (y1 + y2) / 2 + (Math.random() - 0.5) * jitter;
  paintFork(ctx, x1, y1, midX, midY, displace * 0.55, depth + 1, thickness);
  paintFork(ctx, midX, midY, x2, y2, displace * 0.55, depth + 1, thickness);
  if (Math.random() < 0.35 && depth < 4 && depth > 0) {
    const bx = midX + (Math.random() - 0.5) * displace * 2.0;
    const by = midY + (Math.random() - 0.5) * displace * 2.0;
    paintFork(ctx, midX, midY, bx, by, displace * 0.3, depth + 2, thickness * 0.55);
  }
  if (Math.random() < 0.15 && depth < 3 && depth > 1) {
    const tx = x2 + (Math.random() - 0.5) * displace * 1.5;
    const ty = y2 + (Math.random() - 0.5) * displace * 1.5;
    paintFork(ctx, x2, y2, tx, ty, displace * 0.2, depth + 3, thickness * 0.4);
  }
}

// Canvas 绘制闪电（随机方向 + 多级分支 + 光晕层 + 6 帧淡出）
function drawLightningBolts() {
  const canvas = document.getElementById('boltCanvas');
  if (!canvas) return;
  const dpr = window.devicePixelRatio || 2;
  const cssW = canvas.offsetWidth || 100;
  const cssH = canvas.offsetHeight || 100;
  canvas.width = cssW * dpr * 2;
  canvas.height = cssH * dpr * 2;
  const ctx = canvas.getContext('2d');
  ctx.scale(dpr * 2, dpr * 2);
  ctx.imageSmoothingEnabled = true;

  const w = cssW, h = cssH, cx = w / 2, cy = h / 2;
  const draw = (alpha) => {
    ctx.clearRect(0, 0, w, h);
    if (alpha > 0.04) {
      const grad = ctx.createRadialGradient(cx, cy, 1, cx, cy, w * 0.48);
      grad.addColorStop(0, 'rgba(255,235,50,' + (alpha * 0.40).toFixed(3) + ')');
      grad.addColorStop(0.4, 'rgba(255,210,0,' + (alpha * 0.18).toFixed(3) + ')');
      grad.addColorStop(1, 'rgba(255,180,0,0)');
      ctx.fillStyle = grad;
      ctx.fillRect(0, 0, w, h);
    }
    ctx.globalAlpha = alpha;
    const mainCount = 2 + Math.round(Math.random());
    for (let i = 0; i < mainCount; i++) {
      const angle = Math.random() * Math.PI * 2;
      const len = 13 + Math.random() * 10;
      paintFork(ctx, cx, cy, cx + Math.cos(angle) * len, cy + Math.sin(angle) * len, 10, 0, 1.0);
    }
    const subCount = 1 + Math.round(Math.random());
    for (let i = 0; i < subCount; i++) {
      const angle = Math.random() * Math.PI * 2;
      const len = 8 + Math.random() * 7;
      paintFork(ctx, cx, cy, cx + Math.cos(angle) * len, cy + Math.sin(angle) * len, 8, 0, 0.7);
    }
    ctx.globalAlpha = 1;
  };

  draw(1);
  let step = 0;
  const steps = 6;
  const timer = setInterval(() => {
    step++;
    if (step > steps) { clearInterval(timer); return; }
    draw(1 - step / steps);
  }, 80);
}

/* ================= 提交 ================= */

function onSubmit() {
  const files = printState.selectedFiles;
  if (state.role !== 'user' && state.role !== 'admin') { openModal('denyModal'); return; }
  if (!files.length) { showToast('请先选择打印文件'); return; }
  if (files.some(f => f.uploading)) { showToast('文件上传中，请稍候'); return; }

  const printable = files.filter(f => !f.excelWarning && !f.unsupportedFormat);
  const unsupportedCount = files.length - printable.length;
  if (printable.length === 0) {
    // 对齐小程序：全部不支持 → 弹窗"任务发起失败"
    openModal('failModal');
    return;
  }
  if (unsupportedCount > 0) {
    document.getElementById('unsupportedCount').textContent = unsupportedCount;
    openModal('unsupportedModal');
    return;
  }
  if (files.some(f => f.failed || !f.fileId)) { showToast('有文件未上传成功，请重新选择'); return; }
  for (const f of files) {
    if (!f.copies || f.copies < 1) { showToast('"' + f.name + '" 份数无效'); return; }
  }
  const unverified = files.filter(f => {
    if (f.isImage || f.excelWarning || f.unsupportedFormat) return false;
    if (!f.pageRange || !f.pageRange.trim()) return false;
    return (f.pageCount || 0) <= 0;
  });
  if (unverified.length > 0) { openModal('pageCountModal'); return; }
  for (const f of files) {
    if (f.pageCount === 1) continue;
    if ((f.rangeLines || []).some(line => line.error)) { showToast('"' + f.name + '" 页码范围有误'); return; }
  }
  // 「封面单独打印」提交前本地阻断（契约 §6）：重算一遍（用户可能没失焦就点了提交），
  // 任一行有 error（格式错/超页数/重叠/不在页码范围）即打回；空 = 功能关闭，不算错。
  for (const f of files) {
    if (f.excelWarning || f.unsupportedFormat) continue;
    if (!f.simplexEnabled || simplexDisabledFor(f)) continue;
    _normalizeAndValidateSimplexLines(f, false);
    if ((f.simplexLines || []).some(line => line.error)) {
      showToast('"' + f.name + '" 封面单独打印页码有误');
      renderFileList();
      return;
    }
    // 开着却一行合法页都没有 ⇒ 拦下（空串 = 关闭，静默提交等于顾客以为开了、实际整份双面；
    // 2026-11-18 订单 HN20261118-0017 就是这个形态）
    if (!f.simplexPages) {
      showToast('"' + f.name + '" 已打开「封面单独打印」但没填单面页（如 1）', 2400);
      renderFileList();
      return;
    }
  }
  const scheduleErr = validateSchedule();
  if (scheduleErr) { showToast(scheduleErr, 2500); return; }
  // 2026-12：目标设备暂停接单（仅作转换）—— 决策：允许提交排队；
  // 无障碍「立即」单显式提示：无法立即出纸，可改为排队（恢复后自动处理）。
  const _pausedDev = (typeof getSelectedDevice === 'function') ? getSelectedDevice() : null;
  if (_pausedDev && _pausedDev.order_paused === true &&
      printState.autoPrintEnabled && printState.scheduleMode === 'now') {
    const _devLabel = _pausedDev.label || _pausedDev.device_name || _pausedDev.client_id;
    const _pt = (typeof pauseTextOf === 'function') ? pauseTextOf(_pausedDev) : '暂停接单';
    showConfirm('当前暂停接单',
      '目标设备「' + _devLabel + '」当前暂停接单（' + _pt + '）。无法立即自动出纸；可以改为排队，设备恢复接单后会按顺序处理。',
      '继续排队', '#FF9500', () => { doSubmit(false); });
    return;
  }
  doSubmit(false);
}

function doSubmit(skipPageValidation) {
  if (printState.submitting) return;
  // S2-08（DS-19）：隐私告知必须由顾客**主动勾选**后才提交（三个提交入口都经过这里）
  if (!printState.privacyAgreed) {
    // 首次使用没确认 / 清过缓存 → 弹告知层并要求先确认（同意一次永久记住，之后不再每单勾选）
    openPrivacySheet();
    showToast('请先阅读并同意《文件使用与隐私说明》', 2500);
    return;
  }
  const printable = printState.selectedFiles.filter(f => !f.excelWarning && !f.unsupportedFormat);
  const _pausedDev2 = (typeof getSelectedDevice === 'function') ? getSelectedDevice() : null;
  const _pauseQueueHint = (_pausedDev2 && _pausedDev2.order_paused === true)
    ? ('目标设备「' + (_pausedDev2.label || _pausedDev2.device_name || _pausedDev2.client_id) +
       '」当前暂停接单（' + ((typeof pauseTextOf === 'function') ? pauseTextOf(_pausedDev2) : '暂停接单') +
       '）。订单已提交排队，设备恢复接单后按顺序处理。')
    : '';
  printState.submitting = true;
  const btn = document.getElementById('submitBtn');
  btn.disabled = true;
  btn.textContent = '提交中…';

  const filesPayload = printable.map((f, fileIndex) => {
    const lines = (f.rangeLines || []).filter(l => (l.value || '').trim() && !l.error);
    const range = lines.map(l => l.value.trim()).join(',');
    return {
      file_id: f.fileId,
      file: f.name,
      copies: Number(f.copies),
      page_range: (f.pageCount === 1) ? '' : (range || f.pageRange || ''),
      duplex: (f.isImage || f.pageCount === 1 || f.singlePage) ? 'off' : (f.duplex || 'on'),
      image_orientation: f.isImage ? (f.imageOrientation || 'auto') : 'auto',
      // 2026-12：Markdown 转换引擎（仅 .md 有意义；非 .md 传空串，后端白名单归一）
      md_engine: isMdFileName(f.name) ? mdEngineOf(f) : '',
      // 「封面单独打印」：勾选且校验通过才传（空串 = 关闭）；单面/单页时按契约不落该值。
      // 「排除末尾空白页」：始终 0/1 显式传，旧后端忽略未知键，不影响老客户端。
      simplex_pages: (f.simplexEnabled && !simplexDisabledFor(f) && f.simplexPages) ? f.simplexPages : '',
      // 图片与只有 1 页的文档没有「末尾空白页」可排：一律报 0，
      // 否则详情卡会把「已排除末尾空白页」挂在 1 页文件上（2026-11-16）。
      blank_tail_exclude: (!f.isImage && f.pageCount !== 1 && f.excludeBlankTail) ? 1 : 0,
      // 2026-12 收官功能包：颜色模式 / 对照 / 通用每版多页
      color_mode: normalizeColorMode(f.colorMode),
      collate: f.collate === false ? 0 : 1,
      pages_per_sheet: nupAppliesFor(f.name) ? normalizePagesPerSheet(f.pagesPerSheet) : 1,
      // 按钮排序 / 捆绑集合（2026-12）：sort_index 按 payload 顺序从 0 起；
      // 同一 bundle_id 的成员在本次提交里连续，后端按它分组（空串 = 不属于任何集合）。
      sort_index: fileIndex,
      bundle_id: f.bundleId || '',
      bundle_label: f.bundleLabel || '',
    };
  });

  api('/api/submit_order', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      client_request_id: Date.now().toString(36) + Math.random().toString(36).slice(2, 10),
      // 发起端标记：APP（后端写入 orders.source，统计页区分下单渠道）
      client: 'app',
      duplex: 'on',
      files: filesPayload,
      delivery_enabled: printState.deliveryEnabled ? 1 : 0,
      delivery_location: printState.deliveryLocation,
      delivery_percentage: printState.deliveryPercent,
      urgency: printState.urgency,
      urgency_price: printState.urgencyPrice,
      cover_page: (state.role === 'user' || printState.coverPage) ? 1 : 0,
      cover_page_price: printState.coverPagePrice,
      remark: printState.remark || '',
      skip_page_validation: skipPageValidation ? 1 : 0,
      // 目标设备（多设备接单）：用户选择的接单设备，订单只发往该设备
      target_client_id: (typeof selectedDeviceId !== 'undefined') ? (selectedDeviceId || '') : '',
      // S2-08：本单文件的保留模式（提交时定稿；-1 立即删除 / 0 服务器管理）
      retention_hours: Number(printState.retentionHours) || 0,
      retention_mode: printState.retentionHours === -1 ? 'immediate' : 'server',
      auto_print: printState.autoPrintEnabled ? 1 : 0,
      // v24.1：管理员自行打印（后端仅管理员角色生效；自己的订单不计入收益）
      is_admin_print: (state.role === 'admin' && printState.adminPrintEnabled) ? 1 : 0,
      schedule_mode: printState.autoPrintEnabled ? printState.scheduleMode : 'now',
      schedule_day: printState.autoPrintEnabled && printState.scheduleMode === 'at' ? printState.scheduleDayIndex : 0,
      schedule_time: printState.autoPrintEnabled && printState.scheduleMode === 'at' ? printState.scheduleTime : '',
      countdown_seconds: printState.autoPrintEnabled && printState.scheduleMode === 'countdown'
        ? (printState.countdownMin * 60 + printState.countdownSec) : 0,
    }),
  }).then(r => {
    printState.submitting = false;
    btn.disabled = false;
    btn.textContent = '提交打印任务';
    if (r.status === 200 && r.data && r.data.success) {
      printState._lastOrderResult = r.data;
      document.getElementById('successOrderNumber').textContent = r.data.order_number || '';
      const st = scheduleDisplayText();
      const stEl = document.getElementById('successScheduleText');
      const defEl = document.getElementById('successDefaultText');
      const apText = (state.role === 'admin' && printState.adminPrintEnabled) ? '已标记管理员自行打印，不计入收益' : '';
      const apEl = document.getElementById('successAdminPrintText');
      if (stEl) { stEl.textContent = st; stEl.style.display = st ? '' : 'none'; }
      if (apEl) { apEl.textContent = apText; apEl.style.display = apText ? '' : 'none'; }
      const phEl = document.getElementById('successPauseHint');
      if (phEl) {
        phEl.textContent = _pauseQueueHint ? ('⏸ ' + _pauseQueueHint) : '';
        phEl.style.display = _pauseQueueHint ? '' : 'none';
      }
      if (defEl) defEl.style.display = (st || apText || _pauseQueueHint) ? 'none' : '';
      // 页数未完成计算（Word/md 等需本地转换的类型，接管设备离线时等不到）
      // → 弹窗内先亮出提示：此时价格无效，点「复制价格」会被拦下
      refreshPriceInvalidHint();
      openModal('successModal');
      // 对齐小程序：提交成功后先收起文件列表（保留数据），关闭弹窗时再清空
      const scroll = document.getElementById('fileListScroll');
      if (scroll) animateFileListHeight(scroll, 0, 300);
    } else {
      showToast((r.data && r.data.message) || '服务器错误，请稍后重试', 2500);
    }
  }).catch(() => {
    printState.submitting = false;
    btn.disabled = false;
    btn.textContent = '提交打印任务';
    showToast('提交结果未知，请到"我的订单"确认后重试', 2500);
  });
}

// 成功弹窗关闭时清空文件列表（对齐小程序 onCloseModal）
function clearFilesAfterSuccess() {
  // 计时器按文件对象停（旧实现遍历索引表，与文件对象已解耦 → 会漏停/错停）
  printState.selectedFiles.forEach(f => { stopPageCountPoll(f); stopUploadTimer(f); });
  printState.selectedFiles = [];
  // 捆绑集合状态一并复位（多选模式 / 勾选 / 折叠态都不跨单残留）
  printState.bundleSelectMode = false;
  printState.bundleSelection = [];
  printState.bundleCollapsed = {};
  // S2-08（2026-10-26）：同意已持久化，**不再**在本单结束后清空（旧行为会让下一单重新勾选）
  // 订单发起后清空备注（与文件列表同步复位，输入框高度/计数回到初始状态）
  printState.remark = '';
  const remarkInput = document.getElementById('remarkInput');
  const remarkCount = document.getElementById('remarkCount');
  if (remarkInput) {
    remarkInput.value = '';
    remarkInput.style.height = '';
    if (remarkCount) remarkCount.textContent = '0/100';
  }
  const scroll = document.getElementById('fileListScroll');
  if (scroll) scroll.style.height = '';
  // 价格提示随成功弹窗一起复位（下次提交重新判定）
  const hintEl = document.getElementById('successPriceHint');
  if (hintEl) { hintEl.textContent = ''; hintEl.style.display = 'none'; }
  renderFileList();
  updateFileBadge(false);
}

/* ================= 价格计算 / 复制 ================= */

/* ---- 页数可信度：复制价格的前置校验（与小程序同口径）-------------------------

   后端只对 PDF 能自己数页（pypdf）；Word / Excel / Markdown / TXT / CSV 都必须由
   **本地打印工具**转换后才是真实页数，上传/提交时后端只能按 1 页兜底估算：
     · Word（doc/docx）、表格（xls/xlsx）：上传时 page_count=0（等本地工具回报），提交
       订单时后端取不到页数 → 按 1 页算价（app.py submit_order 的 `or 1`）；
     · md / txt / csv：上传时被 get_file_page_count 直接按 1 页写入。
   于是接管设备离线（等不到页数回报）时，这类文件的页数是假值，价格比实收少算。
   对策：「复制价格 / 复制详细价格」前校验——只要有一个文件页数不可信就拒绝复制并提示。
   可信判据：page_count > 0 且（PDF/图片由后端直接数页 → 可信；上述类型必须
   page_count_verified=1，即本地打印工具转换回报过）。 */
// 表格（xls/xlsx）同属「必须本地打印工具分析」一类（2026-11-15 Excel 接入）：服务端不数页，
// 未 verified 的页数一律不可信。
const PAGE_COUNT_LOCAL_EXTS = ['doc', 'docx', 'md', 'txt', 'csv', 'xls', 'xlsx', 'wps', 'et', 'rtf',
  'ppt', 'pptx'];
const PAGE_COUNT_LOCAL_TYPE_LABELS = { doc: 'Word', docx: 'Word', wps: 'Word', rtf: 'Word', md: 'Markdown', txt: 'TXT', csv: 'CSV', xls: '表格', xlsx: '表格', et: '表格', ppt: 'PPT', pptx: 'PPT' };

/** 取小写扩展名（不含点）；无扩展名返回 ''。 */
function extLowerOf(name) {
  const n = String(name == null ? '' : name);
  const i = n.lastIndexOf('.');
  return i >= 0 ? n.slice(i + 1).toLowerCase() : '';
}

/** 单个文件页数是否可信（判据见上）。 */
function isFilePriceReliable(f) {
  const pc = Number(f && f.page_count) || 0;
  if (pc <= 0) return false;
  const needLocal = PAGE_COUNT_LOCAL_EXTS.indexOf(extLowerOf(f.file_name)) !== -1;
  return needLocal ? !!f.page_count_verified : true;
}

/** 目标接管设备在线状态：true=离线 / false=在线 / null=未知（设备列表未加载时不猜）。 */
function targetDeviceOfflineState() {
  const devices = (typeof claimingDevices !== 'undefined' && claimingDevices) ? claimingDevices : [];
  const id = (typeof selectedDeviceId !== 'undefined') ? selectedDeviceId : '';
  if (id) {
    const hit = devices.filter(d => d && d.client_id === id)[0];
    if (hit) return hit.online === false;
  }
  if (devices.length) return !devices.some(d => d && d.online);
  return null;
}

/**
 * 复制价格前的页数校验：返回 {invalid, message}。
 * invalid=true → 至少一个文件页数未计算完成（Word/md 等需本地转换的类型未回报页数，
 * 接管设备离线时永远等不到）→ 价格无效，禁止复制。
 */
function checkPriceFiles(files) {
  const badTypes = [];
  const badNames = [];
  (files || []).forEach(f => {
    if (!f || isFilePriceReliable(f)) return;
    badNames.push(f.file_name || '未知文件');
    const label = PAGE_COUNT_LOCAL_TYPE_LABELS[extLowerOf(f.file_name)];
    if (label && badTypes.indexOf(label) === -1) badTypes.push(label);
  });
  if (!badNames.length) return { invalid: false, message: '' };
  const what = badTypes.length ? ('包含' + badTypes.join('、') + '类型') : ('包含「' + badNames[0] + '」');
  const offline = targetDeviceOfflineState() === true;
  const message = '需打印的文件中' + what + '，且页数未完成计算，价格暂无法确定。'
    + '页数计算完成后价格会自动更新，请稍后在「我」→ 订单详情查看该订单的最终价格。'
    + (offline ? '（接管设备当前离线，页数需等设备上线后计算。）' : '');
  return { invalid: true, message };
}

/** 页数在提交后才返回 → 同步进提交结果快照，使「复制价格」取到真实页数。 */
function applyPageCountToOrder(fileId, pageCount) {
  const d = printState._lastOrderResult;
  if (!d || !d.files || !fileId || !(pageCount > 0)) return;
  d.files.forEach(f => {
    if (f && f.file_id === fileId) {
      f.page_count = pageCount;
      f.page_count_verified = true;
    }
  });
  refreshPriceInvalidHint();
}

/** 刷新成功弹窗内的价格提示（隐藏 = 页数齐全，可正常复制价格）。 */
function refreshPriceInvalidHint() {
  const el = document.getElementById('successPriceHint');
  if (!el) return;
  const d = printState._lastOrderResult;
  const msg = (d && d.files) ? checkPriceFiles(d.files).message : '';
  el.textContent = msg ? ('⚠ ' + msg) : '';
  el.style.display = msg ? '' : 'none';
}

/* 与 Python `round(x, 2)` **同口径**的取整（后端算派送费用的就是它）。

   ⚠ 不要用 `Math.round(x*100)/100` 或 `x.toFixed(2)` 代替：当真值恰好落在 .xx5 边界、
   而 double 的落点偏向另一侧时，它们会与 Python 的 round 差 1 分。
   实测（tests/_pick_js_rounding.py，线上定价下 1020 组可达输入）：
     Math.round(x*100)/100 → 63 组不一致；toFixed(2) → 6 组；本实现 → 0 组。
   原理：按 IEEE754 把 double 拆成 mant×2^exp（BigInt 精确整数），
   精确算出 x 的十进制展开后再做「半偶」进位，复刻 Python round 的语义。 */
function pyRound2(x) {
  if (!isFinite(x) || x === 0) return 0;
  if (typeof BigInt === 'undefined' || typeof DataView === 'undefined') {
    // 极旧内核兜底：精度略差（上述 6/1020 组可能差 1 分），失败也不阻断主流程
    return Number(x.toFixed(2));
  }
  const neg = x < 0;
  const ax = neg ? -x : x;
  const buf = new DataView(new ArrayBuffer(8));
  buf.setFloat64(0, ax);
  const hi = buf.getBigUint64(0);
  const expBits = Number((hi >> 52n) & 0x7ffn);
  let mant = hi & 0xfffffffffffffn;
  let exp;
  if (expBits === 0) { exp = -1074; } else { mant |= 0x10000000000000n; exp = expBits - 1075; }
  let num = mant;
  let den = 1n;
  if (exp >= 0) { num <<= BigInt(exp); } else { den <<= BigInt(-exp); }
  num *= 100n;                       // 目标：精确到「分」
  let q = num / den;
  const rem = num % den;
  const twice = rem * 2n;
  if (twice > den || (twice === den && (q % 2n) === 1n)) q += 1n;   // 半偶进位
  const cents = Number(q);
  return (neg ? -cents : cents) / 100;
}

/* 对齐 Python `int()`：允许前后空白，其余必须是十进制整数；否则返回 null。 */
function _rangeInt(s) {
  const t = String(s).trim();
  if (!/^[+-]?[0-9]+$/.test(t)) return null;
  const v = Number(t);
  return Number.isSafeInteger(v) ? v : null;
}

/* ===== 「封面单独打印」/「排除末尾空白页」计费口径（契约 2026-11-02 第 1、2 节） =====

   三端唯一口径：S = page_range 命中的页集合（空 = 全部页）；X = 解析(simplex_pages) ∩ S。
   S 按"该页是否属于 X"切成连续段：单面段每页 1 张；双面段 floor(len/2) 张双面 +
   len%2 张单面收尾。只镜像这一份算式（后端 app.py::_charge_units、
   本地 local_print_tool/manual_duplex.py::charge_units 逐字同值）。

   解析规则与下面的 countPagesInRange 逐字一致（去空格、`、，；`→`,`、每段 split('-', 1)、
   区间收窄到 [1,total]、a<b 才成区间、a>b 且 a 长度>1 智能拆分、越界忽略）——
   ⚠ 两处必须同步改，否则"提交前显示价"与"提交后实收价"会分叉（tests 有 Python 侧对拍）。 */

/* 解析页码串 → Set（不做"空 = 全部页"兜底）。
   strict=true：任一段非法即整串无效（返回 null）。
   probe=true：不按 total 收窄，而是按 RANGE_SPAN_CAP 收窄，用来探测"请求了超过总页数的页"。
   total <= 0（页数未知）时与 countPagesInRange 同口径一律返回空集，绝不放宽成"全份"。 */
function pageSetFrom(rangeStr, total, strict, probe) {
  const pages = new Set();
  const t = Number(total) || 0;
  const text = String(rangeStr == null ? '' : rangeStr);
  if (!text.trim()) return pages;
  const parts = text.replace(/ /g, '').replace(/[、，；]/g, ',').split(',');
  let bad = false;
  for (const rawPart of parts) {
    const part = (rawPart || '').trim();
    if (!part) continue;
    const dash = part.indexOf('-');
    if (dash >= 0) {
      const a = part.slice(0, dash);
      const b = part.slice(dash + 1);      // 只切一刀，对齐后端 split('-', 1)
      const start = _rangeInt(a);
      const end = _rangeInt(b);
      if (start === null || end === null) { bad = true; continue; }
      if (start < end) {
        const hi = probe ? Math.min(end, start + RANGE_SPAN_CAP - 1) : Math.min(end, t);
        for (let p = Math.max(1, start); p <= hi; p++) pages.add(p);
      } else if (start > end && a.trim().length > 1) {
        // '23-4' → {2,3,4}：'23' 的十位 2 单独成页，个位 3 与 4 连成区间
        const prefix = _rangeInt(a.trim().slice(0, -1));
        const last = _rangeInt(a.trim().slice(-1));
        if (prefix === null || last === null || !(prefix < end)) { bad = true; continue; }
        const hi = probe ? Math.min(end, last + RANGE_SPAN_CAP - 1) : Math.min(end, t);
        for (let p = Math.max(last, 1); p <= hi; p++) pages.add(p);
        if (prefix >= 1 && (probe || prefix <= t)) pages.add(prefix);
      } else {
        bad = true;
      }
    } else {
      const n = _rangeInt(part);
      if (n === null || n < 1 || (!probe && n > t)) { bad = true; continue; }
      pages.add(n);
    }
  }
  if (strict && bad) return null;
  return pages;
}

/* 页码范围 → 页集合 S。空/全非法 → 全部页（与 后端 _selected_page_list 一致）；
   页数未知（total <= 0）→ 空集（此时任何"全份"推算都是猜的）。 */
function pageRangeSet(rangeStr, total) {
  const t = Number(total) || 0;
  if (t <= 0) return new Set();
  const pages = pageSetFrom(rangeStr, t, false, false);
  if (pages && pages.size) return pages;
  const all = new Set();
  for (let p = 1; p <= t; p++) all.add(p);
  return all;
}

/* 计费单元 → { dupSheets, singleSheets, sheets }
   纯函数：只吃两个 Set，不读 printState。X 自动与 S 求交（契约 §1 的 X ⊆ S）。 */
function chargeUnits(pageSet, simplexSet) {
  const all = (pageSet instanceof Set ? [...pageSet] : [...(pageSet || [])])
    .filter(p => Number.isFinite(p)).sort((a, b) => a - b);
  const sxRaw = (simplexSet instanceof Set) ? simplexSet : new Set(simplexSet || []);
  const sx = new Set(all.filter(p => sxRaw.has(p)));   // X ⊆ S
  let dupSheets = 0;
  let singleSheets = 0;
  let i = 0;
  while (i < all.length) {
    const isSx = sx.has(all[i]);
    let j = i + 1;
    // 段边界只认"是否属于 X"（与 manual_duplex.split_simplex_runs 一致），不看页号是否连号
    while (j < all.length && sx.has(all[j]) === isSx) j++;
    const len = j - i;
    if (isSx) singleSheets += len;                                  // 单面页：每页 1 张
    else { dupSheets += Math.floor(len / 2); singleSheets += len % 2; }
    i = j;
  }
  return { dupSheets, singleSheets, sheets: dupSheets + singleSheets };
}

/* 页集合 → 升序、连续段合并的显示串："1,2,16-23"（空集 → ''）。 */
function rangePages(pages) {
  const list = (pages instanceof Set ? [...pages] : [...(pages || [])])
    .filter(p => Number.isFinite(p)).sort((a, b) => a - b);
  if (!list.length) return '';
  const out = [];
  let start = list[0];
  let prev = list[0];
  for (let i = 1; i < list.length; i++) {
    const p = list[i];
    if (p === prev + 1) { prev = p; continue; }
    out.push(start === prev ? String(start) : start + '-' + prev);
    start = prev = p;
  }
  out.push(start === prev ? String(start) : start + '-' + prev);
  return out.join(',');
}

/* 有效打印页数：页码范围（如 '1-3,5'）过滤后的页数；空范围返回总页数。

   ⚠ 必须与后端 `_count_pages_in_range` / 本地 `_parse_range_parts` **严格同口径**，
   否则「提交前显示价」与「提交后实收价」会对不上。旧实现有三处偏差：
     1. 把空白替换成逗号（后端是**删除**）→ "1 - 3" 前端只认到第 1、3 两页，
        后端按 1-3 三页计费（实测 3 页双面 1 份：前端显示 ¥0.40 vs 后端实收 ¥0.70）；
     2. 用 parseInt 解析（后端 int() 严格）→ "3a" 前端认成第 3 页，
        后端判非法 → 整段无效 → 退回**全份**计费；
     3. 段内 '-' 用 split('-') 全切（后端 split('-', 1) 只切一刀）→ "1-2-3" 前端认成 1-2。
   非空但全部无效 → 返回 total（后端同样退回全打印），保证与实收一致。 */
function countPagesInRange(pageRange, total) {
  if (!pageRange || !String(pageRange).trim()) return total;
  const pages = new Set();
  String(pageRange).replace(/ /g, '').replace(/[、，；]/g, ',').split(',').forEach(rawPart => {
    const part = (rawPart || '').trim();
    if (!part) return;
    const dash = part.indexOf('-');
    if (dash >= 0) {
      const a = part.slice(0, dash);
      const b = part.slice(dash + 1);     // 只切一刀，对齐后端 split('-', 1)
      const start = _rangeInt(a);
      const end = _rangeInt(b);
      if (start === null || end === null) return;
      if (start < end) {
        // 收窄迭代区间：结果与「全区间遍历 + 逐个过滤」完全一致，但防超长范围（如 1-999999999）卡死
        for (let p = Math.max(1, start); p <= Math.min(end, total); p++) pages.add(p);
      } else if (start > end && a.trim().length > 1) {
        const prefix = _rangeInt(a.trim().slice(0, -1));
        const last = _rangeInt(a.trim().slice(-1));
        if (prefix !== null && last !== null && prefix < end) {
          for (let p = Math.max(last, 1); p <= Math.min(end, total); p++) pages.add(p);
          if (prefix >= 1 && prefix <= total) pages.add(prefix);
        }
      }
    } else {
      const n = _rangeInt(part);
      if (n !== null && n >= 1 && n <= total) pages.add(n);
    }
  });
  return pages.size || total;
}

function calcCost(pageCount, copies, duplex, pageRange, simplexPages, colorMode, pagesPerSheet) {
  const isColor = normalizeColorMode(colorMode) === 'color';
  const simplex = isColor
    ? (printState.colorSimplexPrice || FALLBACK_COLOR_SIMPLEX_PRICE)
    : (printState.simplexPrice || FALLBACK_SIMPLEX_PRICE);
  const duplexP = isColor
    ? (printState.colorDuplexPrice || FALLBACK_COLOR_DUPLEX_PRICE)
    : (printState.duplexPrice || FALLBACK_DUPLEX_PRICE);
  if (!pageCount || pageCount <= 0) return { cost: 0, formula: '?', known: false };
  const rawEff = countPagesInRange(pageRange, pageCount);
  const nup = normalizePagesPerSheet(pagesPerSheet);
  const colorPrefix = isColor ? '[彩]' : '';
  const nupSuffix = nup > 1 ? ('[' + nup + '合1]') : '';
  if (nup > 1) {
    const phys = nupPageCount(rawEff, nup);
    let cost, innerFormula;
    if (duplex === 'on' && phys > 1) {
      const pairs = Math.floor(phys / 2);
      const remainder = phys % 2;
      if (remainder === 0) { cost = pairs * duplexP; innerFormula = pairs + '张×' + duplexP.toFixed(2); }
      else { cost = pairs * duplexP + remainder * simplex; innerFormula = pairs + '张×' + duplexP.toFixed(2) + '+' + remainder + '张×' + simplex.toFixed(2); }
    } else {
      cost = phys * simplex;
      innerFormula = phys + '张×' + simplex.toFixed(2);
    }
    const baseFormula = copies > 1 ? '(' + innerFormula + ')×' + copies + '份' : innerFormula;
    return { cost: Math.round(cost * copies * 100) / 100, formula: colorPrefix + baseFormula + nupSuffix, known: true };
  }
  const effective = rawEff;
  if (duplex === 'on') {
    const pageSet = pageRangeSet(pageRange, pageCount);
    const simplexSet = simplexPages ? pageSetFrom(simplexPages, pageCount, false, false) : new Set();
    const units = chargeUnits(pageSet, simplexSet);
    const pairs = units.dupSheets;
    const remainder = units.singleSheets;
    let cost, innerFormula;
    if (remainder === 0) { cost = pairs * duplexP; innerFormula = pairs + '张×' + duplexP.toFixed(2); }
    else if (pairs === 0) { cost = remainder * simplex; innerFormula = remainder + '张×' + simplex.toFixed(2); }
    else { cost = pairs * duplexP + remainder * simplex; innerFormula = pairs + '张×' + duplexP.toFixed(2) + '+' + remainder + '张×' + simplex.toFixed(2); }
    const formula = colorPrefix + (copies > 1 ? '(' + innerFormula + ')×' + copies + '份' : innerFormula);
    return { cost: Math.round(cost * copies * 100) / 100, formula, known: true };
  }
  const innerFormula = effective + '张×' + simplex.toFixed(2);
  const formula = colorPrefix + (copies > 1 ? '(' + innerFormula + ')×' + copies + '份' : innerFormula);
  return { cost: Math.round(effective * simplex * copies * 100) / 100, formula, known: true };
}

function orderEchoParams() {
  const d = printState._lastOrderResult;
  const echo = (d && d.data) || {};
  return {
    deliveryEnabled: echo.delivery_enabled != null ? !!Number(echo.delivery_enabled) : printState.deliveryEnabled,
    deliveryLocation: echo.delivery_location != null ? echo.delivery_location : printState.deliveryLocation,
    // 金额一律取云端定价配置（loadPricing 同步自 /api/pricing），不采用提交回显
    deliveryPercent: (echo.delivery_location != null && printState.deliveryPercentages[echo.delivery_location] != null)
      ? printState.deliveryPercentages[echo.delivery_location]
      : printState.deliveryPercent,
    urgency: echo.urgency != null ? echo.urgency : printState.urgency,
    urgencyPrice: (echo.urgency != null && printState.urgencyPrices[echo.urgency] != null)
      ? printState.urgencyPrices[echo.urgency]
      : printState.urgencyPrice,
    coverPage: echo.cover_page != null ? !!Number(echo.cover_page) : printState.coverPage,
    coverPagePrice: printState.coverPagePrice,
    remark: printState.remark || '',
  };
}

/* 复制价格 / 复制详细价格的提示文案（🔴-C3）：未与云端同步过定价时如实告知 ——
   金额用的是内置兜底单价，可能与实收价不同。 */
function priceCopyToast(base) {
  return printState.pricingLoaded ? base : base + '（未同步云端定价，按内置兜底单价计算）';
}

// 分隔线：与本地打印工具一样是 14 个 ASCII 短横线（不是 U+2500 制表线）
const PRICE_DASH_LINE = '-'.repeat(14);

function onCopyPrice() {
  const d = printState._lastOrderResult;
  if (!d || !d.files) return;
  // 页数未完成计算（Word/md 等）→ 价格无效：不复制、只提示
  const guard = checkPriceFiles(d.files);
  if (guard.invalid) { showAlert('价格暂不可复制', guard.message, '知道了'); return; }
  const p = orderEchoParams();
  let baseTotal = 0;
  let allKnown = true;
  d.files.forEach(f => {
    const r = calcCost(f.page_count || 0, f.copies || 1, f.duplex || 'on', f.page_range, f.simplex_pages, f.color_mode, f.pages_per_sheet);
    baseTotal += r.cost;
    if (!r.known) allKnown = false;
  });
  let total = baseTotal;
  // 派送费与后端同口径：先按 Python round 取整到分再相加
  // （后端 app.py submit_order 里就是 round(base * pct / 100, 2)），
  // 否则「提交前显示价」会比实收价高/低 1 分。
  if (p.deliveryEnabled) total += pyRound2(baseTotal * p.deliveryPercent / 100);
  total += p.urgencyPrice;
  if (p.coverPage) total += p.coverPagePrice;
  // 与本地打印工具 _on_copy_total 一致：`{订单号} — ¥{金额}`（无订单号只写金额）
  const prefix = allKnown ? '' : '≈ ';
  const money = prefix + '¥' + total.toFixed(2);
  const amount = d.order_number ? (d.order_number + ' — ' + money) : money;
  copyText(amount, priceCopyToast('已复制价格'));
}

function onCopyDetailPrice() {
  const d = printState._lastOrderResult;
  if (!d || !d.files) return;
  // 与「复制价格」同口径：页数未完成计算 → 明细里的金额同样是错的，不复制、只提示
  const guard = checkPriceFiles(d.files);
  if (guard.invalid) { showAlert('价格暂不可复制', guard.message, '知道了'); return; }
  const p = orderEchoParams();
  const lines = [];
  // 与本地打印工具 _on_copy_detail 同格式（分隔线用 ASCII 短横线，14 个）
  if (d.order_number) { lines.push('订单号: ' + d.order_number); lines.push(PRICE_DASH_LINE); }
  lines.push('计费明细');
  lines.push(PRICE_DASH_LINE);
  let baseTotal = 0;
  let itemNum = 0;
  let allKnown = true;
  d.files.forEach(f => {
    itemNum++;
    const r = calcCost(f.page_count || 0, f.copies || 1, f.duplex || 'on', f.page_range, f.simplex_pages, f.color_mode, f.pages_per_sheet);
    if (!r.known) allKnown = false;
    const name = f.file_name || '未知文件';
    const duplexLabel = f.duplex === 'on' ? '双面' : '单面';
    const cmLabel = normalizeColorMode(f.color_mode) === 'color' ? ' 彩色' : '';
    const nupV = normalizePagesPerSheet(f.pages_per_sheet);
    const nupLabel = nupV > 1 ? (' 每版' + nupV + '页') : '';
    const rangeLabel = String(f.page_range || '').trim() || '全部';
    lines.push(itemNum + '. ' + name);
    lines.push('   ' + (f.copies || 1) + 'x ' + duplexLabel + cmLabel + nupLabel + ' 范围:' + rangeLabel);
    if (r.cost > 0) { lines.push('   ' + r.formula + ' = ¥' + r.cost.toFixed(2)); baseTotal += r.cost; }
    else if (!r.known) lines.push('   (页数待确定)');
  });
  // 附加服务费 = 派送（与后端同口径取整到分）+ 加急 + 首页，合并成一行（与本地工具一致）
  let extra = 0;
  if (p.deliveryEnabled) extra += pyRound2(baseTotal * p.deliveryPercent / 100);
  extra += p.urgencyPrice || 0;
  if (p.coverPage) extra += p.coverPagePrice || 0;
  if (extra > 0) lines.push('附加服务费: ¥' + extra.toFixed(2));
  lines.push(PRICE_DASH_LINE);
  lines.push('💰合计: ' + (allKnown ? '' : '≈ ') + '¥' + (baseTotal + extra).toFixed(2));
  copyText(lines.join('\n'), priceCopyToast('已复制详细价格'));
}

/* ================= 文件预览（与小程序同口径，零后端依赖）=================
   一律用内存里的 File 对象（f.file，选择文件时保留），不向服务器取：
     · 图片            → 遮罩层内 <img>（objectURL，关闭时 revoke）
     · txt / csv       → FileReader / File.text() 读文本 → 遮罩层内等宽 <pre>
     · md（2026-12）   → 「排版效果 / 源码」两态：排版效果走 /api/file_preview 多页渲染图
                         （设备在线且已上传即可用，不需要本机 File 副本）；源码走本地读文本；
                         设备离线/未上传自动提示并展示源码
     · PDF / Word/Excel→ WebView 无原生渲染能力（需原生桥或打包 pdf.js），提示改用系统应用打开
   大文件保护与小程序一致：文本类超过 PREVIEW_MAX_BYTES 不读；预览最多 PREVIEW_MAX_CHARS 字符。 */
const PREVIEW_TEXT_EXTS = ['txt', 'csv', 'md'];
const PREVIEW_IMAGE_EXTS = ['jpg', 'jpeg', 'png', 'bmp', 'gif', 'webp', 'tiff', 'tif'];
const PREVIEW_MAX_BYTES = 2 * 1024 * 1024;
const PREVIEW_MAX_CHARS = 20000;

let _previewObjectUrl = '';
// Markdown 预览弹层状态（2026-12）
let _previewFileRef = null;     // 当前预览的文件对象（printState.selectedFiles 里的那一份）
let _previewMdMode = '';        // 'render' | 'source'（仅 md）
let _previewMdReadSeq = 0;      // 源码异步读取序号：切 tab/关弹层后丢弃迟到的回调

function readFileText(file, onDone, onFail) {
  if (typeof file.text === 'function') {
    file.text().then(onDone).catch(onFail);
    return;
  }
  const reader = new FileReader();
  reader.onload = () => onDone(String(reader.result == null ? '' : reader.result));
  reader.onerror = onFail;
  reader.readAsText(file);
}

/** 当前 md 文件的预览图 URL（engine 只在 wkhtmltopdf/browser/pandoc 时加；auto/空不加）。 */
function mdPreviewEngineParam(f) {
  const e = mdEngineOf(f);
  return MD_PREVIEW_ENGINES.indexOf(e) >= 0 ? e : '';
}

function mdPreviewPageUrl(f, page, size) {
  const fid = encodeURIComponent(String((f && f.fileId) || ''));
  let url = BASE_URL + '/api/file_preview/' + fid +
    '?token=' + encodeURIComponent(String((typeof state !== 'undefined' && state.token) || '')) +
    '&page=' + (Number(page) > 0 ? Math.floor(Number(page)) : 1) +
    '&size=' + (size || 'p') +
    '&fmt=' + ((typeof previewFmt === 'string' && previewFmt) ? previewFmt : 'webp');
  const eng = mdPreviewEngineParam(f);
  if (eng) url += '&engine=' + encodeURIComponent(eng);
  return url;
}

/** md 排版效果可预览的页数（上限 MD_PREVIEW_RENDER_CAP：本地工具只回传前 12 页缩略图）。 */
function mdPreviewTotalPages(f) {
  let n = Number(f && f.previewPages) || 0;
  if (!(n > 0)) n = Number(f && f.pageCount) || 0;
  if (!(n > 0)) n = 1;
  return Math.min(n, MD_PREVIEW_RENDER_CAP);
}

function hidePreviewMdBar() {
  const bar = document.getElementById('previewMdBar');
  if (bar) bar.style.display = 'none';
}

function renderPreviewMdBar(f, canRender, mode) {
  const bar = document.getElementById('previewMdBar');
  if (bar) bar.style.display = '';
  const tabR = document.getElementById('previewMdTabRender');
  const tabS = document.getElementById('previewMdTabSource');
  if (tabR) {
    tabR.classList.toggle('is-active', mode === 'render');
    tabR.classList.toggle('is-disabled', !canRender);
  }
  if (tabS) tabS.classList.toggle('is-active', mode === 'source');
  const tip = document.getElementById('previewMdOfflineTip');
  if (tip) {
    tip.textContent = '本地打印工具离线，暂以源码预览';
    tip.style.display = canRender ? 'none' : '';
  }
}

/** 本地读取源码（保留 2MB 上限 / 20000 字符截断保护）。 */
function loadMdSourcePreview(f, seq) {
  const body = document.getElementById('previewBody');
  const tip = document.getElementById('previewTruncated');
  if (!f || !f.file) {
    if (body) body.innerHTML = '<pre class="preview-text">（本机没有该文件副本，无法查看源码）</pre>';
    if (tip) tip.style.display = 'none';
    return;
  }
  if ((Number(f.size) || 0) > PREVIEW_MAX_BYTES) {
    if (body) body.innerHTML = '<pre class="preview-text">（文件较大，暂不支持预览）</pre>';
    if (tip) tip.style.display = 'none';
    showToast('文件较大，暂不支持预览', 2500);
    return;
  }
  readFileText(f.file, (text) => {
    if (seq !== _previewMdReadSeq) return;
    let truncated = false;
    let bodyText = String(text || '');
    if (bodyText.length > PREVIEW_MAX_CHARS) { bodyText = bodyText.slice(0, PREVIEW_MAX_CHARS); truncated = true; }
    if (body) body.innerHTML = `<pre class="preview-text">${escHtml(bodyText || '（空文件）')}</pre>`;
    if (tip) tip.style.display = truncated ? '' : 'none';
  }, () => {
    if (seq === _previewMdReadSeq) showToast('读取失败，无法预览');
  });
}

/** 排版效果：previewReady 时渲染多页图（p 档）；未就绪显示 shimmer 骨架 + 文案。 */
function renderMdPreviewBody(f) {
  const body = document.getElementById('previewBody');
  if (!body) return;
  const tip = document.getElementById('previewTruncated');
  if (tip) tip.style.display = 'none';
  if (!f || f.previewReady !== true) {
    body.innerHTML = `<view class="md-preview-pending">
        <view class="md-preview-skeleton"><view class="myfile-preview-shimmer"></view></view>
        <view class="md-preview-skeleton md-preview-skeleton-short"><view class="myfile-preview-shimmer"></view></view>
        <text class="md-preview-pending-text">正在生成排版预览…</text>
      </view>`;
    return;
  }
  const total = mdPreviewTotalPages(f);
  const pagesHtml = [];
  for (let p = 1; p <= total; p += 1) {
    pagesHtml.push(`<view class="md-preview-page" data-md-page="${p}" onclick="mdPreviewOpenFullscreen(${p})">
        <view class="md-preview-skeleton"><view class="myfile-preview-shimmer"></view><text class="md-preview-skeleton-text">正在生成预览图…</text></view>
        <img class="md-preview-img" src="${escHtml(mdPreviewPageUrl(f, p, 'p'))}" alt="第 ${p} 页" data-md-page="${p}"
          onload="mdPreviewImgLoaded(this)" onerror="mdPreviewImgError(this)">
      </view>`);
  }
  let html = '<view class="md-preview-list">' + pagesHtml.join('') + '</view>';
  if ((Number(f.previewPages) || 0) > MD_PREVIEW_RENDER_CAP) {
    html += `<text class="md-preview-more-tip">仅展示前 ${MD_PREVIEW_RENDER_CAP} 页，其余页数按总页数计费</text>`;
  }
  body.innerHTML = html;
}

function mdPreviewImgLoaded(img) {
  const page = img && img.closest ? img.closest('.md-preview-page') : null;
  if (page) page.classList.add('is-loaded');
}

function mdPreviewImgError(img) {
  const page = img && img.closest ? img.closest('.md-preview-page') : null;
  if (page) { page.classList.add('is-error'); page.classList.remove('is-loaded'); }
}

/** 点排版效果某页 → 复用全屏预览查看器（#pfvMask，z 档 1024px，多页可滑可缩放）。 */
function mdPreviewOpenFullscreen(page) {
  const f = _previewFileRef;
  if (!f || !f.fileId) return;
  const total = mdPreviewTotalPages(f);
  const urls = [];
  for (let p = 1; p <= total; p += 1) urls.push(mdPreviewPageUrl(f, p, 'z'));
  const idx = Math.max(0, Math.min(total - 1, (Number(page) || 1) - 1));
  if (typeof openLocalPreviewViewer === 'function') {
    openLocalPreviewViewer(urls, idx, f.name || '排版效果');
  }
}

/** 源文件读取后/切 tab：md 预览层与源码层切换。 */
function setMdPreviewTab(mode) {
  const f = _previewFileRef;
  if (!f) return;
  const canRender = !!(f.fileId && selectedDeviceOnline());
  if (mode === 'render') {
    if (!canRender) { showToast('本地打印工具离线，暂以源码预览', 2500); return; }
    _previewMdMode = 'render';
    _previewMdReadSeq += 1;
    renderPreviewMdBar(f, canRender, 'render');
    renderMdPreviewBody(f);
    if (!f.previewReady && f.fileId && !f._poll) startPageCountPoll(f, f.fileId);
    return;
  }
  _previewMdMode = 'source';
  _previewMdReadSeq += 1;
  renderPreviewMdBar(f, canRender, 'source');
  loadMdSourcePreview(f, _previewMdReadSeq);
}

/** 轮询拿到新的 preview_ready/preview_pages、或设备离线时，刷新已打开的 md 预览层。 */
function refreshMdPreviewIfOpen(f) {
  if (!f || _previewFileRef !== f) return;
  const mask = document.getElementById('previewMask');
  if (!mask || mask.style.display === 'none') return;
  const canRender = !!(f.fileId && selectedDeviceOnline());
  if (_previewMdMode === 'render') {
    if (!canRender) {
      _previewMdMode = 'source';
      _previewMdReadSeq += 1;
      renderPreviewMdBar(f, false, 'source');
      loadMdSourcePreview(f, _previewMdReadSeq);
      return;
    }
    renderMdPreviewBody(f);
  } else if (_previewMdMode === 'source') {
    renderPreviewMdBar(f, canRender, 'source');
  }
}

/** 打开 md 预览弹层：设备在线且已上传 → 默认「排版效果」；否则提示离线并自动展示「源码」。 */
function openMdPreview(f) {
  const canRender = !!(f.fileId && selectedDeviceOnline());
  if (!canRender && !f.file) {
    // 云端订单文件只有 fileId、本机无副本，且排版预览不可用
    showToast(f.fileId ? '该文件来自云端订单，暂不支持预览' : '文件已失效，请重新选择', 2500);
    return;
  }
  closePreviewBody();
  _previewFileRef = f;
  _previewMdMode = canRender ? 'render' : 'source';
  _previewMdReadSeq += 1;
  const title = document.getElementById('previewTitle');
  if (title) title.textContent = f.name || '文件预览';
  renderPreviewMdBar(f, canRender, _previewMdMode);
  openModal('previewMask');
  if (_previewMdMode === 'render') {
    renderMdPreviewBody(f);
    if (!f.previewReady && f.fileId && !f._poll) startPageCountPoll(f, f.fileId);
  } else {
    loadMdSourcePreview(f, _previewMdReadSeq);
  }
}

function previewFile(idx) {
  const f = printState.selectedFiles[idx];
  if (!f) return;
  // 2026-12：.md 走两态预览（排版效果需要 fileId；源码仍读本机 File；不要求非 md 的 file 前置）
  if (isMdFileName(f.name)) {
    openMdPreview(f);
    return;
  }
  if (!f.file) {
    // 重印恢复的云端订单文件只有 fileId、本机无副本（零后端依赖方案不取远程文件）
    showToast(f.fileId ? '该文件来自云端订单，暂不支持预览' : '文件已失效，请重新选择', 2500);
    return;
  }
  const ext = extLowerOf(f.name);
  if (f.isImage || PREVIEW_IMAGE_EXTS.indexOf(ext) !== -1) {
    closePreviewBody();
    const url = URL.createObjectURL(f.file);
    _previewObjectUrl = url;
    openPreview(f.name, `<img class="preview-image" src="${url}" alt="">`);
    return;
  }
  if (PREVIEW_TEXT_EXTS.indexOf(ext) !== -1) {
    if ((Number(f.size) || 0) > PREVIEW_MAX_BYTES) { showToast('文件较大，暂不支持预览', 2500); return; }
    readFileText(f.file, (text) => {
      let truncated = false;
      let body = String(text || '');
      if (body.length > PREVIEW_MAX_CHARS) { body = body.slice(0, PREVIEW_MAX_CHARS); truncated = true; }
      openPreview(f.name, `<pre class="preview-text">${escHtml(body || '（空文件）')}</pre>`);
      const tip = document.getElementById('previewTruncated');
      if (tip) tip.style.display = truncated ? '' : 'none';
    }, () => showToast('读取失败，无法预览'));
    return;
  }
  showToast('APP 内暂不支持预览该格式（PDF/Word 请用系统应用打开）', 3000);
}

function openPreview(name, bodyHtml) {
  hidePreviewMdBar();
  const title = document.getElementById('previewTitle');
  const body = document.getElementById('previewBody');
  const tip = document.getElementById('previewTruncated');
  if (title) title.textContent = name || '文件预览';
  if (body) body.innerHTML = bodyHtml || '';
  if (tip) tip.style.display = 'none';
  openModal('previewMask');
}

function closePreviewBody() {
  _previewFileRef = null;
  _previewMdMode = '';
  _previewMdReadSeq += 1;
  hidePreviewMdBar();
  if (_previewObjectUrl) {
    try { URL.revokeObjectURL(_previewObjectUrl); } catch (e) { /* 忽略 */ }
    _previewObjectUrl = '';
  }
  const body = document.getElementById('previewBody');
  if (body) body.innerHTML = '';
}

/* 关闭预览（点 ✕）：清理由 closeModal('previewMask') 统一处理（见 app.js），
   这样点遮罩关闭（.modal-mask 统一处理器）与点 ✕ 关闭是同一条路径 */
function closePreview() {
  closeModal('previewMask');
}

/* ================= 事件绑定 ================= */

function setupPrintButtons() {
  const list = document.getElementById('fileList');
  // 捆绑集合入口 / 多选底栏都在 #fileList 之外（不进卡片下标体系），各自单独委托
  ensureFileToolbar();
  const fileToolbar = document.getElementById('fileToolbar');
  if (fileToolbar) {
    fileToolbar.addEventListener('click', (e) => {
      if (e.target.closest('[data-action="bundle-entry"]')) enterBundleSelectMode();
    });
  }
  const selBar = document.getElementById('bundleSelectBar');
  if (selBar) {
    selBar.addEventListener('click', (e) => {
      const el = e.target.closest('[data-action]');
      if (!el) return;
      if (el.dataset.action === 'bundle-cancel') exitBundleSelectMode();
      else if (el.dataset.action === 'bundle-make') bundleSelectedFiles();
    });
  }
  list.addEventListener('click', (e) => {
    // 拖动结束后的 click 忽略（_dragHandled 由滑块拖动设置）
    const tg = e.target.closest('.duplex-toggle, .img-ori-toggle');
    if (tg && tg._dragHandled && Date.now() - tg._dragHandled < 500) { tg._dragHandled = 0; return; }
    // 每文件的「排除末尾空白页 / 封面单独打印」开关：独立绑定，直接切布尔。
    // 刻意**不接入**订单级 data-sw / bindSwitchDrags 的滑动派发链（那套按 id 白名单派发，
    // 接进来会连带改动订单级开关的行为）。
    const sw = e.target.closest('[data-file-sw]');
    if (sw) {
      const swCard = sw.closest('.file-card');
      const swIdx = swCard ? Array.prototype.indexOf.call(swCard.parentNode.children, swCard) : -1;
      const sf = printState.selectedFiles[swIdx];
      if (!sf) return;
      if (sw.dataset.fileSw === 'blank-tail') {
        sf.excludeBlankTail = !sf.excludeBlankTail;          // → 提交体 blank_tail_exclude(0/1)
      } else if (sw.dataset.fileSw === 'simplex') {
        if (simplexDisabledFor(sf)) { showToast('单面打印时「封面单独打印」不生效'); return; }
        sf.simplexEnabled = !sf.simplexEnabled;
        if (sf.simplexEnabled) {
          if (!sf.simplexLines || !sf.simplexLines.length) sf.simplexLines = [{ value: '', error: '' }];
          // 打开时必须是「有页」的状态：空行等于没开（提交体空串 = 关闭，见 SIMPLEX_DEFAULT_PAGES）。
          if (!(sf.simplexLines || []).some(l => (l.value || '').trim())) {
            sf.simplexLines = [{ value: SIMPLEX_DEFAULT_PAGES, error: '' }];
            _normalizeAndValidateSimplexLines(sf, false);
          }
          // 已有合法值 → 先收成摘要行（点摘要再编辑）；否则直接展开空行并聚焦
          sf.simplexEditing = !sf.simplexPages;
          sf.simplexFocusLine = sf.simplexEditing ? 0 : -1;
        } else {
          sf.simplexEditing = false;
          sf.simplexFocusLine = -1;
        }
      }
      renderFileList();
      return;
    }
    const el = e.target.closest('[data-action]');
    if (!el) return;
    const card = el.closest('.file-card');
    const idx = card ? Array.prototype.indexOf.call(card.parentNode.children, card) : -1;
    if (idx < 0) return;
    const action = el.dataset.action;
    const f = printState.selectedFiles[idx];
    if (action === 'remove') removeFile(idx);
    else if (action === 'preview') previewFile(idx);
    else if (action === 'retry') retryUpload(idx);
    else if (action === 'copies-minus') setCopies(idx, f.copies - 1);
    else if (action === 'copies-plus') setCopies(idx, f.copies + 1);
    else if (action === 'duplex') setDuplex(idx, el.dataset.value);
    else if (action === 'color-mode') setColorMode(idx, el.dataset.value);
    else if (action === 'collate') setCollate(idx, el.dataset.value);
    else if (action === 'nup') setPagesPerSheet(idx, el.dataset.value);
    else if (action === 'ori') setOrientation(idx, el.dataset.value);
    else if (action === 'md-engine') setMdEngine(idx, el.dataset.value);
    else if (action === 'open-range') openRangePicker(idx);
    else if (action === 'move-up') moveFileBlock(idx, 'up');
    else if (action === 'move-down') moveFileBlock(idx, 'down');
    else if (action === 'move-top') moveFileBlock(idx, 'top');
    else if (action === 'bundle-pick') toggleBundlePick(idx);
    else if (action === 'bundle-fold') { if (f && f.bundleId) toggleBundleCollapse(f.bundleId); }
    else if (action === 'bundle-unbind') { if (f && f.bundleId) unbindBundle(f.bundleId); }
    else if (action === 'edit-simplex') {
      // 摘要行 → 展开多行输入（与「页码范围」的 open-range 同构，但没有网格选择器）
      if (!f || simplexDisabledFor(f)) return;
      f.simplexEditing = true;
      f.simplexFocusLine = 0;
      renderFileList();
    }
  });
  list.addEventListener('input', (e) => {
    const t = e.target;
    if (t.dataset.action === 'simplex-line') {
      const sCard = t.closest('.file-card');
      const sIdx = sCard ? Array.prototype.indexOf.call(sCard.parentNode.children, sCard) : -1;
      const sLine = parseInt(t.dataset.line, 10);
      const sf = printState.selectedFiles[sIdx];
      if (!sf || !sf.simplexLines || !sf.simplexLines[sLine]) return;
      sf.simplexLines[sLine].value = t.value;
      sf.simplexLines[sLine].error = '';
      // 填完自动多一行（与「页码范围」同一交互）
      if (sLine === sf.simplexLines.length - 1 && t.value.trim()) {
        sf.simplexLines.push({ value: '', error: '' });
      }
      sf.simplexEditing = true;
      sf.simplexFocusLine = sLine;
      renderFileList();
      return;
    }
    if (t.dataset.action !== 'range-line') return;
    const card = t.closest('.file-card');
    const idx = card ? Array.prototype.indexOf.call(card.parentNode.children, card) : -1;
    const li = parseInt(t.dataset.line, 10);
    const f = printState.selectedFiles[idx];
    if (!f || f.isImage || f.excelWarning || f.unsupportedFormat) return;
    f.rangeLines[li].value = t.value;
    f.rangeLines[li].error = '';
    if (li === f.rangeLines.length - 1 && t.value.trim()) f.rangeLines.push({ value: '', error: '' });
    renderFileList();
    const inputs = document.querySelectorAll('[data-action="range-line"]');
    const target = inputs[Math.min(li, inputs.length - 1)];
    if (target) { target.focus(); target.setSelectionRange(target.value.length, target.value.length); }
  });
  list.addEventListener('blur', (e) => {
    const t = e.target;
    if (t.dataset.action === 'range-line') {
      const card = t.closest('.file-card');
      const idx = card ? Array.prototype.indexOf.call(card.parentNode.children, card) : -1;
      setTimeout(() => normalizeAndValidateRangeLines(idx, true), 0);
    } else if (t.dataset.action === 'simplex-line') {
      const sCard = t.closest('.file-card');
      const sIdx = sCard ? Array.prototype.indexOf.call(sCard.parentNode.children, sCard) : -1;
      setTimeout(() => {
        const sf = printState.selectedFiles[sIdx];
        if (!sf || !sf.simplexEnabled) return;
        _normalizeAndValidateSimplexLines(sf, true);   // collapse=true：合法则收起成摘要行
        renderFileList();
      }, 0);
    }
  }, true);

  const switchClick = (el, fn) => {
    el.addEventListener('click', () => {
      // 拖动结束后的 click 忽略（bindSwitchDrags 设置 _dragHandled）
      if (el._dragHandled && Date.now() - el._dragHandled < 500) { el._dragHandled = 0; return; }
      fn();
    });
  };
  switchClick(document.getElementById('coverSwitch'), toggleCoverPage);
  document.getElementById('urgencyTrigger').addEventListener('click', toggleUrgencyPicker);
  switchClick(document.getElementById('deliverySwitch'), toggleDelivery);
  document.getElementById('deliveryTrigger').addEventListener('click', toggleDeliveryPicker);
  // 备注输入（≤100 字 + 计数 + 高度随行数平滑变化）
  const remarkInput = document.getElementById('remarkInput');
  const remarkCount = document.getElementById('remarkCount');
  if (remarkInput) {
    const resizeRemark = () => {
      // 用 scrollHeight 精确取内容高度（56~180px 封顶），CSS transition 平滑过渡
      remarkInput.style.height = 'auto';
      remarkInput.style.height = Math.min(180, Math.max(56, remarkInput.scrollHeight)) + 'px';
    };
    remarkInput.addEventListener('input', () => {
      printState.remark = (remarkInput.value || '').slice(0, 100);
      remarkInput.value = printState.remark;
      if (remarkCount) remarkCount.textContent = printState.remark.length + '/100';
      resizeRemark();
    });
    // 初始高度（有回显备注时）
    resizeRemark();
  }
  switchClick(document.getElementById('autoPrintSwitch'), toggleAutoPrint);
  switchClick(document.getElementById('adminPrintSwitch'), toggleAdminPrint);
  bindSwitchDrags();
  document.querySelectorAll('[data-schedule-mode]').forEach(el => {
    el.addEventListener('click', () => setScheduleMode(el.dataset.scheduleMode));
  });
  document.getElementById('scheduleDayTrigger').addEventListener('click', openScheduleDayPicker);
  document.getElementById('scheduleTimeTrigger').addEventListener('click', openScheduleTimePicker);
  document.getElementById('scheduleCountdownMinTrigger').addEventListener('click', openScheduleCountdownPicker);
  document.getElementById('scheduleCountdownSecTrigger').addEventListener('click', openScheduleCountdownPicker);
  document.getElementById('dayPickerOptions').addEventListener('click', (e) => {
    const opt = e.target.closest('[data-day]');
    if (opt) {
      printState.scheduleDayIndex = parseInt(opt.dataset.day, 10);
      closeModal('scheduleDayModal');
      updateScheduleUI();
    }
  });
  document.getElementById('scheduleTimeOk').addEventListener('click', confirmScheduleTime);
  document.getElementById('scheduleCountdownOk').addEventListener('click', confirmScheduleCountdown);
  document.getElementById('scheduleTimeCancel').addEventListener('click', () => closeModal('scheduleTimeModal'));
  document.getElementById('scheduleCountdownCancel').addEventListener('click', () => closeModal('scheduleCountdownModal'));

  document.getElementById('rangePickerGrid').addEventListener('click', (e) => {
    const cell = e.target.closest('[data-page]');
    if (cell) toggleRangeCell(parseInt(cell.dataset.page, 10));
  });
  document.getElementById('rangePickerAll').addEventListener('click', () => rangePickerSelectBy(() => true));
  document.getElementById('rangePickerOdd').addEventListener('click', () => rangePickerSelectBy(n => n % 2 === 1));
  document.getElementById('rangePickerEven').addEventListener('click', () => rangePickerSelectBy(n => n % 2 === 0));
  document.getElementById('rangePickerOk').addEventListener('click', confirmRangePicker);

  document.getElementById('submitBtn').addEventListener('click', onSubmit);
  document.getElementById('denyGoMe').addEventListener('click', () => { closeModal('denyModal'); switchToMe(); });
  document.getElementById('copyPriceBtn').addEventListener('click', onCopyPrice);
  document.getElementById('copyDetailPriceBtn').addEventListener('click', onCopyDetailPrice);
  document.getElementById('forceSubmitBtn').addEventListener('click', () => { closeModal('pageCountModal'); doSubmit(true); });
  document.getElementById('skipUnsupportedOk').addEventListener('click', () => { closeModal('unsupportedModal'); doSubmit(false); });
  document.getElementById('skipUnsupportedCancel').addEventListener('click', () => closeModal('unsupportedModal'));
  document.getElementById('urgencyPicker').addEventListener('click', (e) => {
    const opt = e.target.closest('[data-urg]');
    if (opt) selectUrgency(opt.dataset.urg);
  });
  document.getElementById('deliveryPicker').addEventListener('click', (e) => {
    const opt = e.target.closest('[data-loc]');
    if (opt) selectDeliveryLocation(opt.dataset.loc);
  });
}
