# -*- coding: utf-8 -*-
"""后端蓝图模块（2026-12-22 单文件巨石拆分）：app.py 的路由组按域迁到这里。

约定：每个 *_bp.py 暴露 register_<name>_blueprint(app_obj, deps, app_module)，由 app.py
在模块末尾调用；注册时保持原 endpoint 名（app.add_url_rule），不改变 url_for 兼容性。
"""
