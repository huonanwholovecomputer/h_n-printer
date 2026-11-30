/* www/fonts.js — 云端字体库（P2 移动端**只读**页 · Android/Capacitor 端）
 *
 * 数据源：GET {BASE_URL}/api/fonts/public —— 公开端点，不需要 token。
 *   → { success, generated_at, counts:{fonts,downloads,total_bytes}, fonts:[…] }
 *   status ∈ ok（可安装）/ subset（只有子集，不可装）/ mismatch（字体名对不上）
 *
 * ⚠ 只读：字体文件仍然只走桌面端 token 接口 —— 本页**不提供**任何下载/安装入口，
 *   也不要为了「顺手」把 downloadFile 或 <a>+download 加进来（other/tests/verify_mobile_fonts_page.mjs 会红）。
 *
 * 页面外壳（#fontsPage/.view + #scroller-fonts + #scrollContentFonts）写在 index.html，
 * 滚动引擎注册在 app.js 的 overlayScrollers，返回键/转场由 showView/hideView 统一接管。
 */

const PUBLIC_FONTS_PATH = '/api/fonts/public';

/* 后端三态 → 徽标。未识别的状态给中性「未知状态」，别静默丢弃（现场好发现后端加了新态）。 */
const FONT_STATUS_MAP = {
  ok: { label: '可安装', cls: 'tag-ok' },
  subset: { label: '子集·不可装', cls: 'tag-subset' },
  mismatch: { label: '名字对不上', cls: 'tag-mismatch' },
};

const FONT_STATUS_FILTERS = [
  { key: 'all', label: '全部' },
  { key: 'ok', label: '可安装' },
  { key: 'subset', label: '仅子集' },
  { key: 'mismatch', label: '名字对不上' },
];

const fontsState = {
  all: [],
  visible: [],
  keyword: '',
  status: 'all',
  loading: false,
  loaded: false,
  error: '',
  statsText: '',
};

/* 字节 → 人类可读（字体几十 MB 起步，1 位小数足够；小于 1 MB 也别显示成 0.0 MB） */
function fmtFontSize(bytes) {
  const n = Number(bytes) || 0;
  if (n <= 0) return '0 MB';
  const mb = n / (1024 * 1024);
  if (mb >= 1024) return (mb / 1024).toFixed(2) + ' GB';
  if (mb >= 100) return Math.round(mb) + ' MB';
  if (mb >= 1) return mb.toFixed(1) + ' MB';
  return (n / 1024).toFixed(0) + ' KB';
}

/* 服务器一行 → 视图模型（HTML 里不调函数，能算的先算好） */
function decorateFont(raw) {
  const f = raw || {};
  const st = FONT_STATUS_MAP[f.status] || { label: '未知状态', cls: 'tag-unknown' };
  const aliases = Array.isArray(f.aliases) ? f.aliases.filter(Boolean) : [];
  const downloads = Number(f.download_count) || 0;
  return {
    id: f.id,
    family: f.family || '(未命名字族)',
    fullName: f.full_name || '',
    status: f.status || '',
    statusLabel: st.label,
    statusCls: st.cls,
    sizeText: fmtFontSize(f.size),
    downloadsText: '下载 ' + downloads + ' 次',
    glyphsText: f.glyphs ? Number(f.glyphs) + ' 字形' : '',
    aliasText: aliases.length ? '别名 ' + aliases.join('、') : '',
    searchText: [f.family, f.full_name, f.ps_name].concat(aliases).filter(Boolean).join(' ').toLowerCase(),
  };
}

function fontsStatsText(counts, list) {
  const c = counts || {};
  const total = Number(c.fonts) || (list ? list.length : 0);
  const downloads = Number(c.downloads) || 0;
  return '共 ' + total + ' 个字体 · 累计下载 ' + downloads + ' 次 · 占用 ' + fmtFontSize(c.total_bytes);
}

/* ── 页面入口 ── */

function openFontsPage() {
  showView('fontsPage', '☁ 云端字体库');
  loadFonts();
}

function closeFontsPage() {
  hideView();
}

function initFontsPage() {
  const input = document.getElementById('fontsSearch');
  if (input && !input._wired) {
    input._wired = true;
    input.addEventListener('input', () => {
      fontsState.keyword = input.value || '';
      syncFontsClearButton();
      applyFontsFilter();
    });
  }
  const clear = document.getElementById('fontsSearchClear');
  if (clear && !clear._wired) {
    clear._wired = true;
    clear.addEventListener('click', () => {
      const i = document.getElementById('fontsSearch');
      if (i) i.value = '';
      fontsState.keyword = '';
      syncFontsClearButton();
      applyFontsFilter();
    });
  }
  const chips = document.getElementById('fontsFilters');
  if (chips && !chips._wired) {
    chips._wired = true;
    chips.addEventListener('click', (e) => {
      const chip = e.target && e.target.closest ? e.target.closest('.fonts-chip') : null;
      if (!chip) return;
      const key = chip.dataset.key || 'all';
      if (key === fontsState.status) return;
      fontsState.status = key;
      syncFontsChips();
      applyFontsFilter();
    });
  }
  const refresh = document.getElementById('fontsRefresh');
  if (refresh && !refresh._wired) {
    refresh._wired = true;
    refresh.addEventListener('click', () => loadFonts());
  }
  const retry = document.getElementById('fontsRetry');
  if (retry && !retry._wired) {
    retry._wired = true;
    retry.addEventListener('click', () => loadFonts());
  }
  syncFontsChips();
}

