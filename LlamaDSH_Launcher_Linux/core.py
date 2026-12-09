# -*- coding: utf-8 -*-
"""启动器核心运行时:日志管线、Llama/DSH 进程运行器、监控循环、显存熔断、
safetensors 转换、DSH 重建。

f564fe7 语义: 旧日志解析层(ParseTimings//metrics 兜底/TTFT)已删除,
统一由 llapimon.LlamaApiMonitor 承接。
"""
import os
import re
import glob
import json
import shlex
import time
import shutil
import threading
import subprocess
import collections

import applog
import cmdline
import llapimon
import monitor
import procman
import state
import takeover
import updates


def fake_proc(pid):
    """接管的外部进程包装(仅用于 running 判断与 kill)。

    原在 main.py(_fake_proc): 活体接管把它搬进 core, LlamaRunner 的退出重接/健康对账
    收编都能在 core 内部直接构造。poll() 用 /proc 存活判断 —— Linux 进程对象没有
    Windows 那种「句柄失效后读 Id 抛异常」的坑, 这正是退出路径安全性的来源。
    """
    class _FakeProc:
        def __init__(self, pid_):
            self.pid = int(pid_)

        def poll(self):
            return None if procman.alive(self.pid) else 0

        def wait(self):
            while procman.alive(self.pid):
                time.sleep(1)
            return 0

        def kill(self):
            procman.kill_process_tree(self.pid)
    return _FakeProc(pid)

def _private_tmp_ns():
    """DSH 的 boot/rebuild 日志与 rebuild 脚本不能再放 $TMPDIR 根下的固定名。

    旧写法是 `/tmp/LlamaDSH_dsh_rebuild.sh`: 共享目录 + 固定名 + **可执行**。同机另一个
    账号或另一个会话可以先把它做成指向本用户可写文件的符号链接 —— 我们的
    `open(DSH_REBUILD_SCRIPT, "w")` 会跟随链接, 于是构建脚本被写进**那个文件**, 紧接着
    又以 0755 交 bash 执行; boot/rebuild 日志的 open("wb") 同理能截断任意本用户可写的
    文件, 且日志内容带用户的绝对路径。故收进一个按 uid 命名、模式 0700 的私有命名空间:
    链接被别人预置过就改用 mkdtemp 的不可预测名。跨账号读日志也一并断掉。
    """
    base = os.environ.get("TMPDIR", "/tmp")
    # getattr 回退只为模块在非 POSIX 平台(Windows 上的 selftest)可导入; Linux 部署上
    # uid 恒在, 私有命名空间的隔离语义完整保留, 不因此放宽任何东西
    d = os.path.join(base, "llamadsh-%d" % getattr(os, "getuid", lambda: 0)())
    try:
        if os.path.islink(d):
            raise OSError("命名空间已被预置成符号链接")
        os.makedirs(d, mode=0o700, exist_ok=True)
        os.chmod(d, 0o700)                     # 已存在但被放宽过 → 收紧
    except OSError:
        import tempfile
        d = tempfile.mkdtemp(prefix="llamadsh-ns-")   # mkdtemp 本身是 0700
    return d


_TMP_NS = _private_tmp_ns()
DSH_BOOT_LOG = os.path.join(_TMP_NS, "dsh_boot.log")
DSH_REBUILD_LOG = os.path.join(_TMP_NS, "dsh_rebuild.log")
DSH_REBUILD_SCRIPT = os.path.join(_TMP_NS, "dsh_rebuild.sh")
REBUILD_BEAT = 20   # 重建进度心跳间隔(秒); 自测会调小它来真跑一遍 _poll_rebuild
CONVERT_LOG_NAME = "llamadsh_convert.log"
TOOLS_DIR = os.path.join(os.path.expanduser("~"), ".dsh_launcher_tools")

DSH_PORT = 3080
GIB = 1073741824.0

# DSH web 的启动令牌横幅: `dsh web: http://127.0.0.1:3080/?token=<43 字符>`。
# 令牌是 per-process 随机值、只存内存, 唯一落盘处就是这行横幅 —— 而它只进启动器重定向
# 的 boot log(_spawn 把 DSH 的 stdout 接到这里)。dsh 原生支持 `GET /?token=…` → 303 +
# Set-Cookie, 所以把这行 URL 拿去开浏览器就能越过"连接到此 Host"登录墙(新浏览器/清 cookie
# 的会话尤其需要)。这是 dsh 自己的凭据投递方式, 不是绕过它的信任栅栏(api-request-trust
# 从不据请求来源建立身份); 令牌只用于本机回环打开, 且绝不写进 run.log/前端(见 dsh_web_url)。
_DSH_WEB_BANNER_RE = re.compile(rb"dsh web:\s*(https?://\S+)")
_TAIL_CHUNK = 65536      # 反向按块读: 每块字节数
_TAIL_OVERLAP = 4096     # 相邻块重叠字节(横幅行长远小于它, 拼接后跨块不会被截断)


def parse_dsh_boot_web_url(path=DSH_BOOT_LOG):
    """从 boot log **尾部反向**取最后一条 `dsh web: <带 token 的 URL>`; 取不到(或横幅不带
    token)返回 None。取最后一条: DSH 自主重启(fd 被新进程继承时)会再写一条新令牌横幅,
    末尾那条才属于当前进程; 只认带 token= 的, 裸横幅不算(调用方据此回退)。
    按块从尾往前扫、命中即停: boot log 是 DSH stdout 的重定向目标, 长跑会话可达几十 MB,
    整份 read 进内存只为一条 ~100 字节的横幅不划算; 反向扫全程只驻一块。"""
    url = None
    try:
        with open(path, "rb") as f:
            f.seek(0, os.SEEK_END)
            pos = f.tell()
            front = b""          # 紧邻当前块之后的前 _TAIL_OVERLAP 字节(跨块横幅靠它拼接)
            while pos > 0 and url is None:
                step = min(_TAIL_CHUNK, pos)
                pos -= step
                f.seek(pos)
                data = f.read(step) + front
                for m in _DSH_WEB_BANNER_RE.finditer(data):
                    url = m.group(1)   # 从尾扫起: 首个命中块里的最后一条 = 全文最新横幅
                front = data[:_TAIL_OVERLAP]
    except OSError:
        return None
    if not url:
        return None
    url = url.decode("utf-8", "replace")
    return url if "token=" in url else None


def is_dsh_noise(content):
    """DSH 日志噪音判定(4f2ccf5 同语义)。

    错误/诊断相关行一律保留(堆栈、模块解析错误等);其余按强特征白名单放行。
    旧表含 started/ready/server/web/plugin/error 等宽子串——node 启动横幅几乎
    全部命中,隐藏功能形同虚设(环形缓冲很快滚掉关键报错),故收敛为强特征。
    """
    if not content or not content.strip():
        return False
    trimmed = content.strip()
    low = trimmed.lower()
    # 强保留: 错误/诊断信息,绝不隐藏
    force_keep = ("at ", "^", "node:internal", "file:///", "imported from",
                  "cannot find", "module", "require", "resolve", "throw")
    if any(k in low for k in force_keep):
        return False
    # 白名单收敛为强特征(listening on/ready in/eaddrinuse/127.0.0.1/localhost/dsh web/http(s)://)
    if (low.startswith("ready in")
            or "listening on" in low
            or "dsh web" in low
            or "eaddrinuse" in low
            or "127.0.0.1" in low
            or "localhost" in low
            or "http://" in low
            or "https://" in low):
        return False
    return True


def _abs_exe(name):
    """把要 exec 的命令解析成绝对路径: PATH 之外再认 ~/.local/bin 与 /usr/local/bin。

    与 nodetool 的安装位置对齐(一键安装把 node/npm/npx/corepack/pnpm 链到 ~/.local/bin),
    而项目里没有任何地方给启动器加过这条 PATH。
    """
    p = procman.which(name)
    if p:
        return p
    if os.path.isabs(name):
        return name if os.path.isfile(name) and os.access(name, os.X_OK) else None
    for d in (os.path.expanduser("~/.local/bin"), "/usr/local/bin"):
        cand = os.path.join(d, name)
        if os.path.isfile(cand) and os.access(cand, os.X_OK):
            return cand
    return None


# ===================================================================== 日志 ==

class LogHub:
    """UI 日志环形缓冲(2000 条,seq 增量读取,非破坏性,支持多消费者)+ run.log 环。

    ring 里是 (seq, level, text)。seq 每次进程启动都从 1 重来, 单靠它无法表达"换了一轮":
    客户端手上的 after 是上一轮的大数时会永久返回空且不报错, 所以 boot/seq_first_available
    必须一起出现在 logs 响应里, 让客户端发现重启并重置游标。
    """

    RING_SIZE = 2000

    def __init__(self):
        self.ring = collections.deque(maxlen=self.RING_SIZE)
        self.run = collections.deque(maxlen=5000)
        self.seq = 0
        # 进程内固定: 同一次启动里所有 logs 响应的 boot 相同, 换进程必变
        self.boot = time.strftime("%Y%m%d%H%M%S") + "-" + str(os.getpid())
        self.dsh_boot_log = ""      # DshRunner 启动 DSH 时写入; 空 → 折叠行不带"全文见"
        self._last_line = ""
        self._last_err = None       # error_ex 上一次写出的整组行, 按组去重(见 error_ex)
        self._dsh_hidden = 0

    def _emit(self, text, level="INFO"):
        self.seq += 1
        self.ring.append((self.seq, level, text))

    # 去重只该吞"刷屏"的重复行。收尾/退出这类一行代表**一次请求**的行被吞掉, 就会让
    # "为什么又没退成功"在 run.log 里完全看不见(连点两次"关闭服务并退出", 第二次零痕迹,
    # 现场排障时只能看到一次请求, 误判成"请求根本没到服务端")。
    _DEDUP_EXEMPT = ("[Perf] Error", "[退出]", "[收到 SIGINT]", "[收到 SIGTERM]")

    def log(self, text, level=None):
        """进环形缓冲并落 run.log。level 缺省 INFO;ERROR/WARN 给文本打标签。"""
        text = applog.redact(text)
        level = (level or "INFO").upper()
        if text == self._last_line and not text.startswith(self._DEDUP_EXEMPT):
            return
        self._last_line = text
        self._last_err = None       # 期间夹了别的行, 下一组错误即使同文也要重新写出
        ts = time.strftime("%H:%M:%S")
        if text.startswith("[dsh] ") and is_dsh_noise(text[len("[dsh] "):]):
            self._dsh_hidden += 1
            return
        if self._dsh_hidden:
            hint = (", 全文见 %s" % self.dsh_boot_log) if self.dsh_boot_log else ""
            self._emit("[dsh] ……(已隐藏 %d 行非日志内容%s)" % (self._dsh_hidden, hint))
            self._dsh_hidden = 0
        # 标签只加一次: 调用方手写的 "[ERROR] " 不重复叠加
        if level in ("ERROR", "WARN") and not text.startswith("[%s]" % level):
            text = "[%s] %s" % (level, text)
        self._emit(text, level)
        self.run.append("[%s] %s" % (ts, text))
        applog.run(text)      # applog 自己带日期: 再传一遍时间戳会在 run.log 里双戳

    def warn(self, text):
        self.log(text, "WARN")

    def error_ex(self, ex, ctx):
        applog.error_ex(ex, ctx)
        import traceback
        head = "%s: %s: %s" % (ctx, type(ex).__name__, ex)
        # 按**整组**去重: 逐行去重时最后一行永远是堆栈行, 标题行永远比不上, 同一异常连报
        # N 次就实打实堆 N 组(每组 4 行), 2000 条的环被一个刷屏异常挤爆, 真正的启动失败原因被冲走。
        group = [head] + ["    " + ln for ln in traceback.format_exc().splitlines()[:3]]
        if group == self._last_err:
            return
        self._last_err = group
        self.log(head, "ERROR")
        for ln in group[1:]:
            self.log(ln, "ERROR")
        self._last_err = group       # log() 会顺手清掉它, 写完再立回来

    def since(self, after, max_items=400):
        """游标之后的条目, 元素是 (seq, level, text);返回 (条目, 新游标)。"""
        out = [it for it in self.ring if it[0] > after]
        if len(out) > max_items:
            out = out[-max_items:]
        return out, (out[-1][0] if out else after)

    def seq_first_available(self):
        """环里现存的最小 seq;环空时给 seq+1, 与"游标之后没有行"口径一致。

        客户端拿它和手上的 after 一比就知道中间的行是被挤出了环还是进程重启过。
        """
        return self.ring[0][0] if self.ring else self.seq + 1


