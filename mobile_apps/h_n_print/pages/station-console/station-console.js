// pages/station-console/station-console.js — 小型打印主机控制台（微信小程序端 · 与主机控制台同级同步）
const { CONFIG } = require('../../utils/config')
const { request } = require('../../utils/request')

const POLL_MS = 3000
const DUPLEX_KEYS = ['none', 'auto', 'manual']
const DUPLEX_LABELS = { none: '仅单面', auto: '自动双面', manual: '手动双面' }
const DUPLEX_OPTIONS = [
  { key: 'none', label: '仅单面' },
  { key: 'auto', label: '自动双面' },
  { key: 'manual', label: '手动双面' }
]
const START_KEYS = ['1', '0']

function fmtClock() {
  const d = new Date()
  const p = n => String(n).padStart(2, '0')
  return p(d.getHours()) + ':' + p(d.getMinutes()) + ':' + p(d.getSeconds())
}

function hasPendingCmd(st, cmd, key, val) {
  const list = Array.isArray(st && st.pending_commands) ? st.pending_commands : []
  return list.some(c => c && c.command === cmd && String(c[key] || '') === String(val || ''))
}

function badgeOf(st) {
  if (st.status === 'fault') return { text: '故障停机', cls: 'sc-badge-err' }
  if (!st.online) return { text: '离线', cls: 'sc-badge-muted' }
  if (st.paused) return { text: '已暂停', cls: 'sc-badge-warn' }
  if (st.claiming) return { text: '在线 · 接单中', cls: 'sc-badge-ok' }
  return { text: '在线 · 未接单', cls: 'sc-badge-warn' }
}

function decorateStation(raw) {
  const st = raw || {}
  const caps = st.capabilities || {}
  const duplex = DUPLEX_KEYS.includes(String(caps.duplex || 'none').toLowerCase())
    ? String(caps.duplex || 'none').toLowerCase()
    : 'none'
  const duplexIdx = DUPLEX_KEYS.indexOf(duplex)
  const autoStart = st.auto_start !== false
  const autoStartIdx = autoStart ? 0 : 1
  const badge = badgeOf(st)
  const af = st.awaiting_flip && st.awaiting_flip.batch_id ? st.awaiting_flip : null
  const queue = (Array.isArray(st.queue_preview) ? st.queue_preview : []).map(q => ({
    task_id: Number(q.task_id) || 0,
    order_id: Number(q.order_id) || 0,
    order_number: q.order_number || ('#' + (q.order_id || '')),
    file_name: q.file_name || '未命名文件',
    copies: Number(q.copies) || 1,
    duplexText: q.simplex ? '单面' : '双面',
    modeTag: q.waiting_start ? '待开始' : (q.auto_print === false ? '人工起打' : '自动'),
    modeCls: (q.waiting_start || q.auto_print === false) ? 'sc-qtag-warn' : 'sc-qtag-info',
    startSent: hasPendingCmd(st, 'start_print', 'task_id', q.task_id)
  }))
  return {
    station_id: st.station_id || '',
    name: st.name || st.station_id || '',
    ownerText: st.owner_name ? ('归属 ' + st.owner_name) : '未绑定所有者',
    online: !!st.online,
    claiming: !!st.claiming,
    paused: !!st.paused,
    status: st.status || 'offline',
    badgeText: badge.text,
    badgeCls: badge.cls,
    duplex: duplex,
    duplexIdx: duplexIdx,
    autoStart: autoStart,
    autoStartIdx: autoStartIdx,
    queueDepth: Number(st.queue_depth) || 0,
    awaitingFlip: af ? {
      task_id: Number(af.task_id) || 0,
      order_id: Number(af.order_id) || 0,
      batch_id: String(af.batch_id || ''),
      file_name: af.file_name || '双面文件',
      sheets_expected: Number(af.sheets_expected) || 0,
      confirmSent: hasPendingCmd(st, 'flip_confirm', 'batch_id', af.batch_id)
    } : null,
    queue: queue
  }
}

