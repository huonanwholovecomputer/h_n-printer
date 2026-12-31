// app.js
const { CONFIG } = require('./utils/config')
const { request } = require('./utils/request')   // D5 第 7 条：统一请求封装（401 自动续登重放）
const logger = require('./utils/logger')         // 前端异常上报（POST /api/log/report，裸 wx.request）

App({
  onLaunch() {
    // 前端日志上报：接管 console.error 并起发送定时器（见 utils/logger.js）。
    // 放在最前面 —— 后面主题初始化再出什么错，也还有上报通道；日志自身异常一律吞掉。
    try { logger.install() } catch (e) { /* 日志挂了不能拖垮启动 */ }

    this.globalData._firstLaunch = true

    // 初始化主题：'auto' | 'light' | 'dark'
    const themeMode = wx.getStorageSync('themeMode') || 'auto'
    this.globalData.themeMode = themeMode

    // 获取当前系统主题（需 darkmode: true）
    try {
      const { theme } = wx.getAppBaseInfo()
      this.globalData._systemTheme = theme || 'light'
    } catch (e) {
      this.globalData._systemTheme = 'light'
    }

    // 计算实际生效的主题
    this._resolveEffectiveTheme()
    this._syncNativeBackground()

    // 监听系统主题变化
    if (typeof wx.onThemeChange === 'function') {
      wx.onThemeChange((res) => {
        this.globalData._systemTheme = res.theme || 'light'
        // 仅在自动模式下跟随系统
        if (this.globalData.themeMode === 'auto') {
          this._resolveEffectiveTheme()
          this._syncThemeToAllPages()
          this._syncNativeBackground()
        }
      })
    }
  },

  onShow() {
    if (!this.globalData._firstLaunch) {
      this.globalData._resumedFromBackground = true
    }
    this.globalData._firstLaunch = false
  },

  // 未捕获异常：小程序里 JS 报错不会崩页面，用户只看到"点了没反应"；这类错误平时
  // 只进 console，线上根本查不到。这里送给后端（队列/限速/脱敏都在 logger 内部）。
  onError(err) {
    try { logger.logError(err) } catch (e) { /* 日志自身异常吞掉 */ }
  },

  // 未被 catch 的 Promise 拒绝（await 漏 try/catch 最常见）
  onUnhandledRejection(res) {
    try {
      logger.logError('未处理的 Promise 拒绝', res && res.reason)
    } catch (e) { /* 日志自身异常吞掉 */ }
  },

  // 根据 themeMode + _systemTheme 计算 isDarkMode
  _resolveEffectiveTheme() {
    let isDark
    if (this.globalData.themeMode === 'auto') {
      isDark = this.globalData._systemTheme === 'dark'
    } else {
      isDark = this.globalData.themeMode === 'dark'
    }
    this.globalData.isDarkMode = isDark
    wx.setStorageSync('isDarkMode', isDark)
  },

  // 同步主题到所有活跃页面（含各 Tab 页的 custom-tab-bar 实例）
  _syncThemeToAllPages() {
    const isDark = this.globalData.isDarkMode
    const syncTabBar = (page) => {
      try {
        const tb = page && page.getTabBar && page.getTabBar()
        if (tb && tb.setData) tb.setData({ dark: isDark })
      } catch (e) {}
    }
    // 1. 更新当前页面栈中的页面（不加 themeSwitching，让 CSS transition 自然播放）
    const activePages = getCurrentPages()
    activePages.forEach(page => {
      if (page.setData) {
        page.data.isDarkMode = isDark
        page.setData({ isDarkMode: isDark, themeMode: this.globalData.themeMode })
      }
      syncTabBar(page)
    })

    // 2. 更新注册表中的全部页面实例（包括缓存 tab 页，不触发视觉变化）
    ;(this.globalData._pageRegistry || []).forEach(page => {
      if (page !== activePages.find(p => p === page)) {
        page.data.isDarkMode = isDark
        page.setData({ isDarkMode: isDark, themeMode: this.globalData.themeMode })
        syncTabBar(page)
      }
    })

    // 3. 同步原生背景
    this._syncNativeBackground()
  },

  // 供页面调用：切换主题模式，返回新的 { themeMode, isDarkMode }
  toggleTheme() {
    // auto → dark → light → auto
    const order = ['auto', 'dark', 'light']
    const cur = this.globalData.themeMode
    const idx = order.indexOf(cur)
    const next = order[(idx + 1) % 3]
    this._applyThemeMode(next)
    // 同步到后端（静默，不阻塞 UI）
    this._saveThemeToServer(next)
    return { themeMode: next, isDarkMode: this.globalData.isDarkMode }
  },

  // 从服务端同步主题（/api/me 返回 theme_mode 后调用）
  // serverTheme: 'auto' | 'light' | 'dark' | undefined
  syncThemeFromServer(serverTheme) {
    if (!serverTheme || !['auto', 'light', 'dark'].includes(serverTheme)) return
    // 服务端主题与当前不一致时覆盖（用户在另一设备修改了主题）
    if (serverTheme !== this.globalData.themeMode) {
      this._applyThemeMode(serverTheme)
    }
  },

  // 内部：应用主题模式
  _applyThemeMode(mode) {
    this.globalData.themeMode = mode
    wx.setStorageSync('themeMode', mode)
    this._resolveEffectiveTheme()
    this._syncThemeToAllPages()
    this._syncNativeBackground()
  },

  // 同步原生窗口背景色 + 导航栏颜色，避免深色模式下页面切换时露出白色窗口背景
  _syncNativeBackground() {
    const isDark = this.globalData.isDarkMode
    const bg = isDark ? '#1F1F22' : '#F2F2F7'
    wx.setBackgroundColor({
      backgroundColor: bg,
      backgroundColorTop: bg,
      backgroundColorBottom: bg,
    })
    try {
      wx.setNavigationBarColor({ frontColor: isDark ? '#ffffff' : '#000000', backgroundColor: bg })
    } catch (e) { /* 兼容 */ }
  },

  // 保存主题到后端（D5 第 7 条：走 utils/request —— 401 时自动续登重放；
  // 该封装无 toast/跳转副作用，失败只走这里的空 fail，不改变原有静默行为）
  _saveThemeToServer(themeMode) {
    const token = wx.getStorageSync('token')
    if (!token) return
    request({
      url: CONFIG.BASE_URL + '/api/me/theme',
      method: 'PUT',
      header: {
        'Authorization': 'Bearer ' + token,
        'content-type': 'application/json',
      },
      data: { theme_mode: themeMode },
      success: () => {},
      fail: () => {},
    })
  },

  globalData: {
    userInfo: null,
    token: null,
    openid: null,
    _resumedFromBackground: false,
    _firstLaunch: true,
    themeMode: 'auto',
    isDarkMode: false,
    _systemTheme: 'light',
    _pageRegistry: [],  // 所有存活页面实例，供主题切换直接覆写缓存页数据
    // S2-09（DS-22）：管理员"查看某用户订单"的目标交接位。openid 不再拼进页面 URL
    // （页面栈/截图/真机调试都会把它带出去），由跳转方写入、user-orders 页读取后清空。
    userOrdersTarget: null,
  }
})