# ================================================================ Llama ====

class LlamaRunner:
    _start_lock = threading.Lock()  # start 的 Already-running 检查与 Popen 之间是 TOCTOU 窄窗

    def __init__(self, hub, schema_holder):
        self.hub = hub
        self.schema = schema_holder
        self.proc = None
        self.status = "stopped"  # stopped/starting/running/failed/crashed/taken_over
        self.exit_code = None
        self.last_cmd = ""
        self.last_cmd_list = []
        self.last_profile = {}
        # 端口缓存: 仅在配置/命令构建侧(HTTP 处理线程)解析,采集线程只读缓存
        # (58247ff: 跨线程读 UI 控件是采集全灭的根因)
        self._cached_port = 0
        self._port_lock = threading.Lock()
        self.api = llapimon.LlamaApiMonitor(self._port_getter)
        # 用户/收尾主动停止的标志: 没有它, stop() 发出的 SIGTERM(退出码 -15)会被
        # _wait_exit 当成"异常退出"判成 crashed, 面板状态与日志跟着误报。
        self.user_stopped = False
        self.mem_state = {"offloaded": 0, "total_layers": 0, "buffers": {}}
        self._pump_threads = []
        # 活体接管(12-03 同语义): 收尾/启动抑制窗(与 LiveTakeover 决策表配套)。
        # 窗口内健康对账不做收编/重接决策 —— 接管分支和停止流程抢跑就是互相踩。
        self.takeover_suppress_until = 0.0
        # 接管实例的过程日志续接源(--log-file): stdout 管道对外部进程不可得
        self._file_tail_stop = threading.Event()
        self._file_tail_thread = None
        self._file_tail_path = None

    @property
    def running(self):
        return self.proc is not None and self.proc.poll() is None

    # ------------------------------------------------------------ 端口 ------
    def cache_port_from_profile(self, profile):
        """配置侧解析端口并缓存: 勾选启用才可信(禁用时 BuildCmd 不发射 --port,
        面板默认 1234 是幌子 — f919fd5 根因)。"""
        defs = self.schema["defs"]
        st = cmdline.ParamState(profile, defs)
        port = 0
        d = st.role_def("port")
        if d is not None:
            v = st.raw_value(d["flag"])
            try:
                v = int(cmdline.norm_tok(v) or 0)
                if 0 < v < 65536:
                    port = v
            except (TypeError, ValueError):
                port = 0
        with self._port_lock:
            self._cached_port = port

    def _port_getter(self):
        """采集线程专用: 只读缓存 → 命令行 → API 自动发现 → 0(交盲扫)。"""
        with self._port_lock:
            cached = self._cached_port
        if cached > 0:
            return cached
        m = re.search(r"--port[= ](\d+)", self.last_cmd or "")
        if m:
            return int(m.group(1))
        if self.api._active_port > 0:
            return self.api._active_port
        return 0

    def get_port(self):
        return self._port_getter()

    # ------------------------------------------------------------ 前置检查 --
    def precheck(self, profile):
        """启动前置检查(确认链)。返回 dict;kind:
        safetensors/empty/build_error/confirm/ok。"""
        defs = self.schema["defs"]
        st_dir = cmdline.detect_safetensors_dir(profile.get("ModelPath"))
        if st_dir:
            return {"kind": "safetensors", "dir": st_dir,
                    "message": ("检测到 safetensors 模型分片,llama.cpp 无法直接加载。\n\n"
                                "是否自动转换为 GGUF?(大模型耗时较长,30B 级约 10~40 分钟)\n\n"
                                "F16(精度优先,磁盘≈源文件大小) / Q8_0(磁盘约省一半) / 取消")}
        mp, m_err = cmdline.resolve_model_path(profile.get("ModelPath"))
        if m_err:
            return {"kind": "build_error", "message": "Build failed:" + m_err}
        # http(s) 远程模型 URL 不做本地存在性检查(4f2ccf5 同语义)
        if mp and not mp.lower().startswith(("http://", "https://")) and not os.path.isfile(mp):
            return {"kind": "build_error", "message": "Build failed:模型文件不存在: %s" % mp}
        try:
            lst, violations, flag_args = cmdline.build_cmd(profile, defs)
        except Exception as ex:
            return {"kind": "build_error", "message": "Build failed:%s" % ex}
        self.last_cmd = " ".join(cmdline.qa(x) for x in lst)
        self.last_cmd_list = lst
        self.cache_port_from_profile(profile)
        if not lst:
            return {"kind": "empty", "message": "Empty"}
        occ = procman.find_process_by_port(self.get_port(), name_filter=None) if self.get_port() else None
        if occ:
            return {"kind": "build_error",
                    "message": "端口 %d 已被占用(PID %d, 可能是遗留的 llama-server 进程)。请先停止或更换端口。" % (self.get_port(), occ)}
        confirm = {}
        if violations:
            confirm["violations"] = violations
        est = cmdline.estimate_vram_needed(profile, defs, monitor.query_gpu)
        if est:
            confirm["vram"] = est["detail"]
            # 三态原样传: True=在范围内 / False=超出 / None=探针无显存数据。
            # bool(None)=False 会变成"超出可用范围"这种没发生过的断言, 而 None 被抹成
            # True 则是"装得下"的断言 —— 两个方向都不能替用户下结论。
            confirm["vram_fits"] = est.get("fits")
        qw = cmdline.qwen35_partial_offload_warning(profile, defs)
        if qw:
            confirm["qwen35"] = qw
        if confirm:
            return {"kind": "confirm", "cmd": lst, "flag_args": flag_args, **confirm}
        return {"kind": "ok", "cmd": lst, "flag_args": flag_args}

    def args_map(self, profile):
        """逐参数发射片段表(逐参数真实启动参数回显)。"""
        try:
            _, _, flag_args = cmdline.build_cmd(profile, self.schema["defs"])
            return flag_args
        except Exception:
            return {}

    # ------------------------------------------------------------ 启动 ------
    def start(self, profile, cmd_list=None, skip_vram_confirm=False):
        with LlamaRunner._start_lock:
            return self._start_locked(profile, cmd_list, skip_vram_confirm)

    def _start_locked(self, profile, cmd_list=None, skip_vram_confirm=False):
        defs = self.schema["defs"]
        if self.running:
            return False, "Already running"
        if self.status == "stop_failed":
            # 上一次"停止"没能真的杀掉进程(root 属主/杀不掉): 这时候放行启动只会在同一
            # 个端口上撞 EADDRINUSE, 用户看到的是一个没头没尾的"启动失败"。C# 也是把
            # Start 保持禁用直到 Stop 成功为止。
            return False, ("上一次停止未成功(进程仍在, 可能以 root 启动): 请先手动结束它,"
                           " 或再点一次「停止」重试")
        self.last_profile = profile
        self.user_stopped = False     # 新会话开始, 清掉上一次的"用户已停"
        self.takeover_suppress_until = time.time() + 15.0  # 启动抑制窗: 对账收编别和 spawn 抢跑
        self.cache_port_from_profile(profile)
        if cmd_list is None:
            try:
                lst, violations, _ = cmdline.build_cmd(profile, defs)
            except Exception as ex:
                return False, "Build failed:%s" % ex
            if violations and not skip_vram_confirm:
                return False, "参数依赖检查未通过"
            cmd_list = lst
        self.last_cmd_list = cmd_list
        self.last_cmd = " ".join(cmdline.qa(x) for x in cmd_list)
        self.mem_state = {"offloaded": 0, "total_layers": 0, "buffers": {}}
        self.api.reset_log_machine()
        try:
            env = dict(os.environ)
            env["GGML_CUDA_GRAPH_OPT"] = "1"
            p = subprocess.Popen(
                cmd_list, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                stdin=subprocess.DEVNULL, env=env,
                text=True, errors="replace", bufsize=1)
        except Exception as ex:
            self.hub.error_ex(ex, "Llama 启动失败")
            return False, str(ex)
        self.proc = p
        self.exit_code = None
        self.status = "starting"
        st = cmdline.ParamState(profile, defs)
        cmdline.log_param_hints(st, defs, self.hub.log)
        self._pump()
        threading.Thread(target=self._verify_after, args=(3.0,), daemon=True).start()
        self.hub.log("--- 正在启动 Llama ---\n" + cmdline.fmt_cmd(cmd_list, defs))
        state.update_state(LlamaPid=p.pid)
        return True, None

    def _pump(self):
        p = self.proc
        for stream in (p.stdout, p.stderr):
            t = threading.Thread(target=self._pump_line, args=(stream,), daemon=True)
            t.start()
            self._pump_threads.append(t)
        threading.Thread(target=self._wait_exit, daemon=True).start()

    def _pump_line(self, stream):
        try:
            for line in stream:
                line = line.rstrip("\r\n")
                if not line:
                    continue
                self.hub.log("[llama] " + line)
                self.api.feed_log_line(line)
                hint = self.api.note_memory_line(line, self.mem_state)
                if hint:
                    self.hub.log(hint)
        except Exception:
            pass

    def _verify_after(self, secs):
        time.sleep(secs)
        if self.proc is None:
            return
        if self.proc.poll() is not None:
            self.hub.log("Llama failed")
            self.status = "failed"
            state.clear_state_for("LlamaPid")
        else:
            self.status = "running"

    def _wait_exit(self):
        p = self.proc
        code = p.wait()
        dead_pid = p.pid
        self.exit_code = code
        # 假在线冻结数据修复(4bf9416): 退出即清采集态,图表不吃冻结数据
        self.api.reset_log_machine()
        self.proc = None
        # 活体重接(12-03 同语义): 死掉的 pid 不算数(它自己已经退出), 端口上站着
        # 「另一个」核实过的 llama-server(外部工具拉起的新实例/用户手动重启)→ 不进收尾,
        # 直接把新实例接进来, 面板与日志都不断档。
        port = self.get_port() or 1234   # SafeLlamaPort 口径: 配置未就绪时兜自动发现端口
        owner = None
        try:
            if port > 0:
                owner = procman.find_process_by_port(port, name_filter=("llama-server",))
        except Exception:
            owner = None
        if takeover.llama_should_retake_after_exit(dead_pid, owner, owner is not None):
            self.hub.log("--- Llama 进程 %d 已退出(码 %s), 端口 %d 上有新实例, 活体接管 ---"
                         % (dead_pid, code, port))
            self.adopt_live(owner)
            return
        state.clear_state_for("LlamaPid")
        self._stop_file_tail()
        if self.user_stopped:
            # stop() 自己发的 SIGTERM: 退出码是 -15/-9, 不能走下面的"异常退出"分支,
            # 否则用户要的"停止"(含收尾/关服务)会被判成崩溃, 面板与日志一起误报。
            self.status = "stopped"
            self.hub.log("--- Llama 已停止(用户请求) ---")
        elif code != 0:
            self.status = "crashed"
            self.hub.log("--- Llama 异常退出 (退出码 %s) --- 请查看上方日志,通常是显存不足或参数错误导致 ---" % code)
        else:
            self.status = "stopped"
            self.hub.log("--- Llama 已退出 ---")

    # ------------------------------------------------------ 活体接管 --
    def adopt_live(self, pid, profile=None):
        """把端口上核实过的 llama-server 接管进面板: 状态切换、采集基线归零、
        日志按 --log-file 续接(stdout 管道对外部进程不可得, 如实告知)。

        与 Windows AdoptLlamaLive 同语义; fake_proc 只提供 running 判断与 kill。
        """
        self.proc = fake_proc(pid)
        self.exit_code = None
        self.status = "taken_over"
        self.user_stopped = False
        self.api.reset_log_machine()   # 新实例的计数/时序基线归零: 旧采集机器状态续用会把"假在线"的旧数据冻进图表
        self.hub.log("[接管] 检测到 llama-server(PID %d) 在端口 %d 运行(非本面板启动), "
                     "已接管;「停止 Llama」可停它" % (pid, self.get_port() or 1234))
        self.hub.log("── llama 接管 pid=%d: API 监测继续, 新实例采集基线已归零 ──" % pid)
        lf = self._profile_log_file(profile or self.last_profile)
        if lf:
            self.start_file_tail(lf)
            self.hub.log("[接管] 已挂 llama 日志尾随(从当前文件尾续): " + lf)
        else:
            self.hub.log("[接管] 未配 --log-file, 无过程日志(配 --log-file 可续接)", "WARN")
        state.update_state(LlamaPid=pid)

    def _profile_log_file(self, profile):
        """方案里的 --log-file 值(接管日志续接源); 没配返回 None。"""
        try:
            defs = self.schema["defs"]
            st = cmdline.ParamState(profile or {}, defs)
            for d in defs:
                if (d.get("flag") or "") in ("log-file", "logfile"):
                    v = st.raw_value(d["flag"])
                    if isinstance(v, str) and v.strip():
                        return v.strip().strip('"')
                    break
        except Exception:
            pass
        return None

    def start_file_tail(self, path):
        """接管实例的过程日志续接: 从当前文件尾尾随(不重放历史)。

        外部重启的 llama 只要仍写同一文件即无缝; 文件不存在时如实说, 不假装在续。
        """
        path = (path or "").strip().strip('"')
        if not path or not os.path.isfile(path):
            self.hub.log("[接管] 日志文件不存在, 无法尾随: %s" % (path or "(空)"), "WARN")
            return
        self._stop_file_tail()
        # join 等旧线程真正退出再挂新的: 同路径重启时旧线程的 path 恒等判断挡不住它
        # (它醒来后 _file_tail_path == path 仍成立), 必须等它退出, 否则双尾随每行打两遍
        old = self._file_tail_thread
        if old is not None:
            old.join(timeout=1.5)   # 循环周期 0.4s, 1.5s 足够退出
        self._file_tail_path = path
        self._file_tail_stop.clear()
        self._file_tail_thread = threading.Thread(target=self._file_tail_loop, daemon=True)
        self._file_tail_thread.start()

    def _stop_file_tail(self):
        self._file_tail_stop.set()
        self._file_tail_path = None

    def _file_tail_loop(self):
        path = self._file_tail_path
        try:
            pos = os.path.getsize(path)
        except OSError:
            return
        while not self._file_tail_stop.is_set() and self._file_tail_path == path:
            try:
                size = os.path.getsize(path)
                if size < pos:
                    pos = 0          # 截断/轮转: 从头再来
                if size > pos:
                    with open(path, "r", encoding="utf-8", errors="replace") as f:
                        f.seek(pos)
                        chunk = f.read()
                        pos = f.tell()   # 必须在 with 内: 关闭后 tell() 抛 ValueError, except OSError 接不住, 首次内容读取就把尾随线程打死
                    for ln in chunk.splitlines():
                        if ln.strip():
                            self.hub.log("[llama] " + ln)
                            self.api.feed_log_line(ln)
            except OSError:
                pass
            self._file_tail_stop.wait(0.4)

    # ------------------------------------------------------------ 停止 ------
    def stop(self):
        # 收尾抑制窗(30s, 与 Windows 同值): 窗口内健康对账的收编分支一律不接,
        # 否则"停止"和"接管"会在同一端口上抢跑 —— 停完立刻把刚杀掉端口的旧实例接回来。
        self.takeover_suppress_until = time.time() + 30.0
        port = self.get_port()
        proc = self.proc  # 快照: _wait_exit 线程可能在两行之间把 self.proc 置 None
        if proc is not None:
            pid = proc.pid
        elif port > 0:
            pid = procman.find_process_by_port(port, name_filter=("llama-server",))
        else:
            pid = None
        # 先立标志再杀: _wait_exit 会看到它, 不会把 SIGTERM 的 -15 当崩溃退出处理
        self.user_stopped = True
        if pid is None:
            # 没在跑(或已经自己退出): 幂等收尾, 不谎报"停止失败"也不抛异常
            self._finish_stop(quiet=True)
            return self.status
        self.hub.log("--- 正在停止 Llama ---")
        killed = procman.kill_process_tree(pid)
        if not killed:
            # kill_process_tree 的返回值以前被丢掉, 于是 root 属主/杀不掉的进程
            # 也照样打印"已停止", 面板还把 Start 重新点亮(再点就是撞端口)
            # killed=False 现在有两种含义: 进程真杀不掉, 或整树没数清(root 属主时
            # /proc 的 children 读不到) —— 两种都不能说"已停止"。
            self.hub.log("[Llama] ⚠ 进程 PID %s 未能停止或其子进程未能确认全部结束"
                         "(可能以 root 启动), 请手动结束并复核 1234 端口" % pid)
        self._finish_stop(ok=killed)
        # 三态回报(契约 §1.1): API 侧要能把"已停止 / 没停掉"透出去, 不再恒 ok:true 就当停好了。
        return self.status

    def _finish_stop(self, quiet=False, ok=True):
        self.proc = None
        # stop_failed 不是 stopped: 进程还在。前端据此保持 Stop 可点、Start 禁用,
        # 日志与状态标签都要能看出"没停掉"(C# FinishStopLlama 的"仍在运行"同语义)。
        self.status = "stopped" if ok else "stop_failed"
        self._stop_file_tail()   # 接管期挂的 --log-file 尾随随收尾一起断
        self.api.reset_log_machine()
        self.mem_state = {"offloaded": 0, "total_layers": 0, "buffers": {}}
        if not quiet:
            self.hub.log("--- 已停止 ---")
        state.clear_state_for("LlamaPid")


