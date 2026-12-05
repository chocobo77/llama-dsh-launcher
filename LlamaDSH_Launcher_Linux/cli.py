#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""llamadsh-cli —— Linux 版 Agent 命令行客户端(移植自 Windows Services/AgentCli.cs)。

运行:  python3 cli.py <命令...>      /  python3 main.py cli <命令...>      /  llamadsh-cli <命令...>
一次性调用正在运行的启动器的 HTTP 接口, stdout **永远是一行可解析 JSON**, 不交互、不修饰。
退出码: 0=成功  1=业务失败/HTTP 4xx-5xx/参数错误  2=接口不可达或已禁用  3=超时(结果未知, 勿直接重试)。

服务发现: ~/.dsh_launcher_logs/agent.json 的 port/token(与 Windows 同名同字段), 请求带 X-Auth;
可用 LLAMADSH_AGENT_PORT / LLAMADSH_AGENT_TOKEN 覆盖。等待上限 LLAMADSH_AGENT_TIMEOUT(5~3600, 默认 600)。
本模块只在**调用时**才读 `~`(expanduser), import 它不快照家目录。
"""
import json
import math
import os
import socket
import sys
import urllib.error
import urllib.request
from urllib.parse import quote

DEFAULT_PORT = 8788
DEFAULT_TIMEOUT = 600
MIN_TIMEOUT = 5
MAX_TIMEOUT = 3600
# 探活用的 ping 不该等满整个超时: 服务不在/端口被别的进程占着时, 要很快给出"不可达"。
PING_TIMEOUT = 5

HELP = """llamadsh-cli <命令>  (或 python3 main.py cli <命令> / python3 cli.py <命令>) —— Agent 调用正在运行的启动器, stdout 输出 JSON
退出码: 0=成功  1=业务失败/HTTP 4xx-5xx  2=接口不可达/未启用  3=超时(结果未知, 勿直接重试)

  status                 全量状态快照(llama/dsh/GPU/熔断/轻量档/方案/路径)
  monitor                监控页同款数据(采样字典+GPU+slots+速度历史)
  logs [行数] [level=error|warn|info] [grep=文本] [after=序号]   运行日志(游标增量; 响应含 boot/ring/gap)
  profiles               方案列表与全部配置
  profile use <名>       切换方案(profiles use <名> 等价)
  breaker                查询显存熔断; on|off 开关; set pct|gb <值> 设阈值
  llama start|stop       启停 llama-server(带端口占用/模型路径预检)
  dsh start|stop         启停 DSH
  light on|off|toggle    轻量档
  window show|hide       Linux 版无原生窗口, 恒返回业务失败
  raw slots|props|health 直连 llama API 透传
  save                   把当前界面配置写回配置文件
  quit [--no-stop]       退出启动器(默认先停服务)
  ping                   探活
  token | url            本地读取接口端口/token(供 curl 用)
  api GET|POST /api/x [json]  任意端点逃生舱

