// index.js
const { CONFIG } = require('../../utils/config')
const { request, createPollScheduler } = require('../../utils/request')
// 页码范围口径的**唯一实现**（勿在本文件再写一份）——见 utils/pages.js 顶部注释
const { countPagesInRange, pageRangeSet, chargeUnits, rangePages } =
  require('../../utils/pages')

// 上传超时（与 utils/request.js 的 12s 默认是两回事）：
//   wx.request 走 request.js 的封装（默认 12s），但 **wx.uploadFile 不经过那条封装** ——
//   不传 timeout 就是微信默认 60s（app.json 里也没有 networkTimeout）。
//   2026-12-08 现场：4 个 2.5~3.5 MB 的 docx 并发上传 + WiFi 抖动，60s 一到客户端
//   主动断开（nginx 侧记成 "400 + 0 字节"，重试又撞上每 IP 连接数 429）。
//   这里单独给上传 180s：2.5 MB 在 20 KB/s 的烂链路上也能传完，而「连上却收不到数据」
//   仍然会在 3 分钟后退出，不会像旧版那样无限挂在"上传中"。
const UPLOAD_TIMEOUT_MS = 180000

// 上传并发上限（2026-12-08）：一次选多个大文件时不再全部同时发。
// 弱网下并发上传只会把有限的带宽切碎（单条更容易超时），还会顶到边缘每 IP 的并发连接数；
// 2 条是"总时长几乎不变、单条成功率明显更高"的折中（总时长瓶颈本来就是带宽）。
const UPLOAD_CONCURRENCY = 2

// 文件卡片每类型高度（rpx，由 _probeCardHeights() 实测后硬编码；默认值为按 CSS 估算的占位）：
//   image = 仅份数控件；word = 份数+范围+双面+页数分析条；
//   word-single = 单页 Word/PDF 仅份数（范围/模式两行隐藏后收缩）；
//   excel = 无控件仅状态行
// 配合「上传时即显示完整卡片」策略，卡片高度按类型恒定，故列表高度可同步求和计算、无需异步实测。
// 注意：单页文档的 word-single 高度是动态的——pageCount 异步确认=1 后由 _recalcFileListHeight() 重算列表高度。
const FILE_CARD_HEIGHT_RPX = {
  image: 312.8,           // 实测(2026-08-05): 仅份数+方向
  'word-grid': 451.1,     // 估算(待探测): 页数已知→份数+范围(网格摘要按钮)+模式+页数条
  'word-grid-single': 385.1, // 估算(待探测): 页数已知且单选→份数+范围(摘要按钮)，无模式
  'word-text': 477.1,     // 估算(待探测): 页数未知→份数+范围(警告行+多行输入)+模式+页数条
  'word-text-single': 411.1, // 估算(待探测): 页数未知且单选→份数+范围(警告行+输入)，无模式
  'word-single': 311.0,   // 实测(2026-08-06): 整份1页→仅份数+页数条
  excel: 151.2,           // 实测(2026-08-05): 仅状态行
}
// .file-card 底部间距 margin-bottom: 12rpx
const FILE_CARD_GAP_RPX = 12
// Markdown 转换引擎（与后端 MD_ENGINE_CHOICES / 本地 converter.MD_ENGINES 同序）
// 4 档短标签：自动 / wkhtml / 浏览器 / Pandoc；auto 永远可用，其余按接单设备上报 md_engines 置灰
const MD_ENGINE_VALUES = ['auto', 'wkhtmltopdf', 'browser', 'pandoc']
const MD_PREVIEW_ENGINES = ['wkhtmltopdf', 'browser', 'pandoc']
const MD_ENGINE_LABELS = { auto: '自动', wkhtmltopdf: 'wkhtml', browser: '浏览器', pandoc: 'Pandoc' }
const MD_ENGINE_DISPLAY_LABELS = { wkhtmltopdf: 'wkhtml', browser: '浏览器', pandoc: 'Pandoc' }
// Markdown 卡片多出的「引擎」行高度（rpx）：必须与 index.wxss .control-row.md-eng-row 一致
// （行高 56rpx + margin-bottom 10rpx；该行覆盖 .control-row:last-child 的去间距，保证每个类型恒定加 66）
const MD_ENGINE_ROW_RPX = 66
// .md「排版效果」多页 swiper 的安全页数上限（与 utils/file_detail_card.PREVIEW_MAX_PAGES 同值）
const MD_PREVIEW_MAX_PAGES = 200
// 文本模式(页数未知)下，每多一个范围行在基础高度上额外增加的高度(rpx)：输入框56 + 行间距4
const RANGE_LINE_EXTRA_RPX = 60
// 每文件两个开关（「排除末尾空白页」/「封面单独打印」）在所有有控件的卡片上都渲染：
// 一行开关 = 52rpx 开关 + 上下 10rpx 间距 + 余量；提示行 = 20rpx 字 + 行距。
// 这两个增量必须计入卡片高度，否则滚动边界与「内层列表是否可滚」的判定会失真。
const TOGGLE_ROW_EXTRA_RPX = 92
const TOGGLE_HINT_EXTRA_RPX = 40
// 「封面单独打印」展开后的单面页输入区：一行提示/表头 + 每行输入框（与页码范围行同高）
const SIMPLEX_BLOCK_HEADER_RPX = 44
// 捆绑集合（2026-12-01）：集合头（📎 集合 N（M 个文件）+折叠/展开+解绑）= 一行 40rpx 胶囊 + 上下留白；
// 排序行（⬆上移/⬇下移/⤒置顶）= 一行 52rpx 按钮 + 上下间距。
// 两者都只在对应标记为真时渲染（bundleFirst / orderRow，由 _recomputeBundles 统一打标），
// 必须计入卡片高度，否则内层滚动区高度会比实际内容多算/少算（现象：滑到底页面不跟动）。
const BUNDLE_HEAD_RPX = 96
const ORDER_ROW_RPX = 72

// ── 时间/倒计时滚轮的几何与手感常量（自研 scroll-view 滚轮）──
// ⚠ 96 / 440 必须与 index.wxss 的 .wheel-item / .wheel-scroll / .wheel-pad 高度一致：
//   pad = (440 − 96) / 2 = 172rpx，三者自洽时「居中第 i 项」的 scrollTop 才等于 i × 一格高。
// 2026-11-26 第六轮：用户要求「每一个框都加上一点点高度」（88 → 96rpx），格与格之间松一点，
// 停偏一点点时数字也不至于被挤在指示带边缘。
const WHEEL_ITEM_RPX = 96          // 单格高
const WHEEL_VIEW_RPX = 440         // 可视区高（440/96 ≈ 4.6 格）
const WHEEL_SNAP_IDLE_MS = 140     // 手指离手/惯性静止多久后吸附（与 App 侧 buildWheel 同值）
const WHEEL_SNAP_LOCK_MS = 420     // scroll-with-animation 兜底解锁（动画最长约 300ms）
const WHEEL_SETTLE_MS = 260        // 弹窗打开后多久校验首次定位是否落地
// 落点校准：吸附动画结束后，用 SelectorQuery 量一次「目标格中心 - 视口中心」。
// 公式算出来的 scrollTop 只是估算（rpx 折算取整、惯性尾巴、动画提前被内核收尾都会差几像素），
// 用户实测「数字停在中心偏上/偏下、偏移有规律」就是这类固定偏差，量一次补一次才居中。
const WHEEL_ALIGN_DELAY_MS = 360   // 吸附动画跑完后再量（等内核把平滑滚动落定）
const WHEEL_ALIGN_EPS = 0.6        // 偏差小于这个像素数就当已居中，不再动
const WHEEL_ALIGN_IDLE_MS = 140    // 多久没有 bindscroll 才算「这一列真的停了」（量的是静止位置）
const WHEEL_ALIGN_RETRY_MS = 120   // 没停就等这么久再量（最多 WHEEL_ALIGN_TRIES 次）
const WHEEL_ALIGN_TRIES = 12       // 最多等 ~1.4s；再等不到就放弃，等下一次吸附重来

// 四个滚轮列的数据键：wxml 的 scroll-view 用 data-wheel 指明列名，这里按列名查表，
// 所以「滚动 / 触摸 / 点选」只需要一套通用 handler，不必给四列各写一份。
// itemClass：每列格子的「专属 class」。
// 为什么需要它（2026-11-26 第七轮的真凶）：微信的 SelectorQuery.selectAll 只能挂在
// SelectorQuery 上（query.selectAll(selector)），**不能**接在 select() 返回的 NodesRef 后面
// ——「q.select('#wheel-minute').selectAll('.wheel-item')」在真机上直接抛 TypeError，
// 被 _wheelMeasure 的 try/catch 吃掉后退回公式估算 ⇒ 前两轮的「实测几何」在真机上从未生效，
// 用户看到的还是「按 96rpx 估算」的落点，最后一格被 maxScroll 钳住时算出上一格（58 vs 59）。
// 于是给每列格子加独立 class，用 query.selectAll('.wheel-item-minute') 无歧义地取到「这一列的
// 全部格子」，不依赖作用域链式调用。
const WHEEL_COLUMNS = {
  hour:   { dom: 'wheel-hour',   itemClass: 'wheel-item-hour',   top: 'hourWheelTop',   anim: 'hourWheelAnim',   items: 'hourItems',         index: 'hourWheelIndex' },
  minute: { dom: 'wheel-minute', itemClass: 'wheel-item-minute', top: 'minuteWheelTop', anim: 'minuteWheelAnim', items: 'minuteItems',       index: 'minuteWheelIndex' },
  cdMin:  { dom: 'wheel-cdmin',  itemClass: 'wheel-item-cdmin',  top: 'cdMinWheelTop',  anim: 'cdMinWheelAnim',  items: 'countdownMinItems', index: 'countdownMinWheelIndex' },
  cdSec:  { dom: 'wheel-cdsec',  itemClass: 'wheel-item-cdsec',  top: 'cdSecWheelTop',  anim: 'cdSecWheelAnim',  items: 'countdownSecItems', index: 'countdownSecWheelIndex' },
}

// S2-08（2026-10-26 用户要求）：隐私告知**只在第一次使用本产品时问一次**，确认后永久记住；
// 保留期仍可随时改（保留期偏好同样记住）。清缓存/换机才会重新询问。
const PRIVACY_AGREE_KEY = 'hn_privacy_agreed_v1'
const PRIVACY_RETENTION_KEY = 'hn_retention_hours_v1'

function _fileCardTypeKey(file) {
  if (file.excelWarning) return 'excel'
  if (file.isImage) return 'image'
  // 整份 1 页：范围/模式两行均隐藏，卡片收缩为"仅份数"（word-single）
  if (file.pageCount === 1) return 'word-single'
  const single = !!file.singlePage   // 有效范围恰好选中 1 页 → 模式行隐藏
  const known = file.pageCountStatus === 'confirmed' && file.pageCount > 0
  if (known) return single ? 'word-grid-single' : 'word-grid'
  return single ? 'word-text-single' : 'word-text'
}

// 是否 Markdown 文件（仅扩展名 .md 显示「引擎」行；重印恢复/新增两处都写 isMd，这里兼容旧对象按名判定）
function _isMdFile(file) {
  if (!file) return false
  if (file.isMd === true) return true
  return _extLower(file && file.name) === 'md'
}

// 合法引擎值归一：缺失/非法一律 auto（后端 normalize_md_engine 同口径）
function _mdEngineOf(file) {
  const v = String(file && file.mdEngine != null ? file.mdEngine : '').trim().toLowerCase()
  return MD_ENGINE_VALUES.indexOf(v) !== -1 ? v : 'auto'
}

// 预览缓存/图片 URL 的 engine 参数：仅 wkhtmltopdf / browser / pandoc 才带，auto/空保持旧路径（不带参数）
function _mdPreviewEngine(engine) {
  const e = String(engine == null ? '' : engine).trim().toLowerCase()
  return MD_PREVIEW_ENGINES.indexOf(e) !== -1 ? e : ''
}

// 文件卡片实际高度（rpx）：基础类型高度 + 文本模式每多一个范围行的增量
// + 两个开关行（含提示行）+「封面单独打印」展开后的单面页输入区。
// 仅文本模式(页数未知)按范围行数累加；网格模式/整份1页/图片/不支持格式 的 rangeLines 不渲染为独立行，不计增量。
// 但**开关行**在网格模式同样渲染（图片/不支持格式/整份1页没有控件区，不渲染）。
// 2026-12 收官功能包：颜色模式 / 对照 / 通用每版多页（N-up）
const COLOR_MODE_VALUES = ['grayscale', 'bw', 'color']
const NUP_VALUES = [1, 2, 4, 6, 8, 16]
const NUP_ALLOWED_EXTS = ['pdf', 'doc', 'docx', 'docm', 'wps', 'rtf', 'odt', 'txt', 'csv', 'md', 'markdown']
const EXTRA_OPT_ROW_RPX = 66

function _nupApplies(file) {
  if (!file) return false
  if (file.nupEligible === true) return true
  const ext = _extLower(file && file.name)
  return NUP_ALLOWED_EXTS.indexOf(ext) !== -1
}
function _normalizeColorMode(v) {
  const s = String(v == null ? '' : v).trim().toLowerCase()
  return COLOR_MODE_VALUES.indexOf(s) !== -1 ? s : 'grayscale'
}
function _normalizePagesPerSheet(v) {
  const n = parseInt(v, 10) || 1
  return NUP_VALUES.indexOf(n) !== -1 ? n : 1
}
function _nupPageCount(pages, nup) {
  const p = Math.max(0, parseInt(pages, 10) || 0)
  const n = _normalizePagesPerSheet(nup)
  return (p > 0 && n > 1) ? Math.ceil(p / n) : p
}

function _fileCardHeightRpx(file) {
  const base = FILE_CARD_HEIGHT_RPX[_fileCardTypeKey(file)] || 0
  const controlled = !file.excelWarning && !file.isImage && file.pageCount !== 1
  const textMode = controlled && !(file.pageCountStatus === 'confirmed' && file.pageCount > 0)
  let height = base
  // 2026-12：颜色模式行（全部可打印文件）/ 版面 N-up 行 / 对照行（copies > 1 且多版）
  if (!file.excelWarning && !file.unsupportedFormat) {
    height += EXTRA_OPT_ROW_RPX
    if (_nupApplies(file) && file.pageCount !== 1) height += EXTRA_OPT_ROW_RPX
    if (!file.isImage && (Number(file.copies) || 1) > 1 && !file.singlePage && file.pageCount !== 1) {
      height += EXTRA_OPT_ROW_RPX
    }
  }
  // 仅 .md 卡片在 .file-controls 里多出「引擎」分段行（每个类型都渲染：含整份 1 页的 word-single）
  if (_isMdFile(file) && !file.excelWarning && !file.unsupportedFormat) height += MD_ENGINE_ROW_RPX
  // 集合头 / 排序行（标记由 _recomputeBundles 打在每个文件上；本函数拿不到文件总数，
  // 所以「是否显示排序行」只能读 file.orderRow，不能在函数里用 selectedFiles.length 判断）
  if (file.bundleFirst) height += BUNDLE_HEAD_RPX
  if (file.orderRow) height += ORDER_ROW_RPX
  if (controlled) {
    // 两个开关行各带一行提示文字
    height += TOGGLE_ROW_EXTRA_RPX * 2 + TOGGLE_HINT_EXTRA_RPX * 2
    if (file.simplexEditing) {
      height += SIMPLEX_BLOCK_HEADER_RPX +
        Math.max(1, (file.simplexLines || []).length) * RANGE_LINE_EXTRA_RPX
    }
  }
  if (!textMode) return height
  const extra = (file.rangeLines || []).length - 1
  return extra > 0 ? height + extra * RANGE_LINE_EXTRA_RPX : height
}

// 时间滚轮（自研 scroll-view）：item 高 88rpx、可视区 440rpx 由 WXSS 定义，JS 侧的
// WHEEL_ITEM_RPX / WHEEL_VIEW_RPX 必须与之一致（吸附位移 = 索引 × 一格高，两处不一致就错位）

// 初始主题值：直接从 app.globalData 读取（同步、无延迟），绕过 storage 的异步写窗口
// 避免首次创建组件时首帧使用过期值触发 CSS transition 闪烁
function _initIsDark() {
  try {
    const a = getApp()
    if (a && typeof a.globalData.isDarkMode === 'boolean') return a.globalData.isDarkMode
  } catch (e) {}
  return wx.getStorageSync('isDarkMode') || false
}
function _initThemeMode() {
  try {
    const a = getApp()
    if (a && a.globalData.themeMode) return a.globalData.themeMode
  } catch (e) {}
  return wx.getStorageSync('themeMode') || 'auto'
}
/* 全屏预览层（双击放大 / 双指捏合 / 左右滑翻页）延迟 require：
   只在 .md「排版效果」点大图时用得到，不进首屏依赖；手势实现统一走 utils/preview_viewer.js。 */
function pvCore() {
  return require('../../utils/preview_viewer')
}
/* 与 Python `round(x, 2)` **同口径**的取整（后端算派送费用的就是它）。

   ⚠ 不要用 `Math.round(x*100)/100` 或 `x.toFixed(2)` 代替：当真值恰好落在 .xx5 边界、
   而 double 的落点偏向另一侧时，它们会与 Python 的 round 差 1 分。
   实测（tests/_pick_js_rounding.py，线上定价下 1020 组可达输入）：
     Math.round(x*100)/100 → 63 组不一致；toFixed(2) → 6 组；本实现 → 0 组。
   原理：按 IEEE754 把 double 拆成 mant×2^exp（BigInt 精确整数），
   精确算出 x 的十进制展开后再做「半偶」进位，复刻 Python round 的语义。 */
function pyRound2(x) {
  if (!isFinite(x) || x === 0) return 0
  if (typeof BigInt === 'undefined' || typeof DataView === 'undefined') {
    // 极旧内核兜底：精度略差（上述 6/1020 组可能差 1 分），失败也不阻断主流程
    return Number(x.toFixed(2))
  }
  const neg = x < 0
  const ax = neg ? -x : x
  const buf = new DataView(new ArrayBuffer(8))
  buf.setFloat64(0, ax)
  const hi = buf.getBigUint64(0)
  const expBits = Number((hi >> 52n) & 0x7ffn)
  let mant = hi & 0xfffffffffffffn
  let exp
  if (expBits === 0) { exp = -1074 } else { mant |= 0x10000000000000n; exp = expBits - 1075 }
  let num = mant
  let den = 1n
  if (exp >= 0) { num <<= BigInt(exp) } else { den <<= BigInt(-exp) }
  num *= 100n                       // 目标：精确到「分」
  let q = num / den
  const rem = num % den
  const twice = rem * 2n
  if (twice > den || (twice === den && (q % 2n) === 1n)) q += 1n   // 半偶进位
  const cents = Number(q)
  return (neg ? -cents : cents) / 100
}

/* 页码范围一行输入允许的跨度上限（仅在总页数未知时兜底）。
 * 为什么需要：`_parseSingleRange` 原先 `for (let p = start; p <= end; p++)` 完全无上限，
 * 手输 "1-999999999" 会循环 10 亿次并往 Set 里塞 10 亿个元素（内存爆 + 界面卡死）。
 * 上限取 1 万，同时保证 Math.max(...pages) 展开不会触到 V8 的参数个数上限（约 6.5 万）。 */
const RANGE_SPAN_CAP = 10000

/* 「封面单独打印」开关打开时预填的单面页。开关本身是纯布尔 —— 只开开关不填页，
 * 提交体里 simplex_pages 就是空串（契约里空串 = 关闭），出纸仍按整份双面。
 * 2026-11-18 现场（订单 HN20261118-0017）：顾客说开了这个功能，库里 simplex_pages 却是空的，
 * 两个 3 页封皮文件照样双面出纸。默认填封面（第 1 页），顾客可改可删。 */
const SIMPLEX_DEFAULT_PAGES = '1'

/* ---- 页数可信度：复制价格的前置校验 -------------------------------------------

   后端只对 PDF 能自己数页（pypdf）；Word / Excel / Markdown / TXT / CSV 都必须由
   **本地打印工具**转换后才是真实页数，上传/提交时后端只能按 1 页兜底估算：
     · Word（doc/docx）、表格（xls/xlsx）：上传时 files.page_count=0（等本地工具回报），
       提交订单时后端取不到页数 → 按 1 页算价（app.py submit_order 的 `or 1`）；
     · md / txt / csv：上传时被 get_file_page_count 直接按 1 页写入。
   于是接管设备离线（等不到页数回报）时，这类文件的页数是**假值**，价格算出来比实收少。
   对策：「复制价格 / 复制详细价格」前校验——只要有一个文件页数不可信就拒绝复制并提示。
   可信判据：page_count > 0 且（PDF/图片由后端直接数页 → 可信；上述类型必须
   page_count_verified=1，即本地打印工具转换回报过）。 */
// 表格（xls/xlsx）也归「必须本地打印工具分析」一类：Excel/LibreOffice 分页只能由设备转出，
// 服务端不数页；page_count>0 但 verified=0 的历史脏数据同样不可信（2026-11-15 Excel 接入）。
// 演示文稿（ppt/pptx）同理（2026-12 接入）：页数由本地工具或服务端 LibreOffice 转出后回报。
const PAGE_COUNT_LOCAL_EXTS = ['doc', 'docx', 'md', 'txt', 'csv', 'xls', 'xlsx', 'wps', 'et', 'rtf',
  'ppt', 'pptx']
const PAGE_COUNT_LOCAL_TYPE_LABELS = { doc: 'Word', docx: 'Word', wps: 'Word', rtf: 'Word', md: 'Markdown', txt: 'TXT', csv: 'CSV', xls: '表格', xlsx: '表格', et: '表格', ppt: 'PPT', pptx: 'PPT' }

/* 取小写扩展名（不含点）；无扩展名返回 ''。 */
function _extLower(name) {
  const n = String(name == null ? '' : name)
  const i = n.lastIndexOf('.')
  return i >= 0 ? n.slice(i + 1).toLowerCase() : ''
}

/* ---- 文件预览（零后端依赖）------------------------------------------------------

   一律使用「用户本机选中的临时文件」（selectedFiles[i].path），不向服务器取：
     · 图片                     → wx.previewImage（原生缩放 / 左右滑）
     · PDF / Word / Excel 等    → wx.openDocument（微信内置文档预览，无需转换）
     · txt / csv / md           → 微信无原生文本预览 → 本地读文本后在本页预览层自绘
   大文件保护：文本类超过 PREVIEW_MAX_BYTES 不读（50MB 上限的文件读进内存会崩），
   预览层最多渲染 PREVIEW_MAX_CHARS 个字符（setData 成本）。 */
const PREVIEW_TEXT_EXTS = ['txt', 'csv', 'md']
const PREVIEW_DOC_TYPES = { pdf: 'pdf', doc: 'doc', docx: 'docx', xls: 'xls', xlsx: 'xlsx', ppt: 'ppt', pptx: 'pptx' }
const PREVIEW_MAX_BYTES = 2 * 1024 * 1024
const PREVIEW_MAX_CHARS = 20000

/* ===== 安卓物理返回键（唯一实现见 utils/back_guard.js）=====
   这个数组就是「弹层栈」，**从上到下**：按返回先收预览/气泡，最后收整页弹窗，一次一层。
   与 index.wxml 末尾 <page-container> 的 show 表达式是两处清单，改一处必须同步另一处
   （other/tests/verify_mp_back_guard.py 会核对两边标志集合一致、且每个收层方法真实存在）。
   closing = 正在播退场动画的标志：连按返回时吞掉这次，不重复触发同一层的收尾。 */
const backGuard = require('../../utils/back_guard')
const BACK_LAYERS = [
  { flag: 'pv.visible', close: 'onPvClose' },
  { flag: 'showPreview', close: 'onClosePreview' },
  { flag: 'showSuccessModal', close: 'onCloseModal', closing: 'modalClosing' },
  { flag: 'showAccessDeniedModal', close: 'onBackCloseAccessDenied', closing: 'modalClosing' },
  { flag: 'showScheduleDayPicker', close: 'onCloseScheduleDayPicker', closing: 'modalClosing' },
  { flag: 'showScheduleTimePicker', close: 'onCloseScheduleTimePicker', closing: 'modalClosing' },
  { flag: 'showScheduleCountdownPicker', close: 'onCloseScheduleCountdownPicker', closing: 'modalClosing' },
  { flag: 'showRangePicker', close: 'onCloseRangePicker', closing: 'rangePickerClosing' },
  { flag: 'showPageCountWarning', close: 'onCancelForceSubmit', closing: 'modalClosing' },
  { flag: 'showUnsupportedSkipModal', close: 'onCancelSkipUnsupported', closing: 'modalClosing' },
  { flag: 'showPrivacyNotice', close: 'onClosePrivacyNotice', closing: 'privacyNoticeClosing' },
  { flag: 'privacySheetVisible', close: 'onClosePrivacySheet', closing: 'privacySheetClosing' },
  { flag: 'deviceOrderVisible', close: 'onCloseDeviceOrderSheet', closing: 'deviceOrderClosing' },
]