# ================================================================== DSH =====

class DshRunner:
    def __init__(self, hub, schema_holder):
        self.hub = hub
        self.schema = schema_holder
        self.tracker = None
        self.proc = None
        self.status = "stopped"
        self.admin_mode = False
        self.tailer_stop = threading.Event()
        self.verify_stop = threading.Event()
        self.rebuild_stop = threading.Event()
        self.retries_left = 0
        # 与 LlamaRunner 对称: 没有它, `_verify_loop` 的"启动失败自动重试"会在用户点
        # 停止或正在收尾之后再拉一个分离会话的 DSH(孤儿 + 留 stale lock)。C# 里
        # StartDsh 与 StopDshVerifyLoop 同在 UI 线程, 结构上不可能撞车, 所以那边没有
        # 这个标志 —— 多线程的 Linux 侧必须自己挡。
        self.user_stopped = False
        self.last_profile = {}
        self._tailer_fh = None
        self._tail_thread = None
        self._deadline = 0.0
        self._dsh_dir_cache = {"t": 0.0, "v": None}
        # 活体接管(12-03 同语义): 收尾抑制窗 45s / 启动抑制窗 15s, api_health 的
        # retake/adopt 决策在窗口内一律不接 —— 否则停止流程和接管分支抢跑。
        self.takeover_suppress_until = 0.0
        # sudo 预检结论按进程缓存(真机 2026-12-05: 无 TTY 后台服务里 sudo -n 必失败,
        # 每次启动都重复"管理员模式不可用"噪音; 结论不会自己变, 要换请重启启动器)
        self._sudo_preflight_done = False
        self._sudo_preflight_cache = None
        self._sudo_warned = False
        # 启动链改名审计: 同一时刻只跑一份(重试/连点启动不重复扫插件目录)
        self._rename_audit_pending = False
        # boot log 里的令牌横幅是否属于**当前**进程: 只有启动器自己 _spawn 出来的 DSH 才会
        # 把横幅写进 DSH_BOOT_LOG。接管/收编的外部 DSH 不写这个文件, 里面残留的是上一次
        # 启动会话的旧令牌 —— 拿它开浏览器只会撞同一堵墙, 还更迷惑。此标志是 dsh_web_url
        # 取不取令牌的闸门(_spawn 置真, attach/stop 置假)。
        self._boot_log_owns = False

    def dsh_dir_of(self, profile):
        """DSH 目录: 面板字段优先; 没填时按更新器同一套**已知位置**找(60s 缓存)。

        旧写法是 `or "deepseek-harness"` —— 那是个相对目录: 模式判定对着幽灵路径做,
        Popen 的 cwd 也用它, 于是启动报 "[Errno 2] No such file or directory:
        'deepseek-harness'", 与"用户把目录写错了"同形, 而实际只是没填。
        只查已知位置(known_only): 全盘 BFS 最长 SEARCH_DEADLINE=45s, 不能放在
        点"启动"之后的 HTTP 处理线程里。
        """
        d = (profile.get("DshDir") or "").strip().strip('"')
        if d:
            return d
        now = time.time()
        if self._dsh_dir_cache["v"] is not None and now - self._dsh_dir_cache["t"] < 60:
            return self._dsh_dir_cache["v"]
        try:
            import updates
            found = updates.find_dsh_project(known_only=True) or ""
        except Exception:
            found = ""
        self._dsh_dir_cache.update(t=now, v=found)
        return found

    @property
    def running(self):
        if self.tracker is not None:
            return self.tracker.poll() is None
        return self.proc is not None and self.proc.poll() is None

    def dsh_web_url(self):
        """(url, had_token): 交给系统浏览器打开的 DSH web 地址。

        本会话由启动器 spawn、且 boot log 里取到了带令牌的横幅 → 返回带 `?token=` 的 URL
        (dsh 原生 `GET /?token=…` → 303+cookie, 越过"连接到此 Host"登录墙); 否则回退裸 URL。
        令牌**只**经此函数流向 `_open_external`(服务端开浏览器), 绝不进 run.log / API 响应 /
        前端 —— 那三处都会把令牌摊给用户可粘贴、可被历史/缓存留存的地方, 等于泄凭据。"""
        bare = "http://127.0.0.1:%d" % DSH_PORT
        if not self._boot_log_owns:
            return bare, False
        u = parse_dsh_boot_web_url()
        return (u, True) if u else (bare, False)

    @staticmethod
    def lock_path():
        # 与 compat.dsh_home 同一口径: DSH_HOME 可以指向自定义目录(还可能写成相对路径或带 ~)。
        # 这里以前写死 ~/.dsh, 用户设了 DSH_HOME 时面板与启动清理看到的是**另一个**(通常不存在)
        # 的锁文件 —— 真锁既不报也不清, 而兼容审计用的是正确地址, 两边结论互相矛盾。
        raw = os.environ.get("DSH_HOME") or os.path.join(os.path.expanduser("~"), ".dsh")
        return os.path.join(os.path.abspath(os.path.expanduser(raw)),
                            "task-board", "ledger-v2.lock")

    def stale_lock_present(self):
        """只有在**确认 DSH 没在跑**时才叫残留锁。

        探针不可用(ss/lsof 都没装、/proc 读不到)时一律 False: 这里 True 的代价是
        _prepare_then_start 会 os.remove 掉一个活实例正在用的 ledger-v2.lock,
        然后再起一个实例去抢同一本账。宁可少清一次(用户可手工删)。
        """
        if not os.path.exists(self.lock_path()):
            return False
        return procman.dsh_activity(DSH_PORT) is False

    @staticmethod
    def git_head(dsh_dir):
        try:
            out = subprocess.run(["git", "rev-parse", "HEAD"], cwd=dsh_dir,
                                 capture_output=True, text=True, timeout=15).stdout.strip()
            if re.fullmatch(r"[0-9a-f]{40}", out):
                return out
        except Exception:
            pass
        return ""

    def resolve_mode(self, profile):
        if (profile.get("DshMode") or 0) == 1:
            return "npx"
        dsh_dir = self.dsh_dir_of(profile)
        if dsh_dir and os.path.isfile(os.path.join(dsh_dir, "apps", "cli", "lib", "bin.js")) and self.retries_left > 0:
            return "compiled-js"
        return "compiled-tsx"

    def start(self, profile):
        if self.running:
            return False, "Already running"
        self.last_profile = profile
        self.takeover_suppress_until = time.time() + 15.0  # 启动抑制窗: 对账收编别和 spawn 抢跑
        # 每次启动会话截断 boot log: append 模式下旧失败(ERR_MODULE_NOT_FOUND 等)
        # 会毒化后续所有尝试的快速失败判定
        try:
            open(DSH_BOOT_LOG, "wb").close()
        except OSError:
            pass
        existing = procman.find_process_by_port(DSH_PORT)
        if existing:
            # 端口上有进程 ≠ 那是 DSH: 无身份校验就接管, 用户自己跑在 3080 的服务会被标成
            # "接管运行中", 点"停止"即被 kill_process_tree 杀掉整棵树(Windows 侧同一族缺陷)。
            ok, why = procman.dsh_identity(existing, self.dsh_dir_of(profile), DSH_PORT)
            if not ok:
                hint = ("不会接管、也不会停止它: 请自行结束该进程, 或改用其它 DSH 端口。"
                        if procman.read_cmdline(existing) else
                        "读不到 cmdline 通常说明该 DSH 由别的用户(或 root)启动: 请用同一用户运行启动器; "
                        "如果那确实是个无关进程, 请自行结束它或改用其它 DSH 端口。")
                return False, ("端口 %d 已被 PID %d 占用, 但未确认它是 DSH(%s)。\n%s"
                               % (DSH_PORT, existing, why, hint))
            self.attach(existing, "检测到端口 %d 已有 DSH 在运行,直接接管(%s)" % (DSH_PORT, why))
            return True, None
        self.retries_left = 2
        return self._prepare_then_start(profile)

    def _prepare_then_start(self, profile):
        if self.stale_lock_present():
            try:
                os.remove(self.lock_path())
                self.hub.log("[DSH] 已清理残留锁: " + self.lock_path())
            except OSError as ex:
                self.hub.error_ex(ex, "清理残留锁失败")
        dsh_dir = self.dsh_dir_of(profile)
        mode = self.resolve_mode(profile)
        if mode != "npx" and dsh_dir:
            head = self.git_head(dsh_dir)
            bs = state.load_build_state()
            if head and bs.get("head") and bs["head"] != head:
                return {"need_rebuild": True, "head": head, "old_head": bs["head"],
                        "message": ("DSH 仓库已升级(%s → %s),旧编译产物大概率报错。\n"
                                    "需要全量重建:pnpm clean / build:lib / build:web。\n\n"
                                    "是 = 现在自动重建后启动\n否 = 跳过重建直接启动(可能报旧产物错误)" % (bs["head"][:8], head[:8]))}
            if head and not bs.get("head"):
                state.save_build_state(head)
        self._audit_renames_async(dsh_dir)   # 异步, 不阻塞启动(见方法注释)
        return self._start_inner(profile)

    def _audit_renames_async(self, dsh_dir):
        """启动链尾的轻量改名审计(异步): 上游升级把包改名后, 受影响 preset 的每次
        新建会话都被拒(never started → agent-preset/invalid), 直到有人点修复 ——
        这里把它变成"启动即发现、阻断级自动重放"。只读扫描 + 守恒闸保护的写盘,
        与手动「检查/修复」共用同一份规则与修复代码(compat.repair_preset_renames)。
        """
        if not dsh_dir or not os.path.isdir(dsh_dir):
            return
        if self._rename_audit_pending:
            return
        self._rename_audit_pending = True

        def work():
            try:
                import compat as _compat      # 延迟导入: core 的导入序有约束(见 lineage.py)
                n_block, n_files = _compat.repair_preset_renames(dsh_dir, self.hub.log)
                if n_block:
                    self.hub.log("[兼容] 启动改名检查: %d 处阻断级旧名引用, 已重放修复 %d 个文件"
                                 "(守恒校验不过的文件不会写盘, 详见上方日志)" % (n_block, n_files))
            except Exception as ex:
                self.hub.log("[兼容] ⚠ 启动改名检查失败(%s: %s)" % (type(ex).__name__, ex))
            finally:
                self._rename_audit_pending = False

        threading.Thread(target=work, daemon=True).start()

    def _sudo_preflight(self):
        """管理员模式预检: 返回 None = 可无人值守提权, 否则返回不可用的原因。

        不预检的后果: `sudo -n` **立刻**退出(报错只落在 DSH boot log 里), 而 _spawn 只
        判断 Popen 是否成功 → 白等 30s 超时 + 自动重试再一次, 用户只看到
        "DSH failed (启动超时)"。两类真实原因:
          - NoNewPrivs: 启动器进程继承了内核 NNP 位(从受限会话/沙箱里拉起的后台服务),
            该位禁止任何 exec 获得新权限 → sudo 永久失效
          - 需要密码: 无人值守服务无法交互输密码

        结论按进程缓存(真机 2026-12-05): 无 TTY 的后台服务里 `sudo -n` 必失败, 结论
        不会自己变; 每次启动都重跑并重报"管理员模式不可用"只是噪音。要换结论
        (配了 NOPASSWD 等)请重启启动器。
        """
        if self._sudo_preflight_done:
            return self._sudo_preflight_cache
        why = self._sudo_preflight_probe()
        self._sudo_preflight_done = True
        self._sudo_preflight_cache = why
        return why

    def _sudo_preflight_probe(self):
        if not procman.which("sudo"):
            return "环境里没有 sudo"
        try:
            r = subprocess.run(["sudo", "-n", "true"], stdout=subprocess.DEVNULL,
                               stderr=subprocess.PIPE, timeout=8)
        except Exception as ex:
            return "sudo 预检异常: %s" % ex
        if r.returncode == 0:
            return None
        lines = (r.stderr or b"").decode("utf-8", "replace").strip().splitlines()
        reason = lines[0] if lines else ("sudo -n 退出码 %d" % r.returncode)
        low = reason.lower()
        if "no new privileges" in low:
            reason += " —— 启动器进程带 NoNewPrivs 位(常见于从受限会话/沙箱里拉起的后台服务)," \
                      "请从应用菜单/桌面图标重新启动启动器"
        elif "password" in low:
            reason += " —— 后台服务无法交互输密码; 确需提权请在 sudoers 为该用户配置 NOPASSWD"
        return reason

    def _start_inner(self, profile):
        mode = self.resolve_mode(profile)
        dsh_dir = self.dsh_dir_of(profile)
        if mode != "npx" and (not dsh_dir or not os.path.isdir(dsh_dir)):
            # 旧写法把空目录兜底成相对路径 "deepseek-harness", Popen 的 cwd 用它 ⇒
            # 报 "[Errno 2] No such file or directory: 'deepseek-harness'", 与"目录写错了"
            # 同形; 真实情况只是没填(或 DSH 不在已知位置)。这里直接说明缺什么。
            self.hub.log("[DSH] ⚠ 未指定 DSH 目录(或目录不存在) —— 已在常见位置查找无果: "
                         "~/.local/share/deepseek-harness、~/deepseek-harness、~/code/deepseek-harness、"
                         "/opt/deepseek-harness。请在「DSH 目录」里选择 DSH 项目目录, "
                         "或改用 npx 模式启动")
            self.status = "failed"
            return False, "未指定有效的 DSH 目录(请在「DSH 目录」中选择, 或切换 npx 模式)"
        self.proc = None
        self.tracker = None
        self.status = "starting"
        self.user_stopped = False
        self.verify_stop.clear()
        self._deadline = time.time() + 30.0

        # 不拼 bash -c 脚本:目录走 Popen 的 cwd,命令走 argv 列表——
        # DshDir 是 webui 可编辑字段,拼进 shell 等于命令注入。
        # --no-open: 不由 DSH 自动弹系统浏览器; host 就绪后面板自动开一次
        # (main._health_loop 消费 _dsh_auto_open_pending, 与 Windows TryAutoOpenWeb 同语义)。
        inner = {"compiled-js": ["node", "apps/cli/lib/bin.js", "web", "--no-open"],
                 "compiled-tsx": ["pnpm", "dsh", "web", "--no-open"],
                 "npx": ["npx", "--yes", "@deepseek-ai/dsh", "web", "--no-open"]}[mode]
        # 把命令解析成绝对路径再 exec: 启动器自己的 PATH 可能不含 ~/.local/bin(GNOME 自启、
        # systemd-user、sudo 的 PATH 都不含), 而一键安装正是把 node/pnpm 装在那里。
        # 不解析的话 execvp 报"找不到命令", 面板上却与"没装"同形, 用户看不出装了却没用上。
        _head = _abs_exe(inner[0])
        if not _head:
            self.hub.log("[DSH] ⚠ 找不到可执行文件 %s(PATH 与 ~/.local/bin 都没有) —— 请先在"
                         "「📂 运行环境」里安装 Node/pnpm, 或把 ~/.local/bin 加进启动器的 PATH"
                         % inner[0])
            self.status = "failed"
            return False, "缺少可执行文件 %s" % inner[0]
        inner = [_head] + inner[1:]
        want_admin = bool(profile.get("DshAdminMode"))
        demoted = False
        if want_admin:
            why = self._sudo_preflight()
            if why:
                # 与 Windows 不同: 那边提权是读游戏内存的硬需求(失败必须停), Linux 下
                # DSH 装在用户目录, root 并非必需 → 降级普通启动并显式告知原因
                if not self._sudo_warned:      # 同因噪音只报一次(预检结论已缓存, 见上)
                    self.hub.log("[DSH] ⚠ 管理员模式不可用: %s" % why)
                    self._sudo_warned = True
                self.hub.log("[DSH] 本次自动按普通启动(Linux 下 DSH 不需要 root);"
                             "确需提权请给该用户配 sudoers NOPASSWD, 或取消勾选“管理员模式”")
                want_admin, demoted = False, True
        if want_admin:
            # 提权启动要显式带环境与绝对路径: sudo 的 env_reset 会把 HOME 变成 /root
            # (DSH 会在 /root/.local/share 下另建一套数据), 而 secure_path 里没有
            # ~/.local/share/pnpm → `sudo pnpm` 直接 command not found。
            binx = _head          # 用上面 _abs_exe 的结果; which() 不认 ~/.local/bin 之外命中的那份
            argv = (["sudo", "-n", "env",
                     "HOME=" + os.path.expanduser("~"),
                     "PATH=" + (os.environ.get("PATH") or "")]
                    + [binx] + inner[1:])
            self.hub.log("--- 正在启动 DSH (%s · sudo 提权) ---" % mode)
            if not self._spawn(argv, detached=True, cwd=dsh_dir or None):
                self.hub.log("[DSH] sudo 提权启动失败")
                self.status = "failed"
                state.clear_state_for("DshPid")
                return False, "sudo 启动失败"
            self.admin_mode = True
        else:
            self.admin_mode = False
            if mode == "compiled-js":
                argv = ["node", "apps/cli/lib/bin.js", "web", "--no-open"]
            elif mode == "compiled-tsx":
                if os.path.isfile(os.path.join(dsh_dir, "apps", "cli", "lib", "bin.js")):
                    self.hub.log("--- 编译版启动失败,本次回退到 pnpm dsh web ---")
                argv = ["pnpm", "dsh", "web", "--no-open"]
            else:
                argv = ["npx", "--yes", "@deepseek-ai/dsh", "web", "--no-open"]
            self.hub.log("--- 正在启动 DSH (%s · 分离模式%s) ---"
                         % (mode, " · 管理员模式已降级" if demoted else ""))
            if not self._spawn(argv, detached=True, cwd=dsh_dir or None):
                self.status = "failed"
                return False, "启动失败"
        self._start_tailer()
        threading.Thread(target=self._verify_loop, daemon=True).start()
        return True, None

    def _spawn(self, argv, detached=True, cwd=None):
        try:
            fh = open(DSH_BOOT_LOG, "ab")
            # 折叠掉的非日志行只进了这个文件; 汇总行要能把用户指到全文所在
            self.hub.dsh_boot_log = DSH_BOOT_LOG
            kwargs = {}
            if detached:
                kwargs["start_new_session"] = True
            if cwd:
                kwargs["cwd"] = cwd
            self.proc = subprocess.Popen(argv, stdout=fh, stderr=subprocess.STDOUT,
                                         stdin=subprocess.DEVNULL, **kwargs)
            self._tailer_fh = fh
            self._boot_log_owns = True   # 这个 DSH 的横幅会写进本文件 → 令牌可取(见 dsh_web_url)
            return True
        except Exception as ex:
            self.hub.error_ex(ex, "DSH 启动失败")
            return False

    def _start_tailer(self, start_at_end=False):
        # 已有尾随先停: 双尾随会把每行日志打两遍。join 等旧线程真正退出再 clear ——
        # 否则旧线程正睡在 _tail_loop 尾部的 tailer_stop.wait(0.4) 里, clear 后醒来
        # is_set() 已为 False → 继续循环, 与新线程双尾随(启动失败自动重试的必经路径)。
        self._stop_tailer()
        old = self._tail_thread
        if old is not None:
            old.join(timeout=1.5)    # 循环周期 0.4s, 1.5s 足够退出
        self.tailer_stop.clear()
        self._tail_thread = threading.Thread(target=self._tail_loop, args=(start_at_end,), daemon=True)
        self._tail_thread.start()

    def _ensure_tailer_alive(self):
        """接管续接兜底: 尾随若已停 → 从文件尾挂回(不重放历史, 与 Windows
        StartDshLogTailer(startAtEnd) 同语义 —— 接缝行已标出边界, 重放历史只会把
        旧日志整段刷进面板)。DSH 自主重启的新进程若与旧进程共用同一份重定向日志
        (继承 fd 的形态), 正在跑的尾随本来就续接, 这里只兜「尾随线程已死」的那一半。
        """
        if self._tail_thread is not None and self._tail_thread.is_alive() and not self.tailer_stop.is_set():
            return
        self._start_tailer(start_at_end=True)

    def _stop_tailer(self):
        self.tailer_stop.set()
        if self._tailer_fh:
            try:
                self._tailer_fh.close()
            except OSError:
                pass
            self._tailer_fh = None

    def _tail_loop(self, start_at_end=False):
        # start_at_end(接管续接): 从当前文件尾起只看增量。文件路径按 uid 稳定
        # (私有 tmp 命名空间), 启动器重启后的接管也由此续上同一份 boot 日志。
        pos = 0
        try:
            if os.path.exists(DSH_BOOT_LOG):
                pos = os.path.getsize(DSH_BOOT_LOG)
            else:
                open(DSH_BOOT_LOG, "wb").close()
        except OSError:
            pass
        while not self.tailer_stop.is_set():
            try:
                if os.path.exists(DSH_BOOT_LOG):
                    size = os.path.getsize(DSH_BOOT_LOG)
                    if size < pos:
                        pos = 0
                    if size > pos:
                        with open(DSH_BOOT_LOG, "r", encoding="utf-8", errors="replace") as f:
                            f.seek(pos)
                            chunk = f.read()
                            pos = f.tell()   # 必须在 with 内(同 _file_tail_loop): 关闭后 tell() 抛 ValueError, 尾随线程会当场死掉
                        for ln in chunk.splitlines():
                            if ln.strip():
                                self.hub.log("[dsh] " + ln)
            except OSError:
                pass
            self.tailer_stop.wait(0.4)

    def _verify_loop(self):
        while not self.verify_stop.is_set():
            pid = procman.find_process_by_port(DSH_PORT)
            fast_fail = False
            if not pid and os.path.exists(DSH_BOOT_LOG):
                try:
                    with open(DSH_BOOT_LOG, "r", encoding="utf-8", errors="replace") as f:
                        txt = f.read()
                    if "ERR_MODULE_NOT_FOUND" in txt or "Command failed with exit code" in txt:
                        fast_fail = True
                except OSError:
                    pass
            if pid:
                self.verify_stop.set()
                self.tracker = procman.ProcessTracker(pid)
                self.status = "running_admin" if self.admin_mode else "running"
                state.update_state(DshPid=pid, DshDir=self.last_profile.get("DshDir", ""))
                self.hub.log("DSH real PID:%d" % pid)
                return
            if fast_fail or time.time() >= self._deadline:
                self.verify_stop.set()
                if self.user_stopped:
                    # 用户已经要"停"(或正在收尾): 既不该再自动重试, 也不该把状态
                    # 落成 failed —— 那会让面板从"已停止"又跳成"失败"。
                    self.hub.log("--- DSH 未启动成功, 但已按用户请求停止, 不再自动重试 ---")
                    self.status = "stopped"
                    state.clear_state_for("DshPid")
                    return
                self.hub.log("DSH failed (%s)" % ("启动日志报错" if fast_fail else "启动超时"))
                if self.retries_left > 0:
                    self.retries_left -= 1
                    self.hub.log("--- DSH 启动失败,自动重试(剩余 %d 次)---" % self.retries_left)
                    self._start_inner(self.last_profile)
                else:
                    self.status = "failed"
                    state.clear_state_for("DshPid")
                return
            self.verify_stop.wait(2.0)

    def attach(self, pid, log_prefix, save_state=True):
        """接管/收编的统一落账: 换 tracker、写接缝行、尾随从文件尾挂回。

        接缝行(── … ──)同时是面板日志的分界: BootId 不变时 agent 客户端的日志游标
        自然续接(与 Windows FinishDshRetake 同语义)。
        """
        self.tracker = procman.ProcessTracker(pid)
        self.status = "running"
        # 接管的不是启动器 spawn 的进程: 它的横幅不会写进 DSH_BOOT_LOG, 文件里残留的是上一次
        # 启动会话的旧令牌。置假, 让 dsh_web_url 回退裸 URL(宁可撞墙也不拿错令牌误导用户)。
        self._boot_log_owns = False
        self.hub.log("%s (PID %d)" % (log_prefix, pid))
        self.hub.log("── DSH 接管 pid=%d(%s): 控制续接 ──" % (pid, log_prefix))
        self._ensure_tailer_alive()
        if save_state:
            state.update_state(DshPid=pid)

    def retake_live(self, old_pid, new_pid):
        """DSH 自主重启的活体重接落账(12-03 同语义): 换 tracker、存状态、写接缝。

        BootId 不变 → agent 客户端的日志游标自然续接; 新旧进程共用同一份重定向
        日志文件时, 尾随也自然续接(见 _ensure_tailer_alive)。"""
        if self.tracker is None or self.tracker.pid != old_pid or not self.running:
            return  # 状态已变(停止/又换人), 本次结论作废
        self.tracker = procman.ProcessTracker(new_pid)
        state.update_state(DshPid=new_pid, DshDir=self.last_profile.get("DshDir", ""))
        self.hub.log("[接管] DSH 已自主重启 %d→%d, 进程控制续接" % (old_pid, new_pid))
        self.hub.log("── DSH 进程已更替 %d→%d(活体接管) ──" % (old_pid, new_pid))
        self._ensure_tailer_alive()

    def adopt_external(self, pid, why):
        """面板没账时的外部 DSH 收编(外部入口拉起的新实例; 与启动时接管同口径)。"""
        self.attach(pid, "[接管] 检测到外部启动的 DSH(%s)" % why, save_state=True)

    def stop(self):
        # 收尾抑制窗(45s, 与 Windows 同值): 窗口内健康对账的 retake/adopt 决策一律不接 ——
        # "停止"还在收尾时把端口上的进程(甚至刚没杀掉的那个)接回来, 就是互相踩。
        self.takeover_suppress_until = time.time() + 45.0
        self.verify_stop.set()
        self._stop_tailer()
        self._boot_log_owns = False   # 进程要没了: 别再拿这条横幅的令牌去开浏览器
        # PID 复用防线: tracker 带 StartTime, poll() 非 None 就说明这个 PID 已经不是
        # 我们记下的那一个(接管来的 DSH 退出后 PID 被复用是真实发生过的场景)。以前
        # 直接拿 tracker.pid 送进 kill_process_tree → 给无辜进程发 SIGTERM 再 SIGKILL
        # 整树。C# 侧的 HasDsh() + ProcessTracker.VerifyStartTime 就是防这个。
        if self.tracker is not None and self.tracker.poll() is not None:
            self.hub.log("[DSH] 记录的进程 PID %d 已不是当时那个进程(PID 被复用), 不动它"
                         % self.tracker.pid)
            self.tracker = None
        if self.proc is not None and self.proc.poll() is not None:
            self.proc = None
        # 先立标志: _verify_loop 的自动重试/失败落账都要看到"用户要的是停"
        self.user_stopped = True
        pid = self.tracker.pid if self.tracker else (self.proc.pid if self.proc else None)
        if pid:
            self.hub.log("--- 正在停止 DSH ---")
            procman.kill_process_tree(pid)
            if procman.alive(pid):
                if procman.which("sudo"):
                    try:
                        # 只杀根 PID 会把 root 属主的 pnpm/node 子进程留在原地
                        # (C# 用的是 taskkill /F /T, 整树)
                        try:
                            targets = procman.child_pids(pid)
                        except Exception:
                            targets = None
                        tree_known = targets is not None
                        if targets is None:
                            # /proc 的 children 只对同 uid 可读: root 属主的树枚举不出来,
                            # 这里只能保证打到根 PID, 文案就不许再报"含 N 个子进程"
                            targets = []
                        if pid not in targets:
                            targets.append(pid)
                        r = subprocess.run(["sudo", "-n", "kill", "-9"]
                                           + [str(p) for p in targets],
                                           capture_output=True, text=True,
                                           encoding="utf-8", errors="replace", timeout=15)
                        time.sleep(0.6)
                        if not procman.alive(pid):
                            self.hub.log("--- 提权 DSH 进程普通停止无效, 已用 sudo kill 停止(%s) ---"
                                         % (("含 %d 个子进程" % max(0, len(targets) - 1)) if tree_known
                                            else "但未能枚举其子进程(属主不是本人), 请复核 3080 是否真已释放"))
                        elif r.returncode == 0:
                            self.hub.log("[DSH] ⚠ 已下发 sudo kill 但进程 PID %d 仍在, 请手动结束" % pid)
                        else:
                            # 以前 Popen 不查返回码, sudo 要密码/无 NOPASSWD 时也报"已下发"
                            _why = ((r.stderr or r.stdout or "").strip() or "无权限")[:120]
                            _own = procman.owner_uid(pid)
                            if _own is not None and _own == os.getuid():
                                # 属主是本人: 普通停止不可能杀不掉(除非 D 状态), 真因是
                                # sudo 提权不可用 —— 不能再误导用户去 sudo kill 自己的进程
                                self.hub.log("[DSH] ⚠ 进程 PID %d 属主是本人但普通停止未生效, "
                                             "且 sudo 提权不可用(%s); 请复核进程是否仍在" % (pid, _why))
                            else:
                                self.hub.log("[DSH] ⚠ 进程 PID %d 属主不是本人且提权失败(%s), 请手动 sudo kill"
                                             % (pid, _why))
                    except OSError as ex:
                        self.hub.log("[DSH] 无法停止进程 PID %d,请手动结束: %s" % (pid, ex))
                else:
                    self.hub.log("[DSH] 进程 PID %d 仍存活,请手动结束" % pid)
        self.tracker = None
        self.proc = None
        # 同上: 复核过还在的进程不能落成"已停止"(面板会把 Start 点亮, 再点就是撞端口)
        self.status = "stopped"
        if pid and procman.alive(pid):
            self.status = "stop_failed"
        if pid:                         # 从没运行过就别报告"已停止"
            self.hub.log("--- 已停止 DSH ---" if self.status == "stopped"
                         else "[DSH] ⚠ 停止未成功, 进程仍在(PID %d), 状态记为停止失败" % pid)
        state.clear_state_for("DshPid")
        # 三态回报(契约 §1.1): 与 Llama.stop() 同族, 把 stopped / stop_failed 透给 API 层。
        return self.status

    @staticmethod
    def _rebuild_script(dsh_dir, pnpm_exe, node_exe):
        """重建三步的脚本文本。

        pnpm/node 必须用**绝对路径**: 这份脚本由启动器服务的 env 跑, 而 GNOME 自启/
        systemd-user 拉起的服务 PATH 常常不含 ~/.local/bin —— 一键安装恰好把 pnpm 装在
        那里, 于是"重建"永远以 "pnpm: command not found"(EXITCODE:1)收场, 看着像 DSH
        构建坏了。
        """
        return "\n".join([
            "#!/usr/bin/env bash",
            "cd %s || exit 1" % shlex.quote(dsh_dir),
            "echo \"=== 1/3 pnpm clean ===\"",
            "%s clean" % shlex.quote(pnpm_exe),
            "if [ $? -ne 0 ]; then echo EXITCODE:1; exit 1; fi",
            "echo \"=== 2/3 pnpm build:lib ===\"",
            "%s build:lib" % shlex.quote(pnpm_exe),
            "if [ $? -ne 0 ]; then echo EXITCODE:1; exit 1; fi",
            "echo \"=== 3/3 vite build ===\"",
            "cd apps/web && %s node_modules/vite/bin/vite.js build" % shlex.quote(node_exe),
            "if [ $? -ne 0 ]; then echo EXITCODE:1; exit 1; fi",
            "echo EXITCODE:0",
        ]) + "\n"

    def rebuild(self, profile, on_done=None):
        dsh_dir = (profile.get("DshDir") or "").strip().strip('"')
        if not dsh_dir or not os.path.isdir(os.path.join(dsh_dir, "apps", "cli")):
            return False, "无效的 DSH 目录(缺少 apps/cli): %s" % dsh_dir
        # 重建前置闸(2026-12-09 Windows 侧事件汇报同步, e33774f 同形): 工作区有未解决
        # 合并冲突时 pnpm 必踩冲突标记(package.json JSON 解析失败 → 重建失败)。
        # 更新链的 pop 冲突已在 updates.dsh_pull 层拦截, 本闸覆盖手动重建/Agent API/
        # 外部 git 操作留下的现场——两个重建路由都汇到这里, 单点即可。
        # 闸自身异常(git 环境坏、或自测替身把 subprocess 打桩)时不拦截重建(fail-open):
        # 最坏回到旧行为——pnpm 踩标记响亮报错, 好过让闸变成 rebuild 里的新崩溃点。
        try:
            guard = updates.dsh_rebuild_guard(dsh_dir)
        except Exception as ex:
            guard = ""
            # 留痕(OCR Low-1): 闸是因事故而生的安全闸, 若因环境异常持续失效必须有
            # 排查记录——静默放行等于闸悄悄没了(本项目收尾文化: 不静默说谎)。
            self.hub.log("[重建] 前置闸检查异常, 按放行处理: %s: %s" % (type(ex).__name__, ex))
        if guard:
            return False, guard
        head = self.git_head(dsh_dir)
        if not head:
            return False, "无法读取 git HEAD(不是有效的 git 仓库)"
        if self.running:
            self.stop()
            for _ in range(10):
                if not self.running:
                    break
                time.sleep(2)
            if self.running:
                return False, "DSH 仍在运行,中止重建"
        pnpm_exe = _abs_exe("pnpm")
        node_exe = _abs_exe("node")
        if not pnpm_exe or not node_exe:
            missing = "pnpm" if not pnpm_exe else "node"
            return False, ("找不到可执行文件 %s(PATH 与 ~/.local/bin 都没有) —— 请先在"
                           "「Node 环境」一键安装, 或手工执行重建三步" % missing)
        script = self._rebuild_script(dsh_dir, pnpm_exe, node_exe)
        with open(DSH_REBUILD_SCRIPT, "w", encoding="utf-8") as f:
            f.write(script)
        try:
            os.chmod(DSH_REBUILD_SCRIPT, 0o755)
            open(DSH_REBUILD_LOG, "wb").close()
            subprocess.Popen(["bash", DSH_REBUILD_SCRIPT], stdout=open(DSH_REBUILD_LOG, "ab"),
                             stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
                             start_new_session=True)
        except Exception as ex:
            return False, "重建启动失败: %s" % ex
        self.status = "rebuilding"
        self.hub.log("--- DSH 全量重建已启动(clean → build:lib → vite build)---")
        threading.Thread(target=self._poll_rebuild, args=(head, on_done), daemon=True).start()
        return True, None

    def _poll_rebuild(self, head, on_done):
        deadline = time.time() + 30 * 60
        # 以前每 2s **重读整份日志**, 且只放行 "===" / "EXITCODE" 开头的行。
        # 结果真机表现: "=== 1/3 ===" 之后整整 6 分钟屏幕上一个字都不动(pnpm build:lib
        # 那几千行输出全被丢掉), 用户以为重建卡死 —— "检查进度感觉不正常"正是这个。
        # 现在按字节偏移增量读: 步骤标记即时上报, 错误行放行(封顶防刷屏),
        # 另外每 20s 打一条心跳(当前步骤/已耗时/新增输出行数/最近一行), 让"在干活"可见。
        pos = 0
        prev_tail = ""   # 上一块尾部: 跨读边界被切断的 "EXITCODE:0" 也要认出来
        step = "1/3 pnpm clean"
        new_lines = 0
        quiet_secs = 0
        last_out = ""
        err_shown = 0
        t0 = time.time()
        beat = 0.0
        while time.time() < deadline and not self.rebuild_stop.is_set():
            time.sleep(2)
            try:
                with open(DSH_REBUILD_LOG, "r", encoding="utf-8", errors="replace") as f:
                    f.seek(pos)
                    txt = f.read()
                    pos = f.tell()
            except OSError:
                continue
            for ln in txt.splitlines():
                s = ln.strip()
                if not s:
                    continue
                new_lines += 1
                if s.startswith("===") or s.startswith("EXITCODE"):
                    step = s.strip("= ").strip() or step
                    self.hub.log("[dsh-rebuild] " + s)
                elif re.search(r"(^|\s)(ERR_|npm ERR|error[:\s]|Error:|FAILED)", s) and err_shown < 20:
                    err_shown += 1
                    self.hub.log("[dsh-rebuild] ⚠ " + s[:200])
                else:
                    last_out = s[-160:]
            if not txt:
                quiet_secs += 2
            else:
                quiet_secs = 0
            if time.time() - beat >= REBUILD_BEAT:
                beat = time.time()
                self.hub.log("[dsh-rebuild] 进度: %s | 已 %d 分 %d 秒 | 新增输出 %d 行%s%s" % (
                    step, int(time.time() - t0) // 60, int(time.time() - t0) % 60, new_lines,
                    (" | 最近: " + last_out) if last_out else "",
                    (" | ⚠ 已 %d 秒无新输出" % quiet_secs) if quiet_secs >= 60 else ""))
            if "EXITCODE:0" in prev_tail + txt:
                state.save_build_state(head)
                self.hub.log("--- DSH 重建完成 ---")
                self.status = "stopped"
                if on_done:
                    on_done(True)
                return
            if "EXITCODE:1" in prev_tail + txt:
                self.hub.log("--- DSH 重建失败,请查看日志: %s ---" % DSH_REBUILD_LOG)
                self.status = "stopped"
                if on_done:
                    on_done(False)
                return
            prev_tail = txt[-64:]
        self.hub.log("--- DSH 重建超时(30 分钟)---")
        self.status = "stopped"
        if on_done:
            on_done(False)

    def rebuild_running(self):
        return self.status == "rebuilding"


