#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""llamadsh-cli(cli.py) 的行为级自检, 独立运行: python3 selftest_cli.py, 失败数 = 退出码。

做法: 进程内起一个假启动器(ThreadingHTTPServer, 随机端口, 校验 X-Auth, 返回固定 JSON),
把 HOME 指到临时目录并写入 agent.json, 逐个子命令真跑 cli.cli_main / 子进程, 断言
stdout 是合法 JSON、字段与退出码正确。不碰用户真实的 ~/.dsh_launcher_logs。
"""
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

APP = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, APP)
os.environ.pop("LLAMADSH_AGENT_TIMEOUT", None)
os.environ.pop("LLAMADSH_AGENT_TOKEN", None)
os.environ.pop("LLAMADSH_AGENT_PORT", None)
os.environ.pop("LLAMADSH_AGENT_DISABLE", None)

import cli  # noqa: E402

TOKEN = "test-token-abc123"
RESULTS = []
HANG_PATHS = ("/api/hang",)


def check(name, cond, detail=""):
    RESULTS.append(bool(cond))
    print("PASS  %s" % name if cond else "FAIL  %s%s" % (name, ("  | " + str(detail)[:600]) if detail else ""))


class Fake(BaseHTTPRequestHandler):
    seen = []
    status_override = {}

    def log_message(self, *a):
        pass

    def _run(self):
        path = self.path
        body = None
        n = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(n) if n else b""
        if raw:
            try:
                body = json.loads(raw.decode("utf-8"))
            except ValueError:
                body = {"_raw": raw.decode("utf-8", "replace")}
        Fake.seen.append({"method": self.command, "path": path, "body": body,
                          "auth": self.headers.get("X-Auth"), "host": self.headers.get("Host"),
                          "ctype": self.headers.get("Content-Type")})
        if path in HANG_PATHS:
            time.sleep(30)
            return
        if path == "/api/ping":
            return self._send(200, {"ok": True, "app": "fake", "cli": "", "path": path})
        if (self.headers.get("X-Auth") or "") != TOKEN:
            return self._send(401, {"ok": False, "error": "unauthorized"})
        if path == "/api/fail":
            return self._send(200, {"ok": False, "error": "boom"})
        if path == "/api/http500":
            return self._send(500, {"ok": False, "error": "internal"})
        if path == "/api/notjson":
            return self._send(200, b"<html>oops</html>", "text/html")
        if path == "/api/profiles" and self.command == "GET":
            # cli save 要先 GET profiles 组装 config(save 现在是两段式, OCR 审查 Med-5)
            return self._send(200, {"ok": True, "path": path, "current": "fast",
                                    "names": ["fast"], "configs": {"fast": {"DshDir": "/d"}}})
        if path == "/api/echo" and self.command == "POST":
            return self._send(200, {"ok": True, "got": body, "path": path})
        code = Fake.status_override.get(path)
        payload = {"ok": True, "path": path, "method": self.command, "body": body,
                   "query": path.split("?", 1)[1] if "?" in path else ""}
        if path.startswith("/api/logs"):
            payload["lines"] = ["l1", "l2"]
        if path.startswith("/api/llama/raw"):
            payload["raw"] = True
        return self._send(code or 200, payload)

    def _send(self, code, obj, ctype="application/json"):
        data = obj if isinstance(obj, bytes) else json.dumps(obj).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    do_GET = _run
    do_POST = _run


def run(args, timeout=None, home=None, env_extra=None):
    """进程内跑 cli_main, 返回 (code, 解析后的 stdout JSON, 原始 stdout 行数)。"""
    old_home = os.environ.get("HOME")
    old = {k: os.environ.get(k) for k in ("LLAMADSH_AGENT_TIMEOUT", "LLAMADSH_AGENT_TOKEN",
                                          "LLAMADSH_AGENT_PORT", "LLAMADSH_AGENT_DISABLE")}
    for k in old:
        os.environ.pop(k, None)
    if home is not None:
        os.environ["HOME"] = home
    for k, v in (env_extra or {}).items():
        os.environ[k] = v
    real_out = sys.stdout
    cap = io.StringIO()
    sys.stdout = cap
    Fake.seen = []
    try:
        code = cli.cli_main(args, timeout=timeout)
    finally:
        sys.stdout = real_out
        if old_home is None:
            os.environ.pop("HOME", None)
        else:
            os.environ["HOME"] = old_home
        for k in old:
            os.environ.pop(k, None)          # env_extra 设过的也要清掉, 不外泄到后面的用例
        for k, v in old.items():
            if v is not None:
                os.environ[k] = v
    text = cap.getvalue()
    lines = [ln for ln in text.split("\n") if ln]
    try:
        return code, json.loads(text), len(lines)
    except ValueError:
        return code, {"_unparsed": text}, len(lines)


def run_proc(args, home, env_extra=None):
    env = dict(os.environ, HOME=home)
    for k in ("LLAMADSH_AGENT_TIMEOUT", "LLAMADSH_AGENT_TOKEN", "LLAMADSH_AGENT_PORT",
              "LLAMADSH_AGENT_DISABLE"):
        env.pop(k, None)
    env.update(env_extra or {})
    p = subprocess.run([sys.executable, os.path.join(APP, "cli.py")] + args, env=env,
                       stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60)
    return p.returncode, p.stdout.decode("utf-8"), p.stderr.decode("utf-8")


def write_agent(home, port, token=TOKEN, enabled=True):
    os.makedirs(os.path.join(home, ".dsh_launcher_logs"), exist_ok=True)
    with open(os.path.join(home, ".dsh_launcher_logs", "agent.json"), "w") as f:
        json.dump({"port": port, "token": token, "enabled": enabled}, f)


def main():
    srv = ThreadingHTTPServer(("127.0.0.1", 0), Fake)
    srv.daemon_threads = True
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    port = srv.server_address[1]
    tmp = tempfile.mkdtemp(prefix="clicfg_")
    home_up = os.path.join(tmp, "up")
    home_none = os.path.join(tmp, "none")
    home_dis = os.path.join(tmp, "dis")
    home_bad = os.path.join(tmp, "badtok")
    write_agent(home_up, port)
    write_agent(home_dis, port, enabled=False)
    write_agent(home_bad, port, token="wrong-token")
    try:
        # —— 每条命令: 请求行 + 请求体 + 退出码 + stdout 单行 JSON ——
        table = [
            (["status"], "GET", "/api/status", None),
            (["monitor"], "GET", "/api/monitor", None),
            (["ping"], "GET", "/api/ping", None),
            (["logs"], "GET", "/api/logs?n=200", None),
            (["logs", "300"], "GET", "/api/logs?n=300", None),
            (["logs", "50", "level=error", "grep=a b&c", "after=42"],
             "GET", "/api/logs?n=50&level=error&grep=a%20b%26c&after=42", None),
            (["profiles"], "GET", "/api/profiles", None),
            (["breaker"], "GET", "/api/breaker", None),
            (["raw"], "GET", "/api/llama/raw?path=slots", None),
            (["raw", "props"], "GET", "/api/llama/raw?path=props", None),
            (["raw", "health"], "GET", "/api/llama/raw?path=health", None),
            (["profile", "use", "fast"], "POST", "/api/profiles/use", {"name": "fast"}),
            (["profiles", "use", "fast"], "POST", "/api/profiles/use", {"name": "fast"}),
            (["breaker", "on"], "POST", "/api/breaker", {"enabled": True}),
            (["breaker", "off"], "POST", "/api/breaker", {"enabled": False}),
            (["breaker", "set", "pct", "90"], "POST", "/api/breaker", {"type": "pct", "value": 90}),
            (["breaker", "set", "percent", "85.5"], "POST", "/api/breaker", {"type": "pct", "value": 85.5}),
            (["breaker", "set", "gb", "20"], "POST", "/api/breaker", {"type": "gb", "value": 20}),
            (["llama", "start"], "POST", "/api/llama/start", None),
            (["llama", "stop"], "POST", "/api/llama/stop", None),
            (["dsh", "start"], "POST", "/api/dsh/start", None),
            (["dsh", "stop"], "POST", "/api/dsh/stop", None),
            (["light", "toggle"], "POST", "/api/lightweight", {"toggle": True}),
            (["light"], "POST", "/api/lightweight", {"toggle": True}),
            (["light", "on"], "POST", "/api/lightweight", {"on": True}),
            (["light", "off"], "POST", "/api/lightweight", {"on": False}),
            # save 是两段式: GET profiles 组装 {"config": 整份配置} → POST config/save
            (["save"], "POST", "/api/config/save",
             {"config": {"Profiles": {"fast": {"DshDir": "/d"}}, "CurrentProfile": "fast"},
              "note": "cli save"}),
            (["quit"], "POST", "/api/quit", {"stop_services": True}),
            (["quit", "--no-stop"], "POST", "/api/quit", {"stop_services": False}),
            (["api", "GET", "/api/status"], "GET", "/api/status", None),
            (["api", "GET", "api/status"], "GET", "/api/status", None),
            (["api", "POST", "/api/echo", '{"x": 1, "s": "中文"}'], "POST", "/api/echo", {"x": 1, "s": "中文"}),
            (["api", "post", "echo", '{"k": [1, 2]}'], "POST", "/api/echo", {"k": [1, 2]}),
            (["api", "POST", "/api/echo"], "POST", "/api/echo", {}),
        ]
        for args, method, path, body in table:
            Fake.seen = []
            code, out, nlines = run(args, home=home_up)
            label = "cli " + " ".join(args)
            check("%s → 退出码 0" % label, code == 0, "code=%s out=%s" % (code, out))
            check("%s → stdout 恰好一行合法 JSON" % label, nlines == 1 and "_unparsed" not in out, repr(out))
            check("%s → %s %s" % (label, method, path),
                  any(r["method"] == method and r["path"] == path for r in Fake.seen),
                  json.dumps(Fake.seen, ensure_ascii=False))
            if body is not None:
                got = [r["body"] for r in Fake.seen if r["method"] == method]
                check("%s → 请求体 %s" % (label, json.dumps(body, ensure_ascii=False)),
                      got == [body], json.dumps(got, ensure_ascii=False))
            check("%s → 响应 JSON 原样透出" % label,
                  out.get("ok") is True and (out.get("path") or "").split("?")[0] == path.split("?")[0], str(out))

        Fake.seen = []
        run(["logs", "300"], home=home_up)
        req = [r for r in Fake.seen if r["path"].startswith("/api/logs")][0]
        check("logs 300 的查询串为 n=300", req["path"] == "/api/logs?n=300", req["path"])
        check("所有请求带 X-Auth=agent.json 的 token 且 Host 为 127.0.0.1",
              all(r["auth"] == TOKEN and r["host"] == "127.0.0.1" for r in Fake.seen),
              json.dumps(Fake.seen))
        Fake.seen = []
        run(["llama", "start"], home=home_up)
        check("POST 的 Content-Type 为 application/json", Fake.seen[-1]["ctype"] == "application/json",
              str(Fake.seen[-1]))
        check("每个命令先 GET /api/ping 探活", Fake.seen[0]["path"] == "/api/ping", str(Fake.seen[0]))
        run(["status"], home=home_up)
        check("ping 不计入业务请求: status 共发 2 个请求(ping + status)",
              [r["path"] for r in Fake.seen] == ["/api/ping", "/api/status"], str(Fake.seen))

        # —— 参数错误(不发请求, 退出码 1) ——
        for args in (["logs", "0"], ["logs", "5000"], ["logs", "abc"], ["logs", "x=1"], ["logs", "after=-1"],
                     ["profile"], ["profile", "use"], ["breaker", "set"], ["breaker", "set", "pct"],
                     ["breaker", "set", "pct", "0"], ["breaker", "set", "pct", "-1"], ["breaker", "set", "pct", "x"],
                     ["breaker", "bogus"], ["llama"], ["llama", "restart"], ["dsh", "x"], ["light", "x"],
                     ["window", "x"], ["raw", "x"], ["api"], ["api", "DELETE", "/api/x"], ["bogus"]):
            Fake.seen = []
            code, out, nlines = run(args, home=home_up)
            check("参数错误 cli %s → 退出码 1 + ok:false + 不发请求" % " ".join(args),
                  code == 1 and nlines == 1 and out.get("ok") is False and out.get("error")
                  and not Fake.seen, "code=%s out=%s seen=%s" % (code, out, Fake.seen))

        # —— window: 业务失败, 不发请求 ——
        for args in (["window", "hide"], ["window", "show"], ["window", "minimize"], ["window"]):
            Fake.seen = []
            code, out, nlines = run(args, home=home_up)
            check("%s → 退出码 1 + ok:false + 不发请求(不假装成功)" % " ".join(args),
                  code == 1 and nlines == 1 and out.get("ok") is False and "Linux" in out.get("error", "")
                  and not Fake.seen, "code=%s out=%s" % (code, out))

        # —— 服务端业务失败 / HTTP 错误 ——
        code, out, nlines = run(["api", "GET", "/api/fail"], home=home_up)
        check("服务返回 ok:false → 退出码 1, 响应原样", code == 1 and nlines == 1 and out.get("error") == "boom", str(out))
        code, out, nlines = run(["api", "GET", "/api/http500"], home=home_up)
        check("服务返回 HTTP 500 → 退出码 1", code == 1 and nlines == 1 and out.get("ok") is False
              and out.get("status") == 500, str(out))
        code, out, nlines = run(["api", "GET", "/api/notjson"], home=home_up)
        check("服务返回非 JSON → stdout 仍是单行 JSON, 退出码 1",
              code == 1 and nlines == 1 and out.get("ok") is False and "oops" in out.get("raw", ""), str(out))

        # —— 鉴权失败 ——
        code, out, nlines = run(["status"], home=home_bad)
        check("鉴权失败(agent.json 里 token 不对) → 退出码 1 + stdout 单行 JSON",
              code == 1 and nlines == 1 and out.get("ok") is False, "code=%s out=%s" % (code, out))
        code, out, nlines = run(["status"], home=home_bad, env_extra={"LLAMADSH_AGENT_TOKEN": TOKEN + " "})
        check("LLAMADSH_AGENT_TOKEN 覆盖 agent.json 里错的 token → 成功(首尾空白裁掉)",
              code == 0 and out.get("ok") is True, str(out))

        # —— 服务未启动: 端口上没人 → 2 ——
        dead = ThreadingHTTPServer(("127.0.0.1", 0), Fake)
        dead_port = dead.server_address[1]
        dead.server_close()
        home_dead = os.path.join(tmp, "dead")
        write_agent(home_dead, dead_port)
        code, out, nlines = run(["status"], home=home_dead)
        check("服务未启动(端口拒绝) → 退出码 2 + ok:false", code == 2 and nlines == 1 and out.get("ok") is False,
              "code=%s out=%s" % (code, out))
        # 没有 agent.json 时按默认端口 8788 去连 —— 本机可能真有启动器在跑, 用环境变量把端口指到死端口,
        # 这条用例才不依赖机器现状。
        code, out, nlines = run(["status"], home=home_none, env_extra={"LLAMADSH_AGENT_PORT": str(dead_port)})
        check("agent.json 不存在 + 端口无人 → 退出码 2", code == 2 and nlines == 1 and out.get("ok") is False, str(out))

        # —— 已禁用 → 2 ——
        code, out, nlines = run(["status"], home=home_dis)
        check("agent.json enabled=false → 退出码 2", code == 2 and nlines == 1 and out.get("ok") is False
              and "禁用" in out.get("error", ""), str(out))
        code, out, nlines = run(["status"], home=home_up, env_extra={"LLAMADSH_AGENT_DISABLE": "1"})
        check("LLAMADSH_AGENT_DISABLE=1 → 退出码 2 + 不发请求", code == 2 and nlines == 1 and not Fake.seen, str(out))

        # —— 超时 → 3 ——
        code, out, nlines = run(["api", "GET", "/api/hang"], home=home_up, timeout=2)
        check("服务挂起 → 退出码 3 + timeout:true(结果未知)", code == 3 and nlines == 1
              and out.get("timeout") is True and out.get("ok") is False, "code=%s out=%s" % (code, out))

        # 端口上有个"接受连接但不应答"的进程(卡死的启动器): 探活也超时 → 3
        import socket
        stuck = socket.socket()
        stuck.bind(("127.0.0.1", 0))
        stuck.listen(8)
        home_stuck = os.path.join(tmp, "stuck")
        write_agent(home_stuck, stuck.getsockname()[1])
        t0 = time.time()
        code, out, nlines = run(["status"], home=home_stuck, timeout=1)
        check("端口被挂起进程占着 → 探活超时 → 退出码 3",
              code == 3 and nlines == 1 and out.get("timeout") is True, "code=%s out=%s" % (code, out))
        check("内部函数可直接传超时秒数(1s 超时在 5s 内返回)", time.time() - t0 < 5, "%.1fs" % (time.time() - t0))
        stuck.close()

        # —— 超时环境变量 ——
        check("LLAMADSH_AGENT_TIMEOUT 未设 → 600", cli.timeout_from_env({}) == 600, "")
        check("LLAMADSH_AGENT_TIMEOUT=30 → 30", cli.timeout_from_env({"LLAMADSH_AGENT_TIMEOUT": "30"}) == 30, "")
        check("下限 5", cli.timeout_from_env({"LLAMADSH_AGENT_TIMEOUT": "1"}) == 5, "")
        check("上限 3600", cli.timeout_from_env({"LLAMADSH_AGENT_TIMEOUT": "99999"}) == 3600, "")
        check("非法值 → 默认 600", cli.timeout_from_env({"LLAMADSH_AGENT_TIMEOUT": "abc"}) == 600
              and cli.timeout_from_env({"LLAMADSH_AGENT_TIMEOUT": "0"}) == 600, "")
        t0 = time.time()
        code, out, nlines = run(["api", "GET", "/api/hang"], home=home_up,
                                env_extra={"LLAMADSH_AGENT_TIMEOUT": "2"})
        check("子进程走环境变量 LLAMADSH_AGENT_TIMEOUT=2(夹到下限 5) → 退出码 3",
              code == 3 and out.get("timeout") is True and time.time() - t0 >= 5, "code=%s" % code)

        # —— token / url(本地读取, 不发请求) ——
        Fake.seen = []
        code, out, nlines = run(["token"], home=home_up)
        check("token → 退出码 0 + port/token/config", code == 0 and nlines == 1 and out.get("token") == TOKEN
              and out.get("port") == port and out.get("config") == os.path.join(home_up, ".dsh_launcher_logs", "agent.json")
              and not Fake.seen, str(out))
        code, out, nlines = run(["url"], home=home_up)
        check("url → 退出码 0 + base", code == 0 and out.get("base") == "http://127.0.0.1:%d/api" % port, str(out))
        code, out, nlines = run(["token"], home=home_none)
        check("无 agent.json 时 token → 退出码 2 + port 回落默认 8788", code == 2 and out.get("port") == 8788, str(out))
        code, out, nlines = run(["url"], home=home_none)
        check("无 agent.json 时 url → 退出码 2", code == 2 and out.get("ok") is False, str(out))
        code, out, nlines = run(["token"], home=home_up, env_extra={"LLAMADSH_AGENT_PORT": "19999"})
        check("LLAMADSH_AGENT_PORT 覆盖端口", code == 0 and out.get("port") == 19999, str(out))
        code, out, nlines = run(["token"], home=home_dis)
        check("已禁用时 token → 退出码 2", code == 2, str(out))

        # —— help ——
        for a in (["help"], ["-h"], ["--help"], []):
            code, out, nlines = run(a, home=home_up)
            check("cli %s → 退出码 0 + 单行 JSON(含 help 文本)" % " ".join(a),
                  code == 0 and nlines == 1 and out.get("ok") is True and "breaker" in out.get("help", ""), str(out)[:200])

        # —— 命令大小写不敏感 / 前后空白 ——
        code, out, nlines = run(["STATUS"], home=home_up)
        check("命令大小写不敏感(STATUS)", code == 0 and out.get("path") == "/api/status", str(out))
        code, out, nlines = run(["Breaker", "SET", "GB", "12"], home=home_up)
        check("子命令大小写不敏感(breaker SET GB 12)", code == 0 and Fake.seen[-1]["body"] == {"type": "gb", "value": 12},
              str(Fake.seen[-1:]))

        # —— 真子进程: 两种入口 + 包装脚本 ——
        code, so, se = run_proc(["status"], home_up)
        check("python3 cli.py status → 退出码 0 + 一行 JSON", code == 0 and so.count("\n") == 1
              and json.loads(so).get("ok") is True, "code=%s %r %r" % (code, so[:200], se[:200]))
        code, so, se = run_proc(["api", "GET", "/api/fail"], home_up)
        check("python3 cli.py … ok:false → 退出码 1", code == 1, "code=%s" % code)
        code, so, se = run_proc(["status"], home_dead)
        check("python3 cli.py … 服务未启动 → 退出码 2", code == 2, "code=%s %r" % (code, so[:200]))
        code, so, se = run_proc(["bogus"], home_up)
        check("python3 cli.py bogus → 退出码 1 + JSON", code == 1 and json.loads(so).get("ok") is False, str(code))
        code, so, se = run_proc(["window", "hide"], home_up, env_extra={"PYTHONIOENCODING": "ascii"})
        check("stdout 编码为 ascii 时含中文的 JSON 仍按 UTF-8 字节输出",
              code == 1 and so.count("\n") == 1 and "Linux" in json.loads(so).get("error", ""),
              repr(so[:120]))

        env = dict(os.environ, HOME=home_up)
        for k in ("LLAMADSH_AGENT_TIMEOUT", "LLAMADSH_AGENT_TOKEN", "LLAMADSH_AGENT_PORT",
                  "LLAMADSH_AGENT_DISABLE"):
            env.pop(k, None)
        code_p = subprocess.run([sys.executable, os.path.join(APP, "main.py"), "cli", "status"], env=env,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=120)
        so = code_p.stdout.decode("utf-8", "replace")
        check("python3 main.py cli status → 退出码 0 + 一行 JSON(不拉起启动器)",
              code_p.returncode == 0 and so.count("\n") == 1 and json.loads(so).get("path") == "/api/status",
              "code=%s out=%r err=%r" % (code_p.returncode, so[:300], code_p.stderr.decode("utf-8", "replace")[-400:]))
        code_p = subprocess.run([sys.executable, os.path.join(APP, "main.py"), "cli", "bogus"], env=env,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=120)
        check("python3 main.py cli bogus → 退出码 1",
              code_p.returncode == 1 and json.loads(code_p.stdout.decode("utf-8")).get("ok") is False,
              "code=%s" % code_p.returncode)

        wrap = os.path.join(APP, "llamadsh-cli")
        check("llamadsh-cli 包装脚本存在且可执行", os.path.isfile(wrap) and os.access(wrap, os.X_OK), wrap)
        if os.path.isfile(wrap) and os.access(wrap, os.X_OK):
            p = subprocess.run([wrap, "status"], env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60)
            so = p.stdout.decode("utf-8")
            check("llamadsh-cli status → 退出码 0 + 一行 JSON", p.returncode == 0 and so.count("\n") == 1
                  and json.loads(so).get("ok") is True, "code=%s %r %r" % (p.returncode, so[:200], p.stderr[:200]))
            p = subprocess.run([wrap, "breaker", "set", "pct", "90"], env=env, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, timeout=60, cwd="/")
            check("llamadsh-cli 从其它目录调用仍可用(cd /)", p.returncode == 0 and json.loads(p.stdout.decode("utf-8")).get("ok") is True,
                  "code=%s %r" % (p.returncode, p.stdout[:200]))
            p = subprocess.run([wrap], env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60)
            check("llamadsh-cli 无参数 → help(退出码 0 + JSON)", p.returncode == 0
                  and json.loads(p.stdout.decode("utf-8")).get("help"), p.stdout[:200])

        # —— 源码级: main.py 的分流不破坏血统切换顺序(selftest §32 的同一条断言) ——
        with open(os.path.join(APP, "main.py"), encoding="utf-8") as f:
            src = f.read()
        # 与 selftest §32 同一种找法(行首找真正的 import 语句, 不被头部注释里的同名文字干扰)
        i_reset = src.find("lineage.reset_if_sudo()")
        i_applog = src.find("\nimport applog\n")
        i_cli = src.find("\n    import cli\n")
        check("main.py: cli 分流位于血统切换之后、import applog 之前",
              0 < i_reset < i_cli < i_applog, "reset@%s cli@%s applog@%s" % (i_reset, i_cli, i_applog))
        with open(os.path.join(APP, "cli.py"), encoding="utf-8") as f:
            csrc = f.read()
        check("cli.py 不在模块顶层展开 ~(只在调用时读 agent.json)",
              "expanduser(\"~\")" not in csrc.split("def agent_config", 1)[0], "")
    finally:
        srv.shutdown()
        srv.server_close()
        shutil.rmtree(tmp, ignore_errors=True)

    fails = RESULTS.count(False)
    print("\nselftest_cli: %d 项, PASS %d, FAIL %d" % (len(RESULTS), len(RESULTS) - fails, fails))
    return fails


if __name__ == "__main__":
    sys.exit(min(main(), 255))