Component({
  data: {
    pageSlide: 'page-init',
    pageExit: '',
    isDarkMode: wx.getStorageSync('isDarkMode') || false,
    scrollConfig: { minY: 0, maxY: 0, scrollerH: 0, contentH: 0, listOverflow: false },
    scrollCmd: null,

    loading: true,
    busy: false,
    loadError: '',
    statsText: '正在同步小型打印主机状态…',
    stations: [],
    duplexOptions: DUPLEX_OPTIONS,
    // 滑块跟手拖动状态：key = "duplex:<sid>" | "start:<sid>" → 百分比 0..(n-1)*100，-1 表示未拖动
    segDrag: {}
  },

  pageLifetimes: {
    show() {
      let dark = false
      try { dark = !!(getApp().globalData && getApp().globalData.isDarkMode) } catch (e) { dark = !!wx.getStorageSync('isDarkMode') }
      this.setData({ isDarkMode: dark, pageSlide: 'page-fade-in', pageExit: '' })
      this._loadStations(false)
      this._startPoll()
    },
    hide() {
      this._stopPoll()
    }
  },

  lifetimes: {
    attached() {
      const app = getApp()
      if (app && app.globalData) {
        this.setData({ isDarkMode: !!app.globalData.isDarkMode })
      }
      if (app && typeof app.onThemeChange === 'function') {
        this._unsubTheme = app.onThemeChange(dark => this.setData({ isDarkMode: !!dark }))
      }
      this._loadStations(false)
      this._startPoll()
    },
    detached() {
      this._stopPoll()
      if (typeof this._unsubTheme === 'function') {
        this._unsubTheme()
        this._unsubTheme = null
      }
    }
  },

  methods: {
    _startPoll() {
      this._stopPoll()
      this._pollTimer = setInterval(() => this._loadStations(true), POLL_MS)
    },

    _stopPoll() {
      if (this._pollTimer) {
        clearInterval(this._pollTimer)
        this._pollTimer = null
      }
    },

    _scheduleMeasure() {
      setTimeout(() => {
        const q = this.createSelectorQuery()
        q.select('.scroller').boundingClientRect()
        q.select('.scroll-content').boundingClientRect()
        q.exec(res => {
          if (!res || !res[0] || !res[1]) return
          const scrollerH = res[0].height || 0
          const contentH = res[1].height || 0
          const maxY = Math.max(0, contentH - scrollerH)
          this.setData({
            scrollConfig: { minY: 0, maxY, scrollerH, contentH, listOverflow: maxY > 0 }
          })
        })
      }, 60)
    },

    _authHeader() {
      const token = wx.getStorageSync('token') || ''
      return token ? { Authorization: 'Bearer ' + token } : {}
    },

    _loadStations(silent) {
      if (this._loadingReq) return
      this._loadingReq = true
      if (!silent && this.data.stations.length === 0) {
        this.setData({ loading: true, loadError: '' })
      }
      request({
        url: CONFIG.BASE_URL + '/api/station/list',
        method: 'GET',
        header: this._authHeader(),
        success: res => {
          const d = res && res.data
          if (res.statusCode === 200 && d && d.success) {
            const list = (Array.isArray(d.stations) ? d.stations : []).map(decorateStation)
            const onlineCnt = list.filter(s => s.online).length
            this.setData({
              loading: false,
              loadError: '',
              stations: list,
              statsText: '共 ' + list.length + ' 台主机 · ' + onlineCnt + ' 台在线 · 更新 ' + fmtClock()
            })
          } else {
            this.setData({
              loading: false,
              loadError: (d && d.message) || ('加载失败（HTTP ' + res.statusCode + '）')
            })
          }
          this._scheduleMeasure()
        },
        fail: () => {
          if (!silent) {
            this.setData({ loading: false, loadError: '网络错误，请检查连接后重试' })
          }
        },
        complete: () => {
          this._loadingReq = false
        }
      })
    },

    _postAction(path, data, okMsg) {
      if (this.data.busy) return
      this.setData({ busy: true })
      request({
        url: CONFIG.BASE_URL + path,
        method: 'POST',
        header: Object.assign({ 'Content-Type': 'application/json' }, this._authHeader()),
        data: data,
        success: res => {
          const d = res && res.data
          if (res.statusCode >= 200 && res.statusCode < 300 && d && d.success) {
            const dup = d.duplicate ? '（已同步去重）' : ''
            wx.showToast({ title: (okMsg || d.message || '操作成功') + dup, icon: 'none' })
            this._loadStations(true)
          } else {
            wx.showToast({ title: (d && d.message) || ('操作失败 ' + res.statusCode), icon: 'none' })
          }
        },
        fail: () => wx.showToast({ title: '网络异常', icon: 'none' }),
        complete: () => this.setData({ busy: false })
      })
    },

    // ── 玻璃滑块触摸跟手拖动（对齐 me.js / index.js 手感） ──
    onSegTouchStart(e) {
      if (this.data.busy) return
      const { kind, sid, count } = e.currentTarget.dataset
      const touch = e.touches && e.touches[0]
      if (!kind || !sid || !touch) return
      const n = Number(count) || 2
      const key = kind + ':' + sid
      const st = this.data.stations.find(x => x.station_id === sid)
      const curIdx = st ? (kind === 'duplex' ? st.duplexIdx : st.autoStartIdx) : 0
      this._segCtx = {
        key, kind, sid, count: n,
        startX: touch.clientX,
        startY: touch.clientY,
        curIdx,
        width: 0,
        moved: false,
        pct: curIdx * 100
      }
      const q = this.createSelectorQuery()
      q.select('#seg-' + kind + '-' + sid).boundingClientRect(rect => {
        if (rect && this._segCtx && this._segCtx.key === key) {
          this._segCtx.width = rect.width || 0
        }
      }).exec()
    },

    onSegTouchMove(e) {
      const ctx = this._segCtx
      const touch = e.touches && e.touches[0]
      if (!ctx || !touch || !ctx.width) return
      const dx = touch.clientX - ctx.startX
      const dy = touch.clientY - ctx.startY
      if (!ctx.moved && Math.abs(dy) > Math.abs(dx) && Math.abs(dy) > 8) {
        this._segCtx = null
        return
      }
      if (Math.abs(dx) < 6) return
      ctx.moved = true
      const slotW = ctx.width / ctx.count
      const rawPct = ctx.curIdx * 100 + (dx / slotW) * 100
      const pct = Math.max(0, Math.min((ctx.count - 1) * 100, rawPct))
      ctx.pct = pct
      this.setData({ ['segDrag.' + ctx.key]: pct })
    },

    onSegTouchEnd() {
      const ctx = this._segCtx
      this._segCtx = null
      if (!ctx || !ctx.moved) return
      const targetIdx = Math.max(0, Math.min(ctx.count - 1, Math.round(ctx.pct / 100)))
      this.setData({ ['segDrag.' + ctx.key]: -1 })
      if (targetIdx === ctx.curIdx) return
      if (ctx.kind === 'duplex') {
        this._commitDuplex(ctx.sid, DUPLEX_KEYS[targetIdx])
      } else {
        this._commitAutoStart(ctx.sid, START_KEYS[targetIdx] === '1')
      }
    },

    _commitDuplex(sid, val) {
      const idx = DUPLEX_KEYS.indexOf(val)
      if (idx < 0) return
      const stations = this.data.stations.map(s => (
        s.station_id === sid ? Object.assign({}, s, { duplex: val, duplexIdx: idx }) : s
      ))
      this.setData({ stations })
      this._postAction(
        '/api/station/register',
        { station_id: sid, capabilities: { duplex: val } },
        '已切为' + (DUPLEX_LABELS[val] || val)
      )
    },

    _commitAutoStart(sid, autoStart) {
      const stations = this.data.stations.map(s => (
        s.station_id === sid ? Object.assign({}, s, { autoStart, autoStartIdx: autoStart ? 0 : 1 }) : s
      ))
      this.setData({ stations })
      this._postAction(
        '/api/station/register',
        { station_id: sid, auto_start: autoStart, capabilities: { auto_start: autoStart } },
        autoStart ? '已切为自动出纸' : '已切为人工点开始'
      )
    },

    onRefresh() {
      this._loadStations(false)
    },

    onToggleClaim(e) {
      const { sid, cur } = e.currentTarget.dataset
      if (!sid) return
      const claiming = cur === true || cur === '1'
      if (claiming) {
        wx.showModal({
          title: '停止接单',
          content: '确认关闭 ' + sid + ' 的云端接单？关闭后工作台与移动端将看不到此主机。',
          confirmColor: '#FF3B30',
          success: r => {
            if (r.confirm) this._postAction('/api/station/claim', { station_id: sid, enable: false }, '已关闭接单')
          }
        })
      } else {
        this._postAction('/api/station/claim', { station_id: sid, enable: true }, '已启用接单')
      }
    },

    onTogglePause(e) {
      const { sid, cur } = e.currentTarget.dataset
      if (!sid) return
      const paused = cur === true || cur === '1'
      if (paused) {
        this._postAction('/api/station/resume', { station_id: sid }, '已恢复接单')
      } else {
        wx.showModal({
          title: '暂停接单',
          content: '确认暂停 ' + sid + '？暂停期间保留在列表中，但不再领取新单。',
          confirmColor: '#FF9500',
          success: r => {
            if (r.confirm) {
              this._postAction('/api/station/pause', { station_id: sid, reason: '小程序手动暂停', mode: 'soft' }, '已暂停接单')
            }
          }
        })
      }
    },

    onSetDuplex(e) {
      const { sid, val } = e.currentTarget.dataset
      if (!sid || !val) return
      this._commitDuplex(sid, val)
    },

    onSetAutoStart(e) {
      const { sid, val } = e.currentTarget.dataset
      if (!sid) return
      this._commitAutoStart(sid, val === '1' || val === true)
    },

    onStartPrint(e) {
      const { sid, tid, oid } = e.currentTarget.dataset
      if (!sid) return
      this._postAction(
        '/api/station/command',
        { station_id: sid, command: 'start_print', task_id: Number(tid) || 0, order_id: Number(oid) || 0, source: 'mobile' },
        '已下发开始出纸'
      )
    },

    onFlipConfirm(e) {
      const { sid, tid, oid, bid } = e.currentTarget.dataset
      if (!sid || !bid) return
      this._postAction(
        '/api/station/command',
        { station_id: sid, command: 'flip_confirm', task_id: Number(tid) || 0, order_id: Number(oid) || 0, batch_id: String(bid), source: 'mobile' },
        '已确认翻纸，继续第 2 趟'
      )
    },

    onFlipSkip(e) {
      const { sid, tid, oid, bid } = e.currentTarget.dataset
      if (!sid || !bid) return
      wx.showModal({
        title: '跳过第 2 趟',
        content: '确认跳过本批第 2 趟？（不会判失败，将记入半成品补救台账）',
        confirmColor: '#FF9500',
        success: r => {
          if (r.confirm) {
            this._postAction(
              '/api/station/command',
              { station_id: sid, command: 'flip_skip', task_id: Number(tid) || 0, order_id: Number(oid) || 0, batch_id: String(bid), reason: '小程序跳过第 2 趟', source: 'mobile' },
              '已跳过，记入半成品补救'
            )
          }
        }
      })
    }
  }
})