curl 示例: curl -H "X-Auth: <cli token 输出的 token>" http://127.0.0.1:8788/api/status
(免鉴权的只有 GET /api/probe 与 /api/ping, 只答"服务在不在", 不回状态)"""


# ------------------------------------------------------------------ 输出 --

def _emit(obj, code):
    """stdout 只写这一行。按字节写 UTF-8: 脚本管道里 stdout 编码不是 UTF-8 时也不能崩。"""
    line = json.dumps(obj, ensure_ascii=False, separators=(",", ":"), default=str) + "\n"
    stream = getattr(sys.stdout, "buffer", None)
    if stream is not None:
        stream.write(line.encode("utf-8", "replace"))
        stream.flush()
    else:                                                   # pragma: no cover
        sys.stdout.write(json.dumps(obj, ensure_ascii=True, default=str) + "\n")
        sys.stdout.flush()
    return code


def _fail(msg, **extra):
    return _emit(dict(extra, ok=False, error=msg), 1)


# ------------------------------------------------------------------ 配置 --

def agent_config(env=None):
    """读 agent.json → dict(port, token, enabled, have_cfg, config, base)。

    只在调用时展开 `~`(不缓存到模块级): 本模块可能经 main.py 进入, 而那里的血统切换刚做完。
    """
    env = os.environ if env is None else env
    home = env.get("HOME") or os.path.expanduser("~")
    cfg_path = os.path.join(home, ".dsh_launcher_logs", "agent.json")
    cfg = {"port": DEFAULT_PORT, "token": "", "enabled": True, "have_cfg": False,
           "config": cfg_path, "base": ""}
    try:
        with open(cfg_path, encoding="utf-8") as f:
            doc = json.load(f)
    except Exception:
        doc = None
    if isinstance(doc, dict):
        if isinstance(doc.get("port"), int) and not isinstance(doc.get("port"), bool):
            cfg["port"] = doc["port"]
            cfg["have_cfg"] = True
        if isinstance(doc.get("token"), str):
            cfg["token"] = doc["token"]
            cfg["have_cfg"] = True
        if doc.get("enabled") is False:
            cfg["enabled"] = False
    env_tok = (env.get("LLAMADSH_AGENT_TOKEN") or "").strip()
    if env_tok:
        cfg["token"] = env_tok
    try:
        cfg["port"] = int((env.get("LLAMADSH_AGENT_PORT") or "").strip())
    except ValueError:
        pass
    if env.get("LLAMADSH_AGENT_DISABLE") == "1":
        cfg["enabled"] = False
    cfg["base"] = "http://127.0.0.1:%d/api/" % cfg["port"]
    return cfg


def timeout_from_env(env=None):
    """LLAMADSH_AGENT_TIMEOUT(秒) → 夹到 [5, 3600]; 未设/非法 → 600。"""
    env = os.environ if env is None else env
    try:
        ts = int((env.get("LLAMADSH_AGENT_TIMEOUT") or "").strip())
    except ValueError:
        return DEFAULT_TIMEOUT
    if ts <= 0:
        return DEFAULT_TIMEOUT
    return max(MIN_TIMEOUT, min(MAX_TIMEOUT, ts))


# ------------------------------------------------------------------ 命令解析 --

def _num(tok):
    try:
        v = float(tok)
    except ValueError:
        return None
    if not math.isfinite(v) or v <= 0.0:
        return None
    return int(v) if v.is_integer() else v


def try_parse(argv):
    """argv(不含程序名) → (method, path, body, error)。与 Windows AgentCli.TryParse 逐条对齐。"""
    method, path, body = "GET", "status", ""
    if not argv:
        return method, path, body, ""
    cmd = argv[0].strip().lower()
    rest = argv[1:]
    if cmd in ("help", "-h", "--help"):
        return method, "__help__", body, ""
    if cmd == "status":
        return method, path, body, ""
    if cmd == "monitor":
        return method, "monitor", body, ""
    if cmd == "ping":
        return method, "ping", body, ""
    if cmd == "logs":
        # cli logs [行数] [level=error|warn|info] [grep=文本] [after=序号]
        # after= 是增量游标: 响应里的 boot/gap 用来发现"启动器重启过, 游标已失效"
        n, q = 200, ""
        for tok in rest:
            eq = tok.find("=")
            if eq <= 0:
                try:
                    n = int(tok)
                except ValueError:
                    n = 0
                if n < 1 or n > 2000:
                    return method, path, body, "logs 行数需为 1~2000"
                continue
            key, val = tok[:eq].lower(), tok[eq + 1:]
            if key in ("level", "grep"):
                q += "&" + key + "=" + quote(val, safe="")
            elif key == "after":
                try:
                    af = int(val)
                except ValueError:
                    af = -1
                if af < 0:
                    return method, path, body, "logs after 需为非负整数"
                q += "&after=%d" % af
            else:
                return method, path, body, "logs 不支持参数 " + key + "（可用: 行数 / level= / grep= / after=）"
        return method, "logs?n=%d%s" % (n, q), body, ""
    if cmd == "profiles":
        # Windows 侧 `profiles` 只查询; `profiles use <名>` 在 Linux 版作为 `profile use` 的等价写法
        if len(rest) >= 2 and rest[0].lower() == "use" and rest[1].strip():
            cmd, rest = "profile", rest
        else:
            return method, "profiles", body, ""
    if cmd == "profile":
        if len(rest) < 2 or rest[0].lower() != "use" or not rest[1].strip():
            return method, path, body, "用法: cli profile use <方案名>"
        return "POST", "profiles/use", json.dumps({"name": rest[1]}, ensure_ascii=False), ""
    if cmd == "breaker":
        if not rest:
            return method, "breaker", body, ""
        sub = rest[0].lower()
        method, path = "POST", "breaker"
        if sub in ("on", "off"):
            return method, path, json.dumps({"enabled": sub == "on"}), ""
        if sub == "set":
            if len(rest) < 3 or rest[1].lower() not in ("pct", "percent", "gb"):
                return method, path, body, "用法: cli breaker set pct|gb <数值>"
            val = _num(rest[2])
            if val is None:
                return method, path, body, "阈值需为正数"
            return method, path, json.dumps(
                {"type": "gb" if rest[1].lower() == "gb" else "pct", "value": val}), ""
        return method, path, body, "breaker 子命令: (空)=查询 | on | off | set pct|gb <数值>"
    if cmd in ("llama", "dsh"):
        sub = rest[0].lower() if rest else ""
        if sub not in ("start", "stop"):
            return method, path, body, "用法: cli " + cmd + " start|stop"
        return "POST", cmd + "/" + sub, body, ""
    if cmd == "light":
        sub = rest[0].lower() if rest else "toggle"
        method, path = "POST", "lightweight"
        if sub == "toggle":
            return method, path, '{"toggle":true}', ""
        if sub in ("on", "off"):
            return method, path, '{"on":%s}' % ("true" if sub == "on" else "false"), ""
        return method, path, body, "用法: cli light on|off|toggle"
    if cmd == "window":
        sub = rest[0].lower() if rest else "show"
        if sub not in ("show", "hide", "minimize"):
            return method, path, body, "用法: cli window show|hide|minimize"
        return "POST", "window", json.dumps({"action": sub}), ""
    if cmd == "raw":
        sub = rest[0].lower() if rest else "slots"
        if sub not in ("slots", "props", "health"):
            return method, path, body, "raw 仅支持 slots|props|health"
        return method, "llama/raw?path=" + sub, body, ""
    if cmd == "save":
        # 空 body 会被服务端拒绝(Linux 的 config/save 必须带 config 对象, 与 Windows 的
        # "空 body=保存当前界面配置"语义不同)。这里自己组装: GET profiles 取 current 方案,
        # 包成 {"config": <整份配置>} 再发 —— 与 CLI 只读服务状态、不持 UI 状态的定位一致。
        return "__save__", "", body, ""
    if cmd == "quit":
        stop = not any(a.lower() == "--no-stop" for a in rest)
        return "POST", "quit", '{"stop_services":%s}' % ("true" if stop else "false"), ""
    if cmd == "api":
        # 逃生舱: cli api GET /api/any  /  cli api POST /api/x {"json"}
        if len(rest) < 2:
            return method, path, body, "用法: cli api GET|POST /api/<path> [json]"
        method = rest[0].upper()
        if method not in ("GET", "POST"):
            return method, path, body, "方法只支持 GET|POST"
        path = rest[1].lstrip("/")
        if path[:4].lower() == "api/":
            path = path[4:]
        body = rest[2] if len(rest) > 2 else ""
        return method, path, body, ""
    return method, path, body, "未知命令 \"" + cmd + "\"; 见 cli help"


# ------------------------------------------------------------------ HTTP --

def call(method, url, body, token, timeout):
    """发一次请求 → 退出码。响应体原样落到 stdout 的那一行里。"""
    data = None
    headers = {}
    if method != "GET":
        data = (body or "{}").encode("utf-8")
        headers["Content-Type"] = "application/json"
    if token:
        headers["X-Auth"] = token
        # urllib 会把头名改写成 "X-auth"; 服务端按大小写不敏感取, 仍对得上。
    headers["Host"] = "127.0.0.1"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            status, text = resp.status, resp.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as ex:          # 接口答了但失败: 4xx/5xx → 1
        try:
            text = ex.read().decode("utf-8", "replace")
        except Exception:
            text = ""
        status = ex.code
    except (socket.timeout, TimeoutError):        # 包括 "读取超时"(挂起)
        return _emit({"ok": False, "timeout": True,
                      "error": "等待超过 %ds；服务端可能仍在执行，勿直接重试，先用 status/logs 确认" % timeout,
                      "url": url, "hint": "可设 LLAMADSH_AGENT_TIMEOUT=<秒> 放宽等待"}, 3)
    except urllib.error.URLError as ex:
        if isinstance(ex.reason, (socket.timeout, TimeoutError)):
            return _emit({"ok": False, "timeout": True,
                          "error": "等待超过 %ds；服务端可能仍在执行，勿直接重试，先用 status/logs 确认" % timeout,
                          "url": url, "hint": "可设 LLAMADSH_AGENT_TIMEOUT=<秒> 放宽等待"}, 3)
        return _emit({"ok": False, "error": "不可达: %s" % ex.reason, "url": url}, 2)
    except OSError as ex:                         # ConnectionRefused/Reset、DNS、端口被占
        return _emit({"ok": False, "error": "不可达: %s" % ex, "url": url}, 2)
    except ValueError as ex:                      # urllib 对畸形 URL 的报错
        return _emit({"ok": False, "error": str(ex), "url": url}, 2)

    # stdout 必须是 JSON: 服务端答的本来就是一行 {"ok":...}; 不是 JSON 时包起来而不原样打印
    try:
        payload = json.loads(text)
    except ValueError:
        payload = {"ok": False, "error": "响应不是 JSON", "status": status, "raw": text[:4000]}
    if not isinstance(payload, dict):
        payload = {"ok": False, "error": "响应不是 JSON 对象", "status": status, "raw": text[:4000]}
    if status >= 400:
        payload.setdefault("error", "HTTP %d" % status)
        return _emit(dict(payload, status=status, ok=False), 1)
    return _emit(payload, 0 if payload.get("ok") is True else 1)


# ------------------------------------------------------------------ 入口 --

def cli_main(argv, timeout=None):
    argv = [str(a) for a in (argv or [])]
    if timeout is None:
        timeout = timeout_from_env()
    cfg = agent_config()
    cmd = argv[0].strip().lower() if argv else "help"
    if cmd in ("help", "-h", "--help"):
        return _emit({"ok": True, "help": HELP}, 0)
    if cmd == "url":
        return _emit({"ok": cfg["have_cfg"], "base": cfg["base"][:-1], "config": cfg["config"]},
                     0 if cfg["have_cfg"] else 2)
    if cmd == "token":
        ok = cfg["have_cfg"] and bool(cfg["token"]) and cfg["enabled"]
        return _emit({"ok": ok, "port": cfg["port"], "token": cfg["token"], "config": cfg["config"]},
                     0 if ok else 2)
    if not cfg["enabled"]:
        return _emit({"ok": False, "error": "Agent 接口已被禁用(agent.json enabled=false 或 "
                                            "LLAMADSH_AGENT_DISABLE=1)"}, 2)

    method, path, body, err = try_parse(argv)
    if err:
        return _fail(err)
    if method == "__save__":
        st, txt = _raw("GET", cfg["base"] + "profiles", cfg["token"], min(PING_TIMEOUT, timeout))
        if st != 200:
            return _emit({"ok": False, "error": "取当前方案失败(HTTP %s): %s" % (st, txt[:200])}, 1)
        try:
            doc = json.loads(txt)
        except ValueError:
            return _emit({"ok": False, "error": "profiles 响应不是 JSON"}, 1)
        config = {"Profiles": doc.get("configs") or {}, "CurrentProfile": doc.get("current") or ""}
        if not config["CurrentProfile"] or not config["Profiles"]:
            return _emit({"ok": False, "error": "服务端没有可保存的方案"}, 1)
        method, path, body = "POST", "config/save", json.dumps(
            {"config": config, "note": "cli save"}, ensure_ascii=False)
    if cmd == "window":
        # Linux 版没有原生窗口: 界面是浏览器标签页(或托盘拉起的 GTK 窗), 启动器不持有可 show/hide
        # 的句柄。不发请求、不假装成功。
        return _emit({"ok": False, "error": "Linux 版无原生窗口(window 命令不可用): 主界面是浏览器"
                                            "页面 http://127.0.0.1:%d/, 请直接开关该标签页" % cfg["port"],
                      "action": (argv[1].lower() if len(argv) > 1 else "show")}, 1)

    url = cfg["base"] + path
    # 先探活再当它在跑: agent.json 是上次启动留下的, 端口上现在可能是别的进程或什么都没有。
    alive = probe(cfg["base"] + "ping", cfg["token"], min(PING_TIMEOUT, timeout))
    if alive == "timeout":
        # 探活都等不到回应 = 进程卡死; 与"连不上"不同, 服务端可能正在执行上一个请求
        return _emit({"ok": False, "timeout": True,
                      "error": "等待超过 %ds；服务端可能仍在执行，勿直接重试，先用 status/logs 确认" % timeout,
                      "url": url, "hint": "可设 LLAMADSH_AGENT_TIMEOUT=<秒> 放宽等待"}, 3)
    if alive is not True:
        return _emit({"ok": False, "error": "不可达: 127.0.0.1:%d 上的启动器接口没有响应(GET /api/ping)"
                                            % cfg["port"],
                      "url": url, "hint": "启动器是否在跑? 见 " + cfg["config"]}, 2)
    return call(method, url, body, cfg["token"], timeout)


def _raw(method, url, token, timeout):
    """不走 _emit 的原始请求(cli save 组装 body 用): 返回 (status, text)。"""
    data = None
    headers = {}
    if method != "GET":
        data = (body or "{}").encode("utf-8")
        headers["Content-Type"] = "application/json"
    if token:
        headers["X-Auth"] = token
    headers["Host"] = "127.0.0.1"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, resp.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as ex:
        try:
            return ex.code, ex.read().decode("utf-8", "replace")
        except Exception:
            return ex.code, ""
    except Exception as ex:
        return 0, str(ex)


def probe(url, token, timeout):
    """GET /api/ping: True=在跑, "timeout"=挂起, False=不在(拒绝/非 2xx)。"""
    try:
        req = urllib.request.Request(url, headers={"X-Auth": token or "", "Host": "127.0.0.1"})
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return 200 <= resp.status < 300
    except (socket.timeout, TimeoutError):
        return "timeout"
    except urllib.error.URLError as ex:
        if isinstance(ex.reason, (socket.timeout, TimeoutError)):
            return "timeout"
        return False
    except Exception:
        return False


if __name__ == "__main__":
    sys.exit(cli_main(sys.argv[1:]))
