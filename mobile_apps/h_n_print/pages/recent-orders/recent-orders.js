// pages/recent-orders/recent-orders.js
// 全站订单台账（管理员）：放开查看全部历史订单，支持搜索筛选、按日分组、
// 点击就地展开文件明细/接单设备/备注，以及复制价格/详细价格/终态状态订正。
const { CONFIG } = require('../../utils/config')
const { request } = require('../../utils/request')
const { priceLine, priceDetailLines, createPriceRulesGetter } = require('../../utils/price_copy')
const backGuard = require('../../utils/back_guard')

const getPriceRules = createPriceRulesGetter(request, CONFIG)

/* ===== 异常状态原因 + 终态订正白名单（硬规矩 6：与后端 MANUAL_FIX_STATUSES 同源）===== */
const REASON_STATUSES = ['failed', 'timeout', 'canceled', 'rejected', 'abandoned']
const MANUAL_FIX_STATUSES = ['sent', 'failed', 'abandoned', 'canceled', 'rejected', 'timeout']
const REASON_FALLBACK_TEXT = '该订单未提供具体原因'
const PER_PAGE = 20

const STATUS_MAP = {
  queued: '排队中',
  printing: '待添加',
  accepted: '已添加',
  offline_unknown: '断线未知',
  sent: '已完成',
  failed: '失败',
  timeout: '超时',
  abandoned: '放弃打印',
  rejected: '被打回',
  canceled: '已取消',
  reserved: '已预留',
  scheduled: '已预约',
  downloading: '文件传输中',
  waiting: '等待打印',
}

const FIX_STATUS_OPTIONS = MANUAL_FIX_STATUSES.map((k) => ({
  key: k,
  label: STATUS_MAP[k] || k,
}))

const STATUS_TABS = [
  { key: 'all', label: '全部' },
  { key: 'active', label: '进行中' },
  { key: 'abnormal', label: '异常' },
  { key: 'sent', label: '已完成' },
]

const DATE_TABS = [
  { key: 'all', label: '全部时间' },
  { key: 'today', label: '今日' },
  { key: '7d', label: '近7天' },
  { key: 'month', label: '本月' },
]

const SOURCE_TABS = [
  { key: 'all', label: '全部来源' },
  { key: 'cloud', label: '云端' },
  { key: 'local', label: '本地' },
]

// 弹层栈（从上到下，必须与 recent-orders.wxml 的 <page-container show="..."> 同步）
const BACK_LAYERS = [
  { flag: 'showFixSheet', close: 'onCloseFixSheet' },
  { flag: 'showPricePop', close: 'onClosePricePop' },
  { flag: 'showStatusPop', close: 'onCloseStatusPop' },
]

function _fmtStatusTime(v) {
  const s = String(v == null ? '' : v).trim()
  if (!s) return ''
  const m = s.match(/^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2}):(\d{2})/)
  if (m) return m[1] + '-' + m[2] + '-' + m[3] + ' ' + m[4] + ':' + m[5] + ':' + m[6]
  return s
}

function _timeHM(v) {
  const s = String(v == null ? '' : v).trim()
  const m = s.match(/^\d{4}-\d{2}-\d{2}[T ](\d{2}):(\d{2})/)
  return m ? (m[1] + ':' + m[2]) : s
}

function _dateKeyOf(v) {
  const s = String(v == null ? '' : v).trim()
  const m = s.match(/^(\d{4}-\d{2}-\d{2})/)
  return m ? m[1] : '未知日期'
}

function _todayStr(offsetDays) {
  const d = new Date()
  if (offsetDays) d.setDate(d.getDate() + offsetDays)
  const y = d.getFullYear()
  const m = String(d.getMonth() + 1).padStart(2, '0')
  const day = String(d.getDate()).padStart(2, '0')
  return y + '-' + m + '-' + day
}

function _dateLabelOf(key) {
  if (!key || key === '未知日期') return '未知日期'
  const today = _todayStr(0)
  if (key === today) return '今天 · ' + key.slice(5)
  const yest = _todayStr(-1)
  if (key === yest) return '昨天 · ' + key.slice(5)
  if (key.slice(0, 4) === today.slice(0, 4)) return key.slice(5)
  return key
}