# ============================================================ 监控/熔断 =====

class Monitor:
    """性能采集线程: GPU/系统 + LlamaApiMonitor 轮询 + 60 点历史序列 + 显存熔断。

    采样节奏(CS 语义): llama 运行中或监测页可见 → 3s;否则 30s。
    """

    def __init__(self, hub, llama: LlamaRunner, dsh: DshRunner):
        self.hub = hub
        self.llama = llama
        self.dsh = dsh
        self.active_profile = {}
        self.breaker_triggered = False
        self.monitor_visible = False
        self.monitor_seen_at = 0.0      # 最近一次"页面可见"打点的时刻(见 _watched)
        # 轻量化模式(QQ/微信式最小化到托盘): 大幅降低采样频率, 无服务存活时不做任何
        # 子进程采样——llama/dsh 都没跑时后台几乎零占用
        self.lightweight = False
        self.snapshot = {}
        self._perf_last, self._perf_reps = "", 0
        self.h = {k: llapimon.Hist() for k in
                  ("tps", "pf", "ctx", "mtp", "gpu_util", "gpu_mem", "gpu_temp", "gpu_power",
                   "cpu", "ram", "net_rx", "net_tx")}

    def clear_llama_hists(self):
        for k in ("tps", "pf", "ctx", "mtp"):
            self.h[k].clear()

    def _active_slot(self):
        for s in self.llama.api.slots:
            if s.get("processing"):
                return s
        return None

    def _watched(self):
        """"有人正在看监控页"必须有时效: 页面每 3s 打一次 visible 点, 只有最近的点在 8s 内
        才算。这个标志以前是粘滞的 —— 窗口直接关掉(卸载时的 fetch 不可靠)、页签崩掉, 它
        就永远停在 True, 于是 30s 的空转档永远进不去, 轻量化也形同被废掉。"""
        return bool(self.monitor_visible) and (time.time() - self.monitor_seen_at <= 8.0)

    def _sleep_until_next(self, interval):
        """长休眠每 ≤5s 醒一次复查档位: 空转/轻量化那 30~60s 里用户打开监控页, 不能等上一拍
        睡完才开始刷新(实测打开后 34s 仍不刷新)。醒来不采样, 只复查"有没有人开始看页"。"""
        end = time.time() + interval
        while True:
            left = end - time.time()
            if left <= 0:
                return
            time.sleep(min(left, 5.0))
            if self._watched():
                return

    def _cadence(self, llama_alive, api_online, dsh_alive):
        """本拍走哪条采样路("light"=轻量化驻留 / "full"=正常), 以及下一拍间隔。

        有人在看页时既不降频也不跳过采样: 以前 lightweight 一开就无条件走低频分支、把
        visible 完全忽略, 实测 sample_system 一次都不跑 ⇒ 浏览器直接打开面板, 或窗口那次
        "关轻量化"没成功(服务重启换 token 被 401)时, 图表和 CPU/磁盘/网络整片永远停在旧帧,
        却没有任何过期标记。
        """
        if self.lightweight and not self._watched():
            return "light", (30.0 if (llama_alive or api_online or dsh_alive) else 60.0)
        return "full", (3.0 if (llama_alive or api_online or self._watched()) else 30.0)

    def loop(self):
        while True:
            # interval 必须先给兜底值: 首拍在赋值**之前**抛异常(读 /proc、端口探测抖动),
            # 末尾的 _sleep_until_next(interval) 就会抛 UnboundLocalError, 线程从此退出 ——
            # 监控页停在最后一帧、显存熔断(判定就跑在本循环里)静默失效, 且看不出来。
            interval = 3.0
            try:
                # 存活判定(CS IsLlamaRunning 语义): 进程对象 或 端口属主 或 API 在线
                llama_alive = self.llama.running
                api_online = self.llama.api.online
                dsh_alive = self.dsh.running
                if not llama_alive and not api_online:
                    port = self.llama.get_port()
                    if port and procman.find_process_by_port(port, name_filter=("llama-server",)):
                        llama_alive = True
                if not llama_alive:
                    self.breaker_triggered = False
                mode, interval = self._cadence(llama_alive, api_online, dsh_alive)
                if mode == "light":
                    # 轻量化驻留: 有服务存活 → 30s(保熔断/接管安全); 无服务 → 60s 纯休眠,
                    # 不做任何子进程采样(nvidia-smi/ss/statvfs 全部跳过)
                    busy = llama_alive or api_online or dsh_alive
                    if busy:
                        if llama_alive or api_online:
                            self.llama.api.poll_fast()
                            self.llama.api.poll_slow_if_needed()
                        gpus = monitor.query_gpus()
                        sysi = monitor.sample_system()
                        vt_sum, vu_sum = self._vram_sums(gpus)
                        brk = self.active_profile or {}
                        if (brk.get("VramBreakerEnabled") and llama_alive and vt_sum > 0
                                and not self.breaker_triggered):
                            val = brk.get("VramBreakerValue", 90.0)
                            hit = ((brk.get("VramBreakerType", 0) == 0 and vu_sum / vt_sum * 100.0 >= val)
                                   or (brk.get("VramBreakerType", 0) == 1 and vu_sum / GIB >= val))
                            if hit:
                                self.breaker_triggered = True
                                self.hub.log("[熔断] 显存使用超限,自动停止 Llama 服务")
                                self.llama.stop()
                        gen, prompt, _src = self._collect_speeds()
                        self.snapshot = self._build_snapshot(gpus, sysi, gen, prompt,
                            "api", -1, 0, vt_sum, vu_sum)
                    else:
                        self.snapshot.update({"lightweight": True,
                                              "llama_status": self.llama.status,
                                              "dsh_status": self.dsh.status})
                    self._sleep_until_next(interval)
                    continue
                if llama_alive or api_online or self._watched():
                    self.llama.api.poll_fast()
                    self.llama.api.poll_slow_if_needed()
                gpus, sysi, (gen, prompt, src) = self._sample_all()
                self.h["tps"].push(gen if gen > 0 else None)
                self.h["pf"].push(prompt if prompt > 0 else None)
                ctx_used, ctx_total = self.llama.api.ctx_view()
                self.h["ctx"].push(ctx_used if ctx_used >= 0 else None)
                acc = self.llama.api.mtp_acceptance
                self.h["mtp"].push(acc * 100.0 if acc is not None else None)  # b3d3527: 历史按百分数
                utils = [c["util"] for c in gpus if c.get("util") is not None]
                vus = [c.get("vram_used") for c in gpus if c.get("vram_used") is not None]
                vts = [c.get("vram_total") for c in gpus if c.get("vram_total") is not None]
                temps = [c.get("temp") for c in gpus if c.get("temp") is not None]
                pws = [c.get("power_w") for c in gpus if c.get("power_w") is not None]
                self.h["gpu_util"].push(round(sum(utils) / len(utils), 1) if utils else None)
                self.h["gpu_mem"].push(round(sum(vus) / GIB, 2) if vus else None)
                self.h["gpu_temp"].push(max(temps) if temps else None)
                self.h["gpu_power"].push(round(sum(pws), 1) if pws else None)
                self.h["cpu"].push(sysi.get("cpu"))
                self.h["ram"].push(round((sysi.get("mem_used") or 0) / GIB, 2))
                nets = sysi.get("net") or {}
                rx = round(sum(v[0] for v in nets.values()), 2) if nets else None
                tx = round(sum(v[1] for v in nets.values()), 2) if nets else None
                self.h["net_rx"].push(rx)
                self.h["net_tx"].push(tx)
                # 显存熔断: 百分比=各卡 used 和/total 和;GB 模式=used 和
                brk = self.active_profile or {}
                vt_sum = sum(vts) if vts else 0.0
                vu_sum = sum(vus) if vus else 0.0
                if (brk.get("VramBreakerEnabled") and llama_alive and vt_sum > 0
                        and not self.breaker_triggered):
                    val = brk.get("VramBreakerValue", 90.0)
                    hit = ((brk.get("VramBreakerType", 0) == 0 and vu_sum / vt_sum * 100.0 >= val)
                           or (brk.get("VramBreakerType", 0) == 1 and vu_sum / GIB >= val))
                    if hit:
                        self.breaker_triggered = True
                        self.hub.log("[熔断] 显存使用超限,自动停止 Llama 服务")
                        self.llama.stop()
                self.snapshot = self._build_snapshot(gpus, sysi, gen, prompt, src,
                                                     ctx_used, ctx_total, vt_sum, vu_sum)
            except Exception as ex:
                # 带上类型名(很多异常 str 是空的, 只剩"Error: "), 且同一错误不逐拍刷屏:
                # 本循环 3s 一轮, 持续故障一小时能写 1200 条同样的行。换错时补一句重复次数。
                msg = "%s: %s" % (type(ex).__name__, ex)
                if msg == self._perf_last:
                    self._perf_reps += 1
                else:
                    self.hub.log("[Perf] Error: %s%s" % (
                        msg, "" if not self._perf_reps else "(上一条同类已重复 %d 次)" % self._perf_reps))
                    self._perf_last, self._perf_reps = msg, 0
            self._sleep_until_next(interval)

    def _collect_speeds(self):
        return self.llama.api.speeds()

    def _vram_sums(self, gpus):
        vus = [c.get("vram_used") for c in gpus if c.get("vram_used") is not None]
        vts = [c.get("vram_total") for c in gpus if c.get("vram_total") is not None]
        return (sum(vus) if vus else 0.0), (sum(vts) if vts else 0.0)

    def _sample_all(self):
        gpus = monitor.query_gpus()
        sysi = monitor.sample_system()
        return gpus, sysi, self.llama.api.speeds()

    def _phase_pill(self, alive_effective):
        api = self.llama.api
        if self.breaker_triggered:
            return "已熔断", "#ff8a98", "#2eff5a6e"
        if not alive_effective:
            return "llama 离线", "#ff8a98", "#2eff5a6e"
        if not api.online:
            return "未知(API)", "#f8c96a", "#2ef5b53d"
        if api.phase == "decoding":
            return "生成中", "#7cd0ff", "#2e7cd7f7"
        if api.phase == "prompt_processing":
            return "Prompt 处理中", "#4ade80", "#2e34d399"
        return "空闲", "#8b9aa9", "#1a8e979f"

    def _build_snapshot(self, gpus, sysi, gen, prompt, src, ctx_used, ctx_total, vt_sum, vu_sum):
        api = self.llama.api
        pill = self._phase_pill(self.llama.running or api.online)
        events, total_events = api.events_snapshot()
        hists = {k: h.snapshot() for k, h in self.h.items()}
        return {
            "llama_status": self.llama.status,
            "llama_alive": self.llama.running or self.llama.api.online,
            "online": api.online,
            "active_port": api._active_port,
            "phase": api.phase,
            "pill": {"text": pill[0], "fg": pill[1], "bg": pill[2]},
            "speeds": {"gen": gen, "prompt": prompt, "source": src,
                       "gen_ft": llapimon.fmt_tps(gen), "prompt_ft": llapimon.fmt_tps(prompt)},
            "gen_detail": {"tg": api.tg_tps, "tg3": api.tg3s_tps,
                           "log_prompt": api.log_prompt_speed,
                           "decoded": api.log_n_decoded,
                           "last_prefill": api.last_prefill_speed},
            "ctx": {"used": ctx_used, "total": ctx_total,
                    "pct": round(ctx_used * 100.0 / ctx_total, 1) if ctx_used >= 0 and ctx_total > 0 else None},
            "mtp": {"acc": api.mtp_acceptance, "accepted": api.mtp_accepted,
                    "generated": api.mtp_generated, "mean_len": api.mtp_mean_len,
                    "graphs": api.graphs_reused},
            "progress": {"prompt_progress": api.prompt_progress,
                         "prompt_total": api.prompt_total_tokens,
                         "prompt_elapsed": api.prompt_elapsed_s},
            "task": api.last_task,
            "task_started_at": api.task_started_at,
            "slots": api.slots,
            "events": list(reversed(events)),   # 新 → 旧
            "total_events": total_events,
            "model": api.model_info(),
            "boot": api.boot,
            "gpus": gpus,
            "sys": sysi,
            "hists": hists,
            "monitor_visible": self._watched(),   # 时效后的"有人在看", 不是粘滞的原始标志
            "breaker_triggered": self.breaker_triggered,
            # 这一帧是什么时候采的、当时是否处于轻量化: 休眠分支只 update 状态字段而不动
            # 这两项 ⇒ 消费方能算出"这帧已经 X 秒没更新", 不会把旧帧当成当前值
            "lightweight": self.lightweight,
            "sampled_at": time.time(),
            "vram": {"used": vu_sum, "total": vt_sum,
                     "pct": round(100.0 * vu_sum / vt_sum, 1) if vt_sum > 0 else 0.0},
        }


