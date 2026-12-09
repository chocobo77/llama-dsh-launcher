# -*- coding: utf-8 -*-
"""Linux 版回归自检(530+ 项): 同步批次 + 历轮真实 bug 的断言, 失败即非零退出。

跑法: python3 selftest.py   (托盘/服务在跑时会额外做活体宿主侧协议探针,
     未运行则打印 SKIP 而不是失败)
自检自己也被约束(第 17 节): applog.LOG_DIR 在**任何被测模块 import 之前**就改到临时目录,
     跑自检不得往用户的 ~/.dsh_launcher_logs 里写一行。
注意: 本机没有 Xvfb/输入注入工具, traydialog 的退出码契约只能真弹一次窗
      (约 0.2s 一闪), 否则那 4 项只能空转。
每项断言都对应一个真实踩过的坑, 修 bug 前先跑它, 修完再跑它。
注意: 源码级断言(比对字符串)挡不住运行时错误 —— 收尾/退出这一族另有行为级
      测试(第 13 节): 进程内真调收尾函数 + 隔离 HOME 起真实例打 /api/shutdown。
第 25 节是"修复动作"本身的行为级测试: 用临时 profile/dshHome 真跑审计、一键修复、
      装插件回滚与一键安装 Node, 每条守卫都配反向对照(证据在→必须改, 证据缺→必须不动)。"""
import io
import json
import os
import shutil
import struct
import sys
import tempfile
import threading
import time
import types

sys.path.insert(0, os.path.dirname(os.path.abspath(sys.argv[0] or ".")))
APP = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, APP)
os.chdir(APP)

# 自检绝不能往用户的真实日志目录里写。以前每跑一次 selftest, ~/.dsh_launcher_logs/
# error.log 里就多几条测试噪声(2026-11-05 实测: 一次跑留下 "资产名形态非法:
# ../evil.tar.gz" 与"摘要不一致"两条), 用户排障时会把它们当成真事故, 真事故的密度
# 也被稀释。必须**在任何被测模块 import 之前**改好 —— LOG_DIR 全进程只有一份。
# 自检绝不真的执行 sudo 血统切换：main.py 现在在 **import 时**就做这件事
# (lineage.reset_if_sudo)，而这套自检经常以 sudo 跑(读 /proc/<pid>/maps 之类)，
# 中途 exec 掉会把整轮测试弄没。血统逻辑由 §31 用假 execvp 直接测，这里把那条链整体关掉。
os.environ.setdefault("LlamaDSH_NO_LINEAGE_RESET", "1")

import applog as _applog_top          # noqa: E402
_REAL_LOG_DIR = _applog_top.LOG_DIR
_SELFTEST_HOME = tempfile.mkdtemp(prefix="llamadsh_selftest_home_")
_applog_top.LOG_DIR = os.path.join(_SELFTEST_HOME, "logs")

# 配置同理, 且后果重得多(2026-12-05 事故): §36 调了真的登记接口 → persist_config →
# 经 ~/.llamadsh_config_path.json 把用户 ~/文档 里的真配置整份覆盖成夹具。逐个调用点去补
# persist_config 补不全——只挡"当前写过的那几处", 下次新加的测试照样漏。这里把 state 的
# 三个落点(配置目录指针 / 状态 / 构建基线)整体指到临时家目录: 任何测试无论怎么调被测代码,
# 写的都是 _SELFTEST_HOME 下的文件。state 只在 import 时读一次模块常量, 故必须在 import
# state/main 之前改; 第 38 节再反向验证这层隔离是真的。
import state as _state_top          # noqa: E402
_REAL_CFG_POINTER = _state_top.CFG_PATH_FILE
_REAL_CONFIG_DIR = _state_top.get_config_dir()
_REAL_CONFIG_FILE = _state_top.config_file_path()
_REAL_HOME = _state_top._HOME
_state_top._HOME = os.path.join(_SELFTEST_HOME, "home")
os.makedirs(_state_top._HOME, exist_ok=True)
_state_top.CFG_PATH_FILE = os.path.join(_SELFTEST_HOME, "home", ".llamadsh_config_path.json")
_state_top.STATE_FILE = os.path.join(_SELFTEST_HOME, "home", ".dsh_launcher_state.json")
_state_top.BUILD_STATE_FILE = os.path.join(_SELFTEST_HOME, "home", ".llamadsh_dsh_build.json")

FAILS = []


def check(name, cond, detail=""):
    print(("PASS " if cond else "FAIL ") + name + ((" | " + detail) if detail and not cond else ""))
    if not cond:
        FAILS.append(name)


# ---------------------------------------------------------------- toolchain --
import toolchain

check("asset 名白名单-放行", toolchain.is_safe_asset_name("llama-b1234-bin-ubuntu-vulkan-x64.tar.gz"))
check("asset 名白名单-穿越", not toolchain.is_safe_asset_name("../evil.tar.gz"))
check("asset 名白名单-绝对路径", not toolchain.is_safe_asset_name("/tmp/evil.tar.gz"))
check("asset 名白名单-注入字符", not toolchain.is_safe_asset_name("a;rm -rf.tar.gz"))
check("asset 名白名单-空", not toolchain.is_safe_asset_name(""))

assets_bad = [
    {"name": "../evil.tar.gz", "size": 10, "digest": "sha256:x"},
    {"name": "llama-b9999-bin-ubuntu-vulkan-x64.tar.gz", "size": 100, "digest": "sha256:good"},
    {"name": "llama-b9999-bin-ubuntu-cuda-12-x64.tar.gz", "size": 100, "digest": "sha256:cuda"},
]
pick = toolchain.pick_assets(assets_bad, "vulkan")
check("pick_assets 跳过非法名", pick["main"] == "llama-b9999-bin-ubuntu-vulkan-x64.tar.gz", str(pick))

# download_asset 摘要缺失 fail-closed
called = {"n": 0}
orig_urlopen = toolchain.urllib.request.urlopen


def _spy(*a, **k):
    called["n"] += 1
    raise AssertionError("不应该发起网络请求")


toolchain.urllib.request.urlopen = _spy
try:
    toolchain.download_asset("http://x/y.tar.gz", "/tmp/nope.part", 100, expected_digest="")
    ok_fc = False
except IOError as ex:
    ok_fc = "无 sha256 摘要" in str(ex) and called["n"] == 0
finally:
    toolchain.urllib.request.urlopen = orig_urlopen
check("download_asset 无摘要 fail-closed", ok_fc)

os.environ["LLAMADSH_ALLOW_UNVERIFIED_UPDATE"] = "1"
called2 = {"n": 0}


def _spy2(*a, **k):
    called2["n"] += 1
    raise IOError("stop after attempt")


toolchain.urllib.request.urlopen = _spy2
try:
    toolchain.download_asset("http://x/y.tar.gz", "/tmp/nope.part", 100, expected_digest="")
except Exception:
    pass
finally:
    toolchain.urllib.request.urlopen = orig_urlopen
    del os.environ["LLAMADSH_ALLOW_UNVERIFIED_UPDATE"]
check("应急环境变量可放行到下载阶段", called2["n"] >= 1)

# 摘要锚定: 镜像 digest 被直连覆盖
rel = {"asset_name": "llama-b9999-bin-ubuntu-vulkan-x64.tar.gz",
       "asset_url": "https://github.com/ggml-org/llama.cpp/releases/download/b9999/llama-b9999-bin-ubuntu-vulkan-x64.tar.gz",
       "digest": "sha256:mirror-suspicious", "cudart_name": "", "cudart_digest": ""}
toolchain._gh_api_direct = lambda path, timeout=15: {"assets": [
    {"name": rel["asset_name"], "digest": "sha256:official"},
    {"name": "other", "digest": ""}]}
toolchain.anchor_release_digests(rel)
check("直连 GitHub 摘要锚定覆盖镜像值", rel["digest"] == "sha256:official", rel["digest"])

rel2 = {"asset_name": "x.tar.gz", "asset_url": "http://mirror.example/x.tar.gz", "digest": "sha256:m"}
toolchain.anchor_release_digests(rel2)
check("非 github.com 资产 URL 不误锚定", rel2["digest"] == "sha256:m")

bad_rel = {"asset_name": "../evil.tar.gz", "asset_url": "http://x", "digest": "", "size": 0}
ok_upd, msg_upd = toolchain.apply_llama_update("/tmp/llama-nonexistent", bad_rel)
check("apply_llama_update 拒绝非法资产名", not ok_upd and "非法资产名" in msg_upd)

# 并发下载互删: 两个在途时 finally 不清空缓存目录(以计数器行为断言)
with toolchain._dl_lock:
    base = toolchain._active_downloads
check("下载计数器初始为 0", base == 0, str(base))

# ---------------------------------------------------------------- nodetool --
import nodetool

bad_payload = json.dumps([{"version": "v24.10.0"}, {"version": "v24.1.1;rm"}, {"version": "v24.9.9-../../x"}]).encode()
nodetool._v24_cache.update(t=0.0, v=(None, None))
orig_http = nodetool._http_get
nodetool._http_get = lambda url, timeout=30: bad_payload
try:
    base_v, ver = nodetool.latest_v24()
finally:
    nodetool._http_get = orig_http
    nodetool._v24_cache.update(t=0.0, v=(None, None))
check("node 版本号形态白名单(仅 v24.10.0 存活)", ver == "v24.10.0", str(ver))

# ---------------------------------------------------------------- llapimon --
import llapimon

mon = llapimon.LlamaApiMonitor(lambda: 8080)


class _SlowHttp:
    def __init__(self):
        self.calls = 0
        self.ev = threading.Event()

    def _get_json(self, port, path, timeout=2.0):
        self.calls += 1
        self.ev.wait(5)
        return None


sh = _SlowHttp()
mon._get_json = sh._get_json
t0 = time.monotonic()
mon.poll_slow_if_needed()          # 启动后台线程
gap = time.monotonic() - t0
check("慢轮询不阻塞调用线程", gap < 0.2, "%.3fs" % gap)
busy_now = mon._slow_busy
mon.poll_slow_if_needed()          # 在途保护: 不应再启动第二个
check("慢轮询在途保护", busy_now and sh.calls == 1, "calls=%d" % sh.calls)
sh.ev.set()
time.sleep(0.2)
check("慢轮询结束后清 busy", not mon._slow_busy)

# 日志状态机 + 差分端到端
mon2 = llapimon.LlamaApiMonitor(lambda: 8080)
for line in [
    "0.00.013.157 I launch_slot_: id  0 | task 12 | processing task, is_child = 0",
    "0.00.100.000 I slot print_timing: id  0 | task 12 | prompt processing, n_tokens = 100, progress = 0.50, t = 1.00 s / 200.00 tokens per second",
    "0.00.200.000 I slot print_timing: id  0 | task 12 | n_decoded = 10, tg = 30.00 t/s, tg_3s = 31.00 t/s",
    "0.00.300.000 I print_timing: id  0 | task 12 | prompt eval time = 500.00 ms / 100 tokens (   5.00 ms per token,   200.00 tokens per second)",
    "0.00.300.000 I print_timing: id  0 | task 12 |        eval time = 300.00 ms /  10 tokens (  30.00 ms per token,    33.33 tokens per second)",
    "0.00.300.000 I print_timing: id  0 | task 12 |       total time = 800.00 ms /  10 tokens",
    "0.00.300.100 I slot print_timing: id  0 | task 12 | graphs reused = 7",
    "0.00.300.200 I slot release: id  0 | task 12 | stop processing: n_tokens = 110, truncated = 0",
]:
    mon2.feed_log_line(line)
lt = mon2.last_task or {}
check("任务落账(prompt/eval/total)", lt.get("prompt_ms") == 500.0 and lt.get("eval_ms") == 300.0
      and lt.get("total_ms") == 800.0 and lt.get("decoded_tokens") == 10, str(lt))
check("相位收尾与 graphs", mon2.phase == "idle" and mon2.graphs_reused == 7)
check("ctx 兜底来自 release", mon2.log_ctx_used == 110)

# slots 差分
mon3 = llapimon.LlamaApiMonitor(lambda: 8080)


def _slots(port, path, timeout=2.0):
    return [{"id": 0, "is_processing": True, "id_task": 5, "n_decoded": 0,
             "n_prompt_tokens": 10, "n_prompt_tokens_processed": 10,
             "n_prompt_tokens_cache": 0, "n_remain": -1, "n_ctx": 4096}]


mon3._get_json = _slots
mon3.poll_fast()
mon3._get_json = lambda port, path, timeout=2.0: [
    {"id": 0, "is_processing": True, "id_task": 5, "n_decoded": 10,
     "n_prompt_tokens": 10, "n_prompt_tokens_processed": 10,
     "n_prompt_tokens_cache": 0, "n_remain": -1, "n_ctx": 4096}]
mon3._diff[0]["last_at"] = time.monotonic() - 1.0
mon3.poll_fast()
sp = mon3.slots[0]["gen_speed"]
check("逐槽差分算速(≈10 t/s)", 8.0 <= sp <= 12.0, str(sp))

# -------------------------------------------------------------- cmdline ----
import cmdline


def _gguf_string(s):
    b = s.encode("utf-8")
    return struct.pack("<Q", len(b)) + b


def _write_gguf(path, n_tensors, corrupt=False):
    with open(path, "wb") as f:
        f.write(b"GGUF")
        f.write(struct.pack("<I", 3))
        f.write(struct.pack("<Q", n_tensors))
        f.write(struct.pack("<Q", 0))
        if corrupt:
            f.write(b"\x00garbage")
            return
        for i in range(n_tensors):
            f.write(_gguf_string("blk.%d.ffn_down.weight" % i))
            f.write(struct.pack("<I", 2))
            f.write(struct.pack("<Q", 32))
            f.write(struct.pack("<Q", 32))
            f.write(struct.pack("<I", 10))  # f16
            f.write(struct.pack("<Q", 0))


d = "/tmp/gguf_shard_test"
os.makedirs(d, exist_ok=True)
first = os.path.join(d, "model-00001-of-00002.gguf")
second = os.path.join(d, "model-00002-of-00002.gguf")
_write_gguf(first, 2)
_write_gguf(second, 2)
st = cmdline.read_gguf_tensor_stats(first, 2)
check("分片全解析 → ok 无 partial", st["ok"] and not st["partial"], str(st))
_write_gguf(second, 2, corrupt=True)
st2 = cmdline.read_gguf_tensor_stats(first, 2)
check("分片部分解析 → 不冒充 ok, 标 partial", (not st2["ok"]) and st2["partial"], str(st2))

# ------------------------------------------------------------------ core ---
import core

hub = core.LogHub()
conv = core.Converter(hub)
logp = "/tmp/conv_tail_test.log"
with open(logp, "w") as f:
    f.write("line1\npart")
conv._log_pos = 0
done = {}
state = {"n": 0}


def fake_sleep(_s):
    state["n"] += 1
    if state["n"] == 2:
        with open(logp, "a") as f:
            f.write("ial2\nEXITCODE:0\n")
    if state["n"] > 2:
        raise StopIteration("test-end")


orig_sleep = core.time.sleep
core.time.sleep = fake_sleep
try:
    conv._poll(logp, 1000, "f16", "/tmp/conv_out.gguf", lambda p: done.setdefault("p", p))
except StopIteration:
    pass
finally:
    core.time.sleep = orig_sleep
logged = [t for (_seq, _lv, t) in hub.since(0)[0] if "[转换]" in t]
joined = "\n".join(logged)
check("转换日志不拆半行", "part" not in joined.replace("partial2", "")
      and "partial2" in joined and "[转换] line1" in joined, joined[-300:])
check("转换完成判定仍生效", done.get("p") is None and not conv.running, str(done))

# run.log 每行由 applog 统一加日期: LogHub 再带一份就变成 "[日期] [时刻] 内容"
import inspect as _insp
_hlog = _insp.getsource(core.LogHub.log)
check("run.log 不双时间戳(applog 已带日期, LogHub 只喂正文)",
      "applog.run(text)" in _hlog and 'applog.run("[%s' not in _hlog
      and 'self.run.append("[%s' in _hlog, _hlog.strip()[-120:])
# --------------- LlamaRunner.stop 的幂等 / 用户停止(SIGTERM)收进 stopped -----
# 本轮 A1: 端口缓存存在而 proc is None 时, stop() 把 None 交给 kill_process_tree,
#          它的 except 里 `pids = [int(pid)]` 对 None 再抛一次同一个 TypeError,
#          异常逃出 stop() → 状态清理整段被跳过, 面板永远显示 running。
# 本轮 A2: stop() 发的 SIGTERM 退出码是 -15, 以前走"异常退出"分支被当成崩溃 ——
#          user_stopped 必须把它收进"已停止(用户请求)"。
import procman

_clear_real = core.state.clear_state_for
core.state.clear_state_for = lambda which, state=None: None
try:
    class _Silent:
        def log(self, text):
            pass

        def error_ex(self, *a):
            pass

    class _FakeProc:
        pid = 4321

        def wait(self):
            return -15                    # SIGTERM: 我们自己 stop() 发的

    def _drive(user):
        r = core.LlamaRunner(_Silent(), {"defs": []})
        r.proc = _FakeProc()
        r.user_stopped = user
        r._wait_exit()
        return r

    r_stop = _drive(True)
    check("用户/收尾要的停(SIGTERM -15)收进 stopped, 不判成 crashed(面板与日志不误报)",
          r_stop.status == "stopped", r_stop.status)
    r_crash = _drive(False)
    check("对照: 非 0 退出码且非用户停止时仍判 crashed(分支本身没被动过)",
          r_crash.status == "crashed", r_crash.status)

    r_idle = core.LlamaRunner(_Silent(), {"defs": []})
    r_idle.proc = None
    r_idle._cached_port = 8080            # 端口缓存还在, 进程早已自己退出
    r_idle.status = "running"
    try:
        r_idle.stop()
        err = ""
    except Exception as ex:
        err = "%s: %s" % (type(ex).__name__, ex)
    check("stop() 只有端口缓存没有进程时幂等收尾(原必现 TypeError 的回归)",
          not err and r_idle.status == "stopped" and r_idle.user_stopped, err)
    check("kill_process_tree(None) 干净返回 False(端口查不到属主/进程已退)",
          procman.kill_process_tree(None) is False, "")
finally:
    core.state.clear_state_for = _clear_real

# ------------------------------------------------------- monitor 磁盘快照 --
import monitor

rows_a = monitor._disk_rows_cached()
time.sleep(0.3)
rows_b = monitor._disk_rows_cached()
check("磁盘快照后台刷新返回行", isinstance(rows_b, list), str(rows_b)[:120])
check("磁盘快照返回副本(装饰不污染缓存)",
      rows_a is not monitor._disk_rows["rows"] and rows_b is not monitor._disk_rows["rows"])

# ---------------------------------------------------------------- appicon ----
import re as _re
import shutil as _sh
import subprocess as _sp
import appicon

fake = "/tmp/fakehome_icon_test"
_sh.rmtree(fake, ignore_errors=True)
os.makedirs(fake)
_home = os.environ["HOME"]
os.environ["HOME"] = fake
appicon._theme_path = None
tp = appicon.install_user_icons()
check("图标自举返回主题根目录", tp == os.path.join(fake, ".local/share/icons"), tp)
check("hicolor/index.theme 就位(缺它 Gtk/Shell 整目录忽略, 图标铺了也查不到)",
      os.path.isfile(os.path.join(tp, "hicolor", "index.theme")))
check("32x32 图标按主题布局落位",
      os.path.isfile(os.path.join(tp, "hicolor", "32x32", "apps", "llamadsh-launcher.png")))
appicon._theme_path = None
tp2 = appicon.install_user_icons()
check("自举幂等(同一路径)", tp2 == tp, tp2)
os.environ["HOME"] = _home

pm = appicon.icon_pixmaps()
check("SNI IconPixmap 非空且字节数=宽*高*4",
      len(pm) >= 2 and all(len(b) == w * h * 4 for (w, h, b) in pm),
      str([(w, h, len(b)) for (w, h, b) in pm]))
check("IconPixmap 含非透明像素(不是空图)",
      any(any(b[i] for i in range(0, len(b), 997)) for (_w, _h, b) in pm))
try:
    import gi
    gi.require_version("GdkPixbuf", "2.0")
    from gi.repository import GdkPixbuf
    pb = GdkPixbuf.Pixbuf.new_from_file(os.path.join(APP, "assets", "icon32.png"))
    ref, rs, n = pb.get_pixels(), pb.get_rowstride(), pb.get_n_channels()
    w, h, argb = appicon._png_to_argb(os.path.join(APP, "assets", "icon32.png"))
    bad = sum(1 for y in range(h) for x in range(w)
              if (argb[(y * w + x) * 4 + 1], argb[(y * w + x) * 4 + 2],
                  argb[(y * w + x) * 4 + 3], argb[(y * w + x) * 4]) !=
              (ref[y * rs + x * n], ref[y * rs + x * n + 1], ref[y * rs + x * n + 2],
               ref[y * rs + x * n + 3] if n == 4 else 255))
    check("PNG 解码与 GdkPixbuf 逐像素一致", bad == 0, "差异 %d/%d" % (bad, w * h))
except ImportError:
    print("SKIP PNG 解码逐像素比对(无 python3-gi)")

# 按名查找必须在"干净 HOME"下也命中(子进程才反映默认主题搜索路径)
probe = _sp.run([sys.executable, "-I", "-c",
                 "import gi,sys;gi.require_version('Gtk','3.0');from gi.repository import Gtk;"
                 "t=Gtk.IconTheme.get_default();"
                 "i=t.lookup_icon('llamadsh-launcher',22,Gtk.IconLookupFlags.GENERIC_FALLBACK);"
                 "print(i.get_filename() if i else 'NONE')"],
                env=dict(os.environ, HOME=fake), capture_output=True, text=True, timeout=60)
if "No module named" in probe.stderr and "gi" in probe.stderr:
    print("SKIP 默认主题按 IconName 查找(子解释器无 python3-gi)")
else:
    check("默认主题按 IconName 查找命中(22px→32x32)",
          "llamadsh-launcher.png" in probe.stdout, probe.stdout.strip() + probe.stderr[-200:])

# --------------------------------------------------------- 按钮禁用态 CSS ---
css = open(os.path.join(APP, "webui", "style.css"), encoding="utf-8").read()
check("CSS: 禁用态特异性压过 .primary/.danger 且写在其后",
      css.index("button.primary {") < css.index("button:disabled,")
      and "button.primary:disabled" in css and "button.danger:disabled" in css)
check("CSS: hover/active 只对可用按钮生效",
      "button:not(:disabled):hover" in css and "button:not(:disabled):active" in css
      and not _re.search(r"^button:hover", css, _re.M))

# ------------------------------------------- 托盘 D-Bus 签名(规范对齐) ----
# 教训: 签名不合规范时 python-dbus 自己一切正常, 只有真实宿主(GNOME 扩展)会
# 静默失败 —— Activate 无参 → TypeError(左键永远打不开窗口);
# GetLayout/GetGroupProperties 签名或回包形状不符 → 右键弹出空菜单。
src = open(os.path.join(APP, "tray.py"), encoding="utf-8").read()
SIGS = {
    'def Activate(self, x, y)': 'in_signature="ii"',          # KDE SNI: Activate(x,y) 带坐标
    'def SecondaryActivate(self, x, y)': 'in_signature="ii"',
    'def ContextMenu(self, x, y)': 'in_signature="ii"',
    'def Scroll(self, delta, orientation)': 'in_signature="is"',
    'def ProvideXdgActivationToken(self, token)': 'in_signature="s"',
    'def GetLayout(self, parent, depth, props)': 'in_signature="iias"',   # (i parent, i depth, as props)
    'def GetGroupProperties(self, ids, props)': 'in_signature="aias"',    # (ai ids, as props)
    'def Event(self, _id, event, _data, _ts)': 'in_signature="isvu"',
}
check("dbusmenu 回包形状是结构体数组 a(ia{sv})(不是 a{ia{sv}})",
      'out_signature="a(ia{sv})"' in src)
for anchor, sig in SIGS.items():
    hit = None
    for line in src.splitlines():
        if anchor in line:
            hit = line
            break
    if sig is None:
        check("dbusmenu 回包形状 a(ia{sv})", anchor in src)
        continue
    ok = hit is not None and sig in hit
    # 声明行可能在 def 上一行, 容错: 找 anchor 前后 2 行
    if not ok and hit is not None:
        idx = src.splitlines().index(hit)
        window = "\n".join(src.splitlines()[max(0, idx - 2):idx + 2])
        ok = sig in window
    check("tray 签名符合规范: %s" % anchor, ok, (hit or "未找到").strip()[:90])

# --------------------------------------- DSH 管理员模式(sudo)预检与降级 ---
class _FakeR:
    def __init__(self, rc, err=b""):
        self.returncode, self.stderr = rc, err


class _Hub2:
    def __init__(self):
        self.lines = []

    def log(self, m):
        self.lines.append(m)

    def error_ex(self, e, t):
        self.lines.append("ERR " + t)


hub2 = _Hub2()
ctl = core.DshRunner(hub2, None)
orig_run = core.subprocess.run
# sudo 预检结论按进程缓存(新语义): 每个场景必须用**新实例**, 否则上一场景的结论
# 会挡住下一场景(共用实例时第二次起拿到的是第一次的缓存, 三个场景会串成一个)。
def _preflight_with(stub):
    c = core.DshRunner(_Hub2(), None)
    core.subprocess.run = stub
    try:
        return c._sudo_preflight()
    finally:
        core.subprocess.run = orig_run

r1 = _preflight_with(lambda *a, **k: _FakeR(1, b"sudo: a password is required\n"))
check("sudo 需密码 → 预检点名并给 NOPASSWD 指引", bool(r1) and "NOPASSWD" in r1, str(r1))
r2 = _preflight_with(lambda *a, **k: _FakeR(1, b'sudo: The "no new privileges" flag is set\n'))
check("NNP 位 → 预检点名 NoNewPrivs 并给重启指引", bool(r2) and "NoNewPrivs" in r2, str(r2))
check("sudo -n 可无人值守 → 预检放行",
      _preflight_with(lambda *a, **k: _FakeR(0)) is None)
_calls4 = []
_c4 = core.DshRunner(_Hub2(), None)
core.subprocess.run = lambda *a, **k: _calls4.append(1) or _FakeR(1, b"sudo: a password is required\n")
try:
    _p4a = _c4._sudo_preflight()
    _p4b = _c4._sudo_preflight()
finally:
    core.subprocess.run = orig_run
check("预检结论按进程缓存: 同实例只跑一次 sudo -n(修前每次启动都重跑并重报噪音)",
      len(_calls4) == 1 and _p4a == _p4b and bool(_p4a), str((_calls4, _p4a, _p4b)))

# 预检失败必须当场降级: 不能再拼 sudo, 也不能白等 30s 超时重试
core.subprocess.run = lambda *a, **k: _FakeR(1, b'sudo: The "no new privileges" flag is set\n')
spawned = {}
hub2 = _Hub2()                      # 新 hub + 新实例: 预检缓存必须为空(否则拿到上一场景的放行结论)
ctl = core.DshRunner(hub2, None)
ctl._spawn = lambda argv, detached=True, cwd=None: spawned.setdefault("argv", argv) or True
ctl._start_tailer = lambda: None
orig_thread = core.threading.Thread
core.threading.Thread = lambda *a, **k: type("_N", (), {"start": lambda s: None})()
# DshDir 必须是**存在**的目录: 第十二轮起 _start_inner 会先拒绝不存在/未指明的目录
# (旧写法带着 /tmp/no-such-dsh-dir 一路走到 Popen, 真机上就是 cwd 的 Errno 2)。
_dsh_demo = os.path.join(tempfile.mkdtemp(prefix="llamadsh_selftest_dshdir_"), "dsh")
os.makedirs(os.path.join(_dsh_demo, "apps", "cli", "lib"))
with open(os.path.join(_dsh_demo, "apps", "cli", "lib", "bin.js"), "w", encoding="utf-8") as fh:
    fh.write("//x\n")
_real_abs2 = core._abs_exe
core._abs_exe = lambda name: "/bin/true"      # 钉住环境探针: 本机有没有 pnpm 都不该影响本断言
try:
    ok, msg = ctl._start_inner({"DshAdminMode": True, "DshDir": _dsh_demo,
                                "DshMode": "compiled-js"})
finally:
    core._abs_exe = _real_abs2
    core.threading.Thread = orig_thread
    core.subprocess.run = orig_run
argv0 = str((spawned.get("argv") or [""])[0])
check("管理员模式不可用 → 自动降级普通启动(argv 不含 sudo)",
      ok and argv0 != "sudo", str(spawned))
check("降级日志含原因 + 可操作指引",
      any("管理员模式不可用" in l for l in hub2.lines)
      and any("NoNewPrivs" in l for l in hub2.lines)
      and any("不需要 root" in l for l in hub2.lines),
      " | ".join(hub2.lines[-3:])[:200])
check("降级后仍报告启动成功(不返回 sudo 启动失败)", ok and msg is None, str(msg))

# --- 6) 宿主侧协议一致性(活体探针: 用 GNOME 扩展自带的 interfaces-xml 复现它的代理) ---
# 本轮根因: SNI 的 Menu 声明是 object path(**o**), 我们按字符串(**s**)返回 →
# GDBus 把类型不符的属性从缓存里丢掉(宿主 journal: "Received property Menu with type s
# does not match expected type o") → 扩展 this._proxy.Menu 为 null → menuPath 空 →
# 永不创建 dbusmenu 客户端 → 右键只有空菜单("右键无交互")。
BASE_XML = ("/usr/share/gnome-shell/extensions/"
            "ubuntu-appindicators@ubuntu.com/interfaces-xml/")
tray_pid = None
# 不能用 pgrep -f: 包裹 shell 的命令行里含 "tray.py" 字面量, 字符类也挡不住
# (正则 [t]ray.py 命中的正是那段字面量), 会拿到 bash 的 PID 而不是托盘的。
for _p in os.listdir("/proc"):
    if not _p.isdigit():
        continue
    try:
        with open("/proc/%s/comm" % _p) as fh:
            comm = fh.read().strip()
        with open("/proc/%s/cmdline" % _p, "rb") as fh:
            args = fh.read().split(b"\0")
        if comm.startswith("python") and any(
                os.path.basename(a.decode("utf-8", "ignore")) == "tray.py" for a in args):
            tray_pid = int(_p)
            break
    except OSError:
        continue

if tray_pid is None:
    print("SKIP 宿主侧协议探针(未运行 tray.py)")
else:
    import subprocess
    import gi
    gi.require_version("Gio", "2.0")
    from gi.repository import Gio, GLib
    NAME = "org.kde.StatusNotifierItem-%d" % tray_pid
    conn = Gio.bus_get_sync(Gio.BusType.SESSION, None)

    def _iface(fname, iname):
        info = Gio.DBusNodeInfo.new_for_xml(
            "<node>" + open(BASE_XML + fname).read() + "</node>")
        return next(i for i in info.interfaces if i.name == iname)

    def _call(method, params, psig, rsig):
        r = conn.call_sync(NAME, "/MenuBar", "com.canonical.dbusmenu", method,
                           GLib.Variant(psig, params), GLib.VariantType(rsig),
                           Gio.DBusCallFlags.NONE, 3000, None)
        return r.unpack()

    mism, cached = [], {}
    for fname, iname, path in (
            ("StatusNotifierItem.xml", "org.kde.StatusNotifierItem", "/StatusNotifierItem"),
            ("DBusMenu.xml", "com.canonical.dbusmenu", "/MenuBar")):
        inf = _iface(fname, iname)
        proxy = Gio.DBusProxy.new_sync(conn, Gio.DBusProxyFlags.NONE, inf,
                                       NAME, path, iname, None)
        for pr in inf.properties:
            v = proxy.get_cached_property(pr.name)
            if v is None:
                continue      # 未导出的属性由宿主按规范默认值处理
            cached[pr.name] = v
            if v.get_type_string() != pr.signature:
                mism.append("%s: XML 声明 %s, 实际 %s"
                            % (pr.name, pr.signature, v.get_type_string()))
    check("SNI+dbusmenu 已导出属性类型逐一对上宿主 XML", not mism, "; ".join(mism))
    check("Menu 以 object path(o) 导出并指向 /MenuBar",
          "Menu" in cached and cached["Menu"].get_type_string() == "o"
          and cached["Menu"].unpack() == "/MenuBar", repr(cached.get("Menu")))
    rev, layout = _call("GetLayout", (0, -1, []), "(iias)", "(u(ia{sv}av))")
    ids = [c[0] for c in layout[2]]
    check("GetLayout 严格回包可解且含 4 项(显示/轻量化/分隔线/退出)",
          len(ids) == 4, str(ids))
    check("复选项带 toggle-type + toggle-state",
          any("toggle-type" in c[1] and "toggle-state" in c[1] for c in layout[2]),
          str(layout[2]))
    rows = _call("GetGroupProperties", (ids, []), "(aias)", "(a(ia{sv}))")[0]
    check("GetGroupProperties(ids, []) 按规范返回全部属性",
          len(rows) == len(ids) and all(r[1] for r in rows), str(rows))
    # LayoutUpdated 必须是 (u, i): parent 是 int32, 不是 uint32
    sig = subprocess.run(["busctl", "--user", "introspect", NAME, "/MenuBar"],
                         capture_output=True, text=True).stdout
    line = [l for l in sig.splitlines() if "LayoutUpdated" in l]
    check("LayoutUpdated 信号签名符合规范(uu→ui)",
          bool(line) and "ui" in line[0], str(line))

# --- 7) "打开 Web" 与 托盘退出的二次确认 ---
import inspect
import subprocess
import tempfile
import tray as _tray


class _Fake:
    """只带被测方法所需属性的替身(不建总线对象、不跑主循环)。"""
    MENU_SHOW, MENU_LIGHT, MENU_QUIT, MENU_SEP = 1, 2, 3, 4
    BTN_SERVICES = _tray.TrayIcon.BTN_SERVICES
    BTN_CLIENT = _tray.TrayIcon.BTN_CLIENT
    BTN_CANCEL = _tray.TrayIcon.BTN_CANCEL
    lightweight = True

    def __init__(self):
        self.calls = []
        self._exit_busy_until = 0.0

    def _service_pids(self):
        return []

    def _do_exit(self, choice, rc, err):
        self.calls.append("do_exit")
        return False

    def on_show(self):
        self.calls.append("show")

    def on_quit(self):
        self.calls.append("quit")

    def _close_window(self):
        self.calls.append("close_window")

    def _stop_all_then_quit(self):
        self.calls.append("stop_all")

    def _server_alive(self):
        return False


lay = _tray.TrayIcon._layout(_Fake())
check("托盘菜单最后一行是“退出”(退出方式挪到二次确认)",
      lay[2][-1][1].get("label") == "退出", str(lay[2][-1]))
src_fire = inspect.getsource(_tray.TrayIcon._fire)
check("点“退出”走 ask_exit 而不是直接退出",
      "self.MENU_QUIT: self.ask_exit" in src_fire and "MENU_QUIT: self.on_quit" not in src_fire,
      src_fire.strip()[:120])

# ask_exit 必须把三选按约定顺序交给一次性确认框子进程
captured = {"calls": []}
orig_run = _tray.subprocess.run


def _fake_run(argv, **kw):
    captured["calls"].append(list(argv))

    class _R:
        returncode, stdout, stderr = (0, "", "") if "--check" in argv else (1, "", "")
    return _R()


_tray.subprocess.run = _fake_run
_f = _Fake()
_tray.TrayIcon.ask_exit(_f)
for _ in range(40):
    if captured["calls"]:
        break
    time.sleep(0.05)
argv = (captured["calls"][1] if len(captured["calls"]) > 1
        else (captured["calls"][0] if captured["calls"] else []))
check("确认框由一次性子进程弹(不在 D-Bus 主线程里等 GTK)",
      len(argv) > 1 and os.path.basename(argv[1]) == "traydialog.py", str(argv[:3]))
check("弹框前先 --check 探桌面/GTK3(否则 GTK 自己 exit(1) 会被当成'用户取消')",
      "--check" in (captured["calls"][0] if captured["calls"] else []),
      str(captured["calls"][:1])[:120])
check("二次确认三选顺序 = 关闭服务并退出 / 退出 / 取消",
      argv[-3:] == [_Fake.BTN_SERVICES, _Fake.BTN_CLIENT, _Fake.BTN_CANCEL], str(argv[-3:]))

# 闩: 弹框期间再点“退出”不得再起一个框(否则 45s 等待期能重复停服)
_n0 = len(captured["calls"])
_tray.TrayIcon.ask_exit(_f)
time.sleep(0.3)
check("确认框在弹时重复点“退出”被忽略(时间闩)", len(captured["calls"]) == _n0,
      "%d → %d" % (_n0, len(captured["calls"])))
# 取消之后必须放开闩, 否则这一行菜单从此再也点不动(仍在假 subprocess 下测, 不弹真框)
_tray.TrayIcon._do_exit(_f, _Fake.BTN_CANCEL, 1, "")
_tray.TrayIcon.ask_exit(_f)
for _ in range(40):
    if len(captured["calls"]) > _n0:
        break
    time.sleep(0.05)
check("取消后放开闩(否则“退出”菜单永久失效)", len(captured["calls"]) > _n0,
      str(len(captured["calls"])))
_tray.subprocess.run = orig_run

for choice, expect in ((_Fake.BTN_CANCEL, []),
                       (_Fake.BTN_CLIENT, ["close_window", "quit"]),
                       (_Fake.BTN_SERVICES, ["stop_all"])):
    g = _Fake()
    _tray.TrayIcon._do_exit(g, choice, 0, "")
    time.sleep(0.3)
    check("选择“%s” → %s" % (choice, expect or "无动作"), g.calls == expect, str(g.calls))
g = _Fake()
_buf = io.StringIO()
_stdout = sys.stdout
sys.stdout = _buf
try:
    _tray.TrayIcon._do_exit(g, "", 2, "GTK3 不可用")
finally:
    sys.stdout = _stdout
check("确认框弹不出来(rc=2)时既不退出也要把原因留在日志",
      g.calls == [] and "无法显示" in _buf.getvalue(),
      "%s | %s" % (g.calls, _buf.getvalue()[:80]))
for rc, kw in ((3, "进程异常"), (4, "按取消处理")):
    g = _Fake()
    _b = io.StringIO()
    _so = sys.stdout
    sys.stdout = _b
    try:
        _tray.TrayIcon._do_exit(g, "", rc, "模拟")
    finally:
        sys.stdout = _so
    check("确认框 rc=%d 与 rc=2 语义分开(日志里说清是哪一种)" % rc,
          g.calls == [] and kw in _b.getvalue(), "%s | %s" % (g.calls, _b.getvalue()[:80]))

# 服务存活判定: 只靠 HTTP 会在"服务正忙到连接超时"时假阴性 → 跳过兜底 → llama 变孤儿
_fp_orig = _tray._find_py_pids


def _boom(req, timeout=None):
    raise OSError("connection refused")


_urlopen_keep = _tray.urllib.request.urlopen
_lockpid_keep = _tray._lock_pid
_tray.urllib.request.urlopen = _boom
_tray._lock_pid = lambda script: 0
_tray._find_py_pids = lambda script: [4242]
check("HTTP 不通但服务进程仍在 → 仍判活(不能就此跳过兜底清理)",
      _tray.TrayIcon._server_alive(_Fake()) is True, "")
_tray._find_py_pids = lambda script: []
check("HTTP 与进程都不在 → 判死", _tray.TrayIcon._server_alive(_Fake()) is False, "")
# 锁文件里的 PID 也算活: 按脚本路径扫 /proc 会漏掉异目录安装/非 .py 入口/root 进程
_tray._find_py_pids = lambda script: []
_tray._lock_pid = lambda script: 4343
check("服务锁文件里记着活 PID → 判活(/proc 扫不到时的第二条路)",
      _tray.TrayIcon._server_alive(_Fake()) is True, "")
_tray.urllib.request.urlopen = _urlopen_keep
_tray._lock_pid = _lockpid_keep
_tray._find_py_pids = _fp_orig
check("_lock_pid 会校验 cmdline 防 PID 复用(否则会给无辜进程发 SIGTERM)",
      "cmdline" in inspect.getsource(_tray._lock_pid), "")

# 兜底 SIGTERM 的目标必须限定"本目录那份脚本": 只按文件名匹配会命中用户自己
# 从别的目录(或安装副本)跑的 main.py, 一按"关闭服务并退出"就把无辜实例杀了
_pa_dir = tempfile.mkdtemp(prefix="llamadsh_ps_a_")
_pb_dir = tempfile.mkdtemp(prefix="llamadsh_ps_b_")
for _d in (_pa_dir, _pb_dir):
    with open(os.path.join(_d, "main.py"), "w", encoding="utf-8") as _fh:
        _fh.write("import time\ntime.sleep(30)\n")
_pa = subprocess.Popen([sys.executable, os.path.join(_pa_dir, "main.py")])
_pb = subprocess.Popen([sys.executable, os.path.join(_pb_dir, "main.py")])
time.sleep(0.7)
_ad = _tray.APP_DIR
_tray.APP_DIR = _pa_dir
try:
    _hits = _tray._find_py_pids("main.py")
finally:
    _tray.APP_DIR = _ad
for _p in (_pa, _pb):
    _p.terminate()
shutil.rmtree(_pa_dir, ignore_errors=True)
shutil.rmtree(_pb_dir, ignore_errors=True)
check("_find_py_pids 只认本目录那份脚本(兜底 SIGTERM 不会误杀别的实例)",
      _pa.pid in _hits and _pb.pid not in _hits,
      "hits=%s a=%s b=%s" % (_hits, _pa.pid, _pb.pid))

# "关闭服务并退出"必须先让服务端停 llama+DSH
opened_urls = []
orig_urlopen = _tray.urllib.request.urlopen


class _Resp:
    def read(self):
        return b"{}"

    def __enter__(self):
        return self

    def __exit__(self, *a):
        return False


def _fake_urlopen(req, timeout=None):
    opened_urls.append(getattr(req, "full_url", str(req)))
    return _Resp()


_tray.urllib.request.urlopen = _fake_urlopen
g = _Fake()
g.base_url = "http://127.0.0.1:1"
threading.Thread(target=lambda: _tray.TrayIcon._stop_all_then_quit(g)).start()
time.sleep(1.0)


class _FakeSvc(_Fake):
    """服务已退出, 但它停 llama/DSH 没成功(以 root 启动时必然如此)"""

    def _service_pids(self):
        return [os.getpid(), 999999999]


g2 = _FakeSvc()
g2.base_url = "http://127.0.0.1:1"
_b2 = io.StringIO()
_s2 = sys.stdout
sys.stdout = _b2
try:
    _tray.TrayIcon._stop_all_then_quit(g2)
finally:
    sys.stdout = _s2
_tray.urllib.request.urlopen = orig_urlopen
check("“关闭服务并退出”先 POST /api/shutdown",
      any(u.endswith("/api/shutdown") for u in opened_urls), str(opened_urls))
check("停完服务后按 PID 复核 llama.cpp/DSH, 残留进程要点名(否则只见“托盘没了”)",
      "残留进程" in _b2.getvalue() and str(os.getpid()) in _b2.getvalue(),
      _b2.getvalue()[:160])
check("复核不改变收尾动作(照样收窗口与托盘)", "close_window" in g2.calls, str(g2.calls))


class _FakeClean(_Fake):
    def _service_pids(self):
        return []


g3 = _FakeClean()
g3.base_url = "http://127.0.0.1:1"
_b3 = io.StringIO()
_s3 = sys.stdout
sys.stdout = _b3
try:
    _tray.TrayIcon._stop_all_then_quit(g3)
finally:
    sys.stdout = _s3
# 注意: “未能确认”那行文案里本来就含“是否已停止”四个字, 所以判定不能粗到
# 只查“已停止”子串(断言自己会假失败), 要查的是那句下结论的完整文案。
_out3 = _b3.getvalue()
check("停服前没拿到 PID 时说'未能确认', 不能武断报'已停止'",
      "未能确认 llama.cpp/DSH" in _out3
      and "llama.cpp 与 DSH 已停止" not in _out3 and "残留进程" not in _out3,
      _out3[:140])


class _FakeGone(_Fake):
    """停服前抄到的是已经死掉的 PID —— 这次才允许报'已停止'"""

    def _service_pids(self):
        return [_dead_pid]


_proc_gone = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(0.2)"])
_dead_pid = _proc_gone.pid
_proc_gone.wait()
g4 = _FakeGone()
g4.base_url = "http://127.0.0.1:1"
_b4 = io.StringIO()
_s4 = sys.stdout
sys.stdout = _b4
try:
    _tray.TrayIcon._stop_all_then_quit(g4)
finally:
    sys.stdout = _s4
check("确实停干净(PID 已消失)时才写'已停止'",
      "llama.cpp 与 DSH 已停止" in _b4.getvalue(), _b4.getvalue()[:120])

main_src = open(os.path.join(APP, "main.py"), encoding="utf-8").read()
_guard_src = main_src[main_src.index("def _dsh_running_guard"):][:700]
check("服务端有 /api/shutdown 路由", '("shutdown",): api_shutdown' in main_src)
i0 = main_src.index("def _stop_all_and_exit")
shut_src = main_src[i0:main_src.index("\ndef api_shutdown", i0)]   # 按函数边界取, 不用固定长度
check("退出收尾停完 llama.cpp 与 DSH 才结束进程(顺序不能反)",
      shut_src.index("os._exit(0)") > shut_src.index("LLAMA") and "DSH" in shut_src,
      shut_src[:60])
check("收尾有幂等闩: 重复 SIGTERM/Ctrl+C 不会起第二个收尾线程互相打断",
      "_SHUTTING_DOWN" in shut_src and "if _SHUTTING_DOWN:" in shut_src, shut_src[:90])
check("收尾挂看门狗: stop() 卡在 ss/lsof 时也不会永久挂住不退出",
      "threading.Timer(_EXIT_WATCHDOG_S" in shut_src and "os._exit(1)" in shut_src, "")
check("读 JOBS 前先取快照(直接迭代会和 run_job 的插入/pop 竞态)",
      "snapshot = dict(JOBS)" in shut_src and "with JOB_LOCK" in shut_src, "")
check("_dsh_running_guard 也看服务自己的 DSH 句柄(cmdline 探测带 10s 缓存会漏启动窗口)",
      "if DSH.running:" in _guard_src
      and "rebuilding" in _guard_src and "running_admin" in _guard_src, "")
check("仍在跑的后台任务在退出前记进日志(os._exit 不让独立会话的长任务停下来)",
      'j["status"] == "running"' in shut_src, shut_src[:80])
check("/api/shutdown 与信号收尾共用同一条路(不在两处各写一份)",
      "_stop_all_and_exit" in main_src[main_src.index("def api_shutdown"):][:500], "")
check("SIGTERM/SIGINT 也走收尾 —— 否则服务被杀后 llama/DSH 变孤儿且留 stale lock",
      "signal.signal(sig, _on_term)" in main_src and "signal.SIGTERM" in main_src, "")
check("open/dsh 由服务端交系统浏览器(WebKit 客户端里 window.open 会被静默吞掉)",
      "def _open_external" in main_src and '"opened": opened' in main_src)
check("_open_external 只接 http/https(不把任意串交给 xdg-open)",
      'url.startswith(("http://", "https://"))' in main_src)
appjs = open(os.path.join(APP, "webui", "app.js"), encoding="utf-8").read()
j0 = appjs.index('$("btnOpenDsh").onclick')   # 第一处是 disabled 赋值, 要的是点击处理
seg = appjs[j0:j0 + 420]
check("前端不再把 window.open 当唯一出路(服务端开不成才回落, 失败要可见)",
      "r.opened" in seg and "showNotice" in seg, seg[:120])
cli = open(os.path.join(APP, "client.py"), encoding="utf-8").read()
check("客户端接了 WebKit create 信号(window.open/_blank 交系统浏览器)",
      'web.connect("create", _on_create)' in cli)
check("客户端交系统浏览器时只认 http/https(页面里可能是 mailto:/file: 等任意 scheme)",
      "def hand_off_url(uri):" in cli and 'uri.startswith(("http://", "https://"))' in cli, "")
_pol = cli[cli.index("def _on_policy"):cli.index("def _on_create")]
_pol_code = "\n".join(ln for ln in _pol.splitlines() if not ln.strip().startswith("#"))
check("decide-policy 先绑定 uri 再决策, 取不到 URI 时绝不 ignore(否则内部导航被吞成白屏)",
      _pol_code.index('uri = ""') < _pol_code.index("try:")
      and _pol_code.count("decision.ignore()") == 1 and "decision.use()" in _pol_code,
      _pol_code[:110].replace("\n", " | "))
check("窗口锁以 append 打开(用 w 会在抢锁前把别人的 PID 抹掉)",
      'open(path, "a")' in cli, "")

# traydialog 的退出码契约: 0=选中并把标签写 stdout / 2=无显示环境
td = os.path.join(APP, "traydialog.py")
r = subprocess.run([sys.executable, td, "--check"], capture_output=True, text=True, timeout=30)
check("traydialog --check: 本机 GTK3 与显示可用", r.returncode == 0, r.stderr[:120])
r = subprocess.run([sys.executable, td, "--respond", _Fake.BTN_CLIENT, "--delay", "0.2",
                    "T", "B", _Fake.BTN_SERVICES, _Fake.BTN_CLIENT, _Fake.BTN_CANCEL],
                   capture_output=True, text=True, timeout=30)
check("traydialog 回传选中标签原文且退出码 0",
      r.returncode == 0 and r.stdout.strip() == _Fake.BTN_CLIENT,
      "rc=%s out=%r" % (r.returncode, r.stdout[:60]))
check("traydialog 弹窗成功在 stderr 留痕(没有输入注入工具时唯一取证)",
      "已弹出" in r.stderr, r.stderr[:120])
r = subprocess.run([sys.executable, td, "T", "B", _Fake.BTN_CLIENT],
                   capture_output=True, text=True, timeout=30,
                   env={"HOME": os.path.expanduser("~"), "PATH": os.environ.get("PATH", "")})
check("无显示环境 → 退出码 2(调用方据此提示, 而不是'点了没反应')",
      r.returncode == 2 and "无显示" in r.stderr, "rc=%s %s" % (r.returncode, r.stderr[:80]))
r = subprocess.run([sys.executable, td, "--respond", "根本没有这个按钮", "--delay", "0.2",
                    "T", "B", _Fake.BTN_SERVICES, _Fake.BTN_CLIENT, _Fake.BTN_CANCEL],
                   capture_output=True, text=True, timeout=30)
check("--respond 标签不存在时报错退 2(静默按取消应答会让回归测试假绿)",
      r.returncode == 2 and "没有这个按钮" in r.stderr,
      "rc=%s %s" % (r.returncode, r.stderr[:80]))

# --- 8) 本地插件安装(装 dsh-infinite-context-0.8.8.tgz 报"非法包名"那一族) ---
import compat as _compat
import tempfile

_tmp = tempfile.mkdtemp(prefix="llamadsh_selftest_plugin_")
_home = os.path.join(_tmp, "dshhome")
_prof = os.path.join(_home, "profiles", "web")
os.makedirs(os.path.join(_prof, "node_modules", "demo-plugin"))
_compat.dsh_home = lambda: _home
_compat.profile_dir = lambda p="web": _prof

# 造一个 tgz: 根 package.json 是本体, examples/ 里再放一个假的干扰
import tarfile
_pkg = os.path.join(_tmp, "src")
os.makedirs(os.path.join(_pkg, "examples"))
with open(os.path.join(_pkg, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "demo-plugin", "version": "9.9.9", "main": "index.js",
               "dsh": {"bundle": "index.js"}}, fh)
with open(os.path.join(_pkg, "examples", "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "not-the-plugin", "version": "0.0.1"}, fh)
with open(os.path.join(_pkg, "index.js"), "w", encoding="utf-8") as fh:
    fh.write("// stub\n")
_tgz = os.path.join(_tmp, "demo-plugin-9.9.9.tgz")
with tarfile.open(_tgz, "w:gz") as tf:
    tf.add(_pkg, arcname="package")
ident = _compat._tarball_identity(_tgz)
check("_tarball_identity 取包根 package.json 的 name/version(忽略 examples/ 里的)",
      ident == ("demo-plugin", "9.9.9"), str(ident))

# profile manifest + 同名旧声明(指向已删除的旧 tgz)
_manifest = {"dependencies": {"demo-plugin": "file:/gone/old/demo-plugin-1.0.0.tgz"},
             "dsh": {"profile": {"bundles": []}}}
with open(os.path.join(_prof, "package.json"), "w", encoding="utf-8") as fh:
    json.dump(_manifest, fh)
with open(os.path.join(_prof, "node_modules", "demo-plugin", "package.json"),
          "w", encoding="utf-8") as fh:
    json.dump({"name": "demo-plugin", "version": "9.9.9", "dsh": {"bundle": "index.js"}}, fh)

pnpm_calls = []
_compat.procman_which_pnpm = lambda: True
orig_compat_run = _compat.subprocess.run


def _fake_pnpm(cmd, cwd=None, **kw):
    pnpm_calls.append(list(cmd))
    if cmd[:2] == ["pnpm", "add"]:
        # 模拟 pnpm 写依赖
        m = json.load(open(os.path.join(_prof, "package.json")))
        m["dependencies"][ident[0]] = cmd[2][len("file:"):] if cmd[2].startswith("file:") else cmd[2]
        json.dump(m, open(os.path.join(_prof, "package.json"), "w"))

    class _R:
        returncode, stdout, stderr = 0, "", ""
    return _R()


_compat.subprocess.run = _fake_pnpm
ok, msg = _compat.install_local_plugin("web", _tgz)
_compat.subprocess.run = orig_compat_run
adds = [c for c in pnpm_calls if c[:2] == ["pnpm", "add"]]
rms = [c for c in pnpm_calls if c[:2] == ["pnpm", "remove"]]
check("安装 tgz 不再报“非法包名”(旧代码把路径当包名送进白名单)",
      ok and "非法包名" not in msg, msg)
check("pnpm add 收到的是 file:<<dshHome>/packages 快照路径>",
      len(adds) == 1 and adds[0][2] == "file:" + os.path.join(_home, "packages",
                                                              "demo-plugin-9.9.9.tgz"),
      str(adds))
check("tgz 已复制进 <dshHome>/packages(profile 不依赖 U 盘/临时目录)",
      os.path.isfile(os.path.join(_home, "packages", "demo-plugin-9.9.9.tgz")), "")
check("同名旧 spec 指向失效路径时先 pnpm remove 再 add",
      len(rms) == 1 and rms[0][2] == "demo-plugin" and pnpm_calls.index(rms[0]) < pnpm_calls.index(adds[-1]),
      str(pnpm_calls))
check("包声明了 dsh.bundle → 自动加入 profile bundles",
      "demo-plugin" in (((json.load(open(os.path.join(_prof, "package.json")))
                          .get("dsh") or {}).get("profile") or {}).get("bundles") or []), msg)

# 失败必须回滚, 不留半安装状态
before_manifest = open(os.path.join(_prof, "package.json"), encoding="utf-8").read()
_compat.procman_which_pnpm = lambda: True


def _fail_add(cmd, cwd=None, **kw):
    pnpm_calls.append(list(cmd))

    class _R:
        returncode, stdout, stderr = (1, "", "ERR_PNPM_ENOENT old tarball missing") if cmd[:2] == ["pnpm", "add"] else (0, "", "")
    return _R()


# 上一轮装成功后声明已经等于新 spec, 这里再把它改成不一致, 才能测到 remove + 装回
_m = json.load(open(os.path.join(_prof, "package.json")))
_m["dependencies"]["demo-plugin"] = "file:/gone/other/demo-plugin-9.9.9.tgz"
json.dump(_m, open(os.path.join(_prof, "package.json"), "w"))
_manifest["dependencies"]["demo-plugin"] = "file:/gone/other/demo-plugin-9.9.9.tgz"
before_manifest = open(os.path.join(_prof, "package.json"), encoding="utf-8").read()
_n_before = len(pnpm_calls)
_compat.subprocess.run = _fail_add
ok2, msg2 = _compat.install_local_plugin("web", _tgz)
_compat.subprocess.run = orig_compat_run
adds2 = [c for c in pnpm_calls[_n_before:] if c[:2] == ["pnpm", "add"]]
check("pnpm add 失败 → 回滚 package.json 并说明原因",
      (not ok2) and open(os.path.join(_prof, "package.json"), encoding="utf-8").read() == before_manifest
      and "已回滚" in msg2, msg2[:160])
check("同名旧依赖已被 remove 而新装又失败时, 尽力把旧 spec 装回并把话说清楚",
      len(adds2) == 2 and adds2[-1][2] == "demo-plugin@" + _manifest["dependencies"]["demo-plugin"]
      and "未能装回" in msg2, "%s | %s" % (adds2, msg2[:120]))
check("失败信息里保留 ERR_PNPM_* 行(末尾常被进度条/警告挤掉)",
      "ERR_PNPM_ENOENT" in msg2, msg2[:200])


# 超时/OSError 这类异常也必须回滚, 且不能把裸 traceback 冒到 API 层
def _boom_run(cmd, cwd=None, **kw):
    raise _compat.subprocess.TimeoutExpired(cmd=cmd, timeout=600)


_compat.subprocess.run = _boom_run
ok_e, msg_e = _compat.install_local_plugin("web", _tgz)
_compat.subprocess.run = orig_compat_run
check("pnpm 超时 → 回滚 + 可读错误(不是未捕获的 traceback)",
      (not ok_e) and "安装异常" in msg_e
      and open(os.path.join(_prof, "package.json"), encoding="utf-8").read() == before_manifest,
      msg_e[:160])

src_ilp = inspect.getsource(_compat.install_local_plugin)
check("安装新包只走 _pnpm_add_spec(tgz 路径不能送进包名白名单)",
      "_pnpm_add_spec(base, spec)" in src_ilp, src_ilp[:80])
ok3, msg3 = _compat._pnpm_add_spec(_prof, "-force")
check("以 '-' 开头的 spec 被挡掉(否则会被 pnpm 当命令行参数)",
      not ok3 and "非法安装参数" in msg3, msg3)

# review 补: 参数形态 / 文件名 / 路径 / 时间戳 这几处校验
_ok_a, _ = _compat._spec_ok("demo-plugin@^1.2.3")
_ok_b, _ = _compat._spec_ok("@scope/pkg@2.0.0")
_ok_c, _ = _compat._spec_ok("@scope/pkg")
_no_a, _ = _compat._spec_ok("--registry=http://evil")
_no_b, _ = _compat._spec_ok("demo-plugin@$(rm -rf)")
check("spec 收紧后仍放行 name@range 与 scoped 包名", _ok_a and _ok_b and _ok_c, "")
check("以 - 开头或 range 里带 shell 元字符仍被挡", not _no_a and not _no_b, "")
_fn = _compat._pkg_filename("@evil/../../etc/passwd", "1.0;rm")
check("包名/版本拼进 packages 文件名前必须消毒(否则文件能写到 packages 之外)",
      "/" not in _fn and ".." not in _fn and ";" not in _fn, _fn)
check("_rel_path 不误伤 .hidden(lstrip('./') 会把它削成 hidden)",
      _compat._rel_path("./.hidden/x") == ".hidden/x"
      and _compat._rel_path("../escape") == "" and _compat._rel_path("!nope") == "",
      repr(_compat._rel_path("./.hidden/x")))
_psrc = os.path.join(_tmp, "packsrc")
os.makedirs(os.path.join(_psrc, "dist"))
for _leaf in ("a.js", "b.js"):
    with open(os.path.join(_psrc, "dist", _leaf), "w", encoding="utf-8") as fh:
        fh.write("//x\n")
_ents = _compat._pack_entries(_psrc, ["dist/*.js"])
check("files 里的通配条目要 glob 展开(当字面路径复制 → 暂存包里没有产物)",
      sorted(_ents) == [os.path.join("dist", "a.js"), os.path.join("dist", "b.js")], str(_ents))
_tdir = os.path.join(_tmp, "tgzdir")
os.makedirs(_tdir)
_old = os.path.join(_tdir, "old-1.0.0.tgz")
with open(_old, "wb") as fh:
    fh.write(b"x")
os.utime(_old, (time.time() - 3600, time.time() - 3600))
check("_newest_tgz 能按时间过滤: 上一轮失败留下的旧包不能被当成本次产物",
      _compat._newest_tgz(_tdir) == _old
      and _compat._newest_tgz(_tdir, not_before=time.time() - 60) is None, "")
_bom = os.path.join(_tmp, "bom.json")
with open(_bom, "wb") as fh:
    fh.write(b"\xef\xbb\xbf" + b'{"name": "bom-ok"}')
check("package.json 带 BOM 也要能读(node/Windows 写的首字符会炸 json)",
      _compat.read_json(_bom, {}).get("name") == "bom-ok", str(_compat.read_json(_bom, {})))
_bare = os.path.join(_tmp, "bare.tgz")
with tarfile.open(_bare, "w:gz") as tf:
    tf.add(_pkg, arcname=".")
_ident_bare = _compat._tarball_identity(_bare)
check("_tarball_identity 认裸根布局且仍取最浅一层(examples/ 不算本体)",
      _ident_bare == ("demo-plugin", "9.9.9"), str(_ident_bare))
_k, _d = _compat.filter_bundle_activation(
    ["demo-plugin"], [{"name": "demo-plugin", "compatible": False,
                       "missing_specs": [], "errors": []}], "web")
check("装成功后有 dsh.bundle 也要先过激活守卫(审计不兼容就不自动激活)",
      _k == [] and _d and "peer" in _d[0]["reason"], str((_k, _d)))

# --- 9) 本轮 review 补: 并发/回滚方向/打包忽略/空值守卫 --------------
# 9.1 两个安装请求并发(main.py 是 ThreadingHTTPServer, 每请求一线程): 各自的备份与
#     回滚会把对方刚写好的依赖覆盖掉 —— 等于悄悄丢掉别人装好的包。必须明确拒绝。
def _hold_lock(lk, secs):
    """在**另一个线程**里持锁: RLock 可重入, 同线程 acquire 后自己调用是测不出
    并发拒绝的(第一版断言就是这么假绿的)。"""
    lk.acquire()
    time.sleep(secs)
    lk.release()


_lk = _compat._profile_lock("web")
_h1 = threading.Thread(target=_hold_lock, args=(_lk, 1.5), daemon=True)
_h1.start()
time.sleep(0.4)
ok_conc, msg_conc = _compat.install_local_plugin("web", _tgz)
_h1.join()
check("并发本地安装被明确拒绝(两个安装不能互相覆盖 package.json)",
      (not ok_conc) and "已有插件操作正在进行中" in msg_conc, msg_conc)

# 9.2 pnpm add **成功之后**再出错(典型: 激活写 manifest 时备份失败抛 IOError):
#     回滚方向是反的, 会把已经装好的包删掉还谎报"安装失败"。只报告, 不回滚。
_m = json.load(open(os.path.join(_prof, "package.json")))
_m["dependencies"]["demo-plugin"] = "file:/gone/again/demo-plugin-9.9.9.tgz"
json.dump(_m, open(os.path.join(_prof, "package.json"), "w"))
_act_keep = _compat.set_bundle_active


def _boom_activate(profile, name, active):
    raise IOError("备份 package.json 失败")


_compat.set_bundle_active = _boom_activate
_compat.subprocess.run = _fake_pnpm
ok_ad, msg_ad = _compat.install_local_plugin("web", _tgz)
_compat.subprocess.run = orig_compat_run
_compat.set_bundle_active = _act_keep
_dep_now = str((json.load(open(os.path.join(_prof, "package.json")))
                .get("dependencies") or {}).get("demo-plugin"))
check("pnpm add 成功之后的失败不得回滚成功安装(否则删掉好包还谎报失败)",
      (not ok_ad) and "已安装成功" in msg_ad and "后续处理失败" in msg_ad
      and _dep_now.startswith(os.path.join(_home, "packages")),
      "%s | dep=%s" % (msg_ad[:150], _dep_now))

# 9.3 备份失败时不许谎称"已回滚": 那句文案会让人以为 profile 还是原样。
_orig_backup = _compat._backup
_compat._backup = lambda path: None
_compat.subprocess.run = _boom_run
ok_nb, msg_nb = _compat.install_local_plugin("web", _tgz)
_compat.subprocess.run = orig_compat_run
_compat._backup = _orig_backup
check("备份失败时文案必须说未能回滚, 不能报已回滚 package.json/lock",
      (not ok_nb) and "备份失败未能回滚" in msg_nb
      and "已回滚 package.json/lock" not in msg_nb, msg_nb[:150])

# 9.4 打包: 作者写进 files 的条目原样带(哪怕目录叫 scripts/), main 入口缺失要补上。
#     借 pnpm pack 的 cwd(就是暂存目录)直接看打进包里的文件清单。
_pstage = {"files": [], "pj": {}}
_pout = os.path.join(_tmp, "packout")
os.makedirs(_pout)


def _fake_pack(cmd, cwd=None, **kw):
    _pstage["files"] = sorted(os.path.relpath(os.path.join(r, f), cwd)
                              for r, _d, fs in os.walk(cwd) for f in fs)
    _pstage["pj"] = json.load(open(os.path.join(cwd, "package.json")))
    with open(os.path.join(_pout, "p2-1.0.0.tgz"), "wb") as fh:
        fh.write(b"x")

    class _R:
        returncode, stdout, stderr = 0, "", ""
    return _R()


def _mk_pack_src(dirname, files_declared):
    d = os.path.join(_tmp, dirname)
    os.makedirs(os.path.join(d, "scripts", "node_modules"))
    os.makedirs(os.path.join(d, "dist"))
    for leaf in ("scripts/keep.js", "scripts/node_modules/inner.js",
                 "index.js", "dist/a.js"):
        with open(os.path.join(d, leaf), "w", encoding="utf-8") as fh:
            fh.write("//x\n")
    doc = {"name": "p2", "version": "1.0.0", "main": "index.js",
           "scripts": {"prepack": "tsc", "start": "node index.js"}}
    if files_declared:
        doc["files"] = ["dist", "scripts"]
    with open(os.path.join(d, "package.json"), "w", encoding="utf-8") as fh:
        json.dump(doc, fh)
    return d


_plog = []
_compat.subprocess.run = _fake_pack
_p_decl = _compat._pack_staged(_mk_pack_src("pack_declared", True), _pout,
                               job_log=_plog.append)
_files_decl = list(_pstage["files"])
_p_plain = _compat._pack_staged(_mk_pack_src("pack_plain", False), _pout,
                                job_log=_plog.append)
_files_plain = list(_pstage["files"])
_compat.subprocess.run = orig_compat_run
check("files 里显式声明的 scripts/ 必须原样进包(_PACK_IGNORE 只甩未声明的)",
      "scripts/keep.js" in _files_decl and "dist/a.js" in _files_decl
      and "scripts/keep.js" not in _files_plain,
      "decl=%s plain=%s" % (_files_decl, _files_plain))
check("main 入口被 files 排除时也要补进包(缺入口的包装上去就 ENOENT)",
      "index.js" in _files_decl and "index.js" in _files_plain
      and any("main 入口" in str(x) for x in _plog),
      "%s | %s" % (_files_decl, _plog[-2:]))
check("暂存打包必须剥掉 prepack(否则 pnpm 会在缺 devDependencies 的机器上跑 tsc)",
      "prepack" not in _pstage["pj"].get("scripts", {})
      and _pstage["pj"].get("scripts", {}).get("start") == "node index.js",
      str(_pstage["pj"].get("scripts")))
check("_pack_staged 返回本次新打的 tgz 而不是暂存目录",
      _p_decl == os.path.join(_pout, "p2-1.0.0.tgz")
      and _p_plain == os.path.join(_pout, "p2-1.0.0.tgz"),
      "%s %s" % (_p_decl, _p_plain))

# 9.5 空 dsh_dir 守卫: join("", "package.json") 会退化成读当前工作目录里的
#     package.json —— 启动器自己的版本号会被当成 DSH 版本。
_dshv = os.path.join(_tmp, "dshroot")
os.makedirs(_dshv)
with open(os.path.join(_dshv, "package.json"), "wb") as fh:
    fh.write(b"\xef\xbb\xbf" + b'{"name": "dsh", "version": "0.9.31"}')
check("空 dsh_dir 一律返回空版本/空集合(不能拿启动器自己的 package.json 冒充)",
      _compat.get_dsh_version("") == "" and _compat.shipped_dsh_package_names("") == set()
      and _compat.shipped_dsh_package_names(None) == set(), "")
check("dsh 版本读取认带 BOM 的 package.json(utf-8 直读会炸 json)",
      _compat.get_dsh_version(_dshv) == "0.9.31",
      repr(_compat.get_dsh_version(_dshv)))

# --- 10) 兜底 SIGTERM 遇到 root 属主的服务必须点名, 不能静默 ------------
class _FakeDeny(_Fake):
    """服务收到 SIGTERM 后仍没退出(老服务没有信号处理): 走兜底杀进程那条路。"""

    def __init__(self):
        _Fake.__init__(self)
        self._probe = 0

    def _server_alive(self):
        # 探活序列: while 判定(活, 等) → while 判定(活, 等) → while 判定(死, 出循环)
        # → if 判定(活 → 进兜底) → 之后一律判死。必须交替, 否则进不了兜底分支。
        seq = (True, True, False, True)
        return seq[self._probe] if self._probe < len(seq) else False


_child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)"])
_kill_real = _tray.os.kill
_kill_seen = []


def _kill_partial(pid, sig):
    _kill_seen.append(pid)
    if pid == 4343:
        raise PermissionError(1, "Operation not permitted")
    return _kill_real(pid, sig)


_pids_keep, _lock_keep = _tray._find_py_pids, _tray._lock_pid
_tray._find_py_pids = lambda script: [_child.pid, 4343]
_tray._lock_pid = lambda script: 0
_tray.os.kill = _kill_partial
_d4 = _FakeDeny()
_d4.base_url = "http://127.0.0.1:1"
_b5 = io.StringIO()
_s5 = sys.stdout
sys.stdout = _b5
try:
    _tray.TrayIcon._stop_all_then_quit(_d4)
finally:
    sys.stdout = _s5
    _tray.os.kill = _kill_real
    _tray._find_py_pids, _tray._lock_pid = _pids_keep, _lock_keep
_child.wait()
check("兜底清理分清已发出/杀不掉: root 属主的服务要按 PID 点名(否则用户以为已停)",
      "4343" in _b5.getvalue() and "属主不是本人" in _b5.getvalue()
      and str(_child.pid) in _b5.getvalue(), _b5.getvalue()[:220])
check("兜底 SIGTERM 后还要等服务确认死亡(否则 llama/DSH 还在跑就收了托盘)",
      "for _ in range(50)" in inspect.getsource(_tray.TrayIcon._stop_all_then_quit), "")



# --- 11) 第三轮 review: DSH 停止 / 看门狗预算 / 打包黑名单分族 ---
# 11.1 接管来的 DSH 退出后 PID 会被复用: 照 tracker.pid 杀整树 = 打死无辜进程。
class _ReusedTracker:
    pid = 0

    def poll(self):
        return -1                     # StartTime 变了 → 这个 PID 已不是当时那个进程


_alive = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)"])
_ReusedTracker.pid = _alive.pid
_clear_real2 = core.state.clear_state_for
core.state.clear_state_for = lambda which, state=None: None
try:
    _dr = core.DshRunner(_Silent(), {"defs": []})
    _dr.tracker = _ReusedTracker()
    _dr.status = "running"
    _dr.stop()
    time.sleep(0.6)
    check("PID 已被复用时不得照 tracker.pid 杀进程树(tracker 带 StartTime 校验)",
          _alive.poll() is None and _dr.tracker is None and _dr.user_stopped,
          "child=%s tracker=%s" % (_alive.poll(), _dr.tracker))
finally:
    core.state.clear_state_for = _clear_real2
    _alive.terminate()
    _alive.wait()
_vsrc = inspect.getsource(core.DshRunner._verify_loop)
check("DSH 启动失败自动重试必须认 user_stopped(否则停止/收尾后又拉一个分离 DSH)",
      "user_stopped" in _vsrc and "不再自动重试" in _vsrc, _vsrc[:80])
check("提权停止要连子进程树一起 sudo kill(C# 用 taskkill /F /T, 只杀根 PID 会留 pnpm)",
      "procman.child_pids(pid)" in inspect.getsource(core.DshRunner.stop), "")

# 11.2 收尾看门狗: 预算必须大于 stop() 最坏合法路径, 到点要补杀 + 留痕
check("收尾看门狗预算必须比 stop() 最坏合法路径长(ss 10s + sudo 15s + 两轮杀树 ≈ 32s)",
      "_EXIT_WATCHDOG_S = 45" in main_src and "threading.Timer(_EXIT_WATCHDOG_S" in main_src, "")
_wd0 = main_src.index("def _watchdog_fire")
check("看门狗到点要先补发 SIGKILL 并把这件事写进日志(以前只 os._exit, 日志戛然而止)",
      "signal.SIGKILL" in main_src[_wd0:_wd0 + 900]
      and "child_pids" in main_src[_wd0:_wd0 + 900]
      and "HUB.log" in main_src[_wd0:_wd0 + 900], main_src[_wd0:_wd0 + 120])
check("正常收尾完成后要 cancel 看门狗(消除收尾耗时≈预算时两个 os._exit 抢跑)",
      "watchdog.cancel()" in shut_src or "watchdog.cancel()" in main_src, "")
check("_dsh_running_guard 要用 poll 感知的 DSH.running(句柄残留会让插件操作永久被拒)",
      "if DSH.running:" in main_src
      and "DSH.proc is not None or DSH.tracker is not None" not in main_src, "")
check("DSH 崩掉/被外部杀掉后要有 5s 对账把状态落回(否则面板假在线且 guard 永久拒绝)",
      'DSH.status.startswith("running") and not DSH.running' in main_src, "")

# 11.3 打包忽略项分两族: 声明条目只豁免开发期目录, 结构性目录永不进包
_pg = os.path.join(_tmp, "pack_glob")
os.makedirs(os.path.join(_pg, "scripts", "node_modules", "dep"))
os.makedirs(os.path.join(_pg, "dist"))
for _leaf in ("scripts/keep.js", "scripts/node_modules/dep/x.js", "index.js", "dist/a.js"):
    with open(os.path.join(_pg, _leaf), "w", encoding="utf-8") as fh:
        fh.write("//x\n")
with open(os.path.join(_pg, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "p3", "version": "1.0.0", "main": "index.js",
               "files": ["scripts/*.js", "dist"]}, fh)
_compat.subprocess.run = _fake_pack
_compat._pack_staged(_pg, _pout, job_log=_plog.append)
_f_glob = list(_pstage["files"])
_pc = os.path.join(_tmp, "pack_case")
os.makedirs(os.path.join(_pc, "Tests"))
os.makedirs(os.path.join(_pc, "Docs"))
for _leaf in ("Tests/x.txt", "Docs/y.md", "index.js"):
    with open(os.path.join(_pc, _leaf), "w", encoding="utf-8") as fh:
        fh.write("//x\n")
with open(os.path.join(_pc, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "p4", "version": "1.0.0", "main": "index.js"}, fh)
_compat._pack_staged(_pc, _pout, job_log=_plog.append)
_f_case = list(_pstage["files"])
_compat.subprocess.run = orig_compat_run
check("声明的通配条目(scripts/*.js)要收到, 但 node_modules 任何情况都不能进包",
      "scripts/keep.js" in _f_glob and "dist/a.js" in _f_glob
      and not any("node_modules" in f for f in _f_glob), str(_f_glob))
check("开发期目录按大小写无关比对也要甩掉(C# 用 OrdinalIgnoreCase; Tests/Docs 曾整目录进包)",
      not any(f.split("/")[0] in ("Tests", "Docs") for f in _f_case)
      and "index.js" in _f_case, str(_f_case))

# 11.4 激活守卫: 版本检查被豁免 ≠ peer 真的对上了(C# FilterBundleActivation 2693)
_k_ex, _d_ex = _compat.filter_bundle_activation(
    ["demo-plugin"], [{"name": "demo-plugin", "compatible": True, "exempted": True,
                       "peer_issues": [{"dep": "@deepseek-ai/dsh-core", "range": "^0.9",
                                        "installed": "0.7"}],
                       "missing_specs": [], "errors": []}], "web")
check("已豁免版本检查但 peer 仍不匹配的包不得自动激活(激活后 DSH 模块加载会失败)",
      _k_ex == [] and _d_ex and "豁免" in _d_ex[0]["reason"], str((_k_ex, _d_ex)))

# 11.5 pnpm 写依赖不在 JOBS 里, 收尾退出时必须能点名
_compat.begin_profile_op("web", "本地插件安装")
check("正在写依赖的动作要能被收尾点名(同步跑在 HTTP 线程, 不在 JOBS 里)",
      any("本地插件安装" in x for x in _compat.inflight_ops()), str(_compat.inflight_ops()))
check("在途登记必须成对清理(install 的 finally 里 end)",
      "begin_profile_op(profile" in src_ilp and "end_profile_op(profile)" in src_ilp,
      src_ilp[-120:])
_compat.end_profile_op("web")
check("clear 后在途集合必须为空(否则会一直误报有任务在跑)",
      _compat.inflight_ops() == [], str(_compat.inflight_ops()))

# 11.6 托盘兜底: 等待窗与文案要对齐服务端 45s 收尾预算
_tsrc = inspect.getsource(_tray.TrayIcon._stop_all_then_quit)
check("兜底 SIGTERM 后的等待窗要盖住服务端收尾预算(否则把正常收尾误报成残留)",
      "for _ in range(50)" in _tsrc and "45s" in _tsrc, _tsrc[:100])
check("杀不掉的(root 属主)服务要点名并给出动作(在所属账号下 sudo kill)",
      "sudo kill" in _tsrc and "属主不是本人" in _tsrc, "")



# --- 12) 第三轮补: profile 锁覆盖全部写操作 + 卸载必须摘 bundle --------------
# 12.1 并发保护不能只盖 install: 激活/升级/豁免都会读改写同一份 package.json,
#      与 pnpm 的写回交错就表现为"激活没生效"或"依赖又回来了"。
_lk2 = _compat._profile_lock("web")
_h2 = threading.Thread(target=_hold_lock, args=(_lk2, 1.5), daemon=True)
_h2.start()
time.sleep(0.4)
_busy = []
for _call in ((lambda: _compat.set_bundle_active("web", "demo-plugin", True), "激活"),
              (lambda: _compat.upgrade_plugin("web", "demo-plugin"), "升级"),
              (lambda: _compat.exempt_plugin("web", "demo-plugin", "9.9.9"), "豁免"),
              (lambda: _compat.uninstall_plugin("web", "demo-plugin"), "卸载")):
    _ok_b, _msg_b = _call[0]()
    _busy.append((_call[1], _ok_b, _msg_b))
_h2.join()
check("激活/升级/豁免/卸载都要过同一把 profile 锁(与 pnpm 写回不能并发)",
      all((not _ok) and "已有插件操作正在进行中" in _m for (_n, _ok, _m) in _busy),
      str(_busy))
check("锁必须可重入(install 内部会再调 set_bundle_active, 自锁就是安装失败)",
      "threading.RLock()" in inspect.getsource(_compat._profile_lock), "")
_op_a = _compat.begin_profile_op("web", "外层动作")
_op_b = _compat.begin_profile_op("web", "内层动作")
_ops1 = _compat.inflight_ops()
_compat.end_profile_op("web")
_ops2 = _compat.inflight_ops()
_compat.end_profile_op("web")
_ops3 = _compat.inflight_ops()
check("在途登记按重入深度配对: 内层结束不能把外层的点名清掉",
      _op_a and _op_b and len(_ops1) == 1 and len(_ops2) == 1 and _ops3 == [],
      str((_ops1, _ops2, _ops3)))

# 12.2 卸载: C# 的第一步是 SetBundleActive(false)。只跑 pnpm remove 会把 bundles 留在
#      指向已删包上 —— DSH 启动/入口补丁全报 entry not found。
_before = json.load(open(os.path.join(_prof, "package.json")))
assert "demo-plugin" in ((_before.get("dsh") or {}).get("profile") or {}).get("bundles"), _before
_n_rm = len(pnpm_calls)
_compat.subprocess.run = _fake_pnpm
ok_un, msg_un = _compat.uninstall_plugin("web", "demo-plugin")
_compat.subprocess.run = orig_compat_run
_after = json.load(open(os.path.join(_prof, "package.json")))
_bundles = ((_after.get("dsh") or {}).get("profile") or {}).get("bundles") or []
_pinned = _compat.read_pinned_inactive("web")
_rm_now = [c for c in pnpm_calls[_n_rm:] if c[:2] == ["pnpm", "remove"]]
check("卸载先停用并锁定: dsh.profile.bundles 里不能留下已卸载的包",
      ok_un and "demo-plugin" not in _bundles and "demo-plugin" in _pinned,
      "%s | bundles=%s pinned=%s" % (msg_un, _bundles, _pinned))
check("停用之后照样要跑 pnpm remove(停用不等于卸载)",
      len(_rm_now) == 1 and _rm_now[0][2] == "demo-plugin", str(_rm_now))


check("pnpm 取包超时要放宽且用 rc-option 写法(pnpm 12 实测 --fetch-timeout 被拒; 参数不能插在 spec 前)",
      "--config.fetch-timeout=600000" in adds[0] and adds[0][2].startswith("file:")
      and "--config.fetch-timeout=600000" in _rm_now[0],
      "%s | %s" % (adds[0], _rm_now[0]))



# --- 13) 停止失败必须露出来(不能报"已停止"还把 Start 点亮) --------------
_kill_keep, _alive_keep, _which_keep = (core.procman.kill_process_tree,
                                        core.procman.alive, core.procman.which)
core.procman.kill_process_tree = lambda pid, timeout=3.0: False
core.procman.alive = lambda pid: True
core.procman.which = lambda name: None      # 不去真跑 sudo


class _StubProc:
    pid = 999999999

    def poll(self):
        return None


class _StubTracker:
    pid = 999999999

    def poll(self):
        return None                         # 还活着


_clear_real3 = core.state.clear_state_for
core.state.clear_state_for = lambda which, state=None: None
try:
    _lr = core.LlamaRunner(_Silent(), {"defs": []})
    _lr.proc = _StubProc()
    _lr.status = "running"
    _lr.stop()
    check("杀不掉进程时 llama 状态必须是 stop_failed, 不能落成 stopped",
          _lr.status == "stop_failed", _lr.status)
    _ok2, _msg2 = _lr._start_locked({}, cmd_list=["true"], skip_vram_confirm=True)
    check("stop_failed 下不得放行启动(否则只是换个方式的端口撞车)",
          not _ok2 and "上一次停止未成功" in _msg2, _msg2)
    _ds = core.DshRunner(_Silent(), {"defs": []})
    _ds.tracker = _StubTracker()
    _ds.status = "running"
    _ds.stop()
    check("DSH 停止未成功同样落 stop_failed(复核过还在的进程不能说已停止)",
          _ds.status == "stop_failed", _ds.status)
finally:
    core.state.clear_state_for = _clear_real3
    core.procman.kill_process_tree = _kill_keep
    core.procman.alive = _alive_keep
    core.procman.which = _which_keep

_js = open(os.path.join(APP, "webui", "app.js"), encoding="utf-8").read()
check("前端把 stop_failed 当在跑(Start 禁用 / Stop 可点)并给出可见标签",
      'stop_failed: ["' in _js and '"stop_failed"].includes(s.llama.status)' in _js
      and '"stop_failed"].includes(s.dsh.status)' in _js, _js[:120])
check("_dsh_running_guard 也把 stop_failed 视为在跑(pnpm 不能碰还没停掉的 DSH)",
      '"stop_failed"' in _guard_src, "")


# --- 13) 第五轮: 收尾路径必须能**真的执行**(源码级断言挡不住 TypeError) -----
# 95ba776 把 `with _SHUTDOWN_LATCH:` 打成 `with _SHUTTING_DOWN:`(bool 不能当上下文管理
# 器), /api/shutdown 从那次起每次都抛 TypeError 然后静默不退出 —— 而第 8 节那批断言全
# 绿, 因为它们只比对字符串。教训: 收尾/退出这一族必须有行为级测试, 而且两条都要:
# 进程内直接调用(快, 覆盖幂等闩与"真的调了 stop") + 隔离实例端到端(覆盖路由、延迟、
# 真实进程退出与 run.log 落地)。
check("收尾的闩必须是 Lock: 必须是 with _SHUTDOWN_LATCH(bool 当上下文管理器就是 TypeError)",
      "with _SHUTDOWN_LATCH:" in shut_src and "with _SHUTTING_DOWN:" not in shut_src, "")

import subprocess as _sub5
import socket as _sock5
import urllib.request as _url5
import main as _m5

# 13.1 进程内: 只把 os._exit 与两个 stop() 换掉, 其余原样跑
_exit5 = []
_stop5 = []
_log5 = []
_real5 = (os._exit, _m5.LLAMA.stop, _m5.DSH.stop)
_m5.LLAMA.stop = lambda: _stop5.append("llama")
_m5.DSH.stop = lambda: _stop5.append("dsh")
_m5.HUB.log = lambda text: _log5.append(text)
_err5 = None
try:
    os._exit = lambda code=0: _exit5.append(code)
    _m5._SHUTTING_DOWN = False
    try:
        _m5._stop_all_and_exit("自检")
        _m5._stop_all_and_exit("自检-重复")
    except Exception as _ex5:
        _err5 = "%s: %s" % (type(_ex5).__name__, _ex5)
finally:
    os._exit, _m5.LLAMA.stop, _m5.DSH.stop = _real5
    try:
        del _m5.HUB.log                     # 去掉实例属性, 恢复类方法(别把日志吞进本进程)
    except Exception:
        pass
check("收尾函数真调一次能走到底(旧代码: 闩是 bool, 每次 /api/shutdown 都抛 TypeError)",
      _err5 is None and _exit5 == [0], str((_err5, _exit5)))
check("收尾真的停了 llama.cpp 与 DSH 并留了日志(不是只 os._exit 走人)",
      _stop5 == ["llama", "dsh"] and any("服务进程退出" in t for t in _log5),
      str((_stop5, _log5[-2:])))
check("重复收尾只退出一次(两个收尾线程并发就是互相掐断 kill, 恰好又造孤儿)",
      _exit5 == [0] and _stop5 == ["llama", "dsh"], str((_exit5, _stop5)))


# 13.1b 去重不能把"代表一次请求"的收尾行也吞掉: 连点两次"关闭服务并退出", 第二次必须
#       在 run.log 里看得见, 否则现场只能看到一次请求, 会误判成"请求没到服务端"。
_h5b = core.LogHub()
_w5b = []
_realw5b = core.applog.run
core.applog.run = lambda t: _w5b.append(t)
try:
    _h5b.log("[退出] 关闭服务并退出: 停止 llama.cpp 与 DSH…")
    _h5b.log("[退出] 关闭服务并退出: 停止 llama.cpp 与 DSH…")
    _h5b.log("普通的一行")
    _h5b.log("普通的一行")
    _h5b.log("收到 SIGTERM 也要留两次")
    _h5b.log("[收到 SIGTERM] 开始收尾")
    _h5b.log("[收到 SIGTERM] 开始收尾")
finally:
    core.applog.run = _realw5b
check("重复的收尾/信号行必须照样落日志(去重吞掉就等于第二次退出请求零痕迹)",
      len([x for x in _w5b if x.startswith("[退出]")]) == 2
      and len([x for x in _w5b if x.startswith("[收到 SIGTERM]")]) == 2
      and len([x for x in _w5b if x == "普通的一行"]) == 1, str(_w5b))

# 13.2 端到端: 隔离 HOME 起一个真服务实例, 真打一次 /api/shutdown, 它必须真的退出。
# 三处必须中和, 否则测试会去动用户的真环境: takeover_on_boot(可能接管真 DSH)、
# LLAMA.get_port(stop 有"按 1234 找 llama-server"的回退)、webbrowser.open(会弹浏览器)。
_h5 = os.path.join(_tmp, "e2e_home")
os.makedirs(_h5, exist_ok=True)
_free5 = []
for _ in range(2):
    _s5 = _sock5.socket()
    _s5.bind(("127.0.0.1", 0))
    _free5.append(_s5.getsockname()[1])
    _s5.close()
_api5, _dshp5 = _free5
_code5 = ("import sys; sys.argv = ['main.py', '-p', '%d']; import main; "
          "main.DSH_PORT = %d; main.takeover_on_boot = lambda: None; "
          "main.LLAMA.get_port = lambda: 0; main.webbrowser.open = lambda *a, **k: False; "
          "main.main()") % (_api5, _dshp5)
_errf5 = open(os.path.join(_tmp, "e2e_stderr.txt"), "wb")
_proc5 = _sub5.Popen([sys.executable, "-c", _code5], cwd=APP,
                     env=dict(os.environ, HOME=_h5,
                              XDG_CACHE_HOME=os.path.join(_h5, ".cache")),
                     stdout=_errf5, stderr=_errf5)
_ok5 = None
_rc5 = None
_wait5 = -1.0
_port5 = 0
try:
    for _ in range(400):
        if _proc5.poll() is not None:
            break
        for _c5 in range(_api5, _api5 + 6):      # 端口被占时 main() 会往后挪
            try:
                _q5 = _sock5.create_connection(("127.0.0.1", _c5), 0.2)
                _q5.close()
                _port5 = _c5
                break
            except OSError:
                continue
        if _port5:
            break
        time.sleep(0.1)
    _tok5 = ""
    if _port5:
        # 端口先就绪、token 文件后落盘是正常竞态(12s 启动上限 + 一次读 → 偶发拿不到 token,
        # 于是下面四项端到端全 FAIL, 看着像收尾坏了。按条件等, 不等固定秒数。
        for _ in range(100):
            try:
                _tok5 = open(os.path.join(_h5, ".dsh_launcher_token"), encoding="utf-8").read().strip()
            except OSError:
                _tok5 = ""
            if _tok5:
                break
            time.sleep(0.1)
        if _tok5:
            _rq5 = _url5.Request("http://127.0.0.1:%d/api/shutdown" % _port5, data=b"{}",
                                 headers={"X-Auth": _tok5,
                                          "Content-Type": "application/json"})
            try:
                _ok5 = json.loads(_url5.urlopen(_rq5, timeout=5).read().decode("utf-8")).get("ok")
            except Exception as _e5:
                _ok5 = "err:%s" % _e5
    _t5 = time.time()
    try:
        _rc5 = _proc5.wait(timeout=20)
    except Exception:
        _rc5 = None
    _wait5 = time.time() - _t5
    check("端到端: 实例能起来且 POST /api/shutdown 先拿到 {ok:true}(调用方不该只看到断连)",
          bool(_port5) and _ok5 is True, "port=%s ok=%r" % (_port5, _ok5))
    check("端到端: /api/shutdown 之后服务进程真的退出且退出码 0(旧代码抛异常后一直活着)",
          _rc5 == 0, "rc=%r 等待=%.1fs" % (_rc5, _wait5))
    check("收尾要留出响应送达的时间(0.8s 延迟, 不是当场就把连接掐了)",
          _rc5 == 0 and _wait5 >= 0.6, "等位=%.2fs" % _wait5)
    _etxt5 = open(os.path.join(_tmp, "e2e_stderr.txt"), encoding="utf-8",
                  errors="replace").read()
    check("收尾全程 stderr 不得出现 traceback(出现就是收尾路径又断了)",
          "Traceback" not in _etxt5, _etxt5[-300:])
    _rlf5 = os.path.join(_h5, ".dsh_launcher_logs", "run.log")
    _rl5 = open(_rlf5, encoding="utf-8", errors="replace").read() if os.path.isfile(_rlf5) else ""
    check("收尾两行都要落到 run.log(只打到 stdout 时排障看不见发生了什么)",
          "关闭服务并退出" in _rl5 and "服务进程退出" in _rl5, _rl5[-200:])
finally:
    if _proc5.poll() is None:
        _proc5.kill()
        _proc5.wait()
    _errf5.close()

# --- 14) 第六轮: 锁误用、静态/Host 边界、停止谎报、静默吞异常 -----------------
# 这三族都由三份独立审查(锁与 with 用法 / 安全面断言级别 / except 吞点)挖出并已实测复现。

import subprocess as _sub6
import socket as _sock6
import threading as _th6
import http.client as _hc6

# 14.1 llapimon: 在 `with self._lock:` 里调 add_event(同一把非重入 Lock) = 当场自死锁。
#      触发条件是"运行中换模型", 后果是采集线程永久卡住 + 事件流与 UI 全冻, 零异常零日志。
_mon6 = llapimon.LlamaApiMonitor(lambda: 1234)
_mon6._ports = lambda _fast=False: [1234]
_payload6 = [{"props": {"model_path": "/m/a.gguf", "model_alias": "a"}},
             {"props": {"model_path": "/m/b.gguf", "model_alias": "b"}}]
_mon6._get_json = lambda port, path, timeout=2.0: (
    (_payload6.pop(0) if _payload6 else {}) if path == "/props" else {"data": []})


def _fetch6():
    for _ in range(2):
        try:
            _mon6._fetch_props_and_models()   # 第二次模型路径不同 → 走"模型已变化"那一支
        except Exception:
            pass
_t6 = _th6.Thread(target=_fetch6, daemon=True)
_t6.start()
_t6.join(5.0)
_snap6 = []
_t6b = _th6.Thread(target=lambda: _snap6.append(_mon6.events_snapshot()), daemon=True)
_t6b.start()
_t6b.join(3.0)
_msgs6 = [e["msg"] for e in (_snap6[0][0] if _snap6 else [])]
check("换模型时采集线程不得自死锁(锁内调 add_event 就是这条, 卡死后事件流与 UI 全冻)",
      not _t6.is_alive() and not _t6b.is_alive() and len(_snap6) == 1,
      "采集线程活着=%s 快照线程活着=%s" % (_t6.is_alive(), _t6b.is_alive()))
check("对照: 模型路径变化仍要留下那条 warn 事件(修法没把功能一起删掉)",
      any("模型路径已变化" in m for m in _msgs6), str(_msgs6[:4]))
_init6 = [l for l in inspect.getsource(llapimon.LlamaApiMonitor.__init__).splitlines()
          if not l.strip().startswith("#")]
check("不得再留着从未 acquire 的相似名锁(_http_lock 就是这次误用的诱因)",
      not any("_http_lock" in l for l in _init6), "")

# 14.2 child_pids 读不到时必须报告"数不清", 而不是"没有子进程": root 属主的 DSH 树会读到空,
#      旧写法只杀根 PID 就宣称"已停止", 实际 node/pnpm 还占着端口。
_kid6 = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)"])
_tree6 = procman.child_pids(_kid6.pid)
check("同 uid 的进程树要能枚举出来(含自身), 这是停止整树的前提",
      isinstance(_tree6, list) and _kid6.pid in _tree6, str(_tree6))
check("枚举不到时必须返回 None(旧写法返回 [] 会被当成\"确实没有子进程\"从而谎报已停止)",
      procman.child_pids(999999999) is None, repr(procman.child_pids(999999999)))
_kid6.terminate()
_kid6.wait()


class _P6:
    def __init__(self, pid):
        self.pid = pid
        self.returncode = None

    def poll(self):
        return None


_live6 = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)"])
_realcp6, _realcl6 = core.procman.child_pids, core.procman.alive
core.procman.child_pids = lambda pid: None          # 冒充 root 属主: /proc children 读不到
_lr6 = core.LlamaRunner(_Silent(), {"defs": []})
_lr6.proc = _P6(_live6.pid)
try:
    _lr6.stop()
finally:
    core.procman.child_pids, core.procman.alive = _realcp6, _realcl6
check("整树没数清时不得落成 stopped(面板会把 Start 点亮, 再点就是撞端口)",
      _lr6.status == "stop_failed", "%s pid 活着=%s" % (_lr6.status, _live6.poll() is None))
_live6.terminate()
_live6.wait()

# 14.3 静态服务与 Host 边界: 隔离实例上真发包(旧版实测 GET /../main.py 直接吐服务端源码,
#      且 GET 完全不看 Host → DNS rebinding 能同源读走注入的 API token)。
_h6 = os.path.join(_tmp, "sec_home")
_web6 = os.path.join(_tmp, "sec_webui")
os.makedirs(_h6, exist_ok=True)
shutil.copytree(os.path.join(APP, "webui"), _web6)
os.symlink("../secret_source.py", os.path.join(_web6, "sneaky"))
with open(os.path.join(_tmp, "secret_source.py"), "w", encoding="utf-8") as _fh6:
    _fh6.write("DEF_MARKER def api_shutdown():\n")
_s6 = _sock6.socket()
_s6.bind(("127.0.0.1", 0))
_p6 = _s6.getsockname()[1]
_s6.close()
_s6b = _sock6.socket()
_s6b.bind(("127.0.0.1", 0))
_dp6 = _s6b.getsockname()[1]
_s6b.close()
_code6 = ("import sys; sys.argv = ['main.py', '-p', '%d']; import main; "
          "main.DSH_PORT = %d; main.WEBUI_DIR = %r; main.takeover_on_boot = lambda: None; "
          "main.LLAMA.get_port = lambda: 0; main.webbrowser.open = lambda *a, **k: False; "
          "main.main()") % (_p6, _dp6, _web6)
_log6 = open(os.path.join(_tmp, "sec_stderr.txt"), "wb")
_pr6 = _sub6.Popen([sys.executable, "-c", _code6], cwd=APP,
                   env=dict(os.environ, HOME=_h6, XDG_CACHE_HOME=os.path.join(_h6, ".cache")),
                   stdout=_log6, stderr=_log6)


def _req6(method, path, host=None, tok=None, body=None):
    _c = _hc6.HTTPConnection("127.0.0.1", _p6, timeout=5)
    _h = {}
    if host is None:
        _c.putrequest(method, path)
    else:
        _c.putrequest(method, path, skip_host=True)
        _h["Host"] = host
    if tok:
        _h["X-Auth"] = tok
    _d = json.dumps(body) if body is not None else ""
    _h["Content-Length"] = str(len(_d))
    for _k, _v in _h.items():
        _c.putheader(_k, _v)
    _c.endheaders(_d.encode() if _d else None)
    _r = _c.getresponse()
    _t = _r.read().decode("utf-8", "replace")
    _c.close()
    return _r.status, _t


_up6 = False
try:
    for _ in range(120):
        if _pr6.poll() is not None:
            break
        try:
            _q6 = _sock6.create_connection(("127.0.0.1", _p6), 0.2)
            _q6.close()
            _up6 = True
            break
        except OSError:
            time.sleep(0.1)
    _st1, _bd1 = _req6("GET", "/", host="evil.example")
    check("GET 也要过 Host 白名单(否则 DNS rebinding 页面能同源读走注入的 API token)",
          _st1 == 403 and "__DSH_TOKEN" not in _bd1, str(_st1))
    _st2, _bd2 = _req6("GET", "/", host="127.0.0.1:%d" % _p6)
    _st2b, _ = _req6("GET", "/", host="[::1]:%d" % _p6)
    check("本机访问照常放行, 且 IPv6 字面量 [::1]:端口不被误拒",
          _st2 == 200 and "__DSH_TOKEN" in _bd2 and _st2b == 200, str((_st2, _st2b)))
    _trav = {}
    for _pp in ("/../main.py", "/x/../../main.py", "//../main.py", "/./../main.py",
                "/..%2fmain.py", "/%2e%2e/main.py", "/../../etc/passwd", "/sneaky"):
        _trav[_pp] = _req6("GET", _pp)
    _bad = {k: (v[0], "DEF_MARKER" in v[1] or "root:" in v[1]) for k, v in _trav.items()
            if v[0] != 404 or "DEF_MARKER" in v[1] or "root:" in v[1]}
    check("静态服务不得越出 webui(../ 变体、编码变体、树外符号链接一律 404 且不吐内容)",
          _up6 and not _bad, str(_bad))
    _st3, _bd3 = _req6("GET", "/app.js")
    check("对照: webui 内的正常资产照样能取(边界没把前端锁死)",
          _st3 == 200 and "stop_failed" in _bd3, str(_st3))
    _tokfile6 = os.path.join(_h6, ".dsh_launcher_token")
    _tok6 = open(_tokfile6, encoding="utf-8").read().strip() if os.path.isfile(_tokfile6) else ""
    _mode6 = os.stat(_tokfile6).st_mode & 0o777 if _tok6 else 0
    _inj6 = ""
    _mm6 = _re.search(r'window\.__DSH_TOKEN=("(?:[^"\\]|\\.)*")', _bd2)
    if _mm6:
        _inj6 = json.loads(_mm6.group(1))
    check("token 文件必须 0600 且与注入页面的那一份一致(umask 一变就退化成同机可读凭证)",
          len(_tok6) >= 16 and _mode6 == 0o600 and _inj6 == _tok6, "mode=%o" % _mode6)
    _st4 = _req6("POST", "/api/browse", body={"path": "/tmp"})[0]
    _st5 = _req6("POST", "/api/browse", tok="deadbeef", body={"path": "/tmp"})[0]
    _st6 = _req6("POST", "/api/browse", host="evil.example", tok=_tok6, body={"path": "/tmp"})[0]
    _st7 = _req6("POST", "/api/no_such_route", tok=_tok6, body={})[0]
    check("POST 无 token / 错 token 一律 401(鉴权在路由查表之前, 不存在的路由也不透露)",
          _st4 == 401 and _st5 == 401 and _st7 == 404, str((_st4, _st5, _st7)))
    check("带对 token 但 Host 不合法要 403: Host 与 token 两道各自独立生效",
          _st6 == 403, str(_st6))
    # 字段类型错(自己的前端不会发, 但手改/旧客户端会): 旧版会 prof.get(...) →
    # AttributeError → 500, 并把整段 traceback 写进 error.log, 排障时看着像服务坏了。
    _st8, _bd8 = _req6("POST", "/api/dsh/plugins/audit", tok=_tok6, body={"profile": "web"})
    _st9, _bd9 = _req6("POST", "/api/update/check", tok=_tok6, body={"target": "dsh", "dir": {"x": 1}})
    _st10, _bd10 = _req6("POST", "/api/dsh/plugins/audit", tok=_tok6, body=[1, 2])
    check("字段类型错要 400 并说清是哪个字段发成了什么(不是 500)",
          _st8 == 400 and "profile 必须是对象" in _bd8
          and _st9 == 400 and "dir 必须是字符串" in _bd9
          and _st10 == 400 and "JSON 对象" in _bd10, str((_st8, _bd8[:70], _st9, _bd9[:70])))
    # 2026-12-05 真机事故: dsh/backup 与 dsh/restore 的 profile 是**名字**("web"), 被上面对象校验
    # 挡成 400 → 恢复/备份按钮一点就失败。必须走真 HTTP 处理器断言"到了业务层"而不是只断言函数。
    for _rt38 in ("dsh/backup", "dsh/restore"):
        _s38, _b38 = _req6("POST", "/api/" + _rt38, tok=_tok6,
                           body={"profile": "web", "zip": "/nonexistent-%s.zip" % _rt38.replace("/", "-"),
                                 "inspect": "/nonexistent.zip"})
        check("dsh/backup|restore 的 profile 是名字: {profile:\"web\"} 不得被形状校验挡成 400(%s)" % _rt38,
              _s38 != 400 and "必须是对象" not in _b38, str((_s38, _b38[:120])))
    _st38c, _bd38c = _req6("POST", "/api/dsh/plugins/audit", tok=_tok6, body={"profile": ["web"]})
    check("反向对照: 方案对象路由上 profile 给成列表仍要 400(放宽只限 dsh/backup|restore)",
          _st38c == 400 and "profile 必须是对象" in _bd38c, str((_st38c, _bd38c[:80])))
    _st38d, _bd38d = _req6("POST", "/api/dsh/restore", tok=_tok6, body={"profile": {"x": 1}, "zip": "a.zip"})
    check("反向对照: dsh/restore 的 profile 给成对象要 400(名字路由不接受方案对象)",
          _st38d == 400 and "profile 必须是字符串" in _bd38d, str((_st38d, _bd38d[:80])))
    _err6f = os.path.join(_h6, ".dsh_launcher_logs", "error.log")
    _err6t = io.open(_err6f, encoding="utf-8", errors="replace").read() if os.path.isfile(_err6f) else ""
    check("形状错的请求不得在服务错误日志里留下 traceback(真事故的密度不能被稀释)",
          "Traceback" not in _err6t and "AttributeError" not in _err6t, _err6t[-160:])
finally:
    if _pr6.poll() is None:
        _pr6.kill()
        _pr6.wait()
    _log6.close()

# 14.4 /tmp 下固定名的可执行脚本与日志: 共享目录里固定名 + 0755 + bash 执行, 符号链接劫持
#      面(open("w") 跟随链接 → 把构建脚本写进任意本用户可写的文件)。
_ns6 = os.path.join(_tmp, "tmpns")
os.makedirs(_ns6, exist_ok=True)
_oldenv6 = os.environ.get("TMPDIR")
os.environ["TMPDIR"] = _ns6
try:
    _d6 = core._private_tmp_ns()
    _mode_ns = os.stat(_d6).st_mode & 0o777
    _link6 = os.path.join(_ns6, "llamadsh-%d" % os.getuid())
    _canary6 = os.path.join(_ns6, "canary_dir")
    os.makedirs(_canary6, exist_ok=True)
    shutil.rmtree(_d6, ignore_errors=True)      # 撤掉真目录, 换成指向 canary 的符号链接
    os.symlink(_canary6, _link6)
    _d6b = core._private_tmp_ns()
    check("boot/rebuild 日志与脚本要落在按 uid 命名、0700 的私有命名空间里",
          _d6.startswith(_ns6) and _mode_ns == 0o700, "%s mode=%o" % (_d6, _mode_ns))
    check("命名空间被预置成符号链接时必须改用不可预测名, 且不得跟随链接写进目标目录",
          _d6b != _link6 and os.path.realpath(_d6b) != os.path.realpath(_canary6)
          and os.listdir(_canary6) == [], "%s vs %s" % (_d6b, _canary6))
    check("三个路径都必须落在命名空间内, 不再是 /tmp 根下的固定名(旧版 = /tmp/LlamaDSH_dsh_rebuild.sh)",
          all(os.path.dirname(p) == core._TMP_NS
              for p in (core.DSH_BOOT_LOG, core.DSH_REBUILD_LOG, core.DSH_REBUILD_SCRIPT))
          and core._TMP_NS not in ("/tmp", "/"),
          str([core._TMP_NS, core.DSH_REBUILD_SCRIPT]))
finally:
    if _oldenv6 is None:
        os.environ.pop("TMPDIR", None)
    else:
        os.environ["TMPDIR"] = _oldenv6

# 14.5 日志地基写不进去时必须留痕: HOME 只读/盘满/错位会让四个日志文件整体静默归零,
#      于是"到底有没有异常"都无从判断(本轮排障就被这一点坑过一次)。
_oldlog6 = core.applog.LOG_DIR
core.applog.LOG_DIR = os.path.join(_tmp, "a_file_not_a_dir")
with open(os.path.join(_tmp, "a_file_not_a_dir"), "w", encoding="utf-8") as _fh6b:
    _fh6b.write("x")
core.applog._write_warned = False
_errbuf6 = io.StringIO()
_olderr6 = sys.stderr
try:
    sys.stderr = _errbuf6
    core.applog.run("第一条")
    core.applog.run("第二条")
finally:
    sys.stderr = _olderr6
    core.applog.LOG_DIR = _oldlog6
    core.applog._write_warned = False
_etr6 = _errbuf6.getvalue()
check("日志写入失败必须往 stderr 说一次(只说一次), 而不是整族静默归零",
      "日志写入失败" in _etr6 and _etr6.count("日志写入失败") == 1, _etr6[:160])

# 14.6 profile 锁: 放锁与记账必须分开。旧写法在登记缺失时直接 return, 把 release 一起跳过。
_held6 = []


def _hold6():
    _held6.append(_compat.begin_profile_op("lockprobe", "持锁者"))
    time.sleep(1.5)                     # 真持有一段时间, 让主线程的"野 end"撞上别人的锁
    _compat.end_profile_op("lockprobe")


_th6c = _th6.Thread(target=_hold6)
_th6c.start()
time.sleep(0.3)
_imb_before6 = len(_compat.op_imbalance())
_end_ret6 = None
try:
    _end_ret6 = _compat.end_profile_op("lockprobe")      # 主线程不是持锁者: 不得崩, 也不得放别人的锁
except Exception as _ex6:
    _end_ret6 = "raised:%s" % _ex6
_after6 = _compat.begin_profile_op("lockprobe", "外人")
_ops6 = _compat.inflight_ops()
_th6c.join(3.0)
_ok_again6 = _compat.begin_profile_op("lockprobe", "收尾检查")
_compat.end_profile_op("lockprobe")
check("end 在无对应 begin 时不得崩, 也不能把别人持有的锁放掉(外人仍进不去)",
      _end_ret6 is None and len(_compat.op_imbalance()) > _imb_before6 and _after6 is False,
      str((_end_ret6, _after6)))
check("锁不能被一次失衡的 end 永久泄漏(否则之后所有插件操作都回\"正在进行的插件操作\")",
      _ok_again6 is True and _compat.inflight_ops() == [],
      str((_after6, _ops6, _ok_again6)))

# 14.7 5s 健康对账本身出错要能看见: 它是"DSH 崩了/llama 短命退出"唯一的状态回落点。
import main                                    # 第 13 节只 import 成 _m5, 这里要模块名


class _StopLoop6(Exception):
    pass


_calls6 = []
_real_api_health6 = main.api_health
_real_time6 = main.time
_real_err_ex6 = main.HUB.error_ex
main.api_health = lambda _b: (_ for _ in ()).throw(RuntimeError("对账内部炸了"))
main.HUB.error_ex = lambda ex, ctx: _calls6.append((type(ex).__name__, ctx))


def _sleep6(_s):
    if len(_calls6) >= 1:
        raise _StopLoop6()
    time.sleep(0.05)


# 只替换 main 模块看到的 time, 不动全局 time 模块(否则会波及本进程其它线程)
main.time = types.SimpleNamespace(sleep=_sleep6, time=time.time)
_loop6 = _th6.Thread(target=main._health_loop, daemon=True)
_errbuf6b = io.StringIO()
_olderr6b = sys.stderr
try:
    sys.stderr = _errbuf6b
    _loop6.start()
    _loop6.join(5.0)
finally:
    sys.stderr = _olderr6b
    main.api_health, main.time = _real_api_health6, _real_time6
    main.HUB.error_ex = _real_err_ex6
    if _loop6.is_alive():                   # 兜底: 别让这个循环带着真 api_health 继续跑
        main.api_health = lambda _b: None
check("健康对账抛异常要进 error.log(旧写法吞掉 → 面板永远显示运行中且 guard 永久拒绝插件操作)",
      len(_calls6) >= 1 and "健康对账" in _calls6[0][1], str(_calls6))
check("信号处理器注册失败也必须留痕(挂不上等于整条收尾链不存在, 服务被杀就是孤儿)",
      "信号处理器注册失败" in main_src, "")


# --- 15) 第七轮: 假绿与假报告(读不到却报"一切正常"、未核就称"已回滚") ---------
# 15.1 兼容审计: cordis.patch.yml 读不动时以前返回空清单, 于是打印"0 条补丁"并在结尾
#      给出"0 错误 / 0 可修复项" —— 坏文件被报成一切正常, patch_orphan/rename 整段跳过。
_dsh7 = os.path.join(_tmp, "dsh_tree7")
os.makedirs(os.path.join(_dsh7, ".git"), exist_ok=True)
os.makedirs(os.path.join(_dsh7, "apps", "cli", "lib"), exist_ok=True)
open(os.path.join(_dsh7, "apps", "cli", "lib", "bin.js"), "w").write("//x\n")
_rep7 = _compat.audit(_dsh7, lambda _t: None, include_dump=False)
_lv7 = [x["level"] for x in _rep7["items"]]
with open(os.path.join(_prof, "cordis.patch.yml"), "w", encoding="utf-8") as _fh7:
    _fh7.write("patch:\n  - id: a\n   bad_indent: [unclosed\n")
_rep7b = _compat.audit(_dsh7, lambda _t: None, include_dump=False)
_txt7b = "\n".join(x["text"] for x in _rep7b["items"])
_lv7b = [x["level"] for x in _rep7b["items"]]
with open(os.path.join(_prof, "cordis.patch.yml"), "w", encoding="utf-8") as _fh7:
    _fh7.write("patch:\n  - id: aaa\n  - id: bbb\n")
_rep7c = _compat.audit(_dsh7, lambda _t: None, include_dump=False)
_txt7c = "\n".join(x["text"] for x in _rep7c["items"])
_lv7c = [x["level"] for x in _rep7c["items"]]
os.remove(os.path.join(_prof, "cordis.patch.yml"))
check("审计: patch.yml 读不动必须报 error(旧版报\"0 条补丁\"并给出\"0 错误\", 是假绿)",
      "error" in _lv7b and "读不动" in _txt7b and "0 错误 / 0 可修复项" not in _txt7b,
      _txt7b[:200])
check("审计: 有项未能核对时结尾不能是\"0 错误 / 0 可修复项\", 要写明几项未能核对",
      any("未能核对" in x["text"] for x in _rep7b["items"]), _txt7b[-160:])
check("对照: patch.yml 正常时照旧报条数且不产生 error(修法没把正常路径变红)",
      "error" not in _lv7c and "cordis.patch.yml: 2 条补丁" in _txt7c
      and "复检结果:0 错误 / 0 可修复项" in _txt7c, _txt7c[:260])

# 15.2 repair 入口的重审失败要说出来: 否则修的是弹窗时的陈旧快照, 日志上却只剩"已修复 N 项"
_stale_lock7 = os.path.join(_tmp, "dsh_tree7", "ledger-v2.lock")
open(_stale_lock7, "w").close()
_real_audit7 = _compat.audit
_logs7 = []


def _audit_boom7(*a, **k):
    raise RuntimeError("审计自己炸了")


_act7, _pc7 = procman.dsh_activity, dict(procman._probe_cache)
procman.dsh_activity = lambda _p: False      # 修复现场必须是"已确认 DSH 没在跑"(见 18.3)
_compat.audit = _audit_boom7
_fixed7 = _compat.repair(_dsh7, {"fixables": [{"kind": "stale_lock", "path": _stale_lock7}]},
                         lambda t: _logs7.append(t))
_compat.audit = _real_audit7
procman.dsh_activity, procman._probe_cache = _act7, _pc7
check("修复前重审失败必须留痕并说明本次按旧清单修(否则修的是陈旧快照还报已修复)",
      _fixed7 == 1 and not os.path.exists(_stale_lock7)
      and any("重审失败" in t for t in _logs7), str(_logs7[:3]))

# 15.3 回滚文案要反映"写回是否真成功": 以前只看备份存不存在, copy2 失败也说"已回滚"
_real_copy2 = _compat.shutil.copy2
_real_run7 = _compat.subprocess.run


def _copy_boom7(src, dst, *a, **k):
    if str(dst) == os.path.join(_prof, "package.json"):
        raise OSError("只读文件系统")
    return _real_copy2(src, dst, *a, **k)


_compat.shutil.copy2 = _copy_boom7
_compat.subprocess.run = _boom_run
ok_rb7, msg_rb7 = _compat.install_local_plugin("web", _tgz)
_compat.subprocess.run = _real_run7
_compat.shutil.copy2 = _real_copy2
check("备份存在但写回失败时不得说\"已回滚\", 要说明可能停在半安装状态",
      (not ok_rb7) and "写回失败" in msg_rb7 and "已回滚 package.json/lock" not in msg_rb7,
      msg_rb7[:180])

# 15.4 状态写盘失败要有出口: LlamaPid/DshPid 落不了盘 → 重启后接管不到进程 → 面板假
#      "未运行", 用户点启动就变"端口已被占用/启动失败"。
_real_state = core.state.STATE_FILE
_msgs7 = []
core.state.set_error_sink(lambda t: _msgs7.append(t))
core.state.STATE_FILE = os.path.join(_tmp, "a_file7", "state.json")
with open(os.path.join(_tmp, "a_file7"), "w", encoding="utf-8") as _fh7b:
    _fh7b.write("x")          # 同名是个文件 → 写 state.json 必失败
core.state.update_state(LlamaPid=12345)
core.state.save_state({"DshPid": 1})
core.state.STATE_FILE = _real_state
core.state.set_error_sink(None)
check("状态写盘失败必须能看见(以前整族静默吞, 真因只能靠猜)",
      len(_msgs7) == 2 and "state.json" in _msgs7[0] and "接管" in _msgs7[0], str(_msgs7[:2]))

# 15.5 端口探针不可用时不得当成"端口空闲": find_process_by_port 只会返回 None, 那是查不到。
_real_which7, _real_pcache7 = procman.which, dict(procman._probe_cache)
_real_nh7, _real_fp7 = main.procman.node_host_running, main.procman.find_process_by_port
main.procman.node_host_running = lambda: False
main.procman.find_process_by_port = lambda *a, **k: None
procman._probe_cache = {"at": 0.0, "ok": False}
procman.which = lambda name: None              # 冒充 ss 与 lsof 都没有
procman._probe_cache = {"at": 0.0, "ok": False}
_guard_nossp = main._dsh_running_guard()
procman.which = _real_which7
procman._probe_cache = {"at": 0.0, "ok": False}
_guard_ok = main._dsh_running_guard()
main.procman.node_host_running, main.procman.find_process_by_port = _real_nh7, _real_fp7
procman._probe_cache = _real_pcache7
check("探针(ss/lsof)缺失时插件操作要被拒, 不能把\"查不到\"当成\"没在跑\"就写 node_modules",
      _guard_nossp is False and _guard_ok is True, str((_guard_nossp, _guard_ok)))


# --- 16) 第八轮: 打包/解压的边界(符号链接外带、自制 tgz 冒充身份) --------------
# 16.1 shutil.copytree 默认**跟随符号链接**: 插件里一个 dist/assets -> ../../secrets
#      就把包外的内容原样打进 tgz。这个包随后被装进别的 profile、或发给别人, 就是
#      把别人的文件外带(实测旧形态: 包外 secret 与整棵包外目录都进了暂存目录)。
_pl8 = os.path.join(_tmp, "pack_link8")
_outside8 = os.path.join(_tmp, "outside8")
os.makedirs(os.path.join(_pl8, "dist"))
os.makedirs(_outside8)
with open(os.path.join(_outside8, "secret.json"), "w", encoding="utf-8") as fh:
    fh.write("SECRET-OUT-OF-TREE\n")
with open(os.path.join(_pl8, "dist", "real.js"), "w", encoding="utf-8") as fh:
    fh.write("//real\n")
os.symlink(os.path.join(_outside8, "secret.json"), os.path.join(_pl8, "dist", "link.json"))
os.symlink(_outside8, os.path.join(_pl8, "outlink"))
os.symlink(os.path.join(_pl8, "dist", "real.js"), os.path.join(_pl8, "dist", "inlink.js"))
with open(os.path.join(_pl8, "index.js"), "w", encoding="utf-8") as fh:
    fh.write("//main\n")
with open(os.path.join(_pl8, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "lk", "version": "1.0.0", "main": "index.js",
               "files": ["dist", "outlink"]}, fh)
_lklog8 = []
_compat.subprocess.run = _fake_pack
_compat._pack_staged(_pl8, _pout, job_log=_lklog8.append)
_compat.subprocess.run = orig_compat_run
_files8 = list(_pstage["files"])
check("打包不得把包外符号链接的内容打进 tgz(copytree 跟随链接 = 把别人的文件外带)",
      "dist/link.json" not in _files8 and not any("outlink" in f or "secret" in f
                                                 for f in _files8), str(_files8))
check("包内符号链接照常进包, 被甩掉的包外链接必须在日志里点名",
      "dist/inlink.js" in _files8 and "dist/real.js" in _files8
      and any("符号链接" in str(x) and "link.json" in str(x) for x in _lklog8),
      "%s | %s" % (_files8, _lklog8[-2:]))

# 16.2 只认包根的 package.json 这条, 把 `../package.json` 也算了一层包根(rel=".." 的
#      depth 恰好是 1): 自制 tgz 于是能把安装记录里的 name/version 写成任意值(实测旧版
#      返回 ('evil-root','9.9')), 卸载/清理就会瞄错条目。绝对路径成员同样不该参与。
_evil8 = os.path.join(_tmp, "evil_ident8.tgz")
with tarfile.open(_evil8, "w:gz") as tf:
    for _n8, _d8 in (("../package.json", {"name": "evil-root", "version": "9.9"}),
                     ("/abs/package.json", {"name": "abs-root", "version": "8.8"}),
                     ("package/package.json", {"name": "@real/pkg", "version": "1.2.3"})):
        _raw8 = json.dumps(_d8).encode("utf-8")
        _ti8 = tarfile.TarInfo(_n8)
        _ti8.size = len(_raw8)
        tf.addfile(_ti8, io.BytesIO(_raw8))
check("自制 tgz 里 ../ 或绝对路径的 package.json 不得冒充包身份",
      _compat._tarball_identity(_evil8) == ("@real/pkg", "1.2.3"),
      str(_compat._tarball_identity(_evil8)))
_evil_only8 = os.path.join(_tmp, "evil_only8.tgz")
with tarfile.open(_evil_only8, "w:gz") as tf:
    _raw8 = json.dumps({"name": "evil-root", "version": "9.9"}).encode("utf-8")
    _ti8 = tarfile.TarInfo("../package.json")
    _ti8.size = len(_raw8)
    tf.addfile(_ti8, io.BytesIO(_raw8))
check("整包只有越界 package.json 时身份必须为空(不能照抄越界成员)",
      _compat._tarball_identity(_evil_only8) == ("", ""),
      str(_compat._tarball_identity(_evil_only8)))

# 16.3 解压侧 filter="data" 是恶意资产包的唯一防线(绝对路径/../穿越/包外符号链接),
#      但它零回归覆盖: 谁哪天"顺手"去掉这个参数, 更新流程就会把文件写到到处。
def _malice_tgz8(tag, name, typefield=tarfile.REGTYPE, link=""):
    p = os.path.join(_tmp, "malice_%s8.tgz" % tag)
    with tarfile.open(p, "w:gz") as tf:
        ti = tarfile.TarInfo(name)
        ti.type = typefield
        ti.linkname = link
        if typefield == tarfile.REGTYPE:
            ti.size = 2
            tf.addfile(ti, io.BytesIO(b"hi"))
        else:
            ti.size = 0
            tf.addfile(ti)
    return p


for _tag8, _name8, _type8, _link8, _out8, _raise8, _in8, _badlink8, _note8 in (
        ("dotdot", "../escaped8.txt", tarfile.REGTYPE, "", os.path.join(_tmp, "escaped8.txt"),
         True, None, None, "必须报错"),
        ("abs", "/tmp/llamadsh_abs_member8.txt", tarfile.REGTYPE, "",
         "/tmp/llamadsh_abs_member8.txt", False,
         os.path.join("tmp", "llamadsh_abs_member8.txt"), None, "不得写到解压目录外"),
        ("link", "evil_link", tarfile.SYMTYPE, "/tmp/evil_link_target8",
         "/tmp/evil_link_target8", True, None, "evil_link", "必须报错")):
    _ex8 = os.path.join(_tmp, "ex8_%s" % _tag8)
    os.makedirs(_ex8)
    _why8 = ""
    try:
        toolchain._extract_tar(_malice_tgz8(_tag8, _name8, _type8, _link8), _ex8)
    except Exception as _ex8e:
        _why8 = "%s: %s" % (type(_ex8e).__name__, _ex8e)
    _badlink8 = _badlink8 is not None and os.path.islink(os.path.join(_ex8, _badlink8))
    # 绝对路径成员由 tarfile 先把 "/" 剥掉(不报错, 但被折进解压目录内);
    # .. 穿越与"指向解压目录外"的符号链接成员由 filter="data" 直接拒 —— 后者尤其要紧:
    # 没有 filter 时它会照原样在解压目录里建一个链到 /etc/passwd 之类的链接, 之后任何
    # 一次复制/覆盖(更新流程就有 copy2 + chmod)都会写到链接的目标上。
    check("恶意 tar(%s 成员)解压%s, 且不得在解压目录外落文件或留下越界链接" % (_tag8, _note8),
          (bool(_why8) == _raise8) and not os.path.exists(_out8) and not _badlink8
          and (_in8 is None or os.path.isfile(os.path.join(_ex8, _in8))),
          "%s | out_exists=%s bad_link=%s in_dest=%s" % (
              _why8[:110], os.path.exists(_out8), _badlink8,
              _in8 is not None and os.path.isfile(os.path.join(_ex8, _in8))))
_ok8 = os.path.join(_tmp, "good8.tgz")
with tarfile.open(_ok8, "w:gz") as tf:
    ti = tarfile.TarInfo("llama.cpp-build/llama-server")
    ti.size = 4
    ti.mode = 0o644
    tf.addfile(ti, io.BytesIO(b"#!/s"))
    ti2 = tarfile.TarInfo("llama.cpp-build/README.md")
    ti2.size = 2
    tf.addfile(ti2, io.BytesIO(b"hi"))
_exok8 = os.path.join(_tmp, "exok8")
os.makedirs(_exok8)
toolchain._extract_tar(_ok8, _exok8)
_found8 = toolchain._find_dir_containing(_exok8, "llama-server")
check("对照: 正常 tar 照旧能解出并给 llama-* 补上可执行位(修法没把正常路径锁死)",
      _found8 is not None
      and os.access(os.path.join(_found8, "llama-server"), os.X_OK),
      str(_found8))



# --- 18) 第九轮: "查不到"不得当成"没在跑" —— 删锁一族 ----------------------------
# 18.1 现场取证: 3080 上有 DSH 在跑、ledger-v2.lock 存在, 但这台机器上 ss 与 lsof 都
#      不可用(精简系统 / PATH 被改窄)。旧形态里 find_process_by_port 只能返回 None,
#      node_host_running 只能返回 False, 于是 stale_lock_present()=True, 而
#      _prepare_then_start 拿到 True 就 os.remove 那把锁, 再起第二个实例去抢同一本账
#      (实测旧形态确为 True; 两本账同时写就是损坏, 且面板上看起来"一切正常")。
class _DshProbe9(core.DshRunner):
    def __init__(self):            # 只为拿到方法, 不接 HUB/SCHEMA
        pass


_d9 = _DshProbe9()
_old_home_env9 = os.environ.get("DSH_HOME")
os.environ["DSH_HOME"] = _home     # 自定义 DSH 根: core 与 compat 必须看同一个锁
_lp9 = os.path.join(_home, "task-board", "ledger-v2.lock")
os.makedirs(os.path.dirname(_lp9), exist_ok=True)
_fp9, _nh9, _pc9 = procman.find_process_by_port, procman.node_host_running, dict(procman._probe_cache)

open(_lp9, "w").close()
procman.find_process_by_port = lambda *a, **k: None
procman.node_host_running = lambda: False
procman._probe_cache = {"at": time.time(), "ok": True}
_st_a9 = _d9.stale_lock_present()                     # 确认没在跑 → 是残留锁
procman._probe_cache = {"at": time.time(), "ok": False}
_st_b9 = _d9.stale_lock_present()                     # 探针不可用 → 不得说它是残留
procman._probe_cache = {"at": time.time(), "ok": True}
procman.find_process_by_port = lambda *a, **k: 4242
_st_c9 = _d9.stale_lock_present()                     # 端口上有人 → 不是残留
procman.find_process_by_port, procman.node_host_running = _fp9, _nh9
procman._probe_cache = _pc9
check("残留锁必须只在\"确认 DSH 没在跑\"时为 True(探针不可用或端口有人都必须 False)",
      _st_a9 is True and _st_b9 is False and _st_c9 is False, str((_st_a9, _st_b9, _st_c9)))
check("core 与 compat 必须看同一把锁(DSH_HOME 自定义时旧版 core 写死 ~/.dsh, 两边互相矛盾)",
      _d9.lock_path() == os.path.join(_compat.dsh_home(), "task-board", "ledger-v2.lock") == _lp9,
      "%s | %s" % (_d9.lock_path(), _compat.dsh_home()))

# 18.2 审计侧: 探针不可用时不得给出"可修复:删除"的建议(一键就会删掉活实例的账本锁),
#      但也不能默默消失 —— 要说"无法判定", 用户才知道要自己确认。
_dsh9 = os.path.join(_tmp, "dsh_tree9")
os.makedirs(os.path.join(_dsh9, ".git"), exist_ok=True)
os.makedirs(os.path.join(_dsh9, "apps", "cli", "lib"), exist_ok=True)
open(os.path.join(_dsh9, "apps", "cli", "lib", "bin.js"), "w").write("//x\n")
open(_lp9, "w").close()
procman.find_process_by_port = lambda *a, **k: None
procman.node_host_running = lambda: False
procman._probe_cache = {"at": time.time(), "ok": True}
_r9a = _compat.audit(_dsh9, lambda _t: None, include_dump=False)
procman._probe_cache = {"at": time.time(), "ok": False}
_r9b = _compat.audit(_dsh9, lambda _t: None, include_dump=False)
procman._probe_cache = _pc9
_txt9b = "\n".join(x["text"] for x in _r9b["items"])
check("审计: 探针不可用时锁不得报成\"可修复:删除\", 要说明无法判定并让人工确认",
      not any(f["kind"] == "stale_lock" for f in _r9b["fixables"])
      and "无法判定" in _txt9b, _txt9b[:220])
check("对照: 确认没在跑时照旧给出可删除的残留锁项(修法没把正常路径锁死)",
      any(f["kind"] == "stale_lock" for f in _r9a["fixables"])
      and "可修复:删除" in "\n".join(x["text"] for x in _r9a["items"]),
      "\n".join(x["text"] for x in _r9a["items"])[:200])

# 18.3 修复侧: 弹窗到点修复之间 DSH 可能已经被启动, 探针也可能失效, 所以删前再确认一次。
_lock9 = os.path.join(_tmp, "live_lock9")
open(_lock9, "w").close()
_log9 = []
_real_audit9, _act9 = _compat.audit, procman.dsh_activity
_compat.audit = lambda *a, **k: {"items": [], "version": "",
                                 "fixables": [{"kind": "stale_lock", "path": _lock9}]}
for _state9 in (True, None, False):
    procman.dsh_activity = lambda _p, _s=_state9: _s
    _n9 = _compat.repair(_dsh9, {"fixables": [{"kind": "stale_lock", "path": _lock9}]},
                         lambda t: _log9.append(t))
    _log9.append("count=%d|锁仍在=%s" % (_n9, os.path.exists(_lock9)))
_compat.audit, procman.dsh_activity = _real_audit9, _act9
check("修复不得删活实例的锁, 探针不可用时同样拒删, 并把原因写进日志",
      _log9.count("count=0|锁仍在=True") == 2
      and any("仍在运行" in t for t in _log9) and any("无法确认" in t for t in _log9),
      str(_log9[:6]))
check("对照: 确认 DSH 已停止时残留锁照旧删除并计数(不是把所有删除都堵死)",
      _log9.count("count=1|锁仍在=False") == 1 and not os.path.exists(_lock9),
      str(_log9[-3:]))
if _old_home_env9 is None:
    os.environ.pop("DSH_HOME", None)
else:
    os.environ["DSH_HOME"] = _old_home_env9


# --- 19) 第十轮: 插件扫描里的静默跳过(package.json 读不动 ⇒ 插件"不存在") -------
# 19.1 面板的 🧩 按钮走 audit_plugins: 一个被截断/带 BOM/权限不对的 package.json 以前
#      直接 continue ⇒ 该插件从列表里**消失**, 用户只会看到 DSH 启动时它加载失败。
_p19 = _prof
_dsh19 = _dsh9
os.makedirs(os.path.join(_p19, "node_modules", "good-plugin"), exist_ok=True)
os.makedirs(os.path.join(_p19, "node_modules", "broken-plugin"), exist_ok=True)
with open(os.path.join(_p19, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "profile-web", "version": "1.0.0",
               "dependencies": {"good-plugin": "^1.0.0", "broken-plugin": "^1.0.0"}}, fh)
with open(os.path.join(_p19, "node_modules", "good-plugin", "package.json"), "w",
          encoding="utf-8") as fh:
    json.dump({"name": "good-plugin", "version": "1.0.0"}, fh)
_broken_pj19 = os.path.join(_p19, "node_modules", "broken-plugin", "package.json")
with open(_broken_pj19, "w", encoding="utf-8") as fh:
    fh.write('{"name": "broken-plugin", "version": "1.0.0"')      # 截断(写盘被中断)
_rows19 = {r["name"]: r for r in _compat.audit_plugins("web", _dsh19)}
check("审计必须把 package.json 读不动的已声明插件列成 error 行(旧版整个插件从列表消失)",
      "broken-plugin" in _rows19
      and any("package.json 读不动" in e for e in _rows19.get("broken-plugin", {}).get("errors", [])),
      str(sorted(_rows19)))
check("对照: 正常插件不得被牵连(good-plugin 仍无 error)",
      "good-plugin" in _rows19 and not _rows19["good-plugin"]["errors"],
      str(_rows19.get("good-plugin")))

# 19.2 .dsh-market/state.json 读不动时, 哪些插件被停用整项失去依据: 以前 read_json
#      返回 {}, 与没有被停用的情况同形 ⇒ 被市场停用的插件一律显示成已启用。
os.makedirs(os.path.join(_p19, ".dsh-market"), exist_ok=True)
with open(os.path.join(_p19, ".dsh-market", "state.json"), "w", encoding="utf-8") as fh:
    fh.write("not json at all\n")
_bad19 = {r["name"]: r for r in _compat.audit_plugins("web", _dsh19)}
with open(os.path.join(_p19, ".dsh-market", "state.json"), "w", encoding="utf-8") as fh:
    json.dump({"disabled": ["good-plugin"]}, fh)
_ok19 = {r["name"]: r for r in _compat.audit_plugins("web", _dsh19)}
check("市场停用记录读不动必须单独成行说明(不能当成没有被停用)",
      ".dsh-market/state.json" in _bad19
      and any("未能核对" in e for e in _bad19.get(".dsh-market/state.json", {}).get("errors", [])),
      str(sorted(_bad19)))
check("对照: state.json 正常时停用状态照旧反映, 且不产生未能核对行",
      ".dsh-market/state.json" not in _ok19
      and _ok19.get("good-plugin", {}).get("disabled_by_market") is True, str(sorted(_ok19)))

# 19.3 plugin_check(C# 智能检测的同名实现, 目前未接线但语义必须一致): 计数与列表都要
#      反映没扫成, 而不是把坏插件当成不存在。
_log19 = []
_res_bad19 = _compat.plugin_check(_dsh19, _log19.append)
with open(_broken_pj19, "w", encoding="utf-8") as fh:
    json.dump({"name": "broken-plugin", "version": "1.0.0"}, fh)
_res_ok19 = _compat.plugin_check(_dsh19, _log19.append)
with open(_broken_pj19, "w", encoding="utf-8") as fh:
    fh.write('{"name": "broken-plugin", "version": "1.0.0"')
with open(os.path.join(_p19, ".dsh-market", "state.json"), "w", encoding="utf-8") as fh:
    fh.write("{oops\n")
_res_ms19 = _compat.plugin_check(_dsh19, _log19.append)
with open(os.path.join(_p19, ".dsh-market", "state.json"), "w", encoding="utf-8") as fh:
    json.dump({"disabled": []}, fh)
check("检测: 读不动的插件目录要列出来并从计数里排除(修好后计数应 +1)",
      "broken-plugin" in _res_bad19.get("unreadable", [])
      and _res_ok19["count"] == _res_bad19["count"] + 1
      and any("未能核对" in t for t in _log19),
      "bad=%s ok=%s" % (_res_bad19["count"], _res_ok19["count"]))
check("检测: state.json 读不动必须报出来(market_state_unreadable + 列表里说明)",
      _res_ms19.get("market_state_unreadable") is True
      and any("state.json" in str(x["note"]) for x in _res_ms19["items"]),
      str(_res_ms19["items"][:3]))

# 19.4 本轮自己踩到的坑, 钉成断言: read_json(path, None) 的兜底是
#      `default if default is not None else {}`, 传 None 等于传默认 ⇒ 失败也给 {}。
#      想区分"文件是空的"与"文件读不动"必须用 read_json_or_none, 否则又是假绿。
_trap19 = os.path.join(_tmp, "trap19.json")
with open(_trap19, "w", encoding="utf-8") as fh:
    fh.write("{broken")
_empty19 = os.path.join(_tmp, "empty19.json")
with open(_empty19, "w", encoding="utf-8") as fh:
    fh.write("{}")
check("read_json(p, None) 读不动时仍返回 {}(传 None 不等于要 None), 必须用 read_json_or_none",
      _compat.read_json(_trap19, None) == {}
      and _compat.read_json_or_none(_trap19) is None
      and _compat.read_json_or_none(_empty19) == {}
      and _compat.read_json_or_none(os.path.join(_tmp, "nope19.json")) is None,
      str((_compat.read_json(_trap19, None), _compat.read_json_or_none(_trap19),
          _compat.read_json_or_none(_empty19))))



# --- 20) 第十一轮: 显存预算的三态 / offValue 未计入 / cudart 并入 / pnpm 的 PATH --
# 20.1 cudart 包与主包一样带一层归档根目录(cudart-llama-bNNNN-bin-…/)。以前 copytree 把
#      整棵根目录搬进安装目录 ⇒ .so 与 llama-server 不同目录(rpath=$ORIGIN)而日志写"已并入"。
_croot20 = "cudart-llama-b12114-bin-ubuntu-cuda-13.4-x64"
_cdir20 = os.path.join(_tmp, "cudart_cdir20")
_src20 = os.path.join(_tmp, "llama_dir20")
os.makedirs(os.path.join(_cdir20, _croot20))
os.makedirs(_src20)
with open(os.path.join(_src20, "llama-server"), "w", encoding="utf-8") as fh:
    fh.write("#!/bin/sh\n")
for _nm20 in ("libcublasLt.so.13", "libcublas.so.13"):
    with open(os.path.join(_cdir20, _croot20, _nm20), "w", encoding="utf-8") as fh:
        fh.write("x")
_n20, _note20 = toolchain.merge_cudart_tree(_cdir20, _src20)
check("cudart 并入必须剥掉归档根目录: .so 要与 llama-server 同目录且不留 cudart-* 子目录",
      _n20 == 2
      and all(os.path.isfile(os.path.join(_src20, f))
              for f in ("libcublasLt.so.13", "libcublas.so.13"))
      and not any(d.startswith("cudart-") for d in os.listdir(_src20)),
      str(sorted(os.listdir(_src20))))
check("确有 .so 同目录时才说\"已并入\"(并带上数量供核对)",
      "已并入" in _note20 and "2 个 .so" in _note20, _note20)
_cdir20b = os.path.join(_tmp, "cudart_empty20")
_src20b = os.path.join(_tmp, "llama_dir20b")
os.makedirs(_cdir20b)
os.makedirs(_src20b)
_n20b, _note20b = toolchain.merge_cudart_tree(_cdir20b, _src20b)
check("并入后同目录没有 .so 时必须改成警告, 不得照报已并入",
      _n20b == 0 and "⚠" in _note20b and "已并入" not in _note20b, _note20b)

# 20.2 显存探针读不到时 total_vram=0, 与"0 显存的显卡"同形: 旧版据此报"在可用范围内",
#      用户点启动然后 bad allocation。CPU-only / i915(无 mem_info_vram_*) / nvidia-smi
#      挂掉都会走到这里。C# 侧本就有第三态, Linux 移植时丢了。(整段预算此前 0 断言)
_defs20 = [
    {"flag": "cache-type-k", "type": "Combo", "role": "cache_type_k", "default": "f16"},
    {"flag": "cache-type-v", "type": "Combo", "role": "cache_type_v", "default": "f16"},
    {"flag": "ctx-size", "type": "Combo", "role": "ctx_size", "default": "4096"},
    {"flag": "n-gpu-layers", "type": "Combo", "role": "ngl", "default": ""},
    {"flag": "ubatch-size", "type": "Combo", "role": "ubatch_size", "default": "512"},
    {"flag": "flash-attn", "type": "Combo", "role": "flash_attn", "offValue": "off",
     "default": "on"},
]
_model20 = os.path.join(_tmp, "model20.gguf")
with open(_model20, "w", encoding="utf-8") as fh:
    fh.write("x")
_real_arch20, _real_shards20 = cmdline.read_gguf_arch, cmdline.gguf_shard_bytes
cmdline.read_gguf_arch = lambda _p: {
    "ok": True, "layers": 64, "kv_heads": 8, "head_dim": 128, "head_count": 40,
    "embed": 5120, "context_len": 8192, "architecture": "qwen35", "sliding_window": 0,
    "full_attention_interval": 1, "nextn_predict_layers": 0, "expert_count": 0,
    "ssm_inner_size": 0, "ssm_state_size": 0, "ssm_conv_kernel": 0, "vocab_size": 151936}
cmdline.gguf_shard_bytes = lambda _p: 20 * 1024 ** 3
_prof20 = {"ModelPath": _model20, "NoMmprojOffload": True,
           "ValueParams": {"cache-type-k": {"Enabled": True, "Value": "q8_0"},
                           "cache-type-v": {"Enabled": True, "Value": "q4_0"},
                           "ctx-size": {"Enabled": True, "Value": "32768"},
                           "n-gpu-layers": {"Enabled": True, "Value": "-1"},
                           "ubatch-size": {"Enabled": True, "Value": "512"},
                           "flash-attn": {"Enabled": False, "Value": "on"}}}
_GIB20 = 1024 ** 3
_est_nodata = cmdline.estimate_vram_needed(_prof20, _defs20,
                                           lambda: {"vram_total": 0, "vram_used": 0})
_est_roomy = cmdline.estimate_vram_needed(_prof20, _defs20,
                                          lambda: {"vram_total": 64 * _GIB20, "vram_used": _GIB20})
_est_tight = cmdline.estimate_vram_needed(_prof20, _defs20,
                                          lambda: {"vram_total": 8 * _GIB20, "vram_used": 7 * _GIB20})
check("显存探针无数据时不得断言\"装得下\": fits 必须是 None 且 detail 说未取到",
      _est_nodata is not None and _est_nodata.get("fits") is None
      and _est_nodata.get("vram_known") is False and "未取到" in _est_nodata["detail"],
      str({k: _est_nodata.get(k) for k in ("fits", "vram_known")} if _est_nodata else None))
check("对照: 有显存数据时 fits 仍是布尔(宽裕 True / 紧张 False)",
      isinstance(_est_roomy["fits"], bool) and _est_roomy["fits"] is True
      and _est_tight["fits"] is False, str((_est_roomy["fits"], _est_tight["fits"])))

# 20.3 Flash Attention 取消勾选时命令行是 --flash-attn off(build_cmd 写 offValue), 但预算用
#      raw_value 看到的是 "" ⇒ 仍按 cache-type-v 的量化计价, 而实际 V 缓存回退 f16。
_ps20 = cmdline.ParamState(_prof20, _defs20)
check("raw_value 看不到 offValue 而 eff_value 看得到(与 build_cmd 实际生效值一致)",
      _ps20.raw_value("flash-attn") == "" and _ps20.eff_value("flash-attn") == "off",
      str((_ps20.raw_value("flash-attn"), _ps20.eff_value("flash-attn"))))
_prof20_on = json.loads(json.dumps(_prof20))
_prof20_on["ValueParams"]["flash-attn"] = {"Enabled": True, "Value": "on"}
_est_fa_off = cmdline.estimate_vram_needed(_prof20, _defs20,
                                           lambda: {"vram_total": 64 * _GIB20, "vram_used": 0})
_est_fa_on = cmdline.estimate_vram_needed(_prof20_on, _defs20,
                                          lambda: {"vram_total": 64 * _GIB20, "vram_used": 0})
check("FA 关闭必须把 V 按 f16 计价: KV 明显变大且 detail 给出说明",
      _est_fa_off["kv_bytes"] > _est_fa_on["kv_bytes"] * 1.5
      and "FA 关闭" in _est_fa_off["detail"] and "FA 关闭" not in _est_fa_on["detail"],
      "off=%.2f GiB on=%.2f GiB" % (_est_fa_off["kv_bytes"] / _GIB20,
                                    _est_fa_on["kv_bytes"] / _GIB20))
cmdline.read_gguf_arch, cmdline.gguf_shard_bytes = _real_arch20, _real_shards20
# 20.4 pnpm: node 一侧认 ~/.local/bin, pnpm 一侧只认 PATH —— 而两条安装路线都把 pnpm 装进
#      ~/.local/bin, 项目里也从没把它加进 PATH。GNOME 自启/systemd-user/sudo 下就是
#      "明明装好了却报未安装", 一键安装反复点也不收敛。
_real_lbin, _real_which20 = nodetool.LOCAL_BIN, procman.which
_lbin20 = os.path.join(_tmp, "localbin20")
os.makedirs(_lbin20)
_pnpm20 = os.path.join(_lbin20, "pnpm")
with open(_pnpm20, "w", encoding="utf-8") as fh:
    fh.write("#!/bin/sh\necho 9.9.9\n")
os.chmod(_pnpm20, 0o755)
procman.which = lambda name: None               # PATH 里没有 pnpm
nodetool.LOCAL_BIN = _lbin20
_p20 = nodetool._pnpm_path()
procman.which = _real_which20
check("pnpm 装在 ~/.local/bin 且 PATH 不含它时必须能找到(否则装好了也报未安装)",
      _p20 == _pnpm20, str(_p20))
nodetool.LOCAL_BIN = _real_lbin

#      超时/空输出两族: corepack 的 subprocess.run 超时(首次运行要联网)以前 r=None,
#      紧接着 r.stderr 抛 AttributeError ⇒ 整个一键安装以 'NoneType' object has no
#      attribute 'stderr' 收场; corepack "返回 0" 但 shim 还没取到包时, 以前只看 path
#      就报 pnpm 就绪, 失败被推到后面的 DSH 安装里。
_real_ppath = nodetool._pnpm_path
_real_detect20, _real_v24_20 = nodetool.detect, nodetool.latest_v24
_real_run20 = nodetool.subprocess.run
_LOG20 = []
_fake_pnpm20 = [None]
_drop20 = [None]                            # corepack 落下哪个 shim(哑 shim / 正常 shim)
_shim20 = os.path.join(_lbin20, "pnpm-silent")
with open(_shim20, "w", encoding="utf-8") as fh:
    fh.write("#!/bin/sh\nexit 0\n")          # corepack shim 取不到包: 退出码 0、零输出
os.chmod(_shim20, 0o755)


def _detect20(force=False):
    return {"node24": {"path": os.path.join(_lbin20, "node"), "version": "v24.9.9"},
            "any_node": {"path": os.path.join(_lbin20, "node"), "version": "v24.9.9"},
            "pnpm": ({"path": _fake_pnpm20[0], "version": None} if _fake_pnpm20[0]
                     else {"path": None, "version": None}),
            "meets": False, "version_unknown": False}


def _run_timeout(cmd, *a, **k):
    raise nodetool.subprocess.TimeoutExpired(cmd=cmd, timeout=120)


nodetool.LOCAL_BIN = _lbin20
nodetool._pnpm_path = lambda: None            # 两条路线都没能让 pnpm 出现
nodetool.detect = _detect20
nodetool.latest_v24 = lambda: ("https://nodejs.org/dist", "v24.9.9")
nodetool.subprocess.run = _run_timeout
_ok20, _msg20 = nodetool.install_node_env(_LOG20.append)
check("corepack 超时不得让任务以 AttributeError 收场(要看得出 node 已装好、超时在哪)",
      _ok20 is False and "NoneType" not in (_msg20 or "")
      and any("corepack enable 超时" in t for t in _LOG20), str((_ok20, _msg20, _LOG20[:3])))


def _run_ok(cmd, *a, **k):
    cmd_s = " ".join(str(x) for x in cmd)
    if "corepack" in cmd_s:
        _fake_pnpm20[0] = _drop20[0]         # corepack 落下什么 shim 由对照决定
        return types.SimpleNamespace(returncode=0, stdout="", stderr="")
    if "install" in cmd_s:
        return types.SimpleNamespace(returncode=0, stdout="", stderr="")
    return _real_run20(cmd, *a, **k)          # pnpm --version 真跑那个哑 shim


nodetool.subprocess.run = _run_ok
_drop20[0] = _shim20                        # corepack 落下一个 exit 0、零输出的 shim
_ok20b, _msg20b = nodetool.install_node_env(_LOG20.append)
check("pnpm 文件在但 --version 无输出时不得报就绪(corepack 首次运行要联网取包)",
      _ok20b is False and "无输出" in (_msg20b or ""), str((_ok20b, _msg20b)))
_drop20[0] = _pnpm20                         # 对照: 能报出版本时必须照常判就绪
_ok20c, _msg20c = nodetool.install_node_env(_LOG20.append)
check("对照: pnpm --version 有输出时仍要判就绪(不得把新校验变成一律失败)",
      _ok20c is True and "9.9.9" in (_msg20c or ""), str((_ok20c, _msg20c)))
nodetool.subprocess.run = _real_run20
nodetool.detect, nodetool.latest_v24 = _real_detect20, _real_v24_20
nodetool._pnpm_path, nodetool.LOCAL_BIN = _real_ppath, _real_lbin


# 20.5 三态要一路走到确认弹窗: core.precheck → need_confirm → app.js。中途任何一处
#      bool(...) 都会把"没读到"变成断言(旧版 bool(None)=False ⇒ 标题"显存不足"、按钮 danger)。
import schema as _schema20
_ldir20 = os.path.join(_tmp, "llama20_dir")
os.makedirs(_ldir20)
open(os.path.join(_ldir20, "llama-server"), "w", encoding="utf-8").write("#!/bin/sh\n")
os.chmod(os.path.join(_ldir20, "llama-server"), 0o755)
_prof20b = dict(_prof20, LlamaDir=_ldir20)
_prof20b["ValueParams"] = dict(_prof20["ValueParams"], **{"port": {"Enabled": True, "Value": "34567"}})
cmdline.read_gguf_arch = lambda _p: {
    "ok": True, "layers": 64, "kv_heads": 8, "head_dim": 128, "head_count": 40,
    "embed": 5120, "context_len": 8192, "architecture": "qwen35", "sliding_window": 0,
    "full_attention_interval": 1, "nextn_predict_layers": 0, "expert_count": 0,
    "ssm_inner_size": 0, "ssm_state_size": 0, "ssm_conv_kernel": 0, "vocab_size": 151936}
cmdline.gguf_shard_bytes = lambda _p: 20 * 1024 ** 3
_run20 = core.LlamaRunner(_Silent(), {"defs": _schema20.load()["defs"]})
_qg20 = monitor.query_gpu
_seen20 = {}
for _lab20, _q20 in (("nodata", lambda: {"vram_total": 0, "vram_used": 0}),
                     ("roomy", lambda: {"vram_total": 64 * _GIB20, "vram_used": _GIB20}),
                     ("tight", lambda: {"vram_total": 8 * _GIB20, "vram_used": 7 * _GIB20})):
    monitor.query_gpu = _q20
    try:
        _seen20[_lab20] = _run20.precheck(_prof20b)
    finally:
        monitor.query_gpu = _qg20
check("确认链必须把\"探针无显存数据\"原样带到前端(vram_fits=None, 不得抹成 True/False)",
      _seen20["nodata"].get("kind") == "confirm"
      and "vram_fits" in _seen20["nodata"] and _seen20["nodata"]["vram_fits"] is None
      and "未取到" in _seen20["nodata"]["vram"],
      str({k: _seen20[k].get("vram_fits", "<无键>") for k in sorted(_seen20)}))
check("对照: 有显存数据时确认链仍给布尔(宽裕 True / 超出 False)",
      _seen20["roomy"]["vram_fits"] is True and _seen20["tight"]["vram_fits"] is False,
      str((_seen20["roomy"]["vram_fits"], _seen20["tight"]["vram_fits"])))
cmdline.read_gguf_arch, cmdline.gguf_shard_bytes = _real_arch20, _real_shards20

# 20.6 启动 DSH 时 exec 的是裸命令名(node / pnpm / npx): 一键安装把它们链进 ~/.local/bin,
#      而启动器进程(自启、systemd-user、sudo)的 PATH 常常不含它 ⇒ execvp 报"找不到命令",
#      面板上与"根本没装"同形。HOME 临时指向自检目录, 不碰用户真实的 ~/.local/bin。
_real_which20b, _real_home20 = procman.which, os.environ.get("HOME")
_home20 = os.path.join(_tmp, "home20")
_lbin_real20 = os.path.join(_home20, ".local", "bin")
os.makedirs(_lbin_real20)
_node20 = os.path.join(_lbin_real20, "node")
open(_node20, "w", encoding="utf-8").write("#!/bin/sh\necho v24.9.9\n")
os.chmod(_node20, 0o755)
os.environ["HOME"] = _home20
try:
    procman.which = lambda name: None           # PATH 里没有 node(自启/systemd/sudo 常见)
    _abs_ok20 = core._abs_exe("node")
    _abs_none20 = core._abs_exe("no-such-exe-r11-zzz")
    check("要 exec 的命令必须能在 PATH 之外解析到 ~/.local/bin(否则装了也报找不到命令)",
          _abs_ok20 == _node20 and _abs_none20 is None, str((_abs_ok20, _abs_none20)))
    _sysbin20 = os.path.join(_tmp, "sysbin20")
    os.makedirs(_sysbin20, exist_ok=True)
    _node_sys20 = os.path.join(_sysbin20, "node")
    open(_node_sys20, "w", encoding="utf-8").write("#!/bin/sh\necho v24.9.9\n")
    os.chmod(_node_sys20, 0o755)
    procman.which = lambda name: _node_sys20 if name == "node" else None
    check("对照: PATH 里有结果时必须优先用它(不得把解析变成硬编码 ~/.local/bin)",
          core._abs_exe("node") == _node_sys20
          and core._abs_exe("no-such-exe-r11-zzz") is None, str(core._abs_exe("node")))
finally:
    procman.which = _real_which20b
    os.environ["HOME"] = _real_home20


# --- 21) 第十二轮: DSH 目录看不到时不得"判死" ------------------------------------
# 21.1 is_dsh_package_dead 的三态: 面板没填 DSH 目录(或填的不是 DSH 源码树)时, 依据只有
#      "我在哪儿都没找到这个包", 而那个"哪儿"一个都没看成。旧版一律 return True ⇒
#      插件面板每个插件一行 error"死依赖", 升级预检说"最新版仍声明已删除的依赖",
#      升级流程还会把插件 package.json 里的 peer 声明删掉。
_t21dsh = os.path.join(_tmp, "dsh_tree21")
os.makedirs(os.path.join(_t21dsh, "apps", "cli"))
with open(os.path.join(_t21dsh, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "@deepseek-ai/dsh", "version": "1.0.0"}, fh)
with open(os.path.join(_t21dsh, "apps", "cli", "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "@deepseek-ai/dsh-cli", "version": "1.0.0"}, fh)
check("看不到 DSH 安装时必须返回 None(无法判定), 不得返回 True 判死",
      _compat.is_dsh_package_dead("@deepseek-ai/dsh-anything", "", _prof) is None
      and _compat.is_dsh_package_dead("@deepseek-ai/dsh-anything", _dsh9, _prof) is None,
      str((_compat.is_dsh_package_dead("@deepseek-ai/dsh-anything", "", _prof),
           _compat.is_dsh_package_dead("@deepseek-ai/dsh-anything", _dsh9, _prof))))
check("对照: 确实是 DSH 源码树时判定照旧(没 shipped 的判死, shipped 的判活)",
      _compat.is_dsh_package_dead("@deepseek-ai/dsh-gone", _t21dsh, _prof) is True
      and _compat.is_dsh_package_dead("@deepseek-ai/dsh", _t21dsh, _prof) is False,
      str((_compat.is_dsh_package_dead("@deepseek-ai/dsh-gone", _t21dsh, _prof),
           _compat.is_dsh_package_dead("@deepseek-ai/dsh", _t21dsh, _prof))))

# 21.2 审计行: 未判定要单列 peer_unknown, 不能塞进 dead_peers
with open(os.path.join(_prof, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "profile-web", "version": "1.0.0",
               "dependencies": {"good-plugin": "^1.0.0", "broken-plugin": "^1.0.0",
                                "peer-plugin": "^1.0.0"}}, fh)
os.makedirs(os.path.join(_prof, "node_modules", "peer-plugin"), exist_ok=True)
_peer_pj21 = os.path.join(_prof, "node_modules", "peer-plugin", "package.json")
with open(_peer_pj21, "w", encoding="utf-8") as fh:
    json.dump({"name": "peer-plugin", "version": "1.0.0",
               "peerDependencies": {"@deepseek-ai/dsh-gone": ">=1.0.0"}}, fh)
_rows21a = {r["name"]: r for r in _compat.audit_plugins("web", "")}
_rows21b = {r["name"]: r for r in _compat.audit_plugins("web", _t21dsh)}
check("DSH 目录未指明时该 peer 只能记为\"未判定\", 不得进 dead_peers",
      "@deepseek-ai/dsh-gone" in _rows21a["peer-plugin"]["peer_unknown"]
      and not _rows21a["peer-plugin"]["dead_peers"],
      str({k: _rows21a["peer-plugin"][k] for k in ("peer_unknown", "dead_peers")}
          if "peer-plugin" in _rows21a else sorted(_rows21a)))
check("对照: 指明且确为源码树时照旧判死(不得把新三态变成一律不判)",
      "@deepseek-ai/dsh-gone" in _rows21b["peer-plugin"]["dead_peers"]
      and not _rows21b["peer-plugin"]["peer_unknown"],
      str({k: _rows21b["peer-plugin"][k] for k in ("peer_unknown", "dead_peers")}
          if "peer-plugin" in _rows21b else sorted(_rows21b)))

# 21.3 升级流程里"清理死 peer"会改写插件的 package.json —— 未判定时必须不动用户的清单
_real_reg21, _real_add21 = _compat._registry_query, _compat._pnpm_add
_compat._registry_query = lambda name: ("https://registry.npmjs.org", "9.9.9",
                                        {"peerDependencies": {"@deepseek-ai/dsh-gone": ">=1.0.0"}})
_compat._pnpm_add = lambda base, name, spec: (True, "ok")
_log21 = []
# _dsh9 是"目录存在但不是 DSH 源码树"(没有 package.json) —— 旧版据此把全部 peer 判死
_ok21a, _msg21a = _compat._upgrade_plugin_locked("web", "peer-plugin", _dsh9, job_log=_log21.append)
_untouched21 = json.load(open(_peer_pj21, encoding="utf-8"))
_ok21b, _msg21b = _compat._upgrade_plugin_locked("web", "peer-plugin", _t21dsh, job_log=_log21.append)
_pruned21 = json.load(open(_peer_pj21, encoding="utf-8"))
_compat._registry_query, _compat._pnpm_add = _real_reg21, _real_add21
with open(_peer_pj21, "w", encoding="utf-8") as fh:
    json.dump({"name": "peer-plugin", "version": "1.0.0",
               "peerDependencies": {"@deepseek-ai/dsh-gone": ">=1.0.0"}}, fh)
check("DSH 目录看不到时升级不得删插件的 peer 依赖声明, 且要把\"未判定\"说出来",
      "@deepseek-ai/dsh-gone" in (_untouched21.get("peerDependencies") or {})
      and any("无法判定" in t for t in _log21),
      str({k: _untouched21.get(k) for k in ("peerDependencies",)} if _ok21a else (_ok21a, _msg21a)))
check("对照: 确认已删除的依赖照旧清理(不得把三态变成永远不清理)",
      "@deepseek-ai/dsh-gone" not in (_pruned21.get("peerDependencies") or {}),
      str(_pruned21.get("peerDependencies")))

# 21.4 DSH 目录为空时旧写法兜底成**相对**目录 "deepseek-harness": 模式判定对着幽灵路径做,
#      Popen 的 cwd 也用它 ⇒ "[Errno 2] No such file or directory: 'deepseek-harness'",
#      与"用户把目录写错了"同形。现在改成已知位置扫描 + 启动前明确拒绝。
_real_home21 = os.environ.get("HOME")
_home21 = os.path.join(_tmp, "home21_nodsh")
os.makedirs(_home21)
os.environ["HOME"] = _home21
try:
    _dr21 = core.DshRunner(_Silent(), {"defs": []})
    _dr21._spawn = lambda *a, **k: False           # 对照里也不允许真的拉起进程
    _d21 = _dr21.dsh_dir_of({})
    _ok21c, _msg21c = _dr21._start_inner({"DshDir": ""})
    _ok21d, _msg21d = _dr21._start_inner({"DshDir": _t21dsh})
finally:
    os.environ["HOME"] = _real_home21
check("DSH 目录没填且已知位置扫不到时, 必须直接说明缺什么(不是 Popen 的 Errno 2)",
      _d21 == "" and _ok21c is False and "未指定有效的 DSH 目录" in (_msg21c or "")
      and "Errno 2" not in (_msg21c or ""), str((_d21, _ok21c, _msg21c)))
check("对照: 指明有效目录时不得被这道新守卫拦住",
      "未指定有效" not in (_msg21d or ""), str((_ok21d, _msg21d)))


# --- 22) 第十三轮: 数字算错 / 缺证据却下结论 --------------------------------------
# 22.1 磁盘 used 把 root 保留块算成"已用"(f_bavail 是"非 root 可用", f_bfree 才是"空闲"):
#      ext4 默认保留 5%, 2T 盘白多约 100G, 进度条提前进红区, 且与 df/文件管理器对不上。
_real_statvfs22 = monitor.os.statvfs
_blk22 = 1024
_fake_st22 = types.SimpleNamespace(f_blocks=1000, f_bfree=300, f_bavail=250, f_frsize=_blk22)
monitor.os.statvfs = lambda _p: _fake_st22
_rows22 = monitor._disk_statvfs()
monitor.os.statvfs = _real_statvfs22
check("磁盘 used 必须是 blocks-bfree、pct 必须是 used/(used+avail)(与 df 同口径)",
      _rows22 and _rows22[0]["used"] == 700 * _blk22 and _rows22[0]["avail"] == 250 * _blk22
      and abs(_rows22[0]["pct"] - 73.7) < 0.05,
      str(_rows22[:1]) if _rows22 else "无可用挂载点")
check("对照: 真实文件系统上 total 仍是文件系统总大小(不得改成 used+avail 之和)",
      monitor._disk_statvfs()[0]["total"] > monitor._disk_statvfs()[0]["used"],
      str(monitor._disk_statvfs()[0]))

# 22.2 每挂载点的 I/O 用双向 startswith 匹配 diskstats: 同一块盘挂两个分区(/ 与 /data)时,
#      两行都匹配到排在前面的整盘名 ⇒ 表头(逐行相加)把同一块盘的读写数两遍。
check("分区名→整盘名的规则: nvme/mmcblk 的 pN 与 sd 系的尾数都要对",
      [monitor._parent_disk(n) for n in ("nvme0n1p2", "mmcblk0p1", "sda2", "xvda1")]
      == ["nvme0n1", "mmcblk0", "sda", "xvda"]
      and [monitor._parent_disk(n) for n in ("sda", "nvme0n1", "md0", "loop0")]
      == ["sda", "nvme0n1", "md0", "loop0"],
      str({n: monitor._parent_disk(n) for n in ("nvme0n1p2", "sda2", "md0", "loop0")}))
_real_rows22, _real_io22 = monitor._disk_rows_cached, monitor._disk_io_rates
_two = [{"dev": "nvme0n1p1", "mount": "/", "total": 1, "used": 1, "avail": 1, "pct": 50.0},
        {"dev": "nvme0n1p2", "mount": "/data", "total": 1, "used": 1, "avail": 1, "pct": 50.0}]
monitor._disk_rows_cached = lambda: [dict(d) for d in _two]
monitor._disk_io_rates = lambda: {"nvme0n1": (100.0, 50.0), "nvme0n1p1": (30.0, 10.0)}
monitor._sys_cache.update(t=0.0, v=None)
_s22 = monitor.sample_system()
_sum22 = round(sum(d["read_mb"] for d in _s22["disks"]), 1)
monitor._disk_rows_cached = lambda: [{"dev": "sdb1", "mount": "/x", "total": 1, "used": 1,
                                      "avail": 1, "pct": 50.0}]
monitor._disk_io_rates = lambda: {"sdb": (12.0, 3.0)}
monitor._sys_cache.update(t=0.0, v=None)
_s22b = monitor.sample_system()
monitor._disk_rows_cached, monitor._disk_io_rates = _real_rows22, _real_io22
monitor._sys_cache.update(t=0.0, v=None)
check("同盘两个挂载点不得各自显示整盘速率(表头逐行相加会翻倍)",
      _s22["disks"][0]["read_mb"] == 30.0 and _s22["disks"][0]["io_scope"] == "part"
      and _s22["disks"][1]["read_mb"] == 0.0 and _sum22 == 30.0,
      "表头读=%.1f 行=%s" % (_sum22, [(d["dev"], d["read_mb"], d["io_scope"]) for d in _s22["disks"]]))
check("对照: 只有一个挂载点且没有分区级计数时, 仍要退回整盘速率(不得变成一律 0)",
      _s22b["disks"][0]["read_mb"] == 12.0 and _s22b["disks"][0]["io_scope"] == "disk",
      str([(d["dev"], d["read_mb"], d["io_scope"]) for d in _s22b["disks"]]))

# 22.3 分片模型缺片: gguf_shard_paths 只列**存在**的分片, 于是"每片都读通"也可能是残缺模型
#      —— 权重按已有分片算(偏小), 而 llama-server 加载时会直接报缺片。
def _stub_gguf(path):
    with open(path, "wb") as fh:
        fh.write(b"GGUF" + struct.pack("<I", 3) + struct.pack("<Q", 0) + struct.pack("<Q", 0))


_gdir22 = os.path.join(_tmp, "shards22")
os.makedirs(_gdir22)
_g122 = os.path.join(_gdir22, "m-00001-of-00003.gguf")
_g322 = os.path.join(_gdir22, "m-00003-of-00003.gguf")
_stub_gguf(_g122)
_stub_gguf(_g322)
check("缺片必须按文件名声明的 -of-NNNNN 单独算出来(枚举只给存在的分片)",
      cmdline.gguf_shard_missing(_g122) == 1 and len(cmdline.gguf_shard_paths(_g122)) == 2,
      str((cmdline.gguf_shard_missing(_g122), len(cmdline.gguf_shard_paths(_g122)))))
_ts22 = cmdline.read_gguf_tensor_stats(_g122, 0)
check("缺片时张量表不得报\"完整\"(旧版 shards_ok==shards_total 于是 ok=True)",
      _ts22["missing_shards"] == 1 and _ts22["ok"] is False,
      str({k: _ts22.get(k) for k in ("ok", "partial", "missing_shards")}))
_stub_gguf(os.path.join(_gdir22, "m-00002-of-00003.gguf"))
_ts22c = cmdline.read_gguf_tensor_stats(_g122, 0)
check("对照: 分片齐全时照旧判 ok 且不产生缺失告警",
      _ts22c["missing_shards"] == 0 and _ts22c["ok"] is True,
      str({k: _ts22c.get(k) for k in ("ok", "partial", "missing_shards")}))
_arch22 = cmdline.read_gguf_arch
cmdline.read_gguf_arch = lambda _p: {
    "ok": True, "layers": 8, "kv_heads": 4, "head_dim": 64, "head_count": 32,
    "embed": 2048, "context_len": 4096, "architecture": "qwen35", "sliding_window": 0,
    "full_attention_interval": 1, "nextn_predict_layers": 0, "expert_count": 0,
    "ssm_inner_size": 0, "ssm_state_size": 0, "ssm_conv_kernel": 0, "vocab_size": 1000}
os.remove(os.path.join(_gdir22, "m-00002-of-00003.gguf"))
_e22 = cmdline.estimate_vram_needed(dict(_prof20, ModelPath=_g122), _defs20,
                                    lambda: {"vram_total": 64 * _GIB20, "vram_used": 0})
_stub_gguf(os.path.join(_gdir22, "m-00002-of-00003.gguf"))   # 补齐缺片再跑对照
_e22c = cmdline.estimate_vram_needed(dict(_prof20, ModelPath=_g122), _defs20,
                                     lambda: {"vram_total": 64 * _GIB20, "vram_used": 0})
cmdline.read_gguf_arch = _arch22
check("预算必须把缺片写成显眼警告(而不是按已有分片安静地少算)",
      _e22 and "分片不完整" in _e22["detail"] and "分片不完整" not in _e22c["detail"],
      str([ln for ln in (_e22 or {}).get("detail", "").splitlines()[:2]]))

# 22.4 node 在但 `node -v` 无输出: 81cdb3b 要判"已安装但版本未知", 以前候选里只收有版本的
#      节点 ⇒ version_unknown 恒为 False, 那段跳过重装的守卫是死码, 面板与"没装"同形。
_node_silent22 = os.path.join(_tmp, "node-silent22")
with open(_node_silent22, "w", encoding="utf-8") as fh:
    fh.write("#!/bin/sh\nexit 0\n")
os.chmod(_node_silent22, 0o755)
_node_ok22 = os.path.join(_tmp, "node-ok22")
with open(_node_ok22, "w", encoding="utf-8") as fh:
    fh.write("#!/bin/sh\necho v24.9.9\n")
os.chmod(_node_ok22, 0o755)
_real_cands22 = nodetool._node_candidates
nodetool._node_candidates = lambda: [_node_silent22]
_st22a = nodetool.detect(force=True)
nodetool._node_candidates = lambda: [_node_ok22]
_st22b = nodetool.detect(force=True)
nodetool._node_candidates = _real_cands22
check("exe 在但版本探测不到时必须判\"已安装、版本未知\"(并把这个 exe 报出来)",
      _st22a["version_unknown"] is True and _st22a["node24"]["path"] == _node_silent22
      and _st22a["meets"] is False,
      str({k: _st22a.get(k) for k in ("version_unknown", "meets", "node24")}))
check("对照: node 正常时不得判未知版本",
      _st22b["version_unknown"] is False and _st22b["node24"]["version"] == "v24.9.9",
      str({k: _st22b.get(k) for k in ("version_unknown", "node24")}))
#      守卫必须是活的: 版本未知时一键安装不得再去下载 node(每次重下几十 MB 也修不好它)
_real_v24_22, _real_up22 = nodetool.latest_v24, nodetool.urllib.request.urlopen
_opened22 = []


def _no_net22(*a, **k):
    _opened22.append(a[0] if a else "")
    raise IOError("不该下载")


_real_detect22 = nodetool.detect
nodetool.detect = lambda force=False: dict(_st22a, pnpm={"path": None, "version": None})
nodetool.latest_v24 = lambda: ("https://nodejs.org/dist", "v24.9.9")
nodetool.urllib.request.urlopen = _no_net22
_log22 = []
_ok22, _msg22 = nodetool.install_node_env(_log22.append)
nodetool.urllib.request.urlopen = _real_up22
nodetool.detect, nodetool.latest_v24 = _real_detect22, _real_v24_22
check("版本未知时不得发起下载(81cdb3b 的守卫必须真的生效), 且日志要说明跳过重装",
      not _opened22 and any("跳过重装" in t for t in _log22),
      str((["%s" % u for u in _opened22], [t[:40] for t in _log22[:3]])))

# 22.5 迁回旧目录的额外文件失败时, 消息让用户去 old_dir 找回, 紧接着却 rmtree 删掉它
_old22, _new22 = os.path.join(_tmp, "old22"), os.path.join(_tmp, "new22")
os.makedirs(_old22)
os.makedirs(_new22)
open(os.path.join(_old22, "my-model.gguf"), "w", encoding="utf-8").write("x")
_w22, _keep22 = toolchain._migrate_extras(_old22, _new22)
check("迁回成功时不保留旧目录(不留垃圾)",
      _w22 == "" and _keep22 is False
      and os.path.isfile(os.path.join(_new22, "my-model.gguf")), str((_w22, _keep22)))
_real_move22 = toolchain.shutil.move
shutil.rmtree(_old22, ignore_errors=True)
shutil.rmtree(_new22, ignore_errors=True)
os.makedirs(_old22)
open(os.path.join(_old22, "my-model.gguf"), "w", encoding="utf-8").write("x")
os.makedirs(_new22)
toolchain.shutil.move = lambda s, d: (_ for _ in ()).throw(OSError(28, "No space left on device"))
_w22b, _keep22b = toolchain._migrate_extras(_old22, _new22)
toolchain.shutil.move = _real_move22
check("迁回失败时必须保留旧目录并说清位置(旧版接着 rmtree, 把说要保留的删了)",
      _keep22b is True and "原目录已保留" in _w22b and _old22 in _w22b
      and os.path.isfile(os.path.join(_old22, "my-model.gguf")),
      str((_w22b, _keep22b)))

# 22.6 变体注册要按写入时的列表改: 下载安装要几分钟, 期间用户改的其他变体不能被快照抹掉
_real_pr22, _real_fetch22 = toolchain.parse_repo_input, toolchain.fetch_latest_llama_release
_real_upd22, _real_be22 = toolchain.apply_llama_update, toolchain.resolve_backend
_real_fexe22 = toolchain.find_llama_server_exe
toolchain.parse_repo_input = lambda t: "owner/repo"
toolchain.resolve_backend = lambda p: "vulkan"
toolchain.find_llama_server_exe = lambda d: None
toolchain.fetch_latest_llama_release = lambda repo, backend=None, log=None: {
    "tag": "b9", "build": 9, "asset_name": "a.tar.gz", "repo": "owner/repo"}


def _upd_with_race(dir_, release, job_log=None):
    cur = _prof22.get("LlamaVariants") or []
    _prof22["LlamaVariants"] = cur + [{"Name": "用户期间新增", "Repo": "a/b", "Dir": "/tmp/other"}]
    return True, "装好了"


toolchain.apply_llama_update = _upd_with_race
_prof22 = {"LlamaVariants": [{"Name": "旧变体", "Repo": "o/r", "Dir": "/tmp/old-var"}]}
_ok22d, _msg22d = toolchain.install_variant(_prof22, "https://github.com/owner/repo", "新变体", "/tmp/new-var")
_names22 = sorted(x["Name"] for x in _prof22["LlamaVariants"])
check("安装期间用户新增的变体必须还在(不得用下载前的快照回写)",
      _ok22d is True and _names22 == ["新变体", "旧变体", "用户期间新增"],
      str(_names22))


def _upd_same_name(dir_, release, job_log=None):
    cur = _prof22.get("LlamaVariants") or []
    _prof22["LlamaVariants"] = [x for x in cur if x["Name"] != "新变体"] + \
        [{"Name": "新变体", "Repo": "z/z", "Dir": "/tmp/elsewhere"}]
    return True, "装好了"


toolchain.apply_llama_update = _upd_same_name
_prof22 = {"LlamaVariants": [{"Name": "旧变体", "Repo": "o/r", "Dir": "/tmp/old-var"}]}
_ok22e, _msg22e = toolchain.install_variant(_prof22, "https://github.com/owner/repo",
                                            "新变体", "/tmp/new-var")
toolchain.parse_repo_input, toolchain.fetch_latest_llama_release = _real_pr22, _real_fetch22
toolchain.apply_llama_update, toolchain.resolve_backend = _real_upd22, _real_be22
toolchain.find_llama_server_exe = _real_fexe22
check("下载期间出现同名不同目录的变体时不得覆盖注册, 要说清目录已装好",
      _ok22e is False and "未做注册" in (_msg22e or "")
      and next((x for x in _prof22["LlamaVariants"] if x["Name"] == "新变体"), {})["Dir"] == "/tmp/elsewhere",
      str((_ok22e, _msg22e, _prof22["LlamaVariants"])))

import client
# 22.7 托盘助手传的 --url 是它上次记住的地址: 服务可能已退出/换了顺延端口/重启换了 token,
#      以前直接用它 ⇒ 窗口打开一片空白, 看不出服务不在。
_real_argv, _real_lock, _real_probe = sys.argv, client._acquire_window_lock, client._probe
_real_ens, _real_gtk, _real_pop22 = client.ensure_server, client.run_gtk, client.subprocess.Popen
_seen_gtk = []
sys.argv = ["client.py", "--url", "http://127.0.0.1:9"]
client._acquire_window_lock = lambda: True
client.run_gtk = lambda base: _seen_gtk.append(base)
client.subprocess.Popen = lambda *a, **k: None
client.ensure_server = lambda port: "http://127.0.0.1:8799"
client._probe = lambda base: None                      # --url 那个地址没人应
client.main()
sys.argv = ["client.py", "--url", "http://127.0.0.1:8788"]
client._probe = lambda base: {"ok": True}
client.main()
sys.argv = _real_argv
client._acquire_window_lock, client._probe = _real_lock, _real_probe
client.ensure_server, client.run_gtk = _real_ens, _real_gtk
client.subprocess.Popen = _real_pop22
check("--url 无响应时必须回退到按端口自举/拉起(不是打开空白窗口)",
      _seen_gtk[0] == "http://127.0.0.1:8799", str(_seen_gtk))
check("对照: --url 确实活着时照旧直接用它(不得每次都去拉一个新服务)",
      len(_seen_gtk) == 2 and _seen_gtk[1] == "http://127.0.0.1:8788", str(_seen_gtk))

# 22.8 托盘的"轻量化"复选只在托盘自己点过时改: 网页端开关、窗口关闭置位、服务重启归零
#      都不会回填 ⇒ 菜单勾与真实监控状态相反。
_real_url22 = _tray.urllib.request.urlopen


class _FakeTray22:
    base_url = "http://127.0.0.1:1"
    lightweight = False
    _light_busy_until = 0.0

    def set_lightweight(self, on):
        self.lightweight = bool(on)

    def _post_ui(self, fn, *a):
        fn(*a)


def _mk_st(status):
    class _R:
        def __enter__(self):
            return self

        def __exit__(self, *a):
            return False

        def read(self):
            return json.dumps({"lightweight": status}).encode()
    return lambda *a, **k: _R()


_ft22 = _FakeTray22()
_tray.urllib.request.urlopen = _mk_st(True)
_tray.TrayIcon._sync_lightweight(_ft22)
for _ in range(40):
    if _ft22.lightweight:
        break
    time.sleep(0.05)
_tray.urllib.request.urlopen = lambda *a, **k: (_ for _ in ()).throw(IOError("服务没起"))
_still22 = _ft22.lightweight
_tray.urllib.request.urlopen = _real_url22
check("托盘必须从 /api/status 回填轻量化复选态(网页端/窗口关闭改的也能看见)",
      _still22 is True, str(_ft22.lightweight))
_ft22b = _FakeTray22()
_ft22b.lightweight = True
_tray.urllib.request.urlopen = lambda *a, **k: (_ for _ in ()).throw(IOError("服务没起"))
_tray.TrayIcon._sync_lightweight(_ft22b)
for _ in range(20):
    time.sleep(0.05)
_tray.urllib.request.urlopen = _real_url22
check("对照: 读不到服务时保持现状, 不得当成\"没开\"(勾会自己跳掉)",
      _ft22b.lightweight is True, str(_ft22b.lightweight))


# --- 23) 第十四轮: 监控线程会死 / 轻量化吞掉"有人在看" / 磁盘数字口径 -------------
# 23.1 loop 末尾的 time.sleep(interval): 首拍在赋值**之前**抛异常(读 /proc、端口探测抖动),
#      interval 就未绑定 ⇒ UnboundLocalError 把整条监控线程杀掉(HEAD 实测线程存活=False)。
#      后果: 监控页永远停在最后一帧, 而显存熔断的判定就跑在这个循环里 —— 熔断从此失效且
#      毫无提示。同时同类错误 3s 刷一条会刷爆 error.log。
class _BoomLlama23:
    def __init__(self, kind=RuntimeError):
        self.kind, self.calls = kind, 0

    @property
    def running(self):
        self.calls += 1
        raise self.kind("探进程时炸了")


class _IdleDsh23:
    running = False
    status = "未启动"


class _LogHub23:
    def __init__(self):
        self.lines = []

    def log(self, text):
        self.lines.append(text)


_mon23 = core.Monitor(_LogHub23(), _BoomLlama23(), _IdleDsh23())
_orig_sleep23 = core.time.sleep
core.time.sleep = lambda s: _orig_sleep23(0.02)
_th23 = threading.Thread(target=_mon23.loop, daemon=True)
_th23.start()


def _wait23(cond, secs):
    """按条件等(休眠现在是 5s 一档, 不能按固定 0.6s 猜拍数)。"""
    end = time.time() + secs
    while time.time() < end:
        if cond():
            return True
        _orig_sleep23(0.05)
    return cond()


_ok23a = _wait23(lambda: _mon23.llama.calls >= 3, 8.0)
_alive23 = _th23.is_alive()
_calls23 = _mon23.llama.calls
_lines23 = list(_mon23.hub.lines)
# 换一种异常时, 新行必须补上"上一条同类重复了多少次"
_mon23.llama = _BoomLlama23(ValueError)
_ok23b = _wait23(lambda: len(_mon23.hub.lines) >= 2, 8.0)
core.time.sleep = _orig_sleep23
check("监控循环首拍抛异常后线程必须活着且继续复查(interval 有兜底值; HEAD 会 UnboundLocalError 退出)",
      _alive23 and _ok23a and _calls23 >= 3 and len(_lines23) == 1,
      str((_alive23, _calls23, _lines23)))
check("监控错误日志必须带异常类型名(很多异常 str 是空的)",
      any("RuntimeError:" in t for t in _lines23), str(_lines23))
check("同一错误不得逐拍刷屏; 换错时新行要说明上一条重复了多少次",
      _ok23b and len(_mon23.hub.lines) == 2 and "已重复" in _mon23.hub.lines[1]
      and "ValueError:" in _mon23.hub.lines[1], str(_mon23.hub.lines))

# 23.2 轻量化不能把 monitor_visible 也省掉: 那是监控页每 3s 打点的"有人正看着"。
#      以前 lightweight 一开就走低频分支并完全忽略 visible, 实测 sample_system 一次都不跑
#      ⇒ 浏览器直开面板, 或窗口那次"关轻量化"被 401 拒掉时, 整片图表停在旧帧。
_m23 = core.Monitor(_LogHub23(), None, None)
_cad = {}
for _lw in (True, False):
    for _vis in (True, False):
        _m23.lightweight, _m23.monitor_visible = _lw, _vis
        _m23.monitor_seen_at = time.time() if _vis else 0.0     # "有人在看"是有时效的打点
        _cad[(_lw, _vis, False)] = _m23._cadence(False, False, False)
        _cad[(_lw, _vis, True)] = _m23._cadence(True, False, False)
check("监控页可见时不得走轻量化休眠分支(间隔也要回到 3s)",
      _cad[(True, True, False)] == ("full", 3.0) and _cad[(True, True, True)] == ("full", 3.0),
      str({k: v for k, v in _cad.items() if k[1]}))
check("对照: 没人看页时才降频(无服务 60s / 有服务 30s)",
      _cad[(True, False, False)] == ("light", 60.0) and _cad[(True, False, True)] == ("light", 30.0),
      str({k: v for k, v in _cad.items() if k[1] is False}))
check("对照: 非轻量化时 30s 空转/3s 活跃照旧(不得改成一律 3s)",
      _cad[(False, False, False)] == ("full", 30.0) and _cad[(False, False, True)] == ("full", 3.0),
      str({k: v for k, v in _cad.items() if k[0] is False}))
#      而且这个标志必须有时效: 窗口关掉时那句 visible:false 常常发不出去(页面卸载时的
#      fetch 不可靠), 粘滞的 True 会让 30s 空转档与轻量化永远进不去(HEAD 实测: 标志一旦
#      True 就永久 3s 全速采样)。
_m23.monitor_visible, _m23.monitor_seen_at = True, time.time() - 9.0
_stale23 = [_m23._cadence(False, False, False)]
_m23.lightweight = True
_stale23.append(_m23._cadence(False, False, False))
check("页面打点过期(8s)后不得再算\"有人在看\"(粘滞标志会废掉轻量化与 30s 空转)",
      _stale23 == [("full", 30.0), ("light", 60.0)], str(_stale23))
_m23.monitor_seen_at = time.time()
check("对照: 打点新鲜时仍算\"有人在看\"(3s 全速)",
      _m23._cadence(False, False, False) == ("full", 3.0), str(_m23._cadence(False, False, False)))
_m23.lightweight = False
# 23.7 长休眠还要能被"有人刚打开页"打断: 空转/轻量化是 30~60s 一档, 打开面板不能等上一拍
#      睡完才刷新(活体实测: 页已可见但 sampled_at 停了 34s, snapshot_age 一路涨到 31s)。
_m23c = core.Monitor(_LogHub23(), None, None)
_t023c = time.time()
_th23c = threading.Thread(target=lambda: _m23c._sleep_until_next(60.0), daemon=True)
_th23c.start()
time.sleep(0.3)
_m23c.monitor_visible, _m23c.monitor_seen_at = True, time.time()      # 用户打开监控页
_th23c.join(6.0)
_slept23c = time.time() - _t023c
check("打点出现后必须在 ≤6s 内结束 60s 休眠(打开面板不能等上一拍睡完)",
      not _th23c.is_alive() and _slept23c < 6.0, str(round(_slept23c, 2)))
_m23c.monitor_visible = False
_t023d = time.time()
_m23c._sleep_until_next(1.2)
check("对照: 没人看页时必须睡满间隔(不得为了响应把空转也变成高频醒)",
      time.time() - _t023d >= 1.15, str(round(time.time() - _t023d, 2)))


# 23.3 visible=True 时必须真的采样(整条链路), 且快照要带上帧龄与轻量化标记
class _IdleApi23:
    online = False
    phase = ""
    _active_port = None
    slots = []
    boot = {}
    tg_tps = tg3s_tps = log_prompt_speed = log_n_decoded = last_prefill_speed = None
    prompt_progress = prompt_total_tokens = prompt_elapsed_s = None
    last_task = task_started_at = None
    mtp_acceptance = mtp_accepted = mtp_generated = mtp_mean_len = graphs_reused = None

    @staticmethod
    def events_snapshot():
        return [], 0

    @staticmethod
    def model_info():
        return {}

    @staticmethod
    def speeds():
        return 0, 0, "api"

    @staticmethod
    def ctx_view():
        return -1, 0

    @staticmethod
    def poll_fast():
        pass

    @staticmethod
    def poll_slow_if_needed():
        pass


class _IdleLlama23:
    running = False
    status = "未启动"
    api = _IdleApi23()

    @staticmethod
    def get_port():
        return None


_seen23 = {"sys": 0, "gpu": 0}
_real_ss23, _real_qg23 = core.monitor.sample_system, core.monitor.query_gpus
core.monitor.sample_system = lambda: (_seen23.__setitem__("sys", _seen23["sys"] + 1),
                                      {"cpu": 1.0, "disks": [], "net": {}})[1]
core.monitor.query_gpus = lambda: (_seen23.__setitem__("gpu", _seen23["gpu"] + 1), [])[1]
core.time.sleep = lambda s: _orig_sleep23(0.02)
_m23b = core.Monitor(_LogHub23(), _IdleLlama23(), _IdleDsh23())
_m23b.lightweight, _m23b.monitor_visible = True, True
_m23b.monitor_seen_at = time.time()
_th23b = threading.Thread(target=_m23b.loop, daemon=True)
_th23b.start()
_orig_sleep23(0.5)
_th23b_alive = _th23b.is_alive()
core.time.sleep = _orig_sleep23
_th23b.join(0.3)
core.monitor.sample_system, core.monitor.query_gpus = _real_ss23, _real_qg23
_snap23 = dict(_m23b.snapshot)
check("轻量化开着但页面可见时, 必须真的执行采样(HEAD 实测 0 次)",
      _th23b_alive and _seen23["sys"] >= 1 and _seen23["gpu"] >= 1,
      str((_th23b_alive, _seen23, _m23b.hub.lines[:1])))
check("快照必须带 sampled_at 与 lightweight(旧帧要能自报年龄)",
      isinstance(_snap23.get("sampled_at"), float) and _snap23.get("lightweight") is True
      and _snap23["sampled_at"] <= time.time(),
      str({k: _snap23.get(k) for k in ("sampled_at", "lightweight")}))

# 23.4 磁盘 I/O 的设备名过滤必须与磁盘列表、_parent_disk 同口径:
#      以前只认 (sd|vd|nvme|hd) ⇒ eMMC/云盘/RAID 的盘在列表里有行, 速率却永远 0。
_ds23 = os.path.join(_tmp, "diskstats23")


def _write_ds23(reads):
    with open(_ds23, "w", encoding="utf-8") as fh:
        for name, (rs, ws) in reads.items():
            fh.write("259 0 %s 1 2 %d 4 5 6 %d 10 0 0 0\n" % (name, rs, ws))


_base23 = {"nvme0n1p1": (100, 40), "nvme0n1": (100, 40), "mmcblk0p1": (300, 90),
           "mmcblk0": (300, 90), "xvda1": (400, 120), "md0": (500, 150),
           "loop0": (99999, 99999), "mmcblk0boot0": (88888, 88888)}
_real_ds23, _real_prev23 = monitor.DISKSTATS_PATH, dict(monitor._disk_prev)
monitor.DISKSTATS_PATH = _ds23
_write_ds23(_base23)
monitor._disk_prev.update(t=0.0, io={})
monitor._disk_io_rates()                                    # 第一遍只建基线
_write_ds23({k: (v[0] + 2048, v[1] + 1024) for k, v in _base23.items()})
_orig_sleep23(1.05)
_rates23 = monitor._disk_io_rates()
monitor.DISKSTATS_PATH = _real_ds23
monitor._disk_prev.update(**_real_prev23)
check("eMMC/virtio/RAID 的分区必须能取到读写速率(以前只认 sd|vd|nvme|hd, 这些盘恒显示 0)",
      all(k in _rates23 and _rates23[k][0] > 0 for k in ("nvme0n1p1", "mmcblk0p1", "xvda1", "md0")),
      str({k: round(v[0], 1) for k, v in _rates23.items()}))
check("对照: loop*(snap 镜像)与 mmcblk0boot0 这类硬件分区仍不参与采样",
      "loop0" not in _rates23 and "mmcblk0boot0" not in _rates23
      and "mmcblk0" in _rates23, str(sorted(_rates23.keys())))

# 23.5 磁盘行截断: 以前 out[:6] 按 /proc/mounts 的出现顺序砍, 既不排序也不告知;
#      表头速率还是逐显示行相加 ⇒ 被砍掉的盘连读写都不计入。
_mt23 = os.path.join(_tmp, "mounts23")
with open(_mt23, "w", encoding="utf-8") as _fh23:
    for i in range(8):
        _fh23.write("/dev/sd%c1 /m%d ext4 defaults 0 0\n" % (ord("a") + i, i))
    _fh23.write("/dev/sdz1 / ext4 defaults 0 0\n")
_real_mt23, _real_st23 = monitor.MOUNTS_PATH, monitor.os.statvfs
monitor.MOUNTS_PATH = _mt23
monitor.os.statvfs = lambda p: types.SimpleNamespace(
    f_blocks=(5000 if p == "/" else 1000 * (1 + int(p[2]))), f_bfree=500, f_bavail=400,
    f_frsize=1024)
_rows23 = monitor._disk_statvfs()
monitor.MOUNTS_PATH, monitor.os.statvfs = _real_mt23, _real_st23
check("挂载行不得在采集处截断, 且必须确定性排序(根挂载优先、其余按容量降序)",
      len(_rows23) == 9 and _rows23[0]["mount"] == "/"
      and [d["mount"] for d in _rows23[1:4]] == ["/m7", "/m6", "/m5"],
      str([d["mount"] for d in _rows23[:5]] + ["共 %d 行" % len(_rows23)]))
_real_rows23, _real_io23 = monitor._disk_rows_cached, monitor._disk_io_rates
monitor._disk_rows_cached = lambda: [{"dev": "sd%d1" % i, "mount": "/m%d" % i, "total": 1,
                                      "used": 1, "avail": 1, "pct": 10.0} for i in range(8)]
monitor._disk_io_rates = lambda: {"sd%d1" % i: (1.0 * i, 2.0 * i) for i in range(8)}
monitor._sys_cache.update(t=0.0, v=None)
_sys23 = monitor.sample_system()
monitor._sys_cache.update(t=0.0, v=None)
monitor._disk_rows_cached, monitor._disk_io_rates = _real_rows23, _real_io23
monitor._sys_cache.update(t=0.0, v=None)
check("面板只留 6 行时必须告知被截掉的条数(截断与\"只有这么多盘\"不得同形)",
      len(_sys23["disks"]) == 6 and _sys23["disks_dropped"] == 2,
      str((len(_sys23["disks"]), _sys23["disks_dropped"])))
check("表头读写速率必须按全部盘求和(截的是显示行, 不是这些盘的读写)",
      _sys23["io_total"] == [28.0, 56.0]
      and round(sum(d["read_mb"] for d in _sys23["disks"]), 1) == 15.0,
      str((_sys23["io_total"], [d["read_mb"] for d in _sys23["disks"]])))
# --- 24) 检查更新(第十五轮): 上游只能有一条链, "查不到"必须说清真因 ----------------
import updates
# 24.1 llama 的上游版本以前有**两套实现**: 工具链那条(镜像 + 严格 tag 兜底)和 updates 里
#      只走直连的副本。实测副本每次 32s 后返回 (None, ""), 面板上是"无法获取上游版本(网络?)",
#      而真因是它自己把 nightly-tag 资产超时当成了整条失败。
_flr_real24, _gh_real24 = toolchain.fetch_latest_llama_release, toolchain.gh_api
_seen24 = {"flr": 0}


def _flr_boom24(repo=None, backend=None, job_log=None):
    _seen24["flr"] += 1
    raise IOError("未在 %s 找到可用的 cuda 资产(网络或仓库无预编译包)" % repo)


toolchain.fetch_latest_llama_release = _flr_boom24
_p24 = updates.llama_update_probe()
check("上游版本只能有一条链: 探针必须调工具链的 fetch_latest_llama_release",
      _seen24["flr"] == 1 and _p24["build"] is None, str(_p24))
check("上游查不到时必须把真因带回来, 不能只回 (None, '') 让上层猜网络",
      "未在 ggml-org/llama.cpp 找到可用的 cuda 资产" in _p24["error"], _p24["error"])


def _flr_ok24(repo=None, backend=None, job_log=None):
    _seen24["flr"] += 1
    return {"build": 12110, "tag": "b12110"}


toolchain.fetch_latest_llama_release = _flr_ok24
_p24b = updates.llama_update_probe()
_lt24 = updates.llama_latest_version()
check("成功路径必须回 build/tag 且 error 为空",
      _p24b["build"] == 12110 and _p24b["tag"] == "b12110" and _p24b["error"] == "", str(_p24b))
check("旧签名 llama_latest_version() 必须与探针同源(不得再自带网络路径)",
      _lt24 == (12110, "b12110"), str(_lt24))
# 判据用**模块表面**而不是源码文本: 说明性注释里提到旧名字是正常的, 但模块里再出现
# 自己的 HTTP 副本(urllib/常量/下载函数)就意味着分叉又长回来了。
check("updates 模块里不得再留第二套 GitHub 上游实现(分叉本身就是时好时坏的根因)",
      not any(hasattr(updates, n) for n in ("_GH_API", "_MIRRORS", "_http_get", "llama_download_url", "urllib")),
      str([n for n in dir(updates) if "GH" in n or "http" in n.lower() or "urllib" in n.lower()]))
toolchain.fetch_latest_llama_release = _flr_real24

# 24.2 资产端点(nightly-tag.txt 这类小文件)与 API 是**两族**, 候选/冷却要分开。
#      2026-11-05 本机实测同一个 60 字节文件: 直连 17.5s 才通 / gh-proxy 1.2s / ghfast 恒 403
#      / ghproxy.net 恒 502。旧代码把直连排第一、每候选 15s ⇒ 每次检查更新先白等 15~17s
#      (整条实测 18.7s, 抖动时 32.3s)。现在: 镜像先试、成功的粘滞、失败的冷却、整条有预算。
import urllib.error as _ue24
_url24 = "https://github.com/ggml-org/llama.cpp/releases/download/v0.9.0/nightly-tag.txt"
_c24c = toolchain._asset_candidates(_url24)
check("资产候选默认必须镜像优先、直连垫底兜底",
      _c24c[-1] == _url24 and "gh-proxy.com" in _c24c[0] and len(_c24c) == 4,
      str([u.split('/')[2] for u in _c24c]))
_hg_real24, _st_real24, _cd_real24 = toolchain.http_get, dict(toolchain._DL_STICKY), dict(toolchain._DL_COOLDOWN)
_calls24 = []


def _hg24(u, timeout=10, binary=False):
    _calls24.append(u)
    if "gh-proxy.com" in u:
        return "b12110"
    if "ghfast" in u:
        raise _ue24.HTTPError(u, 403, "Forbidden", {}, None)
    if "ghproxy.net" in u:
        raise _ue24.HTTPError(u, 502, "Bad Gateway", {}, None)
    return "b12110"          # 直连也能通, 只是要 17s


toolchain.http_get = _hg24
toolchain._DL_STICKY["prefix"] = None
toolchain._DL_COOLDOWN.clear()
_v24 = toolchain.http_get_asset(_url24, timeout=12)
check("第一次取值必须直接命中最快候选(不再为直连白等 17s)",
      _v24 == "b12110" and len(_calls24) == 1 and "gh-proxy" in _calls24[0], str(_calls24))
check("成功的候选必须成为下次的优先候选(粘滞)",
      toolchain._DL_STICKY["prefix"] == "https://gh-proxy.com/", str(toolchain._DL_STICKY))


def _hg24b(u, timeout=10, binary=False):
    _calls24.append(u)
    if u.split("/")[2] == "github.com":
        return "b12110"
    raise _ue24.HTTPError(u, 403, "Forbidden", {}, None)


toolchain.http_get = _hg24b
toolchain._DL_STICKY["prefix"] = None
toolchain._DL_COOLDOWN.clear()
_calls24.clear()
_v24b = toolchain.http_get_asset(_url24, timeout=12)
check("三个镜像都明确失败时必须仍落到直连兜底(镜像先试不等于没有兜底)",
      _v24b == "b12110" and len([u for u in _calls24
                                 if any(u.startswith(m) for m in toolchain.MIRRORS)]) == 3,
      str(_calls24))
check("明确失败(403/502)的候选必须进冷却, 下次不再重试它",
      len(toolchain._DL_COOLDOWN) == 3, str(sorted(toolchain._DL_COOLDOWN)))
_calls24.clear()
_v24c = toolchain.http_get_asset(_url24, timeout=12)
check("冷却期内不得再对失败候选发请求(此例只剩直连可试)",
      _v24c == "b12110" and len(_calls24) == 1
      and not any(_calls24[0].startswith(m) for m in toolchain.MIRRORS), str(_calls24))
for _h in ("github.com", "gh-proxy.com", "ghfast.top", "ghproxy.net"):
    toolchain._DL_COOLDOWN[_h] = time.time() + 300.0
_calls24.clear()
_err24 = None
try:
    toolchain.http_get_asset(_url24, timeout=12)
except Exception as _ex24:                                   # noqa: BLE001
    _err24 = _ex24
_calls24.clear()
_v24d = toolchain.http_get_asset(_url24, timeout=12)
check("候选全在冷却时也必须做一次探针(不能把用户挡到冷却到期), 且只发 1 个请求",
      _v24d == "b12110" and len(_calls24) == 1, str(_calls24))
_hg24all = toolchain.http_get


def _hg24dead(u, timeout=10, binary=False):      # 连探针候选也失败
    _calls24.append(u)
    raise _ue24.HTTPError(u, 403, "Forbidden", {}, None)


for _h in ("github.com", "gh-proxy.com", "ghfast.top", "ghproxy.net"):
    toolchain._DL_COOLDOWN[_h] = time.time() + 300.0
toolchain.http_get = _hg24dead
_calls24.clear()
_err24 = None
try:
    toolchain.http_get_asset(_url24, timeout=12)
except Exception as _ex24e:                                  # noqa: BLE001
    _err24 = _ex24e
toolchain.http_get = _hg24all
check("探针也失败要说'探针仍失败 + 会在 1~4 分钟自动恢复', 不能笼统推给网络",
      _err24 is not None and "探针" in str(_err24) and "自动恢复" in str(_err24)
      and len(_calls24) == 1, str(_err24))
toolchain._DL_COOLDOWN.clear()
_calls24.clear()
_budget_real24 = toolchain._DL_BUDGET
toolchain._DL_BUDGET = 0.0
_err24b = None
try:
    toolchain.http_get_asset(_url24, timeout=12)
except Exception as _ex24:                                   # noqa: BLE001
    _err24b = _ex24
check("总预算用尽要说是预算, 不能都推给'网络不好'",
      _err24b is not None and "预算" in str(_err24b) and not _calls24, str(_err24b))
toolchain._DL_BUDGET, toolchain.http_get = _budget_real24, _hg_real24
toolchain._DL_STICKY, toolchain._DL_COOLDOWN = _st_real24, _cd_real24

# 24.3 fetch_latest_llama_release 的 nightly-tag 一步: 以前它自己内联"直连先试 ×15s", 且资产
#      失败会连带跳过同一 try 里的严格 tag 扫描。现在必须走 http_get_asset, 且资产失败仍能靠
#      releases 严格扫描返回同一个 build。
def _gh24(path, timeout=10):
    if path.endswith("/releases/latest"):
        return {"tag_name": "v0.9.0", "assets": [{"name": "nightly-tag.txt", "browser_download_url": _url24}]}
    if "/releases/tags/b12110" in path:
        return {"tag_name": "b12110", "assets": [{"name": "llama-b12110-bin-ubuntu-vulkan-x64.tar.gz",
                                                  "browser_download_url": "https://x/z", "size": 10}]}
    if "releases?per_page" in path:
        return [{"tag_name": "b12110", "assets": [{"name": "llama-b12110-bin-ubuntu-vulkan-x64.tar.gz",
                                                   "browser_download_url": "https://x/z", "size": 10}]}]
    return []


toolchain.gh_api = _gh24
_gha_real24, _gha_calls24 = toolchain.http_get_asset, []


def _gha_ok24(u, timeout=12, binary=False, budget=None):
    _gha_calls24.append(u)
    return "b12110"


toolchain.http_get_asset = _gha_ok24
_rel24 = toolchain.fetch_latest_llama_release("ggml-org/llama.cpp", "vulkan", None)
check("nightly-tag 必须经 http_get_asset(镜像先试/粘滞/冷却), 不得再内联直连先试",
      _gha_calls24 == [_url24] and _rel24["build"] == 12110, str((_gha_calls24, _rel24.get("build"))))


def _gha_boom24(u, timeout=12, binary=False, budget=None):
    raise IOError("资产候选近期全部失败过, 已跳过重试(稍后自动恢复)")


toolchain.http_get_asset = _gha_boom24
_rel24b = toolchain.fetch_latest_llama_release("ggml-org/llama.cpp", "vulkan", None)
check("资产拉不动不得抹掉严格 tag 扫描兜底(仍能比出同一个 build)",
      _rel24b["build"] == 12110 and _rel24b["tag"] == "b12110", str(_rel24b))
toolchain.http_get_asset, toolchain.gh_api = _gha_real24, _gh_real24

# 24.4 DSH 侧四态分开报。本机实测 ~/.local/share/deepseek-harness 一个 remote 都没配,
#      旧代码却报"fetch 失败(直连与镜像均不可达)" ⇒ 用户反复点按钮, 看着就是功能不稳定。
import subprocess as _sp24


def _git24(cwd, *args):
    return _sp24.run(["git", "-c", "user.email=t@example.com", "-c", "user.name=t",
                      "-C", cwd] + list(args), capture_output=True, text=True)


_d24_norem = os.path.join(_tmp, "dsh_no_remote24")
_d24_det = os.path.join(_tmp, "dsh_detached24")
_d24_plain = os.path.join(_tmp, "dsh_plain24")
for _d24x in (_d24_norem, _d24_det, _d24_plain):
    os.makedirs(_d24x, exist_ok=True)
for _d24x in (_d24_norem, _d24_det):
    _git24(_d24x, "init", "-q")
    io.open(os.path.join(_d24x, "a.txt"), "w", encoding="utf-8").write("1\n")
    _git24(_d24x, "add", "a.txt")
    _git24(_d24x, "commit", "-q", "-m", "one")
_git24(_d24_det, "remote", "add", "origin", "https://github.com/example/dsh.git")
_git24(_d24_det, "checkout", "-q", "--detach")
_c24a = updates.dsh_git_state("")[0]
_c24b = updates.dsh_git_state(os.path.join(_tmp, "nope24"))[0]
_c24c2 = updates.dsh_git_state(_d24_plain)[0]
_c24d, _h24d = updates.dsh_git_state(_d24_norem)
_c24e = updates.dsh_git_state(_d24_det)[0]
check("DSH 目录未指定或不存在必须报 not_dir(不是网络问题)",
      _c24a == "not_dir" and _c24b == "not_dir", str((_c24a, _c24b)))
check("不是 git 检出必须报 not_repo", _c24c2 == "not_repo", str(_c24c2))
check("没有 origin 必须报 no_remote(本机真实形态, 以前被报成网络不可达)",
      _c24d == "no_remote", str((_c24d, _h24d[:80])))
check("no_remote 的 hint 必须给出出路(git remote add origin), 不能只说失败",
      "remote add origin" in _h24d and _d24_norem in _h24d, _h24d[:120])
check("detached HEAD 必须报 detached", _c24e == "detached", str(_c24e))
_r24 = updates.dsh_check_update(_d24_norem)
check("dsh_check_update 对 no_remote 必须带 cause/hint 且不发任何网络请求",
      _r24.get("cause") == "no_remote" and bool(_r24.get("hint")), str(_r24)[:160])
_ok24, _msg24 = updates.dsh_pull(_d24_norem)
check("点更新同样不能把'没配 origin'说成'直连与镜像拉取均失败'",
      _ok24 is False and "没有配置 git 远端" in _msg24
      and "直连与镜像拉取均失败" not in _msg24, _msg24[:160])

# 24.5 GitHub API 的候选粘滞必须按**镜像前缀**跨 path 生效: 一次检查要发 2~3 个不同 path
#      的请求, 按完整 URL 粘滞等于每条 path 各自重新从直连开始(实测第二次检查仍要 7.6s)。
_ghs_real24, _ghc_real24 = dict(toolchain._GH_STICKY), dict(toolchain._GH_COOLDOWN)
_api_calls24 = []
_api_bad24 = {"all": False}


def _hg24c(u, timeout=10, binary=False):
    _api_calls24.append(u)
    if _api_bad24["all"]:
        raise _ue24.HTTPError(u, 403, "Forbidden", {}, None)
    if u.startswith("https://api.github.com"):
        raise _ue24.HTTPError(u, 404, "Not Found", {}, None)   # 本轮实测: 直连偶发 404/慢
    if "gh-proxy.com" in u:
        return json.dumps({"tag_name": "ok"})
    raise _ue24.HTTPError(u, 403, "Forbidden", {}, None)


toolchain.http_get = _hg24c
toolchain._GH_STICKY["prefix"] = None
toolchain._GH_COOLDOWN.clear()
toolchain.gh_api("/repos/a/b/releases/latest")
_api_calls24.clear()
toolchain.gh_api("/repos/a/b/releases/tags/b12110")
check("另一条 path 的请求必须优先用上一条成功的那个候选(粘滞按前缀不按完整 URL)",
      len(_api_calls24) == 1 and _api_calls24[0].startswith("https://gh-proxy.com/"),
      str(_api_calls24))
_c24d = toolchain._prefixed_candidates("https://api.github.com/x", {"prefix": None}, True)
check("API 族候选默认必须直连优先(镜像会缓存: 实测 gh-proxy 给 b12110 而直连已是 b12128, "
      "同一按钮两个版本号也是不稳定)",
      _c24d[0] == "https://api.github.com/x" and len(_c24d) == 4, str(_c24d[:2]))
_c24e2 = toolchain._prefixed_candidates("https://github.com/a/b", {"prefix": None}, False)
check("资产族候选默认必须镜像优先、直连垫底(直连要 17.5s, 镜像 1.2s)",
      _c24e2[0].startswith("https://gh-proxy.com/") and _c24e2[-1] == "https://github.com/a/b",
      str(_c24e2[:2]))
toolchain._GH_STICKY["prefix"] = None
toolchain._GH_COOLDOWN.clear()
_api_calls24.clear()
_api_bad24["all"] = True
_err24c = None
try:
    toolchain.gh_api("/repos/a/b/releases/latest")
except Exception as _ex24c:                                  # noqa: BLE001
    _err24c = _ex24c
check("全候选 403 时每个候选只发一次(4xx 不原地重试)且都进冷却",
      _err24c is not None and len(_api_calls24) == 4 and len(toolchain._GH_COOLDOWN) == 4,
      str((len(_api_calls24), sorted(toolchain._GH_COOLDOWN))))
_api_calls24.clear()
_err24d = None
try:
    toolchain.gh_api("/repos/a/b/releases/tags/b12110")
except Exception as _ex24d:                                  # noqa: BLE001
    _err24d = _ex24d
check("候选全在冷却时也要探针一次而不是直接拒绝; 探针仍失败要说会自行恢复",
      _err24d is not None and "探针" in str(_err24d) and len(_api_calls24) == 1,
      str((_err24d, _api_calls24)))
_now24 = time.time()
check("端点级 4xx 不得把候选长冷却(实测 gh-proxy 有的 path 通、有的 path 给 404; "
      "按 15 分钟挡会把 4 个候选全挡掉, 反而做成新的时好时坏)",
      bool(toolchain._GH_COOLDOWN)
      and all(v - _now24 <= 60.0 for v in toolchain._GH_COOLDOWN.values()),
      str([round(v - _now24) for v in sorted(toolchain._GH_COOLDOWN.values())]))
_api_bad24["all"] = False
toolchain.http_get = _hg_real24
toolchain._GH_STICKY, toolchain._GH_COOLDOWN = _ghs_real24, _ghc_real24
# 24.6 整条上游查询必须共享一个网络截止时间: 每个请求各有一档预算时**总时长没人管**
#      (实测同一个按钮 56.3s / 9.9s / 7.9s / 10.6s, 用户只会说"始终不稳定")。
import socket as _so24
_api_calls24.clear()
_slow24 = {"n": 0}


def _hg24slow(u, timeout=10, binary=False):
    _slow24["n"] += 1
    time.sleep(0.4)
    raise _so24.timeout("每个候选都要 0.4s 以上")


toolchain.http_get = _hg24slow
_budget_real24b = toolchain.CHECK_NET_BUDGET
toolchain.CHECK_NET_BUDGET = 1.2
toolchain._GH_STICKY["prefix"] = None
toolchain._GH_COOLDOWN.clear()
toolchain.begin_net_budget()
_err24e = None
try:
    toolchain.gh_api("/repos/a/b/releases/latest")
except Exception as _ex24e2:                                 # noqa: BLE001
    _err24e = _ex24e2
_n1 = len(_api_calls24)
_api_calls24.clear()
_err24f = None
try:
    toolchain.gh_api("/repos/a/b/releases/tags/b12110")
except Exception as _ex24f:                                  # noqa: BLE001
    _err24f = _ex24f2 = _ex24f
check("一次上游查询的总时长必须受共享预算约束(而不是每条 path 各排一轮候选)",
      _err24e is not None and "预算" in str(_err24e) and _n1 <= 3, str((_n1, str(_err24e)[:70])))
check("预算用尽后同一链的后续请求必须立刻失败并说明原因(不得重新排队候选)",
      _err24f is not None and "预算" in str(_err24f) and not _api_calls24, str(_api_calls24))
toolchain.CHECK_NET_BUDGET = _budget_real24b
toolchain.end_net_budget()
toolchain.http_get = _hg24c        # 对照仍走替身, 自检不得真发网络请求
_api_calls24.clear()
toolchain._GH_COOLDOWN.clear()
_ok24f = toolchain.gh_api("/repos/a/b/releases/latest")
check("对照: 预算窗口结束后同一候选链必须恢复正常(不得把一次失败变成永久)",
      _ok24f.get("tag_name") == "ok" and len(_api_calls24) == 2, str(_api_calls24))

# 24.7 前端不得比服务端先放弃: api() 默认 12s 中止, 而一次上游查询的合法预算约 22s
#      (活体实测点一次 llama 检查更新, 页面只留下 "signal timed out" 这四个字)。
_app24 = io.open(os.path.join(APP, "webui", "app.js"), encoding="utf-8").read()
check("检查更新两个入口的前端超时必须与服务端预算同量级(不是默认 12s)",
      'api("toolchains/check_update", { name }, 30000)' in _app24
      # DSH 侧 2026-12-05 起为 900s: 首次要抓全量历史(直连 120s 封顶 + 最多 3 个镜像 × 240s)
      and 'api("update/check", { target: "dsh", dir }, 900000)' in _app24,
      str([l.strip() for l in _app24.splitlines() if "30000" in l][:2]))
_sig24 = [l.strip() for l in _app24.splitlines() if "signal timed out" in l]
check("浏览器中止必须翻译成人话(请求名 + 秒数), 原文案只允许出现在注释里",
      "TimeoutError" in _app24 and "未完成" in _app24
      and all(l.startswith("//") for l in _sig24), str(_sig24[:2]))

# --- 17) 自检自身的边界: 不得污染用户真实的日志目录 ---------------------------
# 17.1 以前 selftest 直接往 ~/.dsh_launcher_logs 写: 每跑一次就多出几条测试噪声
#      ("资产名形态非法: ../evil.tar.gz"、"摘要与直连不一致"), 用户排障时会把它们当成
#      真事故, 同时真事故的密度被稀释。今天(2026-11-05)的四次自检运行在 error.log 里
#      留下了 8 行这样的内容, 由 grep 直接取证。
_mk17 = "SELFTEST-MARKER-%d" % os.getpid()
_applog_top.run(_mk17)
_applog_top.error(_mk17)
_real_txt17 = ""
if os.path.isdir(_REAL_LOG_DIR):
    for _f17 in sorted(os.listdir(_REAL_LOG_DIR)):
        try:
            with open(os.path.join(_REAL_LOG_DIR, _f17), encoding="utf-8", errors="replace") as _fh17:
                _real_txt17 += _fh17.read()
        except OSError:
            pass
check("自检的日志必须落在自己的临时目录, ~/.dsh_launcher_logs 里不得出现自检标记",
      _applog_top.LOG_DIR != _REAL_LOG_DIR
      and _applog_top.LOG_DIR.startswith(_SELFTEST_HOME)
      and _mk17 in open(os.path.join(_applog_top.LOG_DIR, "run.log"), encoding="utf-8").read()
      and _mk17 not in _real_txt17,
      "%s | 真目录里命中=%s" % (_applog_top.LOG_DIR, _mk17 in _real_txt17))
check("core/applog/main/toolchain 必须共用同一份 LOG_DIR(改一处仍会写真目录)",
      core.applog.LOG_DIR == main.applog.LOG_DIR == toolchain.applog.LOG_DIR == _applog_top.LOG_DIR,
      str((core.applog.LOG_DIR, main.applog.LOG_DIR, toolchain.applog.LOG_DIR)))
# 23.7 配置隔离(2026-12-05 事故的回归点): 当时 §36 调真的 add_installed → persist_config,
#      把用户 ~/文档 的真配置整份覆盖。断言不挡"某几个调用点", 挡的是 state 的三个落点本身:
#      无论谁调 save_config / update_state / save_build_state, 真文件一个字节都不能动。
def _sig38(p):
    try:
        st = os.stat(p)
        return (st.st_size, st.st_mtime_ns)
    except OSError:
        return None


_real_sig38 = {p: _sig38(p) for p in (_REAL_CONFIG_FILE, _REAL_CFG_POINTER, _state_top.STATE_FILE)
               if p.startswith(_REAL_HOME)}
# STATE_FILE 已被改指临时目录, 真状态文件路径按原名重建
for _nm38 in (".dsh_launcher_state.json", ".llamadsh_dsh_build.json"):
    _p38 = os.path.join(_REAL_HOME, _nm38)
    _real_sig38[_p38] = _sig38(_p38)
_snapshot38 = _state_top.default_config()
_snapshot38["Profiles"] = {"selftest38": dict(_state_top.default_profile())}
_snapshot38["CurrentProfile"] = "selftest38"
_state_top.save_config(_snapshot38)
_state_top.update_state(LlamaPid=3801)
_state_top.save_build_state("selftest38")
_wrote38 = _state_top.config_file_path()
_sig_after38 = {p: _sig38(p) for p in _real_sig38}
check("自检里 save_config 必须落在临时家目录, 不得写真实配置目录",
      _wrote38.startswith(_SELFTEST_HOME) and os.path.exists(_wrote38), _wrote38)
check("save_config/update_state/save_build_state 之后真实配置/指针/状态文件字节与 mTime 不变",
      _sig_after38 == _real_sig38,
      str([p for p in _real_sig38 if _sig_after38[p] != _real_sig38[p]]))
check("main 持有的是同一个 state 模块(改了 state 常量 main 却用旧路径 = 隔离失效)",
      main.state is _state_top and main.state.CFG_PATH_FILE.startswith(_SELFTEST_HOME))
# 23.6 磁盘行是后台首刷的, 缓存冷的时候 sample_system 拿到空列表: 以前面板把"还没采到"
#      直接显示成"没有盘"(实测: 服务启动后第一次 /api/monitor 是 0 行, 第二次才有 4 行)。
_dc23, _real_dc23 = dict(monitor._disk_rows), monitor._disk_rows_cached
monitor._disk_rows.update(rows=[], at=0.0, busy=False)
monitor._disk_rows_cached = lambda: []
monitor._sys_cache.update(t=0.0, v=None)
_cold23 = monitor.sample_system()
check("冷启动首帧不得把\"还没采到\"当成\"没有盘\"(payload 要带 disks_pending)",
      _cold23["disks"] == [] and _cold23["disks_pending"] is True,
      str((len(_cold23["disks"]), _cold23.get("disks_pending"))))
monitor._disk_rows_cached = _real_dc23               # 换回真接缝, 否则 prewarm 踢的是假函数
monitor.prewarm_disks()                              # 服务启动时踢的那一次首刷
for _ in range(60):
    if monitor._disk_rows["rows"]:
        break
    time.sleep(0.05)
monitor._sys_cache.update(t=0.0, v=None)
_warm23 = monitor.sample_system()
monitor._disk_rows.update(**_dc23)
monitor._sys_cache.update(t=0.0, v=None)
check("对照: 首刷回来后必须真有行且 disks_pending 变 False(不得卡在\"采不到\")",
      len(_warm23["disks"]) >= 1 and _warm23["disks_pending"] is False,
      str((len(_warm23["disks"]), _warm23.get("disks_pending"))))



# --------------------------------- 25. 兼容修复不毁配置 / Node 环境(第十六轮) --
# 这一族最坏的失败不是"修不好", 而是"把有效配置改坏了、还报成功": dump-config 探针没查到
# 东西时, 一键修复会把 cordis.patch.yml 里**每条有效**补丁注释掉。断言全部真文件真跑, 且
# 每条守卫都配反向对照(证据在 → 必须改; 证据缺 → 必须一动不动), 免得守卫变成"一律不修"。
import hashlib as _hashlib25        # noqa: E402
import subprocess as _sp25          # noqa: E402
import tarfile as _tf25             # noqa: E402

_prof25 = os.path.join(_tmp, "prof25")
_dshome25 = os.path.join(_tmp, "dshome25")
_dshdir25 = os.path.join(_tmp, "dshdir25")
os.makedirs(os.path.join(_prof25, ".dsh-market"))
os.makedirs(os.path.join(_dshome25, "packages"))
os.makedirs(os.path.join(_dshdir25, "apps", "cli", "lib"))
io.open(os.path.join(_dshdir25, "apps", "cli", "lib", "bin.js"), "w", encoding="utf-8").write("// stub\n")
_PATCH25 = os.path.join(_prof25, "cordis.patch.yml")
_PATCH_SRC25 = "patch:\n  - id: keep-me\n    computeMs: 500\n  - id: second\n    enabled: true\n"
io.open(_PATCH25, "w", encoding="utf-8").write(_PATCH_SRC25)
_MANI25 = os.path.join(_prof25, "package.json")
_real_pdir25, _real_dshome25 = _compat.profile_dir, _compat.dsh_home
_compat.profile_dir = lambda p="web": _prof25
_compat.dsh_home = lambda: _dshome25


def _write_mani25(bundles, extra=None):
    doc = {"dsh": {"profile": {"bundles": list(bundles)}}, "keepMe": {"x": 1}}
    if extra:
        doc.update(extra)
    with io.open(_MANI25, "w", encoding="utf-8") as fh:
        json.dump(doc, fh)


def _mani25():
    with io.open(_MANI25, encoding="utf-8") as fh:
        return json.load(fh)


def _patch25():
    with io.open(_PATCH25, encoding="utf-8") as fh:
        return fh.read()


check("25 夹具: profile/dshHome 必须被改到临时区(否则整节会写用户真 profile)",
      _compat.profile_dir("web") == _prof25 and _compat.pinned_plugins_path().startswith(_dshome25),
      _compat.pinned_plugins_path())

# 25.1 dump-config 退出码 0 但输出不是 JSON: 必须算"探针失败", 不能交出一个空 entry 集合
_real_run_c25 = _compat.subprocess.run


def _fake_run_stdout(payload):
    _compat.subprocess.run = lambda *a, **k: types.SimpleNamespace(
        returncode=0, stdout=payload, stderr="")


_fake_run_stdout("DSH 0.9.1\nconfig written to /home/u/.dsh\n")
_ids25, _err25 = _compat._dump_config_entries(_dshdir25)
_compat.subprocess.run = _real_run_c25
check("dump-config 退出码 0 但输出里没有任何条目必须判探针失败(不得交出空 entry 集合)",
      _ids25 is None and "找不到任何条目" in (_err25 or ""), str((_ids25, (_err25 or "")[:70])))

_fake_run_stdout('banner line\n{"config": {"patch": {"entries": [{"id": "keep-me"}, '
                 '{"id": "other"}]}}}\ndone line\n')
_ids25b, _err25b = _compat._dump_config_entries(_dshdir25)
_compat.subprocess.run = _real_run_c25
check("对照: JSON 前后夹 banner 时必须仍能解析出 entry(不得一律判失败)",
      _ids25b == {"keep-me", "other"}, str((_ids25b, _err25b)))


def _audit25(stdout_payload):
    _fake_run_stdout(stdout_payload)
    try:
        return _compat.audit(_dshdir25, lambda _t: None)
    finally:
        _compat.subprocess.run = _real_run_c25


# 25.2 转储里查不到任何条目: 必须是"探针失败"这条道, 绝不产出失效条目判定
_write_mani25(["core"])
_rep25b = _audit25('{"config": {"patch": {"entries": []}}}')
_kinds25b = [x["kind"] for x in _rep25b["fixables"]]
check("转储查不到任何 entry 时不得判失效条目(修前: 每条补丁都成 orphan, 一键修复真去注释)",
      "patch_orphan" not in _kinds25b and "patch_rename" not in _kinds25b, str(_kinds25b))
check("同一情况必须给出 dump_failed + \"找不到任何条目\"的错误(不得报成一切正常)",
      "dump_failed" in _kinds25b and any("找不到任何条目" in x["text"] for x in _rep25b["items"]),
      str([x["text"][:44] for x in _rep25b["items"]][:8]))
_rep25c = _audit25('{"config": {"patch": {"entries": [{"id": "unrelated-one"}, '
                   '{"id": "unrelated-two"}]}}}')
_orph25 = [x for x in _rep25c["fixables"] if x["kind"] == "patch_orphan"]
check("对照: 转储确实查到 entry 而补丁不在其中时仍要判失效条目, 且带上 entry 数作证据",
      len(_orph25) == 2 and all(x.get("dump_count") == 2 for x in _orph25), str(_orph25))

#      本机实测形态: 输出是一段段 YAML 片段拼起来的(带 # == 分节与 !!js 标签), 不是 JSON
_real_dump25 = ("# == @deepseek-ai/dsh-base\n"
                "- id: tool-plugin-manager\n  name: '@x/tools'\n  disabled: true\n"
                "- id: plugin-manager\n  disabled: !!js '!ctx.get(''profileContext'')'\n"
                "# == @deepseek-ai/dsh-base, patched by ~/.dsh/profiles/web/cordis.patch.yml\n"
                "- id: llm-pi-ai\n  config:\n    models:\n      - id: iq3_s\n"
                "- id: ui-theme\n  name: '@x/theme'\n")
_ids25y = _compat._dump_entry_ids(_real_dump25)
check("转储输出必须按真实形态解析(YAML 片段 + !!js 标签, 本机 204 个条目): 修前一律判失败/交出空集合",
      {"tool-plugin-manager", "plugin-manager", "llm-pi-ai", "ui-theme"} <= _ids25y, str(sorted(_ids25y)))
_rep25y = _audit25(_real_dump25)
check("真实形态转储下审计必须走通(不再报探针失败), 且补丁条目按转储里的 id 判定",
      not any(x["kind"] == "dump_failed" for x in _rep25y["fixables"])
      and [x["old"] for x in _rep25y["fixables"] if x["kind"] == "patch_orphan"] == ["keep-me", "second"],
      str([x["kind"] for x in _rep25y["fixables"]]))

_rep25i = _audit25(_real_dump25)
check("转储里没有 entry/module 行时注入审计必须报未判定(修前打成 dump 行 0 个, 看着像查过了)",
      any("注入审计未判定" in x["text"] for x in _rep25i["items"]),
      str([x["text"][:50] for x in _rep25i["items"]][-4:]))
_write_mani25([])      # bundles 置空: 免得新加的"bundle 已失效"节造出 fixable, 盖过本条要测的摘要
_rep25i2 = _audit25("- id: keep-me\n  name: a\n- id: second\n  name: b\n")
check("同一情况必须计入未能核对(结尾不能报 0 错误 / 0 可修复项)",
      not any(x["kind"] in ("patch_orphan", "dump_failed") for x in _rep25i2["fixables"])
      and any("未能核对" in x["text"] and "inject" in x["text"] for x in _rep25i2["items"]),
      str([x["text"][:50] for x in _rep25i2["items"]][-3:]))

# 25.3 repair 改写补丁条目的门槛: 没有 entry 证据 / 备份失败 → 一个字都不改
_real_audit25 = _compat.audit


def _repair25(fixables, log):
    _compat.audit = lambda dsh_dir, logf: {"items": [], "fixables": fixables, "version": ""}
    try:
        return _compat.repair(_dshdir25, {}, log.append)
    finally:
        _compat.audit = _real_audit25


_log25 = []
_n25 = _repair25([{"kind": "patch_orphan", "old": "keep-me", "dump_count": 0}], _log25)
check("没有 entry 证据时不得注释用户补丁(修前: 依据空转储把有效补丁关掉)",
      _n25 == 0 and _patch25() == _PATCH_SRC25 and any("没有查到 entry" in t for t in _log25),
      str((_n25, _patch25()[:50])))
_log25b = []
_n25b = _repair25([{"kind": "patch_orphan", "old": "keep-me", "dump_count": 2}], _log25b)
_t25b = _patch25()
check("对照: 有 entry 证据时失效条目仍要注释掉并留备份(守卫不得变成一律不修)",
      _n25b == 1 and "# [compat] 已失效条目,自动注释:" in _t25b
      and any(n.startswith("cordis.patch.yml.bak-compat-") for n in os.listdir(_prof25)),
      str((_n25b, _t25b[:60])))
io.open(_PATCH25, "w", encoding="utf-8").write(_PATCH_SRC25)
_real_bak25 = _compat._backup
_compat._backup = lambda p: None
_log25c = []
_n25c = _repair25([{"kind": "patch_orphan", "old": "keep-me", "dump_count": 2}], _log25c)
check("备份失败时不得改写补丁文件(修前: 不查 _backup 返回值直接写)",
      _n25c == 0 and _patch25() == _PATCH_SRC25 and any("备份失败" in t for t in _log25c),
      str((_n25c, _patch25()[:50])))
_compat._backup = _real_bak25

# 25.3b 本机真实形态: cordis.patch.yml 顶层是数组(文件头注释原文如此), 条目里还嵌着别的 id
_REAL_PATCH25 = (
    "# a top-level YAML array of loader patch entries\n"
    "- id: ui-settings-general\n  name: \"@x/ui\"\n  config:\n    welcomeNoticeVersion: 2026-09-28.1\n"
    "- id: llm-pi-ai\n  config:\n    models:\n      - id: iq3_s\n        contextWindow: 128000\n"
    "  name: \"@x/llm\"\n")
io.open(_PATCH25, "w", encoding="utf-8").write(_REAL_PATCH25)
_ids25p, _why25p = _compat._parse_patch_entries(_PATCH25)
check("顶层数组形态必须被认出来(修前对真实文件报\"读不动(顶层不是映射)\", 补丁审计整段没跑)",
      _why25p == "" and _ids25p == ["ui-settings-general", "llm-pi-ai"], str((_ids25p, _why25p[:40])))
check("条目内嵌的 id(config.models 里的 iq3_s)不得当成补丁条目(否则用户模型条目被判失效并注释掉)",
      "iq3_s" not in _ids25p, str(_ids25p))
_rep25r = _audit25('{"config": {"patch": {"entries": [{"id": "ui-settings-general"}, '
                   '{"id": "other-live"}]}}}')
_orph_r25 = [x for x in _rep25r["fixables"] if x["kind"] == "patch_orphan"]
check("数组形态下的失效判定仍只看条目层: 恰好 llm-pi-ai 一条",
      len(_orph_r25) == 1 and _orph_r25[0]["old"] == "llm-pi-ai" and _orph_r25[0]["dump_count"] == 2,
      str(_orph_r25))
_log25r = []
_n25r = _repair25(_orph_r25, _log25r)
_after25r = _patch25()
import yaml as _yaml25
try:
    _doc25r = _yaml25.safe_load(_after25r)
except Exception as _ex25r:
    _doc25r = "EXC:%s" % _ex25r
_ids_left25 = [e.get("id") for e in _doc25r if isinstance(e, dict)] if isinstance(_doc25r, list) else _doc25r
_uncmt25 = [ln for ln in _after25r.splitlines() if ln.strip() and not ln.lstrip().startswith("#")]
_kept25 = _doc25r[0] if isinstance(_doc25r, list) and _doc25r else {}
check("注释失效条目必须连它的续行一起注释(修前只注释 - id 一行, 续行留在原地被上一条目吸收 = 配置搬家)",
      _n25r == 1 and _ids_left25 == ["ui-settings-general"]
      and _kept25.get("config") == {"welcomeNoticeVersion": "2026-09-28.1"}
      and not any(("llm" in ln) or ("iq3_s" in ln) for ln in _uncmt25),
      str((_ids_left25, _kept25.get("config"), [ln[:30] for ln in _uncmt25])))
io.open(_PATCH25, "w", encoding="utf-8").write(_PATCH_SRC25)

# 25.4 market_disabled: 备份失败/读不动都不能算"已清空"
_ST25 = os.path.join(_prof25, ".dsh-market", "state.json")


def _state25(doc):
    with io.open(_ST25, "w", encoding="utf-8") as fh:
        json.dump(doc, fh)


def _state25_read():
    with io.open(_ST25, encoding="utf-8") as fh:
        return fh.read()


_state25({"disabled": ["a", "b"], "keepMe": {"x": 1}})
_compat._backup = lambda p: None
_log25d = []
_n25d = _repair25([{"kind": "market_disabled", "path": _ST25, "count": 2}], _log25d)
_compat._backup = _real_bak25
check("备份失败不得清空 dsh-market disabled 还计成已修复",
      _n25d == 0 and json.loads(_state25_read())["disabled"] == ["a", "b"]
      and any("备份失败" in t for t in _log25d), str((_n25d, _state25_read()[:50])))
io.open(_ST25, "w", encoding="utf-8").write("{ disabled broken json <<")
_log25e = []
_n25e = _repair25([{"kind": "market_disabled", "path": _ST25, "count": 1}], _log25e)
check("读不动的 state.json 不得被重写成骨架(修前: json.load 抛错前已备份但照样 dump 出去)",
      _n25e == 0 and _state25_read().startswith("{ disabled broken json")
      and any("读不动" in t for t in _log25e), str((_n25e, _state25_read()[:40])))
_state25({"disabled": ["a", "b"], "keepMe": {"x": 1}})
_log25f = []
_n25f = _repair25([{"kind": "market_disabled", "path": _ST25, "count": 2}], _log25f)
_st25f = json.loads(_state25_read())
check("对照: 正常时必须清空 disabled 并保留其它键(不得只写一个 disabled)",
      _n25f == 1 and _st25f["disabled"] == [] and _st25f.get("keepMe") == {"x": 1}, str(_st25f))

# 25.5 pinned_writeback: set_bundle_active 返回 (False, …) 时不算已修复
_real_sba25 = _compat.set_bundle_active
_compat.set_bundle_active = lambda p, n, a: (False, "已有插件操作正在进行中")
_log25g = []
_n25g = _repair25([{"kind": "pinned_writeback", "name": "dsh-x"}], _log25g)
check("停用插件返回失败时不得计数为已修复(修前: 不看返回值就 fixed += 1, 复检才发现还在)",
      _n25g == 0 and any("未能再次移除" in t for t in _log25g), str((_n25g, _log25g)))
_compat.set_bundle_active = lambda p, n, a: (True, "")
_log25h = []
_n25h = _repair25([{"kind": "pinned_writeback", "name": "dsh-x"}], _log25h)
_compat.set_bundle_active = _real_sba25
check("对照: 停用成功时仍要计数(守卫不得变成一律不修)", _n25h == 1, str(_n25h))

# 25.6 enforce_pinned 必须与装/卸/激活共用 profile 锁: 它改写的是同一份 package.json
_imb25base = len(_compat.op_imbalance())     # 前面几节故意造过失衡, 只判本节新增的
_write_mani25(["dsh-locked", "dsh-keep"])
_compat.pin_inactive("web", "dsh-locked")
_log25i = []
_holder_done = [False]


def _hold25():
    if _compat.begin_profile_op("web", "安装插件 dsh-y"):
        _holder_done[0] = True
        time.sleep(0.8)
        _compat.end_profile_op("web")


_th25 = threading.Thread(target=_hold25)
_th25.start()
time.sleep(0.2)
_wb25 = _compat.enforce_pinned("web", _log25i.append)
_th25.join()
check("有其它插件操作持锁时不得改写 package.json(修前: 写回本次读到的旧文档, 抹掉并发安装的依赖)",
      _holder_done[0] and _wb25 == [] and "dsh-locked" in _mani25()["dsh"]["profile"]["bundles"]
      and any("有其它插件操作" in t for t in _log25i), str((_wb25, _mani25())))
_wb25b = _compat.enforce_pinned("web", _log25i.append)
_mani25b = _mani25()
check("对照: 无人持锁时锁定回写仍要执行, 且只动被锁定的那一个(其它声明必须保住)",
      _wb25b == ["dsh-locked"] and _mani25b["dsh"]["profile"]["bundles"] == ["dsh-keep"]
      and _mani25b.get("keepMe") == {"x": 1}, str((_wb25b, _mani25b)))
_write_mani25(["dsh-locked", "dsh-keep"])
_compat._backup = lambda p: None
_wb25c = _compat.enforce_pinned("web", _log25i.append)
_compat._backup = _real_bak25
check("备份失败时不得移除锁定包(且不能报成已移除)",
      _wb25c == [] and "dsh-locked" in _mani25()["dsh"]["profile"]["bundles"], str(_wb25c))
check("begin/end 必须成对: enforce_pinned 跑完后不得新增在途登记或锁失衡",
      _compat.inflight_ops() in ([], {}) and len(_compat.op_imbalance()) == _imb25base,
      str((_compat.inflight_ops(), _compat.op_imbalance()[_imb25base:])))

# 25.7 装插件失败的回滚: pnpm 新建的 lock 必须一起删掉(修前那段挂在 return 之后, 是死码)
_tgz25 = os.path.join(_tmp, "dsh-demo-1.2.3.tgz")
_pkgdir25 = os.path.join(_tmp, "pkg25")
os.makedirs(_pkgdir25)
with io.open(os.path.join(_pkgdir25, "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "dsh-demo", "version": "1.2.3"}, fh)
with _tf25.open(_tgz25, "w:gz") as _tfo25:
    _tfo25.add(os.path.join(_pkgdir25, "package.json"), arcname="package/package.json")
_real_pnpmwhich25 = _compat.procman_which_pnpm
_compat.procman_which_pnpm = lambda: "/usr/bin/pnpm"
_write_mani25(["core"], extra={"dependencies": {"old-dep": "1.0.0"}})
_lock25 = os.path.join(_prof25, "pnpm-lock.yaml")


def _add_fail25(base, spec):
    with io.open(os.path.join(base, "pnpm-lock.yaml"), "w", encoding="utf-8") as fh:
        fh.write("lockName: new-from-pnpm\n")
    return False, "模拟: pnpm add 失败(缺对等依赖)"


_real_addspec25 = _compat._pnpm_add_spec
_compat._pnpm_add_spec = _add_fail25
_log25j = []
_ok25j, _msg25j = _compat.install_local_plugin("web", _tgz25, _log25j.append, _dshdir25)
check("装失败必须回滚 package.json 并删掉 pnpm 新建的 lock(修前: 留下一份孤儿 lock 还说\"已回滚\")",
      _ok25j is False and not os.path.isfile(_lock25)
      and _mani25()["dependencies"] == {"old-dep": "1.0.0"},
      str([(_msg25j or "")[:120], os.path.isfile(_lock25)]))
with io.open(_lock25, "w", encoding="utf-8") as fh:
    fh.write("lockName: pre-existing\n")
_log25k = []
_ok25k, _msg25k = _compat.install_local_plugin("web", _tgz25, _log25k.append, _dshdir25)
_lock_txt25 = io.open(_lock25, encoding="utf-8").read().strip() if os.path.isfile(_lock25) else "(没了)"
check("原本就有 lock 时必须写回原内容而不是删掉(删掉等于抹掉用户的既有解析结果)",
      _lock_txt25 == "lockName: pre-existing", str([(_msg25k or "")[:100], _lock_txt25]))
if os.path.isfile(_lock25):
    os.remove(_lock25)              # 本次要测的是"原本没有 lock, pnpm 现场新建了一份"
_real_osremove25 = _compat.os.remove


def _guard_remove25(path, *a, **k):
    if str(path).endswith("pnpm-lock.yaml"):
        raise OSError(13, "Permission denied")
    return _real_osremove25(path, *a, **k)


_compat.os.remove = _guard_remove25
_log25l = []
_ok25l, _msg25l = _compat.install_local_plugin("web", _tgz25, _log25l.append, _dshdir25)
_compat.os.remove = _real_osremove25
check("lock 删不掉时必须说出来(不能只报\"已回滚 package.json/lock\"就完事)",
      _ok25l is False and os.path.isfile(_lock25) and "孤儿 lock" in (_msg25l or ""),
      str((_msg25l or "")[:160]))
os.remove(_lock25)
_compat._pnpm_add_spec = _real_addspec25
_compat.procman_which_pnpm = _real_pnpmwhich25

# 25.7b 一次上游查询的预算必须在自己结束时关掉(线程局部, 留着就是下一段的"突然预算用尽")
_rel25 = {"tag_name": "b12110", "assets": [
    {"name": "llama-b12110-bin-ubuntu-vulkan-x64.tar.gz", "size": 100,
     "browser_download_url": "https://github.com/ggml-org/llama.cpp/releases/download/b12110/"
                             "llama-b12110-bin-ubuntu-vulkan-x64.tar.gz", "digest": "sha256:" + "a" * 64}]}
_real_hg25 = toolchain.http_get
toolchain.http_get = lambda url, timeout=10, binary=False: json.dumps(_rel25)
try:
    _rel25r = toolchain.fetch_latest_llama_release("ggml-org/llama.cpp", "vulkan", None)
    _left25 = toolchain._deadline_for(25.0) - time.time()
finally:
    toolchain.http_get = _real_hg25
check("查询结束必须关掉线程内预算: 下一段网络动作要能用自己完整的窗口(而不是继承旧截止)",
      _rel25r["build"] == 12110 and _left25 > 24.0 and not toolchain._budget_out(),
      str((_rel25r["build"], round(_left25, 2), toolchain._budget_out())))

# 25.8 Node 环境: 版本管理器目录层级、版本比较、校验表次序、失败不许报成功
_home25 = os.path.join(_tmp, "home25")
_lbin25 = os.path.join(_home25, ".local", "bin")
_llib25 = os.path.join(_home25, ".local", "lib")
os.makedirs(_lbin25)
_real_home_env25 = os.environ.get("HOME")
_real_lbin25, _real_llib25 = nodetool.LOCAL_BIN, nodetool.LOCAL_LIB
_real_pnpm_path25, _real_detect25 = nodetool._pnpm_path, nodetool.detect
_real_v24_25, _real_up25 = nodetool.latest_v24, nodetool.urllib.request.urlopen
_real_cands25 = nodetool._node_candidates
_real_which25 = nodetool.procman.which
nodetool.procman.which = lambda name: None   # 真机 PATH 里的 node/pnpm 不能混进本节候选
nodetool.LOCAL_BIN, nodetool.LOCAL_LIB = _lbin25, _llib25
os.environ["HOME"] = _home25


def _mk_exe25(path, out):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with io.open(path, "w", encoding="utf-8") as fh:
        fh.write("#!/bin/sh\n" + (out.strip() and 'echo %s' % out.strip() or "exit 0") + "\n")
    os.chmod(path, 0o755)


_pnpm25 = os.path.join(_lbin25, "pnpm")
_mk_exe25(_pnpm25, "9.9.9")
nodetool._pnpm_path = lambda: _pnpm25
_nvm_old25 = os.path.join(_home25, ".nvm", "versions", "node", "v24.9.9", "bin", "node")
_nvm_new25 = os.path.join(_home25, ".nvm", "versions", "node", "v24.10.3", "bin", "node")
_fnm25 = os.path.join(_home25, ".local", "share", "fnm", "node-versions", "v24.11.1",
                      "installation", "bin", "node")
for _p25, _v25 in ((_nvm_old25, "v24.9.9"), (_nvm_new25, "v24.10.3"), (_fnm25, "v24.11.1")):
    _mk_exe25(_p25, _v25)
_c25 = nodetool._node_candidates()
check("nvm/fnm 的真实三层布局必须被认出来(修前层级错位: 用 nvm 的机器永远显示未装 Node)",
      _nvm_old25 in _c25 and _nvm_new25 in _c25 and _fnm25 in _c25,
      str([c for c in _c25 if "nvm" in c or "fnm" in c]))
_st25d = nodetool.detect(force=True)
check("多个 24+ 候选时必须取版本最高的(修前取候选表最前的: 面板报旧版本, 一键安装每次判\"不是最新\")",
      _st25d["node24"]["version"] == "v24.11.1" and _st25d["meets"] is True, str(_st25d["node24"]))
check("版本比较必须按段做整数比(修前字符串比会判 v24.10.0 < v24.9.9, 永远收敛不了)",
      nodetool._vkey("v24.10.0") > nodetool._vkey("v24.9.9") and "v24.10.0" < "v24.9.9",
      str((nodetool._vkey("v24.10.0"), nodetool._vkey("v24.9.9"))))


class _Resp25:
    def __init__(self, data):
        self._d, self._pos = data, 0

    def read(self, n=-1):
        if self._pos >= len(self._d):
            return b""
        step = n if (n and n > 0) else len(self._d)
        chunk = self._d[self._pos:self._pos + step]
        self._pos += len(chunk)
        return chunk

    def __enter__(self):
        return self

    def __exit__(self, *a):
        return False


_opened25 = []


def _net_fail25(req, timeout=30, *a, **k):
    _opened25.append(getattr(req, "full_url", str(req)))
    raise IOError("不该联网")


def _st_stub25(node_v, node_path, unknown=False):
    def _f(force=False):
        return {"node24": {"path": node_path, "version": node_v},
                "any_node": {"path": node_path, "version": node_v},
                "pnpm": {"path": _pnpm25, "version": "9.9.9"},
                "meets": bool(node_v), "version_unknown": unknown}
    return _f


# 本机比上游最新 v24 更新: 不得降级(修前用 cur_v != latest_v, 装了 v25 会被降级成 v24)
nodetool.urllib.request.urlopen = _net_fail25
nodetool.latest_v24 = lambda: ("https://registry.npmmirror.com/-/binary/node", "v24.9.9")
nodetool.detect = _st_stub25("v25.1.0", _nvm_new25)
_log25n = []
_ok25n, _msg25n = nodetool.install_node_env(_log25n.append)
check("本机比上游最新 v24 更新时不得降级重装, 且要说明为什么不装",
      not _opened25 and _ok25n is True and any("不降级" in t for t in _log25n),
      str((list(_opened25), _ok25n, _msg25n)))
# 需要装但校验表取不到: 一个 tarball 都不许下(修前每个镜像各下 ~50MB 才发现取不到表)
_opened25.clear()
nodetool.latest_v24 = lambda: ("https://nodejs.org/dist", "v24.10.3")
nodetool.detect = _st_stub25("v24.9.9", _nvm_old25)
_log25s = []
_ok25s, _msg25s = nodetool.install_node_env(_log25s.append)
check("SHA-256 校验表取不到时必须直接失败且完全不下载(修前: 先下完再说, 两源各白下一遍)",
      _ok25s is False and not any(".tar.xz" in u for u in _opened25)
      and all("SHASUMS256.txt" in u for u in _opened25) and "取不到" in (_msg25s or ""),
      str((list(_opened25), (_msg25s or "")[:80])))
# 真下载真校验真解压: 校验表只取一次, 两个镜像共用同一个期望哈希
shutil.rmtree(os.path.join(_home25, ".nvm"), ignore_errors=True)
shutil.rmtree(os.path.join(_home25, ".local", "share", "fnm"), ignore_errors=True)
_nodepkg25 = os.path.join(_tmp, "nodepkg25", "node-v24.10.3-linux-x64", "bin")
os.makedirs(_nodepkg25)
_mk_exe25(os.path.join(_nodepkg25, "node"), "v24.10.3")
_targz25 = os.path.join(_tmp, "node-v24.10.3-linux-x64.tar.xz")
with _tf25.open(_targz25, "w:xz") as _tfo25:
    _tfo25.add(os.path.join(_nodepkg25, "node"),
               arcname="node-v24.10.3-linux-x64/bin/node")
_tbytes25 = open(_targz25, "rb").read()
_sha_good25 = _hashlib25.sha256(_tbytes25).hexdigest()
_table25 = ("%s  node-v24.10.3-linux-x64.tar.xz\n" % _sha_good25).encode()
_after_dl25 = [False]


def _net_ok25(req, timeout=30, *a, **k):
    u = getattr(req, "full_url", str(req))
    _opened25.append(u)
    if "SHASUMS256.txt" in u:
        return _Resp25(_table25)
    if u.endswith("node-v24.10.3-linux-x64.tar.xz"):
        _after_dl25[0] = True          # 装完之后要让 detect 走真检测
        return _Resp25(_tbytes25)
    raise IOError("不该请求 %s" % u)


def _det25(force=False):
    return _real_detect25(force=True) if _after_dl25[0] else _st_stub25("v24.9.9", None)(force)


_opened25.clear()
nodetool.urllib.request.urlopen = _net_ok25
nodetool.latest_v24 = lambda: ("https://registry.npmmirror.com/-/binary/node", "v24.10.3")
nodetool.detect = _det25
_log25t = []
_ok25t, _msg25t = nodetool.install_node_env(_log25t.append)
check("一键安装必须真跑通: 校验通过后解压、软链进 ~/.local/bin, 结尾报的版本号是真检测出来的",
      _ok25t is True and _msg25t == "Node v24.10.3 + pnpm 9.9.9 就绪"
      and os.path.islink(os.path.join(_lbin25, "node")), str((_ok25t, _msg25t)))
check("校验表只取一次且与下载源无关(修前挂在每个镜像尝试内部, 每源各取一遍)",
      sum(1 for u in _opened25 if "SHASUMS" in u) == 1
      and sum(1 for u in _opened25 if u.endswith(".tar.xz")) == 1, str(list(_opened25)))
# node 在但跑不动(node -v 无输出): pnpm 一侧早有守卫, node 一侧修前会报 "Node None … 就绪"
_silent25 = os.path.join(_lbin25, "node")
if os.path.islink(_silent25) or os.path.exists(_silent25):
    os.remove(_silent25)
_mk_exe25(_silent25, "")
_opened25.clear()
nodetool.detect = lambda force=False: {"node24": {"path": _silent25, "version": None},
                                       "any_node": {"path": _silent25, "version": None},
                                       "pnpm": {"path": _pnpm25, "version": "9.9.9"},
                                       "meets": False, "version_unknown": True}
_log25u = []
_ok25u, _msg25u = nodetool.install_node_env(_log25u.append)
check("node 版本探测不到时不得报就绪(修前: 返回 True + \"Node None + pnpm 9.9.9 就绪\", 面板一片绿)",
      _ok25u is False and "未能验证" in (_msg25u or "") and not _opened25, str((_ok25u, _msg25u)))
_mk_exe25(_silent25, "v24.10.3")
nodetool.detect = lambda force=False: {"node24": {"path": _silent25, "version": "v24.10.3"},
                                       "any_node": {"path": _silent25, "version": "v24.10.3"},
                                       "pnpm": {"path": _pnpm25, "version": "9.9.9"},
                                       "meets": True, "version_unknown": False}
_log25v = []
_ok25v, _msg25v = nodetool.install_node_env(_log25v.append)
check("对照: node 能报出版本时仍要判就绪(不得把新守卫变成一律失败)",
      _ok25v is True and _msg25v == "Node v24.10.3 + pnpm 9.9.9 就绪", str((_ok25v, _msg25v)))
nodetool.urllib.request.urlopen = _real_up25
nodetool.detect, nodetool.latest_v24 = _real_detect25, _real_v24_25
nodetool._pnpm_path, nodetool._node_candidates = _real_pnpm_path25, _real_cands25
nodetool.LOCAL_BIN, nodetool.LOCAL_LIB = _real_lbin25, _real_llib25
nodetool.procman.which = _real_which25
os.environ["HOME"] = _real_home_env25
_compat.profile_dir, _compat.dsh_home = _real_pdir25, _real_dshome25
check("25 收尾: 被测模块的接缝必须全部换回真值(否则后面的节会被静默改变行为)",
      _compat.profile_dir("web") != _prof25 and nodetool.LOCAL_BIN == _real_lbin25
      and os.environ.get("HOME") == _real_home_env25 and nodetool.procman.which is _real_which25,
      str((_compat.profile_dir("web"), nodetool.LOCAL_BIN)))



# --------------------------------- 26. 第十七轮(全量 review 回归) --
# 本节断言对应第十七轮逐行 review 的实锤: ①插件激活/豁免被 profile 对象打穿成 500;
# ②前端 12s 默认超时 vs 服务端分钟级操作(修前 DSH 更新/插件升级/检索点了必然"前端先弃单");
# ③重建脚本裸 pnpm(GNOME 自启 PATH 不含 ~/.local/bin ⇒ 重建恒失败); ④转换器并发与目录校验;
# ⑤updates 本地版本探测与工具链页自相矛盾。反向对照 = git show HEAD(修前)副本。
import importlib.util as _isp26
import re as _re26
import subprocess as _sp26

_old_dir26 = os.path.expanduser("~/probe_r17/old")
os.makedirs(_old_dir26, exist_ok=True)
# 对照基准必须**钉死在修复前的提交**(c823951 = 第十七轮之前): 写 HEAD 的话, 修完一提交
# HEAD 就变成了"修后", 下一次跑全套时对照全体失效(修前副本 == 修后代码, 六条对照全红/全绿失义)。
_OLD_REF26 = "c823951"
for _mod26 in ("main.py", "core.py", "updates.py", "toolchain.py", "webui/app.js"):
    _dst26 = os.path.join(_old_dir26, _mod26.replace("/", "_"))
    _sp26.run(["git", "show", "%s:./%s" % (_OLD_REF26, _mod26)], stdout=open(_dst26, "w"),
              cwd=APP, check=True)


def _load_old26(fname, as_name):
    """把修前副本当独立模块加载(模块级副作用与真模块同构, 自检早已在隔离 HOME 里)。"""
    spec = _isp26.spec_from_file_location(as_name, os.path.join(_old_dir26, fname))
    mod = _isp26.module_from_spec(spec)
    sys.modules[as_name] = mod
    spec.loader.exec_module(mod)
    return mod


# 26.1 插件激活/豁免: 前端发的是 profile **对象**, 端点必须归一成 profile 名
_pdir26b = os.path.join(_tmp, "prof26")
_dhome26 = os.path.join(_tmp, "dshome26")
os.makedirs(os.path.join(_dhome26, "profiles", "web"), exist_ok=True)
with io.open(os.path.join(_dhome26, "profiles", "web", "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "profile-web", "dsh": {"profile": {"bundles": ["dsh-a", "dsh-b"]}},
               "dependencies": {}}, fh)
_real_pdir26, _real_dh26 = _compat.profile_dir, _compat.dsh_home
_compat.profile_dir = lambda p="web": os.path.join(_dhome26, "profiles", "web")
_compat.dsh_home = lambda: _dhome26
try:
    _r26a = main.api_plugins_set_active({"profile": {"DshDir": "/x"}, "name": "dsh-a", "active": False})
    _mani26 = json.load(io.open(os.path.join(_dhome26, "profiles", "web", "package.json"), encoding="utf-8"))
    _pinned26 = json.load(io.open(os.path.join(_dhome26, "pinned_plugins.json"), encoding="utf-8")) \
        if os.path.isfile(os.path.join(_dhome26, "pinned_plugins.json")) else {}
    check("激活/停用端点收到 profile 对象时必须归一成 web profile(修前透传 dict → profile_dir 抛 ValueError → 500)",
          _r26a.get("ok") is True and _mani26["dsh"]["profile"]["bundles"] == ["dsh-b"]
          and "dsh-a" in (_pinned26.get("web") or []),
          str((_r26a, _mani26["dsh"]["profile"]["bundles"])))
    _r26b = main.api_plugins_exempt({"profile": {"DshDir": "/x"}, "name": "dsh-a", "version": "1.2.3"})
    _compat26 = json.load(io.open(os.path.join(_dhome26, "profiles", "web", "compatibility.json"),
                                  encoding="utf-8")) if _r26b.get("ok") else {}
    check("豁免端点同理(修前同型 500, 豁免从来写不进去)",
          _r26b.get("ok") is True and _compat26.get("dsh-a") == ["1.2.3"], str((_r26b, _compat26)))
    _r26c = main.api_plugins_set_active({"profile": {}, "name": "dsh-never-in-bundles", "active": False})
    _pinned26c = json.load(io.open(os.path.join(_dhome26, "pinned_plugins.json"), encoding="utf-8")) \
        if os.path.isfile(os.path.join(_dhome26, "pinned_plugins.json")) else {}
    check("停用一个本就不在 bundles 的插件也必须落锁定(修前回\"已停用并锁定\"却不写锁定名单, 卸载流程的第一步静默落空)",
          _r26c.get("ok") is True and "dsh-never-in-bundles" in (_pinned26c.get("web") or []),
          str((_r26c, _pinned26c)))
    _old_main26 = _load_old26("main.py", "old_main_r17")
    _raised26 = None
    try:
        _old_main26.api_plugins_set_active({"profile": {"DshDir": "/x"}, "name": "dsh-a", "active": False})
    except Exception as _ex26:
        _raised26 = "%s: %s" % (type(_ex26).__name__, str(_ex26)[:40])
    check("对照(修前副本): 同一请求必须抛异常(= 线上表现为 500; dict 透传在 profile_dir/pin 两处都会炸)",
          bool(_raised26), "修前竟然没炸?")
finally:
    _compat.profile_dir, _compat.dsh_home = _real_pdir26, _real_dh26

# 26.2 前端慢调用超时必须与服务端最坏路径同量级(12s 默认 = 前端先弃单)
_js26 = io.open("webui/app.js", encoding="utf-8").read()
_JS_MIN26 = {"update/do": 600000, "dsh/plugins/upgrade": 600000, "dsh/plugins/uninstall": 600000,
             "dsh/plugins/install_local": 900000, "dsh/compat/repair": 240000, "dsh/compat": 180000,
             "update/check": 30000, "toolchains/check_update": 30000, "search": 45000,
             "node/status": 30000, "dsh/stop": 20000, "llama/stop": 20000}
_bad26 = []
for _path26, _min26 in _JS_MIN26.items():
    for _stmt26 in _re26.findall(r'api\("%s"[^;]*;' % _re26.escape(_path26), _js26):
        _tos26 = [int(x) for x in _re26.findall(r",\s*(\d{4,})\s*\)", _stmt26)]
        if not _tos26 or max(_tos26) < _min26:
            _bad26.append((_path26, _tos26))
check("前端每个慢端点都必须带与服务端最坏路径同量级的 timeoutMs(修前 12s 默认在 git pull/pnpm 面前先弃单)",
      not _bad26, str(_bad26))
check("兼容性检查弹窗必须把修复端点接进 UI(按钮叫\"检查/修复\"但修复此前无入口)",
      "dsh/compat/repair" in _js26, "app.js 里没有 compat/repair 调用")
_old_js26 = io.open(os.path.join(_old_dir26, "webui_app.js"), encoding="utf-8").read()
_old_bad26 = []
for _path26, _min26 in _JS_MIN26.items():
    for _stmt26 in _re26.findall(r'api\("%s"[^;]*;' % _re26.escape(_path26), _old_js26):
        _tos26 = [int(x) for x in _re26.findall(r",\s*(\d{4,})\s*\)", _stmt26)]
        if not _tos26 or max(_tos26) < _min26:
            _old_bad26.append(_path26)
check("对照(修前副本): 同一判定必须报出缺超时的调用(修前只有两个 check_update 带 30s)",
      len(_old_bad26) >= 10, str(sorted(set(_old_bad26))))

# 26.3 重建脚本必须用绝对路径的 pnpm/node, 缺失时显式失败(不 spawn)
_scr26 = core.DshRunner._rebuild_script("/dsh/dir", "/x/pnpm", "/x/node")
check("重建脚本必须引用绝对路径的 pnpm/node(修前裸 pnpm, GNOME 自启 PATH 不含 ~/.local/bin ⇒ 恒失败)",
      "/x/pnpm clean" in _scr26 and "/x/pnpm build:lib" in _scr26
      and "node_modules/vite/bin/vite.js" in _scr26 and "\npnpm " not in _scr26, str(_scr26[:120]))
_dshdir26 = os.path.join(_tmp, "dshdir26")
os.makedirs(os.path.join(_dshdir26, "apps", "cli"), exist_ok=True)
_dr26 = core.DshRunner(core.LogHub(), {"defs": []})
_real_head26 = core.DshRunner.git_head
_real_abs26 = core._abs_exe
core.DshRunner.git_head = staticmethod(lambda d: "a" * 40)
core._abs_exe = lambda name: None
try:
    _ok26r, _msg26r = _dr26.rebuild({"DshDir": _dshdir26}, None)
finally:
    core.DshRunner.git_head = _real_head26
    core._abs_exe = _real_abs26
check("pnpm/node 都找不到时重建必须显式失败且不启动构建(修前直接 spawn 然后日志报 command not found)",
      _ok26r is False and "pnpm" in (_msg26r or "") and _dr26.status != "rebuilding",
      str((_ok26r, _msg26r)))
# 26.3b 成功路径必须真跑到脚本落盘(事故: rebuild 里裸调 _rebuild_script, 静态方法名
# 不在模块作用域 → 每次点重建都 NameError, 而上面那条只走"找不到 pnpm"的早退分支碰不到)
_dr26b = core.DshRunner(core.LogHub(), {"defs": []})
_scr26b = os.path.join(_tmp, "rebuild26b.sh")
_log26b = os.path.join(_tmp, "rebuild26b.log")
_spawned26b = []
_saved26b = (core.DSH_REBUILD_SCRIPT, core.DSH_REBUILD_LOG, core._abs_exe,
             core.subprocess.Popen, core.DshRunner.git_head)
core.DSH_REBUILD_SCRIPT, core.DSH_REBUILD_LOG = _scr26b, _log26b
core._abs_exe = lambda name: "/usr/bin/" + name
core.subprocess.Popen = lambda *a, **k: _spawned26b.append(a)
core.DshRunner.git_head = staticmethod(lambda d: "b" * 40)
try:
    _ok26b, _msg26b = _dr26b.rebuild({"DshDir": _dshdir26}, None)
finally:
    _dr26b.rebuild_stop.set()
    (core.DSH_REBUILD_SCRIPT, core.DSH_REBUILD_LOG, core._abs_exe,
     core.subprocess.Popen, core.DshRunner.git_head) = _saved26b
check("重建成功路径: 脚本必须真写入并以 bash 启动(修前 NameError: _rebuild_script)",
      _ok26b is True and _msg26b is None and _dr26b.status == "rebuilding"
      and os.path.isfile(_scr26b) and "/usr/bin/pnpm clean" in io.open(_scr26b, encoding="utf-8").read()
      # 重建前置闸(2026-12-09)在 rebuild 里多一次 git status, 测试替身会把它一并记下
      # (替身返回 None → 闸走 fail-open)——断言改为"bash 在 spawn 之列", 意图不变
      and _spawned26b and any(sp and sp[0] == ["bash", _scr26b] for sp in _spawned26b),
      str((_ok26b, _msg26b, _dr26b.status, _spawned26b)))
# 26.3c fail-open 必须留痕(OCR Low-1): 上面的替身 Popen 返回 None → 闸的 git status
#       抛 TypeError → except 分支放行——这条真实路径顺带钉住"放行有排查记录"。
_ring26c = [t for (_s26c, _lv26c, t) in _dr26b.hub.ring if "前置闸检查异常" in t]
check("26.3c 前置闸 fail-open 必须留痕(安全闸因环境异常失效要有排查记录, 不静默放行)",
      len(_ring26c) >= 1 and "TypeError" in _ring26c[0], str(_ring26c[-1:])[:160])
_old_core26 = _load_old26("core.py", "old_core_r17")
_old_core_src26 = io.open(os.path.join(_old_dir26, "core.py"), encoding="utf-8").read()
check("对照(修前副本): 脚本模板是裸 pnpm 且没有可测的 _rebuild_script",
      not hasattr(_old_core26.DshRunner, "_rebuild_script")
      and '"pnpm clean"' in _old_core_src26 and "_rebuild_script" not in _old_core_src26,
      "修前副本内容不符合预期")

# 26.3c 重建进度必须真衔接(事故: 只放行 "===/EXITCODE" 行, build:lib 那 6 分钟屏幕全静默,
#       用户以为卡死)。真跑一遍 _poll_rebuild: 增量喂日志, 断言步骤/错误/心跳都到了 hub。
_log26c = os.path.join(_tmp, "rebuild26c.log")
_open26c = io.open(_log26c, "w", encoding="utf-8")
_dr26c = core.DshRunner(core.LogHub(), {"defs": []})
_lines26c = []
_old_dr26c_hublog = _dr26c.hub.log
_dr26c.hub.log = lambda t, *a, **k: _lines26c.append(t)
_real_beat26c = core.REBUILD_BEAT
_old_bs_save26c = core.state.save_build_state
core.state.save_build_state = lambda h: None
core.REBUILD_BEAT = 0.1
core.DSH_REBUILD_LOG = _log26c
try:
    _open26c.write("=== 1/3 pnpm clean ===\ncleaned ok\n")
    _open26c.flush()
    _th26c = threading.Thread(target=_dr26c._poll_rebuild, args=("h26c", None), daemon=True)
    _th26c.start()
    time.sleep(0.6)
    _open26c.write("=== 2/3 pnpm build:lib ===\n" + "\n".join(
        "transforming %d files" % i for i in range(50))
        + "\nERR_PNPM_RECURSIVE_RUN_FIRST_FAIL\n")
    _open26c.flush()
    time.sleep(0.6)
    _open26c.write("=== 3/3 vite build ===\nbuilt\n")
    _open26c.flush()
    time.sleep(0.6)
    _open26c.write("EXITCODE:0\n")
    _open26c.flush()
    _th26c.join(5)
finally:
    core.REBUILD_BEAT = _real_beat26c
    core.state.save_build_state = _old_bs_save26c
    _dr26c.hub.log = _old_dr26c_hublog
    _open26c.close()
_j26c = "\n".join(_lines26c)
check("重建进度: 三个步骤标记都必须即时上报",
      all(x in _j26c for x in ("=== 1/3 pnpm clean ===", "=== 2/3 pnpm build:lib ===",
                               "=== 3/3 vite build ===")) and "EXITCODE:0" in _j26c, _j26c[:400])
check("重建进度: 必须有周期心跳(修前 build:lib 全程 6 分钟零输出, 看着像卡死)",
      any("进度:" in t and "新增输出" in t and "最近:" in t for t in _lines26c), _j26c[:500])
check("重建进度: 错误行放行但逐行普通输出不得刷屏(50 行只留最近一行)",
      any("ERR_PNPM_RECURSIVE_RUN_FIRST_FAIL" in t and "⚠" in t for t in _lines26c)
      and sum(1 for t in _lines26c if "transforming" in t) <= 1, _j26c[:500])
check("重建进度: 完成后状态归 stopped 且线程真退出",
      _dr26c.status == "stopped" and not _th26c.is_alive(), str(_dr26c.status))

# 26.3d 「另存为」= 服务端落盘(修前是 blob+a.download, WebKit2 WebView 里点了毫无反应)
_exp_dir = os.path.join(_tmp, "exp26d")
os.makedirs(_exp_dir, exist_ok=True)
_exp1 = main.api_config_export({"config": {"Profiles": {"p": {}}, "CurrentProfile": "p"},
                                "dir": _exp_dir, "name": "备份"})
_exp_p = os.path.join(_exp_dir, "备份.json")
check("config/export 必须真写出 JSON(修前 WebKit 里下载根本不生效)",
      _exp1.get("ok") is True and os.path.isfile(_exp_p)
      and json.load(io.open(_exp_p, encoding="utf-8"))["CurrentProfile"] == "p", str(_exp1))
_exp2 = main.api_config_export({"config": {"Profiles": {}}, "dir": _exp_dir, "name": "备份.json"})
check("config/export 默认不得覆盖同名文件(要如实报 exists)",
      _exp2.get("error") and _exp2.get("exists") is True
      and json.load(io.open(_exp_p, encoding="utf-8"))["CurrentProfile"] == "p", str(_exp2))
_exp3 = main.api_config_export({"config": {"Profiles": {}, "CurrentProfile": "新"},
                                "dir": _exp_dir, "name": "备份.json", "overwrite": True})
check("config/export 勾选覆盖后必须写入新内容",
      _exp3.get("ok") is True
      and json.load(io.open(_exp_p, encoding="utf-8"))["CurrentProfile"] == "新", str(_exp3))
for _bad, _why in (({"name": "a/b.json", "dir": _exp_dir}, "含路径分隔符"),
                   ({"name": "x.json", "dir": os.path.join(_exp_dir, "nope")}, "目录不存在")):
    _badin = dict(_bad); _badin["config"] = {"Profiles": {}}
    check("config/export 拒绝 %s 的请求" % _why,
          "error" in main.api_config_export(_badin), str(_bad))
check("前端「另存为」必须改走服务端 config/export(不再依赖 blob 下载)",
      'api("config/export"' in io.open(os.path.join(APP, "webui", "app.js"), encoding="utf-8").read(),
      "app.js 仍用 blob+a.download")

# 26.4 转换器: 并发拒绝 + 目录校验 + 真假启动可区分
_cv26 = main.CONVERTER
_cb26 = []
_real_run26 = _cv26.running
_cv26.running = True
try:
    _busy26 = _cv26.start("/tmp/whatever26", "f16", lambda p: _cb26.append(p))
finally:
    _cv26.running = _real_run26
check("已有转换在跑时必须拒绝第二次(修前两条流水线写同一个 out_file 互相截断)",
      _busy26 is False and not _cb26, str((_busy26, _cb26)))
_bad_dir26 = os.path.join(_tmp, "no-such-dir-26")
_ok26c = _cv26.start(_bad_dir26, "f16", lambda p: _cb26.append(p))
check("目录不存在时必须显式失败并回调 None(修前 shutil.disk_usage 抛 FileNotFoundError → 500)",
      _ok26c is False and _cb26 == [None], str((_ok26c, _cb26)))
_old_conv26 = _old_core26.Converter(core.LogHub())
_old_conv26.find_convert_script = lambda: "/x/convert_hf_to_gguf.py"   # 钉住探针, 让对照走到 disk_usage
_old_raise26 = False
try:
    _old_conv26.start(_bad_dir26, "f16", lambda p: None)
except Exception:
    _old_raise26 = True
check("对照(修前副本): 同一调用必须抛异常(= 线上 500)",
      _old_raise26, "修前竟然没炸?")
_real_start26 = main.CONVERTER.start


class _StubConv26:
    def __init__(self, ret):
        self.ret = ret

    def start(self, *a, **k):
        return self.ret


main.CONVERTER = _StubConv26(False)
_r26s = main.api_llama_start({"profile": {"ModelPath": ""}, "confirm": {"convert_dir": "/x", "done": True}})
main.CONVERTER = _StubConv26(True)
_r26s2 = main.api_llama_start({"profile": {"ModelPath": ""}, "confirm": {"convert_dir": "/x", "done": True}})
main.CONVERTER = _real_start26
check("转换没排上时 llama/start 必须回 started:false(修前恒回 converting:true, 前端白等)",
      _r26s.get("started") is False and _r26s.get("error")
      and _r26s2.get("started") is True and _r26s2.get("converting") is True,
      str((_r26s, _r26s2)))

# 26.5 updates 本地版本探测认得 build/bin 布局(与工具链页同一口径)
_bin26 = os.path.join(_tmp, "llama-dir26", "build", "bin")
os.makedirs(_bin26)
with io.open(os.path.join(_bin26, "llama-server"), "w", encoding="utf-8") as fh:
    fh.write("#!/bin/sh\necho 'version: 0.1 (build 1234)'\n")
os.chmod(os.path.join(_bin26, "llama-server"), 0o755)
_lv26 = updates.llama_local_version(os.path.join(_tmp, "llama-dir26"))
_old_upd26 = _load_old26("updates.py", "old_updates_r17")
_lv26o = _old_upd26.llama_local_version(os.path.join(_tmp, "llama-dir26"))
check("build/bin 布局的安装必须能报出本地 build(修前只看 <dir>/llama-server, 报\"跑不出 build 号\")",
      _lv26 == 1234 and _lv26o is None, str((_lv26, _lv26o)))

# 26.6 并发更新的解压目录名带 pid(同 build 号的两个变体不再互删现场)
_tc_src26 = io.open("toolchain.py", encoding="utf-8").read()
_tc_old26 = io.open(os.path.join(_old_dir26, "toolchain.py"), encoding="utf-8").read()
check("解压目录名必须含 pid(修前 extract_<build> 固定名, 两个变体并发更新同一 build 会互删现场)",
      "extract_%d_%d" in _tc_src26 and 'extract_%d"' in _tc_old26,
      "toolchain.py 解压目录名形态不对")
# --------------------------------- 27. 第十八轮(曲线紊乱 / 标题层级) --
# 27.1 CPU/内存采样的"双层解包": _read_cpu_times 返回的已是 (total, cores), 再解包一层
#      会让第二拍起 util() 对 tuple 减法抛 TypeError → except 把 CPU/内存整块打回 0。
#      独立进程只跑一拍发现不了 —— 必须**连跑两拍**再断言。
import time as _t27
_c1 = monitor.cpu_mem_usage()
_t27.sleep(1.1)
_c2 = monitor.cpu_mem_usage()
check("CPU/内存采样第二拍必须仍是真值(修前双层解包, 第二拍起 TypeError → 永远显示 0)",
      _c2["mem_used"] > 0 and _c2["mem_total"] > 0 and len(_c2["cpu_cores"]) > 0,
      str((_c2["cpu"], _c2["mem_used"], len(_c2["cpu_cores"]))))
check("对照: 第一拍 cpu 允许是 0(首拍无差分基线), 但 mem 必须为真",
      _c1["mem_used"] > 0, str(_c1))
# 27.2 图表面积必须按 null 段独立闭合(修前把多段 path 首尾连成大多边形, 跨缺口画大斜面)
_js27 = io.open("webui/app.js", encoding="utf-8").read()
check("drawSpark/drawTrend 的面积必须按段闭合(跨 null 不得直连)",
      _js27.count("for (const sg of segs)") == 2
      and "dLine + `L ${last[0].toFixed(2)}" not in _js27
      and "dArea = dLine +" not in _js27, str(_js27.count("for (const sg of segs)")))
# 27.3 参数导航标题层级契约: 组标题(accent/14px)与子组(缩进/13px #c9d1d9)、面包屑分组着色
#      (字号对齐 CS 0b71221 石板阶梯: 小标题 14 / 正文 13; CS BuildParamGroups 同规格)
_css27 = io.open("webui/style.css", encoding="utf-8").read()
check("参数导航的组/子组标题必须有层级样式(14px accent 组标题 + 缩进 13px 子组)",
      ".navGrpTitle { font-size: 14px" in _css27 and "var(--tone-info)" in _css27
      and ".navGrpTitle:first-child" in _css27 and "margin-left: 12px" in _css27
      and "font-size: 13px; color: #c9d1d9" in _css27
      and ".breadcrumb .bcGrp" in _css27 and ".breadcrumb .bcSub" in _css27,
      "style.css 层级样式缺失")
check("通知条四级必须低饱和暗底+专属描边/图标色(CS ShowNotice 同表, Error 才暗红)",
      "#102a1e" in _css27 and "#272114" in _css27 and "#2d1518" in _css27
      and "#9e6a03" in _css27 and "#8b2d2d" in _css27 and "#f85149" in _css27
      and "#d29922" in _css27 and "ms: 10000" in _js27 and "ms: 18000" in _js27
      and "ms: 25000" in _js27, "通知条分级配色未对齐")
check("面包屑必须按层级输出结构化 span(组名/分隔/子组/计数)",
      'class="bcGrp"' in _js27 and 'class="bcSep"' in _js27
      and 'class="bcSub"' in _js27 and 'class="bcCnt"' in _js27, "app.js 面包屑未分层")

# 27.4 维护工具审计项对齐(第十九轮): 报告带 cat/probes/counts, 豁免/链接可判可修。
# 接缝必须**本节自管**(patch profile_dir + dsh_home 两个属性, 用完恢复): 借用第 5 节
# 泄漏的 lambda 会把审计/修复打到别人夹具甚至真实 profile 上(本轮实测: 27.4 第一次
# 跑就借泄漏接缝在真实 profile 上产出 stale_lock/bundle_remove 误报)。
_write_mani25(["dsh-base"])                      # 声明一个装不上的 bundle → bundle 已失效
os.makedirs(os.path.join(_dshdir25, "node_modules", "@x", "pkg27"), exist_ok=True)
with io.open(os.path.join(_dshdir25, "node_modules", "@x", "pkg27", "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "@x/pkg27", "version": "1.0.0"}, fh)
_real_pdir27, _real_dh27 = _compat.profile_dir, _compat.dsh_home
_compat.profile_dir = lambda p="web": _prof25
_compat.dsh_home = lambda: _dshome25
os.makedirs(os.path.join(_dshome25, "node_modules", "@x", "pkg27"), exist_ok=True)
with io.open(os.path.join(_dshome25, "node_modules", "@x", "pkg27", "package.json"), "w", encoding="utf-8") as fh:
    json.dump({"name": "@x/pkg27", "version": "1.0.0"}, fh)
_nm27 = os.path.join(_prof25, "node_modules")
os.makedirs(os.path.join(_nm27, "@x"), exist_ok=True)
_ln27 = os.path.join(_nm27, "@x", "pkg27")
if not os.path.islink(_ln27):
    os.symlink(os.path.join(_tmp, "no-such-target-27"), _ln27)   # 失效链接: 目标在 DSH 安装 farm 里找得到
_log27m = []
with io.open(os.path.join(_prof25, "compatibility.json"), "w", encoding="utf-8") as fh:
    json.dump({"ghost@1.0.0": ["0.1.0"]}, fh)
_rep27m = _compat.audit(_dshdir25, lambda _t: None, include_dump=False)
_cats27 = {x.get("cat") for x in _rep27m["items"]}
check("审计报告必须带分类/探针/计数(供维护工具弹窗分组渲染)",
      _rep27m.get("probes") is not None and _rep27m.get("counts") is not None
      and {"环境", "配置", "插件", "链接", "豁免"} <= _cats27, str(sorted(c for c in _cats27 if c)))
_kinds27 = [x["kind"] for x in _rep27m["fixables"]]
check("对齐 C#: bundle 失效可修 / 失效链接带 relink 目标 / 陈旧豁免可清理",
      "bundle_remove" in _kinds27 and "stale_exempt" in _kinds27
      and any(x["kind"] == "link_issues" and any(l["action"] == "relink" and l["target"]
              for l in x["links"]) for x in _rep27m["fixables"] if x["kind"] == "link_issues"),
      str(_kinds27))
_n27f = _compat.repair(_dshdir25, {}, _log27m.append)
_ln27_after = os.path.realpath(_ln27)
_compat27 = json.load(io.open(os.path.join(_prof25, "compatibility.json"), encoding="utf-8")) \
    if os.path.isfile(os.path.join(_prof25, "compatibility.json")) else {}
check("一键修复必须真做: 失效链接被重连到 DSH 安装实体, 陈旧豁免被清掉",
      _n27f >= 3 and os.path.isfile(os.path.join(_ln27, "package.json"))
      and "ghost@1.0.0" not in _compat27,
      str((_n27f, _ln27_after, sorted(_compat27))))
_compat.profile_dir, _compat.dsh_home = _real_pdir27, _real_dh27

# 27.5 插件管理器表格化(用户反馈"乱糟糟"): 表格结构 + 五个动作按钮语义保留
check("插件管理器同构 CS PluginManagerWindow: 表格(插件/版本/状态/依赖声明/peer 问题) + 作用于选中行的八个操作",
      'class="pmTable"' in _js27 and "<th>插件</th><th>版本</th><th>状态</th><th>依赖声明</th><th>peer 问题</th>" in _js27
      and all(('id="%s"' % x) in _js27 for x in ("pmRefresh", "pmActivate", "pmToggle", "pmUpgrade", "pmExempt",
                                                 "pmUninstall", "pmOpenDir", "pmInstall"))
      and "<th>操作</th>" not in _js27,
      "app.js 插件管理表格/按钮缺失")

# 28.1 DSH 接管身份判定(与 C# 侧 DshIdentity 同三层): 端口被占不是身份证据, 而 cmdline
#      不是总能读到 —— /proc/<pid>/cmdline 只对同 uid 可读, 别的用户(或 root)起的 DSH 在
#      Windows 侧就因 WMI 读不到提权进程命令行而被判成"不像 DSH", 真 DSH 接管不到。
_rn28, _rc28, _hf28 = procman.process_name, procman.read_cmdline, procman.http_fingerprint
procman.process_name = lambda pid: "node"
procman.read_cmdline = lambda pid: ""            # 跨 uid/提权: cmdline 读不到
procman.http_fingerprint = lambda port, timeout=1.2: True
_ok28, _why28 = procman.dsh_identity(4242, "/opt/deepseek-harness", 3080)
check("cmdline 读不到但端口应答 DSH 的 HTTP 指纹 → 必须接管(否则提权启动过一次就永久接管不到)",
      _ok28 and "HTTP 指纹" in _why28, _why28)
procman.http_fingerprint = lambda port, timeout=1.2: None
_ok28b, _why28b = procman.dsh_identity(4242, "/opt/deepseek-harness", 3080)
check("cmdline 读不到且指纹未知 → 保守拒绝, 但理由要说清可能是权限问题",
      (not _ok28b) and "读不到" in _why28b, _why28b)
procman.read_cmdline = lambda pid: "python3 -m http.server 3080"
procman.http_fingerprint = lambda port, timeout=1.2: False
_ok28c, _why28c = procman.dsh_identity(4242, "/opt/deepseek-harness", 3080)
check("无关进程占着 3080 → 既不接管也不许停止它(无校验接管后点停止会杀用户进程树)",
      not _ok28c, _why28c)
procman.read_cmdline = lambda pid: "node apps/cli/lib/bin.js web"
_ok28d, _why28d = procman.dsh_identity(4242, "/opt/deepseek-harness", 3080)
check("cmdline 含 apps/cli → 判定为 DSH(真 DSH 的命令行里根本没有 dsh 字样)", _ok28d, _why28d)
procman.process_name, procman.read_cmdline, procman.http_fingerprint = _rn28, _rc28, _hf28
_pm28 = io.open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "procman.py"),
                encoding="utf-8").read()
check("进程扫描要含 Node 24 的 comm(MainThread): 只按 node 过滤会永远查不到 DSH",
      '"MainThread"' in _pm28, "procman 未放宽 MainThread")

# 29 日志子系统: 轮转 / 脱敏 / 级别字段 / 游标跨重启 / 折叠可回溯
#     2026-11-09 实测: DSH 启动横幅 `dsh web: http://127.0.0.1:3080/?token=…` 明文进了
#     run.log 和 agent 的 logs 响应 —— 脱敏必须在进缓冲与写盘之前做完, 只在界面遮一层没用。
# 29.1 脱敏: URL 查询串 / JSON 字段 / Bearer 头三种形态, 且落盘与进缓冲都已过
import re as _re29
_c29 = _applog_top.redact("dsh web: http://127.0.0.1:3080/?token=Ab3xK9qR7sT1vZ2&x=1")
check("脱敏-URL 查询串 token", "Ab3xK9qR7sT1vZ2" not in _c29 and "token=‹已隐藏›" in _c29, _c29)
_c29b = _applog_top.redact('发现文件 {"port": 17325, "token": "S3cr3tT0kenValue"}')
check("脱敏-JSON 字段 token",
      "S3cr3tT0kenValue" not in _c29b and '"token": "‹已隐藏›"' in _c29b, _c29b)
_c29c = _applog_top.redact("401 unauthorized: Authorization: Bearer AbCdEfGhIjKlMnOp==")
check("脱敏-Authorization Bearer 头",
      "AbCdEfGhIjKlMnOp" not in _c29c and "Bearer ‹已隐藏›" in _c29c, _c29c)
_applog_top.run("脱敏哨兵: http://127.0.0.1:3080/?token=DiskSecretValue9999")
_run29 = io.open(os.path.join(_applog_top.LOG_DIR, "run.log"), encoding="utf-8").read()
check("脱敏在写盘前生效: run.log 里不得出现明文 token",
      "DiskSecretValue9999" not in _run29 and "脱敏哨兵" in _run29, _run29[-200:])
_hub29 = core.LogHub()
_hub29.log("[DSH] dsh web: http://127.0.0.1:3080/?token=RingSecretValue7777")
check("进环形缓冲的文本同样已脱敏(logs 响应不再回显 token)",
      "RingSecretValue7777" not in "\n".join(t for (_s, _l, t) in _hub29.since(0)[0]),
      str(_hub29.since(0)[0])[-160:])

# 29.2 轮转: 单文件超过 MAX_BYTES 必须滚出 .1, 且最多保留 3 份历史
_rp29 = os.path.join(_applog_top.LOG_DIR, "run.log")
with io.open(_rp29, "a", encoding="utf-8") as _f29:
    _f29.write("x" * (_applog_top.MAX_BYTES + 4096) + "\n")
_applog_top.run("轮转后的哨兵行")
check("run.log 超过 MAX_BYTES 必须滚动出 .1",
      os.path.exists(_rp29 + ".1") and os.path.getsize(_rp29) < _applog_top.MAX_BYTES
      and "轮转后的哨兵行" in io.open(_rp29, encoding="utf-8").read(),
      str([os.path.getsize(_rp29), os.path.exists(_rp29 + ".1")]))
# 真 4 MiB 文件写三轮太慢: 临时把上限调小, 只验"保留 3 份、最老的丢掉"
_omax29 = _applog_top.MAX_BYTES
_applog_top.MAX_BYTES = 20
for _i29 in range(8):
    _applog_top.info("轮转代数哨兵 %d" % _i29)
_applog_top.MAX_BYTES = _omax29
_gp29 = os.path.join(_applog_top.LOG_DIR, "info.log")
check("轮转只保留 3 份历史(.1 最新, .3 之后旧的丢弃)",
      all(os.path.exists(_gp29 + "." + str(_i29)) for _i29 in (1, 2, 3))
      and not os.path.exists(_gp29 + ".4"),
      str([os.path.exists(_gp29 + "." + str(_i29)) for _i29 in (1, 2, 3, 4)]))

# 29.3 级别字段: ring 里存 (seq, level, text), 落盘时 ERROR/WARN 带标签、INFO 不带
_h29 = core.LogHub()
_h29.log("级别哨兵 普通行")
_h29.warn("级别哨兵 警告行")
try:
    raise ValueError("级别哨兵 异常体")
except ValueError as _ex29:
    _h29.error_ex(_ex29, "级别哨兵 上下文")
_rows29 = list(_h29.since(0)[0])
_lv29 = dict((t, lv) for (_s, lv, t) in _rows29)
check("ring 存 (seq, level, text): 缺省 INFO / warn→WARN / error_ex→ERROR",
      _lv29.get("级别哨兵 普通行") == "INFO"
      and _lv29.get("[WARN] 级别哨兵 警告行") == "WARN"
      and _lv29.get("[ERROR] 级别哨兵 上下文: ValueError: 级别哨兵 异常体") == "ERROR",
      str(_lv29)[:260])
_run29b = io.open(os.path.join(_applog_top.LOG_DIR, "run.log"), encoding="utf-8").read()
check("run.log 里 ERROR/WARN 带标签、INFO 不带(且标签不叠加)",
      "] [WARN] 级别哨兵 警告行" in _run29b and "] [ERROR] 级别哨兵 上下文" in _run29b
      and "] 级别哨兵 普通行" in _run29b and "[ERROR] [ERROR]" not in _run29b,
      _run29b[-260:])

# 29.4 logs 端点: level/grep 过滤 + boot/ring/seq_first_available
main.HUB.log("[GrepSentinel29] info 行")
main.HUB.warn("[GrepSentinel29] warn 行")
try:
    raise RuntimeError("GrepSentinel29 ctx")
except RuntimeError as _ex29b:
    main.HUB.error_ex(_ex29b, "GrepSentinel29 上下文")


def _texts29(_r29):
    return "\n".join(_l["text"] for _l in _r29["lines"])


_r29e = main.api_logs({"after": 0, "level": "error"})
_r29w = main.api_logs({"after": 0, "level": "WARN"})
_r29g = main.api_logs({"after": 0, "grep": "grepsentinel29] warn"})
check("logs?level= 大小写不敏感, 只回该级别(error)",
      "GrepSentinel29 上下文" in _texts29(_r29e) and "info 行" not in _texts29(_r29e)
      and "warn 行" not in _texts29(_r29e), _texts29(_r29e)[:260])
check("logs?level= 只回该级别(warn)",
      "warn 行" in _texts29(_r29w) and "info 行" not in _texts29(_r29w)
      and "GrepSentinel29 上下文" not in _texts29(_r29w), _texts29(_r29w)[:260])
check("logs?grep= 是大小写不敏感的子串过滤",
      "warn 行" in _texts29(_r29g) and "info 行" not in _texts29(_r29g), _texts29(_r29g)[:260])
_q29 = main._query_body("after=0&level=error&grep=GrepSentinel29%20%E4%B8%8A%E4%B8%8B%E6%96%87")
check("GET /api/logs?level=&grep= 的字符串入参同样生效(_query_body 已 unquote)",
      "GrepSentinel29 上下文" in _texts29(main.api_logs(_q29)), str(_q29))
_r29all = main.api_logs({"after": 0})
check("logs 每行带 level 字段, 响应带 boot/ring/seq_first_available",
      all("level" in _l for _l in _r29all["lines"])
      and _r29all["boot"] == main.HUB.boot == main.api_logs({})["boot"]
      and _r29all["ring"] == 2000
      and _r29all["seq_first_available"] == main.HUB.ring[0][0],
      str({k: v for k, v in _r29all.items() if k != "lines"})[:260])
_r29stale = main.api_logs({"after": 10 ** 9})
check("上一进程留下的 after 不得报错, 且响应足以让客户端发现重启(boot 变了/游标作废)",
      _r29stale["lines"] == [] and _r29stale["after"] == 10 ** 9
      and _r29stale["boot"] == main.HUB.boot and _r29stale["gap"] is False,
      str({k: v for k, v in _r29stale.items() if k != "lines"})[:260])
_fresh29 = core.LogHub()
check("boot 格式是 %Y%m%d%H%M%S-pid(重启必换 pid)且响应里的 boot 进程内稳定",
      bool(_re29.match(r"^\d{14}-%d$" % os.getpid(), _fresh29.boot))
      and _fresh29.seq == 0 and _fresh29.seq_first_available() == 1
      and main.api_logs({})["boot"] == main.HUB.boot, _fresh29.boot)
# 环滚过一轮之后, 游标落在现存缓冲之前的那段行确实没了: 必须如实说出去
_ovf29 = core.LogHub()
_ovf29.seq = 4999
_ovf29._emit("环头哨兵行")
_real_hub29 = main.HUB
main.HUB = _ovf29
_r29gap = main.api_logs({"after": 100})
main.HUB = _real_hub29
check("游标落在现存缓冲之前(中间行已被挤出环)时必须如实给出 gap 与环头 seq",
      _r29gap["gap"] is True and _r29gap["seq_first_available"] == 5000
      and _r29gap["lines"][0] == {"seq": 5000, "level": "INFO", "text": "环头哨兵行"},
      str({k: v for k, v in _r29gap.items() if k != "lines"})[:260])
# 事故(托盘恢复后日志全黑): after=0 是"新客户端要环里现存的全部", 不是陈旧游标。
# 修前不分 after=0 一律 gap = (环头 5000 > 1), 前端 pollLogs 收到 gap 就归零清屏,
# 下一拍 after 又是 0 又 gap ⇒ 每次开窗都永久空白(只在环滚过一轮后发作)。
main.HUB = _ovf29
try:
    _r29fresh = main.api_logs({"after": 0})
    _r29gap2 = main.api_logs({"after": 4000})   # 真陈旧游标: 仍须报 gap
finally:
    main.HUB = _real_hub29
check("新客户端(after=0)不得被当成 gap, 必须直接回环里现存的行(修前环滚一轮后日志区永久空白)",
      _r29fresh["gap"] is False and _r29fresh["after"] == 5000
      and [l["text"] for l in _r29fresh["lines"]] == ["环头哨兵行"],
      str({k: v for k, v in _r29fresh.items() if k != "lines"})[:260])
check("对照: 陈旧游标(after=4000, 环头 5000)仍必须报 gap(不得把修复做成一律不报)",
      _r29gap2["gap"] is True, str({k: v for k, v in _r29gap2.items() if k != "lines"})[:260])

# 29.5 DSH 噪音折叠可回溯: 汇总行要指出全文所在的 boot log
_h29c = core.LogHub()
_h29c.dsh_boot_log = "/tmp/llamadsh-1000/dsh_boot.log"
for _i29 in range(3):
    _h29c.log("[dsh] noise tail %d" % _i29)
_h29c.log("[dsh] listening on 127.0.0.1:3080")
_fold29 = [t for (_s, _l, t) in _h29c.since(0)[0] if "已隐藏" in t]
check("折叠汇总行必须指出全文所在路径(否则隐藏等于丢证据)",
      len(_fold29) == 1
      and "已隐藏 3 行非日志内容, 全文见 /tmp/llamadsh-1000/dsh_boot.log" in _fold29[0],
      str(_fold29))
_h29d = core.LogHub()
for _i29 in range(2):
    _h29d.log("[dsh] noise tail again %d" % _i29)
_h29d.log("[dsh] http://127.0.0.1:1")
check("boot log 路径未设置时不加后半句(不指向一个不存在的路径)",
      all("全文见" not in t for (_s, _l, t) in _h29d.since(0)[0]),
      str([t for (_s, _l, t) in _h29d.since(0)[0]])[:200])
_oldbl29 = core.DSH_BOOT_LOG
core.DSH_BOOT_LOG = os.path.join(_SELFTEST_HOME, "boot29.log")
_h29e = core.LogHub()
core.DshRunner(_h29e, {"defs": []})._spawn(["__no_such_command_29__"])
core.DSH_BOOT_LOG = _oldbl29
check("DshRunner 启动 DSH 时把 boot log 路径接到 hub 上(折叠行才指得出去)",
      _h29e.dsh_boot_log.endswith("boot29.log"), _h29e.dsh_boot_log)

# 29.6 webui 消费端: 游标必须随 boot 重置。seq 每次服务端启动从 1 重来, 面板手上的
#      after 会永远大于新 seq_last —— 日志区静默冻结, 用户分不清"没日志"和"收不到了"。
_js29 = io.open(os.path.join(APP, "webui", "app.js"), encoding="utf-8").read()
check("webui 日志游标要在服务端重启(boot 变化或 gap)时归零重收",
      "LOG_BOOT" in _js29 and "r.gap" in _js29 and "LOG_AFTER = 0" in _js29,
      "pollLogs 未处理 boot/gap")
check("webui 渲染级别前缀(ERROR/WARN), INFO 不加噪",
      'l.level !== "INFO"' in _js29, "pollLogs 未渲染 level")

# 29.7 退出与采样路径不留陈旧引用、不逐轮刷错误。
#      Windows 侧同期实测事故: 读线程在管道 EOF 后 Dispose(Process)，字段仍指着该对象，
#      裸 HasExited 让 HealthCheck/显存熔断/退出回调每 3 秒抛一次未处理异常，而"清理字段"
#      的代码正好在抛点之后 → 状态永久中毒，用户只看到刷屏、看不到启动失败的真原因。
#      Linux 侧 poll() 不会抛，但同样要求"判死即置空引用"与"同一错误限流记录"。
_core29 = io.open("core.py", encoding="utf-8").read()
_mon29 = io.open("monitor.py", encoding="utf-8").read()
check("停止路径必须把已退出进程的引用置空(poll 判死即 self.proc = None)",
      "if self.proc is not None and self.proc.poll() is not None:\n            self.proc = None" in _core29,
      "core.py 里没找到 proc 自愈")
check("采样异常必须限流记录(同一错误 5 分钟内只记一次), 否则 error.log 被噪音埋掉",
      "_cmu_fail" in _mon29 and "300" in _mon29, "monitor.py 未见限流")
_h29f = core.LogHub()
for _i29 in range(50):
    _h29f.error_ex(RuntimeError("同一个哨兵错误"), "重复刷屏哨兵")
_n29 = len([t for (_s, _l, t) in _h29f.since(0)[0] if "重复刷屏哨兵" in t])
check("同一异常连报 50 次时环形缓冲不得全额堆同一份(按整组去重必须生效)", _n29 < 10, "ring 里有 %d 条" % _n29)
# 反向对照: 去重不得吞掉"新发生的同一异常"——中间夹了别的行之后, 再报必须重新写出。
_h29f.log("中间夹一行别的日志, 组去重应就此失效")
_h29f.error_ex(RuntimeError("同一个哨兵错误"), "重复刷屏哨兵")
_n29b = len([t for (_s, _l, t) in _h29f.since(0)[0] if "重复刷屏哨兵" in t])
check("夹了别的行之后同一异常再报必须重新写出(组去重不得吞掉新发生)", _n29b == 2, "ring 里有 %d 条" % _n29b)

# 29.8 llama.cpp 后端选择(与 Windows 侧「Llama 后端」下拉共用方案字段 LlamaBackend)。
#      status 必须给出 backend/backend_auto/backend_choice 三件套; 自动探测要进程内缓存,
#      因为探测跑 nvidia-smi -L 与 lspci(各最多 10 秒), 而状态页每 2 秒轮询一次 status。
check("toolchain.backend_preference 带进程内缓存与 refresh 逃生门",
      "_backend_pref_cache" in io.open("toolchain.py", encoding="utf-8").read()
      and "refresh=True" in io.open("toolchain.py", encoding="utf-8").read(),
      "未见缓存")
_main29_be = io.open("main.py", encoding="utf-8").read()
check("api_status 暴露 backend/backend_auto/backend_choice(字段名与 Windows status 一致)",
      '"backend": toolchain.resolve_backend(prof)' in _main29_be
      and '"backend_auto": toolchain.backend_preference()' in _main29_be
      and '"backend_choice":' in _main29_be, "status 缺后端三件套")


class _BeProbeStub:
    calls = 0

    def gpu_vendor_for_backend(self):
        _BeProbeStub.calls += 1
        return "vulkan"


_tc_be_real = toolchain.monitor
toolchain.monitor = _BeProbeStub()
toolchain._backend_pref_cache = None
try:
    _b1_be = toolchain.backend_preference()
    _b2_be = toolchain.backend_preference()
    check("自动探测只跑一次外部命令, 第二次走缓存(状态页 2s 轮询不能每次都 lspci)",
          _BeProbeStub.calls == 1 and _b1_be == _b2_be == "vulkan", "calls=%d" % _BeProbeStub.calls)
    toolchain.backend_preference(refresh=True)
    check("refresh=True 能强制重探", _BeProbeStub.calls == 2, "calls=%d" % _BeProbeStub.calls)
    check("显式后端压过自动探测(rocm 在 RDNA3 上常快于 Vulkan)",
          toolchain.resolve_backend({"LlamaBackend": " ROCm "}) == "rocm", "")
    check("空/未知后端回落到自动探测值",
          toolchain.resolve_backend({"LlamaBackend": ""}) == "vulkan"
          and toolchain.resolve_backend({"LlamaBackend": "metal"}) == "vulkan", "")
finally:
    toolchain.monitor = _tc_be_real
    toolchain._backend_pref_cache = None

# --- 30) 契约统一批次: 布尔入参 / 三态停止 / profile 回写守卫 / 脱敏纵深 ----------
#      对应 docs/API-CONTRACT.md §1.1(停止三态)、§3.4(lightweight/monitor/profile)、§5(脱敏)。
_c30_main = io.open("main.py", encoding="utf-8").read()
_c30_core = io.open("core.py", encoding="utf-8").read()

# 30.1 停止端点三态回报(契约 §1.1): ok 只代表"流程执行过", status 才是进程下场。
check("core.stop() 透传真实 status(两个 runner 各一处 return self.status + §1.1 注释)",
      _c30_core.count("契约 §1.1") >= 2 and _c30_core.count("return self.status") >= 2,
      "core.py 未见三态回报")
check("api_llama_stop/api_dsh_stop 把 status 放进响应(而非恒 ok:true 就当停好)",
      '"status": LLAMA.stop()' in _c30_main and '"status": DSH.stop()' in _c30_main, "main.py stop 未透 status")
_c30_old_lstop, _c30_old_dstop = main.LLAMA.stop, main.DSH.stop
try:
    main.LLAMA.stop = lambda: "stopped"
    _c30_rs = main.api_llama_stop({})
    check("llama/stop 停成功 → ok:true + status:stopped",
          _c30_rs.get("ok") is True and _c30_rs.get("status") == "stopped", str(_c30_rs))
    main.LLAMA.stop = lambda: "stop_failed"
    _c30_rs2 = main.api_llama_stop({})
    check("llama/stop 没停掉 → 仍 ok:true 但 status:stop_failed(查不到≠没在跑)",
          _c30_rs2.get("ok") is True and _c30_rs2.get("status") == "stop_failed", str(_c30_rs2))
    main.DSH.stop = lambda: "stop_failed"
    _c30_rsd = main.api_dsh_stop({})
    check("dsh/stop 没停掉 → status:stop_failed", _c30_rsd.get("status") == "stop_failed", str(_c30_rsd))
finally:
    main.LLAMA.stop, main.DSH.stop = _c30_old_lstop, _c30_old_dstop

# 30.2 轻量化两端统一语义(契约 §3.4): on=设定 / toggle=true=翻转 / 都不带=明确报错。
_c30_old_lw = main.MON.lightweight
try:
    main.MON.lightweight = False
    _c30_on = main.api_lightweight({"on": True})
    check("lightweight {on:true} 显式开", _c30_on.get("lightweight") is True and main.MON.lightweight is True, str(_c30_on))
    _c30_off = main.api_lightweight({"on": False})
    check("lightweight {on:false} 显式关", _c30_off.get("lightweight") is False and main.MON.lightweight is False, str(_c30_off))
    _c30_tg = main.api_lightweight({"toggle": True})
    check("lightweight {toggle:true} 翻转(关→开)", _c30_tg.get("lightweight") is True and main.MON.lightweight is True, str(_c30_tg))
    _c30_em = main.api_lightweight({})
    check("lightweight 空 body 不再默认关(Linux 旧 bool()→False 已与两端相反)，必须 ok:false + error",
          _c30_em.get("ok") is False and bool(_c30_em.get("error")), str(_c30_em))
    _c30_tg2 = main.api_lightweight({"toggle": True})
    check("lightweight {toggle:true} 再翻(开→关)", _c30_tg2.get("lightweight") is False and main.MON.lightweight is False, str(_c30_tg2))
finally:
    main.MON.lightweight = _c30_old_lw

# 30.3 monitor visible 缺省一律按"在看"(打点启用快采), 非布尔已在入口挡成 400。
_c30_old_vis, _c30_old_snap = main.MON.monitor_visible, getattr(main.MON, "snapshot", None)
try:
    main.MON.snapshot = {}
    main.api_monitor({})
    check("monitor 缺 visible → 按在看(True)", main.MON.monitor_visible is True, "")
    main.api_monitor({"visible": None})
    check("monitor visible:null → 按在看(True)", main.MON.monitor_visible is True, "")
    main.api_monitor({"visible": False})
    check("monitor visible:false → 不打点(False)", main.MON.monitor_visible is False, "")
    main.api_monitor({"visible": True})
    check("monitor visible:true → 打点(True)", main.MON.monitor_visible is True, "")
finally:
    main.MON.monitor_visible = _c30_old_vis
    if _c30_old_snap is not None:
        main.MON.snapshot = _c30_old_snap

# 30.4 布尔入参类型门(_body_shape_error): "false"/0/[]/1 不得被 bool() 误判成 True。
check("_body_shape_error: on=\"false\"(字符串)挡成布尔错", "必须是布尔" in (main._body_shape_error({"on": "false"}) or ""), "")
check("_body_shape_error: toggle=0(int)挡成布尔错", "必须是布尔" in (main._body_shape_error({"toggle": 0}) or ""), "")
check("_body_shape_error: visible=[](空列表 bool()→False)挡成布尔错", "必须是布尔" in (main._body_shape_error({"visible": []}) or ""), "")
check("_body_shape_error: active=1(int 但非 bool)挡成布尔错", "必须是布尔" in (main._body_shape_error({"active": 1}) or ""), "")
check("_body_shape_error: 真布尔放行", main._body_shape_error({"on": True, "visible": False, "active": True, "toggle": False}) is None, "")
check("_body_shape_error: visible=null 放行(交给缺省语义)", main._body_shape_error({"visible": None}) is None, "")
check("_body_shape_error: 空对象放行", main._body_shape_error({}) is None, "")
check("_body_shape_error: 非对象请求体挡掉", (main._body_shape_error([]) or "") != "", "")

# 30.5 profile 回写守卫(契约 §4): 传 profile 写回当前方案;不带/null 绝不以空覆盖用户已有方案。
check("四处写回点(preview/llama_start/dsh_start/args_map)改用 _resolve_profile",
      _c30_main.count("prof = _resolve_profile(body)") >= 4, "写回点未收敛")
_c30_old_cfg = main.CONFIG
try:
    main.CONFIG = {"CurrentProfile": "web", "Profiles": {"web": {"DshDir": "/saved"}}}
    _c30_wb = main._resolve_profile({"profile": {"X": 1}})
    # 2026-11-11 review 起口径是**合并**而非整体替换: 调用方常只带部分字段, 整体替换会把
    # 已存方案的其余参数抹掉并被转换回调永久写进 config.json。断言照现行契约改。
    check("_resolve_profile 传 profile 对象 → 合并进当前方案(部分字段不得抹掉已存参数)",
          _c30_wb == {"DshDir": "/saved", "X": 1}
          and main.CONFIG["Profiles"]["web"] == {"DshDir": "/saved", "X": 1}, str(main.CONFIG))
    main.CONFIG = {"CurrentProfile": "web", "Profiles": {"web": {"DshDir": "/saved"}}}
    _c30_np = main._resolve_profile({})
    check("_resolve_profile 不带 profile → 返回已存方案且不覆盖",
          _c30_np == {"DshDir": "/saved"} and main.CONFIG["Profiles"]["web"] == {"DshDir": "/saved"}, str(main.CONFIG))
    main.CONFIG = {"CurrentProfile": "web", "Profiles": {"web": {"DshDir": "/saved"}}}
    _c30_nl = main._resolve_profile({"profile": None})
    check("_resolve_profile profile:null → 不以 None 覆盖，保留已存方案",
          _c30_nl == {"DshDir": "/saved"} and main.CONFIG["Profiles"]["web"] == {"DshDir": "/saved"}, str(main.CONFIG))
finally:
    main.CONFIG = _c30_old_cfg

# 30.6 set_active 必须显式布尔，缺 active 不再 bool(None)→False 误关插件。
_c30_sa = main.api_plugins_set_active({"name": "x"})
check("plugins/set_active 缺 active → ok:false + msg(不误关插件)",
      _c30_sa.get("ok") is False and bool(_c30_sa.get("msg")), str(_c30_sa))

# 30.7 /api/job 缺 id / 空串 / 未知 id 都说清楚，不冒充"任务还在跑"。
_c30_j0 = main.api_job({})
check("job 缺 id → ok:false + 缺少 id", _c30_j0.get("ok") is False and "缺少 id" in (_c30_j0.get("error") or ""), str(_c30_j0))
_c30_js = main.api_job({"id": "   "})
check("job id 空白串 → ok:false + 缺少 id", _c30_js.get("ok") is False and "缺少 id" in (_c30_js.get("error") or ""), str(_c30_js))
_c30_ju = main.api_job({"id": "99999999"})
check("job 未知 id → ok:false + 未知任务 id(而非含糊 status:unknown)",
      _c30_ju.get("ok") is False and "未知任务 id" in (_c30_ju.get("error") or ""), str(_c30_ju))

# 30.8 脱敏纵深(§5): job 的 log 与 result 进 HTTP 响应前都过 redact；_redact_deep 只抹字符串叶。
_c30_rd = main._redact_deep({"a": "http://x/?token=SECRETVAL1", "b": [1, {"c": "Bearer SUPERSECRETVALUE12"}]})
check("_redact_deep 保结构(dict/list 原样)且抹字符串叶凭据",
      set(_c30_rd) == {"a", "b"} and _c30_rd["b"][0] == 1
      and "SECRETVAL1" not in _c30_rd["a"] and "SUPERSECRETVALUE12" not in _c30_rd["b"][1]["c"]
      and "已隐藏" in _c30_rd["b"][1]["c"], str(_c30_rd))
_c30_jid = main.run_job(
    "脱敏哨兵",
    lambda log: (log("访问 http://h/?token=PLAINTEXT1"),
                 {"u": "http://h/?token=PLAINTEXT1", "nested": {"auth": "Bearer SUPERSECRETVALUE12"}})[1])
_c30_dl = time.time() + 5.0
while main.JOBS.get(_c30_jid, {}).get("status") == "running" and time.time() < _c30_dl:
    time.sleep(0.05)
_c30_jlog = "".join(main.JOBS.get(_c30_jid, {}).get("log", []))
_c30_jr = main.api_job({"id": _c30_jid})
_c30_jres = str(_c30_jr.get("result"))
check("run_job 落 job 的 log 行过脱敏", "PLAINTEXT1" not in _c30_jlog and "已隐藏" in _c30_jlog, _c30_jlog[:160])
check("run_job 落 job 的 result(含嵌套)过脱敏且 /api/job 回出去也无明文",
      _c30_jr.get("status") == "done" and "PLAINTEXT1" not in _c30_jres
      and "SUPERSECRETVALUE12" not in _c30_jres and "已隐藏" in _c30_jres, _c30_jres[:200])

# 30.9 脱敏上线前落盘的历史日志，启动时回头清一遍(scrub_existing)：就地重写 run/info/error/crash 及 .1/.2/.3。
_c30_sdir = os.path.join(_SELFTEST_HOME, "scrub30")
os.makedirs(_c30_sdir, exist_ok=True)
_c30_old_ld = _applog_top.LOG_DIR
_applog_top.LOG_DIR = _c30_sdir
try:
    io.open(os.path.join(_c30_sdir, "run.log"), "w", encoding="utf-8").write("横幅 http://127.0.0.1:3080/?token=OLDPLAIN123\n")
    io.open(os.path.join(_c30_sdir, "error.log.1"), "w", encoding="utf-8").write("Authorization: Bearer SUPEROLDTOKEN12345\n")
    io.open(os.path.join(_c30_sdir, "info.log"), "w", encoding="utf-8").write("干净行无凭据\n")
    io.open(os.path.join(_c30_sdir, "notes.log"), "w", encoding="utf-8").write("?token=NOTALOGFILE9\n")
    _c30_sc = _applog_top.scrub_existing()
    _c30_run = io.open(os.path.join(_c30_sdir, "run.log"), encoding="utf-8").read()
    _c30_err1 = io.open(os.path.join(_c30_sdir, "error.log.1"), encoding="utf-8").read()
    _c30_info = io.open(os.path.join(_c30_sdir, "info.log"), encoding="utf-8").read()
    _c30_notes = io.open(os.path.join(_c30_sdir, "notes.log"), encoding="utf-8").read()
    check("scrub_existing 抹掉历史 run.log 里的明文 token", "OLDPLAIN123" not in _c30_run and "已隐藏" in _c30_run, _c30_run)
    check("scrub_existing 连 .1 轮转备份一起清(旧明文常在轮转文件里)", "SUPEROLDTOKEN12345" not in _c30_err1 and "已隐藏" in _c30_err1, _c30_err1)
    check("scrub_existing 不改写无凭据的文件(幂等/无谓写盘)", _c30_info == "干净行无凭据\n", _c30_info)
    check("scrub_existing 只扫 _LOG_FILES(run/info/error/crash)，其它名不动", "NOTALOGFILE9" in _c30_notes, _c30_notes)
    check("scrub_existing 返回改动的文件数(此处应为 2)", _c30_sc == 2, str(_c30_sc))
    _c30_sc2 = _applog_top.scrub_existing()
    check("scrub_existing 二次跑无更多改动(已清干净)", _c30_sc2 == 0, str(_c30_sc2))
finally:
    _applog_top.LOG_DIR = _c30_old_ld

# --------------------------------------------------- 31. 血统自我重启一次封顶 + 家目录查 passwd ---
# 对齐 C# 端 Services\LineageGuard.cs 与 selftest.ps1 的同一组不变量:
#   ① 自我重启(切回发起 sudo 的桌面用户)必须一次封顶 —— 少了封顶, 任何"切完还是 root"的
#      情形都会变成无限自我重启(2026-11-10 Windows 端「装完无限反复启动」同一类缺陷);
#   ② HOME 必须查 passwd, 不能拼 "/home/<用户>" —— LDAP/AD 接入、自定义家目录、root 自己
#      都不是 /home/x, 拼出来的假路径会把配置/日志指向不存在的位置, 比不修正更难排查。
# 2026-11-11: 这段逻辑从 main.py 搬到了 lineage.py(它必须在 import 会快照 ~ 的模块**之前**跑，
# 顺序约束见 §32)，所以这里打靶也从 _main_top 换成 _lineage_top，六条语义断言本身不变。
# 整段包在 try 里(以前裸在文件末尾)：任何一个 import/断言抛异常都会让这套 4900+ 行的自检直接
# traceback 退出 —— 连 "FAILED: N 项" 汇总和末尾的临时目录清理都不执行，现场只剩一条栈，
# 分不清"哪条断言失败"还是"测试自己崩了"。
try:
    import lineage as _lineage_top      # noqa: E402
    import posixuser as _posix_top      # noqa: E402

    _c31_here = os.path.dirname(os.path.abspath(__file__))
    _c31_exec = []
    _c31_geteuid_real = os.geteuid
    _c31_execvp_real = os.execvp
    _c31_env_saved = dict(os.environ)

    def _c31_src(_m):
        return io.open(os.path.join(_c31_here, _m), encoding="utf-8").read()

    def _c31_reset(euid, environ, home_override="__keep__", exec_fails=False):
        """跑一次 lineage.reset_if_sudo, 返回 (返回值, exec 的 argv 或 None)。绝不真的 exec。

        exec_fails=False 模拟 execvp 成功(真机上成功就不返回, 这里让假实现直接 return,
        被测函数随后 return True); exec_fails=True 模拟被 sudoers 拒/OSError 路径。
        """
        _c31_exec[:] = []
        os.environ.clear()
        os.environ.update(environ)
        # 自检顶部关掉了血统切换(见文件顶部), 这一节要真的走这条链, 临时关掉那个开关
        os.environ.pop(_lineage_top.DISABLE_ENV, None)
        os.geteuid = lambda: euid

        def _fake_execvp(file_, args):
            _c31_exec.append(list(args))
            if exec_fails:
                raise OSError("selftest: sudo 被拒")

        os.execvp = _fake_execvp
        _uh_real = _posix_top.user_home
        if home_override != "__keep__":
            _posix_top.user_home = lambda u: home_override
        try:
            _r = _lineage_top.reset_if_sudo()
        finally:
            _posix_top.user_home = _uh_real
            os.execvp = _c31_execvp_real
            os.geteuid = _c31_geteuid_real
        return _r, (_c31_exec[0] if _c31_exec else None)

    _r, _argv = _c31_reset(1000, {"SUDO_USER": "someone"})
    check("非 root 不触发血统重启", _r is False and _argv is None, str(_argv))

    _r, _argv = _c31_reset(0, {"SUDO_USER": "someone", _lineage_top.LINEAGE_RESET_ENV: "1"})
    check("已切过一次 → 绝不自我重启(一次封顶, 防无限反复启动)", _r is False and _argv is None, str(_argv))

    _c31_home = tempfile.mkdtemp(prefix="c31home_")
    _r, _argv = _c31_reset(0, {"SUDO_USER": "someone"}, home_override=_c31_home)
    check("root + sudo 发起者 → exec 一次, 且把凭证写进 env 带过 exec",
          _r is True and _argv is not None and (_lineage_top.LINEAGE_RESET_ENV + "=1") in _argv,
          str(_argv))
    check("切用户时 HOME 用解析出的家目录, 而不是拼 /home/<用户>",
          _argv is not None
          and ("HOME=" + _c31_home) in _argv
          and "HOME=/home/someone" not in _argv,
          str(_argv))

    _r, _argv = _c31_reset(0, {})
    check("root 但不是 sudo 发起 → 不重启(也保持可见的警告路径)", _r is False and _argv is None, str(_argv))

    _r, _argv = _c31_reset(0, {"SUDO_USER": "nosuchuser_zzz"}, home_override=None)
    check("查不到家目录 → 不 exec(绝不带着不存在的 HOME 重启)", _r is False and _argv is None, str(_argv))

    _r, _argv = _c31_reset(0, {"SUDO_USER": "someone"}, home_override=_c31_home, exec_fails=True)
    check("execvp 失败(没有 sudo / 被 sudoers 拒) → 只试一次并返回 False, 启动器不凭空消失",
          _r is False and len(_c31_exec) == 1, "%d 次" % len(_c31_exec))
    shutil.rmtree(_c31_home, ignore_errors=True)

    os.environ.clear()
    os.environ.update(_c31_env_saved)

    # 机器无关: 拿当前 uid 在 passwd 里的真实条目比对, 不写死 "root"/"/root"。
    # 以前那条断言假设 /root 存在, 在非该假设的机器上是假失败(在 Windows shim 下实测撞到)。
    import pwd as _pwd31
    _c31_pw = _pwd31.getpwuid(os.getuid())
    _c31_got = _posix_top.user_home(_c31_pw.pw_name)
    check("posixuser.user_home 查 passwd(本机真实用户的家目录, 不写死 root)",
          _c31_got == _c31_pw.pw_dir and os.path.isdir(_c31_got),
          "%s -> %s" % (_c31_pw.pw_name, _c31_got))
    check("posixuser.user_home 对不存在的用户返回 None(不给拼出来的假路径)",
          _posix_top.user_home("nosuchuser_zzz") is None, str(_posix_top.user_home("nosuchuser_zzz")))
    check("posixuser.user_home 空输入 → None", _posix_top.user_home("") is None, "")
    check("posixuser.sudo_initiator 无 SUDO_USER → None",
          _posix_top.sudo_initiator() in (None, ""), str(_posix_top.sudo_initiator()))

    check("client/tray/main 不再拼 \"/home/\" + SUDO_USER(该假设对 LDAP/自定义家目录不成立)",
          all(('/home/" + os.environ["SUDO_USER"]' not in _c31_src(_m)) for _m in ("client.py", "tray.py", "main.py")),
          "")
    check("main.py 确实调用了 lineage.reset_if_sudo()",
          "lineage.reset_if_sudo()" in _c31_src("main.py"), "")
except Exception as _c31_ex:
    check("§31 血统/家目录 整节能跑完(不半途崩)", False,
          "%s: %s" % (type(_c31_ex).__name__, _c31_ex))

# --------------------------------------- 32. 启动顺序 / 历史脱敏 / 输出容错 / profile 合并 ---
# 2026-11-11 review 的四条不变量，每条都对应一个"现场看不出来"的缺陷：
#   ① 血统切换必须早于任何快照 ~ 的模块 import，且历史脱敏/启动横幅不得在 import 时执行
#      (否则 sudo 启动会先以 root 把 /root 下的历史日志重写一遍，再 exec 成桌面用户跑第二遍)；
#   ② 历史日志脱敏按字节做：非 UTF-8 字节不能被换成 U+FFFD(那是不可恢复的内容损失)；
#   ③ 打警告(⚠)不得因为 stdout 不是 UTF-8 而把"提醒后继续运行"的降级路径变成崩溃；
#   ④ 带部分 profile 的请求不得把用户已存方案的其余参数抹掉(转换完成的回调会把它永久落盘)。
try:
    import safeout as _safeout_top       # noqa: E402
    _c32_here = os.path.dirname(os.path.abspath(__file__))

    def _c32_src(_m):
        return io.open(os.path.join(_c32_here, _m), encoding="utf-8").read()

    _c32_main_src = _c32_src("main.py")
    _c32_i_reset = _c32_main_src.find("lineage.reset_if_sudo()")
    _c32_i_applog = _c32_main_src.find("import applog")
    check("main.py: 血统切换早于 applog/core 等会快照 ~ 的 import",
          0 < _c32_i_reset < _c32_i_applog,
          "reset@%s / import applog@%s" % (_c32_i_reset, _c32_i_applog))
    check("main.py: 历史脱敏与启动横幅不在模块顶层",
          "\n_nscrub = applog.scrub_existing()" not in _c32_main_src
          and "def startup_log_and_scrub" in _c32_main_src, "")
    check("main.py: main() 里调用 startup_log_and_scrub(血统切完之后才写日志)",
          ("def main(" in _c32_main_src)
          and ("startup_log_and_scrub()" in _c32_main_src.split("def main(", 1)[1]), "")
    check("main.py: 不再保留旧的 _sudo_lineage_reset(调用点不该被搬回 main 里)",
          "def _sudo_lineage_reset" not in _c32_main_src, "")

    # ② 按字节脱敏
    _c32_logdir = tempfile.mkdtemp(prefix="c32log_")
    _c32_old_ld = _applog_top.LOG_DIR
    _applog_top.LOG_DIR = _c32_logdir
    try:
        _c32_raw = (b"[2026-01-01 00:00:00] \xe4\xb8\xad\xe6\x96\x87 bad\xff\xfebytes "
                    b"http://127.0.0.1:3080/?token=SECRETVALUE & Bearer abcdefghijklm\n")
        with open(os.path.join(_c32_logdir, "run.log"), "wb") as _c32_f:
            _c32_f.write(_c32_raw)
        _c32_n = _applog_top.scrub_existing()
        with open(os.path.join(_c32_logdir, "run.log"), "rb") as _c32_f:
            _c32_after = _c32_f.read()
        check("scrub_existing 重写含凭据的历史日志并抹掉 token/Bearer",
              _c32_n == 1 and b"SECRETVALUE" not in _c32_after and b"abcdefghijklm" not in _c32_after,
              str(_c32_n))
        check("scrub_existing 保留非 UTF-8 字节(必须按字节重写, 不能文本 round-trip)",
              b"bad\xff\xfebytes" in _c32_after and b"\xe4\xb8\xad\xe6\x96\x87" in _c32_after,
              repr(_c32_after[:48]))
        check("scrub 不留下 .scrub.tmp 残留文件",
              not any(n.endswith(".scrub.tmp") for n in os.listdir(_c32_logdir)),
              str(os.listdir(_c32_logdir)))
    finally:
        _applog_top.LOG_DIR = _c32_old_ld
        shutil.rmtree(_c32_logdir, ignore_errors=True)

    # ③ 输出容错: 非 UTF-8 且 errors=strict 的 stdout 上打 ⚠ 不该抛
    _c32_buf = io.TextIOWrapper(io.BytesIO(), encoding="ascii", errors="strict")
    _c32_old_out = sys.stdout
    sys.stdout = _c32_buf
    _c32_raised = None
    try:
        _safeout_top.fix_streams()
        print("⚠ 以 root 运行, 且查不到用户 someone 的家目录: 保持当前身份继续")
    except Exception as _c32_e:
        _c32_raised = _c32_e
    finally:
        sys.stdout = _c32_old_out
    check("safeout.fix_streams 之后, 非 UTF-8 stdout 上打 ⚠ 不再致命(警告不该变成启动失败)",
          _c32_raised is None,
          "%s: %s" % (type(_c32_raised).__name__, _c32_raised) if _c32_raised else "")
    check("main.py 顶部调用了 safeout.fix_streams()", "safeout.fix_streams()" in _c32_main_src, "")

    # ④ profile 合并(部分字段请求不得抹掉已存方案的其余参数)
    import main as _c32_main_mod        # noqa: E402  (顶部已设 LlamaDSH_NO_LINEAGE_RESET)
    _c32_saved_cfg = {"cur": _c32_main_mod.CONFIG.get("CurrentProfile"),
                      "profiles": _c32_main_mod.CONFIG.get("Profiles")}
    try:
        _c32_main_mod.CONFIG["CurrentProfile"] = "selftest_c32"
        _c32_main_mod.CONFIG["Profiles"] = {"selftest_c32": {"model": "/m/x.gguf", "--ctx": 8192,
                                                             "--n-gpu-layers": 99}}
        _c32_got = _c32_main_mod._resolve_profile({"profile": {"--ctx": 4096}})
        check("带部分 profile 的请求: 已存方案的其余参数不被抹掉(合并而非整体替换)",
              _c32_got.get("--n-gpu-layers") == 99 and _c32_got.get("model") == "/m/x.gguf"
              and _c32_got.get("--ctx") == 4096, str(_c32_got))
        check("写回运行时副本的也是合并结果(转换完成回调会把它落盘)",
              _c32_main_mod.CONFIG["Profiles"]["selftest_c32"].get("--n-gpu-layers") == 99,
              str(_c32_main_mod.CONFIG["Profiles"]["selftest_c32"]))
    finally:
        _c32_main_mod.CONFIG["CurrentProfile"] = _c32_saved_cfg["cur"]
        _c32_main_mod.CONFIG["Profiles"] = _c32_saved_cfg["profiles"]
except Exception as _c32_ex:
    check("§32 启动顺序/脱敏/输出/profile 整节能跑完(不半途崩)", False,
          "%s: %s" % (type(_c32_ex).__name__, _c32_ex))

# ============================================================ §33 改名引用重放 ==
# 第三方插件文件里「DSH 上游包改名」的重放规则(pluginrename, C# DshPluginRename 同表)。
# 12-02/12-03 purge core.js 写坏事故回归: 两行命中之间夹无命中行时, C# 旧实现把无命中行
# 攒进共享 StringBuilder 且从不清空, 下一个命中行把「文件前段副本+自己」整行写出
# (305,903 B / 第 3145 行 112,155 字符垃圾 / 行数不变), 插件直接 SyntaxError。
# Python 端字符串不可变、逐行替换无共享缓冲, 但守恒校验(verify_replacement)作为
# 修复路径最后一道闸必须两边同口径 —— 用例与 Windows SmokeTests 完全同一套。
import pluginrename

_OLD33, _NEW33 = "tool-executor-ptc", "tool-registry-ptc"

_yml33 = ("rows:\r\n  - id: " + _OLD33 + "\r\n"
          '    package: "@deepseek-ai/dsh-' + _OLD33 + '"\r\n  - id: ptc-runtime\r\n')
_r33, _n33 = pluginrename.rename(_yml33, "agent.cordis.yml", _OLD33, _NEW33)
check("§33 preset 行 id + 包名各改一处", _n33 == 2, "n=%d" % _n33)
check("§33 行 id 已改名", ("  - id: " + _NEW33) in _r33, _r33)
check("§33 包名同步改名(dsh- 前缀由子串命中保留)", ("@deepseek-ai/dsh-" + _NEW33) in _r33)
check("§33 无关行不动(ptc-runtime)", ("  - id: ptc-runtime") in _r33)
check("§33 全文不再有旧名", _OLD33 not in _r33, _r33)
check("§33 CRLF 与行尾原样保留", "\r\n" in _r33 and _r33.endswith("ptc-runtime\r\n"),
      _r33.replace("\r", "<CR>").replace("\n", "<LF>"))
_r33b, _n33b = pluginrename.rename(_r33, "agent.cordis.yml", _OLD33, _NEW33)
check("§33 重放后再跑 0 命中(幂等)", _n33b == 0, "n=%d" % _n33b)
check("§33 0 命中返回原串对象(调用方据此不写盘)", _r33b is _r33)
# 上游 preset 的说明注释里本来就写着旧行名: 整行注释不算命中, 否则修好的插件永远挂 Error
_com33 = "# 上游把 " + _OLD33 + " 改名\r\n  - id: " + _OLD33 + " # 原名 " + _OLD33 + "\r\n"
_r33c, _n33c = pluginrename.rename(_com33, "agent.cordis.yml", _OLD33, _NEW33)
check("§33 yaml 整行注释不算命中且原样保留", _r33c.startswith("# 上游把 " + _OLD33 + " 改名\r\n"),
      _r33c.replace("\r", "<CR>"))
check("§33 真声明带尾注仍改(尾注里的旧名一并跟上)",
      _n33c == 2 and ("  - id: " + _NEW33 + " # 原名 " + _NEW33) in _r33c, "n=%d" % _n33c)
_js33 = ("// the " + _OLD33 + " row is toggled here\nconst k = \"" + _OLD33 + "\";\n"
         "/* " + _OLD33 + " */\n * " + _OLD33 + "\n")
_r33d, _n33d = pluginrename.rename(_js33, "tool-catalog.mjs", _OLD33, _NEW33)
check("§33 js/ts 只有生效代码算命中", _n33d == 1 and ('const k = "' + _NEW33 + '";') in _r33d,
      "n=%d | %s" % (_n33d, _r33d))
check("§33 行注释/块注释/JSDoc 文字原样不动",
      ("// the " + _OLD33 + " row is toggled here") in _r33d
      and ("/* " + _OLD33 + " */") in _r33d and (" * " + _OLD33) in _r33d, _r33d)
# 工补丁的说明行会引用旧名: 跳过含标记的行, 规则才幂等(该行不是注释开头, 注释规则挡不住)
_pat33 = ('const k = 1; // [llamadsh-compat] 上游把 ' + _OLD33 + ' 改名为 ' + _NEW33 + '\n'
          'if (row === "' + _OLD33 + '") return;\n')
_r33e, _n33e = pluginrename.rename(_pat33, "index.js", _OLD33, _NEW33)
check("§33 含补丁标记的行不动", ("// [llamadsh-compat] 上游把 " + _OLD33) in _r33e, _r33e)
check("§33 同文件其余行仍重放", _n33e == 1 and ('if (row === "' + _NEW33 + '")') in _r33e, "n=%d" % _n33e)
# 路径式用法是插件给「别人家的包」打补丁的入口路径, 改名等于把补丁指向另一个包 → 刻意不动
_path33 = "const t = require('@deepseek-ai/dsh-" + _OLD33 + "/lib/index.js');"
_r33f, _n33f = pluginrename.rename(_path33, "core.js", _OLD33, _NEW33)
check("§33 紧跟 / 的路径式用法不动", _n33f == 0 and _r33f is _path33, "n=%d" % _n33f)
_twice33 = "a " + _OLD33 + " b " + _OLD33 + " c"
_r33g, _n33g = pluginrename.rename(_twice33, "x.ts", _OLD33, _NEW33)
check("§33 一行多处全改", _n33g == 2 and _OLD33 not in _r33g, "n=%d" % _n33g)
check("§33 无尾换行的文本不新增换行", not _r33g.endswith("\n"), _r33g)
_r33h, _n33h = pluginrename.rename("# " + _OLD33, "notes.txt", _OLD33, _NEW33)
check("§33 未知扩展名不认注释(宁多报不漏报)", _r33h == "# " + _NEW33 and _n33h == 1, "n=%d" % _n33h)
_r33i, _n33i = pluginrename.rename("", "a.yml", _OLD33, _NEW33)
check("§33 空文本原样返回且不抛", _r33i == "" and _n33i == 0)
_r33j, _n33j = pluginrename.rename(_twice33, "a.ts", _OLD33, _OLD33)
check("§33 新旧同名不改写", _r33j is _twice33 and _n33j == 0)
# 名字边界: 旧名只是更长标识符的一段时不是同一个名字, 不能顺手改掉别家包
_for33 = 'const p = "@acme/some-' + _OLD33 + '";\nconst q = "my' + _OLD33 + '";\n'
_r33k, _n33k = pluginrename.rename(_for33, "index.js", _OLD33, _NEW33)
check("§33 第三方包名以旧名收尾不误改", _n33k == 0 and _r33k is _for33, "n=%d" % _n33k)
_lng33 = ('const v = "' + _OLD33 + '-v2";\nconst w = "@scope/dsh-' + _OLD33
          + '";\nconst u = "' + _OLD33 + '";\n')
_r33l, _n33l = pluginrename.rename(_lng33, "index.ts", _OLD33, _NEW33)
check("§33 紧跟 - 的更长 id 不改(宁可少改)", ('"' + _OLD33 + '-v2"') in _r33l, _r33l)
check("§33 无作用域的 dsh- 包名仍改", ("@scope/dsh-" + _NEW33) in _r33l and ('"' + _NEW33 + '";') in _r33l, _r33l)
check("§33 边界规则只挡真正越界处", _n33l == 2, "n=%d" % _n33l)
_at33 = _OLD33 + " 出现在行首\n"
_r33m, _n33m = pluginrename.rename(_at33, "a.yml", _OLD33, _NEW33)
check("§33 行首的旧名改(左边界=行首也合法)", _n33m == 1 and _r33m.startswith(_NEW33 + " 出现在行首"), "n=%d" % _n33m)
# 12-02/12-03 事故主回归: 命中行之间夹无命中行
_sp33 = ("line1 nohit\r\nline2 " + _OLD33 + " hit\r\nline3 nohit\r\n"
         "line4 " + _OLD33 + " hit\r\nline5 nohit\r\n")
_r33n, _n33n = pluginrename.rename(_sp33, "core.js", _OLD33, _NEW33)
_a33 = _sp33.split("\n")
_b33 = _r33n.split("\n")
check("§33 命中间夹无命中行: 行数守恒", len(_b33) == len(_a33), "%d->%d" % (len(_a33), len(_b33)))
check("§33 命中间夹无命中行: 命中数正确", _n33n == 2, "n=%d" % _n33n)
check("§33 命中间夹无命中行: 无命中行逐字节原样",
      _b33[0] == _a33[0] and _b33[2] == _a33[2] and _b33[4] == _a33[4] and _r33n.endswith("\r\n"),
      _r33n.replace("\r", "<CR>").replace("\n", "<LF>"))
check("§33 命中间夹无命中行: 命中行只差 token",
      _b33[1] == "line2 " + _NEW33 + " hit\r" and _b33[3] == "line4 " + _NEW33 + " hit\r",
      _r33n.replace("\r", "<CR>").replace("\n", "<LF>"))
_r33o, _n33o = pluginrename.rename(_r33n, "core.js", _OLD33, _NEW33)
check("§33 命中间夹无命中行: 重放幂等(0 命中返回原串对象)", _r33o is _r33n and _n33o == 0, "n=%d" % _n33o)
# 写前守恒校验(修复路径的最后一道闸): 输出只允许差在 token 替换上
check("§33 守恒校验: 正常替换放行", pluginrename.verify_replacement(_sp33, _r33n, _OLD33, _NEW33))
_cor33 = ("line1 nohit\r\nline2 " + _NEW33 + " hit\r\nline3 nohit\r\n"
          "line1 nohit\rline4 " + _NEW33 + " hit\r\nline5 nohit\r\n")  # 旧 bug 形态: 前段副本塞进命中行, 行内裸 CR
check("§33 守恒校验: 前段副本式写坏被拒",
      not pluginrename.verify_replacement(_sp33, _cor33, _OLD33, _NEW33))
check("§33 守恒校验: 行数变化被拒",
      not pluginrename.verify_replacement(_sp33, _sp33 + "extra\r\n", _OLD33, _NEW33))
check("§33 守恒校验: 空入参被拒",
      (not pluginrename.verify_replacement(None, _r33n, _OLD33, _NEW33))
      and (not pluginrename.verify_replacement(_sp33, _r33n, "", _NEW33)))
check("§33 守恒校验: 被跳过的路径式出现两侧对称放行",
      pluginrename.verify_replacement(
          "require('@deepseek-ai/dsh-" + _OLD33 + "/lib')\r\nrow==" + _OLD33 + "\r\n",
          "require('@deepseek-ai/dsh-" + _OLD33 + "/lib')\r\nrow==" + _NEW33 + "\r\n", _OLD33, _NEW33))

# ============================================================ §34 活体接管决策 ==
# 12-03 同语义(C# LiveTakeover): DSH 内自主重启后端口属主换人, 停止按钮对着旧 pid 就是
# 「丢失进程控制」。决策口径: 身份没核实不接 + 停止抑制窗口不接 + 同一 pid 不动 ——
# 停止按钮连着 kill_process_tree, 决策错就是误杀。用例与 Windows SmokeTests 同一套。
import takeover as _tk34

check("§34 retake: 换人+核实+非抑制",
      _tk34.dsh_should_retake(tracker_alive=True, tracked_pid=100, port_owner_pid=200,
                              port_owner_verified=True, suppressed=False))
check("§34 retake: 同 pid 不动", not _tk34.dsh_should_retake(True, 100, 100, True, False))
check("§34 retake: 身份未核实不接", not _tk34.dsh_should_retake(True, 100, 200, False, False))
check("§34 retake: 抑制窗不接", not _tk34.dsh_should_retake(True, 100, 200, True, True))
check("§34 retake: 跟踪对象已死不接", not _tk34.dsh_should_retake(False, 100, 200, True, False))
check("§34 adopt: 无账+壳没起+核实",
      _tk34.dsh_should_adopt_external(True, False, False, 200, True))
check("§34 adopt: 壳在跑不收(壳自己管 host, 收编搞乱停止语义)",
      not _tk34.dsh_should_adopt_external(True, True, False, 200, True))
check("§34 adopt: 抑制窗不收", not _tk34.dsh_should_adopt_external(True, False, True, 200, True))
check("§34 adopt: 有账不收", not _tk34.dsh_should_adopt_external(False, False, False, 200, True))
check("§34 adopt: 未核实不收", not _tk34.dsh_should_adopt_external(True, False, False, 200, False))
check("§34 llama adopt: 无账+非抑制+端口属主是 llama-server",
      _tk34.llama_should_adopt(True, False, 300, True))
check("§34 llama adopt: 抑制窗不接", not _tk34.llama_should_adopt(True, True, 300, True))
check("§34 llama adopt: 非 llama-server 不接", not _tk34.llama_should_adopt(True, False, 300, False))
check("§34 llama retake-after-exit: 死 pid 不算数, 端口上站着另一个 llama-server",
      _tk34.llama_should_retake_after_exit(400, 300, True))
check("§34 llama retake-after-exit: 同 pid(它自己退出后端口空)不接",
      not _tk34.llama_should_retake_after_exit(300, 300, True))
check("§34 llama retake-after-exit: 端口无属主不接", not _tk34.llama_should_retake_after_exit(400, None, False))
# fake_proc: 接管包装的 poll/kill 走 /proc, 不做真实进程操作
_fp34 = core.fake_proc(os.getpid())
check("§34 fake_proc: 活进程 poll()=None(仍活)", _fp34.poll() is None)
_fp34d = core.fake_proc(2 ** 22)   # 不存在的 pid
check("§34 fake_proc: 死 pid poll() 非 None", _fp34d.poll() is not None)

# ============================================================
# §35 下载面板(toolchain dl_state/dl_cancel + main 端点 + webui 接线; CS DlPanel 同语义)。
# 真下载真取消: 本机 HTTP 服务器, 慢流喂字节, 断言进度字段与"取消即全链中止不换源"。
# ============================================================
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler as _BH35

class _Hnd35(_BH35):
    mode = "finite"          # finite: 4MB 慢流一次发完; infinite: 无限慢流(供取消)
    hits = 0
    def do_GET(self):
        type(self).hits += 1
        finite = type(self).mode == "finite"
        total = 4 * 1048576 if finite else None
        self.send_response(200)
        if total:
            self.send_header("Content-Length", str(total))
        self.end_headers()
        chunk = b"\x35" * 131072
        try:
            if finite:
                sent = 0
                while sent < total:
                    self.wfile.write(chunk[: min(131072, total - sent)])
                    sent += 131072
                    time.sleep(0.1)
            else:
                while True:
                    self.wfile.write(chunk)
                    time.sleep(0.2)
        except Exception:
            pass
    def log_message(self, *a):
        pass

_srv35 = ThreadingHTTPServer(("127.0.0.1", 0), _Hnd35)
_port35 = _srv35.server_address[1]
threading.Thread(target=_srv35.serve_forever, daemon=True).start()
import hashlib as _hl35
_digest35 = "sha256:" + _hl35.sha256(b"\x35" * (4 * 1048576)).hexdigest()
_dest35 = os.path.join(_tmp, "dl35.bin")
_res35 = {}
def _run35():
    try:
        _res35["r"] = toolchain.download_asset("http://127.0.0.1:%d/file" % _port35, _dest35,
                                               4 * 1048576, None, 1200, _digest35)
    except Exception as ex:
        _res35["ex"] = ex
toolchain._DL_CANCEL.clear()
_t35 = threading.Thread(target=_run35)
_t35.start()
_seen35 = {}
for _ in range(80):
    _st35 = toolchain.dl_state()
    if _st35["active"] and _st35["got"] > 0:
        _seen35 = dict(_st35)
        break
    time.sleep(0.1)
check("在途下载必须喂进度(active/got/total/pct/bps/src, CS DlPanel 同字段)",
      bool(_seen35) and _seen35["total"] == 4 * 1048576 and (_seen35["pct"] or 0) > 0
      and (_seen35["bps"] or 0) > 0 and _seen35["src"] == "127.0.0.1", str(_seen35))
_t35.join(timeout=40)
_st35 = toolchain.dl_state()
check("下载完成后面板必须收摊(active=False 且 ended 已置)",
      _st35["active"] is False and _st35["ended"] > 0 and _st35["pct"] == 100.0, str(_st35))
check("下载产物落盘且通过 sha256 校验",
      _res35.get("r") == _dest35 and os.path.getsize(_dest35) == 4 * 1048576, str(_res35.get("ex")))

_Hnd35.mode = "infinite"
_Hnd35.hits = 0
_res35c = {}
def _run35c():
    try:
        toolchain.download_asset("http://127.0.0.1:%d/file" % _port35, _dest35 + "c",
                                 0, None, 1200, "sha256:" + "0" * 64)
    except Exception as ex:
        res35c_key = "ex"
        _res35c[res35c_key] = ex
toolchain._DL_CANCEL.clear()
_tc35 = threading.Thread(target=_run35c)
_tc35.start()
for _ in range(80):
    if toolchain.dl_state()["active"] and toolchain.dl_state()["got"] > 0:
        break
    time.sleep(0.1)
_ok35c = toolchain.dl_cancel()
_tc35.join(timeout=10)
check("取消必须中止在途下载且不换源(只打一个源, 报'已取消')",
      _ok35c is True and isinstance(_res35c.get("ex"), Exception)
      and "已取消" in str(_res35c.get("ex")) and _Hnd35.hits == 1
      and toolchain.dl_state()["active"] is False,
      "hits=%s ex=%s" % (_Hnd35.hits, _res35c.get("ex")))
check("空闲时取消必须如实返回 False(不得把取消旗插进下一次下载)",
      toolchain.dl_cancel() is False and not toolchain._DL_CANCEL.is_set(), "")
_srv35.shutdown()

_r35m = main.api_toolchain_dl_state({})
check("main 端点: toolchains/dl_state 回面板快照(ok+dl.active)",
      _r35m.get("ok") is True and isinstance(_r35m.get("dl"), dict)
      and _r35m["dl"].get("active") is False, str(_r35m))
_r35mc = main.api_toolchain_dl_cancel({})
check("main 端点: toolchains/dl_cancel 空闲时 cancelled=False",
      _r35mc.get("ok") is True and _r35mc.get("cancelled") is False, str(_r35mc))
_m35 = io.open("main.py", encoding="utf-8").read()
check("两个下载面板端点必须接进 POST 分发表(无入口=白建)",
      '"toolchains/dl_state"' in _m35 and '"toolchains/dl_cancel"' in _m35, "")
_js35 = io.open("webui/app.js", encoding="utf-8").read()
_i35 = io.open("webui/index.html", encoding="utf-8").read()
check("webui 必须接下载面板(dlPanel 面板/1s 进度轮询/源标签/取消按钮)",
      'id="dlPanel"' in _i35 and "renderDlPanel" in _js35
      and '"toolchains/dl_state"' in _js35 and '"toolchains/dl_cancel"' in _js35
      and "btnDlCancel" in _js35 and "下载中" in _js35, "")

# ============================================================
# §36 wiki 缺口功能同步(血缘矛盾闸四处/扫描本机/更新单飞/RowTip)。
# 行为级: 真 fixture 目录树 + 真 handler 调用; 反向对照: 放行形态必须照常登记。
# ============================================================
import updates  # noqa: E402  (§24 已导入, 此处显式声明依赖)

_fx36 = os.path.join(_tmp, "wiki36")
os.makedirs(os.path.join(_fx36, "prism-b936", "bin"), exist_ok=True)
open(os.path.join(_fx36, "prism-b936", "bin", "llama-server"), "wb").close()
os.chmod(os.path.join(_fx36, "prism-b936", "bin", "llama-server"), 0o755)
os.makedirs(os.path.join(_fx36, "nest36", "_llama_update", "x"), exist_ok=True)
open(os.path.join(_fx36, "nest36", "_llama_update", "x", "llama-server"), "wb").close()
os.chmod(os.path.join(_fx36, "nest36", "_llama_update", "x", "llama-server"), 0o755)
os.makedirs(os.path.join(_fx36, "gitcheck36", "bin", ".git"), exist_ok=True)
open(os.path.join(_fx36, "gitcheck36", "bin", "llama-server"), "wb").close()
os.chmod(os.path.join(_fx36, "gitcheck36", "bin", "llama-server"), 0o755)
os.makedirs(os.path.join(_fx36, "models", "llamacpp36", "bin"), exist_ok=True)
open(os.path.join(_fx36, "models", "llamacpp36", "bin", "llama-server"), "wb").close()
os.chmod(os.path.join(_fx36, "models", "llamacpp36", "bin", "llama-server"), 0o755)

check("内部/外部托管目录判定(路径形态): _llama_update/_quarantine/.lmstudio/.cache/llamadsh",
      updates.is_internal_or_foreign_path("/a/_llama_update/extracted") is True
      and updates.is_internal_or_foreign_path("/h/u/.lmstudio/extensions/backends/b") is True
      and updates.is_internal_or_foreign_path("/h/u/.cache/llamadsh/updates") is True
      and updates.is_internal_or_foreign_path("/home/u/.local/opt/llama.cpp") is False, "")
check("命名上溯: 结构叶名(bin)向上取第一个有意义的名, 普通叶名直接用",
      updates.name_from_dir("/x/llama.cpp/build/bin") == "llama.cpp"
      and updates.name_from_dir("/h/u/prism-b12232-sycl/bin") == "prism-b12232-sycl", "")

_hits36 = updates.scan_llama_installs(None, [os.path.join(_fx36, "prism-b936", "bin")],
                                      roots=[_fx36], deadline_secs=5)
_by36 = {h["name"]: h for h in _hits36}
check("扫描本机: 命中安装目录并上溯命名(bin 叶名 → prism-b936)",
      "prism-b936" in _by36 and _by36["prism-b936"]["dir"].endswith("/bin"), str(_hits36)[:260])
check("扫描本机: 内部目录(_llama_update)与模型目录(models)不得成为候选",
      _hits36 and all("_llama_update" not in h["dir"] and "/models/" not in h["dir"]
                      for h in _hits36), str(_hits36)[:260])
check("扫描本机: git checkout 目录被标记且非 GitHub 远端时 repo 为空(登记时回官方默认)",
      _by36.get("gitcheck36", {}).get("is_git_checkout") is True
      and _by36.get("gitcheck36", {}).get("repo") == "", str({k: _by36[k] for k in _by36 if k == "gitcheck36"}))
check("扫描本机: 已登记目录必须对账(already_registered)",
      _by36.get("prism-b936", {}).get("already_registered") is True, "")

_c36_cfg = main.CONFIG
try:
    main.CONFIG = {"CurrentProfile": "web", "Profiles": {"web": {"LlamaVariants": []}}}
    _r36a = main.api_toolchain_add_installed({"name": "prism-b936",
                                              "dir": os.path.join(_fx36, "prism-b936"), "repo": ""})
    check("血缘矛盾闸①: fork 家族名 × 官方仓库(空=默认官方) → add_installed 拒绝并给重登记指引",
          _r36a.get("ok") is not True and "prism" in (_r36a.get("error") or "")
          and "重新登记" in (_r36a.get("error") or ""), str(_r36a)[:220])
    _r36b = main.api_toolchain_add_installed({"name": "prism-b936",
                                              "dir": os.path.join(_fx36, "prism-b936"),
                                              "repo": "https://github.com/PrismML-Eng/llama.cpp"})
    check("反向对照: fork 名 × fork 仓库 → 照常登记(不误伤)", _r36b.get("ok") is True, str(_r36b)[:200])
    _r36c = main.api_toolchain_add_installed({"name": "llama-b12774",
                                              "dir": os.path.join(_fx36, "prism-b936"), "repo": ""})
    check("反向对照: 官方名 × 官方仓库 → 照常登记(不误伤描述性官方名)", _r36c.get("ok") is True, str(_r36c)[:200])
    _r36d = main.api_toolchain_install({"name": "prism-b936", "repo": "ggml-org/llama.cpp", "dir": "/tmp/x36"})
    check("血缘矛盾闸②: install 在请求期拒绝(不落 job)", bool(_r36d.get("error")) and "job" not in _r36d, str(_r36d)[:160])
    main.CONFIG["Profiles"]["web"] = {"LlamaVariants": [{"Name": "prism-b936", "Repo": "", "Dir": "/tmp/no36"}],
                                      "ActiveLlamaVariant": "prism-b936"}
    _r36e = main.api_toolchain_check_update({})
    check("血缘矛盾闸③: update/check 拒绝矛盾登记(不给'网络不通'误报)",
          bool(_r36e.get("error")) and "重新登记" in _r36e["error"], str(_r36e)[:160])
    main.CONFIG["Profiles"]["web"] = {"LlamaVariants": [{"Name": "prism-b936", "Repo": "", "Dir": "/tmp/no36"}],
                                      "ActiveLlamaVariant": ""}
    _r36e2 = main.api_toolchain_check_update({})
    check("血缘矛盾闸③b: 激活名未设置时按**兜底变体**的名判定(variants[0] 不漏检)",
          bool(_r36e2.get("error")) and "重新登记" in _r36e2["error"], str(_r36e2)[:160])
    _r36f = main.api_toolchain_update({})
    check("血缘矛盾闸④: update/do 拒绝矛盾登记且不落 job",
          bool(_r36f.get("error")) and "job" not in _r36f, str(_r36f)[:160])

    main.CONFIG["Profiles"]["web"] = {"LlamaVariants": [{"Name": "标准 llama.cpp", "Repo": "",
                                                         "Dir": os.path.join(_fx36, "prism-b936")}],
                                      "ActiveLlamaVariant": "标准 llama.cpp"}
    assert main.toolchain.try_begin_apply()
    try:
        _r36g = main.api_toolchain_update({})
        check("更新单飞: 入口在飞时拒绝第二个请求(CS LlamaApplyBusy 同语义)",
              bool(_r36g.get("error")) and "单飞" in _r36g["error"], str(_r36g)[:160])
    finally:
        main.toolchain.end_apply()
    assert main.toolchain.try_begin_apply()
    try:
        _ok36h, _msg36h = main.toolchain.apply_llama_update("/tmp/no36", {"asset_name": "x"})
        check("更新单飞: apply_llama_update 薄壳层拒并发(CAS 同语义)",
              _ok36h is False and "单飞" in _msg36h, _msg36h)
    finally:
        main.toolchain.end_apply()
    _ok36i, _msg36i = main.toolchain.apply_llama_update("/tmp/no36", {"asset_name": "x"})
    check("更新单飞: 锁释放后同一调用不得再报'单飞'(反向对照)",
          not ("单飞" in _msg36i), _msg36i)
finally:
    main.CONFIG = _c36_cfg

_real_scan36 = updates.scan_llama_installs
updates.scan_llama_installs = lambda log, known: [
    {"dir": "/x36", "name": "x36", "build": 1, "repo": "", "is_git_checkout": False,
     "already_registered": False}]
try:
    _r36s = main.api_toolchain_scan({})
    _jid36 = _r36s.get("job")
    _j36 = {}
    for _ in range(200):
        _j36 = main.api_job({"id": _jid36})
        if _j36.get("status") != "running":
            break
        time.sleep(0.05)
    check("toolchains/scan 端点: 任务化返回候选列表(ok/hits/count 形状齐)",
          _j36.get("status") == "done" and (_j36.get("result") or {}).get("ok") is True
          and isinstance((_j36.get("result") or {}).get("hits"), list)
          and "count" in (_j36.get("result") or {}), str(_j36)[:240])
finally:
    updates.scan_llama_installs = _real_scan36

_m36 = io.open("main.py", encoding="utf-8").read()
check("toolchains/scan 必须接进 POST 分发表(无入口=白建)", '"toolchains/scan"' in _m36, "")
_js36 = io.open("webui/app.js", encoding="utf-8").read()
_i36 = io.open("webui/index.html", encoding="utf-8").read()
check("webui 必须有 🔍扫描本机入口与勾选登记链(入口在管理弹窗 mgrScan / scanRow / variants/add_installed)",
      'id="mgrScan"' in _js36 and "scanRow" in _js36 and 'api("toolchains/variants/add_installed"' in _js36,
      "")
check("参数行 RowTip 必须带旗标名(CS RowTipText 同口径: --flag\\n说明)",
      '"--" + d.flag' in _js36, "")
_c36a = toolchain._asset_candidates("http://127.0.0.1:1/f.bin")
_c36b = toolchain._asset_candidates("https://github.com/ggml-org/llama.cpp/releases/download/b1/x.zip")
_c36c = toolchain._asset_candidates("https://api.github.com/repos/a/b/releases/latest")
# ============================================================
# §37 Windows 功能对齐(界面/路由/窗口行为): 端点行为级 + 界面契约 + 反向对照。
# ============================================================
_c37 = main.CONFIG
# 接缝本节自管: 前面某节会把 main.CONVERTER 换成函数且不还原(api_status 要读 .running)
_conv37 = main.CONVERTER
main.CONVERTER = types.SimpleNamespace(running=False)
try:
    main.CONFIG = {"CurrentProfile": "web", "Profiles": {
        "web": {"DshDir": "/saved", "VramBreakerEnabled": False, "VramBreakerType": 0,
                "VramBreakerValue": 90.0, "MinimizeToTray": True},
        "p2": {"DshDir": "/x"}}}
    _s37 = main.api_status({})
    check("status 必须带 Windows 同名字段: lan_ip / vram_breaker",
          isinstance(_s37.get("lan_ip"), str) and "." in _s37["lan_ip"]
          and _s37["vram_breaker"] == {"enabled": False, "type": "pct", "value": 90.0, "triggered": False},
          str({k: _s37.get(k) for k in ("lan_ip", "vram_breaker")}))
    check("breaker GET: 回当前值(pct/gb 口径)",
          main.api_breaker_get({})["type"] == "pct" and main.api_breaker_get({})["enabled"] is False, "")
    _b37 = main.api_breaker_set({"enabled": True, "type": "gb", "value": 20})
    check("breaker POST: 设置即时生效并写进当前方案(不落盘由调用方 config/save)",
          _b37.get("enabled") is True and _b37.get("type") == "gb" and _b37.get("value") == 20.0
          and "note" in _b37
          and main.CONFIG["Profiles"]["web"]["VramBreakerType"] == 1
          and main.CONFIG["Profiles"]["web"]["VramBreakerValue"] == 20.0, str(_b37))
    check("breaker POST: percent 别名归一为 pct",
          main.api_breaker_set({"type": "percent"})["type"] == "pct", "")
    check("breaker POST: 空/未知字段/非法 type/非正数/非布尔 全部拒绝",
          bool(main.api_breaker_set({}).get("error")) and bool(main.api_breaker_set({"bogus": 1}).get("error"))
          and bool(main.api_breaker_set({"type": "tb"}).get("error"))
          and bool(main.api_breaker_set({"value": 0}).get("error"))
          and bool(main.api_breaker_set({"value": "abc"}).get("error"))
          and bool(main.api_breaker_set({"enabled": "yes"}).get("error")), "")
    _p37 = main.api_profiles({})
    check("profiles GET: current/names/configs 三字段(Windows 同形)",
          _p37["current"] == "web" and _p37["names"] == ["web", "p2"] and "p2" in _p37["configs"], str(_p37)[:120])
    check("profiles/use: 缺名/未知名必须拒绝并列出可用方案",
          "缺" in (main.api_profiles_use({}).get("error") or "")
          and "p2" in (main.api_profiles_use({"name": "nope"}).get("error") or ""), "")
    _old_pc37, _old_persist37 = main.persist_config, None
    main.persist_config = lambda: None
    try:
        _u37 = main.api_profiles_use({"name": "p2"})
    finally:
        main.persist_config = _old_pc37
    check("profiles/use: 切换当前方案并回执", _u37.get("ok") is True and main.CONFIG["CurrentProfile"] == "p2", str(_u37))
    main.CONFIG["CurrentProfile"] = "web"
    _d37 = main.api_dsh_status({})
    check("dsh/status: running/status/pid/dir/url 形状(Windows 同形)",
          _d37.get("ok") is True and "running" in _d37 and "status" in _d37 and _d37.get("dir") == "/saved"
          and _d37.get("url", "").endswith(":3080"), str(_d37)[:140])
    check("llama/raw: 非法 path 与离线都必须如实拒绝",
          "仅支持" in (main.api_llama_raw({"path": "nope"}).get("error") or "")
          and (main.api_llama_raw({"path": "slots"}).get("error") or "") != "", "")
    check("dsh/backup inspect: 坏路径如实拒绝", bool(main.api_dsh_backup({"inspect": "/no/such.zip"}).get("error")), "")
    check("dsh/restore: 缺 zip 拒绝", "zip" in (main.api_dsh_restore({}).get("error") or ""), "")
    _old_dsh_st37 = main.DSH.status
    main.DSH.status = "running"
    try:
        _rr37 = main.api_dsh_restore({"zip": "/no/such.zip"})
    finally:
        main.DSH.status = _old_dsh_st37
    check("dsh/restore: DSH 运行中必须拒绝并带 code=dsh_running(Windows 同口径)",
          _rr37.get("code") == "dsh_running" and "job" not in _rr37, str(_rr37)[:120])
    _g37 = main.api_diag({})
    check("diag: 诊断文本含标题/版本/系统/日志目录与三段日志(复制诊断用)",
          _g37.get("ok") is True and "LlamaDSH Launcher 诊断信息" in _g37["text"]
          and "程序版本" in _g37["text"] and "run.log" in _g37["text"] and "error.log" in _g37["text"]
          and "crash.log" in _g37["text"], str(_g37)[:120])
    check("window: 非法 action 拒绝", bool(main.api_window({"action": "fly"}).get("error")), "")
    # 扫描登记不切换当前变体(CS Scan 登记语义)
    main.CONFIG["Profiles"]["web"]["LlamaVariants"] = [{"Name": "keep-me", "Dir": "/tmp/k", "Repo": ""}]
    main.CONFIG["Profiles"]["web"]["ActiveLlamaVariant"] = "keep-me"
    main.CONFIG["Profiles"]["web"]["LlamaDir"] = "/tmp/k"
    main.persist_config = lambda: None
    try:
        _a37 = main.api_toolchain_add_installed({"name": "llama-b12774x",
                                                 "dir": os.path.join(_fx36, "prism-b936"),
                                                 "repo": "", "activate": False})
    finally:
        main.persist_config = _old_pc37
    check("add_installed activate:false → 只加列表, 不切换当前变体(扫描登记不抢当前)",
          _a37.get("ok") is True and main.CONFIG["Profiles"]["web"]["ActiveLlamaVariant"] == "keep-me"
          and main.CONFIG["Profiles"]["web"]["LlamaDir"] == "/tmp/k", str(_a37)[:140])
finally:
    main.CONFIG = _c37
    main.CONVERTER = _conv37

_src37 = io.open("main.py", encoding="utf-8").read()
check("GET 路由表必须含 Windows 同名只读端点(monitor/preview/profiles/breaker/llama·raw/node·status/dsh·status/diag)",
      all(k in _src37 for k in ('"monitor", "preview", "profiles", "breaker", "llama/raw", "node/status"',
                                '"dsh/status", "diag"')), "")
_js37 = io.open("webui/app.js", encoding="utf-8").read()
_i37 = io.open("webui/index.html", encoding="utf-8").read()
check("界面必须有 Windows 同款入口: 局域网共享卡/重启 Llama·DSH/📷/备份·恢复插件环境",
      all(x in _i37 for x in ('id="btnLanShare"', 'id="inLanApiKey"', 'id="lblLanHint"',
                              'id="btnLlamaRestart"', 'id="btnDshRestart"',
                              'id="btnSnapshot"', 'id="btnDshBackupCfg"', 'id="btnDshRestoreCfg"',
                              'id="monBarCaption"')), "")
check("局域网共享: 判定=host 勾选且值 0.0.0.0; 密钥框与 api-key 参数双向镜像",
      'x.role === "host"' in _js37 and '"0.0.0.0"' in _js37 and '"127.0.0.1"' in _js37
      and 'UI_VAL["api-key"] = { Enabled: $("inLanApiKey").value.length > 0' in _js37
      and "未设 API 密钥" in _js37, "")
check("重启: 停止确认 + 等彻底退出(25s/40s 超时后重探) + 失败取消重启",
      "async function restartLlama" in _js37 and "async function restartDsh" in _js37
      and 'waitGone("llama", 25000)' in _js37 and 'waitGone("dsh", 40000)' in _js37
      and "已取消重启" in _js37 and "确定要停止 Llama 服务吗" in _js37, "")
check("推理状态条只摆真实量: 不得再出现写死的假进度, 且带语义标签(SetMonBar 同语义)",
      '"40%"' not in _js37 and "setMonBar" in _js37
      and all(x in _js37 for x in ('"Prompt 预填充进度"', '"生成配额进度"', '"上下文占用"')), "")
check("托盘行为保持用户原设计: 关窗恒收进托盘, 不引入「关闭最小化到托盘」开关与关窗即退出路径",
      "chkMinimizeToTray" not in _js37 and "chkMinimizeToTray" not in _i37
      and "quit_app_from_window" not in io.open("client.py", encoding="utf-8").read()
      and "MinimizeToTrayExplicit" not in _src37, "")
check("扫描弹窗: 未登记默认勾选、已登记置灰、名称去重、不切换当前(activate:false)",
      'disabled" : "checked"' in _js37 and 'activate: false' in _js37 and '" (" + n + ")"' in _js37, "")
check("模型自动填充: alias 不覆盖手改 + mmproj 仅在为空时自动关联",
      "async function autoFillModel" in _js37 and "cur === _lastAutoAlias" in _js37
      and '!$("inMmproj").value.trim()' in _js37, "")
check("Node 状态三态文案对齐 Windows(✅/⚠️/❌ 与 ⬆ 可更新)",
      "⬆ 可更新" in _js37 and "不满足要求（DSH 需要 v24+）" in _js37 and "未找到 pnpm" in _js37, "")
# 截图管线: GET 路由表 + 标记往返(行为级)
import tempfile as _tf37
_md37 = main._marker_dir()
for _n37 in ("snapshot", "snapshot-result"):
    try: os.remove(os.path.join(_md37, _n37))
    except OSError: pass
check("GET 专用路由: breaker=查询(不是设置) / profiles / diag / snapshot 只读端点不得 500",
      main.GET_ROUTES.get("breaker") is main.api_breaker_get
      and main.GET_ROUTES.get("profiles") is main.api_profiles
      and main.GET_ROUTES.get("diag") is main.api_diag
      and main.GET_ROUTES.get("snapshot") is main.api_snapshot_poll
      and set(main.Handler._GET_API) >= {"profiles", "breaker", "diag", "snapshot", "dsh/status", "llama/raw"}, "")
check("截图: 零尺寸矩形拒绝(监测页没显示时如实报错)",
      bool(main.api_snapshot({"x": 0, "y": 0, "w": 0, "h": 0}).get("error")), "")
_q37 = main.api_snapshot({"x": 10, "y": 20, "w": 300, "h": 200})
_m37 = os.path.join(_md37, "snapshot")
check("截图: 请求落成标记(窗口壳轮询取走)", _q37.get("queued") is True and os.path.isfile(_m37), str(_q37))
check("截图: 轮询在无结果时 done=False", main.api_snapshot_poll({}).get("done") is False, "")
with open(os.path.join(_md37, "snapshot-result"), "w", encoding="utf-8") as _f37:
    json.dump({"ok": False, "fallback": "svg", "error": "x"}, _f37)
_r37 = main.api_snapshot({"poll": True})
check("截图: 轮询取回窗口壳结果且不被服务层改写 ok(失败必须仍是失败), 取后即清",
      _r37.get("done") is True and _r37.get("ok") is False and _r37.get("fallback") == "svg"
      and not os.path.exists(os.path.join(_md37, "snapshot-result")), str(_r37))
try: os.remove(_m37)
except OSError: pass
_cl37 = io.open("client.py", encoding="utf-8").read()
check("窗口壳: 缺 python3-gi-cairo 时必须立即回执回退(不得让页面等到超时)",
      "import gi._gi_cairo" in _cl37 and '"fallback": "svg"' in _cl37, "")
check("webui: 截图回退路径(窗口壳不可用/缺能力 → 矢量快照并说明原因)",
      "async function snapshotSvgFallback" in _js37 and 'r.fallback === "svg"' in _js37, "")
_cli37 = io.open("cli.py", encoding="utf-8").read()
check("Linux 内置 CLI: 命令集与退出码契约(0/1/2/3)随包发布",
      os.path.isfile("llamadsh-cli") and "cli_main" in _cli37 and "LLAMADSH_AGENT_TIMEOUT" in _cli37, "")

check("候选链: 非 GitHub 域族(本地/自建源)恒单候选直连, GitHub 资产与 API 照常带镜像",
      _c36a == ["http://127.0.0.1:1/f.bin"]
      and len(_c36b) > 1 and all("github.com" in u for u in _c36b)
      and len(_c36c) > 1 and all("api.github.com" in u for u in _c36c),
      str(_c36a) + " / " + str(len(_c36b)) + " / " + str(len(_c36c)))

# 39. DSH 本地源码快照的更新路径(2026-12-05 真机: ~/.local/share/deepseek-harness 是单提交、
#     无远端的快照, "检查更新"只弹"没有配置 git 远端", 用户没法更新)。全部用真 git 仓库行为级验证:
#     上游 = 本地裸仓库(两个提交), 快照 = 另起根提交、内容等于上游第一个提交、不配远端。
_up39 = os.path.join(_tmp, "up39.git")
_seed39 = os.path.join(_tmp, "seed39")
_sn39 = os.path.join(_tmp, "snap39")
_sp24.run(["git", "init", "-q", "--bare", "-b", "master", _up39], capture_output=True)
os.makedirs(_seed39)
_io39 = io.open(os.path.join(_seed39, "a.txt"), "w", encoding="utf-8"); _io39.write("1\n"); _io39.close()
_git24(_seed39, "init", "-q", "-b", "master")
_git24(_seed39, "add", "a.txt"); _git24(_seed39, "commit", "-q", "-m", "c1")
_c39_1 = _git24(_seed39, "rev-parse", "HEAD").stdout.strip()
_git24(_seed39, "remote", "add", "origin", _up39)
_git24(_seed39, "push", "-q", "origin", "master")
_io39 = io.open(os.path.join(_seed39, "a.txt"), "w", encoding="utf-8"); _io39.write("2\n"); _io39.close()
_git24(_seed39, "commit", "-q", "-am", "c2")
_c39_2 = _git24(_seed39, "rev-parse", "HEAD").stdout.strip()
_git24(_seed39, "push", "-q", "origin", "master")
# 快照: 只带 c1 的文件, 新根提交, 无远端 (与本机形态一致)
os.makedirs(_sn39)
_io39 = io.open(os.path.join(_sn39, "a.txt"), "w", encoding="utf-8"); _io39.write("1\n"); _io39.close()
_git24(_sn39, "init", "-q", "-b", "master")
_git24(_sn39, "add", "a.txt"); _git24(_sn39, "commit", "-q", "-m", "chore: local source snapshot")
_sn_head39 = _git24(_sn39, "rev-parse", "HEAD").stdout.strip()
_r39a = updates.dsh_check_update(_sn39)
check("快照(无远端)检查更新: cause=no_remote 且带 adoptable/upstream(前端据此给一键指向)",
      _r39a.get("cause") == "no_remote" and _r39a.get("adoptable") is True
      and _r39a.get("upstream") == updates.DSH_UPSTREAM
      and "deepseek-ai" in updates.DSH_UPSTREAM, str(_r39a)[:200])
_ok39, _m39 = updates.dsh_set_upstream(_sn39, _up39)
_has39 = _git24(_sn39, "remote").stdout.split()
check("dsh_set_upstream: 只做 remote add(工作区/HEAD 一个字节不动)",
      _ok39 is True and _has39 == ["origin"]
      and _git24(_sn39, "rev-parse", "HEAD").stdout.strip() == _sn_head39
      and _git24(_sn39, "status", "--porcelain").stdout.strip() == "", str((_ok39, _m39, _has39)))
_ok39b, _m39b = updates.dsh_set_upstream(_sn39, "https://example.invalid/other.git")
check("反向对照: 已有远端时必须拒绝, 绝不覆盖用户自己配的 origin",
      _ok39b is False and "不覆盖" in _m39b
      and _git24(_sn39, "remote", "get-url", "origin").stdout.strip() == _up39, str((_ok39b, _m39b)))
_r39c = updates.dsh_check_update(_sn39)
check("指上游后检查: 不再报错, 识别为 snapshot 且 ahead=1/behind=2(快照与上游无共同祖先)",
      not _r39c.get("error") and _r39c.get("snapshot") is True
      and _r39c.get("ahead") == 1 and _r39c.get("behind") == 2, str(_r39c)[:200])
_r39d = updates.dsh_check_update(_seed39)
check("反向对照: 正常克隆(非单提交)不得被标成 snapshot",
      not _r39d.get("error") and _r39d.get("snapshot") is False and _r39d.get("ahead") == 0, str(_r39d)[:160])
# 工作区不干净: 拒绝且零改动
_io39 = io.open(os.path.join(_sn39, "a.txt"), "w", encoding="utf-8"); _io39.write("mine\n"); _io39.close()
_io39 = io.open(os.path.join(_sn39, "notes.txt"), "w", encoding="utf-8"); _io39.write("x\n"); _io39.close()
_ok39d, _m39d = updates.dsh_pull(_sn39, lambda t: None)
check("快照对齐: 工作区不干净必须拒绝并列出改动(未跟踪文件也在内), 拒绝后零改动",
      _ok39d is False and "工作区不干净" in _m39d and "notes.txt" in _m39d
      and _git24(_sn39, "rev-parse", "HEAD").stdout.strip() == _sn_head39
      and io.open(os.path.join(_sn39, "a.txt"), encoding="utf-8").read() == "mine\n"
      and not [b for b in _git24(_sn39, "branch", "--list", "launcher-snapshot-*").stdout.split()],
      str((_ok39d, _m39d[:160])))
_git24(_sn39, "checkout", "-q", "--", "a.txt"); os.remove(os.path.join(_sn39, "notes.txt"))
_logs39 = []
_ok39e, _m39e = updates.dsh_pull(_sn39, _logs39.append)
_b39 = [b for b in _git24(_sn39, "branch", "--list", "launcher-snapshot-*").stdout.split()]
check("快照对齐: 干净工作区 → 当前分支对齐到上游头, 旧快照保留在 launcher-snapshot-* 分支",
      _ok39e is True and _git24(_sn39, "rev-parse", "HEAD").stdout.strip() == _c39_2
      and len(_b39) == 1 and _b39[0].endswith(_sn_head39[:8])
      and _git24(_sn39, "rev-parse", _b39[0]).stdout.strip() == _sn_head39
      and io.open(os.path.join(_sn39, "a.txt"), encoding="utf-8").read() == "2\n"
      and "重建" in _m39e, str((_ok39e, _m39e[:160], _b39)))
_r39f = updates.dsh_check_update(_sn39)
check("对齐后再检查: 已是最新(behind=0, 非快照), 走回普通 pull 路径",
      not _r39f.get("error") and _r39f.get("behind") == 0 and _r39f.get("snapshot") is False, str(_r39f)[:160])
_js39 = io.open(os.path.join("webui", "app.js"), encoding="utf-8").read()
check("webui: 无远端对话框给'指向上游并检查', 单提交快照给'对齐到上游'而不是'有未推送提交'",
      'api("update/dsh_remote"' in _js39 and "r.cause === \"no_remote\" && r.adoptable" in _js39
      and "if (r.snapshot) {" in _js39
      and _js39.index("if (r.snapshot) {") < _js39.index("if (r.ahead > 0 && !r.snapshot) {"), "")
check("路由表: update/dsh_remote 已注册(前端有入口但服务端没路由 = 一键指向必 404)",
      ("update/dsh_remote",) in main.ROUTES, "")
# 直连低速守卫: 被黑洞的直连必须在 lowSpeedTime 内让位给镜像, 而不是等满 120s
_src39 = io.open("updates.py", encoding="utf-8").read()
check("直连 fetch 带 http.lowSpeedTime 守卫(直连被黑洞时 ~20s 内转镜像, 不再等满超时)",
      "http.lowSpeedTime=20" in _src39 and "_git_fetch_budget(" in _src39 and "dsh_dir, direct_timeout)" in _src39 and "direct_timeout=120" in _src39, "")
# 39.1 抓取超时必须**整组**杀掉: subprocess.run(timeout=) 只杀直接子进程 git, 下面的 remote-https /
#      index-pack 成孤儿继续下载并往 tmp_pack_* 写(真机实测 index-pack 在父进程死后还在跑)。
#      用假 git 脚本复现"父进程 + 长寿命子进程 + 半截包"形态, 行为级断言三者都被收干净。
_fg39 = os.path.join(_tmp, "fakegit39")
os.makedirs(_fg39, exist_ok=True)
_io39 = io.open(os.path.join(_fg39, "git"), "w", encoding="utf-8")
_io39.write("#!/bin/sh\nmkdir -p .git/objects/pack\n"
            "sleep 6" "0 &\necho partial > .git/objects/pack/tmp_pack_fake39\nwait\n")
_io39.close()
os.chmod(os.path.join(_fg39, "git"), 0o755)
_fw39 = os.path.join(_tmp, "fetchwork39")
os.makedirs(_fw39, exist_ok=True)
_path39 = os.environ.get("PATH")
os.environ["PATH"] = _fg39 + os.pathsep + _path39
try:
    _t039 = time.time()
    _rc39, _err39, _to39 = updates._git_fetch_budget(["fetch", "origin"], _fw39, 2)
finally:
    os.environ["PATH"] = _path39
_dt39 = time.time() - _t039
# pgrep 模式写成 "6[0]": 这套自测常被包在 bash -c 里跑, 命令行里若原样出现 "sleep 60" 会被 pgrep -f 自匹配
_orphan39 = _sp24.run(["pgrep", "-f", "sleep 6[0]"], capture_output=True, text=True).stdout.split()
check("抓取超时: 按预算及时返回并标记超时, stderr 说明已中止",
      _to39 is True and _rc39 != 0 and _dt39 < 10 and "已中止" in _err39, str((_to39, _rc39, round(_dt39, 1))))
check("抓取超时: 整组杀掉(不留 index-pack 式孤儿子进程), 并清掉半截 tmp_pack_*",
      not _orphan39 and not os.path.exists(os.path.join(_fw39, ".git", "objects", "pack", "tmp_pack_fake39")),
      str(_orphan39))

# 40. 变体/版本管理重做(2026-12-05 用户四条反馈: 自动检索与扫描重复 / 扫到的版本不进下拉 /
#     更新是否真按每个变体 / 运行环境页按钮乱换行)。对齐 CS LlamaManagerWindow。
_app40 = io.open(os.path.join("webui", "app.js"), encoding="utf-8").read()
_idx40 = io.open(os.path.join("webui", "index.html"), encoding="utf-8").read()
_css40 = io.open(os.path.join("webui", "style.css"), encoding="utf-8").read()
_calls40 = set(_re.findall(r'api\("([A-Za-z0-9_/]+)"', _app40))
_known40 = set(k[0] for k in main.ROUTES) | set(main.GET_ROUTES)
_unknown40 = sorted(_calls40 - _known40)
check("webui 里每个 api(\"路径\") 字面量都必须是已注册路由(事故: toolchains/add_installed 少了 variants/ → unknown api, 扫到的版本一个都登记不上)",
      len(_calls40) > 30 and not _unknown40, str(_unknown40))
check("反向对照: 同一判定能认出那条写错的路径(证明上面不是恒真)",
      "toolchains/add_installed" not in _known40 and "toolchains/variants/add_installed" in _known40, "")
# 页面元素契约: JS 里 $("x") 引用的每个 id 都必须存在(静态 index.html 或 JS 模板里动态建的)。
# nodeLog 从运行环境页移走后若还有残留引用, 就是 "$(...) is null" 式的运行期崩溃。
_ids_js40 = set(_re.findall(r'\$\("([A-Za-z0-9_]+)"', _app40))
_ids_have40 = set(_re.findall(r'id="([A-Za-z0-9_]+)"', _idx40)) | set(_re.findall(r'id="([A-Za-z0-9_]+)"', _app40))
_dyn40 = set(i for i in _ids_js40 if i.endswith("_") or i == "sec")   # 动态前缀: $("pv_" + …) / $("sec" + …)
_missing40 = sorted(_ids_js40 - _ids_have40 - _dyn40)
check("app.js 引用的每个元素 id 都存在(静态或动态创建)", not _missing40, str(_missing40))
check("运行环境页对齐 CS: 主页只留「🗂 管理引擎版本」入口, 安装/添加/扫描/移除不再挤在主页一行",
      'id="btnManageLlama"' in _idx40 and 'id="btnScanLlama"' not in _idx40
      and 'id="btnAddVariant"' not in _idx40 and 'id="btnRemoveVariant"' not in _idx40
      and 'id="btnAddInstalled"' not in _idx40 and "async function llamaManager" in _app40, "")
for _b40 in ("mgrInstall", "mgrAdd", "mgrScan", "mgrUpd", "mgrActive", "mgrRemove", "mgrRefresh"):
    check("管理弹窗按钮齐全(CS LlamaManagerWindow 六个操作 + 刷新): " + _b40, ('id="%s"' % _b40) in _app40, "")
check("管理弹窗: 检查更新/设为当前/移除都作用于**选中的那一行**(不是激活变体)",
      "checkUpdateLlama(selName)" in _app40 and 'api("toolchains/variants/switch", { name: v.name })' in _app40
      and 'api("toolchains/variants/remove", { name: v.name })' in _app40
      and 'api("toolchains/update", { name })' in _app40
      and 'api("toolchains/check_update", { name }, 30000)' in _app40, "")
check("主页「🔄 检查更新」(llama) 点名下拉框里的当前版本, 且未安装/共用目录时不弹更新框",
      'api("toolchains/update", { name })' in _app40 and "r.shared_with" in _app40 and "r.installed" in _app40, "")
check("更新确认框写明后端来源(按目录里已装的 / 按显卡手选)与落盘目录",
      'r.backend_source === "detected" ? "按目录里已装的"' in _app40 and "将下载并整目录覆盖到:" in _app40, "")
check("任务日志有落点: 引擎管理弹窗开时写弹窗日志框, 否则进「运行日志」(运行环境页不再放日志框)",
      "_jobLogEl" in _app40 and 'id="mgrLog"' in _app40 and "nodeLog" not in _idx40 and "nodeLog" not in _app40, "")
check("运行环境页样式: 卡片 + 110px 标签列 + 按钮行固定从标签列右侧起排(不再回退到卡片最左)",
      ".envCard {" in _css40 and ".elbl { flex: none; width: 110px; min-width: 110px;" in _css40
      and ".ebtns { margin: 0 8px 0 110px; display: flex; flex-wrap: wrap;" in _css40
      and ".envBtn { height: 30px; min-width: 92px;" in _css40, "")

# ---- 后端探测(已装目录里实际装的是什么) ----
_fx40 = os.path.join(_tmp, "fx40")
for _sub40, _libs40 in (("rocm", ["libggml-hip.so", "libggml-cpu.so"]), ("vk", ["libggml-vulkan.so.0"]),
                        ("both", ["libggml-vulkan.so", "libggml-hip.so"]),
                        ("cpu", ["libggml-cpu-alderlake.so"]), ("empty", [])):
    _d40 = os.path.join(_fx40, _sub40)
    os.makedirs(_d40, exist_ok=True)
    open(os.path.join(_d40, "llama-server"), "wb").close()
    os.chmod(os.path.join(_d40, "llama-server"), 0o755)
    for _l40 in _libs40:
        open(os.path.join(_d40, _l40), "wb").close()
os.makedirs(os.path.join(_fx40, "cuda_bin", "build", "bin"), exist_ok=True)
open(os.path.join(_fx40, "cuda_bin", "build", "bin", "llama-server"), "wb").close()
os.chmod(os.path.join(_fx40, "cuda_bin", "build", "bin", "llama-server"), 0o755)
open(os.path.join(_fx40, "cuda_bin", "build", "bin", "libggml-cuda.so"), "wb").close()
_det40 = {k: toolchain.detect_backend(os.path.join(_fx40, k)) for k in ("rocm", "vk", "both", "cuda_bin", "cpu", "empty")}
check("后端探测: libggml-hip→rocm / libggml-vulkan→vulkan / 二进制在 build/bin 时看它旁边的库(cuda)",
      _det40["rocm"] == "rocm" and _det40["vk"] == "vulkan" and _det40["cuda_bin"] == "cuda", str(_det40))
check("后端探测: 同时带 HIP 与 Vulkan 时同 CS 顺序取 ROCm; 纯 CPU 构建/空目录探测不到('')",
      _det40["both"] == "rocm" and _det40["cpu"] == "" and _det40["empty"] == "", str(_det40))
_ub40, _ubs40 = toolchain.update_backend(os.path.join(_fx40, "rocm"), {"LlamaBackend": "vulkan"})
_ub40b, _ubs40b = toolchain.update_backend(os.path.join(_fx40, "empty"), {"LlamaBackend": "vulkan"})
check("更新已装目录: 目录里是 ROCm 就用 ROCm 包(手选 vulkan 也不改), 探测不到才回落手选/显卡",
      _ub40 == "rocm" and _ubs40 == "detected" and _ub40b == "vulkan" and _ubs40b == "resolved",
      str((_ub40, _ubs40, _ub40b, _ubs40b)))
_ex40 = os.path.join(_fx40, "rocm", "llama-server")
_lbs40 = []
_real_run40 = toolchain.subprocess.run
toolchain.subprocess.run = lambda *a, **k: (_lbs40.append(a) or type("R", (), {"stdout": "", "stderr": "build 11960"})())
try:
    toolchain._ver_cache.pop(os.path.realpath(_ex40), None)
    _r040 = toolchain.local_build(_ex40); _r140 = toolchain.local_build(_ex40); _r240 = toolchain.local_build(_ex40)
finally:
    toolchain.subprocess.run = _real_run40
    toolchain._ver_cache.pop(os.path.realpath(_ex40), None)
check("build 号探测有缓存: 同一个没变过的 llama-server 只真跑一次 --version(变体面板每次刷新都要)",
      len(_lbs40) == 1 and _r140 == 11960, str(_lbs40))

# ---- 检查更新/更新: 按点名的变体, 不是激活变体 ----
_prof40 = {"LlamaVariants": [{"Name": "甲-ROCm", "Repo": "ggml-org/llama.cpp", "Dir": os.path.join(_fx40, "rocm")},
                             {"Name": "乙-Vulkan", "Repo": "ggml-org/llama.cpp", "Dir": os.path.join(_fx40, "vk")},
                             {"Name": "丙-共用", "Repo": "ggml-org/llama.cpp", "Dir": os.path.join(_fx40, "vk")}],
           "ActiveLlamaVariant": "甲-ROCm", "LlamaBackend": ""}
_saved_tc40 = {n: getattr(toolchain, n) for n in
               ("fetch_latest_llama_release", "local_build", "inside_git_checkout", "is_internal_or_foreign_dir")}
_saved_lu40 = updates.llama_update
_fetch40, _apply40, _strict40 = [], [], []
_cfg40 = main.CONFIG
_cur40 = main.current_profile
try:
    main.CONFIG = {"CurrentProfile": "t40", "Profiles": {"t40": _prof40}}
    main.current_profile = lambda: ("t40", _prof40)
    toolchain.fetch_latest_llama_release = lambda repo, backend, jl, *a, **k: (
        _fetch40.append((repo, backend)), _strict40.append(k.get("strict_backend", False))) and None or \
        {"build": 13000, "tag": "b13000", "asset_name": "a-%s.tar.gz" % backend, "size": 1}
    toolchain.local_build = lambda d: 11960
    toolchain.inside_git_checkout = lambda d, *a, **k: False
    toolchain.is_internal_or_foreign_dir = lambda d: (False, "")
    updates.llama_update = lambda d, log, jl, repo=None, backend=None, strict_backend=False: (
        _apply40.append((d, repo, backend, strict_backend)) or (True, "ok"))
    _v40, _n40, _e40 = main._pick_variant({"name": "乙-Vulkan"})
    check("点名变体: 传 name 就按名字选(与激活变体无关), 没传取激活的, 名字不存在如实报错",
          _n40 == "乙-Vulkan" and _v40 is _prof40["LlamaVariants"][1]
          and main._pick_variant({})[1] == "甲-ROCm"
          and main._pick_variant({"name": "不存在"})[2].startswith("变体不存在"), str((_n40, _e40)))
    _r40 = main.api_toolchain_check_update({"name": "乙-Vulkan"})
    check("检查更新(点名乙): 查的是乙的目录, 后端按乙目录里实际装的 vulkan, 不是激活甲的 rocm",
          _fetch40 == [("ggml-org/llama.cpp", "vulkan")] and _r40.get("variant") == "乙-Vulkan"
          and _r40.get("dir") == os.path.join(_fx40, "vk") and _r40.get("backend") == "vulkan"
          and _r40.get("backend_source") == "detected" and _strict40 == [True], str(_r40)[:300])
    _r40b = main.api_toolchain_check_update({"name": "丙-共用"})
    check("共用目录: 检查结果点名同目录的其它变体(前端据此不弹更新框)",
          _r40b.get("shared_with") == ["乙-Vulkan"] and _r40b.get("dir") == os.path.join(_fx40, "vk"), str(_r40b)[:200])
    _j40 = main.api_toolchain_update({"name": "丙-共用"})
    check("共用目录闸: 更新被拒且不落任务(更新丙=连乙一起改), 文案指明与谁共用",
          bool(_j40.get("error")) and "job" not in _j40 and "乙-Vulkan" in _j40["error"] and "管理引擎版本" in _j40["error"],
          str(_j40)[:200])
    _prof40["LlamaVariants"] = _prof40["LlamaVariants"][:2]      # 撤掉共用登记, 乙才可更新
    _j40b = main.api_toolchain_update({"name": "乙-Vulkan"})
    _jid40 = _j40b.get("job")
    for _ in range(100):
        if _jid40 in main.JOBS and main.JOBS[_jid40]["status"] != "running":
            break
        time.sleep(0.05)
    check("更新(点名乙): 真正下发的目标是乙的目录 + 乙目录里已装的 vulkan 包(不是激活甲的 rocm 目录)",
          bool(_jid40) and _apply40 == [(os.path.join(_fx40, "vk"), "ggml-org/llama.cpp", "vulkan", True)]
          and main.JOBS[_jid40]["status"] == "done" and (main.JOBS[_jid40]["result"] or {}).get("variant") == "乙-Vulkan",
          str(_apply40))
    _r40c = main.api_toolchain_check_update({"name": "甲-ROCm"})
    check("反向对照: 点名甲(ROCm 目录)查到的后端是 rocm —— 同一仓库不同目录各按各的",
          _r40c.get("backend") == "rocm" and _r40c.get("shared_with") == [] and _strict40[-1] is True, str(_r40c)[:200])
finally:
    main.CONFIG = _cfg40
    main.current_profile = _cur40
    for _n40x, _f40x in _saved_tc40.items():
        setattr(toolchain, _n40x, _f40x)
    updates.llama_update = _saved_lu40

# 严格后端(审查发现): 只"按目录探测的后端去选包"还不够 —— pick_assets 原先找不到对应后端的包会
# 回退到别的后端(ROCm 找不到就退 Vulkan), 照样把 ROCm 安装换掉。detected 来源必须 strict。
_as40 = [{"name": n, "size": 1} for n in
         ("llama-b13000-bin-ubuntu-vulkan-x64.tar.gz", "llama-b13000-bin-ubuntu-rocm-10.0-x64.tar.gz")]
_vk40 = [_as40[0]]
check("严格后端选包: 目录装的是 ROCm 而上游只有 Vulkan 包 → 不选任何包; 有 ROCm 包时选 ROCm; 要 Vulkan 时不拿 ROCm",
      toolchain.pick_assets(_vk40, "rocm", strict=True)["main"] is None
      and (toolchain.pick_assets(_as40, "rocm", strict=True)["main"] or "").endswith("rocm-10.0-x64.tar.gz")
      and "vulkan" in (toolchain.pick_assets(_as40, "vulkan", strict=True)["main"] or ""), "")
check("反向对照: 非严格(新装变体/显卡自动)照旧允许回退 —— 放宽只限 detected 来源",
      "vulkan" in (toolchain.pick_assets(_vk40, "rocm")["main"] or "")
      and "rocm" in (toolchain.pick_assets([_as40[1]], "vulkan")["main"] or ""), "")
_gh40 = toolchain.gh_api
toolchain.gh_api = lambda path, timeout=10: (
    {"tag_name": "b13000", "assets": _vk40} if "releases/latest" in path or "tags/b13000" in path else [])
try:
    _rel40 = ""
    try:
        toolchain.fetch_latest_llama_release("o/r", "rocm", None, None, strict_backend=True)
        _rel40 = "no-raise"
    except Exception as ex:
        _rel40 = str(ex)
finally:
    toolchain.gh_api = _gh40
check("查询链贯穿 strict: 上游只有 Vulkan 包时, 严格模式抛错且文案点明已禁止回退(非严格回退已由上一条选包断言覆盖)",
      "已禁止回退成别的后端" in _rel40, str(_rel40[:160]))
# 41. eef2f6a 审查修复的行为级回归(2026-12-06): P1 比较失败报"已是最新" / shallow 克隆误判快照 /
#     tmp_pack 并发误删 / refs/mirrors 陈旧 / ext:: 协议门 / 递归重读目录输入。
_up41 = os.path.join(_tmp, "up41")
_seed41 = os.path.join(_tmp, "seed41")
_sp24.run(["git", "init", "-q", "--bare", "-b", "master", _up41], capture_output=True)
os.makedirs(_seed41)
_io41 = io.open(os.path.join(_seed41, "a.txt"), "w", encoding="utf-8"); _io41.write("1\n"); _io41.close()
_git24(_seed41, "init", "-q", "-b", "master"); _git24(_seed41, "add", "a.txt")
_git24(_seed41, "commit", "-q", "-m", "c1"); _git24(_seed41, "remote", "add", "origin", _up41)
_git24(_seed41, "push", "-q", "origin", "master")
_io41 = io.open(os.path.join(_seed41, "a.txt"), "w", encoding="utf-8"); _io41.write("2\n"); _io41.close()
_git24(_seed41, "commit", "-q", "-am", "c2"); _git24(_seed41, "push", "-q", "origin", "master")

# 41.1 shallow 克隆(单提交但与上游有共同历史): 不得被判成快照, 检查要给出 shallow 可拉取形态
_sh41 = os.path.join(_tmp, "shallow41")
# 本地路径克隆会忽略 --depth(必须 file:// 才触发浅克化), 与真实场景(远程)一致
_sp24.run(["git", "clone", "-q", "--depth", "1", "-b", "master", "file://" + _up41, _sh41], capture_output=True)
_r41s = updates.dsh_check_update(_sh41)
check("shallow 克隆(单提交但有共同祖先): 不报错、不标 snapshot、带 shallow 标记(走深化+pull, 不走 reset --hard)",
      not _r41s.get("error") and _r41s.get("snapshot") is False and _r41s.get("shallow") is True,
      str(_r41s)[:200])
# 推一个新提交让浅克隆真的"有得更", 再验检查给出 behind=1
_io41 = io.open(os.path.join(_seed41, "a.txt"), "w", encoding="utf-8"); _io41.write("c3\n"); _io41.close()
_git24(_seed41, "commit", "-q", "-am", "c3"); _git24(_seed41, "push", "-q", "origin", "master")
_r41s2 = updates.dsh_check_update(_sh41)
check("浅克隆落后新提交: 检查报 behind=1 且仍不标 snapshot", not _r41s2.get("error")
      and _r41s2.get("behind") == 1 and _r41s2.get("snapshot") is False and _r41s2.get("shallow") is True,
      str(_r41s2)[:200])
_l41 = []
_ok41s, _m41s = updates.dsh_pull(_sh41, _l41.append)
check("shallow 克隆点更新: 深化后 pull --ff-only 成功(内容到 c2), 没有创建 launcher-snapshot-* 分支",
      _ok41s is True and io.open(os.path.join(_sh41, "a.txt"), encoding="utf-8").read() == "c3\n"
      and not _git24(_sh41, "branch", "--list", "launcher-snapshot-*").stdout.split()
      and int(_git24(_sh41, "rev-list", "--count", "HEAD").stdout.strip()) >= 2, str((_ok41s, _m41s[:120])))

# 41.2 本地分支名上游不存在(rev-list 必然失败): 必须报 no_upstream_branch, 不能 0/0 → "已是最新"
_br41 = os.path.join(_tmp, "weirdbranch41")
_sp24.run(["git", "clone", "-q", _up41, _br41], capture_output=True)
_git24(_br41, "checkout", "-q", "-b", "local-only")
_r41w = updates.dsh_check_update(_br41)
check("本地分支上游没有同名分支: cause=no_upstream_branch 并点名分支名, ahead/behind 不再伪造",
      _r41w.get("cause") == "no_upstream_branch" and "local-only" in (_r41w.get("error") or "")
      and "ahead" not in _r41w, str(_r41w)[:200])
check("反向对照: 分支名与上游一致时照常返回 ahead/behind(上一修复不误伤正常路径)",
      not updates.dsh_check_update(_sh41).get("error"), "")

# 41.3 tmp_pack 清理只删本次新增: 先放一个"别人的"tmp_pack, 触发超时清理, 它必须原地不动
_fx41 = os.path.join(_tmp, "fx41")
os.makedirs(os.path.join(_fx41, ".git", "objects", "pack"))
_foreign41 = os.path.join(_fx41, ".git", "objects", "pack", "tmp_pack_foreign")
io.open(_foreign41, "w", encoding="utf-8").write("keep")
_fg41 = os.path.join(_tmp, "fg41"); os.makedirs(_fg41)
_io41 = io.open(os.path.join(_fg41, "git"), "w", encoding="utf-8")
_io41.write("#!/bin/sh\nsleep 6" + "0 &\nmkdir -p .git/objects/pack\n"
            "echo partial > .git/objects/pack/tmp_pack_new41\nwait\n")
_io41.close(); os.chmod(os.path.join(_fg41, "git"), 0o755)
_fw41 = os.path.join(_tmp, "fw41"); os.makedirs(_fw41)
_p41 = os.environ.get("PATH"); os.environ["PATH"] = _fg41 + os.pathsep + _p41
try:
    _t041 = time.time()
    _rc41, _e41, _to41 = updates._git_fetch_budget(["fetch", "origin"], _fw41, 2)
finally:
    os.environ["PATH"] = _p41
check("超时清理只删本次新增的 tmp_pack: 并发的另一个 git 正在写的半截包原地不动",
      _to41 is True and os.path.exists(_foreign41)
      and not os.path.exists(os.path.join(_fw41, ".git", "objects", "pack", "tmp_pack_new41")),
      str((_to41, os.path.exists(_foreign41))))

# 41.4 refs/mirrors 修剪(审查: 镜像 refspec 从不修剪, 上游删分支后陈旧 ref 会被当更新目标)。
# 镜像回退本身是网络功能, 这里测语义: origin=本地裸仓库(直连必成), 手工塞一个上游已不存在的
# refs/mirrors/stale41, 抓取后它必须被 --prune 清掉; 正常的 refs/remotes/origin/* 不受伤。
_br41d = os.path.join(_tmp, "mirrorprune41")
_sp24.run(["git", "clone", "-q", _up41, _br41d], capture_output=True)
_first41 = _git24(_seed41, "rev-list", "--max-parents=0", "HEAD").stdout.strip()
_git24(_br41d, "update-ref", "refs/mirrors/stale41", _first41)
_rmf, _rme = updates._dsh_fetch(_br41d)
check("抓取后陈旧的 refs/mirrors/stale41 被 --prune 清理(不再可能被当更新目标)",
      not _rme and _rmf == "origin/%s"
      and _git24(_br41d, "rev-parse", "--verify", "--quiet", "refs/mirrors/stale41").returncode != 0,
      str((_rmf, _rme[:80])))
check("反向对照: 正常的 refs/remotes/origin/* 不被修剪误伤",
      _git24(_br41d, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/master").returncode == 0, "")

# 41.5 远端地址协议白名单: ext::/ssh:: transport helper 被拒, 常见形态放行
_norem41 = os.path.join(_tmp, "norem41")
os.makedirs(_norem41)
_io41 = io.open(os.path.join(_norem41, "a.txt"), "w", encoding="utf-8"); _io41.write("1\n"); _io41.close()
_git24(_norem41, "init", "-q"); _git24(_norem41, "add", "a.txt"); _git24(_norem41, "commit", "-q", "-m", "c1")
_ok41, _m41 = updates.dsh_set_upstream(_norem41, "ext::sh -c$IFS" + "id")
_ok41b, _m41b = updates.dsh_set_upstream(_norem41, "ssh::[git@host]:repo")
check("dsh_set_upstream 协议白名单: ext::/ssh:: 拒绝(下一次 fetch 会把它们当 shell 跑), 已有远端也不动",
      _ok41 is False and _ok41b is False and "协议不受支持" in _m41
      and _git24(_norem41, "remote").stdout.strip() == "", str((_ok41, _m41[:90])))
_ok41c, _m41c = updates.dsh_set_upstream(_norem41, "git@github.com:o/r.git")
check("反向对照: git@ 仍放行(登记成功)", _ok41c is True
      and _git24(_norem41, "remote", "get-url", "origin").stdout.strip() == "git@github.com:o/r.git",
      str((_ok41c, _m41c[:80])))
_norem41b = os.path.join(_tmp, "norem41b")
os.makedirs(_norem41b)
_io41 = io.open(os.path.join(_norem41b, "a.txt"), "w", encoding="utf-8"); _io41.write("1\n"); _io41.close()
_git24(_norem41b, "init", "-q"); _git24(_norem41b, "add", "a.txt"); _git24(_norem41b, "commit", "-q", "-m", "c1")
_ok41d, _m41d = updates.dsh_set_upstream(_norem41b, _up41)
check("反向对照: 本地路径(裸仓库)仍放行", _ok41d is True
      and _git24(_norem41b, "remote", "get-url", "origin").stdout.strip() == _up41, str((_ok41d, _m41d[:80])))
# 41.6 reset --hard 会覆盖"被忽略但与上游文件同名"的本地文件(审查 2026-12-06): 名单非空必须拒绝
_sn41 = os.path.join(_tmp, "snapneg41")
os.makedirs(_sn41)
_io41 = io.open(os.path.join(_sn41, "a.txt"), "w", encoding="utf-8"); _io41.write("mine\n"); _io41.close()
_git24(_sn41, "init", "-q", "-b", "master"); _git24(_sn41, "add", "a.txt")
_git24(_sn41, "commit", "-q", "-m", "snap")
_io41 = io.open(os.path.join(_sn41, "ignoreme.txt"), "w", encoding="utf-8"); _io41.write("local\n"); _io41.close()
_io41 = io.open(os.path.join(_sn41, ".gitignore"), "w", encoding="utf-8"); _io41.write("ignoreme.txt\nsafe-local.txt\n"); _io41.close()
_git24(_sn41, "add", ".gitignore"); _git24(_sn41, "commit", "-q", "--amend", "--no-edit")
_io41 = io.open(os.path.join(_sn41, "safe-local.txt"), "w", encoding="utf-8"); _io41.write("keep\n"); _io41.close()
# 上游(同一个仓库, 模拟): 给 seed 加一个上游文件 ignoreme.txt 并推走
_io41 = io.open(os.path.join(_seed41, "ignoreme.txt"), "w", encoding="utf-8"); _io41.write("upstream\n"); _io41.close()
_git24(_seed41, "add", "ignoreme.txt"); _git24(_seed41, "commit", "-q", "-m", "track ignored name")
_push41 = _git24(_seed41, "push", "-q", "origin", "master")
check("夹具自检: 上游已带上 ignoreme.txt(否则 41.6 的拒绝闸测不到)",
      _push41.returncode == 0 and "ignoreme.txt" in _git24(_up41, "ls-tree", "-r", "--name-only", "master").stdout,
      _push41.stderr[:120])
# 给快照指好上游(_up41), 否则会被 no_remote 闸挡在冲突检查之前
updates.dsh_set_upstream(_sn41, _up41)
_ok41g, _m41g = updates.dsh_pull(_sn41, lambda t: None)
check("快照对齐: 被忽略的本地文件与上游文件同名(ignoreme.txt) → 点名拒绝, safe-local 不受牵连",
      _ok41g is False and "ignoreme.txt" in _m41g and "同名" in _m41g
      and io.open(os.path.join(_sn41, "ignoreme.txt"), encoding="utf-8").read() == "local\n"
      and io.open(os.path.join(_sn41, "safe-local.txt"), encoding="utf-8").read() == "keep\n"
      and not [b for b in _git24(_sn41, "branch", "--list", "launcher-snapshot-*").stdout.split()],
      str((_ok41g, _m41g[:200])))
_src41 = io.open("updates.py", encoding="utf-8").read()
check("白名单实现落在代码里: https/http/git@/ssh/file 五形态", '"https://"' in _src41 and '"git@"' in _src41
      and '"ssh://"' in _src41 and '"file://"' in _src41, "")
_js41 = io.open(os.path.join("webui", "app.js"), encoding="utf-8").read()
check("前端: 浅克隆给'深化并拉取'对话框而非'已是最新'; no_upstream_branch 有出路",
      "if (r.shallow) {" in _js41 and "深化并拉取" in _js41
      and 'r.cause === "no_upstream_branch"' in _js41
      and _js41.index("if (r.shallow) {") < _js41.index("if (r.snapshot) {"), "")
check("修剪实现: _prune_stale_mirrors 按 refs/heads 对账删陈旧镜像 ref, fetch 后调用",
      "_prune_stale_mirrors" in _src41 and "_prune_stale_mirrors(dsh_dir)" in _src41.split("def _dsh_fetch")[1], "")
check("前端: 指上游成功后的复查把当前目录传入(checkUpdateDsh(dir)), 不再重读输入框(弹窗开着时用户可能改了框)",
      "return checkUpdateDsh(dir);" in _js41, "")

# 42. OCR 委托审查(2026-12-06)的六项修复回归。
_app42 = io.open("main.py", encoding="utf-8").read()
# 42.1 High-1: GET /api/status 收进鉴权, 探测走瘦 /api/probe
check("GET /api/status 必须带 token(status 从 1.4.6 起带 lan_ip/熔断/方案名, 免 token = 本机任意进程可枚举)",
      '"dsh/status", "diag", "snapshot", "status")' in _app42, "")
check("免鉴权的只有瘦探测 /api/probe(只答 ok, 不回任何状态字段)",
      'if key == "probe":' in _app42
      and 'return self._send(200, {"ok": True})' in _app42
      and '"dsh/status", "diag", "snapshot", "status")' in _app42, "")
_cl42 = io.open("client.py", encoding="utf-8").read()
_tr42 = io.open("tray.py", encoding="utf-8").read()
check("client._probe 与托盘的存活探测改打 /api/probe; 读状态的两处带 X-Auth",
      'url + "/api/probe"' in _cl42
      and _tr42.count("api/probe") == 2
      and _tr42.count('headers={"X-Auth": _api_token()})') >= 2
      and 'urlopen(self.base_url + "/api/status"' not in _tr42
      and 'urlopen("http://127.0.0.1:%d/api/status"' not in _tr42, "")
# 42.2 High-2: update/do 对 DSH 运行中拒绝
_b42 = main._body_shape_error  # noqa
_old_dsh_st42 = main.DSH.status
main.DSH.status = "running"
try:
    _r42 = main.api_do_update({"target": "dsh", "dir": "/tmp"})
finally:
    main.DSH.status = _old_dsh_st42
check("update/do: DSH 运行中必须拒绝并带 code=dsh_running(快照分支是 reset --hard, 运行中换树 = 毁运行中服务)",
      _r42.get("code") == "dsh_running" and "job" not in _r42 and _r42.get("ok") is False, str(_r42)[:160])
# 42.3 Med-3: 拒绝集合归属 tracked.pid, 跟踪对象变化即失效
check("接管拒绝集合: tracked.pid 变化即整体作废(否则新跟踪期里同名/复用 pid 被旧结论永久跳过)",
      "_dsh_probe_rejected_for" in _app42 and "_dsh_probe_rejected.clear()" in _app42, "")
# 42.4 Med-4: tmp_pack 名单按线程隔离
_up42 = io.open("updates.py", encoding="utf-8").read()
check("抓取名单按线程隔离(ThreadingHTTPServer 下并发 check 互相覆盖单例名单)",
      "_pack_scan_tls = threading.local()" in _up42 and "def _pack_scan()" in _up42
      and "_PackScan()" not in _up42, "")
check("反向对照: 名单快照-清理仍成对(超时清理用同一线程的 before)",
      "_pack_scan_snapshot(cwd)" in _up42 and "now - _pack_scan().before" in _up42, "")
# 42.5 Med-5: cli save 两段式(先 GET profiles 组装 config 再 POST)
_clisrc42 = io.open("cli.py", encoding="utf-8").read()
check("cli save: 组装 {config} 再发(空 body 会被服务端拒绝, 与 Windows 空 body 语义不同)",
      '"__save__"' in _clisrc42 and '"config/save"' in _clisrc42
      and '"profiles"' in _clisrc42, "")

# 43) 启动默认打开的是**客户端窗口**, 不是浏览器(用户点名)
# 43.1 main.py 服务不再无条件弹浏览器
class _Args43:
    open_web = False
_opens43 = []
_realwb43 = main.webbrowser.open
main.webbrowser.open = lambda u, *a, **k: _opens43.append(u) or True
try:
    _r43a = main._maybe_open_web(_Args43(), "http://127.0.0.1:9")
    _seen43a = list(_opens43)                       # 先取快照: 否则被第二次调用污染
    _Args43.open_web = True
    _r43b = main._maybe_open_web(_Args43(), "http://127.0.0.1:9")
finally:
    main.webbrowser.open = _realwb43
check("服务默认不弹浏览器(修前 main.py 末尾无条件 webbrowser.open, 托盘 spawn 服务也照弹)",
      _r43a is False and _seen43a == [], str((_r43a, _seen43a)))
check("对照: --open-web 时必须真弹(修复不能做成永远不弹)",
      _r43b is True and _opens43 == ["http://127.0.0.1:9"], str(_opens43))

# 43.2 托盘启动策略: 默认拉起 GTK 窗口, --minimized 才只驻托盘
_spawns43 = []
_real_spw43 = _tray._spawn_window
_tray._spawn_window = lambda base: _spawns43.append(base)
class _Tray43:
    def __init__(self): self.light = None
    def set_lightweight(self, on): self.light = on
_t43 = _Tray43()
_t43m = _Tray43()          # 两条路径各用各的实例, 否则轻量化标志互相污染
try:
    _w43 = _tray.apply_startup_mode(_t43, "http://127.0.0.1:9", False)
    _spawn43 = list(_spawns43)
    _light43 = _t43.light
    _m43 = _tray.apply_startup_mode(_t43m, "http://127.0.0.1:9", True)
finally:
    _tray._spawn_window = _real_spw43
check("托盘默认必须拉起客户端窗口(修前默认不开窗口, 只让服务去开浏览器)",
      _w43 is True and _spawn43 == ["http://127.0.0.1:9"] and _light43 is None,
      str((_w43, _spawn43, _light43)))
check("对照: --minimized(自启)时必须只驻托盘并进轻量化, 不开窗口",
      _m43 is False and len(_spawn43) == 1 and _t43m.light is True,
      str((_m43, _spawn43, _t43m.light)))
check("自启桌面项仍带 --minimized(开机自启不该弹窗)",
      "--minimized" in io.open(os.path.join(APP, "install.sh"), encoding="utf-8").read(), "")

# 44) 交接跟进(2026-12-05): 僵尸判死 / 属主诚实化 / sudo 预检缓存 / 启动链改名审计 / compat 错误文案
# 44.1 alive() 必须把僵尸判死: os.kill(pid,0) 对僵尸返回成功(进程表项还在, 只等父进程 reap)。
#      修前: 停止流程 kill_process_tree 之后 alive() 恒真 → 走进 sudo 提权分支 →
#      "属主不是本人且提权失败(sudo: interactive authentication is required)" 每次停止都报,
#      而进程其实早已死透(端口已释放、随后 start 成功)。
_z44 = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(0.2)"])
time.sleep(0.6)          # 子进程已退出、父进程未 reap → 僵尸
check("alive() 必须把僵尸判死(修前恒真 → 停止流程误报属主/提权失败)",
      procman.alive(_z44.pid) is False, str(_z44.poll()))
_z44.wait()
_alive44 = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(5)"])
try:
    check("对照: 活进程仍判活(僵尸判死不得做成一律判死)",
          procman.alive(_alive44.pid) is True, str(_alive44.poll()))
finally:
    _alive44.kill()
    _alive44.wait()
# 44.2 owner_uid: 停止文案把"属主不是本人"从猜测变成事实
_dead44 = procman.owner_uid(_alive44.pid)   # _alive44 已在 §44.1 末尾 kill+wait, /proc 条目已没了
check("owner_uid 对已回收的真实死 pid 给 None(区别于 999999999 那种从未存在的)",
      _dead44 is None, str(_dead44))
_o44 = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(5)"])
try:
    check("owner_uid 对活进程返回本人 uid(同 uid 停止失败时该报 sudo 不可用, 不是属主问题)",
          procman.owner_uid(_o44.pid) == os.getuid(), str(procman.owner_uid(_o44.pid)))
    check("owner_uid 对不存在的 pid 给 None(读不到不说谎)",
          procman.owner_uid(999999999) is None, str(procman.owner_uid(999999999)))
finally:
    _o44.kill()
    _o44.wait()
# 44.3 停止文案: 属主是本人 + sudo 失败 → 不得再喊"属主不是本人"
_dr44s = core.DshRunner(core.LogHub(), {"defs": []})
_seen44 = []
_dr44s.hub.log = lambda t, *a, **k: _seen44.append(t)
_dr44s._stop_tailer = lambda: None
_dr44s.tracker = type("T44", (), {"pid": 424242, "poll": lambda s: None})()
_real44s = (procman.alive, procman.owner_uid, procman.which, procman.kill_process_tree,
            core.subprocess.run, core.state.clear_state_for)
procman.alive = lambda p: True                     # "杀不掉"的替身(僵尸误报的同形现场)
procman.owner_uid = lambda p: os.getuid()          # 属主是本人
procman.which = lambda n: "/usr/bin/sudo" if n == "sudo" else None
procman.kill_process_tree = lambda p, timeout=3.0: False
core.subprocess.run = lambda *a, **k: _FakeR(1, b"sudo: interactive authentication is required\n")
core.state.clear_state_for = lambda *a, **k: None
try:
    _dr44s.stop()
finally:
    (procman.alive, procman.owner_uid, procman.which, procman.kill_process_tree,
     core.subprocess.run, core.state.clear_state_for) = _real44s
check("停止文案: 属主是本人时不得再喊「属主不是本人」(修前每次停止都误报+误导去 sudo kill)",
      any("属主是本人" in t for t in _seen44) and not any("属主不是本人" in t for t in _seen44),
      str(_seen44[-3:]))
# 44.4 启动链改名审计: hermetic 夹具(DSH_HOME 指临时目录, 不碰真 ~/.dsh)
_rn_home44 = os.path.join(_tmp, "rn_home44")
_rn_dsh44 = os.path.join(_tmp, "rn_dsh44")
_prof44 = os.path.join(_rn_home44, "profiles", "web")
_plug44 = os.path.join(_prof44, "node_modules", "@fake", "plug-x")
os.makedirs(os.path.join(_rn_dsh44, "packages", "dsh-tool-registry-ptc"))   # 新包已 shipped
os.makedirs(_plug44)
for _p44, _doc44 in (
        (os.path.join(_rn_dsh44, "package.json"), {"name": "@deepseek-ai/dsh", "version": "0.0.0"}),
        (os.path.join(_rn_dsh44, "packages", "dsh-tool-registry-ptc", "package.json"),
         {"name": "@deepseek-ai/dsh-tool-registry-ptc", "version": "1.0.0"}),
        (os.path.join(_prof44, "package.json"),
         {"name": "profile-web", "version": "1.0.0", "dependencies": {"@fake/plug-x": "file:./plug-x"}}),
        (os.path.join(_plug44, "package.json"), {"name": "@fake/plug-x", "version": "1.0.0"})):
    with open(_p44, "w", encoding="utf-8") as fh:
        json.dump(_doc44, fh)
_yml44 = os.path.join(_plug44, "agent.cordis.yml")
_YML44_OLD = "- id: tool-executor-ptc\n  enabled: true\n"
with open(_yml44, "w", encoding="utf-8") as fh:
    fh.write(_YML44_OLD)
# 隔离必须直接改 compat.profile_dir/dsh_home, 不能只设 DSH_HOME 环境变量:
# 本文件插件段(≈998 行)把这两个函数 monkeypatch 到旧夹具且**从未恢复真实函数**
# (§25/26/27 的"恢复"只是恢复回那个补丁), audit_plugins/_audit_preset_renames
# 走的都是被补丁的 profile_dir() —— 设 DSH_HOME 会被完全绕过, 夹具永远枚举不到。
# 与 §25/26 同法: 指向本节夹具, finally 恢复原值(含泄漏的补丁, 不影响后续段)。
_real_pd44, _real_dh44 = _compat.profile_dir, _compat.dsh_home
_compat.profile_dir = lambda p="web": os.path.join(_rn_home44, "profiles", p)
_compat.dsh_home = lambda: _rn_home44
try:
    _items44, _fix44 = _compat.audit_preset_renames(_rn_dsh44, lambda _t: None)
    check("启动链改名审计: 旧包已死+新包已在 → preset 声明必须报阻断级 error",
          any(x["level"] == "error" and "tool-executor-ptc" in x["text"] for x in _items44)
          and any(f["kind"] == "plugin_rename" and f.get("preset") for f in _fix44),
          str((_items44, _fix44))[:300])
    # 闸门反向对照: 旧包还活着(没被上游删)时, 旧引用本来就是对的, 不得报/不得改
    os.makedirs(os.path.join(_rn_dsh44, "node_modules", "@deepseek-ai", "dsh-tool-executor-ptc"))
    try:
        _items44b, _fix44b = _compat.audit_preset_renames(_rn_dsh44, lambda _t: None)
    finally:
        shutil.rmtree(os.path.join(_rn_dsh44, "node_modules", "@deepseek-ai"))
    check("对照: 旧包仍活着时不得报改名引用(闸门防误改, 老 DSH 上旧引用是对的)",
          not _fix44b and not any("tool-executor-ptc" in x["text"] for x in _items44b),
          str((_items44b, _fix44b))[:200])
    _n44, _w44 = _compat.repair_preset_renames(_rn_dsh44, lambda _t: None)
    _txt44 = io.open(_yml44, encoding="utf-8").read()
    _baks44 = [f for f in os.listdir(_plug44) if ".bak-compat-" in f]
    check("启动链改名修复: preset 声明必须真重放(旧名消失/新名在场)且留备份",
          _n44 >= 1 and _w44 == 1 and "tool-executor-ptc" not in _txt44
          and "tool-registry-ptc" in _txt44 and _baks44, str((_n44, _w44, _txt44, _baks44)))
    _items44c, _fix44c = _compat.audit_preset_renames(_rn_dsh44, lambda _t: None)
    check("对照: 重放后审计必须归零(幂等, 不会每次启动都重复改写)",
          not _fix44c, str(_fix44c)[:200])
finally:
    _compat.profile_dir, _compat.dsh_home = _real_pd44, _real_dh44
# 44.5 启动链挂接: _audit_renames_async 真把目录交给 compat, 跑完复位 pending, pending 期去重
_dr44 = core.DshRunner(core.LogHub(), {"defs": []})
_calls44 = []
_real_rpr44 = _compat.repair_preset_renames
_compat.repair_preset_renames = lambda d, log=None: _calls44.append(d) or (0, 0)
try:
    _dr44._audit_renames_async("")                       # 空目录: 不得起线程
    _pending_empty44 = _dr44._rename_audit_pending
    _dr44._audit_renames_async(_rn_dsh44)
    for _ in range(100):
        if _calls44 and not _dr44._rename_audit_pending:
            break
        time.sleep(0.05)
    _reset44 = _dr44._rename_audit_pending is False      # 跑完必须复位
    _dr44._rename_audit_pending = True                   # 钉住 pending: 再调不得重复扫
    _dr44._audit_renames_async(_rn_dsh44)
    time.sleep(0.3)
    _dedup44 = _dr44._rename_audit_pending is True       # 去重路径不得把别人的 pending 复位
finally:
    _compat.repair_preset_renames = _real_rpr44
check("启动链挂接: 异步审计真跑、空目录不起线程、跑完复位 pending(连点启动不重复扫)",
      _pending_empty44 is False and _calls44 == [_rn_dsh44] and _reset44 and _dedup44,
      str((_pending_empty44, _calls44, _reset44, _dedup44)))
# 44.6 compat 端点缺 DshDir: 错误文案必须带正确 body 形状(修前报「DSH 目录不存在: 」空白)
_r44a = main.api_compat({"profile": {"DshDir": ""}})
_r44b = main.api_compat_repair({})
_r44c = main.api_compat({"DshDir": "/x"})        # 顶层 DshDir(用户真这么传过)
check("compat 端点缺 DshDir 必须给带 body 形状的明确错误(修前空白目录名, 看不出是形状错)",
      all(r.get("error") and "profile" in r["error"] and "DshDir" in r["error"]
          for r in (_r44a, _r44b, _r44c)), str((_r44a, _r44b, _r44c))[:300])

# 45) DSH web 启动令牌墙(交接项4): 自动打开要带 boot log 横幅里的 ?token=, 否则新浏览器/
#     清 cookie 的会话撞"连接到此 Host"登录墙; 令牌只进服务端开浏览器, 绝不进 run.log/前端。
# 45.1 横幅解析(真函数, 临时文件)
_blog45 = os.path.join(_tmp, "boot45.log")
with open(_blog45, "w", encoding="utf-8") as fh:
    fh.write("[remote-bridge] ingress gate listening on 127.0.0.1:41289\n")
    fh.write("dsh web: http://127.0.0.1:3080/?token=AAAAbbbbccccdddd1234\n")
    fh.write("[llm-deepseek-account] model listing loaded 2 model(s)\n")
check("boot log 横幅解析: 取到带 token 的 URL",
      core.parse_dsh_boot_web_url(_blog45) == "http://127.0.0.1:3080/?token=AAAAbbbbccccdddd1234",
      str(core.parse_dsh_boot_web_url(_blog45)))
with open(_blog45, "w", encoding="utf-8") as fh:   # 自主重启(fd 继承)会再写一条新令牌
    fh.write("dsh web: http://127.0.0.1:3080/?token=OLDOLDOLD\n")
    fh.write("dsh web: http://127.0.0.1:3080/?token=NEWNEWNEW\n")
check("boot log 多横幅: 取最后一条(重启后新令牌才属于当前进程)",
      (core.parse_dsh_boot_web_url(_blog45) or "").endswith("token=NEWNEWNEW"),
      str(core.parse_dsh_boot_web_url(_blog45)))
with open(_blog45, "w", encoding="utf-8") as fh:
    fh.write("dsh web: http://127.0.0.1:3080/\n")
check("对照: 横幅不带 token → None(调用方据此回退裸 URL, 不硬塞)",
      core.parse_dsh_boot_web_url(_blog45) is None, str(core.parse_dsh_boot_web_url(_blog45)))
with open(_blog45, "w", encoding="utf-8") as fh:
    fh.write("[llm] loaded\n[task-board] board.v1 served\n")
check("对照: 无横幅 → None", core.parse_dsh_boot_web_url(_blog45) is None)
check("对照: boot log 不存在 → None(不抛, 启动链/打开路径都不能因读不到日志崩)",
      core.parse_dsh_boot_web_url(os.path.join(_tmp, "no_such_boot45.log")) is None)

# 45.2 dsh_web_url 闸门(owns 决定取不取令牌)
_dr45 = core.DshRunner(core.LogHub(), {"defs": []})
_real_parse45 = core.parse_dsh_boot_web_url
core.parse_dsh_boot_web_url = lambda *a, **k: "http://127.0.0.1:3080/?token=TOK45"
try:
    _dr45._boot_log_owns = False
    _u45a, _t45a = _dr45.dsh_web_url()
    check("dsh_web_url: owns=False(接管/外部 DSH)→ 裸 URL 不取令牌(boot log 里是上一次的旧令牌)",
          _u45a == "http://127.0.0.1:3080" and _t45a is False, str((_u45a, _t45a)))
    _dr45._boot_log_owns = True
    _u45b, _t45b = _dr45.dsh_web_url()
    check("dsh_web_url: owns=True 且有令牌横幅 → 带 token URL",
          _u45b.endswith("token=TOK45") and _t45b is True, str((_u45b, _t45b)))
    core.parse_dsh_boot_web_url = lambda *a, **k: None
    _u45c, _t45c = _dr45.dsh_web_url()
    check("dsh_web_url: owns=True 但横幅未落盘 → 回退裸 URL(不谎称有令牌)",
          _u45c == "http://127.0.0.1:3080" and _t45c is False, str((_u45c, _t45c)))
finally:
    core.parse_dsh_boot_web_url = _real_parse45

# 45.3 闸门标志生命周期: _spawn 置真 / attach 置假 / stop 置假
_dr45b = core.DshRunner(core.LogHub(), {"defs": []})
_real_boot45, _real_popen45 = core.DSH_BOOT_LOG, core.subprocess.Popen
_blog45b = os.path.join(_tmp, "boot45b.log")
core.DSH_BOOT_LOG, core.subprocess.Popen = _blog45b, lambda *a, **k: types.SimpleNamespace(pid=424242)
try:
    _dr45b._boot_log_owns = False
    _ok45 = _dr45b._spawn(["node", "apps/cli/lib/bin.js"], detached=False)
    check("_spawn 成功 → _boot_log_owns=True(这个 DSH 的横幅会写进本文件, 令牌可取)",
          _ok45 is True and _dr45b._boot_log_owns is True, str((_ok45, _dr45b._boot_log_owns)))
finally:
    core.DSH_BOOT_LOG, core.subprocess.Popen = _real_boot45, _real_popen45
_dr45c = core.DshRunner(core.LogHub(), {"defs": []})
_real_pt45, _real_ens45 = procman.ProcessTracker, _dr45c._ensure_tailer_alive
procman.ProcessTracker = lambda pid: types.SimpleNamespace(pid=pid)
_dr45c._ensure_tailer_alive = lambda: None
try:
    _dr45c._boot_log_owns = True             # 预置真: attach 必须置假(外部进程不写本 boot log)
    _dr45c.attach(424242, "[test] 接管外部 DSH", save_state=False)
    check("attach(接管外部 DSH)→ _boot_log_owns=False(不拿上次会话残留的旧令牌)",
          _dr45c._boot_log_owns is False and _dr45c.status == "running",
          str((_dr45c._boot_log_owns, _dr45c.status)))
finally:
    procman.ProcessTracker, _dr45c._ensure_tailer_alive = _real_pt45, _real_ens45
_dr45d = core.DshRunner(core.LogHub(), {"defs": []})   # tracker/proc 均 None → stop 不杀任何东西
_dr45d._boot_log_owns = True
check("stop → _boot_log_owns=False(进程要没了, 别再拿这条横幅的令牌开浏览器)",
      _dr45d.stop() == "stopped" and _dr45d._boot_log_owns is False,
      str((_dr45d.status, _dr45d._boot_log_owns)))

# 45.4 api_open_dsh: 浏览器收到带令牌 URL; 响应只给裸 URL; 令牌不进响应/日志
_tok45 = "http://127.0.0.1:3080/?token=SECRET45TOKEN"
_captured45, _hublogs45 = [], []
_real_open45, _real_log45, _real_dsh45 = main._open_external, main.HUB.log, main.DSH
# 桩掉壳探测: 本夹具验的是浏览器通道令牌墙(壳通道归 §48)。不桩的话本机真壳
# (探测链已修对 src-tauri 路径)会把 api_open_dsh 接走, _captured45 恒空→连崩两处。
_real_detect45 = main._dsh_shell_binary
main._dsh_shell_binary = lambda: None
_dr45e = core.DshRunner(core.LogHub(), {"defs": []})
_dr45e._boot_log_owns = True
core.parse_dsh_boot_web_url = lambda *a, **k: _tok45
main._open_external = lambda u: (_captured45.append(u), True)[1]
main.HUB.log = lambda *a, **k: _hublogs45.append(" ".join(str(x) for x in a))
main.DSH = _dr45e
try:
    _resp45 = main.api_open_dsh({})
    check("api_open_dsh: 启动器 spawn 的 DSH → 系统浏览器收到带令牌 URL(越过登录墙)",
          bool(_captured45) and _captured45[-1] == _tok45, str(_captured45))
    check("api_open_dsh: 响应只给裸 URL + token_appended, 令牌不进前端(WebKit2 历史/缓存)",
          _resp45.get("url") == "http://127.0.0.1:3080" and _resp45.get("token_appended") is True
          and "SECRET45TOKEN" not in json.dumps(_resp45), str(_resp45))
    check("api_open_dsh: 令牌绝不写进 run.log(用户常把日志粘进工单/聊天 = 泄凭据)",
          not any("SECRET45TOKEN" in t for t in _hublogs45), str(_hublogs45))
    # 对照: 接管/外部 DSH(owns=False)→ 裸 URL, token_appended=False
    _dr45e._boot_log_owns = False
    _captured45.clear()
    _resp45b = main.api_open_dsh({})
    check("对照: 接管/外部 DSH → 打开裸 URL 且 token_appended=False(不拿旧令牌)",
          _captured45[-1] == "http://127.0.0.1:3080" and _resp45b.get("token_appended") is False,
          str((_captured45, _resp45b)))
finally:
    core.parse_dsh_boot_web_url = _real_parse45
    main._open_external, main.HUB.log, main.DSH = _real_open45, _real_log45, _real_dsh45
    main._dsh_shell_binary = _real_detect45

# 45.5 api_health 就绪自动打开: 同样带令牌, 且令牌不进日志; 消费 pending
_captured45h, _hublogs45h = [], []
_real_open45h, _real_log45h, _real_dsh45h = main._open_external, main.HUB.log, main.DSH
_real_detect45h = main._dsh_shell_binary   # 同 45.4: 验浏览器通道, 桩掉壳探测防真壳接走
main._dsh_shell_binary = lambda: None
_real_probe45h, _real_tkd45h, _real_tkl45h = (main._dsh_web_ready_probe,
                                              main._live_takeover_dsh, main._live_takeover_llama)
_real_llama_st45h = main.LLAMA.status
_dr45f = core.DshRunner(core.LogHub(), {"defs": []})
_dr45f.status = "running"
_dr45f.tracker = types.SimpleNamespace(pid=424242, poll=lambda: None)   # running=True
_dr45f._boot_log_owns = True
core.parse_dsh_boot_web_url = lambda *a, **k: _tok45
main._open_external = lambda u: (_captured45h.append(u), True)[1]
main.HUB.log = lambda *a, **k: _hublogs45h.append(" ".join(str(x) for x in a))
main._dsh_web_ready_probe = lambda *a, **k: True
main._live_takeover_dsh = lambda *a, **k: None
main._live_takeover_llama = lambda *a, **k: None
main.DSH, main.LLAMA.status = _dr45f, "stopped"
_real_auto45h = (main._dsh_auto_open_pending, main._dsh_auto_open_tries)
main._dsh_auto_open_pending, main._dsh_auto_open_tries = True, 0
try:
    main.api_health({})
    check("api_health 就绪自动打开: 系统浏览器收到带令牌 URL(新浏览器不再撞登录墙)",
          bool(_captured45h) and _captured45h[-1] == _tok45, str(_captured45h))
    check("api_health 自动打开: 令牌不进 run.log, 且 pending 被消费(只开一次)",
          not any("SECRET45TOKEN" in t for t in _hublogs45h)
          and main._dsh_auto_open_pending is False, str((_hublogs45h, main._dsh_auto_open_pending)))
finally:
    core.parse_dsh_boot_web_url = _real_parse45
    (main._open_external, main.HUB.log, main.DSH, main.LLAMA.status) = \
        (_real_open45h, _real_log45h, _real_dsh45h, _real_llama_st45h)
    (main._dsh_web_ready_probe, main._live_takeover_dsh, main._live_takeover_llama) = \
        (_real_probe45h, _real_tkd45h, _real_tkl45h)
    main._dsh_auto_open_pending, main._dsh_auto_open_tries = _real_auto45h
    main._dsh_shell_binary = _real_detect45h

# 45.6 反向按块读(review 修): 横幅深埋大日志/正跨块边界都不能丢(整份 read 改按块扫, 语义不变)
_tail45 = os.path.join(_tmp, "boot45_tail.log")
with open(_tail45, "wb") as fh:
    fh.write(b"dsh web: http://127.0.0.1:3080/?token=TAIL45FOUND\n")
    fh.write(b"[chatter] " + b"x" * 300000 + b"\n")   # 横幅被 300KB 噪音压在后面: 反向扫需跨块回溯
check("反向块读: 横幅深埋 300KB 噪音之前仍取到(且不误取噪音)",
      core.parse_dsh_boot_web_url(_tail45) == "http://127.0.0.1:3080/?token=TAIL45FOUND",
      str(core.parse_dsh_boot_web_url(_tail45))[:120])
with open(_tail45, "wb") as fh:
    fh.write(b"[chatter] " + b"z" * 300000 + b"\n")
check("对照: 大日志无横幅 → None(扫到底不抛、不把噪音当横幅)",
      core.parse_dsh_boot_web_url(_tail45) is None)
_real_tc45, _real_to45 = core._TAIL_CHUNK, core._TAIL_OVERLAP
core._TAIL_CHUNK, core._TAIL_OVERLAP = 16, 64    # 缩小窗口: 让横幅必然落在块边界上
try:
    with open(_tail45, "wb") as fh:
        fh.write(b"abc\n" + b"y" * 40 + b"dsh web: http://127.0.0.1:3080/?token=STRADDLE45\n")
    check("反向块读: 横幅正跨块边界靠重叠拼接不被截断(小窗口对照)",
          core.parse_dsh_boot_web_url(_tail45) == "http://127.0.0.1:3080/?token=STRADDLE45",
          str(core.parse_dsh_boot_web_url(_tail45))[:120])
finally:
    core._TAIL_CHUNK, core._TAIL_OVERLAP = _real_tc45, _real_to45

# 46. 尾随循环崩溃回归: pos = f.tell() 必须在 with 块内。真机 service.out 曾出现
#     "Thread-268 (_tail_loop) ValueError: I/O operation on closed file"(旧版遗迹):
#     关闭的文件上 tell() 抛 ValueError, 循环只接 OSError → 首次读到内容尾随线程即死,
#     [dsh]/[llama] 日志静默断流。以下断言跑真线程 + 真文件, 不是源码字符串对照。
_blog46 = os.path.join(_tmp, "boot46.log")
open(_blog46, "wb").close()
_got46 = []


class _Hub46:
    def log(self, m, *a):
        _got46.append(m)

    def error_ex(self, *a):
        _got46.append("ERR " + str(a))


_real_bl46 = core.DSH_BOOT_LOG
core.DSH_BOOT_LOG = _blog46
try:
    r46 = core.DshRunner(_Hub46(), None)
    r46._start_tailer(False)
    time.sleep(0.9)                       # 至少两个循环周期(0.4s/次), 确保已挂起等待
    with open(_blog46, "a", encoding="utf-8") as fh:
        fh.write("first46\n")
    time.sleep(1.3)
    check("dsh 尾随: 内容读取后线程仍存活(pos=f.tell() 在 with 内, 不抛 ValueError)",
          r46._tail_thread is not None and r46._tail_thread.is_alive(),
          "尾随线程已死: _tail_loop 内容读取时抛了异常(service.out ValueError 回归)")
    check("dsh 尾随: 首条内容行送达 hub",
          any("first46" in m for m in _got46), str(_got46)[:200])
    with open(_blog46, "a", encoding="utf-8") as fh:
        fh.write("second46\n")
    time.sleep(1.3)
    check("dsh 尾随: pos 正确推进——第二批读到、首批不重读",
          sum(1 for m in _got46 if "first46" in m) == 1
          and any("second46" in m for m in _got46), str(_got46)[:200])
    r46._stop_tailer()
    r46._tail_thread.join(timeout=2)
finally:
    core.DSH_BOOT_LOG = _real_bl46

_llama46 = os.path.join(_tmp, "llama46.log")
open(_llama46, "wb").close()
_fed46 = []


class _Hub46L:
    def log(self, m, *a):
        pass

    def error_ex(self, *a):
        pass


r46l = core.LlamaRunner(_Hub46L(), {"defs": []})
r46l.api = types.SimpleNamespace(feed_log_line=lambda s: _fed46.append(s))
r46l.start_file_tail(_llama46)
try:
    time.sleep(0.9)
    with open(_llama46, "a", encoding="utf-8") as fh:
        fh.write("warm46\n")
    time.sleep(1.3)
    check("llama 尾随: 内容读取后线程仍存活(_file_tail_loop 同修)",
          r46l._file_tail_thread is not None and r46l._file_tail_thread.is_alive(),
          "尾随线程已死: _file_tail_loop 内容读取时抛了异常")
    check("llama 尾随: 行送达 feed_log_line(面板日志通路没断)",
          any("warm46" in s for s in _fed46), str(_fed46)[:200])
    with open(_llama46, "a", encoding="utf-8") as fh:
        fh.write("more46\n")
    time.sleep(1.3)
    check("llama 尾随: pos 正确推进——第二批读到、首批不重读",
          sum(1 for s in _fed46 if "warm46" in s) == 1
          and any("more46" in s for s in _fed46), str(_fed46)[:200])
finally:
    r46l._stop_file_tail()

# 47. llama 版本管理双端审查收口(2026-12-06): remove running 闸 / update-do 旁路 /
#     install 拒覆盖 / _migrate_extras 不迁旧 .so —— 全部行为级, 不是源码字符串对照。
# 47.1 remove 的 running 守卫(switch/add_installed/install/update 都有, 唯独它漏过)
_real_proc47 = main.LLAMA.proc
main.LLAMA.proc = types.SimpleNamespace(poll=lambda: None)   # running 是 proc 派生只读 property
try:
    _r47a = main.api_toolchain_remove({"name": "任何变体"})
finally:
    main.LLAMA.proc = _real_proc47
check("variants/remove 运行中拒绝(六端点守卫齐, 防配置在脚下切换)",
      "运行中" in str(_r47a.get("error", "")), str(_r47a)[:160])

# 47.2 update/do target:llama 旁路收口: 未登记目录拒绝; 已登记→委托 variants/update
_r47b = main.api_do_update({"target": "llama", "dir": os.path.join(_tmp, "未登记目录47")})
check("update/do llama: 未登记目录拒绝(不再直调 llama_update 裸路径)",
      _r47b.get("ok") is False and "未登记" in str(_r47b.get("error", "")), str(_r47b)[:160])
_reg47 = os.path.join(_tmp, "reg47")
_real_cp47, _real_upd47 = main.current_profile, main.api_toolchain_update
main.current_profile = lambda: ("x", {"LlamaVariants": [{"Name": "V47", "Dir": _reg47}]})
main.api_toolchain_update = lambda body: {"delegated": body.get("name")}
try:
    _r47c = main.api_do_update({"target": "llama", "dir": _reg47})
    _r47d = main.api_do_update({"target": "llama", "dir": _reg47 + os.sep})   # 尾分隔符不影响 realpath
finally:
    main.current_profile, main.api_toolchain_update = _real_cp47, _real_upd47
check("update/do llama: 已登记目录按 realpath 反查变体并整体委托 variants/update(四闸+strict 同源)",
      _r47c.get("delegated") == "V47" and _r47d.get("delegated") == "V47", str((_r47c, _r47d))[:160])

# 47.3 variants/install 指向已有 llama-server 的目录 → 拒默认覆盖
_dir47 = os.path.join(_tmp, "existing47")
os.makedirs(_dir47, exist_ok=True)
open(os.path.join(_dir47, "llama-server"), "w").close()
_r47e = main.api_toolchain_install({"repo": "ggml-org/llama.cpp", "name": "X47", "dir": _dir47})
check("variants/install 拒覆盖已有安装(要更新走变体更新; 要登记走添加已安装)",
      "不会覆盖" in str(_r47e.get("error", "")), str(_r47e)[:160])

# 47.4 _migrate_extras: 用户文件迁回, 旧 soname 的 .so 残留不迁(真机 libggml-base.so.0.28.0 累积坐实)
_old47, _new47 = os.path.join(_tmp, "mig_old47"), os.path.join(_tmp, "mig_new47")
os.makedirs(_old47, exist_ok=True)
os.makedirs(_new47, exist_ok=True)
for _n47 in ("model.gguf", "serve.yml", "libggml-base.so.0.28.0", "libggml-base.so.0", "llama-bench"):
    open(os.path.join(_old47, _n47), "w").close()
open(os.path.join(_new47, "libggml-base.so.1.2.0"), "w").close()
_w47, _keep47 = toolchain._migrate_extras(_old47, _new47)
check("_migrate_extras 迁回用户文件(model/serve/非库文件)",
      os.path.isfile(os.path.join(_new47, "model.gguf"))
      and os.path.isfile(os.path.join(_new47, "serve.yml"))
      and os.path.isfile(os.path.join(_new47, "llama-bench"))
      and _w47 == "" and _keep47 is False, str((sorted(os.listdir(_new47)), _w47))[:200])
check("_migrate_extras 不迁旧 soname 库(残留随 .old 删除, 不再逐次累积)",
      not os.path.isfile(os.path.join(_new47, "libggml-base.so.0.28.0"))
      and not os.path.isfile(os.path.join(_new47, "libggml-base.so.0"))
      and os.path.isfile(os.path.join(_old47, "libggml-base.so.0.28.0")),
      str(sorted(os.listdir(_new47))))

# ---------------------------------------------------------------- §48 DSH 桌面壳接入 --
# main._open_dsh(桌面壳优先/浏览器兜底)的行为级断言 + 令牌墙。假壳脚本(env/argv 落盘取证)
# + monkeypatch main._dsh_shell_binary/_open_external/main.DSH.dsh_web_url, finally 全量还原;
# 不碰真壳二进制、不碰真 DSH。48.1 用真探测函数(env 候选最优先, 本机就算装了真壳也不影响);
# 48.5 反向对照: 把 _open_dsh 还原成旧行为(纯浏览器), 48.1 的三条件必翻假 —— 证明 48.1
# 真打在新路径上, 不是空转。
_tok48 = "faketoken48xyz"
_url48 = "http://127.0.0.1:3080/?token=" + _tok48
_bare48 = "http://127.0.0.1:3080"
_dump48 = os.path.join(_tmp, "env48.dump")
_argv48 = os.path.join(_tmp, "argv48.dump")
_fake_shell48 = os.path.join(_tmp, "fake-shell48.sh")
with open(_fake_shell48, "w", encoding="utf-8") as _fh48:
    _fh48.write("#!/bin/sh\nenv > '" + _dump48 + "'\n")
    _fh48.write("printf '%s\\n' \"$@\" > '" + _argv48 + "'\n")
    _fh48.write("sleep 2\n")
os.chmod(_fake_shell48, 0o755)
_nonexec48 = os.path.join(_tmp, "nonexec-shell48")
with open(_nonexec48, "w", encoding="utf-8") as _fh48:
    _fh48.write("#!/bin/sh\nexit 0\n")
os.chmod(_nonexec48, 0o644)   # 存在但无执行位 → Popen PermissionError(root 下同样 EACCES)

_calls48 = []
_real48 = {"open_ext": main._open_external, "detect": main._dsh_shell_binary,
           "open_dsh": main._open_dsh, "url": main.DSH.dsh_web_url}
_oldshell48 = os.environ.get("LLAMADSH_DSH_SHELL")
_name48f, _prof48f = main.current_profile()   # 界面方式字段恢复用(隔离 HOME 内, 不写真配置)
# 物化进 CONFIG: 当前方案不在 Profiles 时 current_profile 返回的是临时 default dict,
# 写它等于写进 detached 对象, 服务端读不到(48.6 首跑翻红的根因)。
_profs48 = main.CONFIG.get("Profiles")
if not isinstance(_profs48, dict):
    _profs48 = {}
    main.CONFIG["Profiles"] = _profs48
_profs48.setdefault(_name48f, _prof48f)
_had48f = "DshOpenVia" in _prof48f
_old48f = _prof48f.get("DshOpenVia")
main._open_external = lambda url: (_calls48.append(url), True)[1]
main.DSH.dsh_web_url = lambda: (_url48, True)
os.environ["LLAMADSH_DSH_SHELL"] = _fake_shell48
try:
    # 48.1 壳优先: 真探测(env 候选命中)→ 假壳被拉起, 带令牌 URL 只经环境变量
    #      DSH_TAURI_ATTACH_URL 送达, argv 为空(令牌不进 cmdline), 浏览器未被调。
    _r48a = main.api_open_dsh({})
    _dump48_txt = open(_dump48, encoding="utf-8", errors="replace").read() if os.path.isfile(_dump48) else ""
    _argv48_txt = open(_argv48, encoding="utf-8", errors="replace").read() if os.path.isfile(_argv48) else ""
    check("§48.1 桌面壳优先: attach env 收到带令牌 URL, argv 干净, 未走浏览器",
          _r48a.get("opened") is True and _r48a.get("via") == "shell"
          and ("DSH_TAURI_ATTACH_URL=" + _url48) in _dump48_txt
          and _calls48 == [] and _argv48_txt.strip() == "",
          str((_r48a, _calls48, _argv48_txt[:60]))[:200])
    _calls48.clear()

    # 48.2 兜底: 探测不到壳(返回 None)→ 带完整 URL 交浏览器, 端点不炸。
    main._dsh_shell_binary = lambda: None
    _r48b = main.api_open_dsh({})
    check("§48.2 无壳: 回退系统浏览器(完整 URL), 端点正常返回",
          _r48b.get("opened") is True and _r48b.get("via") == "browser"
          and _calls48 == [_url48],
          str((_r48b, _calls48))[:200])
    _calls48.clear()

    # 48.3 拉起失败: 二进制存在但不可执行 → PermissionError 被接住, 仍回退浏览器,
    #      且 run.log 留下原因(审查修: 不再零线索; 异常文本不含令牌, seq 过滤取本轮新行)。
    main._dsh_shell_binary = lambda: _nonexec48
    _lastseq48b = main.HUB.ring[-1][0] if main.HUB.ring else 0
    _t48c = main._open_dsh(_url48)
    _newring48b = [t for (_s48b, _l48b, t) in main.HUB.ring if _s48b > _lastseq48b]
    check("§48.3 壳存在但不可执行: 拉起失败不抛, 回退浏览器, 且留痕(无令牌)",
          _t48c == (True, "browser") and _calls48 == [_url48]
          and any(("桌面壳拉起失败" in t and "PermissionError" in t) for t in _newring48b)
          and all(_tok48 not in t for t in _newring48b),
          str((_t48c, _newring48b[-1:]))[:200])
    _calls48.clear()

    # 48.3b 即死留痕(审查修的另一半): 壳 0.5s 内退出 → run.log 记 rc 并回退浏览器。
    #       假壳立即 exit 3; 直调 _open_dsh 所以新行只有 rc 留痕一条(浏览器桩不打日志)。
    _die48 = os.path.join(_tmp, "die-shell48.sh")
    with open(_die48, "w", encoding="utf-8") as _fh48:
        _fh48.write("#!/bin/sh\nexit 3\n")
    os.chmod(_die48, 0o755)
    main._dsh_shell_binary = lambda: _die48
    _lastseq48c = main.HUB.ring[-1][0] if main.HUB.ring else 0
    _t48c2 = main._open_dsh(_url48)
    _newring48c = [t for (_s48c, _l48c, t) in main.HUB.ring if _s48c > _lastseq48c]
    check("§48.3b 壳即死: rc 留痕且回退浏览器, 新行无令牌",
          _t48c2 == (True, "browser") and _calls48 == [_url48]
          and any(("桌面壳拉起后立即退出" in t and "rc=3" in t) for t in _newring48c)
          and all(_tok48 not in t for t in _newring48c),
          str((_t48c2, _newring48c[-1:]))[:200])
    _calls48.clear()

    # 48.4 令牌墙(行为级): open/dsh 之后响应与新增日志行只有裸 URL, 令牌值绝不出现。
    #      _last_line 清空防去重吞行(吞了的话"新行含裸 URL"断言会空转成假绿)。
    main._dsh_shell_binary = lambda: None
    main.HUB._last_line = ""
    _lastseq48 = main.HUB.ring[-1][0] if main.HUB.ring else 0
    _nrun48 = len(main.HUB.run)
    _r48d = main.api_open_dsh({})
    _newring48 = [t for (_s48, _l48, t) in main.HUB.ring if _s48 > _lastseq48]
    _newrun48 = list(main.HUB.run)[_nrun48:]
    _blob48 = json.dumps(_r48d, ensure_ascii=False) + "\n".join(_newring48 + _newrun48)
    check("§48.4 令牌墙: open/dsh 响应与新增日志行只含裸 URL, 令牌值不出现",
          _r48d.get("url") == _bare48 and _tok48 not in _blob48
          and any(_bare48 in t for t in _newring48),
          str((_r48d, _newring48[-1:]))[:200])
    _calls48.clear()

    # 48.5 反向对照: 把 _open_dsh 还原为旧行为(纯浏览器)→ 48.1 的三条件必翻假
    #      (via≠shell / env dump 不再更新 / 走了浏览器), 证明 48.1 打的是新路径。
    os.remove(_dump48)
    main._open_dsh = lambda url: (main._open_external(url), "browser")
    _t48e = main._open_dsh(_url48)
    check("§48.5 反向对照: 旧路径(纯浏览器)使 §48.1 三条件全不成立",
          _t48e[1] != "shell" and not os.path.isfile(_dump48) and _calls48 == [_url48],
          str((_t48e, _calls48))[:200])

    # 48.6 界面方式=Web(DshOpenVia): 有壳也不走壳——不探壳(env dump 不写)、完整 URL
    #      交浏览器; open/dsh 与自动打开读同一字段, 服务端单源。
    main._open_dsh = _real48["open_dsh"]
    main._dsh_shell_binary = lambda: _fake_shell48
    _prof48f["DshOpenVia"] = "web"
    if os.path.isfile(_dump48):
        os.remove(_dump48)
    _calls48.clear()
    _r48f = main.api_open_dsh({})
    check("§48.6 界面方式=Web: 有壳也只走浏览器(不探壳, 不写 env dump)",
          _r48f.get("opened") is True and _r48f.get("via") == "browser"
          and _calls48 == [_url48] and not os.path.isfile(_dump48),
          str((_r48f, _calls48))[:200])
    _calls48.clear()

    # 48.7 dsh/open-via 端点: 合法值写方案并即时生效; 非法值拒绝且不写(fail-closed)。
    _r48g1 = main.api_dsh_open_via({"via": "shell"})
    _g1 = _r48g1.get("ok") is True and main.current_profile()[1].get("DshOpenVia") == "shell"
    _r48g2 = main.api_dsh_open_via({"via": "banana"})
    _g2 = _r48g2.get("ok") is False and main.current_profile()[1].get("DshOpenVia") == "shell"
    check("§48.7 dsh/open-via: 合法值写方案生效, 非法值拒绝不写",
          _g1 and _g2, str((_r48g1, _r48g2))[:200])

    # 48.8 强制 shell: 按钮显式传 via, 覆盖界面方式=Web——壳被拉起(env 落盘取证)。
    # 48.9 强制 browser: 覆盖界面方式=shell——不探壳(删 dump 后断言不重写)。
    _prof48f["DshOpenVia"] = "web"
    if os.path.isfile(_dump48):
        os.remove(_dump48)
    _calls48.clear()
    _r48h = main.api_open_dsh({"via": "shell"})
    _dump48_h = os.path.isfile(_dump48)
    check("§48.8 强制 shell: 覆盖界面方式=Web, 壳被拉起(env 送达)",
          _r48h.get("via") == "shell" and _dump48_h and _calls48 == []
          and ("DSH_TAURI_ATTACH_URL=" + _url48) in open(_dump48, encoding="utf-8", errors="replace").read(),
          str((_r48h, _calls48))[:200])
    _calls48.clear()
    _prof48f["DshOpenVia"] = "shell"
    if os.path.isfile(_dump48):
        os.remove(_dump48)
    _r48i = main.api_open_dsh({"via": "browser"})
    check("§48.9 强制 browser: 覆盖界面方式=shell, 不探壳",
          _r48i.get("via") == "browser" and _calls48 == [_url48]
          and not os.path.isfile(_dump48),
          str((_r48i, _calls48))[:200])
    _calls48.clear()

    # 48.10 仓库开发树候选(行为级): cargo crate 根在 src-tauri/, 产物落
    #       dsh-desktop-tauri/src-tauri/target/release/——旧探测路径少这一段, 活体
    #       两候选皆空 → 探测恒 None 静默回退(真机坐实)。monkeypatch __file__ 指向
    #       假仓库树 + HOME 换空目录(挡掉 ~/.local/bin 候选), 断言候选命中。
    _repo48 = os.path.join(_tmp, "repo48")
    _rel48 = os.path.join(_repo48, "dsh-desktop-tauri", "src-tauri", "target", "release", "dsh-desktop-tauri")
    os.makedirs(os.path.dirname(_rel48))
    with open(_rel48, "w", encoding="utf-8") as _fh48:
        _fh48.write("#!/bin/sh\nexit 0\n")
    os.chmod(_rel48, 0o755)
    _oldfile48 = main.__file__
    _oldhome48 = os.environ.get("HOME")
    # 48.6 留下的桩会直接返回假壳(首跑翻红根因); 本条验真探测链, 先还原真函数。
    main._dsh_shell_binary = _real48["detect"]
    main.__file__ = os.path.join(_repo48, "LlamaDSH_Launcher_Linux", "main.py")
    os.environ.pop("LLAMADSH_DSH_SHELL", None)
    os.environ["HOME"] = os.path.join(_tmp, "home48")
    try:
        _found48 = main._dsh_shell_binary()
        check("§48.10 仓库开发树候选命中 src-tauri/target/release 布局",
              _found48 == _rel48, str(_found48)[:120])
    finally:
        main.__file__ = _oldfile48
        if _oldhome48 is None:
            os.environ.pop("HOME", None)
        else:
            os.environ["HOME"] = _oldhome48
finally:
    if _had48f:
        _prof48f["DshOpenVia"] = _old48f
    else:
        _prof48f.pop("DshOpenVia", None)
    main._open_external = _real48["open_ext"]
    main._dsh_shell_binary = _real48["detect"]
    main._open_dsh = _real48["open_dsh"]
    main.DSH.dsh_web_url = _real48["url"]
    if _oldshell48 is None:
        os.environ.pop("LLAMADSH_DSH_SHELL", None)
    else:
        os.environ["LLAMADSH_DSH_SHELL"] = _oldshell48

# ---------------------------------------------------------------- §49 状态行图标同源托盘 logo --
# 状态行圆点 ● 换成托盘 logo 的 img(mask 染色随状态类): 源码串 + 文件同源断言
# (webui 图字节 == assets 源图)。反向对照在测内做: 同一谓词对变异源(去 img/复原圆点/
# 错图名)必须判假——证明谓词真在咬 wiring, 不是空转绿。
_i49 = io.open("webui/index.html", encoding="utf-8").read()
_js49 = io.open("webui/app.js", encoding="utf-8").read()
_css49 = io.open("webui/style.css", encoding="utf-8").read()
_png49 = os.path.join("webui", "llamadsh-launcher.png")
_IMG49 = '<img class="st-ico" src="llamadsh-launcher.png" alt="">'


def _s49_ok(html, js, css):
    for lbl in ("lblLlamaStatus", "lblDshStatus"):
        i = html.find('id="%s"' % lbl)
        if i < 0:
            return False
        if _IMG49 not in html[i:html.find("</span>", i)]:
            return False
    if "el.textContent = t;" in js:           # textContent 会抹掉 img(带分号精确匹配:
        return False                          #  :585 的 "= txt;" 是子串假阳, 首跑翻红根因)
    if '"● 运行中"' in js or '"● 已停止"' in js:   # 圆点未摘 → 双图标
        return False
    if "st-ico" not in css or "llamadsh-launcher.png" not in css:
        return False
    return os.path.isfile(_png49)


check("§49.1 状态行 img 接托盘 logo: 两行 wiring/mask 染色/圆点摘除/图文件在盘",
      _s49_ok(_i49, _js49, _css49), "")
check("§49.2 反向对照: 同谓词对变异源必判假(去 img/复原圆点/textContent 复活/错图名)",
      not _s49_ok(_i49.replace(_IMG49, ""), _js49, _css49)
      and not _s49_ok(_i49, _js49.replace('running: ["运行中"', 'running: ["● 运行中"'), _css49)
      and not _s49_ok(_i49, _js49 + "\nel.textContent = t;", _css49)
      and not _s49_ok(_i49, _js49, _css49.replace("llamadsh-launcher.png", "nope.png")),
      "")
_a49 = open(os.path.join("assets", "icon48.png"), "rb").read()
_b49 = open(_png49, "rb").read() if os.path.isfile(_png49) else b""
check("§49.3 同源: webui logo 字节 == assets/icon48.png(托盘源图, 非另画图)",
      _b49 == _a49 and len(_a49) > 0, "len=%d/%d" % (len(_a49), len(_b49)))

# ============================================================
# §50 GitHub 镜像候选推导与 fetch 兜底(2026-12-09 真机事故: _mirror_urls 在
# LLAMADSH_GIT_MIRROR 未配置时 `return []`, 下面三个固定前缀永不可达 → 直连
# GitHub 超时(低速守卫判掉)的机器上检查更新恒报"fetch 失败(直连与镜像均不可达)
# … 镜像: (无镜像候选)")。行为级: 候选推导 + _dsh_fetch 兜底链(桩
# _git_fetch_budget, 不碰真网络); 测内反向对照: 注入旧早退变异体 → 兜底链
# 退化成"(无镜像候选)", 复现现场症状, 证明 §50.5/50.6 断言真在咬候选行走。
# ============================================================
_GH50 = "https://github.com/deepseek-ai/deepseek-harness"
_U50 = _GH50 + ".git"
_fx50 = os.path.join(_tmp, "mirror50")
os.makedirs(_fx50, exist_ok=True)
subprocess.run(["git", "init", "-q", _fx50], capture_output=True, timeout=30)
subprocess.run(["git", "-C", _fx50, "remote", "add", "origin", _U50],
               capture_output=True, timeout=30)
_real_mirror50 = updates._mirror_urls
_real_budget50 = updates._git_fetch_budget
_env50_old = os.environ.pop("LLAMADSH_GIT_MIRROR", None)
try:
    _m50 = updates._mirror_urls(_U50)
    check("§50.1 env 未配置: github origin 推导三个固定镜像候选(gh-proxy/ghfast/ghproxy, 去 .git)",
          _m50 == ["https://gh-proxy.com/" + _GH50, "https://ghfast.top/" + _GH50,
                   "https://ghproxy.net/" + _GH50], str(_m50))
    _m50b = updates._mirror_urls("git@github.com:deepseek-ai/deepseek-harness.git")
    check("§50.2 ssh 形态(git@github.com:)归一 https 后同样推导三候选",
          _m50b == _m50, str(_m50b))
    check("§50.3 非 github origin(gitee/空串)不推导任何候选",
          updates._mirror_urls("https://gitee.com/x/y.git") == []
          and updates._mirror_urls("") == [], "")
    os.environ["LLAMADSH_GIT_MIRROR"] = "https://m.example.com/{URL};https://gh-proxy.com/;"
    _m50c = updates._mirror_urls(_U50)
    check("§50.4 env 自定义在前({url} 占位大小写不敏感)+ 固定兜底随后 + 同前缀去重",
          _m50c == ["https://m.example.com/" + _GH50, "https://gh-proxy.com/" + _GH50,
                    "https://ghfast.top/" + _GH50, "https://ghproxy.net/" + _GH50], str(_m50c))
    os.environ.pop("LLAMADSH_GIT_MIRROR", None)

    # 兜底链行为级: 桩 _git_fetch_budget(直连/镜像分别应答), 不碰真网络
    _calls50 = []

    def _budget50(args, cwd, timeout):
        _calls50.append(list(args))
        if "origin" in args:                      # 直连 fetch origin
            return 1, "fatal: Operation too slow. Less than 1000 bytes/sec ...", False
        return 0, "", False                       # 首个镜像候选成功

    updates._git_fetch_budget = _budget50
    _rc50, _err50 = updates._dsh_fetch(_fx50)
    _mir50 = [c for c in _calls50 if "+refs/heads/*:refs/mirrors/*" in c]
    check("§50.5 直连失败 → 首个固定镜像候选成功(refspec refs/mirrors/*), 返回 refs/mirrors/%s",
          _rc50 == "refs/mirrors/%s" and _err50 == ""
          and len(_mir50) == 1 and _mir50[0][-2] == "https://gh-proxy.com/" + _GH50,
          "rc=%r 镜像调用=%d" % (_rc50, len(_mir50)))

    def _budget50fail(args, cwd, timeout):
        _calls50.append(list(args))
        if "origin" in args:
            return 1, "fatal: Operation too slow ...", False
        return 1, "mirror connect refused", False

    updates._git_fetch_budget = _budget50fail
    _calls50.clear()
    _rc50b, _err50b = updates._dsh_fetch(_fx50)
    check("§50.6 镜像全败: 错误文案逐个列出试过的候选(不再静默'无候选')",
          _rc50b == "" and "(无镜像候选)" not in _err50b
          and all(("https://%s/" % p + _GH50) in _err50b
                  for p in ("gh-proxy.com", "ghfast.top", "ghproxy.net")),
          _err50b[-200:])

    # 反向对照: 注入旧早退变异体(修复前形态) → 兜底链必须退化成"(无镜像候选)"
    def _buggy50(origin):
        u = (origin or "").strip()
        if not u.startswith("https://github.com/"):
            return []
        if not (os.environ.get("LLAMADSH_GIT_MIRROR") or ""):
            return []
        return ["https://gh-proxy.com/" + u]

    updates._mirror_urls = _buggy50
    _calls50.clear()
    _rc50c, _err50c = updates._dsh_fetch(_fx50)
    check("§50.7 反向对照: 旧早退变异体使兜底链退化成'(无镜像候选)'(复现现场症状)",
          _rc50c == "" and "(无镜像候选)" in _err50c, _err50c[-160:])
finally:
    updates._mirror_urls = _real_mirror50
    updates._git_fetch_budget = _real_budget50
    if _env50_old is not None:
        os.environ["LLAMADSH_GIT_MIRROR"] = _env50_old
# ============================================================
# §51 本地改动挡合并的自动 stash 闸在中文 locale 下必须照常触发
# (2026-12-09 真机事故: 桌面 LANG=zh_CN 时 git 报「您对下列文件的本地修改将被合并
# 操作覆盖」, 而 _local_changes_blocked 只认英文子串 → stash 闸不触发 → 更新卡死在
# 镜像合并分支的误报「可能有本地提交/历史分叉」)。行为级: file:// 本地远端(不碰网络)
# + 真 git + LANG=zh_CN.UTF-8 环境; 测内反向对照: 剥掉 LC_ALL 强制 → 同场景必须失败
# 且中文原样透出。夹具要点: seed 两提交避开 _dsh_is_snapshot 单提交初筛(否则走
# reset --hard 对齐路径, 脏树直接拒绝, 测的不是 stash 闸)。
# ============================================================
_fx51 = os.path.join(_tmp, "zh51")
_seed51 = os.path.join(_fx51, "seed")
_remote51 = os.path.join(_fx51, "remote.git")
_local51 = os.path.join(_fx51, "local")
os.makedirs(_seed51, exist_ok=True)


def _g51(cwd, *args):
    return subprocess.run(["git", "-C", cwd] + list(args), capture_output=True, text=True,
                          timeout=60, env=dict(os.environ, LC_ALL="C"))


def _w51(path, text):
    f = io.open(path, "w")
    f.write(text)
    f.close()


_lang51_old = os.environ.get("LANG")
os.environ["LANG"] = "zh_CN.UTF-8"
_real_git_env51 = updates._git_env
try:
    # 探针: 本机 git 是否装了 zh_CN 翻译(没装的机器上反向对照退化为固定行为, 跳过断言)
    _zh51 = subprocess.run(["git", "status"], cwd=_fx51, capture_output=True, text=True,
                           timeout=15, env=dict(os.environ)).stderr
    _zh51_ok = "不是 Git 仓库" in _zh51
    # 夹具: seed(file.txt 五行版)两提交 → bare 远端 → clone; 远端改末行,
    # 本地未提交改动在首行——中间隔未改行, pop 才能干净三方合并
    # (git 2.53 实测: 双方改相邻行(即便不同行)会被判成一个冲突块, 夹具必须隔开)
    _ftxt51 = os.path.join(_seed51, "file.txt")
    _w51(_ftxt51, "l1\nl2\nl3\nl4\nl5\n")
    _w51(os.path.join(_seed51, "other.txt"), "o\n")
    _g51(_seed51, "init", "-q", "-b", "master")
    _g51(_seed51, "config", "user.email", "t51@example.com")
    _g51(_seed51, "config", "user.name", "t51")
    _g51(_seed51, "add", "-A")
    _g51(_seed51, "commit", "-q", "-m", "c1")
    _g51(_seed51, "commit", "-q", "--allow-empty", "-m", "c2")
    _g51(_fx51, "init", "-q", "--bare", "-b", "master", _remote51)
    _g51(_seed51, "remote", "add", "origin", _remote51)
    _g51(_seed51, "push", "-q", "origin", "master")
    _g51(_fx51, "clone", "-q", _remote51, _local51)
    _a51 = _g51(_local51, "rev-parse", "HEAD").stdout.strip()
    _w51(_ftxt51, "l1\nl2\nl3\nl4\nL5-remote\n")
    _g51(_seed51, "commit", "-aq", "-m", "B")
    _g51(_seed51, "push", "-q", "origin", "master")
    _b51 = _g51(_seed51, "rev-parse", "master").stdout.strip()
    _w51(os.path.join(_local51, "file.txt"), "L1-local\nl2\nl3\nl4\nl5\n")

    # §51.1 修复码 + zh_CN 环境: stash 闸必须触发, ff 完成, 改动恢复, stash 清空
    _logs51 = []
    _ok51, _msg51 = updates.dsh_pull(_local51, log=lambda t: _logs51.append(t))
    _head51 = _g51(_local51, "rev-parse", "HEAD").stdout.strip()
    _st51 = _g51(_local51, "stash", "list").stdout.strip()
    _ft51 = io.open(os.path.join(_local51, "file.txt")).read()
    check("§51.1 zh_CN locale 下自动 stash 闸照常触发: pull 成功, HEAD 到上游, 本地改动恢复, stash 清空",
          _ok51 is True and _head51 == _b51 and _st51 == ""
          and _ft51 == "L1-local\nl2\nl3\nl4\nL5-remote\n"
          and any("自动 stash" in t for t in _logs51),
          "ok=%r head=%s/%s stash=%r ft=%r" % (_ok51, _head51[:8], _b51[:8], _st51[:40], _ft51[:40]))

    # §51.2 反向对照: 重建现场 → 剥掉 LC_ALL 强制(事故形态) → 必失败且中文原样透出
    _g51(_local51, "reset", "--hard", "-q", _a51)
    _w51(os.path.join(_local51, "file.txt"), "L1-local\nl2\nl3\nl4\nl5\n")
    updates._git_env = lambda: dict(os.environ)
    try:
        _ok51b, _msg51b = updates.dsh_pull(_local51, log=lambda t: None)
    finally:
        updates._git_env = _real_git_env51
    _head51b = _g51(_local51, "rev-parse", "HEAD").stdout.strip()
    _st51b = _g51(_local51, "stash", "list").stdout.strip()
    _ft51b = io.open(os.path.join(_local51, "file.txt")).read()
    check("§51.2 反向对照: 剥 LC_ALL 后同场景必失败, 中文原样透出且不动 HEAD/stash/工作区",
          (not _zh51_ok)
          or (_ok51b is False and "本地修改" in _msg51b and _head51b == _a51
              and _st51b == "" and _ft51b == "L1-local\nl2\nl3\nl4\nl5\n"),
          "" if _zh51_ok else "本机 git 无 zh_CN 翻译, 对照跳过(探针: %r)" % _zh51[:60])
    # §51.3 第二起事故形态(2026-12-09 用户真机): 直连不通时首拉报网络错(而非本地改动
    # 错), 直连侧 stash 闸不触发; 镜像 fetch 成功后在脏树上 merge 又被本地改动挡。
    # 夹具: origin 指向不存在路径(pull 必报网络错) + 桩 _mirror_urls 指向真 bare 远端
    # (镜像 fetch 可用, 不碰网络)。镜像合并必须走与直连同款的本地改动 stash 闸。
    _g51(_local51, "reset", "--hard", "-q", _a51)
    _w51(os.path.join(_local51, "file.txt"), "L1-local\nl2\nl3\nl4\nl5\n")
    _g51(_local51, "remote", "set-url", "origin", os.path.join(_fx51, "dead-origin.git"))
    _real_mirror51 = updates._mirror_urls
    updates._mirror_urls = lambda origin: [_remote51]
    try:
        _logs51c = []
        _ok51c, _msg51c = updates.dsh_pull(_local51, log=lambda t: _logs51c.append(t))
    finally:
        updates._mirror_urls = _real_mirror51
    _head51c = _g51(_local51, "rev-parse", "HEAD").stdout.strip()
    _st51c = _g51(_local51, "stash", "list").stdout.strip()
    _ft51c = io.open(os.path.join(_local51, "file.txt")).read()
    check("§51.3 直连不通(首拉报网络错)→ 镜像合并同走本地改动 stash 闸: 更新成功, 改动恢复",
          _ok51c is True and _head51c == _b51 and _st51c == ""
          and _ft51c == "L1-local\nl2\nl3\nl4\nL5-remote\n"
          and any("自动 stash" in t for t in _logs51c),
          "ok=%r head=%s/%s stash=%r msg=%r" % (_ok51c, _head51c[:8], _b51[:8], _st51c[:40], _msg51c[:60]))

    # §51.4 反向对照: 闸眼瞎(_local_changes_blocked 恒假 ≈ 旧码镜像路径无闸) → 同场景
    # 必失败且报"无法快进合并", HEAD/工作区/stash 都不动
    _g51(_local51, "reset", "--hard", "-q", _a51)
    _w51(os.path.join(_local51, "file.txt"), "L1-local\nl2\nl3\nl4\nl5\n")
    _real_blocked51 = updates._local_changes_blocked
    updates._local_changes_blocked = lambda t: False
    updates._mirror_urls = lambda origin: [_remote51]
    try:
        _ok51d, _msg51d = updates.dsh_pull(_local51, log=lambda t: None)
    finally:
        updates._local_changes_blocked = _real_blocked51
        updates._mirror_urls = _real_mirror51
    _head51d = _g51(_local51, "rev-parse", "HEAD").stdout.strip()
    _st51d = _g51(_local51, "stash", "list").stdout.strip()
    _ft51d = io.open(os.path.join(_local51, "file.txt")).read()
    check("§51.4 反向对照: 闸眼瞎同场景必失败(回到历史分叉误报), HEAD/工作区/stash 不动",
          _ok51d is False and "可能有本地提交/历史分叉" in _msg51d
          and _head51d == _a51 and _st51d == ""
          and _ft51d == "L1-local\nl2\nl3\nl4\nl5\n",
          "ok=%r msg=%r" % (_ok51d, _msg51d[:80]))
finally:
    updates._git_env = _real_git_env51
    if _lang51_old is None:
        os.environ.pop("LANG", None)
    else:
        os.environ["LANG"] = _lang51_old
# ============================================================
# §52 pop 冲突处置(2026-12-09 Windows 侧事件汇报同步到 Linux 侧, e33774f 同形):
# pop 冲突后还原冲突文件为上游版本 + 不报成功 + sha 保护(栈顶非本次条目不 pop)
# + 重建前置闸。行为级: file:// 本地远端 + 真 git, 不碰网络。测内反向对照: sha
# 检查眼瞎 → 52.2 场景会弹掉并删除用户无关条目(证明 sha 保护真在咬)。
# 外部对照(跑完恢复): 盲 sha 检查 → 恰 §52.2 红; 关冲突处置 → 恰 §52.1 红。
# ============================================================
_fx52 = os.path.join(_tmp, "popconf52")
_seed52 = os.path.join(_fx52, "seed")
_remote52 = os.path.join(_fx52, "remote.git")
_local52 = os.path.join(_fx52, "local")


def _g52(cwd, *args):
    return subprocess.run(["git", "-C", cwd] + list(args), capture_output=True, text=True,
                          timeout=60, env=dict(os.environ, LC_ALL="C"))


def _w52(path, text):
    f = io.open(path, "w")
    f.write(text)
    f.close()


def _mk52():
    """夹具: seed 两提交 → bare 远端 → clone; 远端改第 2 行, 本地未提交也改第 2 行(同行 → pop 必冲突)。返回 (A, B) 两提交。"""
    shutil.rmtree(_fx52, ignore_errors=True)
    os.makedirs(_seed52, exist_ok=True)
    _w52(os.path.join(_seed52, "file.txt"), "l1\nl2\nl3\n")
    _g52(_seed52, "init", "-q", "-b", "master")
    _g52(_seed52, "config", "user.email", "t52@example.com")
    _g52(_seed52, "config", "user.name", "t52")
    _g52(_seed52, "add", "-A")
    _g52(_seed52, "commit", "-q", "-m", "c1")
    _g52(_seed52, "commit", "-q", "--allow-empty", "-m", "c2")
    _g52(_fx52, "init", "-q", "--bare", "-b", "master", _remote52)
    _g52(_seed52, "remote", "add", "origin", _remote52)
    _g52(_seed52, "push", "-q", "origin", "master")
    _g52(_fx52, "clone", "-q", _remote52, _local52)
    _a52 = _g52(_local52, "rev-parse", "HEAD").stdout.strip()
    _w52(os.path.join(_seed52, "file.txt"), "l1\nL2-remote\nl3\n")
    _g52(_seed52, "commit", "-aq", "-m", "B")
    _g52(_seed52, "push", "-q", "origin", "master")
    _b52 = _g52(_seed52, "rev-parse", "master").stdout.strip()
    return _a52, _b52


_a52, _b52 = _mk52()
_w52(os.path.join(_local52, "file.txt"), "l1\nL2-local\nl3\n")
_logs52 = []
_ok52, _msg52 = updates.dsh_pull(_local52, log=lambda t: _logs52.append(t))
_ft52 = io.open(os.path.join(_local52, "file.txt")).read()
_st52 = _g52(_local52, "stash", "list").stdout.strip()
_head52 = _g52(_local52, "rev-parse", "HEAD").stdout.strip()
check("§52.1 pop 同行冲突: 返回失败 + 冲突文件还原为上游版本 + 无冲突标记 + stash 条目保留",
      _ok52 is False and _head52 == _b52
      and _ft52 == "l1\nL2-remote\nl3\n" and "<<<<<<<" not in _ft52
      and _st52.startswith("stash@{0}") and "file.txt" in _msg52
      and any("无法自动恢复" in t for t in _logs52),
      "ok=%r ft=%r stash=%r" % (_ok52, _ft52[:30], _st52[:40]))

# §52.2 sha 保护: 栈顶是用户自己的条目 → 跳过 pop(两条 stash 都完好, 工作区不动)
_a52b, _b52b = _mk52()
_w52(os.path.join(_local52, "file.txt"), "l1\nL2-local\nl3\n")
_g52(_local52, "stash", "push", "-q", "-u", "-m", "ours")
_sha_ours52 = updates._stash_head(_local52)
_w52(os.path.join(_local52, "other.txt"), "user-stash\n")
_g52(_local52, "stash", "push", "-q", "-u", "-m", "users-own")
_sha_user52 = updates._stash_head(_local52)
_logs52b = []
_ret52 = updates._stash_pop_safe(_local52, _sha_ours52, log=lambda t: _logs52b.append(t))
_list52 = _g52(_local52, "stash", "list").stdout.strip().count("stash@{")
_wt52 = _g52(_local52, "status", "--porcelain", "-uno").stdout.strip()
check("§52.2 sha 保护: 栈顶是用户条目 → 跳过 pop, 两条 stash 完好, 工作区不动",
      _ret52 == [] and _sha_user52 != _sha_ours52 and _list52 == 2
      and _wt52 == "" and any("栈顶不是本次" in t for t in _logs52b),
      "ret=%r list=%d wt=%r" % (_ret52, _list52, _wt52[:40]))

# §52.3 重建前置闸: 造 UU 现场(52.1 同款配方: stash → ff → pop 冲突), 闸必须拒绝并点名
_g52(_local52, "stash", "clear")
_w52(os.path.join(_local52, "file.txt"), "l1\nL2-local\nl3\n")
_g52(_local52, "fetch", "-q", "origin")
_g52(_local52, "stash", "push", "-q", "-u", "-m", "tmp52")
_g52(_local52, "merge", "--ff-only", "-q", "origin/master")
_g52(_local52, "stash", "pop")  # 冲突 → file.txt 进 UU(pop 非零是预期, 不检)
_guard52 = updates.dsh_rebuild_guard(_local52)
check("§52.3a 重建前置闸: UU 现场拒绝重建并点名冲突文件",
      "无法重建" in _guard52 and "file.txt" in _guard52, _guard52[:80])
_g52(_local52, "checkout", "-q", "HEAD", "--", "file.txt")
_g52(_local52, "stash", "clear")
check("§52.3b 冲突解除(还原上游版本)后闸放行",
      updates.dsh_rebuild_guard(_local52) == "", "")

# §52.4 反向对照: sha 检查眼瞎(恒把栈顶当本次条目) → 52.2 场景弹掉的是用户的无关条目
_a52c, _b52c = _mk52()
_w52(os.path.join(_local52, "file.txt"), "l1\nL2-local\nl3\n")
_g52(_local52, "stash", "push", "-q", "-u", "-m", "ours")
_sha_ours52c = updates._stash_head(_local52)
_w52(os.path.join(_local52, "other.txt"), "user-stash\n")
_g52(_local52, "stash", "push", "-q", "-u", "-m", "users-own")
_real_head52 = updates._stash_head
updates._stash_head = lambda d: _sha_ours52c  # 眼瞎: 比较恒相等 → 直接 pop 栈顶
try:
    updates._stash_pop_safe(_local52, _sha_ours52c, log=lambda t: None)
finally:
    updates._stash_head = _real_head52
_list52d = _g52(_local52, "stash", "list").stdout.strip().count("stash@{")
_wt52d = _g52(_local52, "status", "--porcelain").stdout.strip()
check("§52.4 反向对照: sha 检查眼瞎 → 用户无关条目被弹掉并删除(证明 §52.2 真在咬 sha 保护)",
      _list52d == 1 and "other.txt" in _wt52d,
      "list=%d wt=%r" % (_list52d, _wt52d[:60]))
shutil.rmtree(_SELFTEST_HOME, ignore_errors=True)
shutil.rmtree(_tmp, ignore_errors=True)

print()
if FAILS:
    print("FAILED: %d 项: %s" % (len(FAILS), FAILS))
    sys.exit(1)
print("ALL REGRESSION CHECKS PASSED")