function _money(n) {
  return (Math.round((Number(n) || 0) * 100) / 100).toFixed(2)
}

function _shortDevice(lbl) {
  const s = String(lbl || '').trim()
  if (!s) return ''
  const idx = s.indexOf('（')
  const base = idx > 0 ? s.slice(0, idx).trim() : s
  return base.length > 14 ? base.slice(0, 14) + '…' : base
}

function _buildGroups(orders) {
  const map = {}
  const groups = []
  ;(orders || []).forEach((o) => {
    const dk = o.dateKey || _dateKeyOf(o.created_at)
    if (!map[dk]) {
      map[dk] = { dateKey: dk, label: _dateLabelOf(dk), items: [] }
      groups.push(map[dk])
    }
    map[dk].items.push(o)
  })
  return groups
}

Component({
  data: {
    backGuardHold: false,
    pageSlide: 'page-init',
    pageExit: '',
    isDarkMode: wx.getStorageSync('isDarkMode') || false,
    pageTitle: '全站订单',

    orders: [],
    groupedOrders: [],
    loading: true,
    loadingMore: false,
    loadError: '',
    noPermission: false,

    // 全量分页加载（去掉最近 N 条上限）
    currentPage: 1,
    perPage: PER_PAGE,
    totalOrders: 0,
    allTotalOrders: 0,
    totalPages: 0,
    hasMore: false,

    // 顶部速览统计
    summaryRevenue: '0.00',
    summaryAbnormal: 0,
    summaryActive: 0,

    // 搜索与筛选
    searchQuery: '',
    statusFilter: 'all',
    dateFilter: 'all',
    sourceFilter: 'all',
    hasActiveFilter: false,
    statusTabs: STATUS_TABS,
    dateTabs: DATE_TABS,
    sourceTabs: SOURCE_TABS,

    // 当前展开的订单 id（单选展开，再点收起）
    expandedId: '',

    statusMap: STATUS_MAP,
    fixStatusOptions: FIX_STATUS_OPTIONS,

    // 异常原因气泡
    showStatusPop: false,
    statusPopOrderId: '',
    statusPopText: '',
    statusPopWidth: 0,
    statusPopLeft: 0,
    statusPopCaretLeft: 0,
    statusPopBottom: 0,
    statusPopTop: 0,
    statusPopBelow: false,

    // 价格复制弹层
    showPricePop: false,
    pricePopOrderId: '',
    pricePopTitle: '',
    pricePopPreview: '',

    // 终态状态订正弹层
    showFixSheet: false,
    fixTargetId: '',
    fixTargetNo: '',
    fixCurrentStatus: '',
    fixSaving: false,

    // WXS 滚动引擎
    scrollConfig: { minY: 0, maxY: 0, scrollerH: 0, contentH: 0, listOverflow: false },
    scrollCmd: null,
  },

  lifetimes: {
    attached() {
      const app = getApp()
      this.setData({
        isDarkMode: (app && app.globalData && app.globalData.isDarkMode) || this.data.isDarkMode,
      })
      this._initScrollEngine()
      this._searchTimer = null
      this._unmaskedOwners = {}

      const role = wx.getStorageSync('userRole')
      if (role !== 'admin' && role !== 'super_admin') {
        this.setData({ noPermission: true, loading: false })
        return
      }
      this.loadOrders({ reset: true })
    },
    detached() {
      if (this._searchTimer) { clearTimeout(this._searchTimer); this._searchTimer = null }
      this._destroyScrollEngine()
    },
  },

  pageLifetimes: {
    show() {
      const app = getApp()
      this.setData({
        pageSlide: 'page-fade-in',
        pageExit: '',
        isDarkMode: (app && app.globalData && app.globalData.isDarkMode) || this.data.isDarkMode,
      })
      this._scheduleMeasure()
    },
  },

  methods: {
    onBackGuardLeave() {
      return backGuard.leave(this, BACK_LAYERS)
    },

    // ==================== WXS 滚动引擎 ====================
    _initScrollEngine() {
      this._scrollerH = 0
      this._contentH = 0
      this._maxY = 0
      this._bottomPad = 24
      this._measureTimer = null
      this._scrollRev = 0
      this._scheduleMeasure()
      setTimeout(() => this._scheduleMeasure(), 400)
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
      }, delay || 90)
    },

    _measure() {
      const q = this.createSelectorQuery()
      q.select('.scroller').boundingClientRect()
      q.select('.scroll-content').boundingClientRect()
      q.exec((res) => {
        if (!res || !res[0] || !res[1]) return
        const vp = res[0].height || 0
        const ch = res[1].height || 0
        if (vp < 100 || ch <= 0) return
        this._scrollerH = vp
        this._contentH = ch
        this._maxY = Math.max(0, ch - vp + this._bottomPad)
        this._pushScrollConfig()
      })
    },

    _pushScrollConfig() {
      this._scrollRev = (this._scrollRev || 0) + 1
      this.setData({
        scrollConfig: {
          rev: this._scrollRev,
          minY: 0,
          maxY: Math.round(this._maxY || 0),
          scrollerH: this._scrollerH || 0,
          contentH: this._contentH || 0,
          padPx: this._bottomPad,
          listOverflow: false,
        },
      })
    },

    onWxsScroll() {},

    _syncFilterFlag() {
      const d = this.data
      return !!(
        (d.searchQuery && d.searchQuery.trim()) ||
        d.statusFilter !== 'all' ||
        d.dateFilter !== 'all' ||
        d.sourceFilter !== 'all'
      )
    },

    // ==================== 数据加载（全量分页 + 筛选） ====================
    loadOrders(opts) {
      const o = opts || {}
      const reset = !!o.reset
      const silent = !!o.silent
      const token = wx.getStorageSync('token')
      if (!token) {
        this.setData({ loading: false, loadingMore: false, loadError: '登录已过期，请重新进入小程序' })
        return
      }
      if (this._loading && !reset) return
      const reqSeq = (this._reqSeq = (this._reqSeq || 0) + 1)
      this._loading = true
      const reqPage = reset ? 1 : (this.data.currentPage + 1)

      if (reset) {
        if (!silent) this.setData({ loading: true, loadError: '', loadingMore: false })
      } else {
        this.setData({ loadingMore: true })
      }

      const params = {
        page: reqPage,
        per_page: this.data.perPage,
      }
      const q = (this.data.searchQuery || '').trim()
      if (q) params.q = q
      if (this.data.statusFilter && this.data.statusFilter !== 'all') params.status = this.data.statusFilter
      if (this.data.dateFilter && this.data.dateFilter !== 'all') params.date = this.data.dateFilter
      if (this.data.sourceFilter && this.data.sourceFilter !== 'all') params.source = this.data.sourceFilter

      request({
        url: CONFIG.BASE_URL + '/api/admin/recent_orders',
        method: 'GET',
        header: { 'Authorization': 'Bearer ' + token },
        data: params,
        success: (res) => {
          if (reqSeq !== this._reqSeq) return
          this._loading = false
          if (res.statusCode === 200 && res.data && res.data.success) {
            const d = res.data
            const totalRaw = Number(d.total)
            const incoming = (d.orders || []).map((row) => this._decorate(row))
            const totalSafe = isFinite(totalRaw) && totalRaw >= 0 ? totalRaw : incoming.length
            const allTotalRaw = Number(d.all_total)
            const allTotal = isFinite(allTotalRaw) && allTotalRaw >= 0 ? allTotalRaw : totalSafe
            const totalPages = Math.max(1, Math.ceil(totalSafe / this.data.perPage))
            const merged = reset ? incoming : this._mergeOrders(this.data.orders, incoming)
            const sum = d.summary || {}
            const hasMore = reqPage < totalPages && merged.length < totalSafe

            this.setData({
              orders: merged,
              groupedOrders: _buildGroups(merged),
              loading: false,
              loadingMore: false,
              loadError: '',
              currentPage: reqPage,
              totalOrders: totalSafe,
              allTotalOrders: allTotal,
              totalPages,
              hasMore,
              hasActiveFilter: this._syncFilterFlag(),
              summaryRevenue: _money(sum.revenue_sum != null ? sum.revenue_sum : 0),
              summaryAbnormal: Number(sum.abnormal_count) || 0,
              summaryActive: Number(sum.active_count) || 0,
            }, () => {
              this._scheduleMeasure(80)
            })
          } else {
            this.setData({
              loading: false,
              loadingMore: false,
              loadError: reset ? ((res.data && res.data.message) || '加载失败') : '',
            })
            if (!reset) wx.showToast({ title: '加载更多失败', icon: 'none' })
            this._scheduleMeasure()
          }
        },
        fail: () => {
          if (reqSeq !== this._reqSeq) return
          this._loading = false
          this.setData({
            loading: false,
            loadingMore: false,
            loadError: reset ? '网络错误，请检查连接' : '',
          })
          if (!reset) wx.showToast({ title: '网络错误', icon: 'none' })
          this._scheduleMeasure()
        },
      })
    },

    _mergeOrders(prev, incoming) {
      const seen = {}
      const out = []
      ;(prev || []).forEach((o) => {
        const k = String(o.order_id)
        if (!seen[k]) { seen[k] = true; out.push(o) }
      })
      ;(incoming || []).forEach((o) => {
        const k = String(o.order_id)
        if (!seen[k]) { seen[k] = true; out.push(o) }
      })
      return out
    },

    _decorate(o) {
      const src = o || {}
      const total = Math.round((Number(src.total_price) || 0) * 100) / 100
      const files = (src.files || []).map((f) => {
        const fCopies = Number(f.copies) || 1
        const fPages = Number(f.total_pages != null ? f.total_pages : f.page_count) || 0
        const fSheets = Number(f.total_sheets != null ? f.total_sheets : f.sheet_count) || 0
        const fDup = f.duplex === 'on' ? '双面' : '单面'
        const parts = [fCopies + '份', fDup, fPages + '页']
        if (fSheets > 0) parts.push(fSheets + '张')
        if (f.page_range) parts.push('范围:' + f.page_range)
        const fst = f.status || ''
        return Object.assign({}, f, {
          priceDisplay: _money(f.total_price),
          metaText: parts.join(' · '),
          statusText: (fst && fst !== src.status) ? (STATUS_MAP[fst] || fst) : '',
        })
      })
      const fileCount = Number(src.file_count) || files.length || 0
      const pageCount = Number(src.page_count) || 0
      const sheetCount = Number(src.sheet_count) || 0
      const status = src.status || ''
      const isLocal = src.source === 'local'
      const firstFile = files[0] ? files[0].file_name : ''
      const fileSummary = firstFile
        ? (files.length > 1 ? (firstFile + ' 等 ' + files.length + ' 份') : firstFile)
        : (fileCount + ' 份文件')
      const statParts = [pageCount + ' 页']
      if (sheetCount > 0) statParts.push(sheetCount + ' 张')

      const svc = []
      if (Number(src.delivery_enabled)) svc.push('派送' + (src.delivery_location ? '（' + src.delivery_location + '）' : ''))
      if (Number(src.urgency_price) > 0 || (src.urgency && src.urgency !== 'normal')) svc.push('加急')
      if (Number(src.cover_page)) svc.push('封面')

      const ownerFull = src.owner || src.owner_masked || '—'
      const ownerMasked = src.owner_masked || src.owner || '—'
      const unmasked = !!(this._unmaskedOwners && this._unmaskedOwners[String(src.order_id)])

      const fixable = typeof src.fixable === 'boolean'
        ? src.fixable
        : (MANUAL_FIX_STATUSES.indexOf(status) >= 0)

      const order = {
        order_id: src.order_id,
        id: src.order_id,
        order_number: src.order_number || '',
        owner: ownerFull,
        owner_masked: ownerMasked,
        ownerShown: unmasked ? ownerFull : ownerMasked,
        created_at: src.created_at || '',
        createdFull: _fmtStatusTime(src.created_at) || src.created_at || '',
        dateKey: _dateKeyOf(src.created_at),
        timeHM: _timeHM(src.created_at),
        file_count: fileCount,
        page_count: pageCount,
        sheet_count: sheetCount,
        files,
        fileSummary,
        statText: statParts.join(' · '),
        total_price: total,
        priceDisplay: total.toFixed(2),
        price_pending: !!src.price_pending,
        status,
        statusText: STATUS_MAP[status] || status || '—',
        statusReasonTappable: REASON_STATUSES.indexOf(status) >= 0,
        fixable,
        source: src.source || 'wechat',
        isLocal,
        sourceLabel: isLocal ? '本地' : '云端',
        is_admin_print: !!src.is_admin_print,
        received_label: src.received_label || '',
        receivedShort: _shortDevice(src.received_label),
        remark: src.remark || '',
        serviceText: svc.join(' · '),
        delivery_enabled: src.delivery_enabled || 0,
        delivery_percentage: src.delivery_percentage || 0,
        urgency_price: src.urgency_price || 0,
        cover_page: src.cover_page || 0,
        cover_page_price: src.cover_page_price || 0,
        status_reason: src.status_reason || '',
        manual_status_by: src.manual_status_by || '',
        manual_status_at: src.manual_status_at || '',
      }
      order.statusReasonText = this._statusReasonText(order)
      return order
    },

    _statusReasonText(o) {
      if (!o) return REASON_FALLBACK_TEXT
      const by = String(o.manual_status_by || '').trim()
      const label = STATUS_MAP[o.status] || o.status || '异常状态'
      if (by) {
        const at = _fmtStatusTime(o.manual_status_at) || '未知时间'
        return by + '在' + at + '被标记为' + label
      }
      const reason = String(o.status_reason || '').trim()
      return reason || REASON_FALLBACK_TEXT
    },

    _findOrder(orderId) {
      const key = String(orderId)
      const list = this.data.orders || []
      for (let i = 0; i < list.length; i++) {
        if (list[i] && String(list[i].order_id) === key) return list[i]
      }
      return null
    },

    // ==================== 搜索 / 筛选 / 刷新 / 加载更多 ====================
    onRefresh() {
      this.loadOrders({ reset: true })
    },

    onLoadMore() {
      if (!this.data.hasMore || this.data.loadingMore || this.data.loading) return
      this.loadOrders({ reset: false })
    },

    onSearchInput(e) {
      const val = (e && e.detail && e.detail.value != null) ? String(e.detail.value) : ''
      this.setData({ searchQuery: val, hasActiveFilter: !!(val.trim() || this.data.statusFilter !== 'all' || this.data.dateFilter !== 'all' || this.data.sourceFilter !== 'all') })
      if (this._searchTimer) clearTimeout(this._searchTimer)
      this._searchTimer = setTimeout(() => {
        this._searchTimer = null
        this.loadOrders({ reset: true })
      }, 320)
    },

    onSearchConfirm() {
      if (this._searchTimer) { clearTimeout(this._searchTimer); this._searchTimer = null }
      this.loadOrders({ reset: true })
    },

    onSearchClear() {
      if (this._searchTimer) { clearTimeout(this._searchTimer); this._searchTimer = null }
      this.setData({ searchQuery: '' }, () => this.loadOrders({ reset: true }))
    },

    onSelectStatusFilter(e) {
      const k = e.currentTarget.dataset.key || 'all'
      if (k === this.data.statusFilter) return
      this.setData({ statusFilter: k, expandedId: '' }, () => {
        this.loadOrders({ reset: true })
        this._scrollToTop()
      })
    },

    onQuickBadgeTap(e) {
      const k = e.currentTarget.dataset.status || 'all'
      const next = this.data.statusFilter === k ? 'all' : k
      this.setData({ statusFilter: next, expandedId: '' }, () => {
        this.loadOrders({ reset: true })
        this._scrollToTop()
      })
    },

    onSelectDateFilter(e) {
      const k = e.currentTarget.dataset.key || 'all'
      if (k === this.data.dateFilter) return
      this.setData({ dateFilter: k, expandedId: '' }, () => {
        this.loadOrders({ reset: true })
        this._scrollToTop()
      })
    },

    onSelectSourceFilter(e) {
      const k = e.currentTarget.dataset.key || 'all'
      if (k === this.data.sourceFilter) return
      this.setData({ sourceFilter: k, expandedId: '' }, () => {
        this.loadOrders({ reset: true })
        this._scrollToTop()
      })
    },

    onResetFilters() {
      if (this._searchTimer) { clearTimeout(this._searchTimer); this._searchTimer = null }
      this.setData({
        searchQuery: '',
        statusFilter: 'all',
        dateFilter: 'all',
        sourceFilter: 'all',
        hasActiveFilter: false,
        expandedId: '',
      }, () => {
        this.loadOrders({ reset: true })
        this._scrollToTop()
      })
    },

    _scrollToTop() {
      this.setData({ scrollCmd: { mode: 'top', dur: 220 } })
    },

    // ==================== 展开/收起卡片 + 归属人切换 ====================
    onToggleOrderExpand(e) {
      const id = e.currentTarget.dataset.id
      const next = String(this.data.expandedId) === String(id) ? '' : id
      this.setData({ expandedId: next }, () => this._scheduleMeasure(120))
    },

    onOwnerTap(e) {
      const id = String(e.currentTarget.dataset.id || '')
      if (!id) return
      this._unmaskedOwners[id] = !this._unmaskedOwners[id]
      const nextOrders = (this.data.orders || []).map((o) => {
        if (String(o.order_id) !== id) return o
        return Object.assign({}, o, {
          ownerShown: this._unmaskedOwners[id] ? o.owner : o.owner_masked,
        })
      })
      this.setData({ orders: nextOrders, groupedOrders: _buildGroups(nextOrders) })
    },

    // ==================== 价格复制（简略 + 详细，复用 price_copy.js） ====================
    onPriceTap(e) {
      const o = this._findOrder(e.currentTarget.dataset.id)
      if (!o || o.price_pending) return
      this.setData({
        showPricePop: true,
        pricePopOrderId: o.order_id,
        pricePopTitle: (o.order_number || ('订单 #' + o.order_id)) + ' · ¥' + o.priceDisplay,
        pricePopPreview: priceLine(o),
      })
    },

    onClosePricePop() {
      if (this.data.showPricePop) this.setData({ showPricePop: false })
    },

    onPricePopSimple() {
      const o = this._findOrder(this.data.pricePopOrderId)
      this.setData({ showPricePop: false })
      if (o) this._copySimplePrice(o)
    },

    onPricePopDetail() {
      const o = this._findOrder(this.data.pricePopOrderId)
      this.setData({ showPricePop: false })
      if (o) this._copyDetailPrice(o)
    },

    onPriceCopy(e) {
      const o = this._findOrder(e.currentTarget.dataset.id)
      if (!o || o.price_pending) return
      this._copySimplePrice(o)
    },

    onDetailPriceCopy(e) {
      const o = this._findOrder(e.currentTarget.dataset.id)
      if (!o || o.price_pending) return
      this._copyDetailPrice(o)
    },

    _copySimplePrice(o) {
      wx.setClipboardData({
        data: priceLine(o),
        success: () => wx.showToast({ title: '已复制价格', icon: 'success' }),
        fail: () => wx.showToast({ title: '复制失败', icon: 'none' }),
      })
    },

    _copyDetailPrice(o) {
      getPriceRules((rules) => {
        const text = priceDetailLines(o, rules).join('\n')
        wx.setClipboardData({
          data: text,
          success: () => wx.showToast({ title: '已复制详细价格', icon: 'success' }),
          fail: () => wx.showToast({ title: '复制失败', icon: 'none' }),
        })
      })
    },

    // ==================== 管理员快捷操作：终态状态订正 ====================
    onOpenFixSheet(e) {
      const o = this._findOrder(e.currentTarget.dataset.id)
      if (!o) return
      if (!o.fixable) {
        this.onFixDisabledTip()
        return
      }
      this.setData({
        showFixSheet: true,
        fixTargetId: o.order_id,
        fixTargetNo: o.order_number || ('#' + o.order_id),
        fixCurrentStatus: o.status,
        fixSaving: false,
      })
    },

    onFixDisabledTip() {
      wx.showToast({ title: '进行中订单不可订正，请等终态', icon: 'none' })
    },

    onCloseFixSheet() {
      if (this.data.showFixSheet && !this.data.fixSaving) {
        this.setData({ showFixSheet: false })
      }
    },

    onSubmitFixStatus(e) {
      if (this.data.fixSaving) return
      const newStatus = String(e.currentTarget.dataset.status || '').trim()
      if (MANUAL_FIX_STATUSES.indexOf(newStatus) < 0) return
      const targetId = this.data.fixTargetId
      if (newStatus === this.data.fixCurrentStatus) {
        this.setData({ showFixSheet: false })
        return
      }
      const token = wx.getStorageSync('token')
      if (!token) {
        wx.showToast({ title: '登录已过期', icon: 'none' })
        return
      }
      this.setData({ fixSaving: true })
      request({
        url: CONFIG.BASE_URL + '/api/admin/mobile_order_status',
        method: 'POST',
        header: {
          'Authorization': 'Bearer ' + token,
          'Content-Type': 'application/json',
        },
        data: {
          order_id: targetId,
          status: newStatus,
        },
        success: (res) => {
          this.setData({ fixSaving: false })
          const d = (res && res.data) || {}
          if (res.statusCode === 200 && d.success) {
            const by = d.manual_status_by || ''
            const at = d.manual_status_at || ''
            const nextOrders = (this.data.orders || []).map((o) => {
              if (String(o.order_id) !== String(targetId)) return o
              const updated = Object.assign({}, o, {
                status: newStatus,
                statusText: STATUS_MAP[newStatus] || newStatus,
                statusReasonTappable: REASON_STATUSES.indexOf(newStatus) >= 0,
                manual_status_by: by,
                manual_status_at: at,
                files: (o.files || []).map((f) => Object.assign({}, f, { status: newStatus, statusText: '' })),
              })
              updated.statusReasonText = this._statusReasonText(updated)
              return updated
            })
            this.setData({
              showFixSheet: false,
              orders: nextOrders,
              groupedOrders: _buildGroups(nextOrders),
            }, () => this._scheduleMeasure(80))
            wx.showToast({ title: '已订正为' + (STATUS_MAP[newStatus] || newStatus), icon: 'success' })
          } else {
            wx.showToast({ title: d.message || '订正失败', icon: 'none', duration: 2400 })
          }
        },
        fail: () => {
          this.setData({ fixSaving: false })
          wx.showToast({ title: '网络错误，订正失败', icon: 'none' })
        },
      })
    },

    // ==================== 异常原因气泡 ====================
    onStatusReasonTap(e) {
      const id = e.currentTarget.dataset.id
      if (this.data.showStatusPop && String(this.data.statusPopOrderId) === String(id)) {
        this.setData({ showStatusPop: false })
        return
      }
      const o = this._findOrder(id)
      if (!o) return
      const text = this._statusReasonText(o)
      const win = (typeof wx.getWindowInfo === 'function' ? wx.getWindowInfo() : null) || {}
      const winW = win.windowWidth || 375
      const winH = win.windowHeight || 667
      const popW = Math.min(Math.round(winW * 0.86), winW - 24)
      const q = this.createSelectorQuery()
      q.select('#ro-status-tap-' + id).boundingClientRect()
      q.exec((res) => {
        const rect = res && res[0]
        if (!rect) return
        const left = Math.max(8, Math.min(rect.left + rect.width / 2 - popW / 2, winW - popW - 8))
        const caret = Math.max(18, Math.min(rect.left + rect.width / 2 - left, popW - 18))
        this.setData({
          showStatusPop: true,
          statusPopOrderId: id,
          statusPopText: text,
          statusPopWidth: popW,
          statusPopLeft: left,
          statusPopCaretLeft: caret,
          statusPopBottom: Math.max(8, winH - rect.top + 12),
          statusPopTop: rect.bottom + 12,
          statusPopBelow: false,
        }, () => {
          const q2 = this.createSelectorQuery()
          q2.select('.ro-pop').boundingClientRect()
          q2.exec((r2) => {
            const b = r2 && r2[0]
            if (b && b.top < 8) this.setData({ statusPopBelow: true })
          })
        })
      })
    },

    onCloseStatusPop() {
      if (this.data.showStatusPop) this.setData({ showStatusPop: false })
    },

    noop() {},

    onCopyStatusReason() {
      const text = this.data.statusPopText || ''
      this.setData({ showStatusPop: false })
      if (!text) return
      wx.setClipboardData({
        data: text,
        success: () => wx.showToast({ title: '已复制原因', icon: 'success' }),
        fail: () => wx.showToast({ title: '复制失败', icon: 'none' }),
      })
    },
  },
})
