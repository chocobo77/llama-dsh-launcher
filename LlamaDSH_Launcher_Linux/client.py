#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""LlamaDSH Launcher — GTK3 客户端(与网页端同一套 UI,经 WebKit2 渲染)。

- 主窗口 = WebKit2 WebView 指向本地服务;关闭窗口 = 收进托盘并进入轻量化模式
  (QQ/微信式:后台只留低频保活,大幅降低资源占用;再次打开时重建窗口)
- 托盘 = 纯 Python 的 StatusNotifierItem + dbusmenu(GNOME ubuntu-appindicator
  扩展支持),左键/菜单"显示主窗口"重建窗口
- 服务自举:若本地服务(8788)未响应,自动以 detached 方式拉起 main.py——
  客户端退出不影响已启动的 llama/DSH(它们本就是分离会话)
- 运行于 root/无图形环境时自动降级为"仅服务+浏览器"并给出提示

用法:client.py [--minimized] [--url URL] [--port N]
"""
import os
import sys
import json
import time
import signal
import argparse
import threading
import subprocess
import urllib.request

try:
    # 窗口进程常由托盘以 stdout→日志文件 的方式拉起, 默认块缓冲会让
    # "[client] …" 这类诊断迟迟不落盘(排查时像"什么都没发生")
    sys.stdout.reconfigure(line_buffering=True)
except Exception:
    pass

APP_DIR = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, APP_DIR)
import appicon   # noqa: E402  图标自举(hicolor 主题 + 窗口/托盘图标统一)
import posixuser   # noqa: E402  查 passwd, 不拼 "/home/<用户>"

try:  # python3-dbus: 托盘 SNI 需要; 缺失时客户端降级为无托盘模式
    import dbus
    import dbus.service
    _DBUS_OK = True
except Exception:
    dbus = None
    _DBUS_OK = False
APP_ID = "llamadsh-launcher"
DEFAULT_PORT = 8788
ICON_DIR = os.path.join(APP_DIR, "assets")

# ---------------------------------------------------------------- 服务自举 --

def _server_url(port):
    return "http://127.0.0.1:%d" % port


def _probe(url, timeout=1.5):
    """存活探测: 打免鉴权的 /api/probe(瘦, 只答 ok)。别拿 /api/status 探测 ——
    它带 token 才有响应(1.4.6 起), 探测语义只需要"服务在不在"。"""
    try:
        with urllib.request.urlopen(url + "/api/probe", timeout=timeout) as r:
            return json.loads(r.read().decode("utf-8", "replace"))
    except Exception:
        return None


def ensure_server(port):
    """服务未响应则拉起(detached, 客户端退出不影响)。返回实际可用的 URL。"""
    base = _server_url(port)
    if _probe(base) is not None:
        return base
    for i in range(20):  # 端口被占则顺延
        p = port + i
        if _probe(_server_url(p)) is not None:
            return _server_url(p)
    env = dict(os.environ)
    if os.geteuid() == 0:
        # 保险: sudo 血统修正。家目录要查 passwd 而不是拼 "/home/<用户>" —— 对 LDAP/AD 接入
        # 或自定义家目录的用户, 拼出来的路径不存在, 那种情况不设 HOME 也比设一个不存在的 HOME 好
        h = posixuser.user_home(posixuser.sudo_initiator())
        if h:
            env["HOME"] = h
    subprocess.Popen([sys.executable, os.path.join(APP_DIR, "main.py"), "-p", str(port)],
                     cwd=APP_DIR, env=env, stdin=subprocess.DEVNULL,
                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                     start_new_session=True)
    for _ in range(40):
        st = _probe(base)
        if st is not None:
            return base
        time.sleep(0.5)
    for i in range(1, 20):  # 兜底: 扫顺延端口
        if _probe(_server_url(port + i)) is not None:
            return _server_url(port + i)
    return None


def _api_token():
    """main.py 启动时写入的 0600 token 文件; POST 需带 X-Auth。"""
    try:
        with open(os.path.expanduser("~/.dsh_launcher_token"), encoding="utf-8") as f:
            return f.read().strip()
    except OSError:
        return ""


def set_lightweight(base, on):
    try:
        req = urllib.request.Request(base + "/api/lightweight",
                                     data=json.dumps({"on": bool(on)}).encode(),
                                     headers={"Content-Type": "application/json",
                                              "X-Auth": _api_token()})
        urllib.request.urlopen(req, timeout=3)
        return True
    except Exception:
        return False


def _pictures_dir():
    """「图片」目录(XDG user-dirs, 中文桌面是 ~/图片); 取不到回退家目录。"""
    home = os.path.expanduser("~")
    cfg = os.path.join(home, ".config", "user-dirs.dirs")
    try:
        with open(cfg, encoding="utf-8") as f:
            for ln in f:
                if ln.startswith("XDG_PICTURES_DIR="):
                    p = ln.split("=", 1)[1].strip().strip('"').replace("$HOME", home)
                    if os.path.isdir(p):
                        return p
    except OSError:
        pass
    return home


def _save_snapshot(web, rect, marker_dir):
    """WebKit 原生快照(整页) → 按监测区矩形(CSS px × 缩放)裁剪 → PNG(CS RenderTargetBitmap 同语义)。
    结果写回 snapshot-result 标记供页面轮询。"""
    from gi.repository import WebKit2
    import cairo
    # 能力探测: 把 cairo.Surface(WebKit 快照)传回 Python 需要 python3-gi-cairo(gi._gi_cairo)。
    # 缺它时 get_snapshot_finish 必抛 "Couldn't find foreign struct converter" —— 立即回执
    # 让页面改走矢量快照, 而不是等页面 6s 超时。
    try:
        import gi._gi_cairo  # noqa: F401
    except ImportError:
        res_obj = {"ok": False, "fallback": "svg",
                   "error": "本机缺 python3-gi-cairo, 窗口模式也无法导出 PNG(可安装: sudo apt install python3-gi-cairo)"}
        print("[client] 监测快照不可用: 缺 python3-gi-cairo, 已通知页面改存矢量快照")
        try:
            with open(os.path.join(marker_dir, "snapshot-result"), "w", encoding="utf-8") as f:
                json.dump(res_obj, f)
        except OSError:
            pass
        return

    def done(_src, res, _ud):
        try:
            # WebKitGTK ≥2.50 是实例方法 web.get_snapshot_finish(res); 旧版是模块级函数
            fin = getattr(web, "get_snapshot_finish", None) or getattr(WebKit2, "web_view_get_snapshot_finish", None)
            surf = fin(res)
            try:
                scale = web.get_scale_factor() or 1
            except Exception:
                scale = 1
            W, H = surf.get_width(), surf.get_height()
            x0 = max(0, min(W - 1, int(rect.get("x", 0) * scale)))
            y0 = max(0, min(H - 1, int(rect.get("y", 0) * scale)))
            w = max(1, min(W - x0, int(round(rect.get("w", 0) * scale))))
            h = max(1, min(H - y0, int(round(rect.get("h", 0) * scale))))
            out = cairo.ImageSurface(cairo.Format.ARGB32, w, h)
            ctx = cairo.Context(out)
            ctx.set_source_surface(surf, -x0, -y0)
            ctx.paint()
            path = os.path.join(_pictures_dir(), "monitor-%s.png" % rect.get("ts", "now"))
            out.write_to_png(path)
            res_obj = {"ok": True, "path": path}
            print("[client] 已保存监测快照: %s (%dx%d)" % (path, w, h))
        except Exception as ex:
            res_obj = {"ok": False, "fallback": "svg", "error": "%s: %s" % (type(ex).__name__, ex)}
            print("[client] 监测快照失败(改存矢量快照): %s" % ex)
        try:
            with open(os.path.join(marker_dir, "snapshot-result"), "w", encoding="utf-8") as f:
                json.dump(res_obj, f)
        except OSError:
            pass
        return False

    web.get_snapshot(WebKit2.SnapshotRegion.FULL_DOCUMENT, WebKit2.SnapshotOptions.NONE,
                     None, done, None)


def open_dir_gtk(path):
    subprocess.Popen(["xdg-open", path], stdout=subprocess.DEVNULL,
                     stderr=subprocess.DEVNULL)


def hand_off_url(uri):
    """把网页里的链接交系统浏览器, 只接 http/https, 返回是否交出去了。

    与 main.py `_open_external` 同一道白名单: 页面(尤其 DSH 渲染的外部内容)里
    可能出现 mailto:/file:/javascript: 之类的 scheme, 把任意串原样交给 xdg-open
    等于让网页去驱动桌面程序。
    """
    if not uri or not uri.startswith(("http://", "https://")):
        return False
    try:
        subprocess.Popen(["xdg-open", uri], stdin=subprocess.DEVNULL,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        return True
    except Exception:
        return False

# ---------------------------------------------------------------- GTK 客户端 --

def run_gtk(base_url):
    import gi
    gi.require_version("Gtk", "3.0")
    gi.require_version("WebKit2", "4.1")
    from gi.repository import Gtk, GLib, Gdk, WebKit2

    state = {"win": None, "quit": False}

    # ---------------------------------------------------------- 轻量化切换 --
    def apply_lightweight(on):
        # T1: 关窗路径在 main_quit 前同步调用(带 3s 超时), daemon 线程会在
        # 进程退出时被硬杀 —— 异步发送会让轻量化永远到不了服务端
        ok = set_lightweight(base_url, on)
        print("[client] 轻量化模式: %s%s" % ("开(后台低频保活)" if on else "关",
              "" if ok else "(通知服务失败)"))

    # -------------------------------------------------------------- 主窗口 --
    def build_window():
        GLib.set_prgname(APP_ID)
        GLib.set_application_name("DeepSeek Harness & Llama 启动器")
        win = Gtk.Window(title="DeepSeek Harness & Llama 启动器")
        win.set_default_size(1400, 950)
        # 图标: 先自举进用户图标主题(托盘/应用菜单/窗口同一套), 再按文件挂到窗口
        appicon.install_user_icons()
        try:
            Gtk.Window.set_default_icon_name(appicon.ICON_NAME)
        except Exception:
            pass
        icon_file = appicon.window_icon_path() or os.path.join(ICON_DIR, "icon256.png")
        if os.path.isfile(icon_file):
            win.set_icon_from_file(icon_file)
        try:
            import warnings as _w
            with _w.catch_warnings():
                _w.simplefilter("ignore", DeprecationWarning)
                win.set_wmclass(APP_ID, APP_ID)  # XWayland 下的 StartupWMClass
        except Exception:
            pass

        # WebKit 磁盘缓存: set_disk_cache_directory 在新版已废弃且"does nothing"
        # (实测告警), 改用 WebsiteDataManager —— 必须在创建 WebView 之前挂上
        ctx = WebKit2.WebContext.get_default()
        try:
            mgr = WebKit2.WebsiteDataManager(
                base_data_directory=os.path.expanduser(
                    "~/.local/share/llamadsh-launcher/webkit"),
                base_cache_directory=os.path.expanduser(
                    "~/.cache/llamadsh-launcher/webkit"))
            ctx.set_website_data_manager(mgr)
        except Exception:
            pass
        web = WebKit2.WebView()
        # 外部链接(http://127.0.0.1:3080 等)交给系统浏览器打开;
        # 弹窗(window.open/_blank)走 create 信号, 不接就会被静默吞掉
        web.connect("decide-policy", _on_policy)
        web.connect("create", _on_create)
        sw = Gtk.ScrolledWindow()
        sw.add(web)
        win.add(sw)
        win.show_all()
        apply_lightweight(False)  # 窗口打开 = 恢复 3s 正常监控(轻量化只属于托盘驻留态)

        def on_delete(_w, _e):
            # QQ/微信式收进托盘: 窗口进程整体退出(WebKit 子进程随之退出),
            # 托盘助手(tray.py)常驻图标; 托盘"显示主窗口"时按需重新拉起本进程
            apply_lightweight(True)
            state["quit"] = True
            GLib.idle_add(Gtk.main_quit)
            return True  # 阻止默认销毁
        # SIGTERM/SIGINT 走同一路径(CPython 的 signal handler 在 Gtk.main() 阻塞于 C 时
        # 不会被调度; unix_signal_add 挂进 GLib 主循环才能及时处理注销会话/kill 场景)
        for sig in (signal.SIGTERM, signal.SIGINT):
            GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, sig,
                                 lambda s=sig: (apply_lightweight(True),
                                                state.__setitem__("quit", True),
                                                Gtk.main_quit()) and False or False)
        win.connect("delete-event", on_delete)

        # 监测页截图请求(每 1s 轮询标记; 页面经 /api/snapshot 写入, 与 main.py _marker_dir 同目录)
        def poll_snapshot():
            import tempfile
            d = os.path.join(tempfile.gettempdir(), "llamadsh-%d" % os.getuid())
            p = os.path.join(d, "snapshot")
            if os.path.isfile(p):
                try:
                    with open(p, encoding="utf-8") as f:
                        rect = json.load(f)
                    os.remove(p)
                    _save_snapshot(web, rect, d)
                except Exception as ex:
                    print("[client] 读截图请求失败: %s" % ex)
            return True
        GLib.timeout_add_seconds(1, poll_snapshot)
        state["win"] = win
        web.load_uri(base_url)
        return win

    def _on_policy(_web, decision, dtype):
        # uri 先绑定: 以前取 URI 失败时这里 NameError 被 except 吞掉, 却仍执行到末尾的
        # decision.ignore() —— 内部导航被忽略, 表现是点页面后一片白屏。
        uri = ""
        try:
            import warnings as _w
            with _w.catch_warnings():
                # 新 WebKit 废弃 get_request(导航类才有 navigation_request),
                # 但非导航决定仍需它取 URI —— 静音警告, 语义不变
                _w.simplefilter("ignore", DeprecationWarning)
                uri = decision.get_request().get_uri()
        except Exception:
            pass
        try:
            if not uri or uri == base_url or uri.startswith(base_url + "/"):
                decision.use()              # 本应用自己的页面: 照常渲染
                return
            # 外部链接一律交系统浏览器, 不在本窗口里跳转(与 Windows 版一致)
            if hand_off_url(uri):
                decision.ignore()
            else:
                # 交不出去(非 http/https、无 xdg-open)也别吞掉导航,
                # 否则"点了链接毫无反应"又变成老症状
                decision.use()
        except Exception:
            try:
                decision.use()
            except Exception:
                pass

    def _on_create(_web, action):
        """window.open / target=_blank 触发的是 **create** 信号(不是 decide-policy)。

        不接这个信号时 WebKit 取不到新 WebView, 于是把弹窗**静默丢弃** ——
        前端按钮"点了没反应"正是这个原因(decide-policy 只管导航, 管不到弹窗)。
        统一交系统浏览器, 且返回 None 表示不新建窗口。
        """
        uri = ""
        try:
            uri = action.get_uri()          # 新版 WebKitGTK
        except Exception:
            try:
                uri = action.get_request().get_uri()
            except Exception:
                pass
        hand_off_url(uri)                   # 非 http/https 一律不开(见 hand_off_url)
        return None

    build_window()

    Gtk.main()


def _acquire_window_lock():
    """窗口进程单例: 已有窗口时再点托盘直接退出(fcntl + sys.exit)。"""
    import fcntl
    path = os.path.join(os.path.expanduser("~"), ".llamadsh_launcher_window.lock")
    # "a" 而非 "w": "w" 会在**抢锁之前**就把文件截空, 于是第二个窗口(必然抢锁失败)
    # 顺手抹掉了第一个窗口写进去的 PID, 排查时看不到是谁占着锁。拿到锁后才写。
    fh = open(path, "a")
    try:
        fcntl.flock(fh, fcntl.LOCK_EX | fcntl.LOCK_NB)
        fh.seek(0)
        fh.truncate(0)
        fh.write(str(os.getpid()))
        fh.flush()
        # fd 需要持有到进程结束: 挂到模块全局防止 GC 关闭释放锁
        global _win_lock_fh
        _win_lock_fh = fh
        return True
    except OSError:
        return False


_win_lock_fh = None


def main():
    ap = argparse.ArgumentParser(description="LlamaDSH Launcher 客户端(GTK)")
    ap.add_argument("-p", "--port", type=int, default=DEFAULT_PORT)
    ap.add_argument("--url", help="服务地址(由托盘助手传入)")
    ap.add_argument("--show", action="store_true", help="仅显示窗口(托盘助手调用)")
    args = ap.parse_args()

    if not _acquire_window_lock():
        print("[client] 主窗口已打开(另一进程持有窗口锁), 忽略本次请求")
        return
    base = args.url or ensure_server(args.port)
    if args.url and base and _probe(base) is None:
        # 托盘助手传的是它**上次记住**的地址: 服务可能已经退出、换了顺延端口, 或重启后
        # 换了 token。直接用它 ⇒ 窗口打开一片空白, 用户看不出服务其实不在。
        print("[client] --url %s 无响应, 回退到按端口 %d 自举/拉起" % (base, args.port))
        base = ensure_server(args.port)
    if base is None:
        print("无法启动/连接本地服务(端口 %d 起)" % args.port)
        sys.exit(1)

    try:
        import gi  # noqa: F401
        gi.require_version("Gtk", "3.0")
        gi.require_version("WebKit2", "4.1")
    except Exception as ex:
        print("GTK/WebKit 不可用(%s)——降级为浏览器模式。" % ex)
        try:
            subprocess.Popen(["xdg-open", base], start_new_session=True)
        except Exception:
            pass
        print("服务已在后台运行: %s(浏览器打开该地址即主窗口)" % base)
        return

    print("[client] 服务: %s | 窗口关闭=收进托盘+轻量化" % base)
    run_gtk(base)


if __name__ == "__main__":
    main()