Component({
  data: {
    // 返回键守卫重挂闸（utils/back_guard.js）：程序性关容器同样会走 beforeleave，没有它一次返回会连关两层
    backGuardHold: false,
    // 多文件列表：每项 { name, size, path, fileId, uploading, progress, failed, copies }
    selectedFiles: [],
    // 捆绑集合（2026-12-01 用户需求）：
    //   bundleMode     进入多选捆绑模式（此时卡片显示勾选钮、排序行收起、底部出操作条）
    //   bundlePicked   按文件 _uid 记录的勾选表（{} 为无勾选）
    //   bundlePickCount 勾选数（WXML 里不能直接对对象取键数，冗余一个计数避免模板表达式过复杂）
    //   bundleCollapsed 按 bundleId 记录的折叠表（折叠只把成员标 bundleHidden，不删数组元素）
    bundleMode: false,
    bundlePicked: {},
    bundlePickCount: 0,
    bundleCollapsed: {},
    duplex: 'on',
    printerActive: false,
    // 可接单设备（2026-12 多设备接单）：全部启用接单的设备 + 当前选中的目标设备
    claimingDevices: [],
    selectedDeviceId: '',
    // 2026-12：暂停接单（仅作转换）—— 设备条徽标 + 选中设备提示 + 成功弹窗排队提示
    selectedDevicePaused: false,
    selectedDevicePauseText: '',
    pauseQueueHint: '',
    // 攒批模式远程切换中（client_id）：非空时开关置灰、拒绝重复点击
    stackTogglingId: '',
    // 「接单设备显示顺序」弹窗（置顶 + 调序；入口仅 admin/super_admin 渲染）
    deviceOrderVisible: false,   // 弹窗是否挂载
    deviceOrderClosing: false,   // 关闭动画进行中（200ms 后卸载）
    deviceOrderRows: [],         // 本地临时顺序（置顶组在前）：{client_id,label,online,pin,pin_index}
    deviceOrderSaving: false,    // POST 进行中（同时兼作并发保存闸门）
    deviceOrderError: '',        // 保存失败提示（可见，不静默）
    showSuccessModal: false,
    // 文件预览层（仅文本类 txt/csv/md 用；图片/PDF/Word 走微信原生能力）
    showPreview: false,
    previewName: '',
    previewText: '',
    previewTruncated: false,
    // Markdown（2026-12）：预览层顶部「排版效果 / 源码」两态 + 多页渲染图（本地打印工具按引擎回传）
    previewIsMd: false,
    previewMode: 'source',          // 'render' 排版效果 | 'source' 源码
    previewOfflineHint: '',         // 设备离线/未上传时顶部提示「本地打印工具离线，暂以源码预览」
    previewFileUid: 0,              // 预览层绑定的文件稳定 uid（轮询回报时按它同步真图）
    previewMdReady: false,
    previewMdLoading: false,
    previewMdFailed: false,
    previewMdShots: [],             // [{page,url,ready,loaded,failed}] p 档多页渲染图
    previewMdIndex: 0,
    previewMdFmt: 'webp',
    previewMdEngine: '',            // 非 auto 的预览引擎（拼 &engine=）
    previewMdPages: 0,
    previewMdSourceLoaded: false,
    // 全屏预览层（.md 排版效果点击放大）：手势状态见 utils/preview_viewer.js
    pv: {
      visible: false, url: '', urls: [], index: 0, count: 0,
      scale: 1, x: 0, y: 0, animating: false, failed: false,
      topPad: 0, prevUrl: '', swapping: false, swapDir: 1, engine: '',
    },
    // 当前选中接单设备可用的 Markdown 引擎（auto 永远可用；无设备/未上报 ⇒ 只有 auto）
    mdEngineAvail: { auto: true, wkhtmltopdf: false, browser: false, pandoc: false },
    // 成功弹窗内的价格提示：页数未完成计算（Word/md 等需本地转换的类型）时非空 → 价格无效，禁止复制
    priceInvalidHint: '',
    showAccessDeniedModal: false,
    showPageCountWarning: false,   // 页数未验证警告弹窗
    showUnsupportedSkipModal: false,  // 存在不支持格式（CAD/DWG/DXF）→ 确认自动跳过的弹窗
    unsupportedSkipCount: 0,
    modalClosing: false,           // 弹窗关闭动画进行中
    userRole: '',
    submitting: false,
    autoPrintEnabled: false,   // 无障碍打印开关（仅管理员可见）
    adminPrintEnabled: false,  // 管理员自行打印开关（仅管理员可见）
    autoPrintGlow: false,      // ⚡ 闪电发光特效
    glowPhase: '',             // 光晕阶段: ''（无）| 'striking'（爆发）| 'fading'（渐隐）| 'reset'（强制清除）
    glowStyle: '',             // 内联 text-shadow，JS 逐帧控制渐隐
    // 无障碍打印预约（仅管理员）：now=立即 / at=指定时间 / countdown=倒计时
    scheduleMode: 'now',
    scheduleDays: ['今天', '明天', '后天'],   // 动态生成：今天(周一)/明天(周二)/后天(周三)
    scheduleDayIndex: 0,
    scheduleVisible: false,    // 开始方式面板是否渲染（收起动画结束后卸载）
    scheduleAnim: 'collapsed', // 展开/收起过渡状态：collapsed | expanded
    scheduleOptionsVisible: false,    // 模式选项行（指定时间/倒计时）是否渲染（切换模式时收起动画结束后换行）
    scheduleOptionsAnim: 'collapsed', // 选项行展开/收起过渡状态：collapsed | expanded
    // 自定义玻璃选择弹窗（替代微信原生 picker：日期列表 + 时间双列滚轮）
    showScheduleDayPicker: false,     // 日期选择弹窗
    showScheduleTimePicker: false,    // 时间选择弹窗
    hourItems: Array.from({ length: 24 }, (_, i) => String(i).padStart(2, '0')),
    minuteItems: Array.from({ length: 60 }, (_, i) => String(i).padStart(2, '0')),
    hourWheelIndex: 8,                // 时滚轮选中索引（默认 08:00）
    minuteWheelIndex: 0,
    // 滚轮位置：scroll-top 绑定的值（px）。只在「松手静止吸附」或「点选」时写一次，
    // 手势期间一次都不写（写 = 页面重渲染 = WebView 内核可能把列拽回旧位置）。
    hourWheelTop: 0,
    hourWheelAnim: false,             // 吸附用 scroll-with-animation 平滑滚；首次定位用直落
    minuteWheelTop: 0,
    minuteWheelAnim: false,
    curHour: 0,                       // 打开弹窗时的当前时刻（今天裁剪已过时间用）
    curMin: 0,
    hourStart: 0,                     // 今天：小时列起始小时（curMin=59 时为 curHour+1）
    minuteStart: 0,                   // 今天：当前小时的分钟列起始分钟（curMin+1）
    scheduleTime: '',
    countdownMin: 5,
    countdownSec: 0,
    // 倒计时选择弹窗（复用时间滚轮：分 + 秒，范围 00-59）
    showScheduleCountdownPicker: false,
    countdownMinItems: Array.from({ length: 60 }, (_, i) => String(i).padStart(2, '0')),
    countdownSecItems: Array.from({ length: 60 }, (_, i) => String(i).padStart(2, '0')),
    countdownMinWheelIndex: 5,
    countdownSecWheelIndex: 0,
    cdMinWheelTop: 0,
    cdMinWheelAnim: false,
    cdSecWheelTop: 0,
    cdSecWheelAnim: false,
    // 内层文件列表（文件卡片列表）：由 utils/scroll.wxs 直驱 translateY —— 内层到边当帧把余量
    // 交给外层页面、外层到顶再交还内层。偏移与边界全靠两个 rect 量出来，不再需要 bindscroll →
    // setData → change:prop 三跳同步贴边状态（那三跳就是「滑到底页面不跟着动」的死区）。
    scrollConfig: {
      minY: 0, maxY: 0, scrollerH: 0, contentH: 0,
      nestedSel: '.file-list-scroll', nestedTrackSel: '.file-list-track',
      // 内层轨道复位版本号（见 _resetFileListTrack）：列表清空后残留的 translateY 会把
      // 下一批卡片顶出可视区（现场：「打印文件」角标有 1、框很高但看不见卡片）。
      nestedReset: 0,
    },
    // 滑块拖动状态：segDrag = 分段滑块指示条位移百分比（>=0 拖动中），swDrag = 开关拇指位移 px（>=0 拖动中）
    segDrag: {},
    swDrag: {},
    // v5: 附加服务参数（与本地打印工具对齐）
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
    // 订单备注（选填，≤100 字）
    remark: '',
    // S2-08（DS-19 / D-6 / D-7）：-1 立即删除；0 遵从服务器当前设置
    retentionHours: 0,
    retentionChoices: [{ hours: -1, label: '立即删除' }, { hours: 0, label: '遵从服务器管理' }],
    serverRetentionHours: 168,
    serverRetentionLabel: '7天后自动删除',
    retentionMaxHours: 168,
    // S2-08（2026-10-26）：同意一次永久记住（storage 持久化），不再每单勾选；
    // 常驻界面只留一行「文件保留」入口，点开的小弹层里改保留期 / 重看说明。
    privacyAgreed: false,
    privacySheetVisible: false,
    privacySheetClosing: false,
    retentionEntryText: '遵从服务器管理（7天后自动删除）',
    showPrivacyNotice: false,
    privacyNoticeClosing: false,
    // 兜底单价（🔴-C3）：**必须与后端 printer-backend/pricing.json 逐值一致**。
    // 旧值是 0.2 / 0.3（比权威的 0.3 / 0.4 低 33%/25%）—— /api/pricing 拉不到时
    //「复制价格」写进剪贴板的就是低于实收的金额。pricingLoaded 也从"只写不读"改为真读。
    simplexPrice: 0.3,   // 黑白单面价（loadPricing 从 /api/pricing 同步，此值仅兜底）
    duplexPrice: 0.4,    // 黑白双面价（loadPricing 从 /api/pricing 同步，此值仅兜底）
    colorSimplexPrice: 0.4,
    colorDuplexPrice: 0.6,
    coverPagePrice: 0.10,  // 与本地打印工具 print_config.json 保持一致
    coverPriceVisible: false,    // 首页价格标签是否可见（配合入场动画）
    coverPriceEntering: false,   // 首页价格入场动画
    coverPriceExiting: false,    // 首页价格退场动画
    showDeliveryPicker: false,
    showUrgencyPicker: false,
    lastOrderNumber: '',
    lastScheduleText: '',   // 无障碍打印预约成功提示文案（成功弹窗显示）
    badgeEntering: false,   // 圆点入场动画（首文件）
    badgeBouncing: false,   // 圆点弹跳动画（已有文件时新增）
    badgeExiting: false,    // 圆点退场动画（末文件删除）
    badgeCount: 0,          // 延迟更新的计数，统一 0.25s 滞后于 selectedFiles.length
    scrollPadHeight: 0,     // 滚动垫片高度，强制撑开 scroll-content 规避微信布局上限
    fileListHeight: 0,      // 文件列表显式高度（随内容增长至上限后锁定并内部滚动）
    btnPulse: false,        // 添加按钮脉冲动画（文字变化时）
    pageReady: false,         // 首次打开的入场动效
    pageExit: '',             // 退出动画: page-exit-left / page-exit-right
    pageSlide: 'page-init',   // 入场动画: page-fade-in / page-enter-left（初始隐藏防闪烁）
    isDarkMode: _initIsDark(),
    themeMode: _initThemeMode(),
    themeSwitching: false,       // 主题切换过渡中
    // 页数网格选择弹窗（页数已知时，范围控件点击弹出）
    showRangePicker: false,        // 弹窗可见
    rangePickerClosing: false,     // 弹窗关闭动画
    rangePickerFileIndex: -1,      // 正在编辑的文件下标
    rangePickerTotal: 0,           // 文档总页数
    rangePickerPages: [],          // [{n, sel}] 1..N 网格数据
    rangePickerSelAll: false,      // 一键"全部"选中态
    rangePickerSelOdd: false,      // 一键"单页(奇)"选中态
    rangePickerSelEven: false,     // 一键"双页(偶)"选中态
    entranceDelay: {           // 打印页元素入场延时（首次加载：基础 0.5s，从上到下逐个递增 0.1s）
      logo: '0.5s',
      statusBar: '0.6s',
      fileSection: '0.7s',
      extParams: '0.8s',
      autoPrint: '0.9s',
      adminPrint: '1.0s',
      privacy: '1.05s',
      submit: '1.1s',
    },
    // 入场状态（JS 按页面加载时刻调度）：entered.x 到点置 true 播放；entranceDone 结束后清理类防切 tab 重放
    entered: {
      logo: false, statusBar: false, fileSection: false, extParams: false,
      remark: false, autoPrint: false, adminPrint: false, privacy: false, submit: false,
    },
    entranceDone: false,
    // 备注卡片高度（rpx）：随 textarea 行数平滑变化（外层 view transition）
    remarkBoxHeight: 120,
  },
  lifetimes: {
    attached() {
      // 注册到全局页面实例池，供主题切换时同步缓存页
      try { const r = getApp().globalData._pageRegistry; if (r && !r.includes(this)) r.push(this) } catch(e) {}
      // 首帧前直接覆写数据对象，绕过 setData 异步延迟
      this.data.isDarkMode = getApp().globalData.isDarkMode
      // 首次启动清理残留的转场标记，防止热重载/缓存触发误动画
      wx.removeStorageSync('_tabFrom')
      wx.removeStorageSync('_tabTo')
      // 从 app.globalData 同步主题，防止闪烁：先设原生背景色再设数据
      const app = getApp()
      const bg = app.globalData.isDarkMode ? '#1C1C1E' : '#F2F2F7'
      wx.setBackgroundColor({ backgroundColor: bg, backgroundColorTop: bg, backgroundColorBottom: bg })
      this.setData({
        isDarkMode: app.globalData.isDarkMode,
        themeMode: app.globalData.themeMode,
      })
      this._initScrollEngine()
      this._measureSegWidths()   // 预缓存滑块宽度，保证首次拖动即可跟手
      setTimeout(() => this._measureSegWidths(), 300)
      this._uploadTimers = {}   // { fileUid: entry } — 每个文件独立的进度条定时器（键=文件稳定 uid）
      this._uploadQueue = []    // 待上传队列 [{ fileUid, filePath }]，同时最多 UPLOAD_CONCURRENCY 个在传
      this._uploadActive = 0    // 在传条数（+1 在 _uploadNow 入口，-1 在该条的 release）
      this._pollTimers = {}     // { fileUid: intervalId } — 页数轮询定时器（键=文件稳定 uid）
      this._fileUidSeq = 0      // 文件稳定身份自增序列（见 _fileUid / _fileIndexByUid）
      // 接单设备「自动选中 / 用户手动选中」状态位（2026-10 置顶）。只有 onSelectDevice（用户真手点）
      // 会置 true；loadClaimingDevices 里的默认口径选出来的设备一律保持 false。
      // 初始 false = 未手动选过 ⇒ 允许跟随「置顶第一 / 第一个在线」口径变化。
      this._deviceChosenByUser = false
      // 刚保存过新的置顶顺序：下一次 loadClaimingDevices 必须按服务端新顺序重置选中（一次性消费）
      this._deviceOrderJustSaved = false
      this._buildScheduleDays()
      this._loadPrivacyPrefs()      // S2-08：同意/保留期偏好从 storage 恢复（首次使用自动弹一次告知）
      this.loadRetentionOptions()   // S2-08：保留期选项以服务端口径为准（失败用本地兜底）
      this.doLogin()
    },
    detached() {
      try { const r = getApp().globalData._pageRegistry; if (r) { const i = r.indexOf(this); if (i >= 0) r.splice(i, 1) } } catch(e) {}
      this._cancelAllPendingPageAnalyses()   // 页面销毁（关闭小程序）→ 取消未确认文件的页数分析
      this._destroyScrollEngine()
      if (this._fileListTween) { clearTimeout(this._fileListTween); this._fileListTween = null }
      this._stopAllUploadTimers()
      this._stopAllPollTimers()
      this._stopBreathingGlow()
    },
  },
  pageLifetimes: {
    show() {
      // 跨天/切后台回来时刷新"今天(周X)"日期文案（scheduleDayIndex 保持有效）
      this._buildScheduleDays()
      this.data.isDarkMode = getApp().globalData.isDarkMode
      // 防止 tab 切换时闪白/闪黑：先同步原生背景色
      const app = getApp()
      const bg = app.globalData.isDarkMode ? '#1C1C1E' : '#F2F2F7'
      wx.setBackgroundColor({ backgroundColor: bg, backgroundColorTop: bg, backgroundColorBottom: bg })
      // 回到本页先补测一次滚动边界（切 tab 期间内容可能变过：设备卡/页数/文件列表）
      this._scheduleMeasure(60)
      // 系统对话框返回 → 跳过入场动画，直接恢复数据刷新
      if (this._returningFromDialog) {
        this._returningFromDialog = false
        this.loadPrinterStatus()
        this.loadClaimingDevices()
        this._startPrinterPolling()
        this._restartPageCountPolls()
        if (this.data.autoPrintEnabled) this._startBreathingGlow()
        this._scheduleMeasure()
        setTimeout(() => this._scheduleMeasure(300), 300)
        return
      }
      // 从后台恢复 → 跳过入场动画，直接显示页面
      const resumedFromBg = app.globalData._resumedFromBackground
      if (resumedFromBg) {
        app.globalData._resumedFromBackground = false
        // 同步深色模式状态
        const darkMode = wx.getStorageSync('darkMode') || false
        this.setData({
          pageExit: '', pageSlide: 'page-fade-in',
          isDarkMode: app.globalData.isDarkMode,
          themeMode: app.globalData.themeMode,
        })
        this.loadPrinterStatus()
        this.loadClaimingDevices()
        this._startPrinterPolling()
        this._restartPageCountPolls()
        if (this.data.autoPrintEnabled) this._startBreathingGlow()
        this._scheduleMeasure()
        setTimeout(() => this._scheduleMeasure(300), 300)
        return
      }
      // 两步入场动画：① 强制隐藏 + 无条件同步主题，② 稍后播入场
      // page-init 确保 isDarkMode 在首帧渲染前已提交，避免使用缓存页面的过期主题值
      const app2 = getApp()
      const tabFrom = wx.getStorageSync('_tabFrom')
      const isFirstLaunch = (tabFrom == null || tabFrom === '')
      this.setData({
        pageExit: '',
        pageSlide: 'page-init',
        isDarkMode: app2.globalData.isDarkMode,
        themeMode: app2.globalData.themeMode,
      })
      setTimeout(() => {
        let animationClass = ''
        if (isFirstLaunch) {
          animationClass = 'page-fade-in'   // 首次加载：整页快速淡入（无 0.5s 集体延迟，卡片入场由 enter-XX 逐元素驱动）
        } else if (tabFrom === 1) {
          animationClass = 'page-enter-left'
        } else {
          animationClass = 'page-fade-in'
        }
        this.setData({ pageSlide: animationClass })
      }, 80)  // >2帧，让原生组件（page-meta/navigation-bar）有足够时间完成桥接更新

      // 首次打开才有元素入场动画
      if (!this._entrancePlayed && isFirstLaunch) {
        this.setData({ pageReady: false })
      }

      this.loadPrinterStatus()
      this.loadClaimingDevices()
      // 启动打印机状态轮询（30秒）
      this._startPrinterPolling()
      // 页数轮询 + 无障碍打印呼吸光晕：页面重新可见时恢复
      this._restartPageCountPolls()
      if (this.data.autoPrintEnabled) this._startBreathingGlow()
      // 首次加载定价配置（与本地打印工具保持同步）
      if (!this.data.pricingLoaded) {
        this.loadPricing()
      }
      // 每次切回页面时重新检查角色（可能在"我"页面兑换了许可）。
      // 守卫：从"我"页回来强制刷新（兑换可能发生），否则 60s 内不重复拉取
      if (wx.getStorageSync('token')) {
        const _now = Date.now()
        const cameFromMe = wx.getStorageSync('_tabFrom') === 1
        if (cameFromMe || !this._lastRoleLoad || (_now - this._lastRoleLoad) > 60000) {
          this._lastRoleLoad = _now
          this.loadUserRole()
        }
      }
      // 重印恢复：唯一消费点（来自"我"页或详情页写入的 reprintInfo）
      const reprintInfo = wx.getStorageSync('reprintInfo')
      if (reprintInfo) {
        wx.removeStorageSync('reprintInfo')
        this._restoreReprintFiles(reprintInfo)
      }
      // 同步 tabBar 选中态
      try {
        const tabBar = this.getTabBar && this.getTabBar()
        if (tabBar) {
          tabBar.setData({ selected: 0, dark: !!getApp().globalData.isDarkMode, 'list[0].active': true, 'list[1].active': false })
          // 同一格 setData 不触发观察者（_goTab 只挪药丸、不改 selected），再主动对一次位置
          if (typeof tabBar.syncPill === 'function') tabBar.syncPill()
        }
      } catch (e) { /* 兼容低版本 */ }
      // 重新测量滚动引擎（因为 DOM 可能变化）
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(300), 300)
      // 仅真实首次启动时触发入场动效：JS 按页面加载时刻调度各卡片（0.5s 起逐 0.1s 递增）
      if (!this._entrancePlayed && isFirstLaunch) {
        this._entrancePlayed = true
        this._scheduleEntrance()
        // 入场动画全部结束后重新测量滚动边界
        setTimeout(() => this._scheduleMeasure(100), 1200)
        setTimeout(() => this._scheduleMeasure(400), 1700)
      }
    },
    hide() {
      // 系统对话框（文件选择器等）触发 hide 时不重置页面，避免白屏闪烁
      if (this._choosingFile) {
        this._returningFromDialog = true
        return
      }
      if (this._readyTimer) { clearTimeout(this._readyTimer); this._readyTimer = null }
      this._stopPrinterPolling()
      this._stopAllPollTimers()      // 页数轮询随页面隐藏停止，show 时按需恢复
      this._cancelAllPendingPageAnalyses()   // 页面隐藏（切后台/关闭小程序）→ 取消未确认文件的页数分析，避免本地白下载
      this._stopBreathingGlow()      // 无障碍打印呼吸光晕定时器随页面隐藏停止
      // 重置入场动画类为隐藏态，确保下次 show 时框架首帧不可见，避免闪烁
      // pageExit 控制退出动画，pageSlide 控制入场/静止态，互不冲突
      this.setData({ pageSlide: 'page-init', pageExit: '' })
    },
  },
  methods: {
    // 安卓物理返回键 / 右滑手势：收掉最上层弹层；弹层都收完了就把返回交回页面栈（与 App 的 finish() 同口径）
    onBackGuardLeave() {
      return backGuard.leave(this, BACK_LAYERS)
    },
    // 返回键专用：只收起「设备未授权」弹窗，**不跳**「我」页
    // （onAccessDeniedConfirm 会 switchTab，那是点按钮的口径，不是按返回的口径）
    onBackCloseAccessDenied() {
      this.setData({ showAccessDeniedModal: false, modalClosing: false })
    },
    // 由 tabBar 调用：退出动画 → 回调中切换页面
    // 弹窗打开时：播放关闭动画 → 关闭弹窗 + 切换 tab（一气呵成）
    animateExit(direction) {
      if (this.data.showPageCountWarning || this.data.showSuccessModal || this.data.showAccessDeniedModal) {
        this.setData({ modalClosing: true })
        wx.setStorageSync('_tabFrom', 0)
        wx.setStorageSync('_tabTo', 1)
        const app = getApp()
        const bg = app.globalData.isDarkMode ? '#1C1C1E' : '#F2F2F7'
        wx.setBackgroundColor({ backgroundColor: bg, backgroundColorTop: bg, backgroundColorBottom: bg })
        const wasSuccess = this.data.showSuccessModal
        setTimeout(() => {
          const patch = {
            showPageCountWarning: false,
            showSuccessModal: false,
            showAccessDeniedModal: false,
            modalClosing: false
          }
          if (wasSuccess) {
            patch.selectedFiles = []
            patch.badgeCount = 0
            patch.scrollPadHeight = 0
            // 列表清空 ⇒ 集合/多选状态一并复位（否则底部操作条会挂在空列表上）
            patch.bundleMode = false
            patch.bundlePicked = {}
            patch.bundlePickCount = 0
            patch.bundleCollapsed = {}
            // 订单发起后清空备注（与 onCloseModal 对齐：走 tabBar 离开也要复位）
            patch.remark = ''
            patch.remarkBoxHeight = 120
            this._contentEst = 0
          }
          this.setData(patch)
          if (wasSuccess) {
            try {
              const tabBar = this.getTabBar && this.getTabBar()
              if (tabBar) tabBar.setData({ hideBorder: false })
            } catch (e) { /* 兼容低版本 */ }
            this._stopAllUploadTimers()
            this._stopAllPollTimers()
            this._stopBreathingGlow()
          }
          wx.switchTab({ url: '/pages/me/me' })
        }, 200)
        return false
      }
      this.setData({ pageExit: direction === 'left' ? 'page-exit-left' : 'page-exit-right' })
      return true
    },

    _startPrinterPolling() {
      this._stopPrinterPolling()
      // 桩环境/老版本 utils/request 没导出调度器时安静跳过（真机永远有；见 utils/request.js）
      if (typeof createPollScheduler !== 'function') return
      // S1-09：改成**自调度**轮询（上一轮三个请求都落定后才排下一轮），失败按 1.5× 指数
      // 退避、上限 5 分钟，成功即恢复到 30s 基线。旧写法 setInterval(30s) 不管上一轮是否
      // 回来 —— 弱网（请求 12s 超时）时会叠着跑、越积越多。30s 基线也保留（Nginx hn_api
      // 限流 60r/m + burst 150，一轮 3 个请求）。
      if (!this._printerPoll) {
        // immediate:false —— show() 里已经同步拉过一次，不必刚加载完立刻再发同一轮
        this._printerPoll = createPollScheduler((done) => this._pollPrinterOnce(done), 30000,
          { immediate: false })
      }
      this._printerPoll.start()
    },
    _stopPrinterPolling() {
      // 兼容旧字段：老代码/热重载可能只留 _printerPollTimer
      if (this._printerPoll) {
        this._printerPoll.stop()
      }
      if (this._printerPollTimer) {
        clearInterval(this._printerPollTimer)
        this._printerPollTimer = null
      }
    },
    // 一轮 = 3 个请求（打印机状态 / 可接单设备 / 定价），全部落定后才算这一轮结束；
    // 任一失败 → 让调度器退避（否则弱网里会以固定 30s 死磕）。
    _pollPrinterOnce(done) {
      let remaining = 3
      let failed = false
      const fin = (ok) => {
        if (ok === false) failed = true
        remaining -= 1
        if (remaining <= 0) done(!failed)
      }
      this.loadPrinterStatus(fin)
      this.loadClaimingDevices(fin)
      // 借轮询顺带刷新定价（单双面/首页/派送/加急），保证与服务器 pricing.json 一致
      this.loadPricing(fin)
      // 2026-10-26（用户现场）：全局保留期是会被管理员随时改的（9天→7天），常驻「文件保留」
      // 那一行的文案必须跟着刷新 —— 旧写法只在本页首次加载时取一次，改完设置要等重进页面。
      // 不参与本轮成败计数：这个接口偶发失败不该让状态/设备/定价的轮询一起退避。
      this.loadRetentionOptions()
    },
    // ==================== 文件保留与隐私（S2-08 / 2026-10-26 改为一次性告知）====================

    // 从 storage 恢复「是否已同意」「保留期偏好」；首次使用（从未同意）自动弹一次告知。
    // 只问一次：同意后永久记住，之后启动不再出现，也**不再每单重新勾选**。
    _loadPrivacyPrefs() {
      let agreed = false
      try { agreed = !!wx.getStorageSync(PRIVACY_AGREE_KEY) } catch (e) {}
      let hours = 0
      try {
        const raw = wx.getStorageSync(PRIVACY_RETENTION_KEY)
        if (raw === -1 || raw === 0) hours = Number(raw)
        else if (raw === '-1' || raw === '0') hours = Number(raw)
      } catch (e) {}
      this.setData({
        privacyAgreed: agreed,
        retentionHours: hours,
        retentionEntryText: this._retentionEntryText(hours, this.data.serverRetentionLabel),
      })
      if (!agreed) this.setData({ privacySheetVisible: true, privacySheetClosing: false })
    },

    // 常驻那一行的文案：「立即删除」/「遵从服务器管理（7天后自动删除）」
    _retentionEntryText(hours, serverLabel) {
      if (Number(hours) === -1) return '立即删除'
      const label = serverLabel || this.data.serverRetentionLabel || ''
      return label ? ('遵从服务器管理（' + label + '）') : '遵从服务器管理'
    },

    onOpenPrivacySheet() {
      this.setData({ privacySheetVisible: true, privacySheetClosing: false })
    },

    onClosePrivacySheet() {
      if (this.data.privacySheetClosing) return
      this.setData({ privacySheetClosing: true })
      setTimeout(() => this.setData({ privacySheetVisible: false, privacySheetClosing: false }), 200)
    },

    // 首次（且仅首次）确认：写 storage，之后永久记住（清缓存/换机才会重问）
    onAgreePrivacy() {
      try { wx.setStorageSync(PRIVACY_AGREE_KEY, true) } catch (e) {}
      this.setData({ privacyAgreed: true })
      this.onClosePrivacySheet()
    },

    _retentionLabel(hours) {
      const h = Number(hours) || 0
      if (h < 0) return '立即删除'
      if (h === 0) return '遵从服务器管理'
      if (h < 24) return h + ' 小时'
      if (h % 24 === 0) return (h / 24) + ' 天'
      return h + ' 小时'
    },

    _serverRetentionLabel(hours) {
      const h = Math.max(0, Number(hours) || 0)
      if (h === 0) return '不自动删除'
      if (h % 24 === 0) return (h / 24) + '天后自动删除'
      return h + '小时后自动删除'
    },

    // 保留模式固定为两种；服务器当前设置从 /api/retention_config 动态读取后展示。
    // 2026-10-26（用户现场）：管理员会随时改全局保留期（9天→7天），而本页不是每次都会重新进入
    // ⇒ 由 `_pollPrinterOnce` 每轮（30s 基线）顺带刷新；仅在值真的变了才 setData（避免无谓重绘）。
    loadRetentionOptions(done) {
      request({
        url: CONFIG.BASE_URL + '/api/retention_config',
        method: 'GET',
        success: (res) => {
          const d = (res && res.data) || {}
          if (res.statusCode !== 200 || !d.success) { if (done) done(false); return }
          const maxH = Number(d.max_retention_hours) || 168
          const serverH = Number(d.server_retention_hours)
          const srv = Number.isFinite(serverH) ? Math.max(0, serverH) : 168
          const label = this._serverRetentionLabel(srv)
          const choices = [{ hours: -1, label: '立即删除' },
                           { hours: 0, label: '遵从服务器管理' }]
          const has = choices.some(c => c.hours === this.data.retentionHours)
          const hours = has ? this.data.retentionHours : 0
          const entry = this._retentionEntryText(hours, label)
          const patch = {}
          if (JSON.stringify(choices) !== JSON.stringify(this.data.retentionChoices)) patch.retentionChoices = choices
          if (maxH !== this.data.retentionMaxHours) patch.retentionMaxHours = maxH
          if (srv !== this.data.serverRetentionHours) patch.serverRetentionHours = srv
          if (label !== this.data.serverRetentionLabel) patch.serverRetentionLabel = label
          if (!has) patch.retentionHours = 0
          if (entry !== this.data.retentionEntryText) patch.retentionEntryText = entry
          if (Object.keys(patch).length) this.setData(patch)
          if (done) done(true)
        },
        fail: () => { if (done) done(false) },
      })
    },

    // 保留期改动立即持久化（下次启动沿用），并刷新常驻那一行的文案
    onSelectRetention(e) {
      const h = Number(e.currentTarget.dataset.hours) || 0
      if (h !== -1 && h !== 0) return
      try { wx.setStorageSync(PRIVACY_RETENTION_KEY, h) } catch (e) {}
      this.setData({
        retentionHours: h,
        retentionEntryText: this._retentionEntryText(h, this.data.serverRetentionLabel),
      })
    },

    onOpenPrivacyNotice() {
      this.setData({ showPrivacyNotice: true, privacyNoticeClosing: false })
    },

    onClosePrivacyNotice() {
      if (this.data.privacyNoticeClosing) return
      this.setData({ privacyNoticeClosing: true })
      setTimeout(() => this.setData({ showPrivacyNotice: false, privacyNoticeClosing: false }), 200)
    },

    // ==================== 微信登录 ====================

    doLogin() {
      wx.login({
        success: (res) => {
          if (!res.code) {
            console.error('wx.login 未返回 code')
            return
          }
          request({
            url: CONFIG.BASE_URL + '/api/login',
            method: 'POST',
            header: { 'content-type': 'application/json' },
            data: { code: res.code },
            success: (loginRes) => {
              if (loginRes.statusCode === 200 && loginRes.data.success) {
                const token = loginRes.data.token
                const openid = loginRes.data.openid
                wx.setStorageSync('token', token)
                wx.setStorageSync('openid', openid)
                const app = getApp()
                app.globalData.token = token
                app.globalData.openid = openid
                // S2-09（DS-22/MB-05）：不再打印 openid —— 小程序包可被反编译，
                // openid 是跨设备稳定、不可重置的用户标识，日志随包下发即产品数据。
                console.log('[doLogin] 登录成功')
                this.loadUserRole()
              } else {
                console.error('[doLogin] 登录失败:', loginRes.statusCode, loginRes.data)
              }
            },
            fail: (err) => {
              console.error('[doLogin] 登录请求失败:', err)
            }
          })
        },
        fail: (err) => {
          console.error('wx.login 调用失败:', err)
        }
      })
    },

    doLoginAndRetry(retryCallback) {
      wx.login({
        success: (res) => {
          if (!res.code) {
            wx.showToast({ title: '重新登录失败', icon: 'none' })
            return
          }
          request({
            url: CONFIG.BASE_URL + '/api/login',
            method: 'POST',
            header: { 'content-type': 'application/json' },
            data: { code: res.code },
            success: (loginRes) => {
              if (loginRes.statusCode === 200 && loginRes.data.success) {
                wx.setStorageSync('token', loginRes.data.token)
                wx.setStorageSync('openid', loginRes.data.openid)
                retryCallback()
              } else {
                console.error('[doLoginAndRetry] 登录失败:', loginRes.statusCode, loginRes.data)
                wx.showToast({ title: '重新登录失败', icon: 'none' })
              }
            },
            fail: (err) => {
              console.error('[doLoginAndRetry] 网络请求失败:', err)
              wx.showToast({ title: '网络错误', icon: 'none' })
            }
          })
        }
      })
    },

    // ==================== 角色检查 ====================

    loadUserRole() {
      const token = wx.getStorageSync('token')
      if (!token) return
      request({
        url: CONFIG.BASE_URL + '/api/me',
        method: 'GET',
        header: { 'Authorization': 'Bearer ' + token },
        success: (res) => {
          if (res.statusCode === 200 && res.data && res.data.success) {
            const role = res.data.role || 'guest'
            const wasCoverOn = this.data.coverPage
            const updates = { userRole: role }
            // 普通用户强制选中附加服务"打印首页"（不允许关闭）
            if (role === 'user') {
              updates.coverPage = true
              if (!wasCoverOn) {
                // 与 onToggleCoverPage 开启时一致：价格标签淡入
                updates.coverPriceVisible = true
                updates.coverPriceEntering = true
                updates.coverPriceExiting = false
              }
            }
            this.setData(updates)
            wx.setStorageSync('userRole', role)
            if (role === 'user' && !wasCoverOn) {
              setTimeout(() => this.setData({ coverPriceEntering: false }), 350)
            }
            // 从服务端同步主题偏好（跨设备一致）
            const app = getApp()
            app.syncThemeFromServer(res.data.theme_mode)
          } else {
            console.error('[index.loadUserRole] 服务器返回异常:', res.statusCode, res.data)
          }
        },
        fail: (err) => {
          console.error('[index.loadUserRole] 网络请求失败:', err)
        }
      })
    },

    onAccessDeniedConfirm() {
      if (this.data.modalClosing) return
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showAccessDeniedModal: false, modalClosing: false })
        wx.switchTab({ url: '/pages/me/me' })
      }, 200)
    },

    // ==================== WXS 滚动引擎（视图层直驱，0 setData） ====================

    _initScrollEngine() {
      this._scrollerH = 0
      this._contentH = 0
      this._contentEst = 0   // 估算累积高度，兜底微信容器上限
      this._fileListPx = 0   // 文件列表累计占用高度（有界滚动框，达到上限后不再增长）
      this._maxY = 0

      this._measureTimer = null  // 去抖测量句柄

      // 底部额外滚动留白（提交按钮与 tabBar 顶边之间的小间隙）
      this._bottomPad = 20
      // 悬浮 tabBar 遮挡高度：bottom 12rpx + 高度 110rpx（见 custom-tab-bar/index.wxss）+ 底部安全区。
      // 滚动范围计算时显式加上它，保证滚到底时提交按钮不被 tabBar 遮住。
      const _wi = wx.getWindowInfo()
      const _safeBottom = _wi && _wi.safeArea ? Math.max(0, _wi.windowHeight - _wi.safeArea.bottom) : 0
      this._tabOverlayPx = Math.round((12 + 110) * ((_wi.windowWidth || 375) / 750)) + _safeBottom

      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(), 400)
      setTimeout(() => this._scheduleMeasure(), 800)
    },

    _destroyScrollEngine() {
      if (this._measureTimer) {
        clearTimeout(this._measureTimer)
        this._measureTimer = null
      }
    },

    // 去抖测量：内容变化后延迟刷新滚动边界
    // delay 可选，默认 100ms；动画后调用可传 400+ 确保 DOM 已稳定
    _scheduleMeasure(delay) {
      if (this._measureTimer) clearTimeout(this._measureTimer)
      this._measureTimer = setTimeout(() => {
        this._measureTimer = null
        this._measure()
      }, delay || 100)
    },

    // 推送滚动边界给 WXS 引擎（change:prop 观察器，低频同步，不逐帧走 setData）
    _pushScrollConfig() {
      const files = this.data.selectedFiles || []
      let sumRpx = 0
      files.forEach((f, i) => {
        // 折叠集合里被隐藏的成员（bundleHidden）既不算高度也不算间距
        sumRpx += (f.bundleHidden ? 0 : _fileCardHeightRpx(f) + (i > 0 ? FILE_CARD_GAP_RPX : 0))
      })
      const { windowWidth } = wx.getWindowInfo()
      const contentPx = Math.round(sumRpx * ((windowWidth || 375) / 750))
      this._fileListContentPx = contentPx   // 卡片高度常量累加（只作诊断/调试用）
      // rev 自增：scrollConfig 的其余字段相同时（比如切 tab 回来 maxY 没变），
      // change:prop 观察器不会触发 —— 而"内联 transform 与 state.y 失同步"要靠
      // onConfig 里的那次 applyRender 收敛。带一个恒变的 rev 保证每次推送都被消费。
      this._scrollRev = (this._scrollRev || 0) + 1
      this.setData({
        scrollConfig: {
          rev: this._scrollRev,
          minY: 0,
          maxY: Math.round(this._maxY || 0),
          scrollerH: this._scrollerH || 0,
          contentH: this._contentH || 0,
          // 底部留白（px）：WXS 现在会用「真实内容高 - 真实视口高 + padPx」自己算 maxY
          // （内容随异步数据/图片/列表补间变化时，快照式的 maxY 会过期 → 底端多一块空白
          //  或最后一段滚不到）。这里显式下发，避免 WXS 反推。
          // （|| 0：_pushScrollConfig 若早于 _initScrollEngine 被调用，别把 NaN 推下去）
          padPx: (this._bottomPad || 0) + (this._tabOverlayPx || 0),
          // 内层文件列表选择器（WXS 直驱；每次推送都带上，保证视图层始终知道内层框在哪）
          nestedSel: '.file-list-scroll',
          nestedTrackSel: '.file-list-track',
          // 恒带上复位版本号：只有版本变了 WXS 才把轨道 transform 归零（其余推送不动内层位置）
          nestedReset: this._fileListResetRev || 0,
        },
      })
    },

    // 内层文件列表轨道复位（translateY → 0）。列表清空/换单后必须复位的理由见 scrollConfig 注释：
    // 轨道偏移由视图层直写内联样式持有，逻辑层清空 selectedFiles 时它不会自己归零，
    // 下一批卡片就按旧偏移画在框外 → 看上去是「一大块空白」。
    _resetFileListTrack() {
      this._fileListResetRev = (this._fileListResetRev || 0) + 1
      this._pushScrollConfig()
    },

    // WXS 分桶回调（每 100px 一次），供回顶按钮等阈值类 UI 使用；本页暂不消费
    onWxsScroll() {},

    // logo 解码完成：`mode="widthFix"` 在图片没解码前高度是 0（冷启动/首次进页面常见），
    // 首测会把整块页头漏掉 ⇒ 滚动范围少一截。解码事件一来立刻补测。
    onLogoLoad() {
      this._scheduleMeasure(60)
      setTimeout(() => this._scheduleMeasure(240), 240)
    },

    // 圆点清除计时器（badge 状态已在上层 setData 中同帧设置，这里只负责定时清除）
    _scheduleBadgeClear(entering) {
      if (this._badgeTimer) clearTimeout(this._badgeTimer)
      this._prevFileCount = (this._prevFileCount || 0) + 1
      this._badgeTimer = setTimeout(() => {
        this.setData({ badgeEntering: false, badgeBouncing: false })
      }, entering ? 450 : 400)  // 入场:400ms动画+50ms / 弹跳:350ms动画+50ms (延迟已在外部)
    },

    // 圆点退场动画（末文件删除时先播动画再移除）
    _triggerBadgeExit() {
      if (this._badgeTimer) clearTimeout(this._badgeTimer)
      this._prevFileCount = 0
      this.setData({ badgeExiting: true, badgeEntering: false, badgeBouncing: false })
      this._triggerBtnPulse()  // 1→0: 按钮文字从「添加文件」→「选择打印文件」
      this._badgeTimer = setTimeout(() => {
        this.setData({ badgeExiting: false })
      }, 650)  // 必须撑到卡片 splice 之后（600ms），否则 forwards 填充失效导致闪现
    },

    // 添加按钮脉冲动画：文字切换时（选择打印文件 ↔ 添加文件）轻微按压回弹
    _triggerBtnPulse() {
      if (this._btnPulseTimer) clearTimeout(this._btnPulseTimer)
      this.setData({ btnPulse: true })
      this._btnPulseTimer = setTimeout(() => {
        this.setData({ btnPulse: false })
      }, 450)  // 动画 0.45s
    },

    _measure() {
      const q = this.createSelectorQuery()
      q.select('.scroller').boundingClientRect()
      q.select('.scroll-content').boundingClientRect()
      q.exec((res) => {
        if (!res || !res[0] || !res[1]) return
        const vp = res[0].height || 0
        const ch = res[1].height || 0
        // 隐藏页/首帧渲染会量到 vp=0 或 ch=0：照收会让 maxY 多出一整屏（滚到底大块空白），
        // 也会把 scrollerH 写坏。量不到就保持上一次的可信值，等下一次测量。
        if (!(vp > 100) || !(ch > 0)) return
        this._scrollerH = vp
        // 实测优先（2026-10-25）：之前是 Math.max(ch, _contentEst)，估算只涨不跌时
        // 滚动范围会恒偏大 —— 现场表现为「滚到底还剩一大块空白」。_contentEst 只作兜底
        // （量不到高度时用），量到就以实测为准；同时把它同步成实测值，别让它带着旧增量。
        if (ch > 0) this._contentEst = ch
        this._contentH = ch > 0 ? ch : this._contentEst
        this._maxY = Math.max(0, this._contentH - vp + this._bottomPad + this._tabOverlayPx)
        this._pushScrollConfig()
      })
    },

    // "打印文件"卡片高度补间动画：随文件添加/删除平滑展开/收起
    // （原生 enhanced scroll-view 的 height 样式不支持 CSS 过渡，用 JS 逐帧驱动 setData）
    _animateFileListHeight(targetHeight, duration) {
      if (this._fileListTween) {
        clearTimeout(this._fileListTween)
        this._fileListTween = null
      }
      const startHeight = this.data.fileListHeight || 0
      const diff = targetHeight - startHeight
      if (Math.abs(diff) < 1) {
        this.setData({ fileListHeight: targetHeight })
        return
      }
      const startTime = Date.now()
      const tick = () => {
        const elapsed = Date.now() - startTime
        const t = Math.min(1, elapsed / duration)
        const eased = 1 - Math.pow(1 - t, 3)   // easeOutCubic：先快后慢
        this.setData({ fileListHeight: Math.max(0, Math.round(startHeight + diff * eased)) })
        if (t < 1) {
          this._fileListTween = setTimeout(tick, 24)
        } else {
          this._fileListTween = null
        }
      }
      tick()
    },

    // 依据当前文件列表重算"打印文件"列表显式高度（动态卡片）。
    // 触发点：pageCount 确认/文本↔网格模式切换/singlePage 判定变化/范围行增删等。
    // 添加/删除/重印恢复路径已通过 _fileCardHeightRpx() 直接取到精确高度，无需额外调用。
    _recalcFileListHeight() {
      const { windowWidth, windowHeight } = wx.getWindowInfo()
      const rpxR = (windowWidth || 375) / 750
      const listCapPx = Math.round((windowHeight || 800) * 0.85)
      const files = this.data.selectedFiles || []
      let sumRpx = 0
      files.forEach((f, i) => {
        // 折叠集合里被隐藏的成员（bundleHidden）既不算高度也不算间距
        sumRpx += (f.bundleHidden ? 0 : _fileCardHeightRpx(f) + (i > 0 ? FILE_CARD_GAP_RPX : 0))
      })
      const target = Math.min(listCapPx, Math.round(sumRpx * rpxR))
      const prev = this._fileListPx || 0
      const delta = target - prev
      this._fileListPx = target
      // 滚动边界估算同步增减（收缩为负 delta），避免等待 _measure 前滚动范围残留偏大
      if (delta !== 0 && this._contentEst) this._contentEst = Math.max(0, this._contentEst + delta)
      this._animateFileListHeight(target, 350)
      this._scheduleMeasure(400)
    },

    // 探测工具（一次性）：临时注入 图片/网格/网格单选/文本/文本单选/单页Word/不支持格式 七张「完整」卡片
    // （fileId 已存在 → 控件/页数条全展开），实测各自精确高度输出到控制台，
    // 用于替换上方 FILE_CARD_HEIGHT_RPX 的硬编码值。
    // 调用：开发者工具控制台执行 getCurrentPages()[0]._probeCardHeights()
    _probeCardHeights() {
      const savedFiles = this.data.selectedFiles
      const savedH = this.data.fileListHeight
      const mk = (over) => Object.assign({
        name: '', size: 0, path: '', sizeDisplay: '1.0', fileId: 0,
        uploading: false, progress: 100, failed: false, copies: 1, pageRange: '',
        rangeLines: [{ value: '', error: '' }], duplex: 'on', imageOrientation: 'auto',
        entering: false, removing: false,
        excelWarning: false, unsupportedFormat: false, isImage: false, pageCount: 1,
        pageCountStatus: 'confirmed', singlePage: false,
      }, over)
      const probes = [
        mk({ name: '探测-图片.png', fileId: 990001, isImage: true, duplex: 'off', imageOrientation: 'landscape', pageCount: 1 }),
        // 页数已知 → 网格模式
        mk({ name: '探测-网格.docx', fileId: 990002, isImage: false, pageCount: 10, pageCountStatus: 'confirmed', copies: 3 }),
        mk({ name: '探测-网格单选.docx', fileId: 990005, isImage: false, pageCount: 10, pageCountStatus: 'confirmed', pageRange: '5', rangeLines: [{ value: '5', error: '' }, { value: '', error: '' }], copies: 3, singlePage: true }),
        // 页数未知 → 文本模式（警告+多行输入；仅测 1 行基准高，额外行由 RANGE_LINE_EXTRA_RPX 运行时累加）
        mk({ name: '探测-文本.docx', fileId: 990006, isImage: false, pageCount: 0, pageCountStatus: 'analyzing', copies: 3 }),
        mk({ name: '探测-文本单选.docx', fileId: 990007, isImage: false, pageCount: 0, pageCountStatus: 'analyzing', pageRange: '5', rangeLines: [{ value: '5', error: '' }], copies: 3, singlePage: true }),
        // 整份 1 页
        mk({ name: '探测-单页文档.docx', fileId: 990004, isImage: false, pageCount: 1, pageCountStatus: 'confirmed', duplex: 'off', copies: 3, singlePage: true }),
        // 「不支持格式」卡片（Excel 已支持，这里改用 PPT 作代表；key 仍叫 excel，与 measure_card_heights.mjs 对齐）
        mk({ name: '探测-CAD.dwg', fileId: 990003, isImage: false, excelWarning: true, pageCount: 0, pageCountStatus: '' }),
      ]
      // 临时撑开列表高度，确保 7 张卡片完整渲染（0 高度容器可能不产出布局）
      this.setData({ selectedFiles: probes, badgeCount: probes.length, fileListHeight: 1600 }, () => {
        setTimeout(() => {
          const q = this.createSelectorQuery()
          q.selectAll('.file-card').boundingClientRect()
          q.exec((res) => {
            const cards = (res && res[0]) || []
            const { windowWidth } = wx.getWindowInfo()
            const rpxRatio = (windowWidth || 375) / 750
            const keys = ['image', 'word-grid', 'word-grid-single', 'word-text', 'word-text-single', 'word-single', 'excel']
            const gapPx = +(FILE_CARD_GAP_RPX * rpxRatio).toFixed(1)
            const heights = {}
            let sumPx = 0
            cards.forEach((c, i) => {
              if (!c || !keys[i]) return
              const px = Math.round(c.height)
              const rpx = +(c.height / rpxRatio).toFixed(1)
              heights[keys[i]] = { px, rpx }
              sumPx += px + (i > 0 ? gapPx : 0)
            })
            console.log('[卡片高度探测] 原始(px)与换算(rpx):', JSON.stringify(heights, null, 2))
            console.log('[卡片高度探测] 7卡合计含间距:', sumPx, 'px，卡片间距:', gapPx, 'px')
            console.log('[卡片高度探测] 硬编码建议: FILE_CARD_HEIGHT_RPX =', JSON.stringify({
              image: heights.image && heights.image.rpx,
              'word-grid': heights['word-grid'] && heights['word-grid'].rpx,
              'word-grid-single': heights['word-grid-single'] && heights['word-grid-single'].rpx,
              'word-text': heights['word-text'] && heights['word-text'].rpx,
              'word-text-single': heights['word-text-single'] && heights['word-text-single'].rpx,
              'word-single': heights['word-single'] && heights['word-single'].rpx,
              excel: heights.excel && heights.excel.rpx,
            }))
            // 恢复原列表
            this.setData({ selectedFiles: savedFiles, badgeCount: savedFiles.length, fileListHeight: savedH })
          })
        }, 120)  // 等 setData 渲染稳定后再测量
      })
    },

    // 添加文件时立刻计算列表高度并更新滚动边界，无需等待 cardExpand 动画完成。
    // 高度按每文件类型实测常量累加（同步计算、零异步测量），上限仍锁定 85vh。
    _bumpForNewFile() {
      const { windowWidth, windowHeight } = wx.getWindowInfo()
      const rpxRatio = (windowWidth || 375) / 750
      // 文件列表是有界滚动框（显式高度驱动，上限 ≈ 85vh / 3~4 个卡片），但**不是原生
      // scroll-view**：内层 .file-list-track 由 utils/scroll.wxs 直驱 translateY，
      // 到边当帧把余量交给外层 .scroller。达到上限后新增文件只内部滚动、不再撑高页面。
      const listCapPx = Math.round((windowHeight || 800) * 0.85)
      const files = this.data.selectedFiles
      let sumRpx = 0
      files.forEach((f, i) => {
        // 折叠集合里被隐藏的成员（bundleHidden）既不算高度也不算间距
        sumRpx += (f.bundleHidden ? 0 : _fileCardHeightRpx(f) + (i > 0 ? FILE_CARD_GAP_RPX : 0))
      })
      if (!this._fileListPx) this._fileListPx = 0
      const prev = this._fileListPx
      this._fileListPx = Math.min(listCapPx, Math.round(sumRpx * rpxRatio))
      const delta = this._fileListPx - prev
      // 显式高度让 scroll-view 真正裁剪溢出卡片并内部滚动（仅 max-height 在微信中不可靠，会画到按钮上）。
      // 高度变化走补间动画，"打印文件"卡片随之平滑展开。
      this._animateFileListHeight(Math.max(0, this._fileListPx), 350)

      if (!this._scrollerH) {
        this._measure()
        this._scheduleMeasure(200)
        return
      }
      if (!this._contentEst) this._contentEst = this._contentH
      if (delta > 0) this._contentEst += delta
      this._maxY = Math.max(0, this._contentEst - this._scrollerH + this._bottomPad + this._tabOverlayPx)
      // 垫片置 0：容器自带底部 padding 且文件列表为有界滚动，不再触及微信高度上限。
      // 之前设成 _contentEst（整份估算高）会在容器外加高近一屏，造成底部大量空白。
      this.setData({ scrollPadHeight: 0 })
      this._pushScrollConfig()
    },

    // ==================== 多文件操作 ====================

    onChooseFile() {
      // 访客拦截：需先兑换许可密钥再选择文件
      if (this.data.userRole === 'guest') {
        wx.showToast({ title: '请先兑换许可密钥后再选择文件', icon: 'none', duration: 2000 })
        return
      }
      // 文件数上限：最多 20 个
      if (this.data.selectedFiles.length >= 20) {
        wx.showToast({ title: '最多 20 个文件', icon: 'none', duration: 2000 })
        return
      }
      this._choosingFile = true
      const remaining = 20 - this.data.selectedFiles.length
      wx.chooseMessageFile({
        count: remaining,
        type: 'all',
        complete: () => { this._choosingFile = false },
        success: (res) => {
          const picked = (res.tempFiles || []).slice(0, remaining)
          if (!picked.length) return
          const imageExts = ['.jpg', '.jpeg', '.png', '.bmp', '.gif', '.webp', '.tiff', '.tif']
          // 不支持自动打印的类型（可添加显示，但无法打印，需联系管理员）：CAD/DWG/DXF
          // 2026-11-15：Excel（.xls/.xlsx）转为**支持** —— 页数由本地打印工具用
          // Excel/WPS 表格（顾客上传的走 LibreOffice，S1-04）转换后回报；版式（纸张/
          // 缩放/页边距/打印区域）完全按工作簿自身的页面设置，与本地打印工具的默认口径一致。
          // 2026-12：演示文稿（.ppt/.pptx）转为**支持** —— 本地工具用 PowerPoint / WPS 演示
          // 导出（云端顾客文件走 LibreOffice，每页一张幻灯片），页数与打印同源。
          const unsupportedExts = ['.dwg', '.dxf']
          // 可打印的支持格式（html/htm 已移除）
          const supportedExts = ['.pdf', '.doc', '.docx', '.wps', '.rtf', '.xls', '.xlsx', '.et',
            '.ppt', '.pptx', '.txt', '.csv', '.md',
            '.jpg', '.jpeg', '.png', '.bmp', '.gif', '.webp', '.tiff', '.tif']
          let oversizeCount = 0
          let unknownCount = 0
          const accepted = []
          picked.forEach((file) => {
            const name = file.name || ''
            const ext = name.slice(name.lastIndexOf('.')).toLowerCase()
            // 50MB 上限预检（size 单位为字节）
            if ((Number(file.size) || 0) > 50 * 1024 * 1024) { oversizeCount++; return }
            const isImage = imageExts.includes(ext)
            const isUnsupported = unsupportedExts.includes(ext)
            // 未知格式直接排除（不支持格式可添加显示，提交时自动跳过）
            if (!supportedExts.includes(ext) && !isUnsupported) { unknownCount++; return }
            accepted.push({ file, name, ext, isImage, isUnsupported })
          })
          if (oversizeCount > 0 || unknownCount > 0) {
            const parts = []
            if (oversizeCount > 0) parts.push(oversizeCount + ' 个超过 50MB')
            if (unknownCount > 0) parts.push(unknownCount + ' 个格式不支持')
            wx.showToast({ title: '已跳过 ' + parts.join('、'), icon: 'none', duration: 2000 })
          }
          if (!accepted.length) return
          const baseIndex = this.data.selectedFiles.length
          const patches = { badgeExiting: false }
          const uploads = []
          accepted.forEach((item, i) => {
            const file = item.file
            const sizeKB = Number(file.size) || 0
            const fileIndex = baseIndex + i
            const newFile = {
              _uid: this._nextFileUid(),   // 稳定身份：异步回调按它反查下标，不用闭包里的旧索引
              name: item.name,
              size: file.size,
              path: file.path,
              sizeDisplay: (sizeKB / 1024).toFixed(1),
              fileId: null,
              uploading: true,
              queued: false,      // true = 在队列里等前一条传完（wxml 显示「等待上传…」）
              progress: 0,
              failed: false,
              copies: 1,
              pageRange: '',                        // 提交用，由 rangeLines 合并得出
              rangeLines: [{value: '', error: ''}],  // 多行输入，对齐本地工具 RangeListWidget
              duplex: item.isImage ? 'off' : 'on',  // 图片单页渲染，无双面概念 → 固定单面
              imageOrientation: 'auto',   // 图片打印方向: auto=自动 / landscape=横向 / portrait=竖向
              // Markdown 转换引擎（仅 .md 显示引擎行；默认 auto，按当前接单设备能力可选）
              isMd: item.ext === '.md',
              mdEngine: 'auto',
              colorMode: 'grayscale',
              collate: true,
              pagesPerSheet: 1,
              nupEligible: NUP_ALLOWED_EXTS.indexOf((item.ext || '').replace(/^\./, '').toLowerCase()) !== -1,
              previewReady: false,        // .md 本地打印工具是否已回传排版渲染图
              previewPages: 0,            // .md 可翻的渲染图页数（/api/file_page 的 preview_pages）
              entering: true,
              removing: false,
              excelWarning: item.isUnsupported,   // 不支持自动打印的类型（CAD/DWG/DXF）
              unsupportedFormat: false,   // 未知格式已在选择时拦截，不会到达此处
              isImage: item.isImage,
              pageCount: 0,
              pageCountStatus: '',  // '' | 'analyzing' | 'confirmed' — 页数分析进度
              singlePage: false,    // 有效选择恰好 1 页 → 模式行隐藏、提交强制单面
              // 范围输入的真实焦点状态（页数返回时要先失焦，见 _blurRangeInputs）：
              rangeFocusLine: -1,   // 正在聚焦的行号（-1=无）→ 驱动 <input focus>
              rangeEditing: false,  // 焦点确实落在本文件的范围输入区（只由 bindblur 清）
              // 契约（hn_simplex_blank_contract.md）两个每文件配置项：
              excludeBlankTail: true,    // 自动检测末尾空白页并排除（默认开）→ 提交 blank_tail_exclude: 1
              simplexEnabled: false,     // 封面单独打印开关
              simplexLines: [{value: '', error: ''}],  // 单面页多行输入（与 rangeLines 同构）
              simplexFocusLine: -1,
              simplexEditing: false,     // 焦点落在单面页输入区
              simplexPages: '',          // 提交用合并结果（勾选且合法才有值）
            }
            patches['selectedFiles[' + fileIndex + ']'] = newFile
            uploads.push({ fileUid: newFile._uid, path: file.path })
          })
          this.setData(patches)
          // 新增文件后统一重算集合/排序标记（新文件没有 bundleId；orderRow 依文件总数变化）
          this.setData({ selectedFiles: this._recomputeBundles(this.data.selectedFiles) })
          // 圆点动画和计数统一延迟 0.25s，与卡片入场同步
          const isFirstFile = baseIndex === 0
          if (this._badgeCountTimer) clearTimeout(this._badgeCountTimer)
          this._badgeCountTimer = setTimeout(() => {
            this.setData({
              badgeCount: baseIndex + accepted.length,
              badgeEntering: isFirstFile,
              badgeBouncing: !isFirstFile
            })
            this._scheduleBadgeClear(isFirstFile)
          }, 250)
          if (isFirstFile) this._triggerBtnPulse()
          // 入场动画延迟 0.25s（等待微信文件选择器关闭）+ 动画 0.5s
          // 按 uid 清除（不能按索引：期间可能删过文件、索引已前移 → 会漏清导致卡片永久带
          // card-entering，之后任何一次列表重排都会重播入场动画）
          uploads.forEach((u) => {
            setTimeout(() => {
              const idx = this._fileIndexByUid(u.fileUid)
              if (idx >= 0) {
                this.setData({ ['selectedFiles[' + idx + '].entering']: false })
              }
            }, 800)  // 250ms delay + 500ms animation + 50ms buffer
          })
          // 多文件一次重算列表高度（补间 350ms），内部同步扩展滚动边界估算
          this._recalcFileListHeight()
          this._scheduleMeasure(400)
          setTimeout(() => this._scheduleMeasure(850), 850)  // 动画完成后修正为精确值
          uploads.forEach((u) => this.startFileUpload(u.fileUid, u.path))
        },
        fail: (err) => {
          console.log('选择文件失败', err)
        }
      })
    },

    onRemoveFile(e) {
      const index = e.currentTarget.dataset.index
      // 计时器/轮询以文件 uid 为键（不再随索引重映射）→ 删除前按该文件的 uid 精确停掉
      const removed = this.data.selectedFiles[index]
      const removedUid = this._fileUid(removed)
      this.stopFileUploadTimer(removedUid)
      this._stopPageCountPoll(removedUid)
      // 删除已上传但页数未确认的文件 → 取消本地页数分析（避免白下载）
      if (removed && removed.fileId && !(removed.pageCount > 0)) {
        this._cancelPageAnalysis([removed.fileId])
      }
      const isLastFile = this.data.selectedFiles.length === 1
      const newCount = this.data.selectedFiles.length - 1

      // 最后一个文件 → 圆点先播退场动画
      if (isLastFile) {
        this._triggerBadgeExit()
      } else {
        // 非末文件：圆点弹跳 + 计数统一延迟 0.25s
        if (this._badgeCountTimer) clearTimeout(this._badgeCountTimer)
        this._badgeCountTimer = setTimeout(() => {
          this.setData({
            badgeCount: newCount,
            badgeBouncing: true,
            badgeExiting: false,
            badgeEntering: false
          })
          this._scheduleBadgeClear(false)
        }, 250)
      }

      // 触发 cardRemove 动画（0.55s 单段：淡出+收起），完成后移除
      this.setData({ ['selectedFiles[' + index + '].removing']: true })
      // 收起动画：随卡片折叠同步平滑缩短"打印文件"卡片
      // 目标 = min(上限, 其余卡片按类型实测高之和)：达到上限后删除文件时，
      // 只要剩余内容仍占满/超出上限，外部高度就不应下降（避免容器矮于内容、截断剩余卡片）
      const { windowWidth: rw, windowHeight: rh } = wx.getWindowInfo()
      const rpxR = (rw || 375) / 750
      const remCapPx = Math.round((rh || 800) * 0.85)
      let remSumRpx = 0
      let remCount = 0
      this.data.selectedFiles.forEach((f, i) => {
        if (i === index || f.bundleHidden) return
        remSumRpx += _fileCardHeightRpx(f) + (remCount > 0 ? FILE_CARD_GAP_RPX : 0)
        remCount++
      })
      const remTarget = Math.min(remCapPx, Math.round(remSumRpx * rpxR))
      this._animateFileListHeight(remTarget, 500)
      setTimeout(() => {
        const raw = this.data.selectedFiles.slice()
        // 按 uid 现算下标再删：600ms 删除动画期间用户可能已经点了上移/下移/置顶（数组重排），
        // 闭包里的旧 index 会指向别的文件（删错人）。uid 已找不到 = 它已经被删掉，直接收工。
        const liveIndex = raw.findIndex((f) => f._uid === removedUid)
        if (liveIndex < 0) return
        raw.splice(liveIndex, 1)
        // 计时器/轮询键是文件 uid（与下标无关），删除元素后**无需重映射** ——
        // 旧实现按索引 remap 只修了一半：setData 回调路径仍用闭包里的旧索引，
        // 于是「上传中删除前面的文件」会把 B 的结果写进 C 的卡片。现按 uid 定位，天然免疫。
        // 集合自洽：成员删到只剩 1 个由 _recomputeBundles 自动解散（清 bundleId，label 不复用）；
        // 同时把该文件的勾选记录摘掉，避免「已选 N 个」把已删除文件算进去。
        const picked = Object.assign({}, this.data.bundlePicked)
        delete picked[removedUid]
        const files = this._recomputeBundles(raw)
        const { windowWidth: ww, windowHeight: wh } = wx.getWindowInfo()
        const rpxR = (ww || 375) / 750
        // 外部高度 = min(上限, 剩余卡片按类型实测高之和)：与 _bumpForNewFile 同规则，重算而非递减。
        // 达到上限后删除文件时，剩余内容仍占满上限则高度保持不变，仅在低于上限时收敛到内容高
        const listCapPx = Math.round((wh || 800) * 0.85)
        let sumRpx = 0
        files.forEach((f, i) => {
          // 折叠集合里被隐藏的成员（bundleHidden）既不算高度也不算间距
          sumRpx += (f.bundleHidden ? 0 : _fileCardHeightRpx(f) + (i > 0 ? FILE_CARD_GAP_RPX : 0))
        })
        if (!this._fileListPx) this._fileListPx = 0
        const prev = this._fileListPx
        this._fileListPx = Math.min(listCapPx, Math.round(sumRpx * rpxR))
        const delta = this._fileListPx - prev
        this._contentEst = Math.max(0, this._contentEst + delta)
        this.setData({
          selectedFiles: files,
          badgeCount: files.length,
          scrollPadHeight: 0,
          bundlePicked: picked,
          bundlePickCount: Object.keys(picked).length,
          // 文件不足 2 个时多选捆绑模式没有意义，顺手退出（底部操作条随之消失）
          bundleMode: files.length > 1 ? this.data.bundleMode : false,
        })
        // 高度随删除收敛到最新 _fileListPx（快速连删时以此为准做最终校正）
        this._animateFileListHeight(Math.max(0, this._fileListPx), 250)
        if (!isLastFile) {
          this._prevFileCount = files.length
        }
        // 高度收敛补间（250ms）结束后再测量，保证滚动边界精确
        this._scheduleMeasure(300)
      }, 600)  // cardRemove 动画 0.55s + 50ms buffer
    },

    // 重印恢复：把 storage 中的 files 重建为 selectedFiles（file_id 已存在的跳过上传，份数/页码/双面全部回填）
    _restoreReprintFiles(reprintInfo) {
      const imageExts = ['.jpg', '.jpeg', '.png', '.bmp', '.gif', '.webp', '.tiff', '.tif']
      const source = reprintInfo.files || []
      // 后端已存 sort_index（用户在小程序里的排序/捆绑顺序）：重印时按它恢复原顺序。
      // 老订单（没存 sort_index）保持后端返回顺序，不强行重排。
      if (source.some(f => f.sort_index !== undefined && f.sort_index !== null && f.sort_index !== '')) {
        source.sort((a, b) => (Number(a.sort_index) || 0) - (Number(b.sort_index) || 0))
      }
      const files = source.map((f) => {
        const name = f.file_name || '未知文件'
        const ext = name.slice(name.lastIndexOf('.')).toLowerCase()
        const isImage = imageExts.indexOf(ext) !== -1
        const isMd = ext === '.md'
        const pageRange = f.page_range || ''
        const hasFileId = !!f.file_id
        const file = {
          _uid: this._nextFileUid(),   // 稳定身份（重印恢复路径同样按 uid 定位轮询/上传）
          name: name,
          size: Number(f.size) || 0,
          path: '',
          sizeDisplay: f.size ? (Number(f.size) / 1024).toFixed(1) : '',
          fileId: hasFileId ? f.file_id : null,
          uploading: false,
          progress: hasFileId ? 100 : 0,
          failed: !hasFileId,   // 无 file_id 无法补传，标记失败让用户移除
          copies: Math.min(Math.max(Number(f.copies) || 1, 1), 99),
          pageRange: pageRange,
          rangeLines: pageRange
            ? pageRange.split(',').filter(l => (l || '').trim()).map(v => ({ value: v.trim(), error: '' }))
            : [{ value: '', error: '' }],
          duplex: isImage ? 'off' : (f.duplex || 'on'),
          imageOrientation: isImage ? (f.image_orientation || 'auto') : 'auto',
          // Markdown：恢复订单里存的引擎（旧单空串/auto 一律 auto）；预览就绪状态等轮询回填
          isMd: isMd,
          mdEngine: isMd ? _mdEngineOf({ mdEngine: f.md_engine }) : 'auto',
          colorMode: _normalizeColorMode(f.color_mode),
          collate: f.collate === false || Number(f.collate) === 0 ? false : true,
          pagesPerSheet: NUP_ALLOWED_EXTS.indexOf((ext || '').replace(/^\./, '').toLowerCase()) !== -1
            ? _normalizePagesPerSheet(f.pages_per_sheet) : 1,
          nupEligible: NUP_ALLOWED_EXTS.indexOf((ext || '').replace(/^\./, '').toLowerCase()) !== -1,
          previewReady: false,
          previewPages: 0,
          entering: true,
          removing: false,
          excelWarning: ['.dwg', '.dxf'].indexOf(ext) !== -1,  // 与添加路径一致（Excel/PPT 已支持）
          unsupportedFormat: false,
          isImage: isImage,
          pageCount: Number(f.page_count) || 0,
          pageCountStatus: hasFileId ? (Number(f.page_count) > 0 ? 'confirmed' : 'analyzing') : '',
          singlePage: false,
          rangeFocusLine: -1,
          rangeEditing: false,
          // 契约两个每文件配置项：重印恢复时同样回填（后端回显 simplex_pages / blank_tail_exclude）
          excludeBlankTail: !!(Number(f.blank_tail_exclude) || 0),
          simplexEnabled: !!(f.simplex_pages || '').trim(),
          simplexLines: (f.simplex_pages || '').trim()
            ? f.simplex_pages.split(',').filter(l => (l || '').trim()).map(v => ({ value: v.trim(), error: '' }))
            : [{ value: '', error: '' }],
          simplexFocusLine: -1,
          simplexEditing: false,
          simplexPages: (f.simplex_pages || '').trim(),
          // 捆绑集合（后端已存库 bundle_id/bundle_label）：先原样回填，再由 _recomputeBundles 统一算标记
          bundleId: f.bundle_id || '',
          bundleLabel: f.bundle_label || '',
        }
        file.singlePage = this._computeSinglePage(file)   // 有效选择恰好 1 页 → 模式行隐藏
        // 生效单面时单面页无意义（契约 §1）：与提交口径保持一致
        if (file.duplex !== 'on' || file.isImage || file.pageCount === 1) {
          file.simplexEnabled = false
          file.simplexPages = ''
        }
        return file
      })
      // 集合/排序标记统一重算；label 编号续上（解绑/自动解散都不复用编号，这里只把计数器推高）
      const restored = this._recomputeBundles(files)
      restored.forEach((f) => {
        const n = parseInt(String(f.bundleLabel || '').replace(/[^0-9]/g, ''), 10)
        if (n > (this._bundleSeq || 0)) this._bundleSeq = n
      })
      this.setData({
        selectedFiles: restored,
        badgeCount: restored.length,
        duplex: reprintInfo.duplex || 'on',
        scrollPadHeight: 0,
      })
      // 恢复文件列表显式高度：按每文件类型实测高累加（与 _bumpForNewFile 同规则）
      const { windowWidth, windowHeight } = wx.getWindowInfo()
      const rpxRatio = (windowWidth || 375) / 750
      const listCapPx = Math.round((windowHeight || 800) * 0.85)
      let sumRpx = 0
      restored.forEach((f, i) => {
        // 折叠集合里被隐藏的成员（bundleHidden）既不算高度也不算间距
        sumRpx += (f.bundleHidden ? 0 : _fileCardHeightRpx(f) + (i > 0 ? FILE_CARD_GAP_RPX : 0))
      })
      this._fileListPx = Math.min(listCapPx, Math.round(sumRpx * rpxRatio))
      this.setData({ fileListHeight: Math.max(0, this._fileListPx) })
      // 页数未知的文件重新启动页数轮询（按 uid 起，删除/挪位后自动失效）
      restored.forEach((f) => {
        if (f.fileId && !f.isImage && (!(f.pageCount > 0) || (_isMdFile(f) && !f.previewReady))) {
          this._startPageCountPoll(this._fileUid(f), f.fileId)
        }
      })
      // 入场动画播完按 uid 清除（此前恢复路径从不清 entering：卡片永久带 card-entering，
      // 之后删除任一卡片、节点重排时会重播入场动画）
      restored.forEach((f) => {
        const uid = this._fileUid(f)
        setTimeout(() => {
          const idx = this._fileIndexByUid(uid)
          if (idx >= 0) this.setData({ ['selectedFiles[' + idx + '].entering']: false })
        }, 800)
      })
      this._scheduleMeasure(400)
      setTimeout(() => this._scheduleMeasure(850), 850)
    },

    // ==================== 按钮排序 / 捆绑集合（2026-12-01）====================
    /* 数据口径与不变量：
       · 每个文件可带 `bundleId` / `bundleLabel`；同一集合的成员在 selectedFiles 里**必须连续**。
       · 每张卡片的集合标记（bundleFirst / bundleCount / bundleHidden）与排序行标记
         （orderRow / orderUpDisabled / orderDownDisabled）一律由 `_recomputeBundles()` 统一计算。
         **任何改动 selectedFiles 的入口，末尾都要调它**，否则折叠高度、按钮灰化会和数据对不上。
       · 折叠只写 `bundleHidden`（WXSS display:none），不删元素、不用 wx:if —— data-index 永远是真实下标。
         折叠/展开/解绑/排序/进出多选模式之后都必须 `_recalcFileListHeight()`。
       · 排序移动的是「整块」：集合成员作为一个单元一起动，绝不允许把成员拆散。
       · 移动只重排数组里的同一批对象引用（不 map 出新对象），动画状态（entering/removing）不丢。 */

    /** 取 index 所在单元的连续区间：集合 = 整个集合，普通文件 = 自身。 */
    _fileBlockRange(files, index) {
      const f = files[index]
      if (!f) return { start: index, end: index }
      const bid = f.bundleId || ''
      if (!bid) return { start: index, end: index }
      let start = index
      while (start > 0 && (files[start - 1].bundleId || '') === bid) start--
      let end = index
      while (end < files.length - 1 && (files[end + 1].bundleId || '') === bid) end++
      return { start: start, end: end }
    },

    /** 统一重算集合/排序标记。返回**新数组**：这是唯一允许用 Object.assign({}, f, {...})
        给文件打标记的地方（_uid 与对象内容全部保留，动画状态不受影响）。 */
    _recomputeBundles(files) {
      const list = (files || []).slice()
      const showOrder = !this.data.bundleMode && list.length > 1
      const collapsed = this.data.bundleCollapsed || {}
      // 1) 按 bundleId 归组；2) 按「首次出现位置」把同组成员连续吐出来（正常路径已连续，这里是兜底）
      const groups = {}
      list.forEach((f) => {
        const bid = f.bundleId || ''
        if (!bid) return
        if (!groups[bid]) groups[bid] = []
        groups[bid].push(f)
      })
      const emitted = {}
      const ordered = []
      list.forEach((f) => {
        const bid = f.bundleId || ''
        if (!bid) { ordered.push(f); return }
        if (emitted[bid]) return
        emitted[bid] = true
        Array.prototype.push.apply(ordered, groups[bid])
      })
      // 3) 逐单元打标记（单元 = 一个集合 或 一个独立文件）
      const result = []
      let i = 0
      while (i < ordered.length) {
        const bid = ordered[i].bundleId || ''
        let end = i
        if (bid) {
          while (end + 1 < ordered.length && (ordered[end + 1].bundleId || '') === bid) end++
        }
        const count = end - i + 1
        // 成员只剩 1 个 → 自动解散（清标记；编号不复用，只往后加）
        const dissolve = !!bid && count < 2
        const collapsedHere = !!bid && !dissolve && !!collapsed[bid]
        for (let k = i; k <= end; k++) {
          const f = ordered[k]
          const patch = {
            bundleFirst: !!bid && !dissolve && k === i,
            bundleCount: (bid && !dissolve) ? count : 0,
            bundleHidden: !!bid && !dissolve && collapsedHere && k > i,
            orderRow: showOrder,
            orderUpDisabled: i === 0,
            orderDownDisabled: end === ordered.length - 1,
          }
          if (!bid || dissolve) {
            patch.bundleId = ''
            patch.bundleLabel = ''
          }
          result.push(Object.assign({}, f, patch))
        }
        i = end + 1
      }
      return result
    },

    /** 重算标记 → 落盘 → 重算列表高度（排序/折叠/解绑/进出多选模式的统一收口）。 */
    _applyBundleFlags(files) {
      const next = this._recomputeBundles(files || this.data.selectedFiles || [])
      this.setData({ selectedFiles: next })
      this._recalcFileListHeight()
      return next
    },

    onToggleBundleMode() {
      if (this.data.bundleMode) {
        this.onCancelBundle()
        return
      }
      if ((this.data.selectedFiles || []).length < 2) {
        wx.showToast({ title: '至少 2 个文件才能捆绑', icon: 'none', duration: 1800 })
        return
      }
      // 进入多选：排序行收起（orderRow 变 false，卡片高度随之变化）；
      // 同时把已折叠的集合全部展开 —— 否则被 bundleHidden 藏起来的成员根本点不到，
      // 而只能勾到集合头那一张，确认时又会把这个成员挑出去、把原集合拆成 1 个。
      this.setData({ bundleMode: true, bundlePicked: {}, bundlePickCount: 0, bundleCollapsed: {} })
      this._applyBundleFlags()
    },

    /** 多选模式下点卡片切换勾选（卡片根节点 bindtap；非多选模式这里直接 no-op）。 */
    onToggleBundlePick(e) {
      if (!this.data.bundleMode) return
      const index = Number(e.currentTarget.dataset.index)
      const f = (this.data.selectedFiles || [])[index]
      if (!f) return
      const uid = f._uid
      const picked = Object.assign({}, this.data.bundlePicked)
      if (picked[uid]) delete picked[uid]
      else picked[uid] = true
      this.setData({ bundlePicked: picked, bundlePickCount: Object.keys(picked).length })
    },

    onCancelBundle() {
      if (!this.data.bundleMode) return
      this.setData({ bundleMode: false, bundlePicked: {}, bundlePickCount: 0 })
      this._applyBundleFlags()
    },

    /** 把勾选的文件捆成一个集合：插到「被选中的最小下标」处，成员连续。 */
    onConfirmBundle() {
      if (!this.data.bundleMode) return
      const picked = this.data.bundlePicked || {}
      const uids = Object.keys(picked)
      if (uids.length < 2) {
        wx.showToast({ title: '至少选择 2 个文件', icon: 'none', duration: 1800 })
        return
      }
      const pickedSet = {}
      uids.forEach((u) => { pickedSet[u] = true })
      const files = (this.data.selectedFiles || []).slice()
      const chosen = []
      const rest = []
      let firstIndex = -1
      files.forEach((f, i) => {
        if (pickedSet[f._uid]) {
          chosen.push(f)
          if (firstIndex < 0) firstIndex = i
        } else {
          rest.push(f)
        }
      })
      if (chosen.length < 2) return
      // 插入点在 rest 里的位置 = 最小下标之前「未被选中」的个数
      let insertAt = 0
      for (let i = 0; i < firstIndex; i++) {
        if (!pickedSet[files[i]._uid]) insertAt++
      }
      // bundleId 只需会话内唯一；label 单调递增且**不复用**（用户可见编号）
      this._bundleUidSeq = (this._bundleUidSeq || 0) + 1
      const bundleId = 'b' + Date.now().toString(36) + this._bundleUidSeq
      this._bundleSeq = (this._bundleSeq || 0) + 1
      const bundleLabel = '集合 ' + this._bundleSeq
      chosen.forEach((f) => { f.bundleId = bundleId; f.bundleLabel = bundleLabel })
      const merged = rest.slice(0, insertAt).concat(chosen, rest.slice(insertAt))
      this.setData({ bundleMode: false, bundlePicked: {}, bundlePickCount: 0 })
      this._applyBundleFlags(merged)
    },

    /** 折叠/展开某个集合：只改 bundleCollapsed，标记由 _recomputeBundles 落到每个成员上。 */
    onToggleBundleCollapse(e) {
      const bundleId = e.currentTarget.dataset.bundle
      if (!bundleId) return
      const collapsed = Object.assign({}, this.data.bundleCollapsed)
      if (collapsed[bundleId]) delete collapsed[bundleId]
      else collapsed[bundleId] = true
      this.setData({ bundleCollapsed: collapsed })
      this._applyBundleFlags()
    },

    /** 解绑：清掉该集合所有成员的 bundleId/bundleLabel 并重算（label 编号不回收）。 */
    onUnbundle(e) {
      const bundleId = e.currentTarget.dataset.bundle
      if (!bundleId) return
      const files = (this.data.selectedFiles || []).slice()
      files.forEach((f) => {
        if ((f.bundleId || '') === bundleId) { f.bundleId = ''; f.bundleLabel = '' }
      })
      const collapsed = Object.assign({}, this.data.bundleCollapsed)
      delete collapsed[bundleId]
      this.setData({ bundleCollapsed: collapsed })
      this._applyBundleFlags(files)
    },

    onFileMoveUp(e) { this._moveFileBlock(e, -1) },

    onFileMoveDown(e) { this._moveFileBlock(e, 1) },

    onFileMoveTop(e) { this._moveFileBlock(e, 0) },

    /** 整块移动：dir = -1 上移一格 / 1 下移一格 / 0 置顶。集合整体移动，成员绝不拆散。 */
    _moveFileBlock(e, dir) {
      if (this.data.bundleMode) return
      const index = Number(e.currentTarget.dataset.index)
      const files = (this.data.selectedFiles || []).slice()
      const f = files[index]
      if (!f) return
      if (f.uploading) {
        wx.showToast({ title: '上传中的文件先别调顺序', icon: 'none', duration: 1800 })
        return
      }
      if (files.some((x) => x.removing)) {
        // 有卡片正在播删除动画（600ms 后按 uid 出栈）：这期间重排会让删除落点漂移，先别动
        wx.showToast({ title: '稍等，正在删除文件', icon: 'none', duration: 1200 })
        return
      }
      const block = this._fileBlockRange(files, index)
      const s = block.start
      const en = block.end
      if (dir === 0) {
        if (s === 0) return
        const out = files.slice(s, en + 1).concat(files.slice(0, s), files.slice(en + 1))
        this._applyFileOrder(out)
        return
      }
      if (dir < 0) {
        if (s === 0) return
        const prev = this._fileBlockRange(files, s - 1)
        const out = files.slice(0, prev.start)
          .concat(files.slice(s, en + 1), files.slice(prev.start, s), files.slice(en + 1))
        this._applyFileOrder(out)
        return
      }
      if (en === files.length - 1) return
      const next = this._fileBlockRange(files, en + 1)
      const out = files.slice(0, s)
        .concat(files.slice(next.start, next.end + 1), files.slice(s, en + 1), files.slice(next.end + 1))
      this._applyFileOrder(out)
    },

    /** 排序落盘：只重排同一批对象引用（不 map 新对象），再统一重算标记与列表高度。 */
    _applyFileOrder(files) {
      this._applyBundleFlags(files)
    },

    // ==================== 文件稳定身份（异步回调定位）====================
    /* P1（审计 2026-12）：上传/轮询的异步回调此前用**索引**写回 setData，
       而 onRemoveFile 会 splice 掉元素、其后元素全部前移 —— 「上传中删除前面的文件」
       会让 B 文件的上传结果（file_id/页数）写进 C 的 setData 路径，
       提交时文件名与 file_id 错配：打印的是另一个文件的内容、按另一个文件的页数计价。
       原有的 timer remap 只修了定时器一半（setData 路径仍用闭包旧索引），且漏了 restore 路径。
       现统一改为：每个文件携带稳定 `_uid`，异步回调**每次现算下标**，
       文件已不在列表中则丢弃结果；计时器也一律以 uid 为键（索引变动天然不影响）。 */

    /** 取（必要时惰性分配）文件对象的稳定 uid。 */
    _fileUid(f) {
      if (!f) return -1
      if (!f._uid) f._uid = this._nextFileUid()
      return f._uid
    },

    _nextFileUid() {
      this._fileUidSeq = (this._fileUidSeq || 0) + 1
      return this._fileUidSeq
    },

    /** 按 uid 现算当前下标；文件已删除返回 -1（此后一律丢弃迟到结果）。 */
    _fileIndexByUid(uid) {
      const files = this.data.selectedFiles || []
      for (let i = 0; i < files.length; i++) {
        if (files[i] && files[i]._uid === uid) return i
      }
      return -1
    },

    // ==================== 文件上传（每个文件独立进度条）====================
    // 上传并发上限 2（2026-12-08 弱网现场）：一次选 5 个 2.5~3.5 MB 的 Word 全部并发上传时，
    //   ① 每个文件只分到 1/5 的带宽 ⇒ 单个更容易跑满客户端超时（60s → 已放宽到 180s）；
    //   ② 5 条并发连接 + 页面轮询会顶到边缘的「每 IP 并发连接数」（limit_conn）。
    //   改成排队后同一时刻只有 2 条在传，总时长基本不变（带宽没变），单条成功率明显提高。

    /** 上传入口：入队 + 抽水。任何调用方（选文件、401 续登、卡片重试）都走这里。 */
    startFileUpload(fileUid, filePath) {
      if (!this._uploadQueue) this._uploadQueue = []
      if (!this._uploadQueue.some(function (j) { return j.fileUid === fileUid })) {
        this._uploadQueue.push({ fileUid: fileUid, filePath: filePath })
      }
      // 排队态先给出来：卡片刻度不动、文案是「等待上传…」，不会让人以为卡在 0%
      this._setUploadCardFlag(fileUid, { queued: true })
      this._pumpUploadQueue()
    },

    /** 抽水：在传数 < 上限时从队列取下一个；已删除的文件直接丢弃。 */
    _pumpUploadQueue() {
      if (!this._uploadQueue) this._uploadQueue = []
      if (typeof this._uploadActive !== 'number') this._uploadActive = 0
      while (this._uploadActive < UPLOAD_CONCURRENCY && this._uploadQueue.length) {
        const job = this._uploadQueue.shift()
        const idx = this._fileIndexByUid(job.fileUid)
        if (idx < 0) continue            // 排队期间被删掉 → 不必上传
        this._uploadActive += 1
        const release = () => {
          this._uploadActive = Math.max(0, this._uploadActive - 1)
          this._pumpUploadQueue()
        }
        this._uploadNow(job.fileUid, job.filePath, release)
      }
    },

    /** 按 uid 现算下标后写回卡片上的某个标记（文件已删除则什么都不做）。 */
    _setUploadCardFlag(fileUid, patch) {
      const i = this._fileIndexByUid(fileUid)
      if (i < 0) return
      const data = {}
      Object.keys(patch).forEach((k) => { data['selectedFiles[' + i + '].' + k] = patch[k] })
      this.setData(data)
    },

    /** 真正发一次上传。release 必须**恰好**调用一次（成功/失败/取消/异常都算）。 */
    _uploadNow(fileUid, filePath, release) {
      if (!this._uploadTimers) this._uploadTimers = {}
      const token = wx.getStorageSync('token') || ''
      // 让出名额只允许发生一次：stopFileUploadTimer 与 task.complete 都会来碰它
      let released = false
      const releaseOnce = () => {
        if (released) return
        released = true
        release()
      }
      this.stopFileUploadTimer(fileUid)
      this._setUploadCardFlag(fileUid, { queued: false })

      // 每次写回前现算下标（文件可能在 await/回调期间被删除或前后挪位）
      const keyFor = () => {
        const i = this._fileIndexByUid(fileUid)
        return i >= 0 ? 'selectedFiles[' + i + ']' : ''
      }
      // 先登记 entry（timer/task 后续填充），再启动进度条定时器，避免声明前引用（TDZ）
      this._uploadTimers[fileUid] = {
        realProgress: 0,
        timer: null,
        task: null,
        release: releaseOnce,
      }

      // 每 0.5s 把显示进度向真实进度推进
      this._uploadTimers[fileUid].timer = setInterval(() => {
        const entry = this._uploadTimers[fileUid]
        if (!entry || !entry.realProgress) return  // 上传已被取消
        const idx = this._fileIndexByUid(fileUid)
        if (idx < 0) { this.stopFileUploadTimer(fileUid); return }  // 文件已删除 → 自停
        const real = entry.realProgress
        const shown = this.data.selectedFiles[idx].progress
        if (shown >= real) return
        const next = shown + Math.max(1, (real - shown) * 0.5)
        this.setData({
          ['selectedFiles[' + idx + '].progress']: Math.round(Math.min(next, real))
        })
      }, 500)

      const task = wx.uploadFile({
        url: CONFIG.BASE_URL + '/api/upload',
        filePath: filePath,
        name: 'file',
        header: { 'Authorization': 'Bearer ' + token },
        // 上传单独给 180s（微信默认 60s 对几 MB 的 Word + 弱网不够用，见顶部 UPLOAD_TIMEOUT_MS）
        timeout: UPLOAD_TIMEOUT_MS,
        // 带上当前选中的接单设备：Word/md 上传后要由某台设备下载+转 PDF 才能数页，
        // 优先让用户选的那台做（它才是订单的接管设备）；为空/离线时后端退回订单目标/任一在线接单设备
        // S2-08：同时带上当前保留期选择（提交时还会以最终选择再定稿一次）
        formData: {
          target_client_id: this.data.selectedDeviceId || '',
          retention_hours: String(this.data.retentionHours || 0),
          // 2026-12：Markdown 初始引擎（默认 auto；上传后点卡片切换引擎时会再触发按引擎分析）
          md_engine: (() => {
            const fi = this._fileIndexByUid(fileUid)
            const ff = fi >= 0 ? this.data.selectedFiles[fi] : null
            return ff && _isMdFile(ff) ? _mdEngineOf(ff) : ''
          })(),
          // 2026-10-25：wx.uploadFile 的 multipart 文件名取自「临时路径的 basename」
          // （微信把它变成 tmp_<hex>.pdf），服务端 files.original_name 会因此存成无意义的
          // 临时名 ——「我 → 我的文件」里看到的全是 tmp_xxx 就是这个原因。
          // 这里把顾客真正选中的文件名一起带上（服务端 prefer，校验不过才退回临时名）。
          file_name: (() => {
            const i = this._fileIndexByUid(fileUid)
            return i >= 0 ? (this.data.selectedFiles[i].name || '') : ''
          })(),
        },
        success: (uploadRes) => {
          const entry = this._uploadTimers[fileUid]
          if (!entry || entry.cancelled) return  // 上传已被取消
          // 文件已被删除 → 结果整份丢弃（绝不落到别的文件卡片上）
          if (this._fileIndexByUid(fileUid) < 0) {
            this.stopFileUploadTimer(fileUid)
            return
          }
          if (uploadRes.statusCode === 401) {
            this.stopFileUploadTimer(fileUid)
            this.setData({ [keyFor() + '.uploading']: false })
            this.doLoginAndRetry(() => {
              if (this._fileIndexByUid(fileUid) < 0) return
              this.setData({
                [keyFor() + '.uploading']: true,
                [keyFor() + '.progress']: 0,
                [keyFor() + '.fileId']: null,
                [keyFor() + '.failed']: false,
              })
              this.startFileUpload(fileUid, filePath)
            })
            return
          }

          let fileId = null
          let pageCount = 0
          let errMsg = ''
          try {
            const data = JSON.parse(uploadRes.data)
            fileId = data.file_id || data.id
            pageCount = data.page_count || 0
            if (!fileId) {
              errMsg = data.message || '上传失败'
            }
          } catch (e) {
            // 非 JSON 响应 — nginx 413 / 429 / 502 等（限流页是 nginx 自己出的 HTML）
            const body = String(uploadRes.data || '')
            if (uploadRes.statusCode === 413 || body.includes('413') || body.includes('Entity Too Large')) {
              errMsg = '文件过大，请压缩后再试'
            } else if (uploadRes.statusCode === 429) {
              // nginx limit_conn / limit_req（每 IP 并发或频率）→ 点卡片上的「重试」即可
              errMsg = '上传太频繁，请等几秒再重试'
            } else if (uploadRes.statusCode >= 500) {
              errMsg = '服务器错误，请稍后重试'
            } else {
              console.error('上传返回解析失败:', e, body.slice(0, 200))
              errMsg = '上传失败'
            }
          }

          if (!fileId) {
            this.stopFileUploadTimer(fileUid)
            this.setData({ [keyFor() + '.uploading']: false, [keyFor() + '.failed']: true })
            wx.showToast({ title: errMsg, icon: 'none', duration: 2500 })
            return
          }

          const currentIndex = this._fileIndexByUid(fileUid)
          if (currentIndex < 0) { this.stopFileUploadTimer(fileUid); return }  // 兜底：已删除
          const key = 'selectedFiles[' + currentIndex + ']'
          console.log('文件上传成功，返回 ID:', fileId, '页数:', pageCount, 'uid:', fileUid, 'index:', currentIndex)
          this._uploadTimers[fileUid].realProgress = 100
          this.stopFileUploadTimer(fileUid)
          // 图片固定 1 页，覆盖后端返回值（确保一致性）
          const file = this.data.selectedFiles[currentIndex]
          if (file && file.isImage) pageCount = 1

          // 判断页数状态：PDF 等后端能数页的直接确认，doc/docx/xls/xlsx 进入分析中（等设备回报）
          let pageCountStatus = ''
          if (!file || !file.isImage) {
            pageCountStatus = pageCount > 0 ? 'confirmed' : 'analyzing'
          }
          // 页数已知 → 范围输入区要收起让位给页数选择器：若用户正停在输入框里（控件区在上传中
          // 就已渲染，PDF 完全可能在打字期间上传完成），先失焦再收，见 _blurRangeInputs
          const blurPatch = pageCountStatus === 'confirmed' ? this._blurRangeInputs(currentIndex) : null
          this.setData(Object.assign({
            [key + '.uploading']: false,
            [key + '.progress']: 100,
            [key + '.fileId']: fileId,
            [key + '.failed']: false,
            [key + '.pageCount']: pageCount,
            [key + '.pageCountStatus']: pageCountStatus,
          }, blurPatch || {}))
          // 页数确认(PDF) → 文本↔网格模式可能切换、整份1页卡片收缩 → 同步 singlePage + 重算列表高度
          if (file && !file.isImage) {
            this._refreshSinglePage(currentIndex)
          }
          // 页数未知时启动轮询（等待本地打印工具分析回报）；.md 即使页数已知也要等渲染预览就绪
          if (file && !file.isImage && (pageCount <= 0 || (_isMdFile(file) && !file.previewReady))) {
            this._startPageCountPoll(fileUid, fileId)
          }
          // DOM 从"上传中+进度条"切换为"已上传+份数+打印范围"，需更长延迟等渲染稳定
          this._scheduleMeasure(200)
          setTimeout(() => this._scheduleMeasure(450), 450)
        },
        fail: (err) => {
          const entry2 = this._uploadTimers[fileUid]
          if (entry2 && entry2.cancelled) return  // 上传已被取消（abort 也会触发 fail）
          console.error('文件上传失败:', err)
          this.stopFileUploadTimer(fileUid)
          if (this._fileIndexByUid(fileUid) < 0) return  // 已删除 → 不写任何卡片
          this.setData({ [keyFor() + '.uploading']: false, [keyFor() + '.failed']: true })
          this._scheduleMeasure()
          // 超时与普通网络错误分开说：前者要人知道是"网络太慢"、过会儿重试还有救
          const timedOut = /timeout/i.test(String((err && err.errMsg) || ''))
          wx.showToast({
            title: timedOut ? '上传超时（网络较慢），请重试' : '文件上传失败',
            icon: 'none',
            duration: timedOut ? 2800 : 2000,
          })
        },
        // 兜底让出并发名额：成功/失败/abort 都会走到这里（success 里已让过的靠 releaseOnce 幂等挡住）
        complete: () => { releaseOnce() },
      })

      // 看门狗：万一某条任务既不 success 也不 fail（平台不认 180s 超时/回调丢失），4 分钟后
      // 也让出名额，否则整条队列会被一条僵尸任务永久卡在"等待上传…"。releaseOnce 幂等，
      // 正常结束时这条只是空转一次。
      setTimeout(releaseOnce, UPLOAD_TIMEOUT_MS + 60000)

      task.onProgressUpdate((res) => {
        if (typeof res.progress === 'number' && this._uploadTimers[fileUid]) {
          this._uploadTimers[fileUid].realProgress = res.progress
        }
      })
      this._uploadTimers[fileUid].task = task
    },

    // 上传失败卡片"重试"：重置状态后重新上传
    onRetryUpload(e) {
      const index = e.currentTarget.dataset.index
      const file = this.data.selectedFiles[index]
      if (!file || file.uploading) return
      if (!file.path) {
        wx.showToast({ title: '文件路径已失效，请重新选择', icon: 'none' })
        return
      }
      this.setData({
        ['selectedFiles[' + index + '].uploading']: true,
        ['selectedFiles[' + index + '].progress']: 0,
        ['selectedFiles[' + index + '].fileId']: null,
        ['selectedFiles[' + index + '].failed']: false,
      })
      this.startFileUpload(this._fileUid(file), file.path)
    },

    stopFileUploadTimer(fileUid) {
      const entry = this._uploadTimers && this._uploadTimers[fileUid]
      if (!entry) return
      entry.cancelled = true
      if (entry.timer) {
        clearInterval(entry.timer)
        entry.timer = null
      }
      if (entry.task) {
        try { entry.task.abort() } catch (e) { /* ok */ }
        entry.task = null
      }
      // 让出并发名额（releaseOnce 幂等：成功/失败路径里已经让过的话这里是空操作）
      if (entry.release) {
        const release = entry.release
        entry.release = null
        try { release() } catch (e) { /* ok */ }
      }
    },

    _stopAllUploadTimers() {
      if (this._uploadQueue) this._uploadQueue.length = 0   // 待上传的一并作废（否则抽水会继续拉）
      if (!this._uploadTimers) return
      // 键是文件 uid（数字），直接用，勿再 Number() 转型丢失语义
      Object.keys(this._uploadTimers).forEach((k) => {
        this.stopFileUploadTimer(Number(k))
      })
      this._uploadActive = 0   // 迟到的 release 走 Math.max(0, …) 兜底，不会变负
    },

    _stopAllPollTimers() {
      if (!this._pollTimers) return
      Object.keys(this._pollTimers).forEach((k) => {
        this._stopPageCountPoll(Number(k))
      })
    },

    // 取消指定文件的页数分析（删除文件 / 页面隐藏 / 销毁时调用，尽力而为）
    _cancelPageAnalysis(fileIds) {
      const ids = (fileIds || []).filter(id => id)
      if (!ids.length) return
      const token = wx.getStorageSync('token') || ''
      request({
        url: CONFIG.BASE_URL + '/api/cancel_page_analysis',
        method: 'POST',
        header: { 'Authorization': 'Bearer ' + token, 'content-type': 'application/json' },
        data: { file_ids: ids },
        fail: () => { /* 取消是尽力而为，失败不影响主流程 */ }
      })
    },

    // 收集列表中所有"已上传但页数未确认"的文件并取消其分析（关闭小程序/删除文件时避免本地白下载）
    _cancelAllPendingPageAnalyses() {
      const ids = (this.data.selectedFiles || [])
        .filter(f => f && f.fileId && !(f.pageCount > 0))
        .map(f => f.fileId)
      if (ids.length) this._cancelPageAnalysis(ids)
    },

    // 页面重新可见时恢复页数轮询（仅对已上传且仍缺页数的文件）
    _restartPageCountPolls() {
      const files = this.data.selectedFiles || []
      files.forEach((f) => {
        if (f && f.fileId && !f.isImage && !f.excelWarning && !f.unsupportedFormat &&
            (!(f.pageCount > 0) || (_isMdFile(f) && !f.previewReady))) {
          this._startPageCountPoll(this._fileUid(f), f.fileId)
        }
      })
    },

    // ==================== 页数轮询（等待本地打印工具分析）====================

    _MAX_POLL_ATTEMPTS: 60,   // 60 次 × 2s = 最多轮询 120 秒（在线/离线均计数，避免离线时无限轮询）

    _startPageCountPoll(fileUid, fileId) {
      this._stopPageCountPoll(fileUid)
      if (!fileId) return
      let attempts = 0

      // 现算下标：轮询期间文件可能被删除或前后挪位 → 一律按 uid 定位，
      // 文件已不在列表（或已被重新上传、fileId 已变）就停轮询并丢弃结果。
      const locate = () => {
        const i = this._fileIndexByUid(fileUid)
        if (i < 0) return -1
        const f = this.data.selectedFiles[i]
        return (f && f.fileId === fileId) ? i : -1
      }

      const poll = () => {
        const token = wx.getStorageSync('token') || ''
        // 每次轮询都带上当前选中的接单设备：由它做页数分析（用户中途换设备也能跟上）
        const prefer = this.data.selectedDeviceId || ''
        const curIdx = locate()
        if (curIdx < 0) { this._stopPageCountPoll(fileUid); return }
        const curFile = this.data.selectedFiles[curIdx]
        const isMd = _isMdFile(curFile)
        const mdEngine = isMd ? _mdEngineOf(curFile) : ''
        // 2026-12：Markdown 按引擎分析页数/回传渲染图 → 请求带 md_engine（后端按引擎维度回报）
        let url = CONFIG.BASE_URL + '/api/file_page/' + fileId
        const qs = []
        if (isMd) qs.push('md_engine=' + encodeURIComponent(mdEngine))
        if (prefer) qs.push('target_client_id=' + encodeURIComponent(prefer))
        if (qs.length) url += '?' + qs.join('&')
        request({
          url: url,
          method: 'GET',
          header: { 'Authorization': 'Bearer ' + token },
          success: (res) => {
            const fileIndex = locate()
            if (fileIndex < 0) { this._stopPageCountPoll(fileUid); return }
            if (res.statusCode === 200 && res.data && res.data.success) {
              const fileNow = this.data.selectedFiles[fileIndex]
              if (!fileNow || fileNow.fileId !== fileId) return
              // 已切引擎：旧引擎的迟到回报丢弃（不能覆盖新引擎的页数/预览）
              if (isMd && _mdEngineOf(fileNow) !== mdEngine) return
              const pc = res.data.page_count || 0
              const verified = res.data.verified || false
              // 2026-12：解析 preview_ready / preview_pages 写回 .md 文件（其它类型恒 false/0，不写）
              const previewReady = res.data.preview_ready === true
              const previewPages = Math.max(0, Number(res.data.preview_pages) || 0)
              if (isMd) {
                const pPatch = {}
                const pPrefix = 'selectedFiles[' + fileIndex + '].'
                if (fileNow.previewReady !== previewReady) pPatch[pPrefix + 'previewReady'] = previewReady
                if ((Number(fileNow.previewPages) || 0) !== previewPages) pPatch[pPrefix + 'previewPages'] = previewPages
                if (Object.keys(pPatch).length) this.setData(pPatch)
                // 预览层正看这个文件：收到 preview_ready 后在回调里自动从骨架切真图
                this._syncPreviewModalForMd(fileIndex)
              }
              if (pc > 0 && verified) {
                // 页数已验证，更新文件数据并重新校验已有的页码范围
                const files = this.data.selectedFiles
                if (files[fileIndex] && files[fileIndex].fileId === fileId &&
                    (files[fileIndex].pageCount !== pc || files[fileIndex].pageCountStatus !== 'confirmed')) {
                  const patch = {
                    ['selectedFiles[' + fileIndex + '].pageCount']: pc,
                    ['selectedFiles[' + fileIndex + '].pageCountStatus']: 'confirmed',
                  }
                  // 页数一到，范围输入区就该收起、让位给页数选择器。若用户正停在输入框里
                  // （"转换期间点了范围编辑框、正在输入"），必须先失焦再收 —— 微信 <input>
                  // 在 focus 时是原生组件，不收焦点就收起的话它会留在原地压住摘要按钮。
                  // 见 _blurRangeInputs 与 index.wxml 里 rangeEditing 那段注释。
                  const blurPatch = this._blurRangeInputs(fileIndex)
                  if (blurPatch) Object.assign(patch, blurPatch)
                  if (pc === 1) {
                    // 单页固定单面 + 范围行隐藏 → 清空历史范围输入，避免残留错误/旧页码
                    patch['selectedFiles[' + fileIndex + '].duplex'] = 'off'
                    patch['selectedFiles[' + fileIndex + '].rangeLines'] = [{ value: '', error: '' }]
                    patch['selectedFiles[' + fileIndex + '].pageRange'] = ''
                    patch['selectedFiles[' + fileIndex + '].rangeEditing'] = false
                  }
                  this.setData(patch)
                  // _normalizeAndValidateRangeLines 末尾会 _refreshSinglePage → 单页判定/文本↔网格切换均重算列表高度
                  this._normalizeAndValidateRangeLines(fileIndex)
                }
                // 提交后才返回的页数 → 同步进提交结果快照：成功弹窗里的「复制价格」
                // 取的就是它（否则页数永远停在提交时刻的估算值，价格无效）
                this._applyPageCountToOrder(fileId, pc)
                // .md：页数先确认、渲染图还没就绪（preview_ready=false）→ 继续轮询等真图
                if (isMd && !previewReady) {
                  attempts++
                  if (attempts >= this._MAX_POLL_ATTEMPTS) {
                    this._stopPageCountPoll(fileUid)
                    console.log('页数轮询超时: uid=' + fileUid)
                  }
                  return
                }
                this._stopPageCountPoll(fileUid)
                console.log('页数轮询成功: uid=' + fileUid + ', pages=' + pc)
                return
              }
              // 页数未验证 → 检查打印机是否在线
              const printerOnline = res.data.printer_online || false
              const files = this.data.selectedFiles
              if (files[fileIndex] && files[fileIndex].fileId === fileId) {
                const currentStatus = files[fileIndex].pageCountStatus
                // v4.4：doc/docx 需要本地打印工具分析页数 → 离线时才提示黄色警告；
                // PDF 等后端可直接数页的类型保持「等待中」，后端未返回时正常等待即可。
                // 2026-11-15：表格（xls/xlsx）与 Word 同类（设备端转换才能出页数），一并进这条判据。
                // 2026-12：Markdown 同理（只能由本地打印工具转出真实页数与渲染图）→ 纳入离线判定。
                const fname = files[fileIndex].name || ''
                const fext = fname.indexOf('.') >= 0 ? fname.split('.').pop().toLowerCase() : ''
                const needLocal = fext === 'doc' || fext === 'docx' || fext === 'xls' || fext === 'xlsx'
                  || fext === 'ppt' || fext === 'pptx'
                  || fext === 'wps' || fext === 'et' || fext === 'rtf'
                  || fext === 'md' || fext === 'markdown' || fext === 'mdown' || fext === 'mkd'
                if (!printerOnline && needLocal) {
                  // 打印机离线 → 显示黄色警告；离线同样计数，避免无限轮询
                  if (currentStatus !== 'offline') {
                    this.setData({
                      ['selectedFiles[' + fileIndex + '].pageCountStatus']: 'offline',
                    })
                  }
                } else {
                  // 打印机在线（或文件不依赖本地分析）→ 显示等待中
                  if (currentStatus !== 'analyzing') {
                    this.setData({
                      ['selectedFiles[' + fileIndex + '].pageCountStatus']: 'analyzing',
                    })
                  }
                }
                attempts++
                if (attempts >= this._MAX_POLL_ATTEMPTS) {
                  this._stopPageCountPoll(fileUid)
                  console.log('页数轮询超时: uid=' + fileUid)
                }
              }
            }
          },
          fail: () => {
            // 网络错误 → 继续轮询
          }
        })
      }

      // 立即发第一次，之后每 5 秒一次（原 2s 过于频繁，多个未验证文件会触发 Nginx 限流）
      poll()
      this._pollTimers[fileUid] = setInterval(poll, 5000)
    },

    _stopPageCountPoll(fileUid) {
      if (this._pollTimers && this._pollTimers[fileUid]) {
        clearInterval(this._pollTimers[fileUid])
        delete this._pollTimers[fileUid]
      }
    },

    // ==================== 每文件份数操作 ====================

    onFileCopiesMinus(e) {
      const index = e.currentTarget.dataset.index
      const file = this.data.selectedFiles[index]
      if (!file || file.excelWarning || file.unsupportedFormat) return
      const v = file.copies
      if (v > 1) {
        this.setData({ ['selectedFiles[' + index + '].copies']: v - 1 })
        if (v === 2) this._recalcFileListHeight()
      }
    },

    onFileCopiesPlus(e) {
      const index = e.currentTarget.dataset.index
      const file = this.data.selectedFiles[index]
      if (!file || file.excelWarning || file.unsupportedFormat) return
      const v = file.copies
      if (v < 99) {
        this.setData({ ['selectedFiles[' + index + '].copies']: v + 1 })
        if (v === 1) this._recalcFileListHeight()
      }
    },

    onFileCopiesChange(e) {
      const index = e.currentTarget.dataset.index
      const file = this.data.selectedFiles[index]
      if (!file || file.excelWarning || file.unsupportedFormat) return
      const prevMulti = file.copies > 1
      const v = parseInt(e.detail.value, 10)
      const next = isNaN(v) || v < 1 ? 1 : v > 99 ? 99 : v
      this.setData({
        ['selectedFiles[' + index + '].copies']: next
      })
      if (prevMulti !== (next > 1)) this._recalcFileListHeight()
    },

    onFileColorMode(e) {
      const index = e.currentTarget.dataset.index
      const val = _normalizeColorMode(e.currentTarget.dataset.value)
      const file = this.data.selectedFiles[index]
      if (!file || file.excelWarning || file.unsupportedFormat) return
      if (file.colorMode === val) return
      this.setData({ ['selectedFiles[' + index + '].colorMode']: val })
    },

    onFileCollate(e) {
      const index = e.currentTarget.dataset.index
      const raw = e.currentTarget.dataset.value
      const val = (raw === true || raw === 1 || raw === '1' || raw === 'true')
      const file = this.data.selectedFiles[index]
      if (!file || file.excelWarning || file.unsupportedFormat) return
      if ((file.collate !== false) === val) return
      this.setData({ ['selectedFiles[' + index + '].collate']: val })
    },

    onFilePagesPerSheet(e) {
      const index = e.currentTarget.dataset.index
      const val = _normalizePagesPerSheet(e.currentTarget.dataset.value)
      const file = this.data.selectedFiles[index]
      if (!file || !_nupApplies(file)) return
      if ((file.pagesPerSheet || 1) === val) return
      const patch = { ['selectedFiles[' + index + '].pagesPerSheet']: val }
      if (val > 1) {
        patch['selectedFiles[' + index + '].simplexEnabled'] = false
        patch['selectedFiles[' + index + '].simplexPages'] = ''
        patch['selectedFiles[' + index + '].simplexEditing'] = false
      }
      this.setData(patch, () => {
        this._refreshSinglePage(index)
      })
    },

    // ---- 页码范围 — 多行输入（对齐本地工具 RangeListWidget）----

    _parseSingleRange(text, total) {
      // 匹配 gui.py RangeListWidget._parse_range
      // 2026-10 审查 🔴-1：迭代前先收窄区间再建集合（原先无上限 → 内存爆）。
      //   total > 0：收窄到 [1, total]；越界时塞哨兵 total+1，保住下游
      //              `Math.max(...pages) > maxPages` 的「超出总页数」判据。
      //   total == 0（页数未知）：按 RANGE_SPAN_CAP 截断，只防内存炸弹。
      text = (text || '').trim()
      if (!text) return null
      if (text.indexOf('-') !== -1) {
        const parts = text.split('-')
        if (parts.length !== 2) return null
        const start = parseInt(parts[0], 10)
        const end = parseInt(parts[1], 10)
        if (isNaN(start) || isNaN(end)) return null
        if (start >= 1 && start < end) {
          const pages = new Set()
          const t = total || 0
          const hi = t > 0 ? Math.min(end, t) : Math.min(end, start + RANGE_SPAN_CAP - 1)
          for (let p = start; p <= hi; p++) pages.add(p)
          if (t > 0 && end > t) pages.add(t + 1)   // 越界哨兵
          return pages
        }
        return null
      } else {
        const v = parseInt(text, 10)
        if (isNaN(v) || v < 1) return null
        return new Set([v])
      }
    },

    onRangeLineInput(e) {
      const fileIndex = e.currentTarget.dataset.fileIndex
      const lineIndex = e.currentTarget.dataset.lineIndex
      const value = e.detail.value || ''
      const file = this.data.selectedFiles[fileIndex]
      if (!file || file.excelWarning || file.unsupportedFormat || file.isImage) return

      this.setData({
        ['selectedFiles[' + fileIndex + '].rangeLines[' + lineIndex + '].value']: value,
        ['selectedFiles[' + fileIndex + '].rangeLines[' + lineIndex + '].error']: '',
      })

      // 如果在最后一行输入了内容，自动追加新空行（带弹出动画 + 列表延伸）
      const lines = this.data.selectedFiles[fileIndex].rangeLines
      if (lineIndex === lines.length - 1 && value.trim()) {
        const newLines = lines.concat([{ value: '', error: '', entering: true }])
        this.setData({ ['selectedFiles[' + fileIndex + '].rangeLines']: newLines })
        // 新增范围行 → 卡片/列表高度延伸（每行增量已计入 _fileCardHeightRpx）
        this._recalcFileListHeight()
        this._scheduleMeasure(200)
        // 弹出动画播完清除 entering 标记，避免同一条目下次渲染重复动画
        setTimeout(() => {
          const f = this.data.selectedFiles[fileIndex]
          if (f && f.rangeLines && f.rangeLines.length === newLines.length) {
            this.setData({ ['selectedFiles[' + fileIndex + '].rangeLines[' + (newLines.length - 1) + '].entering']: false })
          }
        }, 350)
      }
    },

    // 记录范围输入的真实焦点（bindfocus）。两点用途：
    //  ① rangeFocusLine → 驱动 <input focus>，页数返回时靠它把焦点收回来（见 _blurRangeInputs）；
    //  ② rangeEditing → index.wxml 里"输入区 / 页数选择器互斥渲染"的闸门，
    //     **只由真正的 bindblur 清**（不在这里、也不在 _blurRangeInputs 里清）——
    //     万一失焦没生效，界面就停在输入态，绝不会出现"原生输入框压住选择器"。
    onRangeLineFocus(e) {
      const fileIndex = e.currentTarget.dataset.fileIndex
      const lineIndex = e.currentTarget.dataset.lineIndex
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      const patch = {}
      if (file.rangeFocusLine !== lineIndex) {
        patch['selectedFiles[' + fileIndex + '].rangeFocusLine'] = lineIndex
      }
      if (!file.rangeEditing) {
        patch['selectedFiles[' + fileIndex + '].rangeEditing'] = true
      }
      if (Object.keys(patch).length) this.setData(patch)
    },

    onRangeLineBlur(e) {
      const fileIndex = e.currentTarget.dataset.fileIndex
      const lineIndex = e.currentTarget.dataset.lineIndex
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      // 清焦点标记 —— 但只认"这一行"：从一行切到另一行时，旧行的 blur 可能晚于新行的
      // focus 到达，无条件清会把刚拿到焦点的新行按 false 写回（<input focus> 反转=主动
      // 失焦，等于把用户刚点的输入框踢掉）。rangeFocusLine 已经是 -1 时无条件放行：
      // 那是页数返回时 _blurRangeInputs 预置的，这次 blur 正是等着的那一次，
      // 漏掉它输入区就永远收不起来。
      const focused = file.rangeFocusLine
      if (focused === lineIndex || focused === -1 || focused === undefined) {
        const patch = {}
        if (focused === lineIndex) patch['selectedFiles[' + fileIndex + '].rangeFocusLine'] = -1
        if (file.rangeEditing) patch['selectedFiles[' + fileIndex + '].rangeEditing'] = false
        if (Object.keys(patch).length) this.setData(patch)
      }
      if (file.excelWarning || file.unsupportedFormat || file.isImage) return
      this._normalizeAndValidateRangeLines(fileIndex)
    },

    /* 页数由"未知"变"已知"时调用：范围输入区马上要收起、让位给页数选择器，而用户可能
       正停在输入框里打字。微信 <input> **只在 focus 时表现为原生组件** —— 它渲染在
       WebView 之上，不参与父级的 max-height / overflow / opacity 裁剪，所以直接收起的话
       原生输入框会停在原地、压住同一位置的「全部页 / 已选 …」摘要按钮
       （2026-10-21 现场截图：输入框占位符与「全部页」重叠）。
       修法 = 先失焦再收：
         · rangeFocusLine 置 -1 → <input focus> 反转 → 原生层退回同层渲染，才吃得到裁剪；
         · wx.hideKeyboard() 收键盘（个别基础库 focus 反转不生效时兜底）。
       返回值由调用方并进同一批 setData（避免多一次渲染）。
       rangeEditing（布局收起的总闸）刻意不在这里清：它只由 bindblur 清，见 onRangeLineBlur。 */
    _blurRangeInputs(fileIndex) {
      const file = this.data.selectedFiles[fileIndex]
      if (!file || !(file.rangeFocusLine >= 0)) return null
      try {
        if (typeof wx.hideKeyboard === 'function') wx.hideKeyboard({})
      } catch (err) {}
      return { ['selectedFiles[' + fileIndex + '].rangeFocusLine']: -1 }
    },

    // 有效选择是否恰好 1 页：整份 1 页，或有效范围解析出的页面集合只有 1 页。
    // true → 模式(单双面)行隐藏、提交强制单面。
    _computeSinglePage(file) {
      if (!file) return false
      if (file.isImage) return false   // 图片本无模式行，不参与
      if (file.pageCount === 1) return true
      const nup = _nupApplies(file) ? _normalizePagesPerSheet(file.pagesPerSheet) : 1
      const lines = file.rangeLines || []
      const pages = new Set()
      for (const line of lines) {
        const v = (line.value || '').trim()
        if (!v) continue
        const parsed = this._parseSingleRange(v, file.pageCount || 0)
        if (parsed) parsed.forEach(p => pages.add(p))
      }
      const eff = pages.size > 0 ? pages.size : (file.pageCount || 0)
      if (eff <= 0) return false
      return _nupPageCount(eff, nup) === 1
    },

    // 同步 file.singlePage 并重算列表高度。
    // 无论单页判定是否变化都要重算：页数确认(文本↔网格模式切换)同样会改变卡片类型高度；
    // _recalcFileListHeight 目标不变时是 no-op，无副作用。
    _refreshSinglePage(fileIndex) {
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      const singlePage = this._computeSinglePage(file)
      if (file.singlePage !== singlePage) {
        this.setData({ ['selectedFiles[' + fileIndex + '].singlePage']: singlePage })
      }
      // 有效选择收缩成 1 页 → 强制单面，封面单独打印随之失效（契约 §1）
      if (singlePage && (file.simplexEnabled || file.simplexPages)) {
        this.setData({
          ['selectedFiles[' + fileIndex + '].simplexEnabled']: false,
          ['selectedFiles[' + fileIndex + '].simplexPages']: '',
          ['selectedFiles[' + fileIndex + '].simplexLines']: [{ value: '', error: '' }],
          ['selectedFiles[' + fileIndex + '].simplexFocusLine']: -1,
          ['selectedFiles[' + fileIndex + '].simplexEditing']: false,
        })
      } else if (file.simplexEnabled) {
        // 页码范围变了 → X ⊆ S 可能不再成立，重跑一次单面页校验
        this._normalizeAndValidateSimplexLines(fileIndex)
      }
      this._recalcFileListHeight()
    },

    _normalizeAndValidateRangeLines(fileIndex) {
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      const lines = file.rangeLines || [{value: '', error: ''}]
      const maxPages = file.pageCount || 0

      // 收集非空行，解析每行
      const entries = []
      for (const line of lines) {
        const v = (line.value || '').trim()
        if (!v) continue
        const pages = this._parseSingleRange(v, maxPages)
        if (pages) {
          entries.push({ value: v, pages, error: '' })
        } else {
          entries.push({ value: v, pages: null, error: '格式错误（应为 1-5 或 7）' })
        }
      }

      // 超限检测
      if (maxPages > 0) {
        for (const e of entries) {
          if (e.pages && Math.max(...e.pages) > maxPages) {
            e.error = '超出总页数 ' + maxPages
            e.pages = null
          }
        }
      }

      // 重叠检测
      for (let i = 0; i < entries.length; i++) {
        if (!entries[i].pages) continue
        for (let j = i + 1; j < entries.length; j++) {
          if (!entries[j].pages) continue
          if ([...entries[i].pages].some(p => entries[j].pages.has(p))) {
            entries[i].error = '重叠: ' + entries[j].value
            entries[j].error = '重叠: ' + entries[i].value
            entries[i].pages = null
            entries[j].pages = null
          }
        }
      }

      // 按起始页排序
      entries.sort((a, b) => {
        if (!a.pages && !b.pages) return 0
        if (!a.pages) return 1
        if (!b.pages) return -1
        return Math.min(...a.pages) - Math.min(...b.pages)
      })

      // 重建 lines：排序后条目 + 一个底部空行
      const newLines = entries.map(e => ({ value: e.value, error: e.error }))
      newLines.push({ value: '', error: '' })

      // 合并有效范围
      const validParts = entries.filter(e => e.pages).map(e => e.value)
      const pageRange = validParts.join(',')

      this.setData({
        ['selectedFiles[' + fileIndex + '].rangeLines']: newLines,
        ['selectedFiles[' + fileIndex + '].pageRange']: pageRange,
      })
      this._refreshSinglePage(fileIndex)
    },

    // ==================== 每文件开关：排除末尾空白页 / 封面单独打印 ====================
    // 契约 hn_simplex_blank_contract.md：
    //   · blank_tail_exclude 只是「交给打印端检测并排除末尾连续空白页」的开关，前端不参与页数/计费；
    //   · simplex_pages 的页必须落在生效页码范围 S 内（X ⊆ S），越界后端会整单打回，
    //     所以这里提前校验、该行标红并拦住提交。

    // 生效双面模式：单页 / 图片 / 有效范围恰好 1 页 → 强制单面（与 _doSubmit 的 duplex 口径逐字一致）
    _effectiveDuplex(file) {
      if (!file) return 'off'
      if (file.isImage || file.pageCount === 1 || file.singlePage) return 'off'
      return file.duplex || 'on'
    },

    // 「封面单独打印」是否可用：单面打印时该配置无意义（契约 §1），开关置灰、不参与提交
    _simplexUsable(file) {
      return this._effectiveDuplex(file) === 'on'
    },

    // 生效页码范围集合 S：空范围 / 全非法范围 = 全部页（与后端 _selected_page_list 同口径）
    _effectivePageSet(file) {
      if (!file) return new Set()
      const total = file.pageCount || 0
      const set = pageRangeSet(file.pageRange || '', total)
      if (set.size) return set
      const all = new Set()
      if (total > 0) for (let p = 1; p <= total; p++) all.add(p)
      return all
    },

    onToggleExcludeBlankTail(e) {
      const fileIndex = Number(e.currentTarget.dataset.index)
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      this.setData({
        ['selectedFiles[' + fileIndex + '].excludeBlankTail']: !file.excludeBlankTail,
      })
    },

    onToggleSimplex(e) {
      const fileIndex = Number(e.currentTarget.dataset.index)
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      if (!this._simplexUsable(file)) {
        wx.showToast({ title: '单面打印时无需设置封面页', icon: 'none', duration: 1600 })
        return
      }
      const on = !file.simplexEnabled
      const patch = {}
      patch['selectedFiles[' + fileIndex + '].simplexEnabled'] = on
      if (!on) {
        // 关闭 = 配置清空：契约里「空串 = 关闭」，不能让上次的页串留在提交体里
        patch['selectedFiles[' + fileIndex + '].simplexLines'] = [{ value: '', error: '' }]
        patch['selectedFiles[' + fileIndex + '].simplexFocusLine'] = -1
        patch['selectedFiles[' + fileIndex + '].simplexEditing'] = false
        patch['selectedFiles[' + fileIndex + '].simplexPages'] = ''
      } else if (!(file.simplexLines || []).some(l => (l.value || '').trim())) {
        // 打开时必须是「有页」的状态：空行等于没开（提交体空串 = 关闭）。
        // 默认填封面第 1 页并把光标放进去，顾客想改别的页直接改。
        patch['selectedFiles[' + fileIndex + '].simplexLines'] = [{ value: SIMPLEX_DEFAULT_PAGES, error: '' }]
        patch['selectedFiles[' + fileIndex + '].simplexFocusLine'] = 0
      }
      this.setData(patch)
      // 预填的页也要过一遍校验（超页数 / 不在页码范围 → 当场标红，提交时拦下）
      if (on) this._normalizeAndValidateSimplexLines(fileIndex)
      // 展开/收起整块输入区 → 卡片高度变化，滚动边界必须重算
      this._recalcFileListHeight()
      this._scheduleMeasure(200)
    },

    onSimplexLineInput(e) {
      const fileIndex = e.currentTarget.dataset.fileIndex
      const lineIndex = e.currentTarget.dataset.lineIndex
      const value = e.detail.value || ''
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return

      this.setData({
        ['selectedFiles[' + fileIndex + '].simplexLines[' + lineIndex + '].value']: value,
        ['selectedFiles[' + fileIndex + '].simplexLines[' + lineIndex + '].error']: '',
      })

      // 与 onRangeLineInput 同一套交互：在最后一行输入内容 → 自动追加空行（带弹出动画）
      const lines = this.data.selectedFiles[fileIndex].simplexLines
      if (lineIndex === lines.length - 1 && value.trim()) {
        const newLines = lines.concat([{ value: '', error: '', entering: true }])
        this.setData({ ['selectedFiles[' + fileIndex + '].simplexLines']: newLines })
        this._recalcFileListHeight()
        this._scheduleMeasure(200)
        setTimeout(() => {
          const f = this.data.selectedFiles[fileIndex]
          if (f && f.simplexLines && f.simplexLines.length === newLines.length) {
            this.setData({ ['selectedFiles[' + fileIndex + '].simplexLines[' + (newLines.length - 1) + '].entering']: false })
          }
        }, 350)
      }
    },

    onSimplexLineFocus(e) {
      const fileIndex = e.currentTarget.dataset.fileIndex
      const lineIndex = e.currentTarget.dataset.lineIndex
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      const patch = {}
      if (file.simplexFocusLine !== lineIndex) {
        patch['selectedFiles[' + fileIndex + '].simplexFocusLine'] = lineIndex
      }
      if (!file.simplexEditing) {
        patch['selectedFiles[' + fileIndex + '].simplexEditing'] = true
      }
      if (Object.keys(patch).length) this.setData(patch)
    },

    onSimplexLineBlur(e) {
      const fileIndex = e.currentTarget.dataset.fileIndex
      const lineIndex = e.currentTarget.dataset.lineIndex
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      // 同 onRangeLineBlur：只认真正落在这行的那次失焦（-1 放行 = 主动收焦点）
      const focused = file.simplexFocusLine
      if (focused === lineIndex || focused === -1 || focused === undefined) {
        const patch = {}
        if (focused === lineIndex) patch['selectedFiles[' + fileIndex + '].simplexFocusLine'] = -1
        if (file.simplexEditing) patch['selectedFiles[' + fileIndex + '].simplexEditing'] = false
        if (Object.keys(patch).length) this.setData(patch)
      }
      this._normalizeAndValidateSimplexLines(fileIndex)
    },

    /* 单面页多行输入的归一化 + 校验（照 _normalizeAndValidateRangeLines 的写法）：
       ① 逐行解析，格式错 / 超出总页数 → 标红并作废该行；
       ② 契约 §1 的 X ⊆ S 校验：落在生效页码范围之外的页 → 该行标红「不在页码范围」；
          （密钥提示：范围外本来就不打，但"配置本身错了"必须让用户看见，否则提交必被后端打回）
       ③ 两两重叠 → 双方标红并作废；④ 有效行合并成 f.simplexPages（升序、连续段压缩）。
       页数未知（pageCount=0）时无法校验越界，只做格式/重叠校验。 */
    _normalizeAndValidateSimplexLines(fileIndex) {
      const file = this.data.selectedFiles[fileIndex]
      if (!file) return
      if (!file.simplexEnabled) {
        if (file.simplexPages) {
          this.setData({ ['selectedFiles[' + fileIndex + '].simplexPages']: '' })
        }
        return
      }
      const lines = file.simplexLines || [{ value: '', error: '' }]
      const maxPages = file.pageCount || 0
      const scope = this._effectivePageSet(file)

      const entries = []
      for (const line of lines) {
        const v = (line.value || '').trim()
        if (!v) continue
        const pages = this._parseSingleRange(v, maxPages)
        if (!pages) {
          entries.push({ value: v, pages: null, error: '格式错误（应为 1-5 或 7）' })
          continue
        }
        if (maxPages > 0 && Math.max(...pages) > maxPages) {
          entries.push({ value: v, pages: null, error: '超出总页数 ' + maxPages })
          continue
        }
        if (scope.size) {
          const outside = [...pages].filter(p => !scope.has(p))
          if (outside.length) {
            entries.push({ value: v, pages: null, error: '不在页码范围' })
            continue
          }
        }
        entries.push({ value: v, pages, error: '' })
      }

      // 重叠检测（与页码范围同一套：两行同时标红）
      for (let i = 0; i < entries.length; i++) {
        if (!entries[i].pages) continue
        for (let j = i + 1; j < entries.length; j++) {
          if (!entries[j].pages) continue
          if ([...entries[i].pages].some(p => entries[j].pages.has(p))) {
            entries[i].error = '重叠: ' + entries[j].value
            entries[j].error = '重叠: ' + entries[i].value
            entries[i].pages = null
            entries[j].pages = null
          }
        }
      }

      entries.sort((a, b) => {
        if (!a.pages && !b.pages) return 0
        if (!a.pages) return 1
        if (!b.pages) return -1
        return Math.min(...a.pages) - Math.min(...b.pages)
      })

      const newLines = entries.map(e => ({ value: e.value, error: e.error }))
      newLines.push({ value: '', error: '' })

      const union = new Set()
      entries.forEach(e => { if (e.pages) e.pages.forEach(p => union.add(p)) })
      const simplexPages = union.size ? rangePages(union) : ''

      this.setData({
        ['selectedFiles[' + fileIndex + '].simplexLines']: newLines,
        ['selectedFiles[' + fileIndex + '].simplexPages']: simplexPages,
      })
      this._recalcFileListHeight()
    },

    // 提交前用：单面页是否「有配置且合法」（任一行有 error 即不合法）
    _simplexHasError(file) {
      if (!file || !file.simplexEnabled) return false
      if (!this._simplexUsable(file)) return false
      return (file.simplexLines || []).some(line => !!line.error)
    },

    // 提交体里的 simplex_pages：把合法行合并成 "1,16-23"；没有合法行 ⇒ 空串（= 关闭）。
    // 与 _doSubmit 用的是同一份逻辑（以前那段合并只写在 _doSubmit 里，判空/拦截拿不到）。
    _simplexMergedPages(file) {
      if (!file || !file.simplexEnabled) return ''
      const lines = (file.simplexLines || []).filter(l => (l.value || '').trim() && !l.error)
      if (!lines.length) return ''
      const set = new Set()
      lines.forEach(l => {
        pageRangeSet(l.value.trim(), file.pageCount || 0).forEach(p => set.add(p))
      })
      return set.size ? rangePages(set) : ''
    },

    // 开关开着但一行合法单面页都没有 ⇒ 提交前拦下。
    // 为什么必须拦：契约里空串 = 关闭，静默提交等于「顾客以为开了、实际按整份双面打」
    // （2026-11-18 订单 HN20261118-0017 就是这个形态，库里 simplex_pages 全空）。
    _simplexEnabledButEmpty(file) {
      if (!file || !file.simplexEnabled) return false
      if (this._effectiveDuplex(file) !== 'on') return false
      return !this._simplexMergedPages(file)
    },

    // ==================== 页数网格选择弹窗（页数已知时替代文本输入） ====================

    _isExactOddSet(selected, total) {
      for (let n = 1; n <= total; n++) {
        if (selected.has(n) !== (n % 2 === 1)) return false
      }
      return true
    },
    _isExactEvenSet(selected, total) {
      for (let n = 1; n <= total; n++) {
        if (selected.has(n) !== (n % 2 === 0)) return false
      }
      return true
    },

    // 点击范围摘要按钮 → 弹出页数网格
    onOpenRangePicker(e) {
      const fileIndex = e.currentTarget.dataset.index
      const file = this.data.selectedFiles[fileIndex]
      if (!file || !(file.pageCount > 0)) return
      const total = file.pageCount
      // 当前选中：从 rangeLines 解析有效页面（空 → 全部未选 = 全部页）
      const selected = new Set()
      for (const line of (file.rangeLines || [])) {
        const v = (line.value || '').trim()
        if (!v) continue
        const parsed = this._parseSingleRange(v, total)
        if (parsed) parsed.forEach(p => selected.add(p))
      }
      const pages = []
      for (let n = 1; n <= total; n++) pages.push({ n, sel: selected.has(n) })
      this.setData({
        showRangePicker: true,
        rangePickerFileIndex: fileIndex,
        rangePickerTotal: total,
        rangePickerPages: pages,
        rangePickerSelAll: selected.size === total,
        rangePickerSelOdd: this._isExactOddSet(selected, total),
        rangePickerSelEven: this._isExactEvenSet(selected, total),
      })
    },

    // 点击数字：切换选中
    onRangePickerCell(e) {
      const n = Number(e.currentTarget.dataset.n)
      const pages = this.data.rangePickerPages.map(p => (p.n === n ? { n: p.n, sel: !p.sel } : p))
      const total = this.data.rangePickerTotal
      const selected = new Set(pages.filter(p => p.sel).map(p => p.n))
      this.setData({
        rangePickerPages: pages,
        rangePickerSelAll: selected.size === total,
        rangePickerSelOdd: this._isExactOddSet(selected, total),
        rangePickerSelEven: this._isExactEvenSet(selected, total),
      })
    },

    _rangePickerSelectBy(selFn) {
      const total = this.data.rangePickerTotal
      const pages = []
      for (let n = 1; n <= total; n++) pages.push({ n, sel: selFn(n) })
      const selected = new Set(pages.filter(p => p.sel).map(p => p.n))
      this.setData({
        rangePickerPages: pages,
        rangePickerSelAll: selected.size === total,
        rangePickerSelOdd: this._isExactOddSet(selected, total),
        rangePickerSelEven: this._isExactEvenSet(selected, total),
      })
    },

    onRangePickerAll() {
      this._rangePickerSelectBy(() => true)
    },
    // 单页 = 奇数页
    onRangePickerOdd() {
      this._rangePickerSelectBy(n => n % 2 === 1)
    },
    // 双页 = 偶数页
    onRangePickerEven() {
      this._rangePickerSelectBy(n => n % 2 === 0)
    },

    // 确定：把网格选中写回 rangeLines + pageRange，并重算 singlePage/列表高度
    onConfirmRangePicker() {
      const fileIndex = this.data.rangePickerFileIndex
      const file = this.data.selectedFiles[fileIndex]
      if (fileIndex < 0 || !file) {
        this.setData({ showRangePicker: false })
        return
      }
      const selected = this.data.rangePickerPages
        .filter(p => p.sel)
        .map(p => p.n)
        .sort((a, b) => a - b)
      const newLines = selected.map(n => ({ value: String(n), error: '' }))
      newLines.push({ value: '', error: '' })
      const pageRange = selected.join(',')
      this.setData({
        ['selectedFiles[' + fileIndex + '].rangeLines']: newLines,
        ['selectedFiles[' + fileIndex + '].pageRange']: pageRange,
        showRangePicker: false,
        rangePickerClosing: false,
      })
      // 单页判定变化（如只选 1 页）→ 模式行隐藏/显示 + 列表高度重算
      this._refreshSinglePage(fileIndex)
    },

    onCloseRangePicker() {
      this.setData({ rangePickerClosing: true })
      setTimeout(() => this.setData({ showRangePicker: false, rangePickerClosing: false }), 200)
    },

    loadPricing(done) {
      request({
        url: CONFIG.BASE_URL + '/api/pricing',
        method: 'GET',
        success: (res) => {
          const ok = !!(res.statusCode === 200 && res.data && res.data.success)
          if (ok) {
            const p = res.data.pricing
            this.setData({
              pricingLoaded: true,
              simplexPrice: p.simplex_price != null ? p.simplex_price : this.data.simplexPrice,
              duplexPrice: p.duplex_price != null ? p.duplex_price : this.data.duplexPrice,
              colorSimplexPrice: p.color_simplex_price != null ? p.color_simplex_price : this.data.colorSimplexPrice,
              colorDuplexPrice: p.color_duplex_price != null ? p.color_duplex_price : this.data.colorDuplexPrice,
              deliveryLocations: p.delivery_locations || this.data.deliveryLocations,
              deliveryPercentages: p.delivery_percentages || this.data.deliveryPercentages,
              urgencyOptions: p.urgency_levels || this.data.urgencyOptions,
              urgencyPrices: p.urgency_prices || this.data.urgencyPrices,
              coverPagePrice: p.cover_page_price != null ? p.cover_page_price : this.data.coverPagePrice,
            })
            // 刷新当前地点百分比显示
            const loc = this.data.deliveryLocation
            const updatedPct = (p.delivery_percentages || {})[loc]
            if (updatedPct != null) {
              this.setData({ deliveryPercent: updatedPct })
            }
          }
          if (done) done(ok)   // 非 2xx / 业务失败也算失败 → 轮询退避
        },
        fail: () => {
          // 加载失败使用默认值，不阻塞
          if (done) done(false)   // S1-09：失败上报给轮询调度器（触发退避）
        }
      })
    },

    // ==================== 表单操作 ====================

    loadPrinterStatus(done) {
      request({
        url: CONFIG.BASE_URL + '/api/printer_status',
        method: 'GET',
        success: (res) => {
          if (res.data.success) {
            this.setData({ printerActive: res.data.active })
          }
          if (done) done(true)
        },
        fail: () => {
          this.setData({ printerActive: false })
          if (done) done(false)   // S1-09：失败上报给轮询调度器（触发退避）
        }
      })
    },

    // 攒批三态的归一（2026-11 需求 2）：WXML 里只能做等值比较，判定集中放这里。
    //   stack_view    = 期望值 true/false/null（null=该设备从未上报 → 「需人工翻纸」）
    //                   ← 后端 C4 的 stack_desired（true/false/null）
    //                   ← 缺字段（旧后端 / 旧客户端）时回退 stack_mode（true/false/null 同义）
    //   stack_pending = 后端 C4 的 stack_pending；缺字段时沿用旧口径（false）
    // 这两个字段只影响渲染与按钮文案，不代表设备真实状态 —— 真实状态对齐后服务端会清 pending。
    _normalizeDeviceStack(d) {
      if (!d || !d.client_id) return d
      const hasDesired = (d.stack_desired === true || d.stack_desired === false)
      let view
      if (hasDesired) view = d.stack_desired
      else if (d.stack_mode === true || d.stack_mode === false) view = d.stack_mode
      else view = null
      return Object.assign({}, d, {
        stack_view: view,
        stack_pending: d.stack_pending === true,
        // 2026-12：该设备上报的可选 Markdown 引擎（未上报/旧客户端 ⇒ 只有 auto）
        md_engines: this._normalizeMdEngines(d.md_engines),
        // 2026-12：暂停接单 / 仅转换模式（后端 /api/claiming_devices 下发）
        order_paused: d.order_paused === true,
        pause_reason: d.pause_reason || '',
        pause_until: d.pause_until || '',
      })
    },

    // 暂停接单提示文案（设备条内只放「⏸ 暂停接单」短徽标；完整原因/恢复时间显示在设备列表下方）
    _pauseTextOf(d) {
      if (!d || d.order_paused !== true) return ''
      const why = d.pause_reason || '暂停接单'
      let until = ''
      const raw = String(d.pause_until || '').trim()
      if (raw) {
        const m = raw.match(/(\d{4})-(\d{2})-(\d{2})[ T](\d{2}:\d{2})/)
        if (m) {
          const now = new Date()
          const today = now.getFullYear() + '-' + String(now.getMonth() + 1).padStart(2, '0') + '-' + String(now.getDate()).padStart(2, '0')
          const tomorrowDate = new Date(now.getTime() + 86400000)
          const tomorrow = tomorrowDate.getFullYear() + '-' + String(tomorrowDate.getMonth() + 1).padStart(2, '0') + '-' + String(tomorrowDate.getDate()).padStart(2, '0')
          const dstr = m[1] + '-' + m[2] + '-' + m[3]
          until = dstr === today ? m[4] : (dstr === tomorrow ? ('明日 ' + m[4]) : (m[2] + '-' + m[3] + ' ' + m[4]))
        }
      }
      return why + (until ? (' · 预计 ' + until + ' 恢复') : ' · 手动恢复后继续') + '；订单将排队等待'
    },

    _selectedDevice() {
      const list = this.data.claimingDevices || []
      const id = this.data.selectedDeviceId
      return list.filter(d => d && d.client_id === id)[0] || null
    },

    // 设备上报的 md_engines 归一：只认 4 档白名单，auto 恒在；未上报/非数组 ⇒ ['auto']
    _normalizeMdEngines(raw) {
      if (!Array.isArray(raw)) return ['auto']
      const out = ['auto']
      MD_ENGINE_VALUES.forEach((v) => {
        if (v !== 'auto' && raw.indexOf(v) !== -1) out.push(v)
      })
      return out
    },

    // 某台设备可用的 Markdown 引擎清单（无设备/未上报 ⇒ 只有 auto）
    _mdEnginesOfDevice(dev) {
      if (!dev) return ['auto']
      return this._normalizeMdEngines(dev.md_engines)
    },

    // 渲染用能力表：{ auto:true, wkhtmltopdf:bool, browser:bool, pandoc:bool }
    _mdEngineAvailMap(engines) {
      const list = Array.isArray(engines) ? engines : []
      return {
        auto: true,
        wkhtmltopdf: list.indexOf('wkhtmltopdf') !== -1,
        browser: list.indexOf('browser') !== -1,
        pandoc: list.indexOf('pandoc') !== -1,
      }
    },

    // 当前选中的接单设备是否在线（无设备/未上报 online ⇒ false）
    _isSelectedDeviceOnline() {
      const dev = this._selectedDevice()
      return !!(dev && dev.online === true)
    },

    // 按当前选中设备刷新引擎能力表；若某个 .md 文件当前引擎在新设备不可用 → 自动回退 auto 并重新分析
    _applyMdDeviceCapability(deviceId) {
      const devices = this.data.claimingDevices || []
      const id = deviceId != null ? deviceId : (this.data.selectedDeviceId || '')
      const dev = devices.filter(d => d && d.client_id === id)[0] || null
      const avail = this._mdEngineAvailMap(this._mdEnginesOfDevice(dev))
      this.setData({ mdEngineAvail: avail })
      const files = this.data.selectedFiles || []
      for (let i = 0; i < files.length; i++) {
        const f = files[i]
        if (!f || !_isMdFile(f)) continue
        if (!avail[_mdEngineOf(f)]) {
          this._setFileMdEngine(i, 'auto', { silent: true })
        }
      }
    },

    _syncSelectedDevicePause() {
      const dev = this._selectedDevice()
      const paused = !!(dev && dev.order_paused === true)
      this.setData({
        selectedDevicePaused: paused,
        selectedDevicePauseText: paused ? this._pauseTextOf(dev) : '',
      })
    },

    // 可接单设备列表（多设备接单）：全部启用接单的设备（含离线）。
    // 服务端已排好序，返回顺序**就是**展示顺序：置顶组在前（按 pin_index 升序，组内完全不看在线）
    // → 未置顶组在线优先 → client_id。每台带 pin:boolean 与 pin_index:int(0 基)|null。
    //
    // 默认选中口径（2026-10 置顶，两条）：
    //   ① 有置顶 ⇒ 选 pin_index === 0 的那台（**离线也选**：任务排进队列等它上线，
    //      而不是偷偷换一台在线设备把顾客的单打到别人的纸上）；
    //   ② 无置顶 ⇒ 沿用老口径「第一个在线设备」，无在线则第一个。
    //
    // 重置触发的三条条件（其余情况一律不抢用户的手动选择）：
    //   A) 用户刚保存了新的置顶顺序（_deviceOrderJustSaved）⇒ 按新顺序重选（一次性）；
    //   B) 当前选中已失效（那台设备不再出现在可接单列表里）；
    //   C) 用户从未手动点选过（_deviceChosenByUser === false）⇒ 跟随默认口径（置顶变了也跟着变）。
    // 这三条任一命中才重置；且重置出来的选择仍是「自动选择」⇒ _deviceChosenByUser 归 false。
    loadClaimingDevices(done) {
      request({
        url: CONFIG.BASE_URL + '/api/claiming_devices',
        method: 'GET',
        success: (res) => {
          if (!res.data || !res.data.success) return done ? done(false) : undefined
          const devices = res.data.devices || []
          const pinFirst = devices.find(d => d.pin === true && d.pin_index === 0) ||
                           devices.find(d => d.pin === true) || null
          const onlineOne = devices.find(d => d.online)
          const defaultId = pinFirst ? pinFirst.client_id
            : (onlineOne ? onlineOne.client_id : (devices.length ? devices[0].client_id : ''))
          let selected = this.data.selectedDeviceId
          const stillSelectable = !!selected && devices.some(d => d.client_id === selected)
          const justSaved = this._deviceOrderJustSaved === true
          if (justSaved) this._deviceOrderJustSaved = false
          if (justSaved || !stillSelectable || this._deviceChosenByUser !== true) {
            selected = defaultId
            this._deviceChosenByUser = false   // 重置出来的仍是自动选择
          }
          const _devCountBefore = (this.data.claimingDevices || []).length
          const _normDevices = devices.map(d => this._normalizeDeviceStack(d))
          const _selDev = _normDevices.filter(d => d.client_id === selected)[0] || null
          const _selPaused = !!(_selDev && _selDev.order_paused === true)
          this.setData({
            claimingDevices: _normDevices,
            selectedDeviceId: selected,
            selectedDevicePaused: _selPaused,
            selectedDevicePauseText: _selPaused ? this._pauseTextOf(_selDev) : '',
          })
          // 2026-12：设备能力（md_engines）→ 置灰不支持的引擎；切换后当前引擎失效则回退 auto 并重分析
          this._applyMdDeviceCapability(selected)
          // 「选择接单设备」卡按 claimingDevices.length 显隐：出现/消失会整块改内容高
          // （Chromium 实测单卡 ≈153px）。以前这条路径完全不重测 ⇒ maxY 停在旧值，
          // 滚到底就多出一块空白（现场 2026-10-25）。只在张数变化时测，免得轮询每轮都测。
          if (_devCountBefore !== devices.length) this._scheduleMeasure(200)
          if (done) done(true)
        },
        fail: () => {
          if (done) done(false)   // S1-09：失败上报给轮询调度器（触发退避）
        }
      })
    },

    onSelectDevice(e) {
      const id = e.currentTarget.dataset.id
      if (!id) return
      // 换设备不再动无障碍开关：设备端自知其翻纸能力，「双面 × 无人值守」拦截已按要求全面放开
      // （原三处入口 + 提交兜底 + 后端 409 均已移除，依据见 CLAUDE.md「无障碍打印与预约打印」）。
      // 这是用户**真手点**的唯一入口 ⇒ 打开状态位：之后 30s 轮询/刷新都不许把它抢回去
      // （除非那台设备从列表里消失，或用户自己又保存了新的置顶顺序）。
      this._deviceChosenByUser = true
      const dev = (this.data.claimingDevices || []).filter(d => d && d.client_id === id)[0] || null
      const paused = !!(dev && dev.order_paused === true)
      this.setData({
        selectedDeviceId: id,
        selectedDevicePaused: paused,
        selectedDevicePauseText: paused ? this._pauseTextOf(dev) : '',
      })
      // 2026-12：换设备后若当前 .md 引擎在新设备不可用 → 自动回退 auto 并重新分析页数/预览
      this._applyMdDeviceCapability(id)
    },

    // ==================== 接单设备显示顺序（置顶 / 调序）====================
    // 入口按钮仅 admin/super_admin 渲染（index.wxml 用 userRole 判定，与攒批开关同一口径），
    // 这里再兜一次底。链路：GET /api/claiming_devices 拿 pin/pin_index →
    // 本地改临时顺序 → POST /api/admin/device_pin_order {order:[置顶的 client_id 按序]} →
    // 成功则重新拉列表（服务端已排好序）并按新的 pin_index===0 重选。

    // 服务端顺序 → 弹窗行：置顶组在前（按 pin_index 升序），未置顶组保持服务端顺序。
    _buildDeviceOrderRows(devices) {
      const pinned = []
      const rest = []
      ;(devices || []).forEach((d) => {
        if (!d || !d.client_id) return
        const row = {
          client_id: d.client_id,
          label: d.label || d.device_name || d.client_id,
          online: d.online === true,
          pin: d.pin === true,
          pin_index: (typeof d.pin_index === 'number') ? d.pin_index : null,
        }
        ;(row.pin ? pinned : rest).push(row)
      })
      const key = (r) => (r.pin_index === null ? 1e9 : r.pin_index)
      pinned.sort((a, b) => key(a) - key(b))
      return this._reindexPins(pinned.concat(rest))
    },
    // 把置顶行的 pin_index 重排成 0..n-1（未置顶恒为 null），本地顺序与展示序一致
    _reindexPins(rows) {
      let p = 0
      return rows.map((r) => Object.assign({}, r, { pin_index: r.pin ? p++ : null }))
    },

    onOpenDeviceOrderSheet() {
      const role = this.data.userRole
      if (role !== 'admin' && role !== 'super_admin') return
      this.setData({
        deviceOrderVisible: true,
        deviceOrderClosing: false,
        deviceOrderRows: this._buildDeviceOrderRows(this.data.claimingDevices || []),
        deviceOrderSaving: false,
        deviceOrderError: '',
      })
    },
    onCloseDeviceOrderSheet() {
      if (this.data.deviceOrderClosing || this.data.deviceOrderSaving) return
      this.setData({ deviceOrderClosing: true })
      setTimeout(() => {
        this.setData({ deviceOrderVisible: false, deviceOrderClosing: false, deviceOrderRows: [], deviceOrderError: '' })
      }, 200)
    },

    // 置顶 / 取消置顶。新置顶的排到**置顶组末尾**（不抢已有的第一台，避免一次点击就改掉默认设备），
    // 取消置顶的回到**未置顶组开头** —— 两种情况下"插入点"都是去掉它之后的置顶行数。
    onToggleDevicePin(e) {
      const i = Number(e.currentTarget.dataset.index)
      const rows = (this.data.deviceOrderRows || []).slice()
      const row = rows[i]
      if (!row) return
      rows.splice(i, 1)
      const insertAt = rows.filter(r => r.pin).length
      rows.splice(insertAt, 0, Object.assign({}, row, { pin: !row.pin }))
      this.setData({ deviceOrderRows: this._reindexPins(rows), deviceOrderError: '' })
    },

    // ↑ / ↓ 只在**置顶组内**调优先级（未置顶组的顺序由服务端按「在线优先 → client_id」定，
    // 不给手动序）。到顶/到底不动，也不跨组。
    onMoveDevicePin(e) {
      const ds = e.currentTarget.dataset
      const i = Number(ds.index)
      const dir = ds.dir === 'up' ? -1 : 1
      const rows = (this.data.deviceOrderRows || []).slice()
      const row = rows[i]
      if (!row || !row.pin) return
      const pinCount = rows.filter(r => r.pin).length
      const j = i + dir
      if (j < 0 || j >= pinCount) return
      rows[i] = rows[j]
      rows[j] = row
      this.setData({ deviceOrderRows: this._reindexPins(rows), deviceOrderError: '' })
    },

    // 保存：order 只带**置顶**的 client_id（服务端自己去重保序、丢弃不可用 cid、截到 50 项）。
    onSaveDeviceOrder() {
      if (this.data.deviceOrderSaving) return
      const rows = this.data.deviceOrderRows || []
      const order = rows.filter(r => r.pin).map(r => r.client_id)
      this.setData({ deviceOrderSaving: true, deviceOrderError: '' })
      request({
        url: CONFIG.BASE_URL + '/api/admin/device_pin_order',
        method: 'POST',
        header: {
          'Authorization': 'Bearer ' + (wx.getStorageSync('token') || ''),
          'content-type': 'application/json',
        },
        data: { order: order },
        success: (res) => {
          const data = (res && res.data) || {}
          const code = (res && res.statusCode) || 0
          // 服务端一律返回 200+success:true 才算成功；401/403/500 都是失败（403 文案「需要管理员权限」）
          if (code !== 200 || data.success !== true) {
            return this._failDeviceOrder(data.message || ('保存失败（HTTP ' + code + '）'))
          }
          this.setData({
            deviceOrderSaving: false,
            deviceOrderVisible: false,
            deviceOrderClosing: false,
            deviceOrderRows: [],
            deviceOrderError: '',
          })
          // 保存成功 ⇒ 触发条件 A：重拉列表（服务端已按新顺序排好）并按 pin_index===0 重置选中
          this._deviceChosenByUser = false
          this._deviceOrderJustSaved = true
          this.loadClaimingDevices()
          wx.showToast({ title: '显示顺序已保存', icon: 'none', duration: 1500 })
        },
        fail: () => this._failDeviceOrder('网络错误，显示顺序保存失败'),
      })
    },
    // 失败：**回滚本地临时顺序**（按服务端真值重建）+ 弹窗内可见红字 + toast，绝不静默、也不显示成功态
    _failDeviceOrder(msg) {
      this.setData({
        deviceOrderSaving: false,
        deviceOrderRows: this._buildDeviceOrderRows(this.data.claimingDevices || []),
        deviceOrderError: msg,
      })
      wx.showToast({ title: msg, icon: 'none', duration: 2500 })
    },

    // 攒批模式（多任务合并翻纸）远程开关：仅管理员/超管可点（界面同样只对二者渲染），
    // 且**只对「需人工翻纸」的机型**（auto_duplex === false）—— 自动双面的机器一次成型，
    // 攒批纯属多余（界面整个攒批区块都不渲染，这里是兜底）。
    //
    // 2026-11 需求 2：**允许随时切换**（在线 / 离线 / 设备忙都放行）。
    //   - 旧实现里 `online !== false && stack_can_toggle === false` 直接拦截并弹 stack_reason，
    //     用户想「先排上队、等设备空了再应用」做不到 —— 那套准入判定只保留在服务端；
    //   - 离线反复切换：以**最后一次**为准（服务端写覆盖先写，前端只保证 enable 由
    //     「当前期望值」取反，且请求中不并发 —— 见 stackTogglingId）；
    //   - 期望值口径：stack_desired（后端 C4 新增，true/false/null=从未上报）优先，
    //     缺字段时回退 stack_mode（旧后端/旧客户端行为完全不变）。
    onToggleStackMode(e) {
      // 兜底：普通用户/游客即使状态异常也不放行
      const role = this.data.userRole
      if (role !== 'admin' && role !== 'super_admin') return
      // 请求中禁用，防止重复点击
      if (this.data.stackTogglingId) return
      const index = e.currentTarget.dataset.index
      const device = (this.data.claimingDevices || [])[index]
      if (!device || !device.client_id) return
      // 兜底：该机型不需要攒批（支持自动双面 / 能力未确认）—— 就算状态异常也不放行
      if (device.auto_duplex !== false) {
        this._showStackTip('该设备支持自动双面（或双面能力未确认），不需要攒批模式')
        return
      }
      // 期望值取反（不是「已生效值」取反）：离线连续点两次「开启/关闭」时，
      // 第二次必须基于第一次记下的期望值，否则会连着发两个相同的 enable。
      // stack_view 由 _normalizeDeviceStack 归一出（stack_desired → stack_mode 回退）。
      const desiredNow = (device.stack_view === undefined)
        ? (device.stack_mode === true)
        : (device.stack_view === true)
      const enable = !desiredNow
      const clientId = device.client_id
      this.setData({ stackTogglingId: clientId })
      // 该接口一律 HTTP 200，只看 body 的 success（失败时 message 即拦截原因）
      request({
        url: CONFIG.BASE_URL + '/api/printer/stack_mode',
        method: 'POST',
        header: {
          'Authorization': 'Bearer ' + (wx.getStorageSync('token') || ''),
          'content-type': 'application/json'
        },
        data: { client_id: clientId, enable: enable },
        success: (res) => {
          this.setData({ stackTogglingId: '' })
          const data = (res && res.data) || {}
          // 离线：云端已记录，设备上线后自动应用（message 缺省时用固定文案，别让用户以为没成功）
          const msg = data.pending === true
            ? (data.message || '已记录，设备上线后自动应用')
            : (data.message || (data.success ? '操作成功' : '切换失败，请稍后重试'))
          this._showStackTip(msg)
          if (!data.success) return
          this._applyStackMode(index, clientId, data, enable)
        },
        fail: () => {
          this.setData({ stackTogglingId: '' })
          wx.showToast({ title: '网络错误，切换失败', icon: 'none', duration: 2500 })
        }
      })
    },

    // 攒批模式提示：固定短文案（离线/网络错误）走 wx.showToast；服务端的 stack_reason 与拦截
    // message 动辄 30~45 字（如「打印机正忙（正在打印 / 等待人工翻纸打第二趟 / 有排队待打的请求）…」
    // 「该设备尚未上报攒批状态（旧版客户端或刚接入），暂不能远程切换」），而 wx.showToast 的
    // title **只显示两行**，长文案会被截断成读不懂的半句 —— 拦截原因必须完整可读，故改走
    // wx.showModal(showCancel:false)。APP 侧 #toast 自带 max-width:80% 会换行，无需此分支。
    _showStackTip(msg) {
      if (!msg) return
      if (msg.length > 18) {
        wx.showModal({ title: '无法切换攒批模式', content: msg, showCancel: false, confirmText: '知道了' })
        return
      }
      wx.showToast({ title: msg, icon: 'none', duration: 2500 })
    },

    // 攒批模式成功后就地写回**本地那一台**设备：按 client_id 复核下标（列表可能已被刷新过），
    // 只走精确路径 setData（claimingDevices[i].xxx），不整表重渲染 —— 整表会让设备列表节点重建、
    // 打断点击/滚动。
    //
    // 2026-11 需求 2（三态 + 「待应用」）：
    //   stack_view   = 期望值（stack_desired，缺字段回退 stack_mode）—— 设备条胶囊与按钮文案都读它；
    //   stack_pending= 期望值与设备实际不一致（离线写覆盖先写 / 设备忙保留期望），
    //                  设备 stack_state 回报并对齐后服务端才会清掉 ⇒ 期间一直显示「⏳ 待应用」。
    // 回写口径：pending 时用我们刚发出的 enable 作为期望值；否则用服务端回显（stack_desired 优先，
    // 再退 stack_mode），绝不用「本地旧值 + enable」去猜。
    _applyStackMode(index, clientId, data, enable) {
      const devices = this.data.claimingDevices || []
      let i = index
      if (!devices[i] || devices[i].client_id !== clientId) {
        i = devices.findIndex(d => d && d.client_id === clientId)
      }
      if (i < 0) return
      const pending = (data.stack_pending !== undefined)
        ? (data.stack_pending === true)
        : (data.pending === true)
      let view
      if (data.stack_desired === true || data.stack_desired === false) {
        view = data.stack_desired
      } else if (pending) {
        view = enable === true
      } else {
        view = data.stack_mode === true
      }
      const patch = {}
      patch['claimingDevices[' + i + '].stack_view'] = view
      patch['claimingDevices[' + i + '].stack_mode'] = view
      patch['claimingDevices[' + i + '].stack_busy'] = !!data.stack_busy
      patch['claimingDevices[' + i + '].stack_pending'] = pending
      this.setData(patch)
    },

    onFileDuplexChange(e) {
      this._setFileDuplex(e.currentTarget.dataset.index, e.currentTarget.dataset.value)
    },

    // 设置单个文件的单面/双面（点击与拖动共用；含固定单面校验）
    _setFileDuplex(index, value) {
      const f = this.data.selectedFiles[index]
      if (!f || f.excelWarning || f.unsupportedFormat) return
      if (f.pageCount === 1 || f.singlePage) return  // 整份1页/有效选择1页无法双面，固定单面
      const patch = { ['selectedFiles[' + index + '].duplex']: value }
      // 切到单面 → 「封面单独打印」无意义（契约 §1）：一并清掉配置，避免提交体里留死数据
      if (value !== 'on' && (f.simplexEnabled || f.simplexPages)) {
        patch['selectedFiles[' + index + '].simplexEnabled'] = false
        patch['selectedFiles[' + index + '].simplexPages'] = ''
        patch['selectedFiles[' + index + '].simplexLines'] = [{ value: '', error: '' }]
        patch['selectedFiles[' + index + '].simplexFocusLine'] = -1
        patch['selectedFiles[' + index + '].simplexEditing'] = false
      }
      this.setData(patch)
      if (value !== 'on') this._recalcFileListHeight()
    },

    // 图片打印方向（仅图片）：auto=自动 / landscape=横向 / portrait=竖向
    onFileImageOrientation(e) {
      this._setFileImageOrientation(e.currentTarget.dataset.index, e.currentTarget.dataset.value)
    },

    _setFileImageOrientation(index, value) {
      const f = this.data.selectedFiles[index]
      if (!f || !f.isImage) return
      this.setData({ ['selectedFiles[' + index + '].imageOrientation']: value })
    },

    // Markdown 转换引擎（仅 .md）：auto / wkhtmltopdf / browser / pandoc
    onFileMdEngine(e) {
      const ds = e.currentTarget.dataset
      this._setFileMdEngine(Number(ds.index), ds.value)
    },

    _setFileMdEngine(index, value, opts) {
      const f = this.data.selectedFiles[index]
      if (!f || !_isMdFile(f)) return
      const next = MD_ENGINE_VALUES.indexOf(value) !== -1 ? value : 'auto'
      if (next !== 'auto') {
        const avail = this.data.mdEngineAvail || {}
        if (!avail[next]) {
          if (!opts || opts.silent !== true) {
            wx.showToast({ title: '当前设备未安装该引擎', icon: 'none', duration: 2000 })
          }
          return
        }
      }
      if (_mdEngineOf(f) === next) return
      this._applyMdEngineSwitch(index, next)
    },

    // 切换某 .md 文件的引擎：清旧页数/预览 → 重新走页数轮询（带 md_engine + target_client_id）
    _applyMdEngineSwitch(index, next) {
      const f = this.data.selectedFiles[index]
      if (!f) return
      const uid = this._fileUid(f)
      const fileId = f.fileId
      this._stopPageCountPoll(uid)
      this.setData({
        ['selectedFiles[' + index + '].mdEngine']: next,
        ['selectedFiles[' + index + '].pageCount']: 0,
        ['selectedFiles[' + index + '].pageCountStatus']: 'analyzing',
        ['selectedFiles[' + index + '].previewReady']: false,
        ['selectedFiles[' + index + '].previewPages']: 0,
      })
      // 页数回到未知：重新校验已填范围（不清空用户输入）+ 刷新卡片高度/列表滚动边界
      this._normalizeAndValidateRangeLines(index)
      // 预览层若正开着这个文件：立即回骨架，等轮询回 preview_ready 自动切真图
      this._syncPreviewModalForMd(index)
      if (fileId) this._startPageCountPoll(uid, fileId)
    },

    // ==================== 滑块拖动（分段滑块 / iOS 开关） ====================
    // 拖动状态存实例字段（不进 data）：this._seg / this._sw / this._segW
    // 分段滑块跟手：指示条 translateX 百分比 = 当前档位 + 手指位移 / 段宽；
    // iOS 开关跟手：thumb 位移 px（rpx 按屏宽换算），松手按过半吸附。

    _segSel(seg) {
      return seg === 'duplex' ? '.duplex-toggle'
        : (seg === 'ori' ? '.ori-toggle' : (seg === 'md' ? '.md-eng-toggle' : '.key-type-toggle'))
    },

    // 预测量各分段滑块宽度并缓存：createSelectorQuery 是异步的，
    // 若等第一次触摸时才测量，首次拖动的 onSegTouchMove 会因宽度未就绪而直接 return（拖动无反应）。
    _measureSegWidths() {
      if (!this._segW) this._segW = {}
      const segs = ['duplex', 'ori', 'md']
      segs.forEach(seg => {
        const q = this.createSelectorQuery()
        q.selectAll(this._segSel(seg)).boundingClientRect()
        q.exec((res) => {
          if (res && res[0] && res[0].length) this._segW[seg] = res[0].map(r => r.width || 0)
        })
      })
    },

    onSegTouchStart(e) {
      const seg = e.currentTarget.dataset.seg
      const idx = e.currentTarget.dataset.index
      const t = e.touches[0]
      if (!t) return
      this._seg = { seg, idx, key: seg + '-' + idx, startX: t.clientX, startY: t.clientY, locked: false, lastP: undefined }
      // 测量该类型所有控件宽度（跟手用），缓存后不再重复测量
      if (!this._segW) this._segW = {}
      if (!this._segW[seg]) {
        const q = this.createSelectorQuery()
        q.selectAll(this._segSel(seg)).boundingClientRect()
        q.exec((res) => {
          if (res && res[0]) this._segW[seg] = res[0].map(r => r.width || 0)
        })
      }
    },

    onSegTouchMove(e) {
      const s = this._seg
      if (!s) return
      const t = e.touches[0]
      if (!t) return
      const dx = t.clientX - s.startX
      const dy = t.clientY - s.startY
      if (!s.locked) {
        if (Math.abs(dx) < 6 && Math.abs(dy) < 6) return
        if (Math.abs(dy) > Math.abs(dx)) { s.locked = true; return } // 垂直：交给页面滚动
        s.locked = true
      }
      const widths = this._segW && this._segW[s.seg]
      const w = widths && widths[s.idx]
      if (!w) return
      const segs = s.seg === 'ori' ? 3 : (s.seg === 'md' ? 4 : 2)
      const segPx = w / segs
      const cur = this._segCurrent(s)
      let p = Math.max(0, Math.min(segs - 1, cur + dx / segPx))
      // 平滑磁力（对齐 APP 手感）：进入磁吸区（±40% 段宽）后向档位中心施加拉力，
      // 越接近拉力越大（线性衰减），不瞬移；松手时才完全吸附
      const nearest = Math.round(p)
      const zone = 0.40
      const dist = nearest - p
      if (Math.abs(dist) < zone) {
        p += dist * (1 - Math.abs(dist) / zone)
      }
      s.lastP = p
      this.setData({ ['segDrag.' + s.key]: Math.round(p * 100) })
    },

    onSegTouchEnd() {
      const s = this._seg
      if (!s) return
      this._seg = null
      if (!s.locked || s.lastP === undefined) return
      const target = Math.round(s.lastP) // 吸附到最近档位
      const patch = { ['segDrag.' + s.key]: -1 } // -1 = 清除拖动态，class+transition 归位
      if (s.seg === 'duplex') this._setFileDuplex(s.idx, target >= 1 ? 'on' : 'off')
      else if (s.seg === 'ori') this._setFileImageOrientation(s.idx, target >= 2 ? 'portrait' : (target >= 1 ? 'landscape' : 'auto'))
      else if (s.seg === 'md') this._setFileMdEngine(s.idx, MD_ENGINE_VALUES[Math.max(0, Math.min(MD_ENGINE_VALUES.length - 1, target))])
      else if (s.seg === 'keytype') this._setKeyType(target >= 1 ? 'admin' : 'temp')
      this.setData(patch)
    },

    _segCurrent(s) {
      const f = this.data.selectedFiles[s.idx]
      if (s.seg === 'duplex') return f && f.duplex === 'on' ? 1 : 0
      if (s.seg === 'ori') return f && f.imageOrientation === 'landscape' ? 1 : (f && f.imageOrientation === 'portrait' ? 2 : 0)
      if (s.seg === 'md') {
        const idx = f ? MD_ENGINE_VALUES.indexOf(_mdEngineOf(f)) : 0
        return idx >= 0 ? idx : 0
      }
      return this.data.keyType === 'admin' ? 1 : 0
    },

    onSwTouchStart(e) {
      const key = e.currentTarget.dataset.sw
      const t = e.touches[0]
      if (!t) return
      const on = key === 'cover' ? this.data.coverPage
        : (key === 'delivery' ? this.data.deliveryEnabled
        : (key === 'adminPrint' ? this.data.adminPrintEnabled : this.data.autoPrintEnabled))
      const ratio = (wx.getWindowInfo().windowWidth || 375) / 750
      const maxPx = (key === 'autoPrint' || key === 'adminPrint' ? 47 : 35) * ratio // 对应 wxss 中 switch-on 的 rpx 位移
      this._sw = { key, startX: t.clientX, startY: t.clientY, locked: false, startPx: on ? maxPx : 0, maxPx, lastPx: undefined }
    },

    onSwTouchMove(e) {
      const s = this._sw
      if (!s) return
      const t = e.touches[0]
      if (!t) return
      const dx = t.clientX - s.startX
      const dy = t.clientY - s.startY
      if (!s.locked) {
        if (Math.abs(dx) < 6 && Math.abs(dy) < 6) return
        if (Math.abs(dy) > Math.abs(dx)) { s.locked = true; return }
        s.locked = true
      }
      const px = Math.max(0, Math.min(s.maxPx, s.startPx + dx))
      s.lastPx = px
      this.setData({ ['swDrag.' + s.key]: Math.round(px) })
    },

    onSwTouchEnd() {
      const s = this._sw
      if (!s) return
      this._sw = null
      if (!s.locked || s.lastPx === undefined) return
      const on = s.lastPx > s.maxPx / 2
      const cur = s.key === 'cover' ? this.data.coverPage
        : (s.key === 'delivery' ? this.data.deliveryEnabled
        : (s.key === 'adminPrint' ? this.data.adminPrintEnabled : this.data.autoPrintEnabled))
      const patch = { ['swDrag.' + s.key]: -1 }
      if (on !== cur) {
        if (s.key === 'cover') this.onToggleCoverPage()
        else if (s.key === 'delivery') this.onToggleDelivery()
        else if (s.key === 'adminPrint') this.onAdminPrintToggle()
        else this.onAutoPrintToggle()
      }
      this.setData(patch)
    },

    onDuplexChange(e) {
      this.setData({ duplex: e.currentTarget.dataset.value })
    },

    // ==================== v5: 附加服务参数 ====================

    onToggleDelivery() {
      const next = !this.data.deliveryEnabled
      const loc = this.data.deliveryLocation
      this.setData({
        deliveryEnabled: next,
        deliveryPercent: next ? (this.data.deliveryPercentages[loc] || 0) : 0,
        showDeliveryPicker: false,  // 切换派送时关闭展开的地点列表
      })
      // 派送开关影响地点行，内容高度变化 → 刷新滚动边界
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(400), 400)
    },

    onSelectDeliveryLocation(e) {
      const loc = e.currentTarget.dataset.loc
      const pct = this.data.deliveryPercentages[loc] || 0
      this.setData({
        deliveryLocation: loc,
        deliveryPercent: pct,
        showDeliveryPicker: false,
      })
      // 关闭地点选择器，内容高度变小 → 刷新滚动边界
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(400), 400)
    },

    onToggleDeliveryPicker() {
      this.setData({ showDeliveryPicker: !this.data.showDeliveryPicker })
      // 展开/收起有 350ms 动画，动画完成后重新测量
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(400), 400)
    },

    onSelectUrgency(e) {
      const urg = e.currentTarget.dataset.urg
      const price = this.data.urgencyPrices[urg] || 0
      this.setData({
        urgency: urg,
        urgencyPrice: price,
        showUrgencyPicker: false,
      })
      // 关闭优先级选择器，内容高度变小 → 刷新滚动边界
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(400), 400)
    },

    onToggleUrgencyPicker() {
      this.setData({ showUrgencyPicker: !this.data.showUrgencyPicker })
      // 展开/收起有 350ms 动画，动画完成后重新测量
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(400), 400)
    },

    onToggleCoverPage() {
      // 普通用户强制开启"打印首页"，不允许手动关闭
      if (this.data.userRole === 'user') {
        wx.showToast({ title: '普通用户必须打印首页', icon: 'none' })
        return
      }
      const turningOn = !this.data.coverPage
      this.setData({ coverPage: turningOn })
      if (turningOn) {
        // 打开：价格标签从右侧淡入
        this.setData({ coverPriceVisible: true, coverPriceEntering: true, coverPriceExiting: false })
        setTimeout(() => this.setData({ coverPriceEntering: false }), 350)
      } else {
        // 关闭：价格标签向左淡出，动画结束后移除
        this.setData({ coverPriceExiting: true, coverPriceEntering: false })
        setTimeout(() => {
          this.setData({ coverPriceVisible: false, coverPriceExiting: false })
        }, 300)
      }
      // 首页开关影响"首页费"行，内容高度变化 → 刷新滚动边界
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(400), 400)
    },

    // 首页价格由 /api/pricing 云端配置决定（loadPricing 同步），本地不提供编辑入口

    // ==================== 提交任务 ====================

    onAutoPrintToggle() {
      const turningOn = !this.data.autoPrintEnabled
      this.setData({ autoPrintEnabled: turningOn })
      if (turningOn) {
        // 展开动画：先以 collapsed 初始态渲染，渲染完成后再切 expanded 触发 CSS 过渡
        if (this._scheduleLeaveTimer) { clearTimeout(this._scheduleLeaveTimer); this._scheduleLeaveTimer = null }
        // 选项行随面板整体展开（不单独播动画）：当前模式带选项则直接就位
        this.setData({
          scheduleVisible: true, scheduleAnim: 'collapsed',
          scheduleOptionsVisible: this.data.scheduleMode !== 'now',
          scheduleOptionsAnim: 'expanded',
        }, () => {
          this.setData({ scheduleAnim: 'expanded' })
        })
        // ⚡ 闪电发光 + Canvas 绘制折线电流
        // glowPhase 三态：'' | 'striking' | 'fading' | 'reset'（强制清除）
        this.setData({
          autoPrintGlow: true, glowPhase: 'striking',
          glowStyle: 'text-shadow: 0 0 30rpx #fff, 0 0 12rpx #ffe500, 0 0 6rpx #ff9500;',
        })
        setTimeout(() => {
          this._drawLightningBolts()
          // 350ms 后抖动/闪白结束 → JS 逐帧渐隐（iconShake 0.3s 已结束，shockRing 被隐式截断回到透明）
          setTimeout(() => {
            this.setData({ autoPrintGlow: false })
            this._fadeOutGlow()
          }, 350)
        }, 30)
      } else {
        // 收起动画：先切 collapsed 触发 CSS 过渡，动画结束后再卸载面板
        // （快速重新打开时清掉卸载定时器，避免面板被误卸载）
        this.setData({ scheduleAnim: 'collapsed', scheduleOptionsVisible: false, scheduleOptionsAnim: 'collapsed' })
        if (this._scheduleOptionsTimer) { clearTimeout(this._scheduleOptionsTimer); this._scheduleOptionsTimer = null }
        this._scheduleLeaveTimer = setTimeout(() => {
          this.setData({ scheduleVisible: false })
          this._scheduleLeaveTimer = null
        }, 320)
        // 关闭开关时立即清除光晕
        this._clearGlowCompletely()
        this._stopBreathingGlow()
      }
    },

    onAdminPrintToggle() {
      // 管理员自行打印：自己的订单不计入收益，归属提交者（后端仅管理员角色生效）
      this.setData({ adminPrintEnabled: !this.data.adminPrintEnabled })
    },

    // 打印页入场调度：锚定页面加载时刻，0.5s 起逐 0.1s 递增；结束后清理入场类（切 tab 不重放）
    _scheduleEntrance() {
      const steps = [
        ['logo', 0.5],
        ['statusBar', 0.6],
        ['fileSection', 0.7],
        ['extParams', 0.8],
        ['remark', 0.85],
        ['autoPrint', 0.9],
        ['adminPrint', 1.0],
        ['privacy', 1.05],
        ['submit', 1.1],
      ]
      steps.forEach(([key, at]) => {
        setTimeout(() => {
          this.setData({ ['entered.' + key]: true })
        }, at * 1000)
      })
      // 最后一个槽位 1.1s + 动画 0.5s + 余量 → 清理入场类，防止页面隐藏/重显时动画重放
      setTimeout(() => {
        this.setData({ entranceDone: true })
      }, 1800)
    },

    // 生成"今天(周一)/明天(周二)/后天(周三)"日期选项（仅保留 3 天）
    _buildScheduleDays() {
      const weekNames = ['周日', '周一', '周二', '周三', '周四', '周五', '周六']
      const labels = ['今天', '明天', '后天']
      const list = labels.map((label, i) => {
        const d = new Date()
        d.setDate(d.getDate() + i)
        return `${label}(${weekNames[d.getDay()]})`
      })
      this.setData({ scheduleDays: list })
    },

    // JS 逐帧渐隐 text-shadow（保持与初始 glowStyle 相同的颜色/层数结构，仅缩放 alpha+blur）
    _fadeOutGlow() {
      this.setData({ glowPhase: 'fading' })
      // 三组参数与初始 glowStyle 一一对应：
      //   rgba(255,255,255,?)  ← #fff     blur 30→0
      //   rgba(255,229,0,?)    ← #ffe500  blur 12→0
      //   rgba(255,149,0,?)    ← #ff9500  blur  6→0
      // 三路同步衰减，ease-out 曲线：α=(1-t)², blur=α×初始值
      const MAX = 8
      let step = 0
      const tick = () => {
        const t = step / MAX        // 0.0 → 1.0
        if (t >= 1) {
          this.setData({ glowPhase: 'reset', glowStyle: 'text-shadow: none !important;' })
          this._clearGlowCanvas()
          setTimeout(() => {
            this.setData({ glowPhase: '', glowStyle: '' })
            // 渐隐完毕且开关仍开 → 启动呼吸发光
            if (this.data.autoPrintEnabled) {
              this._startBreathingGlow()
            }
          }, 30)
          return
        }
        const a = (1 - t) * (1 - t)  // ease-out：先快后慢
        const w = Math.round(30 * a)
        const y = Math.round(12 * a)
        const o = Math.round(6 * a)
        this.setData({
          glowStyle: `text-shadow: 0 0 ${w}rpx rgba(255,255,255,${a.toFixed(3)}), 0 0 ${y}rpx rgba(255,229,0,${a.toFixed(3)}), 0 0 ${o}rpx rgba(255,149,0,${a.toFixed(3)});`,
        })
        step++
        setTimeout(tick, 60)
      }
      tick()
    },

    // 清除 Canvas 电流绘制残留
    _clearGlowCanvas() {
      const query = wx.createSelectorQuery()
      query.select('#boltCanvas').fields({ node: true, size: true }).exec((res) => {
        if (!res || !res[0] || !res[0].node) return
        const canvas = res[0].node
        const ctx = canvas.getContext('2d')
        ctx.clearRect(0, 0, canvas.width, canvas.height)
      })
    },

    // 完全清除所有光晕状态
    _clearGlowCompletely() {
      this._stopBreathingGlow()
      this.setData({ glowPhase: '', autoPrintGlow: false, glowStyle: '' })
      this._clearGlowCanvas()
    },

    // ── ON 状态呼吸发光 ──

    // 启动呼吸脉冲（ON 状态下常驻，~3s 周期正弦波）
    _startBreathingGlow() {
      this._stopBreathingGlow()
      let frame = 0
      this._breathTimer = setInterval(() => {
        frame++
        const t = (frame % 30) / 30            // 0.0 → 1.0，周期 30 帧 × 100ms = 3s
        const pulse = 0.5 + 0.5 * Math.sin(t * Math.PI * 2)  // 0.0 → 1.0 正弦
        const alpha = 0.12 + pulse * 0.58       // 0.12 → 0.70
        const blur = 3 + pulse * 10             // 3rpx → 13rpx
        this.setData({
          glowStyle: `text-shadow: 0 0 ${blur * 0.5}rpx rgba(255,255,255,${(alpha * 0.35).toFixed(3)}), 0 0 ${blur}rpx rgba(255,225,0,${alpha.toFixed(3)}), 0 0 ${blur * 2}rpx rgba(255,180,0,${(alpha * 0.5).toFixed(3)});`,
        })
      }, 100)
    },

    // 停止呼吸脉冲
    _stopBreathingGlow() {
      if (this._breathTimer) {
        clearInterval(this._breathTimer)
        this._breathTimer = null
      }
    },

    // Canvas 绘制闪电（随机方向+多级分支，告别均匀触手）
    _drawLightningBolts() {
      const query = wx.createSelectorQuery()
      query.select('#boltCanvas').fields({ node: true, size: true }).exec((res) => {
        if (!res || !res[0] || !res[0].node) return
        const canvas = res[0].node
        const dpr = wx.getWindowInfo().pixelRatio || 2
        const cssW = res[0].width || 100
        const cssH = res[0].height || 100
        canvas.width = cssW * dpr * 2
        canvas.height = cssH * dpr * 2
        const ctx = canvas.getContext('2d')
        ctx.scale(dpr * 2, dpr * 2)
        ctx.imageSmoothingEnabled = true

        const w = cssW, h = cssH, cx = w / 2, cy = h / 2

        const draw = (alpha) => {
          ctx.clearRect(0, 0, w, h)

          // 光晕层：径向渐变
          if (alpha > 0.04) {
            const grad = ctx.createRadialGradient(cx, cy, 1, cx, cy, w * 0.48)
            grad.addColorStop(0, `rgba(255,235,50,${(alpha * 0.40).toFixed(3)})`)
            grad.addColorStop(0.4, `rgba(255,210,0,${(alpha * 0.18).toFixed(3)})`)
            grad.addColorStop(1, 'rgba(255,180,0,0)')
            ctx.fillStyle = grad
            ctx.fillRect(0, 0, w, h)
          }

          ctx.globalAlpha = alpha

          // 2-3 条主干闪电，随机方向/长度
          const mainCount = 2 + Math.round(Math.random())
          for (let i = 0; i < mainCount; i++) {
            const angle = Math.random() * Math.PI * 2
            const len = 13 + Math.random() * 10
            const ex = cx + Math.cos(angle) * len
            const ey = cy + Math.sin(angle) * len
            this._paintFork(ctx, cx, cy, ex, ey, 10, 0, 1.0)
          }

          // 1-2 条次要闪电（更短、更细）
          const subCount = 1 + Math.round(Math.random())
          for (let i = 0; i < subCount; i++) {
            const angle = Math.random() * Math.PI * 2
            const len = 8 + Math.random() * 7
            const ex = cx + Math.cos(angle) * len
            const ey = cy + Math.sin(angle) * len
            this._paintFork(ctx, cx, cy, ex, ey, 8, 0, 0.7)
          }

          ctx.globalAlpha = 1
        }

        draw(1)
        let step = 0
        const steps = 6
        const timer = setInterval(() => {
          step++
          if (step > steps) { clearInterval(timer); return }
          draw(1 - step / steps)
        }, 80)
      })
    },

    // 递归闪电折线（中点位移 + 多级分支，模拟真实放电）
    // thickness 1.0=主干, <1.0=分支（继承上级粗细缩放）
    _paintFork(ctx, x1, y1, x2, y2, displace, depth, thickness) {
      if (displace < 1.5 || depth > 7) {
        ctx.beginPath()
        ctx.moveTo(x1, y1)
        ctx.lineTo(x2, y2)
        // 按深度和厚度调色：主干亮白，分支暖黄
        const t = thickness * (1 - depth * 0.07)
        const alpha = Math.max(0.25, t)
        const colors = [
          `rgba(255,255,255,${alpha.toFixed(3)})`,
          `rgba(255,235,50,${(alpha * 0.92).toFixed(3)})`,
          `rgba(255,200,0,${(alpha * 0.70).toFixed(3)})`,
          `rgba(255,150,50,${(alpha * 0.48).toFixed(3)})`,
        ]
        ctx.strokeStyle = colors[Math.min(depth, colors.length - 1)]
        ctx.lineCap = 'round'
        ctx.lineWidth = Math.max(0.4, thickness * (2.0 - depth * 0.18))
        ctx.stroke()
        return
      }
      // 中点随机偏移（偏移量×1.2 = 更锯齿、更凌厉）
      const jitter = displace * 1.2
      const midX = (x1 + x2) / 2 + (Math.random() - 0.5) * jitter
      const midY = (y1 + y2) / 2 + (Math.random() - 0.5) * jitter
      // 递归两段
      this._paintFork(ctx, x1, y1, midX, midY, displace * 0.55, depth + 1, thickness)
      this._paintFork(ctx, midX, midY, x2, y2, displace * 0.55, depth + 1, thickness)
      // 分叉分支（中级深度、较高概率）
      if (Math.random() < 0.35 && depth < 4 && depth > 0) {
        const bx = midX + (Math.random() - 0.5) * displace * 2.0
        const by = midY + (Math.random() - 0.5) * displace * 2.0
        this._paintFork(ctx, midX, midY, bx, by, displace * 0.3, depth + 2, thickness * 0.55)
      }
      // 尖端二次分叉（低级深度、较低概率）
      if (Math.random() < 0.15 && depth < 3 && depth > 1) {
        const tx = x2 + (Math.random() - 0.5) * displace * 1.5
        const ty = y2 + (Math.random() - 0.5) * displace * 1.5
        this._paintFork(ctx, x2, y2, tx, ty, displace * 0.2, depth + 3, thickness * 0.4)
      }
    },

    // ==================== 无障碍打印预约（开始方式） ====================

    onScheduleMode(e) {
      const mode = (e.currentTarget.dataset.mode || 'now')
      if (mode === this.data.scheduleMode) return  // 重复点击当前模式：无操作
      const hadOptions = this.data.scheduleMode !== 'now'
      const willHaveOptions = mode !== 'now'
      const refresh = () => {
        this._scheduleMeasure()
        setTimeout(() => this._scheduleMeasure(400), 400)
      }
      if (hadOptions && willHaveOptions) {
        // 收起旧选项行 → 切换模式 → 展开新选项行（两阶段，高度自然过渡）
        this.setData({ scheduleOptionsAnim: 'collapsed' })
        if (this._scheduleOptionsTimer) { clearTimeout(this._scheduleOptionsTimer); this._scheduleOptionsTimer = null }
        this._scheduleOptionsTimer = setTimeout(() => {
          this._scheduleOptionsTimer = null
          this.setData({ scheduleMode: mode, scheduleOptionsVisible: true, scheduleOptionsAnim: 'collapsed' }, () => {
            this.setData({ scheduleOptionsAnim: 'expanded' })
          })
          refresh()
        }, 260)
      } else if (hadOptions && !willHaveOptions) {
        // 收起旧选项行 → 卸载（切到"立即开始"）
        this.setData({ scheduleOptionsAnim: 'collapsed' })
        if (this._scheduleOptionsTimer) { clearTimeout(this._scheduleOptionsTimer); this._scheduleOptionsTimer = null }
        this._scheduleOptionsTimer = setTimeout(() => {
          this._scheduleOptionsTimer = null
          this.setData({ scheduleMode: mode, scheduleOptionsVisible: false, scheduleOptionsAnim: 'collapsed' })
          refresh()
        }, 260)
      } else {
        // 从"立即开始"切到带选项模式：直接展开
        this.setData({ scheduleMode: mode, scheduleOptionsVisible: true, scheduleOptionsAnim: 'collapsed' }, () => {
          this.setData({ scheduleOptionsAnim: 'expanded' })
        })
        refresh()
      }
    },

    // ── 自定义日期选择弹窗 ──

    onOpenScheduleDayPicker() {
      if (this.data.modalClosing) return
      this.setData({ showScheduleDayPicker: true })
    },

    onSelectScheduleDay(e) {
      if (this.data.modalClosing) return
      // 先播退出动画再关闭（与取消按钮一致的 sheetSpringOut）
      this.setData({
        scheduleDayIndex: Number(e.currentTarget.dataset.index),
        modalClosing: true,
      })
      setTimeout(() => {
        this.setData({ showScheduleDayPicker: false, modalClosing: false })
      }, 180)
    },

    onCloseScheduleDayPicker() {
      if (this.data.modalClosing) return
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showScheduleDayPicker: false, modalClosing: false })
      }, 180)
    },

    // ── 自定义时间选择弹窗（自研 scroll-view 双列滚轮） ──

    // 分钟列构建（数组元素即真实分钟字符串，索引即滚轮格位）：
    // 非今天 → 00-59 全量；今天 → 选中小时为当前小时时仅 curMin+1..59，未来小时全量
    _buildMinuteItems(hourIndex, isToday, hourStart, minuteStart) {
      const full = Array.from({ length: 60 }, (_, i) => String(i).padStart(2, '0'))
      if (!isToday) return full
      if (hourStart + hourIndex > this.data.curHour) return full
      return Array.from({ length: 59 - this.data.curMin }, (_, i) => String(minuteStart + i).padStart(2, '0'))
    },

    onOpenScheduleTimePicker() {
      if (this.data.modalClosing) return
      const now = new Date()
      const curHour = now.getHours()
      const curMin = now.getMinutes()
      const isToday = this.data.scheduleDayIndex === 0
      // 今天：已过时间直接删除（不渲染）→ 分钟从 curMin+1 起；
      // curMin=59 时当前小时无可用分钟，小时列从 curHour+1 起
      let hourStart = 0
      let minuteStart = 0
      if (isToday) {
        minuteStart = curMin + 1
        if (minuteStart > 59) {
          minuteStart = 0
          hourStart = curHour + 1
          if (hourStart > 23) {
            wx.showToast({ title: '今天已无可用时间，请选择明天', icon: 'none', duration: 2500 })
            return
          }
        } else {
          hourStart = curHour
        }
      }
      const hourItems = Array.from({ length: 24 - hourStart }, (_, i) => String(hourStart + i).padStart(2, '0'))
      // 初始选中：已有选择且仍可用则保留，否则最早可用（小时列第 0 项）
      let hi = 0
      let mi = 0
      const t = (this.data.scheduleTime || '').match(/^(\d{1,2}):(\d{2})$/)
      if (t) {
        const selH = parseInt(t[1], 10)
        const selM = parseInt(t[2], 10)
        if (selH >= hourStart && selH <= 23 && selM <= 59) {
          hi = selH - hourStart
          const mStart = (isToday && selH === curHour) ? minuteStart : 0
          if (selM >= mStart) mi = selM - mStart
        }
      }
      const minuteItems = this._buildMinuteItems(hi, isToday, hourStart, minuteStart)
      if (mi >= minuteItems.length) mi = 0
      const itemPx = this._wheelItemPx()
      // 手势态整体复位（只存实例字段，不进 data）：_wheelCascadeHi = 上次做分钟级联时的小时索引
      this._wheels = {}
      this._wheelEpsToggle = false
      this._wheelCascadeHi = hi
      const hst = this._wheelState('hour')
      const mst = this._wheelState('minute')
      // top=-1：还不知道真实位置，等第一个 scroll 事件报回来（见 _wheelSettle）
      hst.idx = hi; hst.top = -1; hst.snapping = true
      mst.idx = mi; mst.top = -1; mst.snapping = true
      // 无障碍打印 ON 时页面每 100ms 有一次「呼吸光晕」setData（_startBreathingGlow）。弹窗
      // 打开期间它只会白白重渲染整个页面（picker-view 时代这正是「极慢滑动仍闪烁」的来源），
      // 先停掉；光晕在遮罩后面本来也看不见，关窗再续。
      this._stopBreathingGlow()
      this.setData({
        showScheduleTimePicker: true,
        hourItems,
        minuteItems,
        hourWheelIndex: hi,
        minuteWheelIndex: mi,
        // 首次定位直落（不做动画）：位置 = 索引 × 一格高，与「居中第 i 项」的式子一致
        hourWheelTop: hi * itemPx,
        hourWheelAnim: false,
        minuteWheelTop: mi * itemPx,
        minuteWheelAnim: false,
        curHour,
        curMin,
        hourStart,
        minuteStart,
      })
      // wx:if 刚插入时首帧的 scroll-top 可能被吞掉 → 布局落定后校验一次，没生效就补写
      setTimeout(() => {
        this._wheelSettle('hour', hi)
        this._wheelSettle('minute', mi)
      }, WHEEL_SETTLE_MS)
    },

    // ── 自研滚轮引擎（scroll-view 原生滚动 + 松手吸附） ──
    //
    // 为什么换掉官方 picker-view（第二轮反馈「极慢滑动依旧会闪烁」之后查明的结论）：
    //   picker-view 的 value 是「让原生列滚到该索引」的**指令**，不是可回读的状态。页面只要
    //   发生一次重渲染（无障碍打印 ON 期间每 100ms 一次的呼吸光晕 setData 就是），原生列就
    //   会把当前绑定的 value 重新应用一次 —— 手指还按着也会被拽回去：
    //     · 慢滑：列在「手指位置」与「绑定的 value」之间一跳一跳地闪，越慢越明显；
    //     · 点未选中的数字：原生点选只改高亮，随即被拽回 ⇒ 看起来点了没反应。
    //   官方文档也写明「目前滚动过程中 bind:pickstart、bind:pickend 会被触发多次」，所以靠
    //   pickend 决定何时写回 value 从原理上就不成立（上一轮只去掉「手势中写 value」，仍会闪）。
    //   scroll-view 是普通 DOM 滚动容器：贴合/惯性/边界全交给原生滚动，JS 不参与手势，只在
    //   【手指离开且静止 WHEEL_SNAP_IDLE_MS 之后】setData 一次，把列平滑吸附到最近一格
    //   （与 android_app/www/print.js 的 buildWheel 同构，App 侧这个手感已验收为正常）。
    // [WHEEL-ZERO-SETDATA] 不变量标记：手势期间一次 setData 都不许发，验收脚本按这个 ASCII 标记定位

    // 一格的高度（px）：rpx→px 折算，必须与 wxss 的 .wheel-item 高度一致
    _wheelItemPx() {
      let winW = 375
      try {
        const info = wx.getWindowInfo ? wx.getWindowInfo() : wx.getSystemInfoSync()
        if (info && info.windowWidth) winW = info.windowWidth
      } catch (e) { /* 取不到就按 375 宽折算 */ }
      return WHEEL_ITEM_RPX * winW / 750
    },

    // 每列的手势态（只存实例，绝不进 data —— 进 data 就等于每次都要 setData）
    _wheelState(name) {
      if (!this._wheels) this._wheels = {}
      if (!this._wheels[name]) {
        this._wheels[name] = {
          top: -1,          // 最近一次 scroll 事件报的 scrollTop（px）；-1 = 还不知道
          idx: 0,           // 由 top 折算出的最近格索引
          touching: false,  // 手指还在屏幕上
          snapping: false,  // 程序化吸附动画进行中（期间不再排吸附，免得自己跟自己抢）
          snapTimer: null,
          lockTimer: null,
          alignTimer: null,
          lastScrollAt: 0,  // 最近一次 bindscroll 的时间戳（判「这一列真的停了没有」）
        }
      }
      return this._wheels[name]
    },

    _wheelCount(name) {
      const col = WHEEL_COLUMNS[name]
      const items = (col && this.data[col.items]) || []
      return items.length
    },

    // 实测几何（一次 SelectorQuery 量出来，缓存到实例；弹窗关闭即失效）：
    //   pitch  = 相邻两格中心在内容坐标里的间距（真机一格多高）
    //   c0     = 第 0 格中心在内容坐标里的位置
    //   viewH  = 滚动视口高度
    // 为什么必须实测：居中第 i 项的 scrollTop 理论上 = pad + i*pitch + pitch/2 - view/2，
    // 当 pad = (view - pitch)/2 时化简成 i*pitch。这个化简只在「真机 pitch 恰好等于
    // 88rpx×winW/750」时成立；真机 rpx 折算/取整只要差一点点，第 i 格就偏 i×差值 ——
    // 正是用户 2026-11-26 反馈的「错位是累积的」；而滚到最底时 scrollTop 被钳在 maxScroll
    // =（N−1)×pitch，钳位值恰好等于最后一格的正中，于是「到底部反而没有错位」。
    _wheelGeom(name) {
      return (this._wheelGeoms && this._wheelGeoms[name]) || null
    },

    _wheelMeasure(name, cb) {
      const col = WHEEL_COLUMNS[name]
      const fallback = () => { if (cb) cb(this._wheelGeom(name), null) }
      if (!col) return fallback()
      let q = null
      try {
        // Page 自带 createSelectorQuery()，返回的查询已经绑定本页（不要再多调 in(this)）
        q = (typeof this.createSelectorQuery === 'function')
          ? this.createSelectorQuery()
          : wx.createSelectorQuery()
      } catch (e) { return fallback() }
      if (!q || typeof q.select !== 'function') return fallback()
      const done = (resList) => {
        const colRect = resList && resList[0]
        const items = resList && resList[1]
        const off = resList && resList[2]
        const scrollTop = (off && typeof off.scrollTop === 'number') ? off.scrollTop : null
        const scrollHeight = (off && typeof off.scrollHeight === 'number') ? off.scrollHeight : null
        const geom = this._wheelStoreGeom(name, colRect, items, scrollTop, scrollHeight)
        if (!geom) return fallback()
        if (cb) cb(geom, scrollTop)
      }
      try {
        // ⚠ selectAll 必须挂在 query 上：query.select('#id').selectAll(...) 在真机上抛
        // TypeError（NodesRef 没有 selectAll），会被下面的 catch 吃掉 ⇒ 静默退回公式估算。
        // 所以用「每列专属 class」来取这一列的格子，见 WHEEL_COLUMNS.itemClass 的注释。
        q.select('#' + col.dom).boundingClientRect()
        q.selectAll('.' + col.itemClass).boundingClientRect()
        q.select('#' + col.dom).scrollOffset()
        q.exec(done)
      } catch (e) { fallback() }
    },

    // 把一次测量结果落成几何缓存；量不到（弹窗刚开、列还没布局好）返回 null
    _wheelStoreGeom(name, colRect, items, scrollTop, scrollHeight) {
      if (!colRect || !colRect.height) return null
      if (!items || !items.length || !items[0] || !items[0].height) return null
      if (!(typeof scrollTop === 'number' && scrollTop >= 0)) return null
      // 每格中心换算到「内容坐标」：视口坐标 − 列顶 + 当前 scrollTop
      const centers = []
      for (let i = 0; i < items.length; i++) {
        const it = items[i]
        if (!it || typeof it.top !== 'number') continue
        centers.push((it.top - colRect.top) + scrollTop + (it.height || 0) / 2)
      }
      if (!centers.length) return null
      // 平均间距：真机 rpx 折算可能让每格高在 46/46.1/46.2 之间抖动，
      // 只取第一对相邻差会把这点抖动带进「第 40 格」，所以用首尾跨度除以间隔数。
      let pitch = 0
      if (centers.length >= 2) pitch = (centers[centers.length - 1] - centers[0]) / (centers.length - 1)
      if (!(pitch > 1)) pitch = this._wheelItemPx()
      if (!(pitch > 0)) return null
      // centers 整份留着：落点直接取「实测的该格中心」，连平均 pitch 的残差也不留
      const geom = { pitch, c0: centers[0], viewH: colRect.height, n: centers.length, centers }
      // 内容能滚到哪儿：maxScroll 决定了最后一格能不能真的居中。
      // 最后一格的 centered 位置恒等于 maxScroll（只要 pad=(view−pitch)/2），真机上这条
      // 关系一旦有偏差，末尾几格的索引就会差一格（用户 2026-11-26:「58 时刚好偏一格，59 选不到」）。
      if (typeof scrollHeight === 'number' && scrollHeight > colRect.height) {
        geom.maxScroll = scrollHeight - colRect.height
      }
      if (!this._wheelGeoms) this._wheelGeoms = {}
      this._wheelGeoms[name] = geom
      return geom
    },

    // 让第 idx 格居中的 scrollTop（有实测用实测，没有就退回公式）
    // 有 centers 时直接取「该格实测中心」，不再用「c0 + i×pitch」线性外推
    _wheelTarget(name, idx) {
      const g = this._wheelGeom(name)
      let top = null
      if (g) {
        if (g.centers && idx >= 0 && idx < g.centers.length) top = g.centers[idx] - g.viewH / 2
        else if (g.pitch) top = g.c0 + idx * g.pitch - g.viewH / 2
      }
      if (top == null) top = idx * this._wheelItemPx()
      // 真机能滚到的最大位置：超了内核会自己钳住，我们按钳后的值算，落点才和「看到的那一格」一致
      if (g && typeof g.maxScroll === 'number') top = Math.max(0, Math.min(g.maxScroll, top))
      return top
    },

    // scrollTop → 最近格索引（同样优先用实测中心，避免「索引算错一格」）
    _wheelIndexAt(name, top) {
      const n = this._wheelCount(name)
      if (n <= 0) return 0
      const g = this._wheelGeom(name)
      // 滚到最底 ⇒ 一定是最后一格。这条比「就近取中心」更硬：底部留白 =（视口 − 单格）/2，
      // 所以 maxScroll 处最后一格恰好居中；而按估算 pitch 折算会算出倒数第二格
      // （2026-11-26 用户现场：「显示的是 59，确定出来是 58，59 永远选不到」）。
      if (g && typeof g.maxScroll === 'number' && top >= g.maxScroll - 0.5) return n - 1
      if (g && g.centers && g.centers.length) {
        const want = top + g.viewH / 2
        let best = 0
        let bestD = Infinity
        const last = Math.min(g.centers.length, n) - 1
        for (let i = 0; i <= last; i++) {
          const d = Math.abs(g.centers[i] - want)
          if (d < bestD) { bestD = d; best = i }
        }
        return Math.max(0, Math.min(n - 1, best))
      }
      if (g && g.pitch) {
        const idx = Math.round((top + g.viewH / 2 - g.c0) / g.pitch)
        return Math.max(0, Math.min(n - 1, idx))
      }
      const itemPx = this._wheelItemPx()
      if (!itemPx) return 0
      return Math.max(0, Math.min(n - 1, Math.round(top / itemPx)))
    },

    // 写回一次位置：**全文件唯一允许写 scroll-top 的地方**。
    // eps 抖动：scroll-view 的 scroll-top 值不变就不会重新滚动，而「同值重复吸附」很常见
    // （点已居中的数字、拖动后又回到原位）⇒ 每次写回在 0 / 0.01px 之间交替，肉眼无差。
    _wheelCommit(name, idx, opts) {
      const col = WHEEL_COLUMNS[name]
      if (!col) return
      const n = this._wheelCount(name)
      if (n <= 0) return
      const st = this._wheelState(name)
      const next = Math.max(0, Math.min(n - 1, idx | 0))
      // topPx：校准路径按「实测偏差」给出的精确 scrollTop；否则用实测几何算的目标位置
      const topPx = (opts && typeof opts.topPx === 'number') ? opts.topPx : this._wheelTarget(name, next)
      this._wheelEpsToggle = !this._wheelEpsToggle
      const patch = (opts && opts.patch) || {}
      const animate = !(opts && opts.animate === false)
      st.idx = next
      st.top = topPx
      st.snapping = animate
      if (st.lockTimer) clearTimeout(st.lockTimer)
      st.lockTimer = setTimeout(() => {
        st.snapping = false
        st.lockTimer = null
      }, WHEEL_SNAP_LOCK_MS)
      patch[col.top] = topPx + (this._wheelEpsToggle ? 0.01 : 0)
      patch[col.anim] = animate
      patch[col.index] = next
      this.setData(patch)
      // 落点校准：动画跑完量一次真实位置（noAlign 时由调用方自己安排，避免自我递归）
      if (!(opts && opts.noAlign)) this._wheelScheduleAlign(name)
    },

    _wheelScheduleSnap(name) {
      const st = this._wheelState(name)
      if (st.snapTimer) clearTimeout(st.snapTimer)
      st.snapTimer = setTimeout(() => {
        st.snapTimer = null
        this._wheelSnap(name)
      }, WHEEL_SNAP_IDLE_MS)
    },

    // 静止后吸附：手势结束之后**唯一**该 setData 的时机。
    // 先量一次真实几何再算目标位置 —— 「一格多高」用实测值，第 i 格才不会偏 i×差值。
    _wheelSnap(name) {
      const st = this._wheelState(name)
      if (st.touching) return
      const n = this._wheelCount(name)
      if (n <= 0) return
      this._wheelMeasure(name, (geom, measuredTop) => {
        if (st.touching) return
        // 目标格按「量到的这一刻的位置」推，不用几毫秒前的 st.idx：
        // 量测是异步的，中间来一帧 bindscroll 就会让 st.idx 落后一格（吸附到隔壁）。
        const top = (typeof measuredTop === 'number' && measuredTop >= 0) ? measuredTop : st.top
        const idx = Math.max(0, Math.min(n - 1, this._wheelIndexAt(name, top)))
        if (name === 'hour') { this._wheelSnapHour(idx); return }
        this._wheelCommit(name, idx)
      })
    },

    // 小时列吸附后做级联：今天且换到「当前小时」时，分钟列只剩可用分钟。
    // 级联只在吸附时做 —— 拖动中重建分钟列等于整列跳位。
    _wheelSnapHour(idx) {
      if (this.data.scheduleDayIndex !== 0 || idx === this._wheelCascadeHi) {
        this._wheelCommit('hour', idx)
        return
      }
      this._wheelCascadeHi = idx
      const minuteItems = this._buildMinuteItems(idx, true, this.data.hourStart, this.data.minuteStart)
      const mst = this._wheelState('minute')
      if (mst.snapTimer) { clearTimeout(mst.snapTimer); mst.snapTimer = null }
      mst.idx = 0
      // 分钟列内容整体换掉 + 位置落回第 1 个可用分钟（与小时列同一次 setData，避免重建时先抖）
      this._wheelCommit('hour', idx, { patch: { minuteItems } })
      this._wheelCommit('minute', 0, { animate: false })
    },

    // 弹窗首帧后校验首次定位：先量真实几何与世界位置，按实测目标位置落位（量不到才退回公式）
    _wheelSettle(name, idx) {
      const st = this._wheelState(name)
      st.snapping = false
      if (st.lockTimer) { clearTimeout(st.lockTimer); st.lockTimer = null }
      this._wheelMeasure(name, (geom, measuredTop) => {
        if (st.touching) return
        const want = this._wheelTarget(name, idx)
        const top = (typeof measuredTop === 'number' && measuredTop >= 0) ? measuredTop : st.top
        const itemPx = this._wheelItemPx() || 1
        if (!(top >= 0) || Math.abs(top - want) > itemPx * 0.5) {
          this._wheelCommit(name, idx, { animate: false, topPx: want })
        }
        // 首帧定位同样要校准：用户看到的「停歪了」最初就是开窗那一刻落下的位置
        this._wheelScheduleAlign(name)
      })
    },

    // 这一列是不是「真的停了」：手指不在、没有我们的吸附动画、且 WHEEL_ALIGN_IDLE_MS 内没有 bindscroll。
    // 为什么必须等停：动画还在跑的时候量到的 item.top 是半路位置，按它补正等于把「半路的差」
    // 当成「落点的差」写回去 —— 用户 2026-11-26 14:18 的四张截图就是这种「偏差不累积、每次
    // 大小还不一样」的形态（真机上平滑滚动动辄 300~600ms，360ms 一次的量法量在半路上）。
    _wheelIdleFor(name, idleMs) {
      const st = this._wheelState(name)
      if (st.touching || st.snapping) return false
      if (st.lastScrollAt && (Date.now() - st.lastScrollAt) < idleMs) return false
      return true
    },

    _wheelScheduleAlign(name) {
      if (!this._wheelModalOpen(name)) return
      const st = this._wheelState(name)
      if (st.alignTimer) clearTimeout(st.alignTimer)
      st.alignTimer = setTimeout(() => {
        st.alignTimer = null
        this._wheelAlign(name, 0)
      }, WHEEL_ALIGN_DELAY_MS)
    },

    // 弹窗还开着吗？（关掉的弹窗不再校准：列已经销毁，写 scroll-top 没有意义）
    _wheelModalOpen(name) {
      const flag = (name === 'hour' || name === 'minute')
        ? 'showScheduleTimePicker'
        : 'showScheduleCountdownPicker'
      return !!this.data[flag]
    },

    // 落点校准（手势之外的只读测量）：量「目标格中心」与「视口中心」的差，差多少补多少。
    // 为什么必须量而不是算：公式 top = i × 一格高 成立的前提是「item 恰好 88rpx、留白恰好
    // 176rpx、内核对 scrollTop 不做取整、动画恰好落在目标值」—— 真机上这四条都可能差一点点，
    // 表现为「数字停在中心偏上/偏下，而且偏移有规律」（用户 2026-11-26 反馈）。
    // 这里用 boundingClientRect 拿真实位置（App 侧 buildWheel 也是这么做的），
    // 只读 DOM + 最多补写两次，且永远发生在手指离开之后（[WHEEL-ZERO-SETDATA] 不受影响）。
    _wheelAlign(name, attempt) {
      const col = WHEEL_COLUMNS[name]
      if (!col) return
      if (!this._wheelModalOpen(name)) return            // 弹窗已关：列没了，别补写
      const st = this._wheelState(name)
      if (st.touching) return
      // 先等「真的停下」再量：量半路位置只会把错的偏差写回去
      if (!this._wheelIdleFor(name, WHEEL_ALIGN_IDLE_MS)) {
        if (attempt < WHEEL_ALIGN_TRIES) {
          setTimeout(() => this._wheelAlign(name, attempt + 1), WHEEL_ALIGN_RETRY_MS)
        }
        return
      }
      let q = null
      try {
        // Page 自带 createSelectorQuery()，返回的查询已经绑定本页（不要再多调 in(this)：
        // in() 是给自定义组件用的，传 Page 实例在真机上可能被判非法参数）。
        q = (typeof this.createSelectorQuery === 'function')
          ? this.createSelectorQuery()
          : wx.createSelectorQuery()
      } catch (e) { return }
      if (!q || typeof q.select !== 'function') return
      const done = (resList) => {
        const colRect = resList && resList[0]
        const items = resList && resList[1]
        const off = resList && resList[2]
        const cur = (off && typeof off.scrollTop === 'number') ? off.scrollTop : st.top
        const geom = (colRect && items && items.length && typeof cur === 'number' && cur >= 0)
          ? this._wheelStoreGeom(name, colRect, items, cur) : null
        if (!geom) {
          if (attempt < WHEEL_ALIGN_TRIES) setTimeout(() => this._wheelAlign(name, attempt + 1), 160)
          return
        }
        // 目标格「按这一刻离视口中心最近的那一格」重新推，不用排定时器时的旧索引：
        // 用户看到的中心格就是它，按旧索引补正等于把另一格拉到中心（就出「数字没停中间」）。
        const idx = this._wheelIndexAt(name, cur)
        const item = items[idx]
        if (!item || !item.height) return
        st.idx = idx
        const delta = (item.top + item.height / 2) - (colRect.top + colRect.height / 2)
        if (Math.abs(delta) <= WHEEL_ALIGN_EPS) return             // 已经居中，收手
        this._wheelCommit(name, idx, {
          topPx: cur + delta,
          animate: Math.abs(delta) > 3,                             // 小偏差直接落位，别肉眼看见「再弹一下」
          noAlign: true,
        })
        // 补写之后再看一眼（最多两次，避免量不到就无限纠）
        if (attempt < 1) setTimeout(() => this._wheelAlign(name, attempt + 1), WHEEL_ALIGN_DELAY_MS)
      }
      try {
        // 同 _wheelMeasure：selectAll 必须挂 query，不能接在 select() 后面
        q.select('#' + col.dom).boundingClientRect()
        q.selectAll('.' + col.itemClass).boundingClientRect()
        q.select('#' + col.dom).scrollOffset()
        q.exec(done)
      } catch (e) { /* 量不到就算了，下一次吸附再试 */ }
    },

    // 关窗时清掉所有还在跑的吸附定时器（弹窗销毁后再 setData 没有意义）
    _wheelReleaseAll() {
      // 实测几何跟着弹窗一起作废：下次开窗重新量（窗口尺寸/布局都可能变）
      this._wheelGeoms = null
      const wheels = this._wheels || {}
      Object.keys(wheels).forEach((name) => {
        const st = wheels[name]
        if (st.snapTimer) { clearTimeout(st.snapTimer); st.snapTimer = null }
        if (st.lockTimer) { clearTimeout(st.lockTimer); st.lockTimer = null }
        if (st.alignTimer) { clearTimeout(st.alignTimer); st.alignTimer = null }
        st.touching = false
        st.snapping = false
      })
    },

    // 滚动事件：只把位置记进实例字段。
    // ⚠ 这里**一个 setData 都不许发**（发一次 = 整页重渲染，列可能被拽回旧 scroll-top，
    //    慢滑又开始闪）。吸附推迟到「静止 WHEEL_SNAP_IDLE_MS」之后，见 _wheelSnap。
    onWheelScroll(e) {
      const ds = (e && e.currentTarget && e.currentTarget.dataset) || {}
      const name = ds.wheel
      if (!name || !WHEEL_COLUMNS[name]) return
      const st = this._wheelState(name)
      const top = e.detail && e.detail.scrollTop
      if (typeof top === 'number') st.top = top
      st.idx = this._wheelIndexAt(name, st.top)
      st.lastScrollAt = Date.now()
      // 手指还在屏幕上、或吸附动画正在跑：不排吸附
      if (st.touching || st.snapping) return
      this._wheelScheduleSnap(name)
    },

    onWheelTouchStart(e) {
      const ds = (e && e.currentTarget && e.currentTarget.dataset) || {}
      const name = ds.wheel
      if (!name || !WHEEL_COLUMNS[name]) return
      const st = this._wheelState(name)
      st.touching = true
      st.snapping = false
      if (st.snapTimer) { clearTimeout(st.snapTimer); st.snapTimer = null }
      if (st.lockTimer) { clearTimeout(st.lockTimer); st.lockTimer = null }
      // 手指一落下就作废排着的落点校准：用户接手了，别在拖动中补写位置
      if (st.alignTimer) { clearTimeout(st.alignTimer); st.alignTimer = null }
    },

    onWheelTouchEnd(e) {
      const ds = (e && e.currentTarget && e.currentTarget.dataset) || {}
      const name = ds.wheel
      if (!name || !WHEEL_COLUMNS[name]) return
      const st = this._wheelState(name)
      st.touching = false
      // 惯性还在滚 ⇒ 每个 scroll 事件都会重置这个定时器，真正停下才吸附
      this._wheelScheduleSnap(name)
    },

    // 点某一格：平滑滚到那一格。
    // （「点未选中的数字只高亮、列表不滚」在这个实现里天然不存在：点选 = 一次显式定位）
    onWheelTap(e) {
      const ds = (e && e.currentTarget && e.currentTarget.dataset) || {}
      const name = ds.wheel
      if (!name || !WHEEL_COLUMNS[name]) return
      const idx = parseInt(ds.index, 10)
      if (!(idx >= 0)) return
      const st = this._wheelState(name)
      st.touching = false
      if (st.snapTimer) { clearTimeout(st.snapTimer); st.snapTimer = null }
      if (st.lockTimer) { clearTimeout(st.lockTimer); st.lockTimer = null }
      if (st.alignTimer) { clearTimeout(st.alignTimer); st.alignTimer = null }
      if (name === 'hour') { this._wheelSnapHour(idx); return }
      this._wheelCommit(name, idx)
    },

    onConfirmScheduleTime() {
      // 数组元素即真实时间字符串（已过时间已被裁剪，无需额外校验）
      // 索引以滚轮态为准（手势中只写实例字段，data 里的索引要等吸附后才更新）
      const hs = this._wheelState('hour')
      const ms = this._wheelState('minute')
      const hi = typeof hs.idx === 'number' ? hs.idx : this.data.hourWheelIndex
      const mi = typeof ms.idx === 'number' ? ms.idx : this.data.minuteWheelIndex
      const hh = this.data.hourItems[hi]
      const mm = this.data.minuteItems[mi]
      if (!hh || !mm) {
        wx.showToast({ title: '请选择有效时间', icon: 'none', duration: 2000 })
        return
      }
      this.setData({ scheduleTime: `${hh}:${mm}` })
      this.onCloseScheduleTimePicker()
    },

    onCloseScheduleTimePicker() {
      if (this.data.modalClosing) return
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showScheduleTimePicker: false, modalClosing: false })
        this._wheelReleaseAll()
        // 弹窗期间停掉的呼吸光晕在这里续上（无障碍打印仍开着才续）
        if (this.data.autoPrintEnabled) this._startBreathingGlow()
      }, 180)
    },

    // ── 倒计时选择弹窗（分 + 秒，范围 00-59，复用"指定时间"同款滚轮引擎） ──

    onOpenScheduleCountdownPicker() {
      if (this.data.modalClosing) return
      const mi = Math.min(Math.max(parseInt(this.data.countdownMin, 10) || 0, 0), 59)
      const si = Math.min(Math.max(parseInt(this.data.countdownSec, 10) || 0, 0), 59)
      const itemPx = this._wheelItemPx()
      this._wheels = {}
      this._wheelEpsToggle = false
      const mst = this._wheelState('cdMin')
      const sst = this._wheelState('cdSec')
      mst.idx = mi; mst.top = -1; mst.snapping = true
      sst.idx = si; sst.top = -1; sst.snapping = true
      // 同「指定时间」：弹窗期间停掉 100ms 一次的呼吸光晕 setData
      this._stopBreathingGlow()
      this.setData({
        showScheduleCountdownPicker: true,
        countdownMinWheelIndex: mi,
        countdownSecWheelIndex: si,
        cdMinWheelTop: mi * itemPx,
        cdMinWheelAnim: false,
        cdSecWheelTop: si * itemPx,
        cdSecWheelAnim: false,
      })
      setTimeout(() => {
        this._wheelSettle('cdMin', mi)
        this._wheelSettle('cdSec', si)
      }, WHEEL_SETTLE_MS)
    },

    onConfirmScheduleCountdown() {
      // 索引以滚轮态为准（手势中只写实例字段，data 里的索引要等吸附后才更新）
      const ms = this._wheelState('cdMin')
      const ss = this._wheelState('cdSec')
      const mi = typeof ms.idx === 'number' ? ms.idx : this.data.countdownMinWheelIndex
      const si = typeof ss.idx === 'number' ? ss.idx : this.data.countdownSecWheelIndex
      if (mi == null || si == null) {
        wx.showToast({ title: '请选择有效倒计时', icon: 'none', duration: 2000 })
        return
      }
      this.setData({ countdownMin: mi, countdownSec: si })
      this.onCloseScheduleCountdownPicker()
    },

    onCloseScheduleCountdownPicker() {
      if (this.data.modalClosing) return
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showScheduleCountdownPicker: false, modalClosing: false })
        this._wheelReleaseAll()
        if (this.data.autoPrintEnabled) this._startBreathingGlow()
      }, 180)
    },

    // 预约校验：返回错误文案（空串 = 通过）
    _validateSchedule() {
      if (!this.data.autoPrintEnabled) return ''
      const { scheduleMode } = this.data
      if (scheduleMode === 'at') {
        const time = (this.data.scheduleTime || '').trim()
        if (!time) return '请选择预约时间'
        const m = /^(\d{1,2}):(\d{2})$/.exec(time)
        if (!m) return '预约时间格式不正确'
        const hh = parseInt(m[1], 10)
        const mm = parseInt(m[2], 10)
        if (hh > 23 || mm > 59) return '预约时间格式不正确'
        // 客户端时钟不可信：不在此判断"预约时间已过"，由服务端校验，400 响应透传服务端 message
        return ''
      }
      if (scheduleMode === 'countdown') {
        const min = parseInt(this.data.countdownMin, 10) || 0
        const sec = parseInt(this.data.countdownSec, 10) || 0
        if (min > 59 || sec > 59) return '倒计时时长无效'
        if (min === 0 && sec === 0) return '倒计时时长必须大于 0'
        return ''
      }
      return ''
    },

    // 预约成功提示文案
    _scheduleDisplayText() {
      if (!this.data.autoPrintEnabled) return ''
      if (this.data.scheduleMode === 'now') return '立即开始打印'
      if (this.data.scheduleMode === 'at') {
        return `${this.data.scheduleDays[this.data.scheduleDayIndex]} ${this.data.scheduleTime} 开始打印`
      }
      const min = parseInt(this.data.countdownMin, 10) || 0
      const sec = parseInt(this.data.countdownSec, 10) || 0
      return `${min} 分 ${sec} 秒后开始打印`
    },

    // 估算备注文本行数（不依赖 textarea 可见行数——固定高度时 bindlinechange 返回可见行数，
    // 超过后不再增长导致卡片不延伸；此处按内容宽度/字号换算折行行数，宁大勿小）
    _estimateRemarkLines(text) {
      if (!text) return 1
      try {
        const winW = wx.getSystemInfoSync().windowWidth  // px
        // 内容区约 690rpx 宽（卡片内边距后），字号 27rpx；每行字数取保守值（约 20 字/行），
        // 保证 100 字（最多 ~5 行）时卡片高度足够、内容全部可见，无需滚动
        const contentW = winW * (690 / 750)
        const charW = winW * (34 / 750)   // 字宽按 34rpx 估（比实际 27rpx 保守 → 行数偏多 → 高度宁大勿小）
        const perLine = Math.max(8, Math.floor(contentW / charW))
        let lines = 0
        for (const seg of String(text).split('\n')) {
          lines += Math.max(1, Math.ceil(Math.max(1, seg.length) / perLine))
        }
        return lines
      } catch (e) {
        return Math.ceil(String(text).length / 20)
      }
    },

    onRemarkInput(e) {
      // 订单备注：≤100 字 + 卡片高度随行数平滑变化（估算行数 → textarea 高度 transition）
      const remark = String(e.detail.value || '').slice(0, 100)
      const lines = this._estimateRemarkLines(remark)
      const h = Math.max(120, Math.min(360, lines * 43 + 20))
      this.setData({ remark, remarkBoxHeight: h })
    },

    onSubmit() {
      const { selectedFiles } = this.data

      // 访客拦截：角色未确定（''）或 guest 均拦截，避免登录竞态导致漏放
      if (this.data.userRole !== 'user' && this.data.userRole !== 'admin') {
        this.setData({ showAccessDeniedModal: true })
        return
      }

      if (!selectedFiles || selectedFiles.length === 0) {
        wx.showToast({ title: '请先选择打印文件', icon: 'none', duration: 2000 })
        return
      }

      // 检查是否有文件正在上传
      if (selectedFiles.some(f => f.uploading)) {
        wx.showToast({ title: '文件上传中，请稍候', icon: 'none', duration: 2000 })
        return
      }

      // 检查是否有可打印的文件（排除 CAD/DWG/DXF 等不支持格式）
      const printable = selectedFiles.filter(f => !f.excelWarning && !f.unsupportedFormat)
      const unsupportedCount = selectedFiles.length - printable.length
      if (printable.length === 0) {        // 全部不支持 → 任务发起失败
        wx.showModal({
          title: '任务发起失败',
          content: '所选文件均为不支持的文件格式（如 CAD/DWG/DXF），无法打印。请移除后重新选择，或联系管理员。',
          showCancel: false,
          confirmText: '知道了',
        })
        return
      }
      if (unsupportedCount > 0) {
        // 部分不支持 → 提示将自动跳过
        this.setData({ showUnsupportedSkipModal: true, unsupportedSkipCount: unsupportedCount })
        return
      }

      // 检查是否有上传失败的文件
      if (selectedFiles.some(f => f.failed || !f.fileId)) {
        wx.showToast({ title: '有文件未上传成功，请重新选择', icon: 'none', duration: 2000 })
        return
      }

      // 检查所有份数有效
      for (let i = 0; i < selectedFiles.length; i++) {
        const f = selectedFiles[i]
        if (!f.copies || f.copies < 1) {
          wx.showToast({ title: `"${f.name}" 份数无效`, icon: 'none', duration: 2000 })
          return
        }
      }

      // 检查是否有设置了页码范围但页数未验证的文件
      const unverifiedFiles = selectedFiles.filter(f => {
        if (f.isImage || f.excelWarning || f.unsupportedFormat) return false
        if (!f.pageRange || !f.pageRange.trim()) return false  // 未设范围=打印全部，无需警告
        return (f.pageCount || 0) <= 0
      })
      if (unverifiedFiles.length > 0) {
        // 显示警告弹窗
        this.setData({ showPageCountWarning: true })
        return
      }

      // 检查所有页码范围语法错误（多行输入模式）
      for (let i = 0; i < selectedFiles.length; i++) {
        const f = selectedFiles[i]
        if (f.pageCount === 1) continue  // 单页文档：范围行已隐藏，忽略历史 rangeLines 错误
        const lines = f.rangeLines || []
        const hasError = lines.some(line => line.error)
        if (hasError) {
          wx.showToast({ title: `"${f.name}" 页码范围有误`, icon: 'none', duration: 2000 })
          return
        }
      }

      // 检查「封面单独打印」单面页：任一行有错（格式/超页数/重叠/不在页码范围）→ 拦下
      for (let i = 0; i < selectedFiles.length; i++) {
        if (this._simplexHasError(selectedFiles[i])) {
          wx.showToast({ title: `"${selectedFiles[i].name}" 封面单独打印页码有误`, icon: 'none', duration: 2000 })
          return
        }
      }

      // 开关开着却没填单面页 ⇒ 也拦下（静默发空串等于关闭，见 _simplexEnabledButEmpty）
      for (let i = 0; i < selectedFiles.length; i++) {
        const f = selectedFiles[i]
        if (this._simplexEnabledButEmpty(f)) {
          wx.showToast({ title: `"${f.name}" 已打开「封面单独打印」但没填单面页（如 1）`, icon: 'none', duration: 2400 })
          return
        }
      }

      // 无障碍打印预约校验（指定时间已过 / 倒计时无效 → 拦截）
      const scheduleErr = this._validateSchedule()
      if (scheduleErr) {
        wx.showToast({ title: scheduleErr, icon: 'none', duration: 2500 })
        return
      }

      // 2026-12：目标设备暂停接单（仅作转换）。决策：允许提交订单排队；
      // 无障碍「立即」单会让人误以为马上出纸 ⇒ 明确提示改为排队（恢复后自动处理）。
      const _pausedDev = this._selectedDevice()
      if (_pausedDev && _pausedDev.order_paused === true) {
        if (this.data.autoPrintEnabled && this.data.scheduleMode === 'now') {
          wx.showModal({
            title: '当前暂停接单',
            content: '目标设备「' + (_pausedDev.label || _pausedDev.device_name || _pausedDev.client_id) +
              '」当前暂停接单（' + this._pauseTextOf(_pausedDev) + '）。无法立即自动出纸；' +
              '可以改为排队，设备恢复接单后会按顺序处理。',
            confirmText: '继续排队',
            cancelText: '取消',
            success: (r) => { if (r.confirm) this._doSubmit(false) },
          })
          return
        }
      }

      this._doSubmit(false)
    },

    // 确认强制提交（忽略页数未验证警告）
    onConfirmForceSubmit() {
      if (this.data.modalClosing) return   // 防连点（对齐 onAccessDeniedConfirm）
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showPageCountWarning: false, modalClosing: false })
        this._doSubmit(true)
      }, 200)
    },

    // 取消强制提交，返回等待
    onCancelForceSubmit() {
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showPageCountWarning: false, modalClosing: false })
      }, 200)
    },

    // 确认跳过不支持格式（CAD/DWG/DXF），提交其余可打印文件
    onConfirmSkipUnsupported() {
      if (this.data.modalClosing) return
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showUnsupportedSkipModal: false, modalClosing: false })
        this._doSubmit(false)
      }, 200)
    },

    // 取消提交，返回修改选择
    onCancelSkipUnsupported() {
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({ showUnsupportedSkipModal: false, modalClosing: false })
      }, 200)
    },

    _doSubmit(skipPageValidation) {
      if (this.data.submitting) return   // 防连点：提交进行中直接忽略
      // S2-08（2026-10-26 用户要求）：隐私告知只在**首次**确认一次并永久记住，
      // 之后不再每单勾选。未同意（首次使用没确认 / 清过缓存）→ 弹告知层并要求先确认。
      if (!this.data.privacyAgreed) {
        this.setData({ privacySheetVisible: true, privacySheetClosing: false })
        wx.showToast({ title: '请先阅读并同意《文件使用与隐私说明》', icon: 'none', duration: 2500 })
        return
      }
      const { selectedFiles } = this.data
      const _pausedDev = this._selectedDevice()
      const _pauseQueueHint = (_pausedDev && _pausedDev.order_paused === true)
        ? ('目标设备「' + (_pausedDev.label || _pausedDev.device_name || _pausedDev.client_id) +
           '」当前暂停接单（' + this._pauseTextOf(_pausedDev) + '）。订单已提交排队，' +
           '设备恢复接单后按顺序处理。')
        : ''
      // 提交时跳过不支持格式（CAD/DWG/DXF），仅提交可打印文件
      const printableFiles = selectedFiles.filter(f => !f.excelWarning && !f.unsupportedFormat)

      this.setData({ submitting: true, pauseQueueHint: '' })
      wx.showLoading({ title: '提交中...' })

      const filesPayload = printableFiles.map((f, sortIndex) => {
        // 从多行输入合并出 page_range（确保 blur 前的输入也不丢失）
        const lines = (f.rangeLines || []).filter(l => (l.value || '').trim() && !l.error)
        const range = lines.map(l => l.value.trim()).join(',')
        const duplex = (f.isImage || f.pageCount === 1 || f.singlePage) ? 'off' : (f.duplex || 'on')
        const nup = _nupApplies(f) ? _normalizePagesPerSheet(f.pagesPerSheet) : 1
        const simplexPages = (f.simplexEnabled && duplex === 'on' && nup <= 1) ? this._simplexMergedPages(f) : ''
        return {
          file_id: f.fileId,
          file: f.name,
          copies: Number(f.copies),
          // 单页文档范围行已隐藏 → 置空=打印全部（即第 1 页）
          page_range: (f.pageCount === 1) ? '' : (range || f.pageRange || ''),
          duplex: duplex,  // 图片/整份1页/有效选择1页固定单面
          color_mode: _normalizeColorMode(f.colorMode),
          collate: f.collate === false ? 0 : 1,
          pages_per_sheet: nup,
          image_orientation: f.isImage ? (f.imageOrientation || 'auto') : 'auto',
          // 2026-12：每文件 Markdown 转换引擎（仅 .md 带值；非 md 恒空串，后端按 '' 归一）
          md_engine: _isMdFile(f) ? _mdEngineOf(f) : '',
          // 契约 §1/§5：simplex_pages 空串=关闭；单面打印时一律空（后端按整份单面算，费用不变）
          simplex_pages: simplexPages,
          // 排除末尾空白页：图片与 1 页文档不上报（详情卡不该显示「已排除」）
          blank_tail_exclude: (!f.isImage && f.pageCount !== 1 && f.excludeBlankTail) ? 1 : 0,
          // 2026-12-01 用户排序 + 捆绑集合：sort_index 就是本 payload 里的顺序（从 0 起），
          // bundle_id/bundle_label 空串=不属于任何集合。后端 /api/submit_order 已支持并存库。
          sort_index: sortIndex,
          bundle_id: f.bundleId || '',
          bundle_label: f.bundleLabel || '',
        }
      })

      request({
        url: CONFIG.BASE_URL + '/api/submit_order',
        method: 'POST',
        header: {
          'Authorization': 'Bearer ' + (wx.getStorageSync('token') || ''),
          'content-type': 'application/json'
        },
        data: {
          // 幂等键：后端按 client_request_id 对同一用户 10 分钟内去重（防提交失败重试造成重复订单）
          client_request_id: Date.now().toString(36) + Math.random().toString(36).slice(2, 10),
          // 发起端标记：小程序（后端写入 orders.source，统计页区分下单渠道）
          client: 'wechat',
          duplex: this.data.duplex,
          files: filesPayload,
          // v5: 附加服务参数
          delivery_enabled: this.data.deliveryEnabled ? 1 : 0,
          delivery_location: this.data.deliveryLocation,
          delivery_percentage: this.data.deliveryPercent,
          urgency: this.data.urgency,
          urgency_price: this.data.urgencyPrice,
          // 普通用户强制打印首页（双保险：即使界面状态异常也按 1 提交）
          cover_page: (this.data.userRole === 'user' || this.data.coverPage) ? 1 : 0,
          cover_page_price: this.data.coverPagePrice,
          remark: this.data.remark || '',
          skip_page_validation: skipPageValidation ? 1 : 0,
          // 目标设备（多设备接单）：用户选择的接单设备，订单只发往该设备
          target_client_id: this.data.selectedDeviceId || '',
          // S2-08：本单文件的保留模式（提交时定稿；-1 立即删除 / 0 服务器管理）
          retention_hours: Number(this.data.retentionHours) || 0,
          retention_mode: this.data.retentionHours === -1 ? 'immediate' : 'server',
          auto_print: this.data.autoPrintEnabled ? 1 : 0,
          // v24.1：管理员自行打印（后端仅管理员角色生效；自己的订单不计入收益）
          is_admin_print: (this.data.userRole === 'admin' && this.data.adminPrintEnabled) ? 1 : 0,
          // 无障碍打印预约：now=立即 / at=指定时间（今天~后天 + HH:MM）/ countdown=倒计时（分+秒）
          schedule_mode: this.data.autoPrintEnabled ? this.data.scheduleMode : 'now',
          schedule_day: this.data.autoPrintEnabled && this.data.scheduleMode === 'at' ? this.data.scheduleDayIndex : 0,
          schedule_time: this.data.autoPrintEnabled && this.data.scheduleMode === 'at' ? this.data.scheduleTime : '',
          countdown_seconds: this.data.autoPrintEnabled && this.data.scheduleMode === 'countdown'
            ? (parseInt(this.data.countdownMin, 10) || 0) * 60 + (parseInt(this.data.countdownSec, 10) || 0)
            : 0,
        },
        success: (submitRes) => {
          wx.hideLoading()
          if (submitRes.statusCode === 401) {
            this.setData({ submitting: false })
            this.doLoginAndRetry(() => this.onSubmit())
            return
          }
          if (submitRes.statusCode !== 200 || !submitRes.data || !submitRes.data.success) {
            const msg = (submitRes.data && submitRes.data.message) || '服务器错误，请稍后重试'
            this.setData({ submitting: false })
            wx.showToast({ title: msg, icon: 'none', duration: 2500 })
            return
          }
          // S2-09（DS-22/MB-05）：不打印整份提交结果（订单号/金额/文件名）。
          console.log('[submit] 任务提交成功')
          this._lastOrderResult = submitRes.data
          this.setData({
            submitting: false,
            showSuccessModal: true,
            pauseQueueHint: _pauseQueueHint,
            // S2-08（2026-10-26）：同意已持久化，**不再**在本单结束后清空（旧行为会让下一单重新勾选）
            lastOrderNumber: submitRes.data.order_number || '',
            // 页数未完成计算（Word/md 等需本地转换的类型，接管设备离线时等不到）
            // → 弹窗内先亮出提示：此时价格无效，点「复制价格」会被拦下
            priceInvalidHint: this._checkPriceFiles(submitRes.data.files).message,
            lastScheduleText: this._scheduleDisplayText(),
            lastAdminPrintText: (this.data.userRole === 'admin' && this.data.adminPrintEnabled)
              ? '已标记管理员自行打印，不计入收益' : '',
          })
          // 任务发起后自动收起"打印文件"列表（高度补间归零，返回初始状态）
          this._fileListPx = 0
          this._animateFileListHeight(0, 300)
          this._scheduleMeasure(400)   // 列表整块消失 → 重算滚动范围（否则底部留一大块空白）
          // 列表收起时把内层轨道偏移也归零：否则上一单滚过的 translateY 会留在视图层，
          // 下一单的第一张卡片直接画到框外（现场「有角标、框很高、里面空白」）。
          this._resetFileListTrack()
          // 隐藏 tab 栏发丝线，让成功弹窗与 tab 栏融为一体
          try {
            const tabBar = this.getTabBar && this.getTabBar()
            if (tabBar) tabBar.setData({ hideBorder: true })
          } catch (e) { /* 兼容低版本 */ }
        },
        fail: (err) => {
          wx.hideLoading()
          console.error('任务提交失败：', err)
          this.setData({ submitting: false })
          // 网络失败时订单可能已创建成功（幂等键兜底），不引导立即重试
          wx.showToast({ title: '提交结果未知，请到"我的订单"确认后重试', icon: 'none', duration: 2500 })
        }
      })
    },

    // ---- 价格计算（复刻本地工具 calc_cost）----

    // 计费（对齐本地工具 printer_config.calc_cost / 后端 calculate_price）：
    //   simplexPages（封面单独打印的页串）为空 → 与老版本逐字一致（floor(eff/2) + 奇数末页单面）；
    //   非空 → 按契约 §2 摊纸：X 内每页一张（单面价），其余连续段两页一张（双面价），
    //   张数由 utils/pages.js::chargeUnits 统一算（唯一实现，勿在此另写一套）。
    _calcCost(pageCount, copies, duplex, pageRange, simplexPages, colorMode, pagesPerSheet) {
      const isColor = _normalizeColorMode(colorMode) === 'color'
      const simplex = isColor ? (this.data.colorSimplexPrice || 0.4) : (this.data.simplexPrice || 0.3)
      const duplexP = isColor ? (this.data.colorDuplexPrice || 0.6) : (this.data.duplexPrice || 0.4)
      if (pageCount <= 0) return { cost: 0, formula: '?', known: false }
      const rawEff = countPagesInRange(pageRange, pageCount)
      const nup = _normalizePagesPerSheet(pagesPerSheet)
      const colorPref = isColor ? '[彩]' : ''
      const nupSuf = nup > 1 ? ('[' + nup + '合1]') : ''
      if (nup > 1) {
        const phys = _nupPageCount(rawEff, nup)
        let cost, innerFormula
        if (duplex === 'on' && phys > 1) {
          const pairs = Math.floor(phys / 2)
          const remainder = phys % 2
          if (remainder === 0) { cost = pairs * duplexP; innerFormula = pairs + '张×' + duplexP.toFixed(2) }
          else { cost = pairs * duplexP + remainder * simplex; innerFormula = pairs + '张×' + duplexP.toFixed(2) + '+' + remainder + '张×' + simplex.toFixed(2) }
        } else {
          cost = phys * simplex
          innerFormula = phys + '张×' + simplex.toFixed(2)
        }
        const formula = colorPref + (copies > 1 ? '(' + innerFormula + ')×' + copies + '份' : innerFormula) + nupSuf
        return { cost: Math.round(cost * copies * 100) / 100, formula, known: true }
      }
      const effective = rawEff

      if (duplex === 'on') {
        if ((simplexPages || '').trim()) {
          let pageSet = pageRangeSet(pageRange, pageCount)
          if (!pageSet.size) {
            pageSet = new Set()
            for (let p = 1; p <= pageCount; p++) pageSet.add(p)
          }
          const simplexSet = new Set()
          pageRangeSet(simplexPages, pageCount).forEach(p => { if (pageSet.has(p)) simplexSet.add(p) })
          const units = chargeUnits(pageSet, simplexSet)
          if (units.sheets > 0) {
            const parts = []
            if (units.dupSheets) parts.push(units.dupSheets + '张×' + duplexP.toFixed(2))
            if (units.singleSheets) parts.push(units.singleSheets + '张×' + simplex.toFixed(2))
            const innerFormula = parts.join('+')
            const formula = colorPref + (copies > 1 ? '(' + innerFormula + ')×' + copies + '份' : innerFormula)
            const cost = units.dupSheets * duplexP + units.singleSheets * simplex
            return { cost: Math.round(cost * copies * 100) / 100, formula, known: true }
          }
        }
        const pairs = Math.floor(effective / 2)
        const remainder = effective % 2
        let cost, innerFormula
        if (remainder === 0) {
          cost = pairs * duplexP
          innerFormula = pairs + '张×' + duplexP.toFixed(2)
        } else if (pairs === 0) {
          cost = remainder * simplex
          innerFormula = remainder + '张×' + simplex.toFixed(2)
        } else {
          cost = pairs * duplexP + remainder * simplex
          innerFormula = pairs + '张×' + duplexP.toFixed(2) + '+' + remainder + '张×' + simplex.toFixed(2)
        }
        const formula = colorPref + (copies > 1
          ? '(' + innerFormula + ')×' + copies + '份'
          : innerFormula)
        return { cost: Math.round(cost * copies * 100) / 100, formula, known: true }
      } else {
        const innerFormula = effective + '张×' + simplex.toFixed(2)
        const formula = colorPref + (copies > 1
          ? '(' + innerFormula + ')×' + copies + '份'
          : innerFormula)
        return { cost: Math.round(effective * simplex * copies * 100) / 100, formula, known: true }
      }
    },

    // ---- 页数是否可信 / 价格是否可复制 ----

    // 单个文件页数是否可信：page_count > 0，且（PDF/图片后端直接数页 → 可信；
    // Word/md/txt/csv 必须经本地打印工具转换回报过 → page_count_verified=1 才可信）
    _isFilePriceReliable(f) {
      const pc = Number(f && f.page_count) || 0
      if (pc <= 0) return false
      const needLocal = PAGE_COUNT_LOCAL_EXTS.indexOf(_extLower(f.file_name)) !== -1
      return needLocal ? !!f.page_count_verified : true
    },

    // 目标接管设备在线状态：true=离线 / false=在线 / null=未知（设备列表未加载时不猜）
    _targetDeviceOfflineState() {
      const devices = this.data.claimingDevices || []
      const id = this.data.selectedDeviceId
      if (id) {
        const hit = devices.filter(d => d && d.client_id === id)[0]
        if (hit) return hit.online === false
      }
      if (devices.length) return !devices.some(d => d && d.online)
      return null
    },

    // 复制价格前的页数校验：返回 { invalid, message }。
    // invalid=true → 至少一个文件页数未计算完成（Word/md 等需本地转换的类型未回报
    // 页数，接管设备离线时永远等不到）→ 价格无效，禁止复制。
    _checkPriceFiles(files) {
      const badTypes = []
      const badNames = []
      ;(files || []).forEach(f => {
        if (!f || this._isFilePriceReliable(f)) return
        badNames.push(f.file_name || '未知文件')
        const label = PAGE_COUNT_LOCAL_TYPE_LABELS[_extLower(f.file_name)]
        if (label && badTypes.indexOf(label) === -1) badTypes.push(label)
      })
      if (!badNames.length) return { invalid: false, message: '' }
      const what = badTypes.length ? ('包含' + badTypes.join('、') + '类型') : ('包含「' + badNames[0] + '」')
      const offline = this._targetDeviceOfflineState() === true
      const message = '需打印的文件中' + what + '，且页数未完成计算，价格暂无法确定。'
        + '页数计算完成后价格会自动更新，请稍后在「我」→ 订单详情查看该订单的最终价格。'
        + (offline ? '（接管设备当前离线，页数需等设备上线后计算。）' : '')
      return { invalid: true, message }
    },

    // 页数在提交后才返回 → 同步进提交结果快照，使「复制价格」取到真实页数、
    // 并刷新成功弹窗里的价格提示（页数齐了提示自动消失）
    _applyPageCountToOrder(fileId, pageCount) {
      const d = this._lastOrderResult
      if (!d || !d.files || !fileId || !(pageCount > 0)) return
      d.files.forEach(f => {
        if (f && f.file_id === fileId) {
          f.page_count = pageCount
          f.page_count_verified = true
        }
      })
      this._refreshPriceInvalidHint()
    },

    // 刷新成功弹窗内的价格提示（空串 = 页数齐全，可正常复制价格）
    _refreshPriceInvalidHint() {
      const d = this._lastOrderResult
      if (!d || !d.files || !this.data.showSuccessModal) return
      this.setData({ priceInvalidHint: this._checkPriceFiles(d.files).message })
    },

    // 价格无效时的提示（弹窗，避免长文案被 toast 截断）
    _warnPriceInvalid(message) {
      wx.showModal({
        title: '价格暂不可复制',
        content: message,
        showCancel: false,
        confirmText: '知道了',
      })
    },

    /* 复制价格的提示文案（🔴-C3）：未与云端同步过定价时如实告知 —— 金额用的是
       内置兜底单价，可能与实收价不同。 */
    _priceCopyToast(base) {
      return this.data.pricingLoaded ? base : base + '（未同步云端定价，按内置兜底单价计算）'
    },

    /* 附加服务费（派送 / 加急 / 首页）——「复制价格」与「复制详细价格」共用同一口径，
       两处各算一遍最容易出现「简略金额 ≠ 详细金额」。
       派送费与后端同口径：先按 Python round 取整到分再相加
       （后端 app.py submit_order 里就是 round(base * pct / 100, 2)），
       否则「提交前显示价」会比实收价高/低 1 分。 */
    _priceExtrasOf(echo, baseTotal) {
      const src = echo || {}
      const deliveryEnabled = src.delivery_enabled != null ? !!Number(src.delivery_enabled) : this.data.deliveryEnabled
      // 金额一律取云端定价配置（loadPricing 同步自 /api/pricing，随轮询刷新），不采用提交回显
      const deliveryLocation = src.delivery_location != null ? src.delivery_location : this.data.deliveryLocation
      const deliveryPercent = (this.data.deliveryPercentages[deliveryLocation] != null)
        ? this.data.deliveryPercentages[deliveryLocation]
        : this.data.deliveryPercent
      const urgency = src.urgency != null ? src.urgency : this.data.urgency
      const urgencyPrice = (this.data.urgencyPrices[urgency] != null)
        ? this.data.urgencyPrices[urgency]
        : this.data.urgencyPrice
      const coverPage = src.cover_page != null ? !!Number(src.cover_page) : this.data.coverPage
      const coverPagePrice = this.data.coverPagePrice
      const deliveryCost = deliveryEnabled ? pyRound2(baseTotal * deliveryPercent / 100) : 0
      return {
        deliveryEnabled,
        deliveryLocation,
        deliveryPercent,
        urgency,
        urgencyPrice: urgencyPrice || 0,
        coverPage,
        coverPagePrice: coverPagePrice || 0,
        deliveryCost,
        extra: deliveryCost + (urgencyPrice || 0) + (coverPage ? (coverPagePrice || 0) : 0),
      }
    },

    // ---- 复制价格（简略：`订单号 — ¥金额`，与本地工具 Ctrl+C 逐字一致）----

    onCopyPrice() {
      const d = this._lastOrderResult
      if (!d || !d.files) return
      const files = d.files
      // 页数未完成计算（Word/md 等）→ 价格无效：不复制、只提示
      const guard = this._checkPriceFiles(files)
      if (guard.invalid) { this._warnPriceInvalid(guard.message); return }
      // 开关/选项取后端回显（d.data = 提交参数原样回显），避免界面状态在提交后变化导致复制价格失真
      const echo = d.data || {}

      let baseTotal = 0
      let allKnown = true
      files.forEach(f => {
        const r = this._calcCost(f.page_count || 0, f.copies || 1, f.duplex || 'on', f.page_range, f.simplex_pages || '', f.color_mode, f.pages_per_sheet)
        baseTotal += r.cost
        if (!r.known) allKnown = false
      })
      const total = baseTotal + this._priceExtrasOf(echo, baseTotal).extra

      // 与本地打印工具 Ctrl+C 同格式：`订单号 — ¥金额`；没有订单号时只复制金额。
      // 页数没算完（allKnown=false）时金额只是估算，用 ≈ 如实标出，不假装精确。
      const amount = (allKnown ? '' : '≈ ') + '¥' + total.toFixed(2)
      const orderNumber = String(d.order_number || '').trim()
      const text = orderNumber ? orderNumber + ' — ' + amount : amount
      wx.setClipboardData({
        data: text,
        success: () => wx.showToast({ title: this._priceCopyToast('已复制价格'), icon: 'success' })
      })
    },

    // ---- 复制详细价格（结构同本地工具 Ctrl+Shift+C）----

    onCopyDetailPrice() {
      const d = this._lastOrderResult
      if (!d || !d.files) return
      const files = d.files
      // 与「复制价格」同口径：页数未完成计算 → 明细里的金额同样是错的，不复制、只提示
      const guard = this._checkPriceFiles(files)
      if (guard.invalid) { this._warnPriceInvalid(guard.message); return }
      const echo = d.data || {}
      const orderNumber = String(d.order_number || '').trim()
      // 分隔线用 ASCII 短横线 ×14（对齐 gui.py 的 "-"*14，不是 U+2500 的 ─）
      const DASH = '-'.repeat(14)
      const lines = []
      if (orderNumber) { lines.push('订单号: ' + orderNumber); lines.push(DASH) }
      lines.push('计费明细')
      lines.push(DASH)

      let baseTotal = 0
      let allKnown = true
      let itemNum = 0
      files.forEach(f => {
        itemNum++
        const r = this._calcCost(f.page_count || 0, f.copies || 1, f.duplex || 'on', f.page_range, f.simplex_pages || '', f.color_mode, f.pages_per_sheet)
        baseTotal += r.cost
        if (!r.known) allKnown = false
        const name = f.file_name || '未知文件'
        const duplexLabel = f.duplex === 'on' ? '双面' : '单面'
        const cmLabel = _normalizeColorMode(f.color_mode) === 'color' ? ' 彩色' : ''
        const nupV = _normalizePagesPerSheet(f.pages_per_sheet)
        const nupLabel = nupV > 1 ? (' 每版' + nupV + '页') : ''
        // 本地工具打印原始范围串（如 1-5），空串表示整份全部页
        const rangeLabel = String(f.page_range || '').trim() || '全部'
        lines.push(itemNum + '. ' + name)
        lines.push('   ' + (f.copies || 1) + 'x ' + duplexLabel + cmLabel + nupLabel + ' 范围:' + rangeLabel)
        // cost<=0（页数未知）时本地工具不写算式行，这里同样不写，避免出现「? = ¥0.00」
        if (r.cost > 0) lines.push('   ' + r.formula + ' = ¥' + r.cost.toFixed(2))
      })

      // 附加服务费合并成一行（对齐本地工具 tab.calc_extra_total：派送 + 加急 + 首页）
      const extras = this._priceExtrasOf(echo, baseTotal)
      if (extras.extra > 0) lines.push('附加服务费: ¥' + extras.extra.toFixed(2))

      lines.push(DASH)
      lines.push('💰合计: ' + (allKnown ? '' : '≈ ') + '¥' + (baseTotal + extras.extra).toFixed(2))
      wx.setClipboardData({
        data: lines.join('\n'),
        success: () => wx.showToast({ title: this._priceCopyToast('已复制详细价格'), icon: 'success' })
      })
    },


    // ==================== 文件预览 ====================
    // 非 md（txt/csv）：本地读文本自绘（零后端依赖）。
    // .md：顶部「排版效果 / 源码」两态 —— 排版效果取本地打印工具按引擎转出的多页渲染图
    //   （/api/file_preview/<id>?token=&page=N&size=p&fmt=webp[&engine=]，点击全屏 z 档 1024
    //    复用 utils/preview_viewer.js 手势）；源码态沿用本机文本读取（2MB/20000 字保护）。
    //   设备离线或文件未上传 → 顶部提示「本地打印工具离线，暂以源码预览」并自动展示源码。

    // 预览入口：按类型分派。
    onPreviewFile(e) {
      // 多选捆绑模式下点卡片 = 勾选/取消，不进预览（卡片的 bindtap 会同时触发本方法）
      if (this.data.bundleMode) return
      const index = e.currentTarget.dataset.index
      const f = this.data.selectedFiles[index]
      if (!f) return
      const ext = _extLower(f.name)
      const isMd = ext === 'md'
      // 重印恢复的云端订单文件只有 fileId、本机无副本：.md 的「排版效果」走服务端预览图，
      // 允许仅有 fileId（只要已上传）；其它类型保持原口径（无本机副本不可预览）。
      if (!f.path && !(isMd && f.fileId)) {
        wx.showToast({
          title: f.fileId ? '该文件来自云端订单，暂不支持预览' : '文件已失效，请重新选择',
          icon: 'none',
          duration: 2500,
        })
        return
      }
      if (f.isImage) {
        wx.previewImage({
          urls: [f.path],
          current: f.path,
          fail: () => wx.showToast({ title: '图片预览失败', icon: 'none' }),
        })
        return
      }
      if (isMd) {
        this._openMdPreview(index)
        return
      }
      if (!f.path) return
      if (PREVIEW_TEXT_EXTS.indexOf(ext) !== -1) {
        this._previewTextFile(f)
        return
      }
      this._previewByNativeDocument(f, f.path, ext, false)
    },

    // txt/csv：本地读文本 → 本页预览层（超大文件不读，避免把 50MB 文本读进内存）
    _previewTextFile(f) {
      if ((Number(f.size) || 0) > PREVIEW_MAX_BYTES) {
        wx.showToast({ title: '文件较大，暂不支持预览', icon: 'none', duration: 2500 })
        return
      }
      wx.showLoading({ title: '读取中...' })
      wx.getFileSystemManager().readFile({
        filePath: f.path,
        encoding: 'utf8',
        success: (res) => {
          wx.hideLoading()
          let text = String(res.data == null ? '' : res.data)
          let truncated = false
          if (text.length > PREVIEW_MAX_CHARS) {
            text = text.slice(0, PREVIEW_MAX_CHARS)
            truncated = true
          }
          this.setData({
            showPreview: true,
            previewName: f.name,
            previewText: text || '（空文件）',
            previewTruncated: truncated,
            previewIsMd: false,
            previewMode: 'source',
            previewOfflineHint: '',
            previewFileUid: 0,
            previewMdReady: false,
            previewMdLoading: false,
            previewMdFailed: false,
            previewMdShots: [],
            previewMdIndex: 0,
            previewMdSourceLoaded: false,
          })
        },
        fail: () => {
          wx.hideLoading()
          wx.showToast({ title: '读取失败，无法预览', icon: 'none' })
        },
      })
    },

    // ---- Markdown 预览：排版效果（多页渲染图 + 全屏） / 源码 ----

    // 预览图地址：p 档 640（预览）/ z 档 1024（全屏）；engine 仅非 auto 的 .md 预览引擎才拼
    _mdPreviewUrl(fileId, page, size, fmt, engine) {
      const token = wx.getStorageSync('token') || ''
      const p = Number(page) > 0 ? Math.floor(Number(page)) : 1
      let url = CONFIG.BASE_URL + '/api/file_preview/' + encodeURIComponent(String(fileId)) +
        '?token=' + encodeURIComponent(token) + '&page=' + p +
        '&size=' + (size || 'p') + '&fmt=' + (fmt || 'webp')
      const eng = _mdPreviewEngine(engine)
      if (eng) url += '&engine=' + encodeURIComponent(eng)
      return url
    },

    _buildMdPreviewShots(f, index, keep, fmt) {
      const pages = Math.max(1, Math.min(MD_PREVIEW_MAX_PAGES, Number(f.previewPages) || 1))
      const cur = Math.max(0, Math.min(pages - 1, Number(index) || 0))
      const old = {}
      ;(keep || []).forEach((s) => { if (s && s.page) old[s.page] = s })
      const engine = _mdPreviewEngine(f.mdEngine)
      const out = []
      for (let p = 1; p <= pages; p++) {
        const prev = old[p]
        const near = Math.abs(p - 1 - cur) <= 1
        out.push({
          page: p,
          url: this._mdPreviewUrl(f.fileId, p, 'p', fmt || 'webp', engine),
          ready: prev ? (!!prev.ready || near) : near,
          loaded: prev ? !!prev.loaded : false,
          failed: prev ? !!prev.failed : false,
        })
      }
      return out
    },

    // 打开 .md 预览层：设备在线且已上传（fileId）→ 默认「排版效果」；否则顶部提示并自动展示源码
    _openMdPreview(index) {
      const f = this.data.selectedFiles[index]
      if (!f) return
      const uid = this._fileUid(f)
      const online = this._isSelectedDeviceOnline()
      const canRender = online && !!f.fileId
      const mode = canRender ? 'render' : 'source'
      const engine = _mdPreviewEngine(f.mdEngine)
      const ready = canRender && f.previewReady === true
      const pages = Math.max(1, Math.min(MD_PREVIEW_MAX_PAGES, Number(f.previewPages) || 1))
      const shots = ready ? this._buildMdPreviewShots(f, 0, null, 'webp') : []
      this._mdPreviewMeta = ready ? { uid: uid, engine: engine, pages: pages, fmt: 'webp' } : null
      this.setData({
        showPreview: true,
        previewName: f.name,
        previewText: '',
        previewTruncated: false,
        previewIsMd: true,
        previewMode: mode,
        previewOfflineHint: canRender ? '' : '本地打印工具离线，暂以源码预览',
        previewFileUid: uid,
        previewMdReady: ready,
        previewMdLoading: canRender && !ready,
        previewMdFailed: false,
        previewMdShots: shots,
        previewMdIndex: 0,
        previewMdFmt: 'webp',
        previewMdEngine: engine,
        previewMdPages: pages,
        previewMdSourceLoaded: false,
      })
      if (mode === 'source') {
        this._loadMdSourceText(uid, f)
      } else if (!ready) {
        // 页数已确认但预览未就绪 / 轮询已停：重新拉起轮询，preview_ready 回来时自动切真图
        if (!(this._pollTimers && this._pollTimers[uid])) this._startPageCountPoll(uid, f.fileId)
      }
    },

    // .md 源码态：沿用本机临时文件读取（>2MB 不读；最多 20000 字截断）
    _loadMdSourceText(uid, fileOpt) {
      const i = this._fileIndexByUid(uid)
      const f = fileOpt || (i >= 0 ? this.data.selectedFiles[i] : null)
      if (!f) return
      if (!f.path) {
        this.setData({
          previewText: '（云端订单文件暂无本机副本，本地打印工具在线后可查看排版效果）',
          previewTruncated: false,
          previewMdSourceLoaded: true,
        })
        return
      }
      if ((Number(f.size) || 0) > PREVIEW_MAX_BYTES) {
        wx.showToast({ title: '文件较大，暂不支持预览', icon: 'none', duration: 2500 })
        return
      }
      wx.showLoading({ title: '读取中...' })
      wx.getFileSystemManager().readFile({
        filePath: f.path,
        encoding: 'utf8',
        success: (res) => {
          wx.hideLoading()
          if (!this.data.showPreview || this.data.previewFileUid !== uid || !this.data.previewIsMd) return
          let text = String(res.data == null ? '' : res.data)
          let truncated = false
          if (text.length > PREVIEW_MAX_CHARS) {
            text = text.slice(0, PREVIEW_MAX_CHARS)
            truncated = true
          }
          this.setData({
            previewText: text || '（空文件）',
            previewTruncated: truncated,
            previewMdSourceLoaded: true,
          })
        },
        fail: () => {
          wx.hideLoading()
          wx.showToast({ title: '读取失败，无法预览', icon: 'none' })
        },
      })
    },

    // 顶部两态切换：排版效果 / 源码
    onPreviewMdMode(e) {
      if (!this.data.previewIsMd) return
      const mode = (e.currentTarget.dataset.mode === 'source') ? 'source' : 'render'
      const i = this._fileIndexByUid(this.data.previewFileUid)
      const f = i >= 0 ? this.data.selectedFiles[i] : null
      if (mode === 'render') {
        if (this.data.previewOfflineHint || !f || !f.fileId) {
          wx.showToast({ title: '本地打印工具离线，暂以源码预览', icon: 'none', duration: 2000 })
          return
        }
        this.setData({ previewMode: 'render' })
        this._syncPreviewModalForMd(i)
        if (!f.previewReady && !(this._pollTimers && this._pollTimers[this._fileUid(f)])) {
          this._startPageCountPoll(this._fileUid(f), f.fileId)
        }
        return
      }
      this.setData({ previewMode: 'source' })
      if (!this.data.previewMdSourceLoaded) this._loadMdSourceText(this.data.previewFileUid, f)
    },

    // 文件 previewReady/previewPages 变化后同步预览层（轮询回调里调用 → 骨架自动切真图）
    _syncPreviewModalForMd(fileIndex) {
      if (!this.data.showPreview || !this.data.previewIsMd) return
      const f = this.data.selectedFiles[fileIndex]
      if (!f || this._fileUid(f) !== this.data.previewFileUid) return
      if (f.previewReady !== true) {
        const patch = {}
        if (this.data.previewMdReady) patch.previewMdReady = false
        if ((this.data.previewMdShots || []).length) patch.previewMdShots = []
        if (this.data.previewMode === 'render' && !this.data.previewMdLoading) patch.previewMdLoading = true
        if (Object.keys(patch).length) this.setData(patch)
        return
      }
      const engine = _mdPreviewEngine(f.mdEngine)
      const pages = Math.max(1, Math.min(MD_PREVIEW_MAX_PAGES, Number(f.previewPages) || 1))
      const fmt = this.data.previewMdFmt || 'webp'
      const meta = this._mdPreviewMeta || {}
      const same = this.data.previewMdReady && meta.uid === this._fileUid(f) &&
        meta.engine === engine && meta.pages === pages && meta.fmt === fmt &&
        (this.data.previewMdShots || []).length === pages
      if (same) return
      const shots = this._buildMdPreviewShots(f, 0, null, fmt)
      this._mdPreviewMeta = { uid: this._fileUid(f), engine: engine, pages: pages, fmt: fmt }
      this.setData({
        previewMdReady: true,
        previewMdLoading: false,
        previewMdFailed: false,
        previewMdShots: shots,
        previewMdIndex: 0,
        previewMdFmt: fmt,
        previewMdEngine: engine,
        previewMdPages: pages,
      })
    },

    onPreviewMdSwiperChange(e) {
      const index = Number(e && e.detail && e.detail.current) || 0
      const shots = (this.data.previewMdShots || []).map((s, i) => (
        Math.abs(i - index) <= 1 && !s.ready ? Object.assign({}, s, { ready: true }) : s
      ))
      this.setData({ previewMdIndex: index, previewMdShots: shots })
    },

    onPreviewMdImageLoad(e) {
      const ds = (e && e.currentTarget && e.currentTarget.dataset) || {}
      const page = Number(ds.page) || 1
      this.setData({
        previewMdShots: (this.data.previewMdShots || []).map((s) => (
          s.page === page ? Object.assign({}, s, { loaded: true, failed: false }) : s
        )),
      })
    },

    // 预览图加载失败：先整块退回 JPEG（真机 WebP 解码问题），JPEG 也失败才摘掉该页/标失败
    onPreviewMdImageError(e) {
      const ds = (e && e.currentTarget && e.currentTarget.dataset) || {}
      const page = Number(ds.page) || 1
      const i = this._fileIndexByUid(this.data.previewFileUid)
      const f = i >= 0 ? this.data.selectedFiles[i] : null
      if (!f) return
      const fmt = this.data.previewMdFmt || 'webp'
      if (fmt !== 'jpeg') {
        const shots = this._buildMdPreviewShots(f, this.data.previewMdIndex || 0, null, 'jpeg')
        this._mdPreviewMeta = {
          uid: this._fileUid(f),
          engine: _mdPreviewEngine(f.mdEngine),
          pages: shots.length || 1,
          fmt: 'jpeg',
        }
        this.setData({ previewMdFmt: 'jpeg', previewMdShots: shots })
        return
      }
      const rest = (this.data.previewMdShots || []).filter((s) => s.page !== page)
      const idx = Math.max(0, Math.min(rest.length - 1, Number(this.data.previewMdIndex) || 0))
      this.setData({
        previewMdShots: rest,
        previewMdIndex: idx,
        previewMdReady: rest.length > 0,
        previewMdFailed: rest.length === 0,
        previewMdLoading: false,
      })
    },

    // 点排版效果图 → 全屏（z 档 1024，复用 preview_viewer.js 双击放大/捏合/拖动/滑页）
    onOpenMdPreviewFull(e) {
      const ds = (e && e.currentTarget && e.currentTarget.dataset) || {}
      const i = this._fileIndexByUid(this.data.previewFileUid)
      const f = i >= 0 ? this.data.selectedFiles[i] : null
      const shots = this.data.previewMdShots || []
      if (!f || !f.fileId || !shots.length) return
      const fmt = this.data.previewMdFmt || 'webp'
      const engine = this.data.previewMdEngine || ''
      const pages = shots.map((s) => Number(s.page) || 1)
      const urls = pages.map((p) => this._mdPreviewUrl(f.fileId, p, 'z', fmt, engine))
      const idx = Math.max(0, Math.min(urls.length - 1,
        Number(ds.index) || Number(this.data.previewMdIndex) || 0))
      pvCore().open(this, urls, idx)
      this.setData({
        'pv.fileId': f.fileId,
        'pv.pages': pages,
        'pv.fmt': fmt,
        'pv.engine': engine,
      })
    },

    /* ---------------- 全屏预览层（模板 pages/me/preview-viewer.wxml；手势 utils/preview_viewer.js） ---------------- */
    onPvTouchStart(e) { pvCore().touchStart(this, e) },
    onPvTouchMove(e) { pvCore().touchMove(this, e) },
    onPvTouchEnd(e) { pvCore().touchEnd(this, e) },
    onPvTouchCancel() { pvCore().touchCancel(this) },
    onPvClose() { pvCore().close(this) },
    onPvPrev() { pvCore().page(this, -1) },
    onPvNext() { pvCore().page(this, 1) },
    onPvImageError() {
      const pv = this.data.pv || {}
      if (pv.fmt !== 'jpeg' && pv.fileId && (pv.pages || []).length) {
        const urls = pv.pages.map((p) => this._mdPreviewUrl(pv.fileId, p, 'z', 'jpeg', pv.engine || ''))
        const idx = Math.max(0, Math.min(urls.length - 1, Number(pv.index) || 0))
        this.setData({
          'pv.urls': urls, 'pv.url': urls[idx], 'pv.fmt': 'jpeg', 'pv.failed': false,
        })
        return
      }
      this.setData({ 'pv.failed': true })
    },

    // PDF / Word / Excel：微信内置文档预览；个别机型不认 chooseMessageFile 的临时路径 →
    // 复制到用户目录再试一次，两次都失败才提示
    _previewByNativeDocument(f, path, ext, retried) {
      const fileType = PREVIEW_DOC_TYPES[ext] || ''
      wx.openDocument({
        filePath: path,
        fileType: fileType || undefined,
        showMenu: true,
        fail: () => {
          if (retried) {
            wx.showToast({ title: '该文件暂不支持预览', icon: 'none' })
            return
          }
          const dest = wx.env.USER_DATA_PATH + '/preview_' + f._uid + (ext ? '.' + ext : '')
          try {
            wx.getFileSystemManager().copyFile({
              srcPath: path,
              destPath: dest,
              success: () => this._previewByNativeDocument(f, dest, ext, true),
              fail: () => wx.showToast({ title: '该文件暂不支持预览', icon: 'none' }),
            })
          } catch (err) {
            wx.showToast({ title: '该文件暂不支持预览', icon: 'none' })
          }
        },
      })
    },

    onClosePreview() {
      if (this.data.pv && this.data.pv.visible) {
        try { pvCore().close(this) } catch (e) { /* 页面卸载/桩环境 */ }
      }
      this._mdPreviewMeta = null
      this.setData({
        showPreview: false,
        previewName: '',
        previewText: '',
        previewTruncated: false,
        previewIsMd: false,
        previewMode: 'source',
        previewOfflineHint: '',
        previewFileUid: 0,
        previewMdReady: false,
        previewMdLoading: false,
        previewMdFailed: false,
        previewMdShots: [],
        previewMdIndex: 0,
        previewMdFmt: 'webp',
        previewMdEngine: '',
        previewMdPages: 0,
        previewMdSourceLoaded: false,
      })
    },

    onCloseModal() {
      if (this.data.modalClosing) return
      this.setData({ modalClosing: true })
      setTimeout(() => {
        this.setData({
          showSuccessModal: false,
          modalClosing: false,
          priceInvalidHint: '',
          selectedFiles: [],
          badgeCount: 0,
          scrollPadHeight: 0,
          // 集合/多选状态随列表一起复位（底部操作条不留在空列表上）
          bundleMode: false,
          bundlePicked: {},
          bundlePickCount: 0,
          bundleCollapsed: {},
          // 订单发起后清空备注（与文件列表同步复位，textarea 高度回到单行）
          remark: '',
          remarkBoxHeight: 120,
        })
        this._contentEst = 0
        // 清空列表的同时复位内层轨道（理由同 _resetFileListTrack 注释）
        this._resetFileListTrack()
        // 恢复 tab 栏发丝线
        try {
          const tabBar = this.getTabBar && this.getTabBar()
          if (tabBar) tabBar.setData({ hideBorder: false })
        } catch (e) { /* 兼容低版本 */ }
        this._stopAllUploadTimers()
        this._stopAllPollTimers()
        this._stopBreathingGlow()
        this._scheduleMeasure()
      }, 200)
    },

    noop() {},
  },
})
