// pages/fonts/fonts.js — 云端字体库（P2 移动端**只读**页 · 小程序端）
//
// 数据源：GET {BASE_URL}/api/fonts/public —— 公开端点，**不需要 token**。
//   → { success, generated_at, counts:{fonts,downloads,total_bytes}, fonts:[…] }
//   fonts[i] = { id, family, full_name, ps_name, aliases[], status, glyphs, variable,
//                license, size, ext, download_count, created_at }
//   status ∈ ok（可安装）/ subset（只有子集，不可装）/ mismatch（字体名对不上）
//
// ⚠ 本页只读：字体文件仍然只走桌面端的 token 接口，所以这里**不提供**任何下载/安装按钮，
//   也不要为了「顺手」把 downloadFile 加进来（other/tests/verify_mobile_fonts_page.mjs 会红）。
const { CONFIG } = require('../../utils/config')
const { request } = require('../../utils/request')

const PUBLIC_FONTS_PATH = '/api/fonts/public'

// 后端三态 → 徽标文案/样式。未识别的状态不静默丢弃，给「未知」中性徽标（方便现场发现后端加了新态）。
const STATUS_MAP = {
  ok: { label: '可安装', cls: 'tag-ok' },
  subset: { label: '子集·不可装', cls: 'tag-subset' },
  mismatch: { label: '名字对不上', cls: 'tag-mismatch' }
}

const STATUS_FILTERS = [
  { key: 'all', label: '全部' },
  { key: 'ok', label: '可安装' },
  { key: 'subset', label: '仅子集' },
  { key: 'mismatch', label: '名字对不上' }
]

/* 字节 → MB。字体动辄几十 MB，小于 1 MB 也按 0.0 MB 显示反而误导，所以给 1 位小数。 */
function formatSize(bytes) {
  const n = Number(bytes) || 0
  if (n <= 0) return '0 MB'
  const mb = n / (1024 * 1024)
  if (mb >= 1024) return (mb / 1024).toFixed(2) + ' GB'
  if (mb >= 100) return Math.round(mb) + ' MB'
  return mb.toFixed(1) + ' MB'
}

/* 服务器返回的一行 → 视图模型（WXML 里不能调函数，能算的都先算好）。 */
function decorate(raw) {
  const f = raw || {}
  const st = STATUS_MAP[f.status] || { label: '未知状态', cls: 'tag-unknown' }
  const aliases = Array.isArray(f.aliases) ? f.aliases.filter(Boolean) : []
  const aliasText = aliases.length ? '别名 ' + aliases.join('、') : ''
  const glyphsText = f.glyphs ? Number(f.glyphs) + ' 字形' : ''
  const downloads = Number(f.download_count) || 0
  return {
    id: f.id,
    family: f.family || '(未命名字族)',
    fullName: f.full_name || '',
    status: f.status || '',
    statusLabel: st.label,
    statusCls: st.cls,
    sizeText: formatSize(f.size),
    downloadsText: '下载 ' + downloads + ' 次',
    glyphsText: glyphsText,
    aliasText: aliasText,
    // 搜索用：族名 / 全名 / PostScript 名 / 别名，统一小写，避免每次输入重新拼
    searchText: [f.family, f.full_name, f.ps_name].concat(aliases).filter(Boolean).join(' ').toLowerCase()
  }
}

function statsTextOf(counts, list) {
  const total = Number(counts.fonts) || (list ? list.length : 0)
  const downloads = Number(counts.downloads) || 0
  const bytes = Number(counts.total_bytes) || 0
  return '共 ' + total + ' 个字体 · 累计下载 ' + downloads + ' 次 · 占用 ' + formatSize(bytes)
}