function syncFontsClearButton() {
  const clear = document.getElementById('fontsSearchClear');
  if (clear) clear.style.display = fontsState.keyword ? '' : 'none';
}

function syncFontsChips() {
  document.querySelectorAll('#fontsFilters .fonts-chip').forEach((chip) => {
    chip.classList.toggle('chip-active', (chip.dataset.key || 'all') === fontsState.status);
  });
}

/* ── 取数 ── */

async function loadFonts() {
  if (fontsState.loading) return;
  fontsState.loading = true;
  fontsState.error = '';
  renderFonts();
  try {
    // api() 会自动带 Authorization（有 token 时），公开端点忽略它；网络失败会 throw，非 2xx 不 throw
    const r = await api(PUBLIC_FONTS_PATH);
    const body = (r && r.data) || {};
    if (r && r.status === 200 && body.success) {
      fontsState.all = Array.isArray(body.fonts) ? body.fonts.map(decorateFont) : [];
      fontsState.statsText = fontsStatsText(body.counts, fontsState.all);
      fontsState.loaded = true;
      fontsState.error = '';
    } else {
      fontsState.error = (body && (body.message || body.error)) ||
        ('加载失败（HTTP ' + ((r && r.status) || '?') + '）');
    }
  } catch (e) {
    fontsState.error = e && e.timeout ? '请求超时，请稍后重试' : '网络错误，请检查连接后重试';
  }
  fontsState.loading = false;
  applyFontsFilter();
  measureAll(150);
}

function applyFontsFilter() {
  const keyword = String(fontsState.keyword || '').trim().toLowerCase();
  const status = fontsState.status || 'all';
  fontsState.visible = fontsState.all.filter((f) => {
    if (status !== 'all' && f.status !== status) return false;
    if (!keyword) return true;
    return f.searchText.indexOf(keyword) >= 0;
  });
  renderFonts();
  measureAll(150);
}

/* ── 渲染（加载中 / 失败重试 / 空态 / 列表） ── */

function renderFonts() {
  const statsEl = document.getElementById('fontsStats');
  if (statsEl) statsEl.textContent = fontsState.statsText || '正在读取云端字体库…';

  const noteEl = document.getElementById('fontsFilterNote');
  if (noteEl) {
    const filtering = !!String(fontsState.keyword || '').trim() || (fontsState.status && fontsState.status !== 'all');
    const text = filtering && fontsState.all.length
      ? '筛选出 ' + fontsState.visible.length + ' 个字体' : '';
    noteEl.textContent = text;
    noteEl.style.display = text ? '' : 'none';
  }
  syncFontsClearButton();

  const list = document.getElementById('fontsList');
  if (!list) return;

  if (fontsState.loading && !fontsState.all.length) {
    list.innerHTML = '<view class="fonts-state"><view class="fonts-spinner"></view>' +
      '<text class="fonts-state-text">加载云端字体库…</text></view>';
    return;
  }
  if (fontsState.error) {
    list.innerHTML = '<view class="fonts-state"><text class="fonts-state-icon">⚠️</text>' +
      '<text class="fonts-state-text">' + esc(fontsState.error) + '</text>' +
      '<view class="fonts-retry" id="fontsRetry">重试</view></view>';
    wireFontsRetry();
    return;
  }
  if (!fontsState.visible.length) {
    const title = fontsState.all.length ? '没有匹配的字体' : '云端字体库还是空的';
    const desc = fontsState.all.length
      ? '换个关键词，或把状态筛选切回「全部」。'
      : '桌面端上传字体后，这里会自动出现清单；本页只读。';
    list.innerHTML = '<view class="fonts-empty"><view class="fonts-empty-icon">🔤</view>' +
      '<text class="fonts-empty-title">' + esc(title) + '</text>' +
      '<text class="fonts-empty-desc">' + esc(desc) + '</text></view>';
    return;
  }

  list.innerHTML = '<view class="fonts-list" id="fontsCardList">' + fontsState.visible.map((f) => {
    const meta = ['<text class="fonts-meta">' + esc(f.sizeText) + '</text>',
      '<text class="fonts-meta-dot">·</text>',
      '<text class="fonts-meta">' + esc(f.downloadsText) + '</text>'];
    if (f.glyphsText) {
      meta.push('<text class="fonts-meta-dot">·</text>');
      meta.push('<text class="fonts-meta">' + esc(f.glyphsText) + '</text>');
    }
    return '<view class="fonts-card">' +
      '<view class="fonts-card-head">' +
        '<text class="fonts-family">' + esc(f.family) + '</text>' +
        '<text class="fonts-tag ' + esc(f.statusCls) + '">' + esc(f.statusLabel) + '</text>' +
      '</view>' +
      '<view class="fonts-card-meta">' + meta.join('') + '</view>' +
      (f.aliasText ? '<text class="fonts-alias">' + esc(f.aliasText) + '</text>' : '') +
      '</view>';
  }).join('') + '</view>';
}

/* 重试按钮是渲染出来的，每次渲染后重新挂一次（_wired 防重复） */
function wireFontsRetry() {
  const retry = document.getElementById('fontsRetry');
  if (retry && !retry._wired) {
    retry._wired = true;
    retry.addEventListener('click', () => loadFonts());
  }
}