# ====================================================== safetensors 转换 ====

class Converter:
    """safetensors → GGUF 分离转换(python3 convert_hf_to_gguf.py,EXITCODE 标记判结束)。"""

    def __init__(self, hub):
        self.hub = hub
        self.running = False
        self._log_pos = 0

    def find_convert_script(self):
        cands = [os.path.join(TOOLS_DIR, "convert_hf_to_gguf.py")]
        for root in (os.path.join(os.path.expanduser("~"), "llama.cpp"), "/opt/llama.cpp", "/usr/local/share/llama.cpp"):
            cands.append(os.path.join(root, "convert_hf_to_gguf.py"))
        for c in cands:
            if os.path.isfile(c):
                return c
        return None

    def start(self, src_dir, outtype, on_done):
        """返回 True=转换真的排上了; False=没排上(原因已写日志)。

        返回值以前恒为 None 且调用方不区分 ⇒ api_llama_start 的"转换并启动"分支在
        依赖装不上/目录不存在时也回 {"converting": true}, 前端等一个不会来的转换。
        """
        # 白名单前置:outtype 直接来自请求体,后面会拼进产物文件名与命令行
        if outtype not in ("f16", "f32", "q8_0"):
            self.hub.log("[转换] 非法 outtype: %r(仅支持 f16/f32/q8_0),中止" % (outtype,))
            on_done(None)
            return False
        if self.running:
            # 以前不设防: 连点两次"转换"会起两条 bash 流水线写**同一个** out_file 与
            # 同一份日志, 产物互相截断, 哪条 EXITCODE 先到就用哪条 —— 结果不可预期。
            self.hub.log("[转换] 已有转换在进行,忽略本次请求(等它结束再试)")
            return False
        if not src_dir or not os.path.isdir(src_dir):
            self.hub.log("[转换] 目录不存在: %r,中止" % (src_dir,))
            on_done(None)
            return False
        script = self.find_convert_script()
        if not script:
            self.hub.log("[转换] 未找到 convert_hf_to_gguf.py(需要 llama.cpp 仓库或 ~/.dsh_launcher_tools)。")
            on_done(None)
            return False
        src_bytes = sum(os.path.getsize(f) for f in glob.glob(os.path.join(src_dir, "*.safetensors")))
        dirname = src_dir.rstrip("/\\")
        out_file = os.path.join(src_dir, os.path.basename(dirname) + "-" + outtype + ".gguf")
        if os.path.exists(out_file):
            exist_len = os.path.getsize(out_file)
            header_ok = exist_len > 24 and open(out_file, "rb").read(4) == b"GGUF"
            factor = 0.9 if outtype == "f16" else 0.45
            if header_ok and exist_len >= src_bytes * factor:
                self.hub.log("[转换] 已存在有效的转换产物(%.1f GiB),跳过转换: %s" % (exist_len / cmdline.GIB, out_file))
                on_done(out_file)
                return True  # 契约 True=转换就绪; 裸 return None 会被调用方当"未能启动"误报
            try:
                os.remove(out_file)
                self.hub.log("[转换] 已删除上次中断留下的不完整产物,重新转换")
            except OSError:
                pass
        need = src_bytes * (1.05 if outtype == "f16" else 0.62)
        free = shutil.disk_usage(src_dir).free
        if free < need:
            self.hub.log("[转换] 磁盘空间不足(需要 %.1f GiB,可用 %.1f GiB),中止" % (need / cmdline.GIB, free / cmdline.GIB))
            on_done(None)
            return False
        try:
            subprocess.run(["python3", "-c", "import gguf, torch, transformers"],
                           capture_output=True, timeout=60)
            deps_ok = True
        except Exception:
            deps_ok = False
        if not deps_ok:
            self.hub.log("[转换] 自动安装依赖: gguf torch transformers sentencepiece ...")
            for idx in ("https://pypi.tuna.tsinghua.edu.cn/simple", "https://pypi.org/simple"):
                r = subprocess.run(["python3", "-m", "pip", "install", "--disable-pip-version-check",
                                    "--progress-bar", "off", "gguf", "torch", "transformers",
                                    "sentencepiece", "-i", idx],
                                   capture_output=True, text=True, timeout=3600)
                if r.returncode == 0:
                    deps_ok = True
                    break
            if not deps_ok:
                self.hub.log("[转换] 依赖安装失败,中止。可手动: python3 -m pip install gguf torch transformers sentencepiece")
                on_done(None)
                return False
        log_path = os.path.join(src_dir, CONVERT_LOG_NAME)
        open(log_path, "wb").close()
        self._log_pos = 0
        # 每个元素都过 shlex.quote:src_dir 直接来自请求体,
        # 未加引号的拼接是命令注入(payload: `f16; echo X #`)。
        argv = ["python3", script, src_dir, "--outfile", out_file, "--outtype", outtype]
        cmd = " ".join(shlex.quote(a) for a in argv) + \
            " >> %s 2>&1; echo EXITCODE:$? >> %s" % (shlex.quote(log_path), shlex.quote(log_path))
        try:
            subprocess.Popen(["nice", "-n", "10", "bash", "-c", cmd],
                             stdin=subprocess.DEVNULL, start_new_session=True)
        except Exception as ex:
            self.hub.error_ex(ex, "转换进程启动失败")
            on_done(None)
            return False
        self.running = True
        self.hub.log("--- safetensors → GGUF(%s)转换已启动,目录: %s ---" % (outtype, src_dir))
        self.hub.log("[转换] 日志: %s" % log_path)
        threading.Thread(target=self._poll, args=(log_path, src_bytes, outtype, out_file, on_done),
                         daemon=True).start()
        return True

    def _poll(self, log_path, src_bytes, outtype, out_file, on_done):
        factor = 0.9 if outtype == "f16" else 0.45
        deadline = time.time() + 3 * 3600
        while time.time() < deadline:
            time.sleep(2)
            chunk = ""   # OSError 首轮即发生时也要有定义, 否则下面 `if chunk` 直接炸线程
            try:
                # 按真实字节取尾, 且只消费到最后一个换行:
                # 半行既会被拆成两条, 文本模式 tell() 的不透明记账与
                # 下一轮 seek 的字节位也可能错位(Windows 版同型 bug 的 Linux 修复)
                with open(log_path, "rb") as f:
                    f.seek(self._log_pos)
                    raw = f.read()
                    nl = raw.rfind(b"\n")
                    if nl < 0:
                        raw = b""
                    else:
                        raw = raw[:nl + 1]
                        self._log_pos += nl + 1
                chunk = raw.decode("utf-8", "replace")
                for ln in chunk.splitlines():
                    if ln.strip():
                        self.hub.log("[转换] " + ln.strip()[:200])
            except OSError:
                pass
            if chunk and "EXITCODE:0" in chunk:
                self.running = False
                header_ok = os.path.exists(out_file) and open(out_file, "rb").read(4) == b"GGUF"
                if header_ok and os.path.getsize(out_file) >= src_bytes * factor:
                    self.hub.log("[转换] 完成: %s" % out_file)
                    on_done(out_file)
                else:
                    self.hub.log("[转换] 退出码 0 但产物无效,中止")
                    on_done(None)
                return
            if chunk and "EXITCODE:" in chunk:
                self.running = False
                self.hub.log("[转换] 转换脚本报错,中止(详见日志)")
                on_done(None)
                return
        self.running = False
        self.hub.log("[转换] 超时(3 小时)未完成,中止")
        on_done(None)
