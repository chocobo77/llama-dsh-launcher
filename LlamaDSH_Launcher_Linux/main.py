#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""LlamaDSH Launcher — Linux 复刻版(原版为 .NET 8 WPF,见 ../LlamaDSH_Launcher_CS)。

运行:python3 main.py [-p 端口]
浏览器打开 http://127.0.0.1:8788 即是主窗口。
"""
import os
import sys
import json
import time
import datetime
import fcntl
import signal
import secrets
import argparse
import threading
import traceback
import subprocess
import webbrowser
import tempfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote

# 血统切换必须排在**任何快照 `~` 的模块被 import 之前**：applog / core / 本文件都在 import 时
# 用 expanduser("~") 算出日志目录、token 文件、锁文件、/tmp 私有命名空间。以前切换发生在
# main() 里，于是 root 那一轮 import 已经先建好 /root/.dsh_launcher_logs、写过启动横幅、
# 跑过一次历史日志重写 —— "修掉 ~ 错位"只修了 exec 之后的那一半(2026-11-11 review 实测)。
# 顺序约束由 selftest.py §32 守着；细节见 lineage.py 顶部。
import posixuser
import safeout
import lineage

safeout.fix_streams()
if lineage.reset_if_sudo():
    sys.exit(0)

# 内置 Agent 命令行客户端(Windows: LlamaDSH_Launcher.exe cli <命令...>): `python3 main.py cli ...`
# 分流必须放在这里 —— 血统切换**之后**(sudo 起的 cli 要以桌面用户身份去读他自己的 agent.json),
# 而 applog/core 等 import **之前**(cli 不该为一次 status 去建日志目录、起 SCHEMA/LLAMA/DSH 对象)。
# 这一行注释里刻意不出现字面量 "import applog": selftest §32 用 find() 在源码里找这个串做顺序断言。
# cli.py 只在调用时才展开 `~`, 这里 import 它不违反"血统切换先于会快照 ~ 的 import"。
if len(sys.argv) > 1 and sys.argv[1] == "cli":
    import cli
    sys.exit(cli.cli_main(sys.argv[2:]))

import applog
import compat
import takeover
import core
import procman
import monitor
import nodetool
import schema as schema_mod
import state
import toolchain
import updates
import dshbackup
import platform
import cmdline

APP_DIR = os.path.dirname(os.path.abspath(__file__))
WEBUI_DIR = os.path.join(APP_DIR, "webui")
LOCK_FILE = os.path.join(os.path.expanduser("~"), ".llamadsh_launcher_linux.lock")
DSH_PORT = 3080
DEFAULT_PORT = 8788

# 本机 API 鉴权 token: POST 面能启停进程/pnpm 装插件/浏览全盘,
# 此前仅 Host 白名单——本机任意进程即可驱动全部 API(等价本机 RCE)。
# 浏览器经 index.html 注入获得; client.py/tray.py 经 token 文件(0600)获得。
API_TOKEN = secrets.token_urlsafe(24)
TOKEN_FILE = os.path.join(os.path.expanduser("~"), ".dsh_launcher_token")
# 机器可读的发现文件: 与 Windows 侧 Services/AgentApi.cs 同名同字段(port/token/enabled,
# 见 docs/API-CONTRACT.md)。~/.dsh_launcher_token 保留作向后兼容(client.py/tray.py 仍读它),
# 新调用方应优先读 agent.json —— 那里连**实际监听端口**都有: 默认 8788 被占时端口会顺延
# (port + i), 只按默认端口去连会连到别的进程或连不上。
AGENT_FILE = os.path.join(applog.LOG_DIR, "agent.json")


def _write_token_file():
    try:
        fd = os.open(TOKEN_FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w") as f:
            f.write(API_TOKEN)
    except OSError as ex:
        # token 文件是托盘/客户端拿鉴权凭证的**唯一**来源(网页端走 index.html 注入)。
        # 写不出来时它们每次调用都 401, 而现场只看得到"unauthorized" —— 必须把原因
        # (最常见是 HOME 只读/以 root 启动导致错位)落在 error.log 与 stdout 上。
        applog.error("[鉴权] token 文件写入失败(%s: %s), 路径 %s —— 托盘与网页端会持续 401"
                     % (type(ex).__name__, ex, TOKEN_FILE))
        print("⚠ token 文件写入失败(%s): 托盘与网页端会持续 401, 路径 %s" % (ex, TOKEN_FILE))


def _write_agent_file(port):
    """写端口 + token 的发现文件(Windows 侧同路径同字段, 见 docs/API-CONTRACT.md)。

    enabled 在 Linux 侧恒为 true: Windows 的 agent 接口是可关掉的旁路(LLAMADSH_AGENT_DISABLE=1
    或 agent.json 里 enabled=false 就干脆不监听), Linux 的这个 HTTP 服务本身就是主窗口,
    没有"监听但不服务"的形态 —— 字段照样要写, 否则调用方得按平台分支。

    必须在**绑定成功之后**调用: 端口被占会顺延(port + i), 写默认端口等于骗调用方。
    """
    try:
        # 不依赖 applog 顺带建目录这个副作用: 目录不在就直接写会 FileNotFoundError。
        os.makedirs(os.path.dirname(AGENT_FILE), exist_ok=True)
        fd = os.open(AGENT_FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w") as f:
            json.dump({"port": int(port), "token": API_TOKEN, "enabled": True}, f)
        try:
            # 文件已存在时 O_CREAT 的 mode 不起作用(权限由前任写入者 + umask 决定),
            # 补一次 chmod: 这文件里躺着"本机任意进程可启停服务/退出启动器"的 token。
            os.chmod(AGENT_FILE, 0o600)
        except OSError as ex:
            applog.error("[鉴权] agent.json 权限收紧失败(%s: %s), 路径 %s"
                         % (type(ex).__name__, ex, AGENT_FILE))
    except OSError as ex:
        # 与 token 文件同口径: 写不出来时外部 cli/curl 只能瞎猜端口, 现场却看不到原因。
        applog.error("[鉴权] agent.json 写入失败(%s: %s), 路径 %s —— 外部调用方(cli/curl)"
                     "无法发现端口与 token" % (type(ex).__name__, ex, AGENT_FILE))
        print("⚠ agent.json 写入失败(%s): 外部调用方(cli/curl)无法发现端口与 token, 路径 %s"
              % (ex, AGENT_FILE))


def startup_log_and_scrub() -> int:
    """启动横幅 + 历史日志脱敏，**必须在血统切完之后**由 main() 调用。

    以前这两句写在模块顶层(import 即执行)，于是 `sudo python3 main.py` 会先以 root 跑一遍：
    按 /root 建日志目录、重写 /root 下的历史日志，然后才 exec 成桌面用户再跑一遍。
    """
    n = applog.scrub_existing()
    if n:
        applog.info("[脱敏] 已重写 %d 个历史日志文件, 抹除脱敏上线前落盘的明文凭据" % n)
    applog.info("========== LlamaDSH Launcher (Linux) 启动 ==========")
    return n

# ---------------------------------------------------------------- 全局状态 --

SCHEMA = schema_mod.load()
HUB = core.LogHub()
LLAMA = core.LlamaRunner(HUB, SCHEMA)
DSH = core.DshRunner(HUB, SCHEMA)
CONVERTER = core.Converter(HUB)
MON = core.Monitor(HUB, LLAMA, DSH)
CONFIG = {}
# 程序版本(版本单一来源是 CS 侧 installer.iss 的 MyAppVersion, 发版时同步)
APP_VERSION = "1.4.6"
JOBS = {}
JOB_SEQ = 0
JOB_LOCK = threading.Lock()

_LOG_SEQ_SEEN = 0


def refresh_schema():
    global SCHEMA
    SCHEMA = schema_mod.load()
    LLAMA.schema = SCHEMA
    DSH.schema = SCHEMA
    state.migrate_profile_flags_in_config(CONFIG, SCHEMA["defs"])


def current_profile():
    name = CONFIG.get("CurrentProfile") or "默认方案"
    profs = CONFIG.get("Profiles") or {}
    return name, profs.get(name) or state.default_profile()


def sync_active_profile():
    _, p = current_profile()
    MON.active_profile = p


def _resolve_profile(body):
    """取本次请求要用的方案, 并在传了 profile 时写回运行时副本(契约 §4)。

    传了 profile(对象)→ 写回当前方案的运行时副本并返回它(UI 是编辑中的唯一事实来源);
    没传 / 为 null → 返回当前已存方案原样, **绝不以 {} 覆盖**, 免得一次不带 profile 的
    调用(例如纯启动/纯预览)把用户已有方案抹成空。
    """
    raw = body.get("profile") if isinstance(body, dict) else None
    name = CONFIG.get("CurrentProfile")
    if isinstance(raw, dict):
        if name and name in (CONFIG.get("Profiles") or {}):
            # **合并**而不是整体替换(2026-11-11 review): 调用方常常只带部分字段(只改 model/ctx
            # 的启动请求), 整体替换会把用户已存方案里的其余参数抹掉 —— 而 safetensors 转换完成的
            # 回调会 current_profile() → state.save_config() 把那份残缺 dict 永久写进 config.json。
            # UI 每次都提交完整方案, 对 UI 行为完全等价。契约 §4 已写明这条口径。
            saved = (CONFIG.get("Profiles") or {}).get(name)
            merged = dict(saved) if isinstance(saved, dict) else {}
            merged.update(raw)
            CONFIG["Profiles"][name] = merged
            return merged
        return raw
    _, saved = current_profile()
    return saved


# ------------------------------------------------------------------ 任务 ----

def _redact_deep(val):
    """递归对任务 result 里的字符串叶节点过 redact, 保持 dict/list 结构不变。

    /api/job 的 result 直接进 HTTP 响应(§5 脱敏不变量): 任务里可能带回含 token 的
    URL/头部, 结构照原样返回, 只在字符串叶子上抹凭据。
    """
    if isinstance(val, str):
        return applog.redact(val)
    if isinstance(val, dict):
        return {k: _redact_deep(v) for k, v in val.items()}
    if isinstance(val, (list, tuple)):
        return [_redact_deep(v) for v in val]
    return val


def run_job(name, fn):
    global JOB_SEQ
    with JOB_LOCK:
        JOB_SEQ += 1
        jid = str(JOB_SEQ)
        JOBS[jid] = {"name": name, "status": "running", "log": [], "result": None,
                     "started": time.time()}
    def wrap():
        try:
            res = fn(lambda t: JOBS[jid]["log"].append(applog.redact(str(t))))
            JOBS[jid]["result"] = _redact_deep(res)
            JOBS[jid]["status"] = "done"
        except Exception as ex:
            JOBS[jid]["result"] = applog.redact(str(ex))
            JOBS[jid]["status"] = "error"
            HUB.error_ex(ex, "后台任务 %s" % name)
        # 长驻进程慢性泄漏: 只保留最近 20 个 job
        try:
            with JOB_LOCK:  # 直接迭代 JOBS 会和并发插入竞态(同 _stop_all_and_exit 的做法)
                done = [k for k, v in list(JOBS.items()) if v["status"] in ("done", "error")]
            done.sort(key=lambda k: JOBS[k]["started"] if k in JOBS else "")
            for k in done[:-20]:
                with JOB_LOCK:
                    JOBS.pop(k, None)
        except Exception:
            pass
    threading.Thread(target=wrap, daemon=True).start()
    return jid




def takeover_on_boot():
    """LoadState 等价:Llama 按 PID 接管;DSH 按端口→state→孤儿扫描。"""
    st = state.load_state()
    import procman as _pm
    if st.get("LlamaPid") and procman_alive(st["LlamaPid"]) and _pm.process_name(st["LlamaPid"]) in ("llama-server", "llama-server.exe"):
        LLAMA.proc = _fake_proc(st["LlamaPid"])
        LLAMA.status = "taken_over"
        HUB.log("[接管] 检测到 Llama 进程(PID %d),已接管" % st["LlamaPid"])
    else:
        if st.get("LlamaPid"):
            HUB.log("[接管] 状态文件中的 Llama PID %s 已失效(进程退出或 PID 被复用),跳过接管" % st["LlamaPid"])
        state.clear_state_for("LlamaPid")
    pid = procman_find_port()
    dsh_dir_st = st.get("DshDir", "")
    if pid:
        # 端口上有进程 ≠ 那是 DSH: 无身份校验就接管, 用户自己跑在 3080 的服务会被标成
        # "接管运行中", 点"停止"即被 kill_process_tree 杀掉整棵树(Windows 侧同一族缺陷)。
        ok, why = _pm.dsh_identity(pid, dsh_dir_st, DSH_PORT)
        if ok:
            DSH.attach(pid, "[接管] 端口 %d 已有 DSH 在运行,直接接管(%s)" % (DSH_PORT, why))
        else:
            HUB.log("[接管] 端口 %d 上的 PID %d 拒绝接管: %s" % (DSH_PORT, pid, why))
    if not DSH.running:
        if st.get("DshPid") and procman_alive(st["DshPid"]):
            ok, why = _pm.dsh_identity(st["DshPid"], dsh_dir_st, DSH_PORT)
            if ok:
                DSH.attach(st["DshPid"], "[接管] 恢复 DSH 进程(%s)" % why, save_state=True)
            else:
                HUB.log("[接管] 状态文件中的 DSH PID %s 判定失败: %s" % (st["DshPid"], why))
        if not DSH.running and st.get("DshPid") and not procman_alive(st["DshPid"]):
            HUB.log("[接管] 状态文件中的 DSH PID %s 已失效(进程退出或 PID 被复用),跳过接管" % st["DshPid"])
            state.clear_state_for("DshPid")
        if not DSH.running and st.get("DshPid") and procman_alive(st["DshPid"]):
            # 判定不成立但进程还活着: 保留状态, 下次启动(或提权后)还能认出来
            HUB.log("[接管] 保留了状态里的 DSH PID %s(判定不确定时不清状态)" % st["DshPid"])
    if not DSH.running and not procman_find_port():
        orphans = procman_find_orphans(st.get("DshDir", ""))
        if orphans:
            DSH.attach(orphans[0], "[接管] 发现孤儿 DSH 进程")
        elif not st.get("DshPid"):
            state.clear_state()
    # 载入配置
    global CONFIG
    CONFIG, err = state.load_config()
    if err:
        HUB.log("[配置] 读取失败(%s),已使用默认配置" % err)
    refresh_schema()
    sync_active_profile()
    name, _ = current_profile()
    HUB.log("[配置] 已加载 %s(方案: %s,参数 %d 项)" % (state.config_file_path(), name, len(SCHEMA["defs"])))


def persist_config():
    """把内存中的 CONFIG 写盘(变体切换/移除/安装等配置写操作的统一落盘入口)。"""
    try:
        state.save_config(CONFIG)
        HUB.log("[配置] 已保存: %s" % state.config_file_path())
    except Exception as ex:
        HUB.log("[配置] 保存失败: %s" % ex)


def procman_alive(pid):
    import procman as _p
    return _p.alive(int(pid))


def procman_find_port():
    import procman as _p
    return _p.find_process_by_port(DSH_PORT)


def procman_find_orphans(dsh_dir):
    import procman as _p
    return _p.find_orphaned_dsh_processes(dsh_dir)


def _fake_proc(pid):
    """接管的外部进程包装(仅用于 running 判断与 kill)。活体接管后与 core 共用一份实现。"""
    return core.fake_proc(pid)


# ----------------------------------------------------------------- API ------

def api_bootstrap(_):
    name, prof = current_profile()
    return {
        "schema": {"groups": SCHEMA["groups"], "params": SCHEMA["defs"],
                   "errors": SCHEMA["errors"], "warnings": SCHEMA["warnings"],
                   "source": SCHEMA["source"]},
        "config": CONFIG, "current_profile": name, "config_dir": state.get_config_dir(),
        "config_path": state.config_file_path(),
        "dsh_port": DSH_PORT, "log_dir": applog.LOG_DIR,
        "override_path": schema_mod.OVERRIDE_PATH,
        "llama_status": LLAMA.status, "dsh_status": DSH.status,
        "llama_pid": LLAMA.proc.pid if LLAMA.proc else None,
        "dsh_pid": DSH.tracker.pid if DSH.tracker else None,
    }


def api_preview(body):
    prof = _resolve_profile(body)
    sync_active_profile()
    defs = SCHEMA["defs"]
    try:
        lst, violations, flag_args = cmdline.build_cmd(prof, defs)
        err = None
    except Exception as ex:
        lst, violations, flag_args, err = [], [], {}, str(ex)
    qw = cmdline.qwen35_partial_offload_warning(prof, defs) if not err else None
    est = cmdline.estimate_vram_needed(prof, defs, monitor.query_gpu) if not err else None
    fmt = cmdline.fmt_cmd(lst, defs) if not err else ""
    if err:
        fmt = "Error:" + err
    elif not lst:
        fmt = ("(预览为空——请先在「📂 运行环境」里设置 llama.cpp 目录;"
               "模型路径可选,设置后命令会在此实时生成)")
    if qw:
        fmt += "\n⚠ " + qw
    return {"fmt_cmd": fmt, "cmd_line": " ".join(cmdline.qa(x) for x in lst),
            "violations": violations, "qwen35": qw, "flag_args": flag_args,
            # fits 保持三态(None = 探针无显存数据); over 只在**确认**超出时为 True
            "vram": {"detail": est["detail"], "fits": est.get("fits"),
                     "over": est.get("fits") is False} if est else None}


def api_llama_start(body):
    prof = _resolve_profile(body)
    confirm = body.get("confirm") or {}
    sync_active_profile()
    # 确认链:safetensors → 依赖剔除 → 显存 → qwen35(与原版同序)
    if not confirm.get("done") and not confirm.get("skip_checks"):
        need = LLAMA.precheck(prof)
        if need.get("kind") in ("safetensors", "empty", "build_error", "confirm"):
            return {"need_confirm": need}
        if need.get("kind") != "ok":
            # 预检返回了未知 kind(含 None/缺字段): 明确报错, 不再盲取 need["cmd"] 触发 KeyError。
            return {"started": False,
                    "error": "预检返回异常结果(kind=%r), 未能构造启动命令" % need.get("kind")}
        cmd_list = need["cmd"]
    else:
        # 用户已在前端确认(剔除/显存/qwen35): 跳过二次硬拒,
        # 否则"确认后启动"被 build 时的 violations 检查静默拒绝
        cmd_list = None
    if confirm.get("convert_dir"):
        outtype = confirm.get("outtype") or "f16"
        convert_dir = confirm["convert_dir"]

        def after(path):
            if path:
                _, saved = current_profile()
                saved["ModelPath"] = path
                state.save_config(CONFIG)
                ok, msg = LLAMA.start(saved, skip_vram_confirm=True)
                if not ok:
                    HUB.log("[转换] 转换完成但启动失败: %s" % msg)
        if not CONVERTER.start(convert_dir, outtype, after):
            # start() 返回 False = 转换根本没排上(目录不存在/依赖装不上/已有转换在跑);
            # 以前一律回 converting:true, 前端就永远等一个不会来的转换。
            return {"started": False, "error": "转换未能启动(详见运行日志: 目录不存在、"
                                               "依赖装不上或已有转换在进行)"}
        return {"started": True, "converting": True}
    ok, msg = LLAMA.start(prof, cmd_list, skip_vram_confirm=True)
    if not ok:
        return {"started": False, "error": msg}
    return {"started": True}




def api_llama_stop(_):
    # 三态回报(契约 §1.1): ok 只代表"停止流程已执行", status 才是进程真实下场。
    return {"ok": True, "status": LLAMA.stop()}


# 界面就绪自动开一次浏览器(与 Windows TryAutoOpenWeb 同语义): 手动启动链置位,
# 5s 健康对账看到 DSH running 且 **HTTP 探针有应答**时交系统浏览器; 接管/恢复场景不置位不弹。
# 探针门控(v1.4.5 WebReadyProbe 同语义): node 进程在 ≠ host 就绪 —— 启动横幅打出来到
# 端口真正监听之间还有一段, 提前弹浏览器只会在用户面前开一个"无法访问"的标签页。
# 任何 HTTP 应答(含 401)都算就绪: 401 只是没有令牌, host 早已在应答。
_dsh_auto_open_pending = False
_dsh_auto_open_tries = 0      # 探针等待轮数: 4 轮 ×5s ≈ 20s 仍无应答就放弃(与 Windows 20s 一致)


def api_dsh_start(body):
    global _dsh_auto_open_pending, _dsh_auto_open_tries
    prof = _resolve_profile(body)
    sync_active_profile()
    _dsh_auto_open_pending = True
    _dsh_auto_open_tries = 0
    res = DSH.start(prof)
    if isinstance(res, dict) and res.get("need_rebuild"):
        return {"need_rebuild": res}
    ok, msg = res
    return {"started": ok, "error": msg}


def api_dsh_start_inner(body):
    """跳过重建提示后直接启动(用户在重建询问里选"否"时走这里)。"""
    global _dsh_auto_open_pending, _dsh_auto_open_tries
    prof = body.get("profile") or {}
    _dsh_auto_open_pending = True
    _dsh_auto_open_tries = 0
    DSH.retries_left = max(DSH.retries_left, 1)
    res = DSH._prepare_then_start(prof)
    if isinstance(res, dict):  # 理论不会再要重建;防循环直接启动
        ok, msg = DSH._start_inner(prof)
    else:
        ok, msg = res
    return {"started": bool(ok), "error": msg if not ok else None}


def api_dsh_rebuild_and_start(body):
    global _dsh_auto_open_pending, _dsh_auto_open_tries
    prof = body.get("profile") or {}
    def on_done(ok):
        global _dsh_auto_open_pending, _dsh_auto_open_tries
        if ok:
            _dsh_auto_open_pending = True  # 重建收尾的自动启动同样算手动启动链
            _dsh_auto_open_tries = 0
            DSH._prepare_then_start(prof)
    ok, msg = DSH.rebuild(prof, on_done)
    return {"ok": ok, "error": msg}


def api_dsh_stop(_):
    # 三态回报(契约 §1.1): ok 只代表"停止流程已执行", status 才是进程真实下场。
    return {"ok": True, "status": DSH.stop()}


def api_dsh_rebuild(body):
    prof = body.get("profile") or {}
    ok, msg = DSH.rebuild(prof)
    return {"ok": ok, "error": msg}


_COMPAT_BODY_HINT = ("缺少 DSH 目录: 请求体须为 "
                     "{\"profile\": {\"DshDir\": \"/path/to/deepseek-harness\"}}"
                     " —— DshDir 要嵌在 profile 里, 不是顶层字段")


def api_compat(body):
    prof = body.get("profile") if isinstance(body.get("profile"), dict) else {}
    dsh_dir = (prof.get("DshDir") or "").strip().strip('"')
    if not dsh_dir:
        # 修前: 空目录照跑 audit → 报「DSH 目录不存在: 」(冒号后空白), 用户看不出是
        # body 形状错了(把 DshDir 放顶层)。前端对 r.error 有 showNotice 分支, 安全。
        return {"error": _COMPAT_BODY_HINT}
    lines = []
    report = compat.audit(dsh_dir, lines.append)
    return {"report": report, "log": lines}


def api_compat_repair(body):
    prof = body.get("profile") if isinstance(body.get("profile"), dict) else {}
    dsh_dir = (prof.get("DshDir") or "").strip().strip('"')
    if not dsh_dir:
        return {"error": _COMPAT_BODY_HINT}
    lines = []
    report = compat.audit(dsh_dir, lines.append)
    fixed = compat.repair(dsh_dir, report, lines.append)
    lines.append("[兼容] 修复完成 %d 项,自动复检" % fixed)
    report2 = compat.audit(dsh_dir, lines.append)
    return {"report": report2, "log": lines, "fixed": fixed}


def api_plugins(body):
    """插件智能检测(🧩 按钮): 结构化审计 + 可修复项摘要。"""
    prof = body.get("profile") or {}
    dsh_dir = _dsh_dir_of(prof)
    plugins = compat.audit_plugins("web", dsh_dir)
    lines = []
    compat.enforce_pinned("web", lines.append)
    # 对齐 C# BuildPluginSummary 的头部口径: 异常/市场停用/失效链接分开计数
    _abn = sum(1 for p in plugins if p["errors"] or p["missing_specs"] or p["dead_peers"]
               or (p["peer_issues"] and not p["exempted"]))
    _links = compat._link_issues(dsh_dir=dsh_dir)
    _mkt = 0
    try:
        _mp = os.path.join(compat.profile_dir("web"), ".dsh-market", "state.json")
        if os.path.isfile(_mp):
            with open(_mp, encoding="utf-8") as _fh:
                _mkt = len((json.load(_fh) or {}).get("disabled") or [])
    except Exception:
        _mkt = -1
    items = []
    for p in plugins:
        notes = []
        if p["peer_issues"]:
            notes.append("peer 不兼容: " + "; ".join("%s %s" % (x["dep"], x["range"]) for x in p["peer_issues"]))
        if p["dead_peers"]:
            notes.append("死依赖: " + ", ".join(p["dead_peers"]))
        if p.get("peer_unknown"):
            # DSH 目录没填/不是源码树: 只能报"未判定", 报"死依赖"是替用户下结论
            notes.append("依赖是否已被上游删除未判定(DSH 目录未指明或非源码树): "
                         + ", ".join(p["peer_unknown"]))
        if p["missing_specs"]:
            notes.append("缺依赖: " + ", ".join(p["missing_specs"]))
        if p["errors"]:
            notes.append("; ".join(p["errors"]))
        items.append({"name": p["name"], "note": "; ".join(notes) or p["state_label"],
                      "level": "error" if (p["errors"] or p["dead_peers"]) else
                               ("warn" if notes else "ok")})
    return {"report": {"items": items, "count": len(plugins)},
            "counts": {"abnormal": _abn, "market": _mkt, "links": len(_links)},
            "log": lines}


def api_search(body):
    which = body.get("target")
    if which == "llama":
        return {"result": updates.find_llama_server()}
    return {"result": updates.find_dsh_project()}


def api_check_update(body):
    which = body.get("target")
    d = (body.get("dir") or "").strip().strip('"')
    if which == "llama":
        local = updates.llama_local_version(d)
        probe = updates.llama_update_probe()
        if probe["build"] is None:
            # 以前只回"无法获取上游版本(网络?)", 而真因可能是镜像全挂/仓库无预编译包/解析不出
            # build 号 —— 把"查不到"说成"网络问题"会让人白等、白重启。
            return {"error": "无法获取上游版本: " + probe["error"], "cause": "upstream",
                    "hint": "上游探针与工具链走同一条链(GitHub API 直连+镜像, 带候选粘滞与冷却); "
                            "若显示候选近期全失败, 稍后自动恢复, 不必重启服务",
                    "local": local, "local_unknown": local is None}
        return {"local": local, "latest": probe["build"], "tag": probe["tag"],
                "up_to_date": local is not None and local >= probe["build"],
                "local_unknown": local is None,
                "local_hint": "" if local is not None else
                ("目录 %s 里跑不出 build 号(没装/不是 llama.cpp 目录?), 这次只能比出上游版本"
                 % (d or "(未填)"))}
    return updates.dsh_check_update(d)


def api_do_update(body):
    which = body.get("target")
    if which == "llama":
        # 旁路收口(2026-12-06 双端审查): 旧实现直接 updates.llama_update(dir)——没有变体上下文,
        # strict_backend 默认 False、不过登记矛盾/共用目录/git checkout/外部目录四闸,
        # 手工调 API 就能把"已装 ROCm"的目录用 Vulkan 包覆盖(正是 12-05 修过的事故形态)。
        # 现按目录反查当前方案的登记变体, 命中则整体委托 variants/update(同一套闸+strict 同源)。
        d = (body.get("dir") or "").strip().strip('"')
        _, prof = current_profile()
        hit = ""
        try:
            rp = os.path.realpath(d) if d else ""
        except OSError:
            rp = ""
        if rp:
            for x in prof.get("LlamaVariants") or []:
                xd = (x.get("Dir") or "").strip()
                try:
                    if xd and os.path.realpath(xd) == rp:
                        hit = x.get("Name") or ""
                        break
                except OSError:
                    continue
        if not hit:
            return {"ok": False, "error": "该目录未登记为当前方案的 llama 变体: %s\n"
                                          "llama 更新现在只按变体走(后端按目录里实际装的锁定, 禁止跨后端覆盖):\n"
                                          "先在「🗂 管理引擎版本」把目录登记(＋ 添加已安装), 再按变体「更新」。"
                                          % (d or "(未填)")}
        return api_toolchain_update({"name": hit})
    # DSH 运行中拒绝(2026-12-06 OCR 审查 High-2): 普通分支是 git pull, 快照分支是
    # reset --hard —— 后者会把 DSH 正在读写、并已被忽略文件覆盖闸放行的源码树从脚下
    # 换掉。dsh/restore 的 dsh_running 闸同口径。
    if DSH.running or DSH.status.startswith("running") or DSH.rebuild_running():
        return {"ok": False, "error": "DSH 运行中，请先停止再更新。", "code": "dsh_running"}
    d = (body.get("dir") or "").strip().strip('"')
    ok, msg = updates.dsh_pull(d, HUB.log)
    return {"ok": ok, "msg": msg}


def api_dsh_set_remote(body):
    """给无远端的本地 DSH 快照指上游(配合 update/check 的 cause=no_remote + adoptable)。

    body: {dir, url?}; url 缺省为上游官方仓库。已有远端时服务端拒绝, 绝不覆盖用户配置。
    """
    d = (body.get("dir") or "").strip().strip('"')
    ok, msg = updates.dsh_set_upstream(d, (body.get("url") or "").strip())
    if ok:
        HUB.log("[更新] DSH 快照已指向上游: " + msg)
    return {"ok": ok, "msg": msg, "error": None if ok else msg}


def api_job(body):
    """任务模型查询: {"id":"<id>"} → {"ok","id","name","status","log","result"}。

    字段与 Windows 侧 AgentJobJson 对齐(docs/API-CONTRACT.md「任务模型」): 分钟级操作只回
    `{"job":"<id>"}`, 由调用方轮询这里。id 不存在时按 ok:false + error 说清楚, 而不是回一个
    看似正常的 `status:"unknown"` —— 服务重启后旧 id 必然查不到, 含糊的形状会让人以为任务还在跑。
    """
    raw_id = body.get("id")
    if raw_id is None or (isinstance(raw_id, str) and not raw_id.strip()):
        return {"ok": False, "status": "unknown", "error": "缺少 id: 请求体需带 {\"id\":\"<job id>\"}"}
    jid = str(raw_id)
    j = JOBS.get(jid)
    if j is None:
        return {"ok": False, "id": jid, "status": "unknown",
                "error": "未知任务 id: %s; 长操作先 POST 对应端点取 job id" % jid}
    return {"ok": j.get("status") != "error", "id": jid, "name": j.get("name"),
            "status": j.get("status"),
            "started_at": j.get("started"),
            "started_at_utc": _utc_iso(j.get("started")),
            "log": j.get("log", [])[-200:], "result": j.get("result")}


def _variant_dir_reconcile(prof, old_prof=None):
    """方案加载/保存时的变体目录对账(Windows LoadLlamaVariants/TextChanged 语义的合并形态)。

    不变式: LlamaDir == 激活变体的 Dir(启动用 LlamaDir, 检查更新/更新按变体 Dir 优先,
    两端必须同源, 否则"切了版本程序目录没变"或"更新覆盖到另一个目录")。
    - 加载方向(old_prof=None 或本次保存没改目录): 激活变体 Dir 为权威回填 LlamaDir
      ——这同时修掉"带着旧文本框值切方案"的跨方案串写(Windows 今天的 ApplyConfig 顺序 bug)。
    - 保存方向(与保存前相比 LlamaDir 变了=用户手改/检索): 变体 Dir ← LlamaDir(意图落进激活变体)。
    """
    toolchain.ensure_default_variant(prof)
    active = prof.get("ActiveLlamaVariant") or ""
    v = next((x for x in prof.get("LlamaVariants") or [] if x.get("Name") == active), None)
    if not v:
        return
    vd = (v.get("Dir") or "").strip()
    ld = (prof.get("LlamaDir") or "").strip()
    if not vd:
        return
    old_ld = ((old_prof or {}).get("LlamaDir") or "").strip() if old_prof is not None else None
    if old_ld is not None and old_ld != ld:
        v["Dir"] = prof.get("LlamaDir") or ""
    elif vd != ld:
        prof["LlamaDir"] = v["Dir"]


def api_save_config(body):
    global CONFIG
    cfg = body.get("config")
    if not cfg:
        return {"error": "缺少 config"}
    old_profiles = (CONFIG.get("Profiles") or {}) if isinstance(CONFIG, dict) else {}
    CONFIG = cfg
    for name, p in (cfg.get("Profiles") or {}).items():
        base = state.default_profile()
        base.update(p or {})
        cfg["Profiles"][name] = base
    sync_active_profile()
    name, prof = current_profile()
    # 变体目录对账只作用于当前方案(其它方案原样落盘, 客户端发来的就是它们上次的状态);
    # 方向由"本次保存相对服务器旧值是否改了目录"决定, 防"带着旧 UI 状态切方案"的串写。
    _variant_dir_reconcile(prof, old_profiles.get(name))
    path = state.save_config(cfg)
    HUB.log("[配置] 已保存: " + path)
    return {"ok": True, "path": path, "config": CONFIG}


def api_config_export(body):
    """「另存为」(对齐 CS SaveAs_Click 的 SaveFileDialog): 由**服务端**落盘。

    前端以前是 Blob + <a download> 触发下载 —— WebKit2 WebView 里这条路根本不生效
    (没有下载处理, 点了没反应), 所以按钮"失效"。CS 的原生保存对话框在 Linux WebUI
    里等价实现为: 弹窗输入 目录+文件名(browsePicker 选目录) → 这里写文件。
    """
    cfg = body.get("config") or CONFIG
    d = (body.get("dir") or "").strip().strip('"') or state.get_config_dir()
    name = (body.get("name") or "").strip() or state.DEFAULT_CONFIG_FILENAME
    if "/" in name or name in ("", ".", ".."):
        return {"error": "文件名不合法(不能含路径分隔符): %s" % name}
    if not name.lower().endswith(".json"):
        name += ".json"
    if not os.path.isdir(d):
        return {"error": "目录不存在: %s" % d}
    path = os.path.join(d, name)
    if os.path.exists(path) and not body.get("overwrite"):
        return {"error": "文件已存在: %s" % path, "exists": True}
    try:
        with open(path, "w", encoding="utf-8") as f:
            json.dump(cfg, f, ensure_ascii=False, indent=2)
    except OSError as ex:
        HUB.log("[配置] 另存为失败: %s(%s)" % (path, ex))
        return {"error": "写入失败: %s" % ex}
    HUB.log("[配置] 已另存为: " + path)
    return {"ok": True, "path": path}


def api_load_config(_):
    global CONFIG
    CONFIG, err = state.load_config()
    if err:
        HUB.log("[配置] 读取失败(%s),已使用默认配置" % err)
    refresh_schema()
    sync_active_profile()
    name, prof = current_profile()
    _variant_dir_reconcile(prof)  # 加载方向: 激活变体 Dir 为权威回填 LlamaDir
    HUB.log("[配置] 已加载: %s(方案: %s)" % (state.config_file_path(), name))
    return {"config": CONFIG, "error": err, "current_profile": name}


def api_set_config_dir(body):
    d = body.get("dir") or ""
    try:
        state.set_config_dir(d)
        HUB.log("[配置] 配置目录已更改为: " + d)
        return {"ok": True, "dir": state.get_config_dir()}
    except Exception as ex:
        return {"error": str(ex)}


def api_schema_reload(body):
    if body.get("profile") and CONFIG.get("CurrentProfile") in (CONFIG.get("Profiles") or {}):
        CONFIG["Profiles"][CONFIG["CurrentProfile"]] = body["profile"]
    refresh_schema()
    sync_active_profile()
    HUB.log("[参数] 配置已重载,来源: %s,参数 %d 项 / 组 %d 个" % (
        SCHEMA["source"], len(SCHEMA["defs"]), len(SCHEMA["groups"])))
    msgs = SCHEMA["errors"] + SCHEMA["warnings"]
    return {"schema": {"groups": SCHEMA["groups"], "params": SCHEMA["defs"],
                       "errors": SCHEMA["errors"], "warnings": SCHEMA["warnings"],
                       "source": SCHEMA["source"]}, "messages": msgs}


def api_status(_):
    name, prof = current_profile()
    dsh_pid = None
    if DSH.tracker is not None:
        dsh_pid = DSH.tracker.pid
    elif DSH.proc is not None:
        dsh_pid = DSH.proc.pid
    # status 与 monitor 双路轮询: status 只回状态摘要(前端 pollStatus 只用这几个
    # 字段), 完整快照(12 条历史/事件流/slots)只走 /api/monitor
    return {
        "llama": {"status": LLAMA.status,
                  # running(bool) 与 status(字符串) 并存: Windows 侧 status 就是这个形状,
                  # 跨端脚本不必按平台分支(见 docs/API-CONTRACT.md「字段别名口径」)
                  "running": bool(LLAMA.running),
                  "pid": LLAMA.proc.pid if LLAMA.proc else None},
        "dsh": {"status": DSH.status, "running": bool(DSH.running), "pid": dsh_pid,
                "url": "http://127.0.0.1:%d" % DSH_PORT,
                "rebuilding": DSH.rebuild_running(),
                "converting": CONVERTER.running},
        "monitor": {"lightweight": MON.lightweight,
                    "llama_status": LLAMA.status, "dsh_status": DSH.status,
                    "breaker_triggered": MON.breaker_triggered,
                    "breaker_pct": MON.snapshot.get("vram", {}).get("pct", 0),
                    # 这帧显存/熔断数字的年龄: 轻量化休眠分支不重新采样, 不给出年龄就等于
                    # 把几小时前的显存当成"现在" (与"查不到 ≠ 知道"同一族)
                    "sampled_at": MON.snapshot.get("sampled_at"),
                    "sampled_at_utc": _utc_iso(MON.snapshot.get("sampled_at")),
                    "snapshot_age": (round(time.time() - MON.snapshot["sampled_at"], 1)
                                     if MON.snapshot.get("sampled_at") else None),
                    "vram": MON.snapshot.get("vram", {"used": 0, "total": 0, "pct": 0})},
        # profile 历来是"当前方案名"字符串(网页端依赖它, 不能改类型);
        # profile_name 是契约里的正式名, Windows 侧 profile 是对象 + profile_name 是字符串
        "profile": name,
        "profile_name": name,
        "lightweight": MON.lightweight,
        "dsh_stale_lock": DSH.stale_lock_present(),
        # llama.cpp 预编译后端: 生效值 / 自动探测值 / 方案里的显式选择(""=自动)。
        # Windows 侧把同名三个字段放进 profile 对象里(那边 profile 是对象, 这边历来是字符串),
        # 跨端脚本按 profile 的类型取即可, 字段名一致(见 docs/API-CONTRACT.md)。
        "backend": toolchain.resolve_backend(prof),
        "backend_auto": toolchain.backend_preference(),
        "backend_choice": (lambda c: c if c in toolchain.VALID_BACKENDS else "")(
            (prof.get("LlamaBackend") or "").strip().lower()),
        # 与 Windows status 对齐: 局域网共享卡要显示本机 IP
        "lan_ip": _lan_ipv4(),
        "vram_breaker": _breaker_state(prof),
    }


def _lan_ipv4():
    """第一个非环回 IPv4(CS LanIPv4 同语义; 取不到回退 127.0.0.1)。"""
    try:
        import socket
        infos = socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET)
        for fam, _t, _p, _c, sa in infos:
            if not sa[0].startswith("127."):
                return sa[0]
    except Exception:
        pass
    # 主机名解析不到时的兜底: 开一个不发包的 UDP socket 让内核选默认路由出口地址
    try:
        import socket
        sk = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sk.connect(("10.255.255.255", 1))
            return sk.getsockname()[0]
        finally:
            sk.close()
    except Exception:
        return "127.0.0.1"


def _breaker_state(prof):
    """熔断当前值(Windows breaker 端点同形): type 用 pct/gb。"""
    return {"enabled": bool(prof.get("VramBreakerEnabled")),
            "type": "gb" if int(prof.get("VramBreakerType") or 0) == 1 else "pct",
            "value": prof.get("VramBreakerValue", 90.0),
            "triggered": bool(MON.breaker_triggered)}


def api_breaker_get(_body):
    _, prof = current_profile()
    return _breaker_state(prof)


def api_breaker_set(body):
    """设置熔断(Windows breaker POST 同语义): 即时生效但不自动落盘。"""
    _, prof = current_profile()
    if not isinstance(body, dict) or not body:
        return {"error": "至少给一个字段： enabled / type(pct|gb) / value"}
    unknown = [k for k in body if k not in ("enabled", "type", "value")]
    if unknown:
        return {"error": "未知字段： %s(可用 enabled / type / value)" % ", ".join(unknown)}
    if "enabled" in body and not isinstance(body["enabled"], bool):
        return {"error": "enabled 必须是布尔", "code": 400}
    if "type" in body:
        t = str(body["type"]).strip().lower()
        if t in ("percent",):
            t = "pct"
        if t not in ("pct", "gb"):
            return {"error": "type 仅支持 pct|gb"}
        prof["VramBreakerType"] = 1 if t == "gb" else 0
    if "value" in body:
        try:
            v = float(body["value"])
        except (TypeError, ValueError):
            return {"error": "阈值需为正数"}
        if not (v > 0) or v != v:
            return {"error": "阈值需为正数"}
        prof["VramBreakerValue"] = v
    if "enabled" in body:
        prof["VramBreakerEnabled"] = body["enabled"]
    out = _breaker_state(prof)
    out["note"] = "已即时生效(熔断判定用新值); 要长期保存请再调 config/save"
    return out


def api_profiles(_body):
    """方案列表(Windows profiles 同形): current / names / configs。"""
    return {"current": CONFIG.get("CurrentProfile"), "names": list((CONFIG.get("Profiles") or {}).keys()),
            "configs": CONFIG.get("Profiles") or {}}


def api_profiles_use(body):
    """切换当前方案(Windows profiles/use 同语义): 只改指针并落盘, 界面下次 bootstrap 即生效。"""
    name = (body.get("name") if isinstance(body, dict) else "") or ""
    name = str(name).strip()
    if not name:
        return {"error": "缺 {\"name\":\"方案名\"}"}
    names = list((CONFIG.get("Profiles") or {}).keys())
    if name not in names:
        return {"error": "方案不存在： %s; 可用： %s" % (name, ", ".join(names))}
    CONFIG["CurrentProfile"] = name
    persist_config()
    HUB.log("[方案] 已切换当前方案: %s" % name)
    return {"ok": True, "current": name, "profile_name": name}


def api_dsh_status(_body):
    """DSH 状态(Windows dsh/status 同形): running / status / pid / dir / url。"""
    pid = DSH.tracker.pid if DSH.tracker is not None else (DSH.proc.pid if DSH.proc is not None else None)
    return {"ok": True, "running": bool(DSH.running), "status": DSH.status, "pid": pid,
            "dir": _dsh_dir_of(current_profile()[1]),
            "url": "http://127.0.0.1:%d" % DSH_PORT, "rebuilding": DSH.rebuild_running()}


def api_llama_raw(body):
    """直连 llama API 透传(Windows llama/raw 同语义): path=slots|props|health, 超时 8s。"""
    path = str((body or {}).get("path") or "slots").strip().strip("/")
    if path not in ("slots", "props", "health"):
        return {"error": "path 仅支持 slots|props|health"}
    port = LLAMA.api._active_port
    if not port:
        return {"error": "llama API 当前不在线(无活动端口)"}
    try:
        import urllib.request
        req = urllib.request.Request("http://127.0.0.1:%d/%s" % (port, path),
                                     headers={"Authorization": "Bearer no-key"})
        with urllib.request.urlopen(req, timeout=8) as r:
            raw = r.read(8 * 1024 * 1024)
            ctype = (r.headers.get("Content-Type") or "").lower()
    except Exception as ex:
        return {"error": "llama /%s 不可达： %s" % (path, ex)}
    data = raw.decode("utf-8", "replace")
    if "json" in ctype or path in ("slots", "props"):
        try:
            data = json.loads(data)
        except ValueError:
            pass
    return {"ok": True, "port": port, "path": path, "data": data}


def api_dsh_backup(body):
    """备份插件环境(Windows dsh/backup 同语义): 只读磁盘, DSH 运行中也可做; 任务化。
    body: {profile?, out?, inspect?} —— 带 inspect=<zip> 时只读备份包摘要供确认框显示。"""
    body = body if isinstance(body, dict) else {}
    if body.get("inspect"):
        try:
            info = dshbackup.inspect_archive(str(body["inspect"]))
        except Exception as ex:
            return {"error": str(ex)}
        if not info.get("ok"):
            return {"error": info.get("error") or "备份包无法识别"}
        return {"ok": True, "info": info}
    profile = str(body.get("profile") or compat.DEFAULT_PROFILE or "web")
    out = str(body.get("out") or "").strip()
    if not out:
        docs = os.path.join(os.path.expanduser("~"), "Documents")
        base = docs if os.path.isdir(docs) else os.path.expanduser("~")
        out = os.path.join(base, "DSH-plugin-backup-%s-%s.zip" % (profile, time.strftime("%Y%m%d-%H%M%S")))
    dsh_dir = _dsh_dir_of(current_profile()[1])
    def job(jl):
        ok, msg = dshbackup.backup_environment(profile, out, jl, dsh_dir=dsh_dir)
        return {"ok": ok, "msg": msg, "path": out if ok else ""}
    return {"job": run_job("dsh-backup", job)}


def api_dsh_restore(body):
    """恢复插件环境(Windows dsh/restore 同语义): 需先停止 DSH; 任务化; 先整包校验再落盘。"""
    body = body if isinstance(body, dict) else {}
    zip_path = str(body.get("zip") or "").strip()
    if not zip_path:
        return {"error": "缺 {\"zip\":\"备份包路径\"}"}
    if DSH.running or DSH.status.startswith("running"):
        return {"error": "DSH 运行中，请先停止再恢复。", "code": "dsh_running"}
    profile = str(body.get("profile") or compat.DEFAULT_PROFILE or "web")
    dsh_dir = _dsh_dir_of(current_profile()[1])
    def job(jl):
        ok, msg = dshbackup.restore_environment(profile, zip_path, jl, dsh_dir=dsh_dir)
        return {"ok": ok, "msg": msg, "completed": bool(ok)}
    return {"job": run_job("dsh-restore", job)}


def api_window(body):
    """窗口可见性(Windows window 同语义): hide/minimize 落成轻量化(托盘常驻由 tray.py 自管);
    show 无控制通道, 如实拒绝。"""
    action = str((body or {}).get("action") or "").strip().lower()
    if action not in ("show", "hide", "minimize"):
        return {"error": "action 仅支持 show|hide|minimize"}
    if action == "show":
        # 托盘由 tray.py 独立管理(用户的常驻设计), 服务端没有唤起窗口的通道: 如实拒绝
        return {"ok": False, "error": "无托盘控制通道， 不能从服务端唤起窗口；请点托盘图标「显示主窗口」"}
    was = MON.lightweight
    r = api_lightweight({"on": True})
    if r.get("ok") is False:
        return r
    return {"ok": True, "window_visible": False, "minimized": True, "tray_mode": True, "was_tray_mode": was}


def api_snapshot(body):
    """监测页截图(CS Snapshot_Click 同语义): 页面把监测区矩形发来, 服务写标记,
    窗口壳(client.py, WebKit)轮询到即用原生快照裁剪成 PNG 存「图片」目录。"""
    body = body if isinstance(body, dict) else {}
    if body.get("poll"):        # 前端 api() 一律 POST: 轮询也走这里
        return api_snapshot_poll(body)
    try:
        rect = {k: float(body.get(k) or 0) for k in ("x", "y", "w", "h")}
    except (TypeError, ValueError):
        return {"error": "矩形参数非法"}
    if rect["w"] <= 0 or rect["h"] <= 0:
        return {"error": "监测区尺寸为 0(请先切到监测页)"}
    rect["ts"] = time.strftime("%Y%m%d-%H%M%S")
    try:
        with open(os.path.join(_marker_dir(), "snapshot"), "w", encoding="utf-8") as f:
            json.dump(rect, f)
    except OSError as ex:
        return {"error": "写截图请求标记失败: %s" % ex}
    return {"ok": True, "queued": True}


def api_snapshot_poll(_body):
    """截图结果轮询: 窗口壳写回结果标记, 读到即清。done=False 表示仍在等(或无窗口壳)。"""
    p = os.path.join(_marker_dir(), "snapshot-result")
    if not os.path.isfile(p):
        return {"ok": True, "done": False}
    try:
        with open(p, encoding="utf-8") as f:
            res = json.load(f)
        os.remove(p)
    except Exception as ex:
        return {"ok": True, "done": False}
    # ok 用窗口壳的结果(失败时 ok=False + error), 服务层只负责"已完成"
    res["done"] = True
    return res


def _marker_dir():
    d = os.path.join(tempfile.gettempdir(), "llamadsh-%d" % os.getuid())
    os.makedirs(d, mode=0o700, exist_ok=True)
    return d


def api_diag(_body):
    """诊断文本(Windows AppLog.BuildDiagnostics 同语义): 版本/BootId/系统/日志目录 +
    run/error/crash 各末 40 行(全部脱敏)。供「📋 复制诊断」。"""
    lines = ["=== LlamaDSH Launcher 诊断信息 ===",
             "时间: " + time.strftime("%Y-%m-%d %H:%M:%S"),
             "程序版本: %s  本次启动: %s" % (APP_VERSION, HUB.boot),
             "系统: %s" % platform.platform(),
             "运行时: Python %s" % platform.python_version(),
             "日志目录: %s" % applog.LOG_DIR]
    for name in ("run.log", "error.log", "crash.log"):
        p = os.path.join(applog.LOG_DIR, name)
        lines.append("")
        if not os.path.isfile(p):
            lines.append("--- %s: (无此文件, 整节省略) ---" % name)
            continue
        lines.append("--- %s 末 40 行 ---" % name)
        try:
            with open(p, "rb") as f:
                f.seek(0, os.SEEK_END)
                size = f.tell()
                f.seek(max(0, size - 128 * 1024))
                tail = f.read().decode("utf-8", "replace").splitlines()[-40:]
        except OSError as ex:
            tail = ["(读取失败: %s)" % ex]
        for ln in tail:
            lines.append(applog.redact(ln))
    return {"ok": True, "text": "\n".join(lines)}


def api_logs(body):
    """运行日志读取: 游标(after)与尾部(n)两种口径同用一个端点, 另有 level/grep 过滤。

    Windows 侧是 GET /api/logs?n=200(纯尾部), Linux 侧历来是 POST {"after":N}(增量游标)。
    调用方(双端互查的脚本、cli)不该为同一个端点写两套分支, 所以两个参数都收:
    给了 n 就按"尾部 N 条"取(仍走同一个 seq 计数器, 返回结构不变: lines 带 seq/level/text),
    这样 n 与 after 也能叠用 = "游标之后的尾部 N 条"(与 Windows 的 after 分支同口径)。

    level(error/warn/info, 大小写不敏感;省略或 all = 不过滤)与 grep(子串, 大小写不敏感)
    必须先过滤再截尾部 N 条, 否则命中行会在过滤前就被截掉。
    boot / seq_first_available / gap 是给轮询客户端的: seq 每次进程启动都从 1 重来,
    客户端手上的 after 是上一轮的大数时会永久返回空且不报错 —— 比对 boot 就知道重启过了。
    """
    try:
        after = int(body.get("after") or 0)
    except (TypeError, ValueError):
        after = 0
    n = body.get("n")
    if n is None:
        limit = 400
    else:
        # 上限 2000 与 Windows 同口径(环形缓冲本身也只有 2000 条)
        try:
            limit = max(1, min(int(n), 2000))
        except (TypeError, ValueError):
            limit = 200
    want = str(body.get("level") or "").strip().upper()
    if want == "WARNING":                      # Windows 侧同口径: WARNING 归一成 WARN
        want = "WARN"
    needle = str(body.get("grep") or "")
    low = needle.lower()
    items, _ = HUB.since(after, HUB.RING_SIZE)   # 先拿游标之后的全部, 过滤后再截尾部
    kept = [it for it in items
            if (not want or want == "ALL" or it[1] == want)
            and (not needle or low in it[2].lower())]
    if len(kept) > limit:
        kept = kept[-limit:]
    first_avail = HUB.seq_first_available()
    return {"lines": [{"seq": s, "level": lv, "text": t} for s, lv, t in kept],
            "count": len(kept),
            "after": (kept[-1][0] if kept else after),
            "boot": HUB.boot,
            "ring": HUB.RING_SIZE,
            "seq_first_available": first_avail,
            # 游标落在现存缓冲之前 = 中间的行已被挤出环(重启另看 boot)。
            # after=0 是"我是新客户端, 给我环里现存的全部", 不是陈旧游标 —— 曾经这里
            # 不分 after=0 一律报 gap, 环滚过一轮后每开一个窗口(托盘恢复/网页直开)都
            # gap=True, 前端 pollLogs 归零重收 → 下一拍又 gap → 永久清屏, 日志区永远空白。
            "gap": 0 < after < first_avail - 1}


def api_logs_clear(_):
    HUB.ring.clear()
    HUB.log("[日志] 已清空(历史见 run.log)")
    return {"ok": True}


def api_open_logs(_):
    try:
        subprocess.Popen(["xdg-open", applog.LOG_DIR],
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        return {"ok": True}
    except Exception as ex:
        return {"error": str(ex)}


def _open_external(url):
    """交系统默认浏览器打开(仅 http/https), 返回是否成功交出去。

    "打开 Web" 这类动作必须由**服务端**做, 不能只靠前端 window.open ——
    主窗口是 WebKit2 客户端, 未处理 create 信号时 window.open 会被静默吞掉,
    表现就是"按钮点了没反应"(而在浏览器里打开同一页面时它又能用, 所以只改一边不够)。
    """
    if not url.startswith(("http://", "https://")):
        return False
    try:
        if webbrowser.open(url):
            return True
    except Exception:
        pass
    try:  # 无 $BROWSER/部分桌面下 webbrowser 会失败, xdg-open 兜底
        p = subprocess.Popen(["xdg-open", url], stdin=subprocess.DEVNULL,
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        time.sleep(0.6)
        return p.poll() is None or p.returncode == 0
    except Exception:
        return False


def _dsh_shell_binary():
    """桌面壳(dsh-desktop-tauri)二进制探测: $LLAMADSH_DSH_SHELL → ~/.local/bin →
    仓库开发树 src-tauri/target/release(cargo crate 根在 src-tauri/)。找不到/不可执行
    返回 None(调用方回退浏览器)。
    不做版本协商 —— attach 模式的协议只有一个环境变量, 新旧壳都认。"""
    candidates = []
    env_p = (os.environ.get("LLAMADSH_DSH_SHELL") or "").strip()
    if env_p:
        candidates.append(env_p)
    candidates.append(os.path.expanduser("~/.local/bin/dsh-desktop-tauri"))
    # 构造时就 normpath: join 不折叠 os.pardir, 带字面 ".." 的原串要 kernel 真 traversal
    # 才解得开(中间目录不存在即 ENOENT, isfile 假阴); 归一后 lexically 就对。
    candidates.append(os.path.normpath(os.path.join(
        os.path.dirname(os.path.abspath(__file__)),
        # cargo crate 根在 src-tauri/, 产物落 <repo>/dsh-desktop-tauri/src-tauri/target/release/
        # (顶层 target/ 不存在)——少这一段曾致活体探测恒 None 静默回退(485ddbf 后真机坐实)。
        os.pardir, "dsh-desktop-tauri", "src-tauri", "target", "release", "dsh-desktop-tauri")))
    for c in candidates:
        try:
            if c and os.path.isfile(c) and os.access(c, os.X_OK):
                return c
        except Exception:
            continue
    return None


def _dsh_open_via():
    """界面方式(Linux 语义=显示通道): "web"=只走系统浏览器; 其余(缺失/非法值归一)=
    桌面壳优先、浏览器兜底。字段是 Linux 独有的 DshOpenVia("shell"/"web"), 不复用
    Windows 的 DshFront——那是宿主拓扑语义(0=壳自起 3090 host), 同名会被 Windows 侧
    误读成拓扑; Windows 的 Extra 机制会把这个字段原样保留写回, 互不干扰。"""
    _, prof = current_profile()
    return "web" if str((prof or {}).get("DshOpenVia") or "").strip().lower() == "web" else "shell"


def _open_dsh(url, force=None):
    """桌面壳优先打开 DSH(attach 模式), 不可用/拉起失败回退系统浏览器。

    force: "shell"/"browser" 强制本次通道(前端「打开桌面壳」「打开 Web」两按钮各显式
    传一个, 不受界面方式下拉影响); None 按当前方案 DshOpenVia(界面方式, 仅影响
    启动/重启后的自动打开; 旧脚本不传参同走此支)。

    返回 (opened, via), via ∈ {"shell", "browser"} —— 日志/响应用来说明实际通道。
    URL(可能带启动令牌)只经环境变量 DSH_TAURI_ATTACH_URL 传给壳进程: cmdline
    全局可读(/proc/pid/cmdline), environ 仅同用户可读, 与启动器自身同信任级;
    令牌绝不进 argv/返回值/日志(壳自身日志另经 redact_secrets 脱敏)。壳的
    stdout/stderr 落 ~/.dsh_launcher_logs/dsh_shell.log 供排障; 拉起后 0.5s
    存活检查捕捉"缺库/不兼容立即退出"—— 死了就回退浏览器, 不让用户对着没
    动静的桌面干等。"""
    if force == "browser" or (force is None and _dsh_open_via() == "web"):
        # 强制 browser 或界面方式=Web: 连壳都不探, 直接交系统浏览器——确定性通道。
        return _open_external(url), "browser"
    shell = _dsh_shell_binary()
    if shell is not None:
        try:
            os.makedirs(applog.LOG_DIR, exist_ok=True)
            with open(os.path.join(applog.LOG_DIR, "dsh_shell.log"), "ab") as lf:
                p = subprocess.Popen(
                    [shell], stdin=subprocess.DEVNULL, stdout=lf, stderr=lf,
                    env={**os.environ, "DSH_TAURI_ATTACH_URL": url},
                    start_new_session=True)
            time.sleep(0.5)   # 立即死亡探测: 坏二进制 <0.1s 就退; 健康 attach 壳不会自退
            if p.poll() is None:
                return True, "shell"
            # 即死留痕(审查修): stderr 已重定向进 dsh_shell.log, 这里补一条 run.log
            # 记录退出码——否则排障只看见"已交系统浏览器", 不知壳被试过且秒退。
            HUB.log("[DSH] 桌面壳拉起后立即退出(rc=%s), 详见 dsh_shell.log, 已回退系统浏览器"
                    % p.returncode)
        except Exception as e:
            # 拉起失败(权限/OSError) → 浏览器兜底, 端点不炸; 但留痕不再零线索
            # (审查修)。异常文本只含路径/errno, 不含 env 值——令牌安全, HUB.log
            # 自身另过脱敏。
            HUB.log("[DSH] 桌面壳拉起失败 (%s: %s), 已回退系统浏览器"
                    % (type(e).__name__, e))
    return _open_external(url), "browser"


def api_open_dsh(body):
    """与 Windows 版 OpenDsh_Click 同语义: 由程序把 DSH 首页交桌面壳(attach 模式)
    或系统浏览器, 响应带 via 字段说明实际通道。请求体可带 `{"via":"shell"|"browser"}`
    强制本次通道(前端两按钮各传一个); 缺失/非法值跟随界面方式 DshOpenVia。

    令牌墙(交接项4): 本会话由启动器 spawn 且 boot log 有令牌横幅时, 用带 `?token=` 的 URL
    打开(越过登录墙); 接管/外部 DSH 或横幅未落盘则回退裸 URL。令牌只经服务端通道交给
    打开方 —— 壳走环境变量(仅同用户可读), 浏览器兜底沿用既有 webbrowser/xdg-open 口径;
    **不**进返回值/日志 —— 响应里的 url 给前端展示用, 带令牌会进 WebKit2
    历史/缓存与 run.log, 等于把凭据摊给用户可粘贴的地方。"""
    force = str((body or {}).get("via") or "").strip().lower()
    if force not in ("shell", "browser"):
        force = None   # 缺失/非法: 跟随界面方式(自动打开链与旧脚本走此支)
    url, had_token = DSH.dsh_web_url()
    opened, via = _open_dsh(url, force)
    bare = "http://127.0.0.1:%d" % DSH_PORT
    if opened:
        verb = "已用桌面壳打开" if via == "shell" else "已交系统浏览器打开"
    else:
        verb = "打开失败"
    HUB.log("[DSH] %s Web: %s%s" % (verb, bare, "(已附启动令牌)" if had_token else ""))
    return {"url": bare, "opened": opened, "token_appended": had_token, "via": via}


def api_dsh_open_via(body):
    """界面方式切换(🖥 桌面壳 / 🌐 Web, 前端 selDshOpenVia): 写当前方案 DshOpenVia
    并持久化; open/dsh 与就绪自动打开读该字段。非法值拒绝且不写(fail-closed: 宁可
    保持旧通道, 不写进未知值)。语义与 Windows ComboDshFront 不同: Linux 宿主恒由
    启动器起与管理, 壳只是 attach 窗口, 本字段只决定显示通道。"""
    v = str((body or {}).get("via") or "").strip().lower()
    if v not in ("shell", "web"):
        return {"ok": False, "error": 'via 只接受 "shell" / "web"'}
    name, prof = current_profile()
    prof["DshOpenVia"] = v
    CONFIG["Profiles"][name] = prof
    persist_config()
    HUB.log("[DSH] 界面方式已切换为: %s" % ("桌面壳" if v == "shell" else "Web(系统浏览器)"))
    return {"ok": True, "via": v, "profile_name": name}


_SHUTDOWN_LATCH = threading.Lock()
_SHUTTING_DOWN = False
# 收尾看门狗: 必须比 stop() 的最坏合法路径(≈32s)长, 又必须比"用户能忍"短。
# 与 tray.py 兜底 SIGTERM 后的等待窗共用同一个数量级, 别让两侧互相误判。
_EXIT_WATCHDOG_S = 45


def _stop_all_and_exit(tag, stop_services=True):
    """停 llama.cpp 与 DSH、交代在途任务, 然后结束服务进程。

    **所有**退出路径都必须走这里: 以前 Ctrl+C 与 SIGTERM 直接杀进程, llama.cpp 与 DSH
    就成了没人管的孤儿, DSH 还留下 stale lock, 下次启动表现为撞端口"启动失败"。

    stop_services=False(只来自 /api/quit {"stop_services":false})时**不碰** llama.cpp 与
    DSH, 只结束服务自己 —— 与 Windows 侧 quit 同一口径。这时看门狗也不再预备补杀那些
    PID, 否则"不停服务退出"会变成"照样把它们杀掉"。

    幂等 + 看门狗(两条都是 review 找出来的):
    · 连按两次 Ctrl+C、托盘 45s 后补发的 SIGTERM、前端重复点"关闭服务并退出"都会二次
      进入这里; 两个收尾线程并发跑 kill + os._exit 会互相打断 —— 先退出的一方掐掉
      另一方正在进行的 SIGKILL, 恰好又造出孤儿。故第二次直接返回。
    · stop() 内部可能卡在 ss/lsof(各 10s)或坏掉的 IO 上, 那样进程永不退出, 托盘只能
      干等。故挂一个看门狗兜底(托盘那侧会按 PID 复核并把残留点名)。
    """
    global _SHUTTING_DOWN
    with _SHUTDOWN_LATCH:
        if _SHUTTING_DOWN:
            return
        _SHUTTING_DOWN = True
    # 停之前把 PID 抄下来: 看门狗到点时要**补杀**再退出, 不能只 os._exit。
    # (C# Window_Closing 9237-9246 同语义: "Shutdown 不等后台线程池", 退出前按记录
    #  的 PID 同步补杀; 只 _exit 等于把 stop() 打断在途的那一半留下当孤儿。)
    svc_pids = []
    if stop_services:
        for runner in (LLAMA, DSH):
            for handle in (getattr(runner, "proc", None), getattr(runner, "tracker", None)):
                pid = getattr(handle, "pid", None)
                if pid:
                    svc_pids.append(int(pid))

    def _watchdog_fire():
        try:
            HUB.log("[退出] ⚠ 收尾超过 %d 秒仍未完成, 补发 SIGKILL 并强制退出: %s"
                    % (_EXIT_WATCHDOG_S,
                       svc_pids or ("未记录 PID" if stop_services else "本次不停服务")))
            for pid in svc_pids:
                try:
                    victims = procman.child_pids(pid)
                except Exception:
                    victims = None
                if victims is None:       # 整树枚举不出来(root 属主): 只能点名根 PID
                    victims = []
                if pid not in victims:
                    victims.append(pid)
                for q in victims:
                    try:
                        os.kill(q, signal.SIGKILL)
                    except OSError:
                        pass
        except Exception:
            pass
        os._exit(1)

    # 看门狗预算必须**大于** stop() 的最坏合法路径: llama 侧 ss 查端口 10s + 杀树 3s,
    # DSH 侧杀树 3s + sudo kill 15s + 复核 0.6s ≈ 32s。以前取 30s 会在 sudo 还在途时
    # 抢先 os._exit —— 拦腰打断一次"正常但慢"的收尾, 恰好留下活着的 DSH。
    watchdog = threading.Timer(_EXIT_WATCHDOG_S, _watchdog_fire)
    watchdog.daemon = True
    watchdog.start()
    if stop_services:
        for name, runner in (("llama.cpp", LLAMA), ("DSH", DSH)):
            try:
                runner.stop()
            except Exception as ex:
                HUB.log("[%s] 停止 %s 失败: %s" % (tag, name, ex))
    else:
        HUB.log("[%s] 按要求**不**停止 llama.cpp 与 DSH: 它们继续运行, 由后续实例接管" % tag)
    try:
        with JOB_LOCK:                 # 直接迭代 JOBS 会和 run_job 的插入/pop 竞态
            snapshot = dict(JOBS)     # (RuntimeError 被下面吞掉 → 警告静默消失)
        busy = ["%s(#%s)" % (j["name"], k) for k, j in snapshot.items()
                if j["status"] == "running"]
    except Exception:
        busy = []
    # 插件安装/卸载/升级是**同步**跑在 HTTP 线程里的 pnpm 写操作, 不在 JOBS 里 ——
    # 而这恰恰是收尾时最危险的一种"在途"(把 package.json 写到一半就没了)。
    try:
        busy += compat.inflight_ops()
    except Exception:
        pass
    if busy:
        HUB.log("[%s] ⚠ 仍有任务在进行(%s); 后台任务以独立会话启动会自行跑完, "
                "但 pnpm 写依赖如果在中途被打断, 请到插件列表重新审计一次"
                % (tag, ", ".join(busy)))
    HUB.log("[%s] 服务进程退出" % tag)
    try:
        sys.stdout.flush()
    except Exception:
        pass
    watchdog.cancel()      # 正常收尾完成: 别让已经排好的看门狗在 os._exit 前抢跑
    os._exit(0)


def _quit_stop_services(body):
    """`stop_services` 的取值口径: **只有 JSON true 算 true**, 缺省也是 true。

    与 Windows 侧 AgentQuitOp 同一判定(`v.ValueKind == JsonValueKind.True`): 传 false 只结束
    服务进程, llama.cpp 与 DSH 继续跑(下次启动按 PID/端口接管)。之所以不收 `1`/`"true"`,
    是因为那样两端会得出相反结论(Windows 一律按 false)。
    """
    if isinstance(body, dict) and "stop_services" in body:
        return body["stop_services"] is True
    return True


def api_shutdown(body):
    """退出端点: 契约名是 `quit`, `shutdown` 是保留别名(旧托盘/脚本在用)。

    先把响应送达再动手(0.8s): 否则调用方只看到连接断开,
    分不清是"退出成功"还是"请求失败"。
    """
    stop = _quit_stop_services(body)
    HUB.log("[退出] 关闭服务并退出(stop_services=%s): %s"
            % ("true" if stop else "false",
               "停止 llama.cpp 与 DSH…" if stop else "两个服务保持运行…"))
    threading.Timer(0.8, _stop_all_and_exit, ("退出", stop)).start()
    return {"ok": True, "stopping": True, "stop_services": stop,
            "msg": "正在退出(stop_services=%s)" % ("true" if stop else "false")}


def api_convert_start(body):
    """独立触发 safetensors 转换(不自动启动)。"""
    d = (body.get("dir") or "").strip().strip('"')
    outtype = body.get("outtype") or "f16"
    ok = CONVERTER.start(d, outtype, lambda p: HUB.log("[转换] 结束: %s" % p))
    return {"ok": bool(ok), "error": None if ok else "转换未能启动(详见运行日志)"}


def api_browse(body):
    """服务端目录浏览(替代 WPF OpenFileDialog/FolderBrowserDialog)。"""
    p = (body.get("path") or os.path.expanduser("~")).strip()
    if not os.path.isdir(p):
        p = os.path.dirname(p) or os.path.expanduser("~")
    p = os.path.abspath(p)
    dirs, files = [], []
    try:
        for e in sorted(os.scandir(p), key=lambda x: (not x.is_dir(), x.name.lower())):
            if e.is_dir():
                dirs.append(e.name)
            elif e.is_file():
                try:
                    sz = e.stat().st_size
                except OSError:
                    sz = 0
                files.append({"name": e.name, "size": sz})
    except OSError as ex:
        return {"error": str(ex), "path": p}
    drives = ["/"] + sorted(set(mountpoint for mountpoint in _mounts()))
    return {"path": p, "dirs": dirs[:400], "files": files[:500],
            "files_truncated": len(files) > 500, "roots": drives}




def _mounts():
    try:
        with open("/proc/mounts") as f:
            for ln in f:
                parts = ln.split()
                # and 优先级高于 or: 长度守卫必须括住全部分支
                if len(parts) > 1 and (parts[1].startswith("/media") or parts[1] == "/" or parts[1].startswith("/home")):
                    yield parts[1]
    except OSError:
        return




def api_lightweight(body):
    """轻量化模式开关(客户端最小化到托盘时调用)。

    两端统一语义(契约 §3.4): `{"on": true/false}`=显式设定; `{"toggle": true}`=翻转当前;
    两者都不带 → 明确报错, 不再默认关(Linux 旧行为 bool()→关, 与 Windows 默认翻转相反)。
    非布尔的 on/toggle 已在入口被 _body_shape_error 挡成 400。
    """
    on = body.get("on")
    if isinstance(on, bool):
        MON.lightweight = on
    elif body.get("toggle") is True:
        MON.lightweight = not MON.lightweight
    else:
        return {"ok": False, "lightweight": MON.lightweight,
                "error": "需要 on(true/false) 或 toggle(true) 之一(见 API-CONTRACT §3.4)"}
    HUB.log("[轻量化] %s(采样间隔: %s)" % (
        "开——后台低频保活" if MON.lightweight else "关——恢复正常监控",
        "无服务 60s / 有服务 30s" if MON.lightweight else "3s"))
    return {"lightweight": MON.lightweight,
            "llama_status": LLAMA.status, "dsh_status": DSH.status}


def api_monitor(body):
    """监测页快照(3s 轮询)。打点 monitor_visible 以启用 3s 快速采样。

    打点同时记下时刻: 页面关掉时那句 visible:false 不一定发得出(卸载时的 fetch 不可靠),
    粘滞的 True 会让 30s 空转档与轻量化都进不去 —— 采样端按 8s 时效判定(见 Monitor._watched)。

    visible 缺省/为 null 一律按"在看"(True); 传了非布尔已在入口被 _body_shape_error 挡成 400。
    """
    vis = body.get("visible")
    MON.monitor_visible = True if vis is None else vis
    MON.monitor_seen_at = time.time() if MON.monitor_visible else 0.0
    # 契约别名(不改 Linux 原有键, 只补): Windows 侧历史序列字典叫 hist、时间戳给 ISO-8601 UTC,
    # Linux 侧历来叫 hists、只给 epoch。跨端脚本要的是"同一个名字都能取到", 所以两个都发。
    # 浅拷贝: MON.snapshot 是监控线程反复替换的活动对象, 就地加键会与之竞态。
    out = dict(MON.snapshot)
    if "hists" in out and "hist" not in out:
        out["hist"] = out["hists"]
    ts = out.get("sampled_at")
    if ts and "sampled_at_utc" not in out:
        out["sampled_at_utc"] = _utc_iso(ts)
    return out


def api_args_map(body):
    """逐参数真实启动参数回显(48a9a2f)。"""
    prof = _resolve_profile(body)
    sync_active_profile()
    return {"flag_args": LLAMA.args_map(prof)}


# ------------------------------------------------ Toolchain / Node API ----

def _active_variant_profile():
    name, prof = current_profile()
    return prof


def api_toolchain_variants(_):
    prof = _active_variant_profile()
    toolchain.ensure_default_variant(prof)
    out = []
    for v in prof.get("LlamaVariants") or []:
        vd = v.get("Dir") or ""
        installed = bool(toolchain.find_llama_server_exe(vd))
        lb = (toolchain.local_build(vd) if installed else None) or v.get("Build") or None
        out.append({"name": v.get("Name", ""), "repo": v.get("Repo", ""),
                    "dir": vd, "installed": installed,
                    "local_build": lb,
                    # 后端以目录里实际装的为准(CS DetectBackend); 登记时记下的作兜底
                    "backend": toolchain.detect_backend(vd) or (v.get("Backend") or ""),
                    "git_checkout": bool(vd and toolchain.inside_git_checkout(vd))})
    active = prof.get("ActiveLlamaVariant")
    if not active and out:
        active = out[0]["name"]
    _, prof0 = current_profile()
    return {"variants": out, "active": active, "running": bool(LLAMA.running),
            "backend": toolchain.resolve_backend(prof0),
            "backend_auto": toolchain.backend_preference(),
            "backend_choice": (prof0.get("LlamaBackend") or "").lower(),
            "gpu_name": monitor.gpu_friendly_name()}


def api_toolchain_switch(body):
    name = body.get("name") or ""
    _, prof = current_profile()
    if LLAMA.running:
        return {"error": "Llama 服务运行中,请先停止再切换变体"}
    ok, msg, _d = toolchain.switch_variant(prof, name)
    if ok:
        persist_config()
        HUB.log("[变体] " + msg)
    return {"ok": ok, "msg": msg, "error": None if ok else msg}


def api_toolchain_remove(body):
    name = body.get("name") or ""
    _, prof = current_profile()
    # running 守卫(2026-12-06 双端审查): switch/add_installed/install/update 都有, 唯独 remove 漏了——
    # 运行中删掉激活变体, 下面把 LlamaDir 当场切到列表第一项, 配置与脚下进程指向脱节
    if LLAMA.running:
        return {"error": "Llama 服务运行中,请先停止再移除变体"}
    vs = prof.get("LlamaVariants") or []
    if len(vs) <= 1:
        return {"error": "至少保留一个变体(只移除列表项,不删磁盘文件)"}
    victim = next((x for x in vs if x.get("Name") == name), None)
    if victim is None:
        return {"error": "变体不存在: %s" % name}
    prof["LlamaVariants"] = [x for x in vs if x.get("Name") != name]
    if prof.get("ActiveLlamaVariant") == name:
        rest = prof["LlamaVariants"][0]
        prof["ActiveLlamaVariant"] = rest.get("Name")
        prof["LlamaDir"] = rest.get("Dir") or ""
    persist_config()
    HUB.log("[变体] 已移除列表项: %s(目录文件保留)" % name)
    return {"ok": True}


def api_toolchain_parse_repo(body):
    r = toolchain.parse_repo_input(body.get("url") or "")
    if not r:
        return {"error": "无法识别仓库链接(支持 主页/.git/tree/releases 深链/裸 owner/repo)"}
    owner, name = r.split("/", 1)
    _, prof = current_profile()
    return {"repo": r, "name": name,
            "dir": toolchain.suggest_variant_dir(prof.get("LlamaDir"), owner),
            "backend": toolchain.backend_preference()}


def api_toolchain_install(body):
    _, prof = current_profile()
    if LLAMA.running:
        return {"error": "Llama 服务运行中,请先停止再安装变体"}
    repo_input = body.get("repo") or body.get("url") or ""
    name = (body.get("name") or "").strip()
    dir_ = (body.get("dir") or "").strip()
    # 登记矛盾闸(层4½): fork 家族名 × 官方仓库不得登记(下载完成后才拒绝就晚了)
    _pr_repo = ""
    if repo_input.strip():
        _pr_repo = toolchain.parse_repo_input(repo_input) or ""
    if toolchain.registration_conflict(name, _pr_repo):
        return {"error": toolchain.conflict_msg(name)}
    # 拒默认覆盖(2026-12-06 双端审查): 「安装新变体」是指向新目录装一份; 指到已有
    # llama-server 的目录=拿新包静默换后端/换来源(toolchain 层只打警告, lineage_check
    # 对没记 TagPrefix 的目录还会放行)。要更新已有安装走变体「更新」(后端锁定)。
    if dir_ and toolchain.find_llama_server_exe(dir_):
        return {"error": "该目录已含 llama-server,「安装新变体」不会覆盖它: %s\n"
                         "更新已有安装请在变体上点「更新」(按目录里实际装的后端取包);\n"
                         "已有目录想另立登记请用「＋ 添加已安装」。" % dir_}
    def job(jl):
        ok, msg = toolchain.install_variant(prof, repo_input, name, dir_, jl)
        if ok:
            persist_config()
            HUB.log("[变体] " + msg.splitlines()[0])
        return {"ok": ok, "msg": msg}
    return {"job": run_job("variant-install", job)}


def api_toolchain_add_installed(body):
    """「＋ 添加已安装」: 把磁盘上已有的 llama.cpp 目录登记为变体(与 Windows 版同语义)。
    目录文件由用户自行管理, 「检查更新」按所填仓库进行; 同名同目录=就地更新仓库指向。"""
    _, prof = current_profile()
    if LLAMA.running:
        return {"error": "Llama 服务运行中,请先停止再添加变体"}
    toolchain.ensure_default_variant(prof)
    dir_ = (body.get("dir") or "").strip()
    name = (body.get("name") or "").strip()
    if not dir_ or not name:
        return {"error": "目录与名称都要填"}
    # 变体目标闸(2026-12-03 同语义): 内部工作目录/外部托管目录不登记 ——
    # 登记成变体后任何一个都能被官方预编译包覆盖(覆盖 LM Studio 管理的后端即损坏)
    foreign, why = toolchain.is_internal_or_foreign_dir(dir_)
    if foreign:
        return {"error": "拒绝登记该目录: %s\n  %s" % (dir_, why)}
    if not toolchain.find_llama_server_exe(dir_):
        return {"error": "所选目录下没有 llama-server(也找过 bin、build/bin 等常见子目录)。\n"
                         "请确认这是解压后的 llama.cpp 程序目录。"}
    repo = ""
    repo_input = (body.get("repo") or "").strip()
    if repo_input:
        pr = toolchain.parse_repo_input(repo_input)
        if not pr:
            return {"error": "仓库无法识别。填 GitHub 仓库链接或 owner/repo,例如 "
                             "https://github.com/PrismML-Eng/llama.cpp 或 PrismML-Eng/llama.cpp"}
        repo = pr
    # 登记矛盾闸(层4½, CS LlamaLineage 同语义): 名字声明 fork 家族 + 仓库官方 =
    # 官方预编译包会覆盖 fork 目录(prism 混装事故的原始形态)
    if toolchain.registration_conflict(name, repo):
        return {"error": toolchain.conflict_msg(name)}
    vs = prof.get("LlamaVariants") or []
    exist = next((x for x in vs if x.get("Name") == name), None)
    if exist is not None:
        if (exist.get("Dir") or "").strip() != dir_:
            return {"error": "已有同名变体但目录不同: %s。请换名,或先移除旧项再添加。" % (exist.get("Dir") or "")}
        if repo:
            exist["Repo"] = repo
        exist["Dir"] = dir_
        msg = "已就地更新变体 %s(仓库 %s)→ %s" % (name, exist.get("Repo") or toolchain.DEFAULT_REPO, dir_)
    else:
        vs.append({"Name": name, "Repo": repo or toolchain.DEFAULT_REPO, "Dir": dir_})
        prof["LlamaVariants"] = vs
        msg = "已添加已安装版本 %s(仓库 %s)→ %s" % (name, repo or toolchain.DEFAULT_REPO, dir_)
    # 扫描本机批量登记(CS Scan 登记语义): 只加进列表, 不切换当前选中的版本
    activate = body.get("activate", True) is not False
    if activate:
        prof["ActiveLlamaVariant"] = name
        prof["LlamaDir"] = dir_
    persist_config()
    HUB.log("[变体] " + msg)
    return {"ok": True, "msg": msg, "dir": dir_, "active": prof.get("ActiveLlamaVariant")}


def api_toolchain_dir_writeback(body):
    """手改 llama 程序目录落进激活变体的 Dir(与 Windows 版 TextChanged 同语义)。

    没有它, 启动用 LlamaDir 而检查更新/更新用变体 Dir 优先, 两端会指向不同目录。
    由前端 inLlamaDir 的 change 事件触发(仅真实用户编辑, 程序化赋值不触发)。"""
    d = (body.get("dir") or "").strip()
    _, prof = current_profile()
    toolchain.ensure_default_variant(prof)
    active = prof.get("ActiveLlamaVariant") or ""
    v = next((x for x in prof.get("LlamaVariants") or [] if x.get("Name") == active), None)
    if v is None or (v.get("Dir") or "") == d:
        return {"ok": True}
    v["Dir"] = d
    persist_config()
    return {"ok": True}


def _pick_variant(body):
    """检查更新/更新用哪个变体: (变体 dict, 名称, 报错文案)。

    传了 name 就按名字找(**引擎管理弹窗里选中的那一行**, CS LlamaManagerWindow 同语义);
    没传取激活变体(主页面「检查更新」按钮)。以前只有"激活变体"一条路: 弹窗里选了 A、
    激活的是 B, 更新就落到 B 头上 —— 更新谁必须由调用方点名。
    """
    _, prof = current_profile()
    toolchain.ensure_default_variant(prof)
    vs = prof.get("LlamaVariants") or []
    name = str((body or {}).get("name") or "").strip()
    if name:
        v = next((x for x in vs if x.get("Name") == name), None)
        if v is None:
            return None, name, "变体不存在: %s(列表可能已变, 请刷新后重试)" % name
        return v, name, ""
    active = prof.get("ActiveLlamaVariant") or ""
    v = next((x for x in vs if x.get("Name") == active), None) or (vs[0] if vs else {})
    return v, (v.get("Name") or active), ""


def _dir_shared_with(prof, v, dir_):
    """与 v 指向同一目录(realpath)的**其它**变体名。共用目录时更新一个=同时改掉其余,
    必须在落盘前点明。"""
    if not (dir_ or "").strip():
        return []
    try:
        rp = os.path.realpath(dir_)
    except OSError:
        return []
    out = []
    for x in prof.get("LlamaVariants") or []:
        xd = (x.get("Dir") or "").strip()
        if x is v or not xd:
            continue
        try:
            if os.path.realpath(xd) == rp:
                out.append(x.get("Name") or "?")
        except OSError:
            continue
    return out

def api_toolchain_check_update(body):
    """按**点名的变体**(没点名=激活变体)的仓库查更新。

    后端(CS LlamaManagerWindow.CheckUpdateAsync 的 Linux 加强): CS 与旧版 Linux 都用
    "手选/显卡自动"的后端去挑更新包; 但已装目录里装的是什么后端是既成事实 —— 2026-12-05
    真机 ROCm 构建的目录, AMD 自动后端是 vulkan, 弹窗写"后端 vulkan", 一点更新就用 Vulkan
    包覆盖 ROCm 安装。这里改为: 目录探测得到后端就按它(来源 detected), 探测不到才回落。
    """
    _, prof = current_profile()
    v, name, err = _pick_variant(body)
    if err:
        return {"error": err}
    repo = v.get("Repo") or toolchain.DEFAULT_REPO
    dir_ = v.get("Dir") or prof.get("LlamaDir") or ""
    installed = bool(toolchain.find_llama_server_exe(dir_))
    if installed:
        backend, backend_src = toolchain.update_backend(dir_, prof)
    else:
        backend, backend_src = toolchain.resolve_backend(prof), "resolved"
    shared = _dir_shared_with(prof, v, dir_)
    # 登记矛盾闸(层4½): 名字是 fork 家族而仓库官方时, 候选会被血缘过滤全数挡光,
    # 落进"误报网络不通"的歧路(CS 同款四处闸之一)——直接拒绝并给重登记指引。
    _gated36 = v.get("Name") or name
    if toolchain.registration_conflict(_gated36, repo):
        HUB.log("[更新] 拒绝检查: 登记矛盾(名=%s, 仓库=%s)" % (_gated36 or "?", repo))
        return {"error": toolchain.conflict_msg(_gated36)}
    # 对齐自证: 检查对象=点名的变体(名字/目录/仓库/后端), 错配在日志里一眼可见
    HUB.log("[更新] 检查变体「%s」: 目录 %s，仓库 %s，后端 %s(%s)%s" % (
        name, dir_ or "(未设置)", repo, backend,
        "按目录里已装的" if backend_src == "detected" else "按显卡/手选",
        ("；⚠ 该目录另被变体共用: %s" % "、".join(shared)) if shared else ""))
    try:
        release = toolchain.fetch_latest_llama_release(repo, backend, None,
                                                       strict_backend=(backend_src == "detected"))
    except Exception as ex:
        if "已禁止回退成别的后端" in str(ex):
            HUB.log("[更新] 变体「%s」: %s" % (name, ex))
            return {"error": str(ex), "cause": "no_backend_asset", "variant": name, "dir": dir_,
                    "hint": "等上游出这个后端的包, 或在「Llama 后端」里手动换成你想装的后端后"
                            "用「＋ 安装新变体」另装一份(不要直接覆盖现有目录)。"}
        # 分叉: 仓库确实没有 Releases(源码 fork 常态, releases/latest 直连 404)≠ 网络问题。
        # 探测预算封顶 10s: 它叠在上游已耗尽的 ~22s 之后, 不设上限会突破前端超时,
        # fork 引导弹窗还没返回就被浏览器中止(OCR 评审 2026-11-21)。
        toolchain.begin_net_budget(10.0)
        try:
            no_rel = toolchain.repo_has_no_releases(repo)
        finally:
            toolchain.end_net_budget()
        if no_rel:
            HUB.log("[更新] 仓库 %s 没有 GitHub Releases(源码 fork)——预编译检查不适用" % repo)
            return {"error": "变体「%s」的仓库 %s 没有 GitHub Releases(源码 fork 的常态)。\n\n"
                             "预编译包检查更新不适用;它的更新方式是 git pull 后自行重建"
                             "(该 checkout 根有 BUILD-*.md)。\n解压式安装的变体(bin/ 这类目录)才走「检查更新」覆盖。"
                             % (name, repo),
                    "cause": "no_releases", "hint": ""}
        return {"error": "查询失败(%s): %s" % (repo, ex), "cause": "upstream",
                "hint": "上游查询走同一条链: 直连 + 三个镜像, 上次成功的候选优先, 明确失败过的候选"
                        "先进冷却(传输类失败镜像 4 分钟 / 直连 60 秒, 端点级 4xx 只挡 45 秒)后自动恢复,"
                        "不必重启服务。"
                        "如果错误里写\u201c未找到可用的资产\u201d, 那是该仓库没有这个后端的预编译包,"
                        "与网络无关, 换个后端(变体)即可。"}
    local = toolchain.local_build(dir_) if installed else None
    latest = release.get("build", 0)
    mismatch = bool(local is not None and latest > 0 and local != latest and local > latest)
    return {"local": local, "latest": latest, "tag": release.get("tag"),
            "repo": repo, "backend": backend, "backend_source": backend_src,
            "backend_auto": toolchain.backend_preference(),
            "backend_choice": (prof.get("LlamaBackend") or "").lower(),
            "asset_name": release.get("asset_name"),
            "size": release.get("size"), "dir": dir_, "variant": name,
            "installed": installed, "shared_with": shared,
            "in_git_checkout": bool(toolchain.inside_git_checkout(dir_)),
            "up_to_date": local is not None and latest > 0 and local >= latest,
            "mismatch": mismatch}


def api_toolchain_update(body):
    """更新**点名的变体**(没点名=激活变体)的目录; 与检查更新同一套选变体/后端口径。"""
    _, prof = current_profile()
    if LLAMA.running:
        return {"error": "Llama 服务运行中,请先停止再更新"}
    v, name, err = _pick_variant(body)
    if err:
        return {"error": err}
    repo = v.get("Repo") or toolchain.DEFAULT_REPO
    dir_ = v.get("Dir") or prof.get("LlamaDir") or ""
    if not dir_:
        return {"error": "变体「%s」未设置 llama.cpp 目录" % name}
    # 单飞互斥(CS LlamaApplyBusy 同语义): 并发第二个更新请求在入口就拒绝, 不进任务
    if toolchain.apply_busy():
        return {"error": "已有 llama 更新在进行(单飞), 请等当前更新完成"}
    # 共用目录闸: 同一目录被多个变体登记时, "更新变体 A"实际把 B、C 的程序也换了。
    # 不替用户猜哪个才是要更新的, 点名后拒绝。
    shared = _dir_shared_with(prof, v, dir_)
    if shared:
        HUB.log("[更新] 拒绝更新: 目录 %s 被变体 %s 与「%s」共用" % (dir_, "、".join(shared), name))
        return {"error": "变体「%s」的目录同时被 %s 登记:\n  %s\n更新它会一并改掉这些变体的程序。"
                         "请先在「🗂 管理引擎版本」里移除多余的登记(保留一个), 再更新。"
                         % (name, "、".join(shared), dir_)}
    # 登记矛盾闸(层4½, 与检查更新同闸): 官方包不得作为 fork 家族变体的更新源
    _gated36 = v.get("Name") or name
    if toolchain.registration_conflict(_gated36, repo):
        HUB.log("[更新] 拒绝更新: 登记矛盾(名=%s, 仓库=%s)" % (_gated36 or "?", repo))
        return {"error": toolchain.conflict_msg(_gated36)}
    # 变体目标闸(与 add_installed / apply_llama_update 同源): 内部工作目录/外部托管目录
    # 拒绝作为更新落点 —— 覆盖外部工具管理的后端即损坏, 提示切回自管变体
    foreign, why = toolchain.is_internal_or_foreign_dir(dir_)
    if foreign:
        HUB.log("[更新] 拒绝更新目标: %s —— %s" % (dir_, why))
        return {"error": "变体「%s」的目录不能作为更新目标: %s\n  %s" % (name, dir_, why)}
    # 与检查更新同源的拒绝: git checkout(fork/自建)不进下载任务, 文案与 apply_llama_update 一致
    git_root = toolchain.inside_git_checkout(dir_)
    if git_root:
        return {"error": "变体「%s」的目录在 git checkout 里,不适用预编译包覆盖更新:\n  %s\n(向上找到 .git: %s)\n"
                         "fork/自建目录请 git pull 后自行重建(参考 checkout 根的 BUILD-*.md);\n"
                         "解压式安装的目录(bin/ 这类)才走预编译覆盖。" % (name, dir_, git_root)}
    # 后端与检查更新同源: 已装目录按实际装的后端(ROCm 不被 Vulkan 包覆盖)
    backend, backend_src = toolchain.update_backend(dir_, prof)
    HUB.log("[更新] 更新变体「%s」: 目录 %s，仓库 %s，后端 %s(%s)"
            % (name, dir_, repo, backend, "按目录里已装的" if backend_src == "detected" else "按显卡/手选"))

    def job(jl):
        ok, msg = updates.llama_update(dir_, HUB.log, jl, repo=repo, backend=backend,
                                       strict_backend=(backend_src == "detected"))
        if ok:
            # 登记项记下本次装上的 build 与后端(CS 更新后回写 v.Build 同语义),
            # 引擎管理表的 Build/后端列不必每次都跑 llama-server --version
            v["Build"] = toolchain.local_build(dir_) or v.get("Build")
            v["Backend"] = toolchain.detect_backend(dir_) or v.get("Backend") or ""
            persist_config()
        return {"ok": ok, "msg": msg, "variant": name}
    return {"job": run_job("llama-update", job)}


def api_toolchain_scan(_body):
    """「🔍 扫描本机」(CS LlamaScanService 同语义): 全盘找 llama-server 安装目录,
    候选列表供弹窗勾选登记为变体。只读磁盘与进程探查; 登记走 toolchains/add_installed。"""
    _, prof = current_profile()
    toolchain.ensure_default_variant(prof)
    known = [(v.get("Dir") or "") for v in (prof.get("LlamaVariants") or [])]
    def job(jl):
        hits = updates.scan_llama_installs(jl, known)
        return {"ok": True, "hits": hits, "count": len(hits)}
    return {"job": run_job("llama-scan", job)}


def api_node_status(_):
    st = nodetool.detect()
    base, v = nodetool.latest_v24()
    st["latest_v24"] = v
    return st


def api_node_install(_):
    return {"job": run_job("node-install", lambda jl: nodetool.install_node_env(jl))}


def _dsh_dir_of(prof):
    return (prof.get("DshDir") or "").strip().strip('"')


def _dsh_running_guard():
    """pnpm 会写 node_modules, 运行中拒绝(C# RequireDshStopped)。

    除了端口/cmdline 探测, 还要看服务自己手里的 DSH 句柄与状态: procman 的 cmdline
    探测带 10s 缓存(`_all_cmdlines`), 于是"DSH 刚 exec、端口还没监听"的窗口里两条外部
    探测都报假 —— pnpm 就可能在 DSH 启动/重建过程中改 node_modules。

    句柄判定必须走 `DSH.running`(poll 感知, 且 tracker 带 StartTime 校验), 不能只判
    "句柄不是 None": DSH 启动失败时 `_verify_loop` 会留下 proc 句柄, 接管来的 DSH 被
    外部杀掉后 tracker 也还在 —— 那样这个 guard 会**永久**拒绝插件操作, 用户只能先点
    一次"停止"才能解锁。
    """
    if DSH.running:
        return False
    if DSH.status in ("starting", "running", "running_admin", "rebuilding", "stop_failed"):
        return False
    if procman.find_process_by_port(DSH_PORT) or procman.node_host_running():
        return False
    if not procman.port_probe_ok():
        # 探针本身不可用(ss 与 lsof 都没有)时, find_process_by_port 只会返回 None ——
        # 那是"查不到", 不是"端口空闲"。这里取保守方向: 拒绝 pnpm 去写一个可能正在
        # 运行的 DSH 的 node_modules(与"宁可说不确定, 也不谎报空闲"一致)。
        return False
    return True


def api_plugins_audit(body):
    """插件管理器: 结构化逐插件审计(含锁定回写强制)。"""
    prof = body.get("profile") or {}
    dsh_dir = _dsh_dir_of(prof)
    writebacks = compat.enforce_pinned("web", HUB.log)
    plugins = compat.audit_plugins("web", dsh_dir)
    errs = sum(1 for p in plugins if p["errors"])
    warns = sum(1 for p in plugins if p["peer_issues"] or p["missing_specs"]
                or p["dead_peers"] or p.get("peer_unknown"))
    locked = sum(1 for p in plugins if p["locked"])
    ver = compat.get_dsh_version(dsh_dir)
    return {"plugins": plugins, "writebacks": writebacks, "version": ver or "",
            "summary": "DSH %s · 插件 %d 个 · 错误 %d · 警告 %d · 锁定停用 %d" % (
                ver or "?", len(plugins), errs, warns, locked),
            "dsh_running": not _dsh_running_guard()}


def _profile_name(_body):
    """这几个端点要的是 DSH 的 profile **名**, 而前端发上来的是整个 profile 对象。

    Linux 复刻只管理 DSH 的 web profile(audit_plugins/enforce_pinned/install_local_plugin
    也都写死 "web")。以前把 body["profile"](一个 dict)原样透传给 set_bundle_active/
    exempt_plugin → profile_dir 对 dict 抛 ValueError("非法 profile 名") → 插件列表里的
    激活/停用/豁免三个按钮全部 500, error.log 里留下整段栈。
    """
    return "web"


def api_plugins_set_active(body):
    active = body.get("active")
    if not isinstance(active, bool):
        # 缺 active / 传了 null: 不再 bool(None)→False 误关掉插件(非布尔类型已在入口挡成 400)。
        return {"ok": False, "msg": "需要 active(true/false) 布尔入参"}
    ok, msg = compat.set_bundle_active(_profile_name(body),
                                       body.get("name") or "", active)
    return {"ok": ok, "msg": msg}


def api_plugins_exempt(body):
    ok, msg = compat.exempt_plugin(_profile_name(body),
                                   body.get("name") or "", body.get("version") or "")
    return {"ok": ok, "msg": msg}


def api_plugins_preview_update(body):
    prof = body.get("profile") or {}
    return compat.preview_plugin_update("web", body.get("name") or "", _dsh_dir_of(prof))


def api_plugins_upgrade(body):
    prof = body.get("profile") or {}
    if not _dsh_running_guard():
        return {"error": "该操作需要先停止 DSH(会运行 pnpm 修改插件目录)。"}
    ok, msg = compat.upgrade_plugin("web", body.get("name") or "", _dsh_dir_of(prof))
    return {"ok": ok, "msg": msg}


def api_plugins_uninstall(body):
    if not _dsh_running_guard():
        return {"error": "该操作需要先停止 DSH(会运行 pnpm 修改插件目录)。"}
    ok, msg = compat.uninstall_plugin("web", body.get("name") or "")
    return {"ok": ok, "msg": msg}


def api_plugins_install_local(body):
    if not _dsh_running_guard():
        return {"error": "该操作需要先停止 DSH(会运行 pnpm 修改插件目录)。"}
    # dsh_dir 传上: 激活守卫读的审计里, 死依赖(dead_peers)判定需要 DSH 源码树位置
    # (peer 兼容本身只看 node_modules, 不依赖它)
    ok, msg = compat.install_local_plugin("web", body.get("source") or "", HUB.log,
                                          _dsh_dir_of(current_profile()[1]))
    return {"ok": ok, "msg": msg}


def api_plugins_open_dir(body):
    """打开插件目录(C# 打开目录按钮;失败仅记日志不打断)。"""
    path = body.get("dir") or ""
    if not path or not os.path.isdir(path):
        return {"error": "目录不存在: %s" % path}
    try:
        subprocess.Popen(["xdg-open", path],
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        return {"ok": True}
    except Exception as ex:
        applog.error("打开插件目录失败: %s -> %s" % (path, ex))
        return {"error": str(ex)}


def api_toolchain_dl_state(_body):
    """下载面板轮询(CS DlPanel 同语义): 在途下载进度快照(active/src/got/total/bps/pct)。"""
    return {"ok": True, "dl": toolchain.dl_state()}


def api_toolchain_dl_cancel(_body):
    """取消在途下载: 置旗后由下一个 1s tick 中止(不换源)。空闲时 cancelled=False。"""
    return {"ok": True, "cancelled": toolchain.dl_cancel()}


# GET 专用路由(只读): 与 Windows 同名端点的 GET 语义对齐
GET_ROUTES = {
    "breaker": api_breaker_get,      # GET=查当前值; POST=设置
    "profiles": api_profiles,         # 只读端点, 无 POST 项
    "diag": api_diag,                 # 只读端点
    "snapshot": api_snapshot_poll,    # GET=轮询截图结果; POST=发起截图
}


def api_health(_):
    """HealthCheck(5s):接管/短命进程的存活对账 + 活体接管(12-03 同语义)。"""
    if LLAMA.status in ("running", "starting", "taken_over") and LLAMA.proc and LLAMA.proc.poll() is not None:
        LLAMA.status = "failed"
    # 活体接管①: 跟踪对象活着但 3080 属主已换人 = DSH 内自主重启/自更新。
    # 停止按钮对着旧 pid 就是"丢失进程控制" —— 后台核实身份后把新 pid 接进来。
    _live_takeover_dsh(retake_phase=True)
    # DSH 是分离会话启动的, **没有** exit 观察线程(C# 靠 PumpProcessStreams→OnDshDone):
    # 它自己崩掉/被外部杀掉后, status 会永远停在"运行中" —— 面板假在线, 且
    # _dsh_running_guard 从此永久拒绝所有插件操作。这里按 5s 一次把状态落回。
    if DSH.status.startswith("running") and not DSH.running:
        DSH.status = "stopped"
        DSH.tracker = None
        DSH.proc = None
        DSH._stop_tailer()
        state.clear_state_for("DshPid")
        HUB.log("--- DSH 进程已不在(非启动器停止), 状态已回落; 若不是您手动关掉的, "
                "请看 DSH 日志确认崩溃原因 ---")
    # 活体接管②: 面板没账时, 端口上的外部 DSH / llama 实例收编(放在回落之后:
    # 本轮刚判"跟踪对象已死"的, 同一轮就能把端口上的新实例接上, 不用再等 5s)。
    _live_takeover_dsh(retake_phase=False)
    _live_takeover_llama()
    # 就绪自动打开一次(桌面壳优先, 浏览器兜底; 启动命令带 --no-open, 由面板掌握这次
    # 打开; Windows TryAutoOpenWeb 同语义)。
    # v1.4.5 WebReadyProbe 门控: 进程在 ≠ host 就绪, HTTP 有应答(含 401)才开 ——
    # 提前弹出的只会是"无法访问"的窗口。20s 仍无应答则放弃并说明(不静默永挂)。
    # 令牌墙(交接项4): 自动打开要带 dsh 的启动令牌, 否则新会话撞"连接到此 Host"
    # 登录墙。令牌在 boot log 横幅里, 与 host 就绪几乎同时落盘; 万一探针
    # 先就绪、横幅还没刷进文件, 就再等一轮(复用 _dsh_auto_open_tries 计数, 封顶≈25s),
    # 实在取不到才回退裸 URL(与修前同, 不是倒退)。令牌只进 _open_dsh(壳的环境变量/
    # 浏览器兜底), 绝不进这行日志。
    global _dsh_auto_open_pending, _dsh_auto_open_tries
    if _dsh_auto_open_pending and DSH.status.startswith("running") and DSH.running:
        if _dsh_web_ready_probe() is True:
            url, had_token = DSH.dsh_web_url()
            if had_token or _dsh_auto_open_tries >= 4:
                _dsh_auto_open_pending = False
                _dsh_auto_open_tries = 0
                opened, via = _open_dsh(url)
                HUB.log("[DSH] 就绪, %s: http://127.0.0.1:%d%s"
                        % (("已用桌面壳打开" if via == "shell" else "已交系统浏览器打开")
                           if opened else "尝试打开",
                           DSH_PORT, "(已附启动令牌, 免登录墙)" if had_token else ""))
            else:
                _dsh_auto_open_tries += 1   # host 就绪但令牌横幅未落盘: 等下一轮再解析
        else:
            _dsh_auto_open_tries += 1
            if _dsh_auto_open_tries >= 4:   # 5s×4 ≈ 20s
                _dsh_auto_open_pending = False
                _dsh_auto_open_tries = 0
                HUB.log("[DSH] 进程在运行但 web 迟迟未应答(20s), 已取消自动打开; "
                        "可手动访问 http://127.0.0.1:%d" % DSH_PORT, "WARN")
    return {"ok": True}


def _dsh_web_ready_probe(timeout=1.2):
    """DSH web 就绪探针(v1.4.5 WebReadyProbe 同语义): True=就绪 / False=未就绪。

    任何 HTTP 应答(含 401)都算就绪 —— 401 只是没有令牌, host 早已在应答;
    连不上/超时 = 未就绪。异常一律按未就绪(宁可晚一拍, 不弹打不开的页)。
    """
    try:
        import urllib.error
        import urllib.request
        req = urllib.request.Request("http://127.0.0.1:%d/" % DSH_PORT, method="GET")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                resp.read(256)
                return True
        except urllib.error.HTTPError:
            return True
        except (urllib.error.URLError, OSError):
            return False
    except Exception:
        return False


# ===== 活体接管(12-03 同语义, C# LiveTakeover/ProbeDshInBackground 的 Linux 形态) =====
_dsh_probe_lock = threading.Lock()
_dsh_probe_pid = None        # 在飞的身份探针 pid(单飞: 一次只发一个, 结论没回来不再发)
_dsh_probe_rejected = set()  # retake 分支里被身份判定拒绝过的 pid 不再反复探针(每个新 pid 只判一次)
_dsh_probe_rejected_for = None  # 集合归属的 tracked.pid; 跟踪对象变化即整体作废(见 _live_takeover_dsh)
_last_external_dsh_pid = None  # adopt 分支: 同一 pid 的探针结论已按当时身份处理过


def _live_takeover_dsh(retake_phase):
    global _dsh_probe_rejected_for
    """DSH 活体接管对账。

    retake_phase=True 查「跟踪对象活着但端口已换人」(DSH 内自主重启/自更新);
    False 查「面板没账」时的外部实例收编(与启动时接管同口径)。身份核实
    (进程名→cmdline→HTTP 指纹)放后台单飞线程 —— 绝不在 5s 对账线程里同步做
    最多 1.2s 的探针(与 Windows ProbeDshInBackground 同理)。
    """
    if time.time() < DSH.takeover_suppress_until:
        return  # 抑制窗口内不探针不接: 收尾期的重接决策全都作废, 省掉整窗的空转探针
    try:
        owner = procman_find_port()
    except Exception:
        owner = None
    if not owner:
        return
    if retake_phase:
        tracked = DSH.tracker
        if tracked is None or not DSH.running:
            return
        if tracked.pid != _dsh_probe_rejected_for:
            # 跟踪对象换了人(收编/重接/停止后新起): 旧 pid 的"身份未确认"结论作废 ——
            # 集合不清的话, 新跟踪期里同名/复用 pid 的探针会被旧结论永久跳过
            _dsh_probe_rejected.clear()
            _dsh_probe_rejected_for = tracked.pid
        if owner == tracked.pid or owner in _dsh_probe_rejected:
            return  # 同 pid 不动; 已被身份判定拒绝过的 pid 不再反复探针
        _probe_dsh_background(owner, tracked.pid)
    else:
        if DSH.tracker is not None or DSH.proc is not None:
            return
        global _last_external_dsh_pid
        if owner == _last_external_dsh_pid:
            return  # 同一个 pid 只判一次; 探针结论已按当时身份处理过
        _last_external_dsh_pid = owner
        _probe_dsh_background(owner, None)


def _probe_dsh_background(new_pid, tracked_pid):
    """后台单飞身份探针, 结论回来后就地决策(Linux 无 UI 线程约束; 决策只碰
    DSH 状态与日志, 不持任何 HTTP 句柄)。"""
    global _dsh_probe_pid
    with _dsh_probe_lock:
        if _dsh_probe_pid is not None:
            return
        _dsh_probe_pid = new_pid
    try:
        _, prof = current_profile()
        dd = DSH.dsh_dir_of(prof)
    except Exception:
        dd = ""

    def work():
        ok, why = procman.dsh_identity(new_pid, dd, DSH_PORT)
        with _dsh_probe_lock:
            _dsh_probe_pid = None
        suppressed = time.time() < DSH.takeover_suppress_until
        if tracked_pid is not None:
            tracker_alive = (DSH.tracker is not None and DSH.tracker.pid == tracked_pid
                             and DSH.running)
            if takeover.dsh_should_retake(tracker_alive, tracked_pid, new_pid, ok, suppressed):
                DSH.retake_live(tracked_pid, new_pid)
            elif not ok and tracker_alive and new_pid not in _dsh_probe_rejected:
                _dsh_probe_rejected.add(new_pid)
                HUB.log("[接管] 3080 新进程 %d 身份未确认, 未接管(%s)" % (new_pid, why), "WARN")
        else:
            nothing_tracked = DSH.tracker is None and DSH.proc is None
            # Linux 无桌面壳(Tauri 壳只在 Windows): shell_up 恒 False, 决策表两边同形
            if takeover.dsh_should_adopt_external(nothing_tracked, False, suppressed, new_pid, ok):
                DSH.adopt_external(new_pid, why)
    threading.Thread(target=work, daemon=True).start()


def _live_takeover_llama():
    """llama 活体接管: 面板没账且不在抑制窗时, 端口属主是 llama-server 本尊
    (进程名核实, 与启动时状态文件接管的 PID 复用防护同口径)就接回来。"""
    if LLAMA.proc is not None or LLAMA.status == "starting":
        return
    if time.time() < LLAMA.takeover_suppress_until:
        return
    port = LLAMA.get_port() or 1234   # SafeLlamaPort 口径: 配置未就绪时兜自动发现端口
    try:
        owner = procman.find_process_by_port(port, name_filter=("llama-server",))
    except Exception:
        owner = None
    if not owner:
        return
    if takeover.llama_should_adopt(True, False, owner, True):
        _, prof = current_profile()
        LLAMA.adopt_live(owner, profile=prof)


_BODY_DICT_KEYS = ("profile", "config")
_BODY_STR_KEYS = ("name", "dir", "target", "url", "repo", "path", "source", "version", "outtype")
# 布尔入参: 传了就必须是真 bool, 否则 "false"/0/[] 会被 bool() 误判成 True。
_BODY_BOOL_KEYS = ("on", "visible", "active", "toggle")


# 这两个路由的 profile 是**名字**("web")而不是方案对象: 备份/恢复的是 DSH profile 目录。
# 2026-12-05 实测: 统一按对象校验把前端自己发的 {profile:"web", zip:...} 挡成 400
# "profile 必须是对象(当前是 str)", 恢复按钮一点就失败, 自测只验了别的路由所以没拦住。
_PROFILE_NAME_ROUTES = ("dsh/backup", "dsh/restore")


def _body_shape_error(body, path=""):
    """POST 请求体里已知字段的类型校验; 返回错误文案或 None。path 用于按路由调整字段语义。"""
    if not isinstance(body, dict):
        return "请求体必须是 JSON 对象(当前是 %s)" % type(body).__name__
    dict_keys, str_keys = _BODY_DICT_KEYS, _BODY_STR_KEYS
    if path in _PROFILE_NAME_ROUTES:
        dict_keys = tuple(k for k in _BODY_DICT_KEYS if k != "profile")
        str_keys = _BODY_STR_KEYS + ("profile",)
    for k in dict_keys:
        v = body.get(k)
        if k in body and v is not None and not isinstance(v, dict):
            return "%s 必须是对象(当前是 %s)" % (k, type(v).__name__)
    for k in str_keys:
        v = body.get(k)
        if k in body and v is not None and not isinstance(v, str):
            return "%s 必须是字符串(当前是 %s)" % (k, type(v).__name__)
    for k in _BODY_BOOL_KEYS:
        v = body.get(k)
        if k in body and v is not None and not isinstance(v, bool):
            return "%s 必须是布尔(当前是 %s)" % (k, type(v).__name__)
    return None


def _utc_iso(ts):
    """epoch 秒 → ISO-8601 UTC(毫秒精度, 末尾 Z), 与 Windows 侧 sampled_at_utc 同一族写法。

    时间戳两个口径都给: 只有 epoch 时人肉看响应要做换算, 只有 ISO 时脚本要解析字符串。
    ts 缺失/非法一律回空串而不是 None —— 前端直接把它拼进文本, None 会显示成 "null"。
    """
    if not ts:
        return ""
    try:
        dt = datetime.datetime.fromtimestamp(float(ts), datetime.timezone.utc)
        return dt.isoformat(timespec="milliseconds").replace("+00:00", "Z")
    except (TypeError, ValueError, OSError):
        return ""


def _with_ok(result):
    """响应出口收口: 发出去的 JSON 一律带 `ok`, 业务失败也是 HTTP 200 + ok:false。

    以前失败只带 {"error": ...}, 调用方分不清"没有这个字段"与"没有出错"; 现在跨端调用
    (cli / Windows↔Linux 互查 / webui)只看 ok 一个字段。这里只**增**字段, 不删也不改名,
    所以现存的 `if (r.error)` 判断(webui 里几十处)照旧成立。

    处理器自己写了 ok 就尊重它(例如 dsh/rebuild 明确回 ok:false + error); 否则按 error 的
    **值**推断: api_load_config 那种 {"error": null} 是"成功, 顺带说明一句", 应得 ok:true,
    所以不能按"有没有 error 这个键"判。
    不动原对象: MON.snapshot / CONFIG 这类是被其它线程反复读写的活动对象。
    """
    if isinstance(result, dict) and "ok" not in result:
        out = dict(result)
        out["ok"] = not result.get("error")
        return out
    return result


def _query_body(query):
    """GET 的 ?k=v&k2=v2 → 处理器要看的 dict(值一律是字符串)。

    Windows 侧 GET 处理器收到的就是去掉 '?' 的 query 串, Linux 侧处理器历来吃 POST 的 JSON
    对象。桥接时不做类型猜测: logs/job 这两个只读处理器自己会把 after/n/id 转 int/str。
    """
    out = {}
    for part in (query or "").split("&"):
        if not part:
            continue
        k, _, v = part.partition("=")
        if not k:
            continue
        out[k] = unquote(v)
    return out


ROUTES = {
    ("bootstrap",): api_bootstrap,
    ("preview",): api_preview,
    ("llama/start",): api_llama_start,
    ("llama/stop",): api_llama_stop,
    ("dsh/start",): api_dsh_start,
    ("dsh/start_inner",): api_dsh_start_inner,
    ("dsh/rebuild",): api_dsh_rebuild,
    ("dsh/rebuild_and_start",): api_dsh_rebuild_and_start,
    ("dsh/stop",): api_dsh_stop,
    ("dsh/compat",): api_compat,
    ("dsh/compat/repair",): api_compat_repair,
    ("dsh/plugins",): api_plugins,
    ("search",): api_search,
    ("update/check",): api_check_update,
    ("update/do",): api_do_update,
    ("update/dsh_remote",): api_dsh_set_remote,
    ("job",): api_job,
    ("config/save",): api_save_config,
    ("config/export",): api_config_export,
    ("config/load",): api_load_config,
    ("config/setdir",): api_set_config_dir,
    ("schema/reload",): api_schema_reload,
    ("status",): api_status,
    ("logs",): api_logs,
    ("logs/clear",): api_logs_clear,
    ("open/logs",): api_open_logs,
    ("open/dsh",): api_open_dsh,
    ("dsh/open-via",): api_dsh_open_via,
    # quit 是契约里的正式端点名(与 Windows 侧同名同参数); shutdown 保留为别名,
    # 旧托盘/脚本还在 POST /api/shutdown, 删掉等于把它们打挂。
    ("quit",): api_shutdown,
    ("shutdown",): api_shutdown,
    ("convert/start",): api_convert_start,
    ("browse",): api_browse,
    ("monitor",): api_monitor,
    ("lightweight",): api_lightweight,
    ("args_map",): api_args_map,
    ("toolchains/variants",): api_toolchain_variants,
    ("toolchains/variants/switch",): api_toolchain_switch,
    ("toolchains/variants/remove",): api_toolchain_remove,
    ("toolchains/parse_repo",): api_toolchain_parse_repo,
    ("toolchains/variants/install",): api_toolchain_install,
    ("toolchains/variants/add_installed",): api_toolchain_add_installed,
    ("toolchains/variants/dir_writeback",): api_toolchain_dir_writeback,
    ("toolchains/check_update",): api_toolchain_check_update,
    ("toolchains/update",): api_toolchain_update,
    ("toolchains/scan",): api_toolchain_scan,
    ("breaker",): api_breaker_set,
    ("profiles/use",): api_profiles_use,
    ("llama/raw",): api_llama_raw,
    ("dsh/status",): api_dsh_status,
    ("dsh/backup",): api_dsh_backup,
    ("dsh/restore",): api_dsh_restore,
    ("window",): api_window,
    ("snapshot",): api_snapshot,
    ("toolchains/dl_state",): api_toolchain_dl_state,
    ("toolchains/dl_cancel",): api_toolchain_dl_cancel,
    ("node/status",): api_node_status,
    ("node/install",): api_node_install,
    ("dsh/plugins/audit",): api_plugins_audit,
    ("dsh/plugins/open_dir",): api_plugins_open_dir,
    ("dsh/plugins/set_active",): api_plugins_set_active,
    ("dsh/plugins/exempt",): api_plugins_exempt,
    ("dsh/plugins/preview_update",): api_plugins_preview_update,
    ("dsh/plugins/upgrade",): api_plugins_upgrade,
    ("dsh/plugins/uninstall",): api_plugins_uninstall,
    ("dsh/plugins/install_local",): api_plugins_install_local,
    ("health",): api_health,
}

MIME = {".html": "text/html; charset=utf-8", ".js": "application/javascript; charset=utf-8",
        ".css": "text/css; charset=utf-8", ".yml": "text/yaml; charset=utf-8",
        ".ico": "image/x-icon", ".svg": "image/svg+xml"}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        pass

    def handle_error(self, request, client_address):
        """客户端中途断开(刷新页面/放弃慢请求)是常态: 静默, 别把栈打到 stderr。"""
        ex = sys.exc_info()[1]
        if isinstance(ex, (BrokenPipeError, ConnectionResetError)):
            return
        BaseHTTPRequestHandler.handle_error(self, request, client_address)

    def _send(self, code, body, ctype="application/json; charset=utf-8"):
        if not isinstance(body, bytes):
            # 出口处统一收口: 无论处理器写没写, 发出去的 JSON 一定有 ok(见 _with_ok)。
            # 业务失败一律 HTTP 200 + ok:false, 处理器抛异常才是 500 + ok:false。
            body = _with_ok(body)
        data = body if isinstance(body, bytes) else json.dumps(body, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    # Host 白名单: 挡跨站 POST(text/plain 表单能拼合法 JSON)与 DNS rebinding。
    # **GET 也必须过**: 否则 rebinding 场景(evil.example → 127.0.0.1)下攻击者页面是
    # 同源, 可直接读走 index.html 里注入的 API token —— 实测旧版 GET 完全不看 Host。
    _ALLOWED_HOSTS = ("127.0.0.1", "localhost", "::1")

    def _host_ok(self):
        h = (self.headers.get("Host") or "").strip()
        if h.startswith("["):
            h = h[1:].split("]")[0]         # IPv6 字面量写法是 [::1]:8788
        else:
            h = h.split(":")[0]             # 127.0.0.1:8788 / localhost:8788
        return h in self._ALLOWED_HOSTS

    # GET 侧受理的 API 端点。Windows 端 logs 是 GET ?n=200、job 是 GET ?id=3, Linux 端历来
    # 只有 POST; 两种写法都受理, 跨端脚本才不必按平台分支(POST 那半边一直是主力, webui 只用 POST)。
    # 除 ping/status 外一律要 token: GET 不鉴权等于把运行日志与任务输出降级成"本机任意页面可读"
    # —— POST 面当初就是因为同样的问题才加上 X-Auth 的。
    _GET_API = ("logs", "job", "monitor", "preview", "profiles", "breaker", "llama/raw", "node/status",
                "dsh/status", "diag", "snapshot", "status")

    def _api_get(self, key):
        if key == "ping":
            # 探活/端口发现, 免 token(与 Windows 侧 ping 同口径)。cli 字段给 Linux 版用法。
            return self._send(200, {"ok": True, "app": "llamadsh-launcher-linux",
                                    "cli": "llamadsh-cli help  (或 python3 main.py cli help)"})
        if key == "probe":
            # 瘦探测端点(免 token, 不透露任何状态): 只答"服务在不在"。以前客户端/托盘的
            # 存活探测直接 GET /api/status(免 token), 而 status 从 1.4.6 起还带 lan_ip/
            # 熔断阈值/方案名 —— 本机任意进程可无凭证枚举。探测语义只需要"有没有应答"。
            return self._send(200, {"ok": True})
        if key not in self._GET_API:
            return self._send(404, {"ok": False, "error": "unknown api: " + key})
        if (self.headers.get("X-Auth") or "") != API_TOKEN:
            return self._send(401, {"ok": False, "error": "unauthorized"})
        try:
            # GET 优先走只读路由(GET_ROUTES): 同名端点 GET=查询、POST=写入(Windows breaker 同口径);
            # 只读端点(profiles/diag)没有 POST 项, 查 POST 表会 KeyError → 500
            result = (GET_ROUTES.get(key) or ROUTES.get((key,)) or (lambda _b: {"ok": False, "error": "unknown api: " + key}))(
                _query_body(self.path.partition("?")[2]))
        except Exception as ex:
            HUB.error_ex(ex, "API GET %s" % key)
            return self._send(500, {"ok": False, "error": str(ex)})
        return self._send(200, result)

    def do_GET(self):
        if not self._host_ok():
            return self._send(403, {"ok": False, "error": "forbidden host"})
        path = self.path.split("?")[0]
        if path in ("/", "/index.html"):
            return self._static_index()
        if path == "/favicon.ico":
            return self._send(204, b"", "image/x-icon")
        if path.startswith("/api/"):
            return self._api_get(path[len("/api/"):].strip("/"))
        safe = os.path.normpath(path.lstrip("/"))
        base = os.path.realpath(WEBUI_DIR)
        full = os.path.realpath(os.path.join(base, safe))
        # 必须按 realpath 比对再放行: 旧写法是 join 之后**不归一**直接 startswith, 于是
        # safe="../main.py" 时那个串照样以 webui/ 开头 —— 实测 GET /../main.py 与
        # /x/../../main.py 都返回 200 把服务端源码发出去。realpath 同时把 webui 里
        # 被投下的符号链接(指向树外)一并挡掉。
        if full != base and full.startswith(base + os.sep) and os.path.isfile(full):
            return self._static(full)
        self._send(404, {"ok": False, "error": "not found"})

    def _static(self, full):
        ext = os.path.splitext(full)[1]
        try:
            with open(full, "rb") as f:
                self._send(200, f.read(), MIME.get(ext, "application/octet-stream"))
        except OSError:
            self._send(404, {"ok": False, "error": "not found"})

    def _static_index(self):
        """index.html + 注入本次启动的 API token(app.js 统一带 X-Auth 头)。"""
        try:
            with open(os.path.join(WEBUI_DIR, "index.html"), encoding="utf-8") as f:
                html = f.read()
        except OSError:
            return self._send(404, {"ok": False, "error": "not found"})
        inject = "<script>window.__DSH_TOKEN=%s;</script>" % json.dumps(API_TOKEN)
        if "</head>" in html:
            html = html.replace("</head>", inject + "</head>", 1)
        else:
            html = inject + html
        self._send(200, html.encode("utf-8"), MIME[".html"])

    def do_POST(self):
        path = self.path.split("?")[0].strip("/")
        if path.startswith("api/"):
            path = path[4:]
        try:
            n = int(self.headers.get("Content-Length") or 0)
            if n > 10_000_000:
                return self._send(413, {"ok": False, "error": "payload too large"})
            raw = self.rfile.read(n) if n else b""
            body = json.loads(raw.decode("utf-8")) if raw else {}
        except Exception:
            return self._send(400, {"ok": False, "error": "bad request"})
        # CSRF: 浏览器可跨站提交 text/plain 表单拼合法 JSON 驱动全部 POST API;
        # 校验 Host 白名单(DNS rebinding 同时被挡)。与 GET 用同一个 _host_ok,
        # 免得两半白名单各自漂移(IPv6 字面量 [::1]:8788 以前在 POST 侧会被误拒)。
        if not self._host_ok():
            return self._send(403, {"ok": False, "error": "forbidden host"})
        # 鉴权: 本机任意进程此前可无凭证驱动全部 POST(启停进程/装插件/浏览全盘)
        if (self.headers.get("X-Auth") or "") != API_TOKEN:
            return self._send(401, {"ok": False, "error": "unauthorized"})
        fn = ROUTES.get((path,))
        if fn is None:
            return self._send(404, {"ok": False, "error": "unknown api: " + path})
        # 形状校验: 字段类型错在旧版会走到 prof.get(...)/.strip() → AttributeError → 500,
        # 并把整段 traceback 写进 error.log(排障时看着像服务自己坏了)。类型错就当类型错
        # 处理: 明确 400 说是哪个字段、发成了什么。
        bad = _body_shape_error(body, path)
        if bad:
            return self._send(400, {"ok": False, "error": bad})
        try:
            result = fn(body)
        except Exception as ex:
            HUB.error_ex(ex, "API %s" % path)
            code, result = 500, {"ok": False, "error": str(ex)}
        else:
            code = 200
        try:
            self._send(code, result)
        except (BrokenPipeError, ConnectionResetError):
            # 客户端刷新页面/放弃长请求(如 check_update 走镜像慢)→ 管道断了。
            # 这不是服务端故障, 打 ERROR + 栈只会污染 error.log
            HUB.log("[API] %s: 客户端已断开(响应未送达)" % path)


# sudo 血统切断已经搬到 lineage.py，并且必须在 import 其它模块之前调用(顺序约束见 lineage.py
# 顶部与 selftest.py §32)。这里不再保留旧实现，避免有人把调用点搬回 main() 里去。


def _maybe_open_web(args, url):
    """服务就绪后是否弹系统浏览器(默认不弹, 只有 --open-web 才弹)。

    抽成函数是为了能被真调用测一条(修前是无条件 webbrowser.open: 托盘按需 spawn 服务
    时也照弹浏览器, "启动器启动=开 web"就是这么来的)。
    """
    if not getattr(args, "open_web", False):
        return False
    try:
        return bool(webbrowser.open(url))
    except Exception as ex:
        HUB.log("[浏览器] 打开失败(%s), 可手动访问 %s" % (ex, url))
        return False


def main():
    ap = argparse.ArgumentParser(description="LlamaDSH Launcher (Linux 复刻版)")
    ap.add_argument("-p", "--port", type=int, default=DEFAULT_PORT)
    ap.add_argument("--open-web", action="store_true",
                    help="服务就绪后用系统浏览器打开面板(默认**不**开: 托盘/客户端会自己拉起 GTK 窗口, "
                         "服务被托盘按需 spawn 时弹浏览器等于抢用户焦点)")
    args = ap.parse_args()

    # 血统切断已经在 import 之前做完(见文件顶部 + lineage.py)：这里只做"切完才该做"的那半 ——
    # 启动横幅与历史日志脱敏，保证它们落在桌面用户的 HOME 而不是 /root。
    startup_log_and_scrub()

    # 单实例
    try:
        # "a" 模式: 第二实例 flock 失败即退出, 但 open("w") 已截断运行实例写的 pid
        _lockfh = open(LOCK_FILE, "a")
        fcntl.flock(_lockfh, fcntl.LOCK_EX | fcntl.LOCK_NB)
        # 拿到锁后清空旧 pid 再写本次的, 残留旧 pid 不再误导排障
        _lockfh.truncate(0)
        _lockfh.write(str(os.getpid()))
        _lockfh.flush()
    except OSError:
        print("已经在运行中(锁文件 %s)。如确认未运行,请删除该文件。" % LOCK_FILE)
        sys.exit(1)

    _write_token_file()
    # 状态写盘失败要有日志出口: LlamaPid/DshPid 落不了盘时, 下次启动就接管不到进程,
    # 面板显示"未运行", 用户点启动变成"端口已被占用/启动失败" —— 真因必须看得见。
    state.set_error_sink(HUB.log)
    toolchain.cleanup_update_tmp()   # 上次崩溃留下的 .part/解压目录, 启动时清掉
    takeover_on_boot()
    monitor.prewarm_disks()          # 踢一次磁盘行首刷, 否则第一帧面板显示成"没有盘"
    threading.Thread(target=MON.loop, daemon=True).start()
    threading.Thread(target=_health_loop, daemon=True).start()

    port = args.port
    server = None
    for i in range(20):
        try:
            server = ThreadingHTTPServer(("127.0.0.1", port + i), Handler)
            server.daemon_threads = True
            port = port + i
            break
        except OSError:
            continue
    if server is None:
        print("无法绑定端口 %d~%d" % (args.port, args.port + 19))
        sys.exit(1)
    # 绑定成功之后才写发现文件: 端口被占会顺延(port + i), 写默认端口等于骗调用方。
    _write_agent_file(port)
    url = "http://127.0.0.1:%d" % port
    print("LlamaDSH Launcher(Linux 复刻版)已启动")
    print("主窗口: %s" % url)
    print("Llama 服务端口: 1234(默认) | DSH Web: http://127.0.0.1:%d" % DSH_PORT)
    applog.info("Web UI: %s" % url)
    # 默认不开浏览器: 服务是被托盘/客户端按需拉起的后台进程, 自己弹浏览器既抢焦点
    # 又和"客户端窗口"重复(修前: start.sh→tray→ensure_server(main.py) 一路下来必开浏览器)。
    _maybe_open_web(args, url)
    # SIGTERM/Ctrl+C 也要先停 llama.cpp 与 DSH: 以前直接进程了事, 两者变成孤儿进程,
    # DSH 的 lock 文件还留着(stale lock), 下次启动会撞端口误报"启动失败"。
    # 收尾放独立线程: 信号处理器运行在 serve_forever 所在的线程里, 那里 stop() 的
    # 等待与日志不该阻塞解释器状态。
    def _on_term(signum, _frame):
        tag = "收到 SIGINT" if signum == signal.SIGINT else "收到 SIGTERM"
        try:
            HUB.log("[%s] 开始收尾" % tag)
        except Exception:
            pass
        threading.Thread(target=_stop_all_and_exit, args=(tag,), daemon=True).start()

    for sig in (signal.SIGTERM, signal.SIGINT):
        try:
            signal.signal(sig, _on_term)
        except (ValueError, OSError) as ex:
            # 挂不上就等于整条"收到信号 → 停 llama/DSH → 退出"的收尾链**不存在**: 服务被
            # kill 或注销桌面会话时两者变孤儿, DSH 还留 stale lock(正是这段代码原本要修的
            # 故障)。以前静默 pass, 事后连"有没有收到过信号"都看不出来。
            applog.error("[收尾] 信号处理器注册失败(%s: %s) —— kill/注销不会走收尾, "
                         "llama.cpp 与 DSH 会变孤儿" % (type(ex).__name__, ex))
            print("⚠ 无法注册 SIGTERM/SIGINT 收尾处理器(%s): 结束服务时不会停止 llama.cpp/DSH" % ex)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        _stop_all_and_exit("收到 Ctrl+C")


def _health_loop():
    last_err = 0.0
    while True:
        try:
            api_health({})
        except Exception as ex:
            # 这条 5s 对账是"DSH 崩了 / llama 短命退出"唯一的状态回落点: 它一断, 面板就
            # 永远显示运行中, 插件操作也被 _dsh_running_guard 永久拒绝。以前连"对账本身
            # 在报错"都看不见, 只能看到用户报的"明明没跑却装不了插件"。限流 60s 以免刷盘。
            if time.time() - last_err > 60.0:
                last_err = time.time()
                HUB.error_ex(ex, "健康对账异常(此后每 60s 最多报一次, 对账仍在继续)")
        time.sleep(5)


if __name__ == "__main__":
    main()