Component({
  data: {
    pageSlide: 'page-init',
    pageExit: '',
    isDarkMode: wx.getStorageSync('isDarkMode') || false,
    scrollConfig: { minY: 0, maxY: 0, scrollerH: 0, contentH: 0, listOverflow: false },
    scrollCmd: null,

    loading: true,
    loadError: '',
    statsText: '',
    filterText: '',
    keyword: '',
    statusFilter: 'all',
    filters: STATUS_FILTERS,
    visible: [],
    emptyTitle: '',
    emptyDesc: ''
  },

  pageLifetimes: {
    show() {
      this.setData({ pageSlide: 'page-fade-in', pageExit: '' })
      this._scheduleMeasure()
    }
  },

  lifetimes: {
    attached() {
      const app = getApp()
      this._all = []          // 全量视图模型
      this._requesting = false
      this.setData({
        isDarkMode: (app && app.globalData && app.globalData.isDarkMode) || this.data.isDarkMode
      })
      this._initScrollEngine()
      this.loadFonts()
    },
    detached() {
      this._destroyScrollEngine()
    }
  },

  methods: {
    /* ── 滚动引擎（与 authorized-users / recent-orders 同一套：WXS 直驱 transform） ── */
    _initScrollEngine() {
      this._scrollerH = 0
      this._contentH = 0
      this._maxY = 0
      this._bottomPad = 20
      this._measureTimer = null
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
    _scheduleMeasure(delay) {
      if (this._measureTimer) clearTimeout(this._measureTimer)
      this._measureTimer = setTimeout(() => {
        this._measureTimer = null
        this._measure()
      }, delay || 100)
    },
    _measure() {
      const q = this.createSelectorQuery()
      q.select('.scroller').boundingClientRect()
      q.select('.scroll-content').boundingClientRect()
      q.exec((res) => {
        if (!res || !res[0] || !res[1]) return
        const vp = res[0].height || 0
        const ch = res[1].height || 0
        if (!(vp > 100) || !(ch > 0)) return
        this._scrollerH = vp
        this._contentH = ch
        this._maxY = Math.max(0, ch - vp + this._bottomPad)
        this._pushScrollConfig()
      })
    },
    _pushScrollConfig() {
      this.setData({
        scrollConfig: {
          minY: 0,
          maxY: Math.round(this._maxY || 0),
          scrollerH: this._scrollerH || 0,
          contentH: this._contentH || 0,
          listOverflow: false
        }
      })
    },
    onWxsScroll() {},

    /* ── 取数 ── */
    loadFonts(opts) {
      const silent = !!(opts && opts.silent)
      if (this._requesting) return
      this._requesting = true
      if (!silent) this.setData({ loading: true, loadError: '' })
      request({
        url: CONFIG.BASE_URL + PUBLIC_FONTS_PATH,
        method: 'GET',
        header: { 'Content-Type': 'application/json' },
        success: (res) => {
          const body = (res && res.data) || {}
          if (res && res.statusCode === 200 && body.success) {
            const counts = body.counts || {}
            const list = Array.isArray(body.fonts) ? body.fonts.map(decorate) : []
            this._all = list
            this.setData({
              loading: false,
              loadError: '',
              statsText: statsTextOf(counts, list)
            })
            this._applyFilter()
          } else {
            this.setData({
              loading: false,
              loadError: (body && (body.message || body.error)) ||
                '加载失败（HTTP ' + ((res && res.statusCode) || '?') + '）'
            })
          }
        },
        fail: () => {
          this.setData({ loading: false, loadError: '网络错误，请检查连接后重试' })
        },
        complete: () => {
          this._requesting = false
          this._scheduleMeasure(120)
        }
      })
    },

    onRefresh() {
      this.loadFonts()
    },

    /* ── 搜索 / 筛选 ── */
    onKeywordInput(e) {
      const value = (e && e.detail && e.detail.value) || ''
      this.setData({ keyword: value })
      this._applyFilter()
    },
    onClearKeyword() {
      this.setData({ keyword: '' })
      this._applyFilter()
    },
    onFilterTap(e) {
      const key = (e && e.currentTarget && e.currentTarget.dataset && e.currentTarget.dataset.key) || 'all'
      if (key === this.data.statusFilter) return
      this.setData({ statusFilter: key })
      this._applyFilter()
    },

    _applyFilter() {
      const all = this._all || []
      const keyword = String(this.data.keyword || '').trim().toLowerCase()
      const status = this.data.statusFilter || 'all'
      const visible = all.filter((f) => {
        if (status !== 'all' && f.status !== status) return false
        if (!keyword) return true
        return f.searchText.indexOf(keyword) >= 0
      })

      const filtering = !!keyword || status !== 'all'
      let emptyTitle = ''
      let emptyDesc = ''
      if (!all.length) {
        emptyTitle = '云端字体库还是空的'
        emptyDesc = '桌面端上传字体后，这里会自动出现清单；本页只读。'
      } else if (!visible.length) {
        emptyTitle = '没有匹配的字体'
        emptyDesc = '换个关键词，或把状态筛选切回「全部」。'
      }

      this.setData({
        visible: visible,
        filterText: filtering && all.length ? '筛选出 ' + visible.length + ' 个字体' : '',
        emptyTitle: emptyTitle,
        emptyDesc: emptyDesc
      })
      this._scheduleMeasure(60)
    }
  }
})
