# -*- coding: utf-8 -*-
"""llama.cpp 变体/版本管理 + 更新链(CS Toolchain/UpdateService 变体部分的 Linux 适配)。

- 变体 = 独立目录(互不覆盖),存于方案 ProfileConfig.LlamaVariants;激活名 ActiveLlamaVariant。
- 版本身份 = `llama-server --version` 的 build 号(运行时探测,无本地清单)。
- 资产挑选(CS 52d1f36 Linux 化): 平台 token "-bin-ubuntu-" + .tar.gz;
  NVIDIA=CUDA(版本最高)+cudart 配对包, Intel=SYCL(fp16→fp32), AMD/默认=Vulkan;
  兜底链末位为 CPU 构建(-bin-ubuntu-x64)。
- 下载加固(d227f3c): .part 临时文件 + 原子改名 + size ±1% 对账 + 磁盘预检(3×, ≥512MB)。
- 落盘自检(0a7cf6d→d227f3c): 装完后实测 build,缺失/不一致按失败处理。
"""
import io
import json
import os
import re
import shutil
import stat
import subprocess
import tarfile
import tempfile
import threading
import time

import urllib.parse
import urllib.request

import applog
import monitor
import procman

GITHUB_API = "https://api.github.com"
MIRRORS = ("https://gh-proxy.com/", "https://ghfast.top/", "https://ghproxy.net/")
UA = {"User-Agent": "LlamaDSH-Launcher", "Accept": "application/vnd.github+json"}
PLATFORM_TOKEN = "-bin-ubuntu-"
ARCHIVE_SUFFIX = ".tar.gz"
DEFAULT_REPO = "ggml-org/llama.cpp"
UPDATE_TMP_ROOT = os.path.join(os.environ.get("XDG_CACHE_HOME", os.path.expanduser("~/.cache")),
                               "llamadsh", "updates")

# 外部工具托管目录标记(相对 ~): 这些目录里的后端由外部工具自己的界面管理
_FOREIGN_DIR_MARKERS = (
    os.path.join(".lmstudio", "extensions", "backends"),
)


def is_internal_or_foreign_dir(dir_):
    """(True, 原因): 目录是启动器更新器的内部工作目录, 或外部工具(LM Studio)托管的后端目录。

    这类目录不能作为变体登记/更新目标 —— 2026-12-03 Windows 变体污染事故: 中间目录/
    托管目录被登记成变体且标官方仓库后, 任何一个都能被官方预编译包覆盖(覆盖 LM Studio
    管理的后端即损坏)。Linux 侧没有全盘扫描面(变体只来自显式登记), 但同样的登记仍可能
    被检索/手填带进来, 更新链在入口处把闸守住。"""
    d = os.path.abspath(os.path.expanduser((dir_ or "").strip().strip('"')))
    if not d:
        return False, ""
    tmp_root = os.path.abspath(UPDATE_TMP_ROOT)
    if d == tmp_root or d.startswith(tmp_root + os.sep):
        return True, ("启动器更新器的内部工作目录(%s) —— 更新完成后会被清理, "
                      "不能作为变体/更新目标" % tmp_root)
    home = os.path.expanduser("~")
    for marker in _FOREIGN_DIR_MARKERS:
        m = os.path.abspath(os.path.join(home, marker))
        if d == m or d.startswith(m + os.sep):
            return True, ("外部工具(LM Studio)托管的后端目录 —— 请在 LM Studio 内更新, "
                          "启动器不应对它做预编译覆盖; 自管安装请在变体列表移除该登记")
    return False, ""

# 滚动扫描用严格形态: 纯 bNNNNN 或 内嵌build+hex短哈希(PrismML 形态) — d227f3c
RE_TAG_STRICT = re.compile(r"^(?:b(\d+)$|^[A-Za-z0-9_-]*b(\d{3,})-[0-9a-fA-F]{6,}$)")
RE_TAG_LOOSE = re.compile(r"^b(\d+)$", re.I)
RE_TAG_NUM = re.compile(r"^(\d+)$")
RE_TAG_EMBED = re.compile(r"b(\d{3,})", re.I)
RE_CUDA = re.compile(r"cuda-([\d.]+)-x64", re.I)

# 资产名来自远端 JSON, 会被拼进 UPDATE_TMP_ROOT 下的路径:
# 绝对路径或 ../ 直接逃出缓存目录, 必须先过形态白名单(对齐 Windows IsSafeAssetName)。
RE_ASSET_NAME = re.compile(r"^[A-Za-z0-9._\-]+$")


def is_safe_asset_name(name):
    return bool(name) and name == os.path.basename(name) and ".." not in name \
        and bool(RE_ASSET_NAME.match(name))


# ---------------------------------------------------------------- HTTP ----

def http_get(url, timeout=10, binary=False):
    req = urllib.request.Request(url, headers=UA)
    with urllib.request.urlopen(req, timeout=timeout) as r:
        data = r.read()
    return data if binary else data.decode("utf-8", "replace")


# 镜像能不能代理是**按端点**变的(2026-11-05 本机实测: gh-proxy.com 代理 /releases/latest 1.6s
# 返回 200, 同一镜像对 /releases/tags/bNNNNN 却给 404; ghfast.top 恒 403; ghproxy.net 恒 502)。
# 旧 gh_api 对每个候选固定 2 次 ×10s, 而一次"检查更新"要发 2~3 个 API 请求 ⇒ 直连一抖就是
# 60~90s 没有回音, 面板上表现成"检查更新时好时坏"。现在的规则:
#   1) 候选顺序: 上次成功的镜像**前缀** → 其余镜像 → 直连兜底。按前缀而不是完整 URL 粘滞,
#      否则每条 path 各自从直连重新排队(实测第二次检查仍要 7.6s);
#   2) 冷却按**失败种类**: 只有传输类(超时/连接重置)才长冷却, 端点级 403/404/451 只挡 45 秒。
#      实测把"某镜像不代理某条 path"按 15 分钟冷却, 会把 4 个候选全部挡掉, 之后 15 分钟里
#      每次点检查更新都被拒 —— 那本身就成了新的"时好时坏";
#   3) 全部候选都在冷却时仍做一次探针(只发 1 个请求), 绝不把用户直接挡到冷却到期;
#   4) 整条有总预算。
# API 与资产是两族端点(实测直连 API 约 2s、直连资产 17.5s), 所以两套状态各自独立。
MIRROR_4XX = (403, 404, 451)
_GH_STICKY = {"prefix": None}   # 上次成功的镜像前缀(None=未知, ""=直连)
_GH_COOLDOWN = {}              # host -> 冷却到的时刻
_GH_COOLDOWN_MIRROR = 240.0    # 传输类失败: 镜像冷却 4 分钟
_GH_COOLDOWN_DIRECT = 60.0
_COOLDOWN_4XX = 45.0           # 端点级 4xx: 只挡 45 秒
_GH_BUDGET = 30.0
_DL_STICKY = {"prefix": None}  # None=还没成功过; ""=上次是直连
_DL_COOLDOWN = {}
_DL_COOLDOWN_MIRROR = 240.0
_DL_COOLDOWN_DIRECT = 60.0
_DL_BUDGET = 25.0
# 一次"检查更新"要发 2~4 个网络请求, 每个请求各有一档预算 ⇒ **总时长没人管**
# (实测同一个按钮 56.3s / 9.9s / 7.9s / 10.6s, 用户只会说"始终不稳定")。
# 整条链共享一个线程内的截止时间: 期限内拿不到就带"预算用尽"的原因失败, 不让用户干等。
CHECK_NET_BUDGET = 22.0
_NET_LOCAL = threading.local()


def begin_net_budget(seconds=None):
    """开始一条链(一次检查更新/一次上游查询), 之后所有请求共享这个截止时间。"""
    _NET_LOCAL.until = time.time() + (seconds if seconds is not None else CHECK_NET_BUDGET)
    _NET_LOCAL.blown = False


def end_net_budget():
    _NET_LOCAL.until, _NET_LOCAL.blown = 0.0, False


def _deadline_for(per_call_budget):
    until = getattr(_NET_LOCAL, "until", 0.0)
    if not until:
        return time.time() + per_call_budget
    if time.time() >= until:
        _NET_LOCAL.blown = True            # 之后的请求一律直接失败, 不再续期
        return time.time() - 1.0
    return min(time.time() + per_call_budget, until)


def _budget_out():
    return bool(getattr(_NET_LOCAL, "blown", False))


def _budget_msg(what):
    return ("本次上游查询已用完 %.0fs 网络预算(候选: 直连 + %d 个镜像), 未取得 %s; "
            "可稍后重试或换网络" % (CHECK_NET_BUDGET, len(MIRRORS), what))


def _prefixed_candidates(url, sticky, direct_first):
    """候选顺序: 上次成功的候选 → 其余候选(直连按端点族决定排前还是垫底)。

    API 族 direct_first=True: 直连实测约 2s 且**权威** —— 镜像会缓存(实测 gh-proxy 返回
    b12110 而直连已是 b12128), 同一个按钮两次给出不同版本号, 也是"时好时坏"。
    资产族 direct_first=False: 直连要 17.5s 而镜像 1.2s, 坏镜像 1~2s 就明确失败。
    非 GitHub 域族(github.com 及 *.github.com)的 URL 恒单候选直连: 镜像只代理 GitHub
    资产/API —— 把非 GitHub 地址(自建源/本地测试服务)套镜像前缀, 公网代理必然
    403/404(它们访问不到访问者的 127.0.0.1), 白耗 2~20s 还把 URL 泄露给第三方代理。
    """
    host = (urllib.parse.urlsplit(url).hostname or "").lower()
    if host != "github.com" and not host.endswith(".github.com"):
        return [url]
    pref = sticky["prefix"]
    out = []
    if pref is not None:
        out.append(pref + url)
    if direct_first and url not in out:
        out.append(url)
    out += [m + url for m in MIRRORS if m != pref and (m + url) not in out]
    if not direct_first and url not in out:
        out.append(url)
    return out


def _mark_ok(sticky, cooldown, cand, url):
    sticky["prefix"] = cand[:len(cand) - len(url)]
    cooldown.pop(urllib.parse.urlsplit(cand).netloc, None)


def _mark_cool(cooldown, host, ex, mirror_long, direct_long, direct_host):
    """冷却时长由失败种类决定: 端点级 4xx 只是"这个候选不代理这个端点"。"""
    if getattr(ex, "code", 0) in MIRROR_4XX:
        cooldown[host] = time.time() + _COOLDOWN_4XX
    else:
        cooldown[host] = time.time() + (direct_long if host == direct_host else mirror_long)


def gh_api(path, timeout=10):
    """GitHub API: 粘滞候选 + 按失败种类冷却 + 总预算 + 全冷却时的一次探针。"""
    if _budget_out():
        raise IOError(_budget_msg(path))
    url = GITHUB_API + path
    candidates = _prefixed_candidates(url, _GH_STICKY, True)
    deadline = _deadline_for(_GH_BUDGET)
    last, skipped, blown = None, 0, False
    for u in candidates:
        host = urllib.parse.urlsplit(u).netloc
        if _GH_COOLDOWN.get(host, 0.0) > time.time():
            skipped += 1
            continue
        if time.time() > deadline:
            blown = True
            break
        failed = False
        for _attempt in range(2):
            if time.time() > deadline:
                blown = True
                break
            try:
                data = json.loads(http_get(u, timeout=timeout))
                _mark_ok(_GH_STICKY, _GH_COOLDOWN, u, url)
                return data
            except Exception as ex:
                last, failed = ex, True
                # 4xx = "这个候选不代理这个端点"或"资源不存在", 原地重试不会变好;
                # 只有传输类(超时/连接重置)才值得再试一次
                if getattr(ex, "code", 0) in MIRROR_4XX:
                    break
                time.sleep(0.4)
        if failed:
            _mark_cool(_GH_COOLDOWN, host, last, _GH_COOLDOWN_MIRROR,
                       _GH_COOLDOWN_DIRECT, "api.github.com")
    if blown:
        raise IOError(_budget_msg(path))
    if skipped == len(candidates):
        if _budget_out():
            raise IOError(_budget_msg(path))
        u = candidates[0]                      # 探针: 排序保证它是上次成功的那个
        host = urllib.parse.urlsplit(u).netloc
        _GH_COOLDOWN.pop(host, None)
        try:
            data = json.loads(http_get(u, timeout=timeout))
            _mark_ok(_GH_STICKY, _GH_COOLDOWN, u, url)
            return data
        except Exception as ex:
            _mark_cool(_GH_COOLDOWN, host, ex, _GH_COOLDOWN_MIRROR,
                       _GH_COOLDOWN_DIRECT, "api.github.com")
            raise IOError("GitHub API 候选近期失败过, 探针仍失败: %s "
                          "(候选会在 1~4 分钟内自动恢复, 不必重启服务)" % ex)
    raise last if last else IOError("GitHub API 不可达")


def _asset_candidates(url):
    return _prefixed_candidates(url, _DL_STICKY, False)


def http_get_asset(url, timeout=12, binary=False, budget=None):
    """GET 一个 GitHub 资产(小文件用):同一套候选/冷却/探针规则, 状态与 API 那族独立。"""
    deadline = _deadline_for(budget if budget is not None else _DL_BUDGET)
    candidates = _prefixed_candidates(url, _DL_STICKY, False)
    last, blown, skipped = None, False, 0
    for u in candidates:
        host = urllib.parse.urlsplit(u).netloc
        if _DL_COOLDOWN.get(host, 0.0) > time.time():
            skipped += 1
            continue
        if time.time() > deadline:
            blown = True
            break
        try:
            data = http_get(u, timeout=timeout, binary=binary)
            _mark_ok(_DL_STICKY, _DL_COOLDOWN, u, url)
            return data
        except Exception as ex:
            last = ex
            _mark_cool(_DL_COOLDOWN, host, ex, _DL_COOLDOWN_MIRROR,
                       _DL_COOLDOWN_DIRECT, "github.com")
    if blown:
        # 一次都没发完就被预算掐断: 说的是预算, 不能笼统推给"网络不好"
        # (与 DSH 侧"没配 origin 被报成不可达"同族)。
        raise IOError(_budget_msg("资产 " + url.rsplit("/", 1)[-1])
                      if _budget_out() else
                      "资产获取超出单条候选预算(%.0fs), 未再尝试后续候选" % _DL_BUDGET)
    if skipped == len(candidates):
        if _budget_out():
            raise IOError(_budget_msg("资产 " + url.rsplit("/", 1)[-1]))
        u = candidates[0]
        host = urllib.parse.urlsplit(u).netloc
        _DL_COOLDOWN.pop(host, None)
        try:
            data = http_get(u, timeout=timeout, binary=binary)
            _mark_ok(_DL_STICKY, _DL_COOLDOWN, u, url)
            return data
        except Exception as ex:
            _mark_cool(_DL_COOLDOWN, host, ex, _DL_COOLDOWN_MIRROR,
                       _DL_COOLDOWN_DIRECT, "github.com")
            raise IOError("资产候选近期失败过, 探针仍失败: %s (候选会在 1~4 分钟内自动恢复)" % ex)
    if last is not None:
        raise last
    raise IOError("资产不可达")


# ------------------------------------------------------- 仓库链接解析 ----

def parse_repo_input(text):
    """仓库链接 → owner/repo。支持 主页/.git/tree/releases 深链/裸 owner/repo
    (f3374cf: 先剥前缀、去 # 锚点、按 / 切段取前两段、repo 去尾 .git)。"""
    t = (text or "").strip()
    if not t:
        return None
    for pre in ("https://github.com/", "http://github.com/", "https://www.github.com/",
                "http://www.github.com/", "github.com/", "www.github.com/"):
        if t.lower().startswith(pre.lower()):
            t = t[len(pre):]
            break
    hash_idx = t.find("#")
    if hash_idx >= 0:
        t = t[:hash_idx]
    seg = [s for s in t.split("/") if s]
    if len(seg) < 2:
        return None
    owner, repo = seg[0], seg[1]
    if repo.lower().endswith(".git"):
        repo = repo[:-4]
    if not owner or not repo:
        return None
    return owner + "/" + repo


# ------------------------------------------------------------ 版本解析 ----

def parse_build_from_tag(tag):
    """宽松版(nightly-tag 内容/latest tag):b12345 / 纯数字 / prism-b10831-9d9efea。"""
    t = tag or ""
    m = RE_TAG_LOOSE.match(t)
    if m:
        return int(m.group(1))
    m = RE_TAG_NUM.match(t)
    if m:
        return int(m.group(1))
    m = RE_TAG_EMBED.search(t)
    if m:
        return int(m.group(1))
    return 0


RE_B_ANCHOR = re.compile(r"-?b(\d{3,})(?:-[0-9a-zA-Z]{1,})?$")


def fork_prefix_of_tag(tag):
    """tag 的 fork 前缀: prism-b12232-f702476 → "prism-"; 纯 bNNNNN/纯数字 → ""(官方形态);
    形态外(稳定标签等) → None(无血缘信息)。2026-11-29 prism 混装事故的血缘比对单位。"""
    t = (tag or "").strip()
    if RE_TAG_LOOSE.match(t) or RE_TAG_NUM.match(t):
        return ""
    # 先锚定尾部 bNNNN(-suffix)?, 再截其前的 fork 段(避免前缀组回吞吃掉 bNNNN)
    m = RE_B_ANCHOR.search(t)
    if not m:
        return None
    prefix = t[:m.start()]
    prefix = prefix.rstrip("-").strip()
    if not prefix or not re.match(r"^[A-Za-z]", prefix):
        return None
    return prefix.lower() + "-"


def prefix_ok(tag, expected_prefix):
    """血缘过滤(对齐 Windows PrefixOk): None/""=期望官方形态; "?"=任意 fork 前缀但排除官方;
    其余=前缀必须精确相等。"""
    if expected_prefix is None or expected_prefix == "":
        return bool(RE_TAG_LOOSE.match((tag or "").strip()) or RE_TAG_NUM.match((tag or "").strip()))
    p = fork_prefix_of_tag(tag)
    if expected_prefix == "?":
        return bool(p)
    return p is not None and p == expected_prefix.lower()


def lineage_check(llama_dir, release, local_prefix):
    """血缘预检(2026-11-29 prism 事故层3): 目录现有来源与本次 release 来源不同 = 换来源, 拒绝。
    返回 None=通过, 否则拒绝理由文本。local_prefix=None 表示未记录(旧配置)→放行。"""
    want = (release.get("fork_prefix") or "").lower()
    have = (local_prefix or "").lower()
    if local_prefix is None or have == want:
        return None
    return ("换来源保护：目录现有构建来自「%s」，本次更新是「%s」(%s)。不同来源的二进制覆盖更新"
            "会留下两套运行时与不配套的工具（2026-11-29 prism 事故即此形态）。如确要换来源，"
            "请用「安装新变体」装到新目录，或先清空本目录。") % (
        have.rstrip("-") or "ggml-org", want.rstrip("-") or "ggml-org", release.get("tag", ""))


# ---- 登记矛盾闸(层4½, 与 CS LlamaLineage 同表): 变体名自己声明 fork 家族, 登记仓库却是
# 官方 —— 防护上线前的旧登记没有血缘字段, 纯按记录推导会把官方包喂进 fork 目录
# (prism 混装事故的原始形态, 2026-12-01 二次实证)。四处入口同闸:
# add_installed / install / update/check / update/do。
_KNOWN_FORK_FAMILIES = ("prism",)
_OFFICIAL_REPO = DEFAULT_REPO


def is_official_repo(repo):
    """官方仓库判定(单一真源): 空/空白=默认官方, 与显式 ggml-org/llama.cpp 同口径。"""
    r = (repo or "").strip()
    return (not r) or r.lower() == _OFFICIAL_REPO.lower()


def fork_family_prefix_from_name(name):
    """从变体名/目录名推导已知 fork 家族规范前缀(带尾"-"); 非家族名 None。
    家族词须独立成段且紧跟 -bNNNN: prism-b12232 / llama-prism-b12232 → "prism-";
    llama.cpp-vulkan-b12110 / prismml-b12232 / suprism-b12232 → None(不误伤描述性官方名)。"""
    n = (name or "").strip()
    if not n:
        return None
    for f in _KNOWN_FORK_FAMILIES:
        if re.match(r"^(?:llama[-.])?" + re.escape(f) + r"[-_]?b\d", n, re.IGNORECASE):
            return f.lower() + "-"
    return None


def registration_conflict(name, repo):
    """名字声明 fork 家族 + 登记仓库官方 = 登记矛盾(与 TagPrefix 取值无关都要拦)。"""
    return fork_family_prefix_from_name(name) is not None and is_official_repo(repo)


_CONFLICT_MSG = ("变体名「%s」声明 fork 家族(%s), 登记仓库却是官方 %s——官方预编译包会"
                 "覆盖 fork 目录(prism 混装事故形态), 已拒绝。\n请先移除该变体再重新登记,"
                 "仓库填 fork 自己的 GitHub 仓库(owner/repo 或链接)。")


# ---- 更新单飞(CS ApplyLlamaUpdateAsync CAS/LlamaApplyBusy 同语义): 并发第二个
# 更新请求直接拒绝, 而不是两条下载链同时写同一目录。
_APPLY_LOCK = threading.Lock()


def try_begin_apply():
    """非阻塞拿更新单飞锁; False=已有更新在飞(调用方拒绝)。"""
    return _APPLY_LOCK.acquire(blocking=False)


def end_apply():
    try:
        _APPLY_LOCK.release()
    except RuntimeError:
        pass


def apply_busy():
    return _APPLY_LOCK.locked()


# 版本探测缓存: 键=llama-server 的 realpath, 值=(mtime, size, build)。变体面板/引擎管理每次
# 刷新都要给每个变体标 build 号, 以前每刷新一次就把每个 llama-server --version 重跑一遍
# (各 8s 上限); 文件没换过结论不会变。
_ver_cache = {}


def local_build(llama_dir):
    """运行 llama-server --version 提取 build 号(8s 超时); 同一可执行文件结果缓存。
    新版构建把版本横幅打到 stderr, 两路合并后再匹配。"""
    exe = find_llama_server_exe(llama_dir)
    if not exe:
        return None
    key, sig = None, None
    try:
        key = os.path.realpath(exe)
        st = os.stat(exe)
        sig = (st.st_mtime_ns, st.st_size)
        hit = _ver_cache.get(key)
        if hit and hit[0] == sig:
            return hit[1]
    except OSError:
        key = None
    try:
        r = subprocess.run([exe, "--version"], capture_output=True, text=True, timeout=8)
        out = (r.stdout or "") + (r.stderr or "")
        m = re.search(r"build\s+(\d+)", out)
        build = int(m.group(1)) if m else None
    except Exception:
        build = None
    if key:
        _ver_cache[key] = (sig, build)
    return build


# 已装目录的后端探测(CS UpdateService.DetectBackend 的 Linux 形态): 看 llama-server 旁边的
# libggml-<后端>.so。判定顺序同 CS(ROCm → CUDA → Vulkan), 另加 SYCL。
_BACKEND_LIBS = (("rocm", "libggml-hip"), ("cuda", "libggml-cuda"), ("sycl", "libggml-sycl"),
                 ("vulkan", "libggml-vulkan"))


def detect_backend(llama_dir):
    """返回目录里实际装的后端('rocm'/'cuda'/'sycl'/'vulkan'), 探测不到返回 ''。

    2026-12-05 真机: ~/.local/opt/llama.cpp 是 ROCm 构建(带 libggml-hip.so), 而 AMD 显卡的
    自动后端是 vulkan —— 检查更新弹窗写着"后端 vulkan", 一点更新就用 Vulkan 包覆盖 ROCm 安装。
    更新已装目录必须以**目录里实际装的是什么**为准, 这个函数就是那双眼睛。
    """
    try:
        exe = find_llama_server_exe(llama_dir)
        probe = os.path.dirname(exe) if exe else (llama_dir or "").strip().strip('"')
        if not probe or not os.path.isdir(probe):
            return ""
        names = [n.lower() for n in os.listdir(probe)]
        # 源码树形态时二进制在 build/bin, 库也在那里; probe 已是 exe 所在目录
        for backend, lib in _BACKEND_LIBS:
            if any(n.startswith(lib) for n in names):
                return backend
    except OSError:
        pass
    return ""


def update_backend(llama_dir, profile):
    """给**已装**目录挑更新包的后端: (后端, 来源)。

    来源 'detected' = 按目录里实际装的后端(保持原样, 不换后端); 'resolved' = 探测不到
    (CPU 构建/空目录)时回落到 手选后端 → 显卡自动。
    """
    d = detect_backend(llama_dir)
    if d:
        return d, "detected"
    return resolve_backend(profile), "resolved"


def find_llama_server_exe(llama_dir):
    text = (llama_dir or "").strip().strip('"')
    if not text:
        return None
    if os.path.isdir(text):
        for name in ("llama-server", "llama-server.exe"):
            p = os.path.join(text, name)
            if os.path.isfile(p):
                return p
        for sub in ("bin", "build/bin", "build/bin/Release", "Release"):
            p = os.path.join(text, sub, "llama-server")
            if os.path.isfile(p):
                return p
        return None
    return text if os.path.isfile(text) else None


# ------------------------------------------------------------ 后端挑选 ----

_backend_pref_cache = None


def backend_preference(refresh=False):
    """显卡 → 后端: NVIDIA=cuda, Intel=sycl, AMD/默认=vulkan(52d1f36 Linux 化)。

    探测要跑 nvidia-smi -L 与 lspci(各自最多 10 秒), 而状态页每 2 秒就轮询一次 status,
    所以进程内只探一次并缓存; 换显卡或装完驱动重启启动器才会变。要强制重探传 refresh=True。
    """
    global _backend_pref_cache
    if _backend_pref_cache is None or refresh:
        try:
            _backend_pref_cache = monitor.gpu_vendor_for_backend()
        except Exception:
            _backend_pref_cache = "vulkan"
    return _backend_pref_cache


VALID_BACKENDS = ("vulkan", "rocm", "cuda", "sycl")


def resolve_backend(profile):
    """用户在 UI 里显式选择的后端优先;空/自动回落显卡检测。"""
    choice = ((profile or {}).get("LlamaBackend") or "").strip().lower()
    if choice in VALID_BACKENDS:
        return choice
    return backend_preference()


def _pick(names, token):
    for n in names:
        if token.lower() in n.lower():
            return n
    return None


def pick_assets(assets, backend, strict=False):
    """从 release 资产名里挑 (主包, cudart 包, 期望大小)。

    候选: 名含 -bin-ubuntu- 且 .tar.gz 结尾;排除 cudart/arm64/s390x;须含 x64。

    strict=True: **只**要该后端的包, 找不到就回 main=None, 绝不回退到别的后端。
    用于"目录里已经装了 X 后端"的更新(backend_source=detected): 装的是 ROCm, 上游这版
    没有 ROCm 包时, 回退成 Vulkan 包去覆盖就等于把用户的 ROCm 安装换掉了 —— 宁可不更新。
    """
    names = []
    for a in assets:
        n = a.get("name") or ""
        if not is_safe_asset_name(n):
            if n:
                applog.error("toolchain.pick_assets: 资产名形态非法, 已跳过: %s" % n)
            continue
        names.append(n)
    sizes = {a["name"]: a.get("size") or 0 for a in assets if a.get("name") in names}
    digests = {a["name"]: a.get("digest") or "" for a in assets if a.get("name") in names}
    cands = [n for n in names
             if PLATFORM_TOKEN in n and n.endswith(ARCHIVE_SUFFIX)
             and "cudart" not in n.lower()
             and "x64" in n.lower() and "arm64" not in n.lower() and "s390x" not in n.lower()]
    cudarts = [n for n in names
               if PLATFORM_TOKEN in n and n.endswith(ARCHIVE_SUFFIX)
               and "cudart" in n.lower() and "x64" in n.lower() and "arm64" not in n.lower()]
    chosen = None
    if backend == "rocm":
        # ROCm 构建(RDNA3 上对 llama.cpp 通常快于 Vulkan);资产名带版本(rocm-10.0-x64),
        # 匹配 token 用 "rocm-"。非严格模式未找到回退 vulkan
        chosen = _pick(cands, "rocm-")
        if not chosen and not strict:
            chosen = _pick(cands, "vulkan-x64") or _pick_cpu(cands)
    elif backend == "cuda":
        best, best_v = None, None
        for n in cands:
            m = RE_CUDA.search(n)
            if m:
                v = tuple(int(x) for x in m.group(1).split("."))
                if best_v is None or v > best_v:
                    best, best_v = n, v
        chosen = best
        if not chosen and not strict:
            chosen = _pick(cands, "vulkan-x64") or _pick_cpu(cands)
        # cudart 配对在函数尾部统一算(那时 chosen 已定), 这里不再重复一份
    elif backend == "sycl":
        chosen = _pick(cands, "sycl-fp16-x64") or _pick(cands, "sycl-fp32-x64")
        if not chosen and not strict:
            chosen = _pick(cands, "vulkan-x64") or _pick_cpu(cands)
    else:  # vulkan / AMD / 未知
        chosen = _pick(cands, "vulkan-x64")
        if not chosen and not strict:
            chosen = _pick(cands, "rocm-") or _pick_cpu(cands)
    if not chosen and not strict:
        chosen = cands[0] if cands else None
    cudart_name = None
    if chosen:
        cv = RE_CUDA.search(chosen)
        if cv:
            tag_m = re.search(r"(llama-b\d+)", chosen)
            if tag_m:
                want = "cudart-%s-bin-ubuntu-cuda-%s-x64%s" % (tag_m.group(1), cv.group(1), ARCHIVE_SUFFIX)
                cudart_name = want if want in cudarts else None
    return {"main": chosen, "main_size": sizes.get(chosen, 0) if chosen else 0,
            "main_digest": digests.get(chosen, "") if chosen else "",
            "cudart": cudart_name,
            "cudart_size": sizes.get(cudart_name, 0) if cudart_name else 0,
            "cudart_digest": digests.get(cudart_name, "") if cudart_name else ""}


def _pick_cpu(cands):
    """CPU 兜底: 不含任何后端 token 的 -bin-ubuntu-x64.tar.gz。"""
    for n in cands:
        if re.search(r"-bin-ubuntu-x64\.tar\.gz$", n, re.I):
            return n
    return None


# ------------------------------------------------------- release 查询 ----

def fetch_latest_llama_release(repo=DEFAULT_REPO, backend=None, job_log=None, expected_prefix=None,
                               strict_backend=False):
    """返回 dict: tag/build/asset_name/asset_url/cudart_name/cudart_url/size/cudart_size/stable_version/fork_prefix
    失败抛异常(调用方提示网络)。expected_prefix: 血缘过滤(2026-11-29 prism 事故)——None/""=官方形态,
    "?"=任意 fork 前缀, 其余=精确前缀; 候选不符一律跳过, 宁可报无更新也不返回异源构建。

    预算必须在线程内**关掉**: 截止时间是线程局部的, 查询结束还留着, 同线程随后的网络动作
    (检查完接着走 apply_llama_update 那条链)就会继承一个快要到期的旧窗口 —— 表现成"查得到,
    下一步突然说预算用尽"。今天每请求一个线程, 看不出来;换线程池或同线程连做两件事就必现。
    """
    begin_net_budget()               # 这一次查询的所有请求共享同一截止时间
    try:
        return _fetch_release_in_budget(repo, backend or backend_preference(), job_log, expected_prefix,
                                        strict_backend=strict_backend)
    finally:
        end_net_budget()


def _fetch_release_in_budget(repo, backend, job_log, expected_prefix=None, strict_backend=False):
    def _pickx(assets):
        return pick_assets(assets, backend, strict=strict_backend)
    stable_version = ""
    try:
        latest = gh_api("/repos/%s/releases/latest" % repo)
        stable_version = latest.get("tag_name", "")
        assets = latest.get("assets", [])
        nightly = next((a for a in assets if a.get("name") == "nightly-tag.txt"), None)
        if nightly:
            build_tag = ""
            try:
                build_tag = http_get_asset(nightly["browser_download_url"], timeout=12).strip()
            except Exception:
                build_tag = ""      # 资产拉不动不等于没更新: 下面还有严格 tag 扫描兜底
            build = parse_build_from_tag(build_tag)
            if build > 0 and prefix_ok(build_tag, expected_prefix):
                rel = gh_api("/repos/%s/releases/tags/b%d" % (repo, build))
                pick = _pickx(rel.get("assets", []))
                if pick["main"]:
                    info = _release_info(repo, rel, pick, stable_version)
                    info["fork_prefix"] = fork_prefix_of_tag(info.get("tag", "")) or ""
                    return info
        else:
            # 无 nightly-tag 的分支(PrismML 路径): latest 自身 tag 内嵌 build
            build = parse_build_from_tag(stable_version)
            if build > 0 and prefix_ok(stable_version, expected_prefix):
                pick = _pickx(assets)
                if pick["main"]:
                    info = _release_info(repo, latest, pick, stable_version)
                    info["fork_prefix"] = fork_prefix_of_tag(info.get("tag", "")) or ""
                    return info
    except Exception:
        pass
    # 回退: 最近 20 条 releases 严格 tag 扫描(血缘不符的候选直接跳过)
    rels = gh_api("/repos/%s/releases?per_page=20" % repo)
    for rel in rels:
        tag = rel.get("tag_name", "")
        m = RE_TAG_STRICT.match(tag)
        if not m:
            continue
        if not prefix_ok(tag, expected_prefix):
            continue
        build = int(m.group(1) or m.group(2))
        pick = _pickx(rel.get("assets", []))
        if pick["main"]:
            if job_log:
                job_log("回退路径命中滚动构建: %s" % tag)
            info = _release_info(repo, rel, pick, stable_version or tag)
            info["fork_prefix"] = fork_prefix_of_tag(tag) or ""
            return info
    if strict_backend:
        raise IOError("上游 %s 这版没有 %s 的预编译包。目标目录里装的就是 %s 构建, 已禁止回退成"
                      "别的后端的包去覆盖它(那等于换掉你的安装); 本次不更新。" % (repo, backend, backend))
    raise IOError("未在 %s 找到可用的 %s 资产(tag 前缀=%s; 网络或仓库无预编译包)"
                  % (repo, backend, expected_prefix if expected_prefix not in (None, "") else "官方/任意"))


def _release_info(repo, rel, pick, stable_version):
    return {
        "repo": repo,
        "tag": rel.get("tag_name", ""),
        "build": parse_build_from_tag(rel.get("tag_name", "")),
        "asset_name": pick["main"],
        "asset_url": next((a["browser_download_url"] for a in rel.get("assets", [])
                           if a["name"] == pick["main"]), ""),
        "size": pick["main_size"],
        "digest": pick.get("main_digest", ""),
        "cudart_name": pick["cudart"],
        "cudart_digest": pick.get("cudart_digest", ""),
        "cudart_url": next((a["browser_download_url"] for a in rel.get("assets", [])
                            if a["name"] == pick["cudart"]), "") if pick["cudart"] else "",
        "cudart_size": pick["cudart_size"],
        "stable_version": stable_version,
    }


def _gh_api_direct(path, timeout=15):
    """只走直连的 GitHub API GET(不经镜像): 把 release 摘要锚定到官方源。失败返回 None。"""
    try:
        req = urllib.request.Request(GITHUB_API + path, headers=UA)
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return json.loads(r.read().decode("utf-8", "replace"))
    except Exception:
        return None


def anchor_release_digests(release):
    """release JSON 可能经镜像取得(镜像与载荷同源, 可自证一致)。
    下载前尽力直连 api.github.com 复核资产摘要; 直连不通沿用现有摘要,
    摘要缺失时 download_asset 会 fail-closed(拒绝仅凭体积放行)。"""
    try:
        m = re.match(r"https://github\.com/([^/]+)/([^/]+)/releases/download/([^/]+)/([^/]+)",
                     release.get("asset_url") or "")
        if not m:
            return
        owner, repo, tag = m.group(1), m.group(2), m.group(3)
        doc = _gh_api_direct("/repos/%s/%s/releases/tags/%s"
                             % (owner, repo, urllib.parse.quote(tag, safe="")))
        if doc is None:
            applog.info("toolchain: 直连 api.github.com 不可达, 沿用当前通道摘要(可能来自镜像)")
            return
        for a in doc.get("assets") or []:
            name = a.get("name") or ""
            dig = a.get("digest") or ""
            if not dig:
                continue
            if name == release.get("asset_name"):
                old = release.get("digest") or ""
                if old and old != dig:
                    applog.error("toolchain: %s 的摘要与直连 GitHub 不一致(镜像可疑), 以直连为准" % name)
                release["digest"] = dig
            elif release.get("cudart_name") and name == release["cudart_name"]:
                release["cudart_digest"] = dig
    except Exception as ex:
        applog.error("toolchain.anchor_release_digests 异常: %s" % ex)


# ------------------------------------------------------------- 下载/安装 --

_active_downloads = 0
_dl_lock = threading.Lock()


def cleanup_update_tmp():
    """启动时清理缓存更新目录的崩溃残留(.part/解压目录)。
    有下载在途时跳过, 防止互删正在写入的文件。"""
    with _dl_lock:
        if _active_downloads:
            return
    try:
        shutil.rmtree(UPDATE_TMP_ROOT, ignore_errors=True)
    except Exception:
        pass


def _sha256_file(path):
    import hashlib
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


_DL_MIN_SPEED_DEFAULT = 262144  # 慢源闸门下限 256KB/s(2026-11-29 提速同语义)


def _dl_min_speed_bps():
    """慢源闸门下限(bytes/s): 默认 256KB/s; env LLAMADSH_DL_MIN_SPEED 可覆盖(0=关闸)。"""
    raw = os.environ.get("LLAMADSH_DL_MIN_SPEED") or ""
    try:
        v = float(raw)
        return v if v >= 0 else _DL_MIN_SPEED_DEFAULT
    except ValueError:
        return _DL_MIN_SPEED_DEFAULT


class _DlGated(IOError):
    """下载被慢源闸门拦下(区别于普通失败: 记录实测速度供"最快源重试"挑选)。"""

    def __init__(self, msg, bps=0.0):
        super().__init__(msg)
        self.bps = bps


class _DlCancelled(Exception):
    """用户主动取消(区别于普通失败: 全链中止, 不换源也不走无闸重试)。"""


# ---- 下载面板数据源(与 CS DlPanel 同语义): 单槽在途状态 + 取消事件。 ----
# 本机单用户, 同时至多一条在途大下载; 面板 1s 轮询 dl_state(), dl_cancel() 置旗后
# 由 _dl_one 的下一个 1s tick 中止。字段与 CS 一致: 下载中 P%（a/bMB）· 源标签 + 速度。
_DL_LIVE = {"active": False, "src": "", "got": 0, "total": 0, "bps": 0.0,
            "pct": None, "started": 0.0, "ended": 0.0}
_DL_CANCEL = threading.Event()


def _src_label(u):
    """源标签: github.com → 「GitHub 直连」, 其余显示域名(CS SourceLabel 同口径)。"""
    host = (urllib.parse.urlsplit(u).hostname or "").lower()
    return "GitHub 直连" if host == "github.com" else (host or "?")


def dl_state():
    """在途下载进度快照(面板轮询用; 空闲时 active=False, ended=上次收摊时刻)。"""
    return dict(_DL_LIVE)


def dl_cancel():
    """请求取消在途下载: 下一个 1s tick 中止(不换源)。空闲时 False, 且不插旗。"""
    if not _DL_LIVE.get("active"):
        return False
    _DL_CANCEL.set()
    return True


def _dl_one(u, part, expected_size, expected_digest, timeout_secs, gate_enabled, floor):
    """对单个源做一次完整下载尝试(含长度/哈希校验)。

    慢源闸门(gate_enabled 时): 开跑 8s 平均速度低于下限, 或 10s 零字节 → 抛 _DlGated 弃源。
    socket 超时压到 30s(Windows 用 1s 周期 abort 任务断开阻塞读, urllib 没有等价物):
    timeout 是单次 read 的上限, 传整体预算 1200s 会让"headers 已到、body 挂起"的连接
    阻塞 1200s 才抛 —— 期间到不了任何 1s tick, 10s 零字节分支永远轮不到。
    压到 30s 后活跃连接不受影响(每次 read 有字节即返回), trickle 慢流由 8s 平均速度
    闸门兜住, 完全挂起 30s 弃源。
    """
    req = urllib.request.Request(u, headers=UA)
    with urllib.request.urlopen(req, timeout=min(timeout_secs, 30)) as r, open(part, "wb") as f:
        received = 0
        t0 = time.time()
        last_tick = t0
        stall_bytes = -1
        stall_since = t0
        try:
            clen = int(r.headers.get("Content-Length") or 0)
        except ValueError:
            clen = 0
        if clen > 0 and not _DL_LIVE["total"]:
            _DL_LIVE["total"] = clen
        while True:
            chunk = r.read(1024 * 256)
            if not chunk:
                break
            f.write(chunk)
            received += len(chunk)
            now = time.time()
            if now - last_tick >= 1.0:      # 约 1s 一次的闸门评估
                # 下载面板(CS DlPanel 同语义): 1s tick 顺手喂进度; 取消在闸门前响应
                elapsed = now - t0
                avg = received / max(elapsed, 0.001)
                _DL_LIVE["got"] = received
                _DL_LIVE["bps"] = round(avg, 1)
                _DL_LIVE["pct"] = (round(received * 100.0 / _DL_LIVE["total"], 1)
                                   if _DL_LIVE["total"] > 0 else None)
                if _DL_CANCEL.is_set():
                    raise _DlCancelled("已取消")
                if gate_enabled:
                    if elapsed >= 8.0 and avg < floor:
                        raise _DlGated("平均 %.2fMB/s 低于下限 %.2fMB/s"
                                       % (avg / 1048576.0, floor / 1048576.0), avg)
                    if received == stall_bytes and (now - stall_since) >= 10.0:
                        raise _DlGated("已 10s 零字节", avg)
                last_tick = now
                if received != stall_bytes:
                    stall_bytes = received
                    stall_since = now
    got = os.path.getsize(part)
    if got < 1000000:
        raise IOError("文件过小(%d B)" % got)
    if expected_size > 0 and abs(got - expected_size) > expected_size * 0.01:
        raise IOError("大小对账失败(得 %d, 期望 %d, 疑似镜像错误页/截断)" % (got, expected_size))
    if expected_digest:
        # GitHub asset digest(sha256:...)强校验: 镜像链任一环被篡改时体积对账挡不住等长内容
        want = expected_digest[7:] if expected_digest.lower().startswith("sha256:") else expected_digest
        got_hash = _sha256_file(part)
        if got_hash != want.lower():
            raise IOError("SHA-256 不匹配(得 %s… 期望 %s…, 镜像内容被替换?)" % (got_hash[:16], want[:16]))


def download_asset(url, dest, expected_size=0, job_log=None, timeout_secs=1200, expected_digest=""):
    """直连 → 三镜像;.part 临时文件 + 原子改名;长度 <1MB 拒收;±1% 对账。

    慢源闸门(2026-11-29 提速同语义): 开跑 8s 平均速度低于下限(默认 256KB/s,
    env LLAMADSH_DL_MIN_SPEED 可覆盖, 0=关闸)或 10s 零字节 → 弃源换下一个;
    全部被闸拦下时用实测最快的一源重试一次(不设闸, 校验保留)——保证有产出而非四连败。
    在途下载 >1 时跳过闸门(带宽被并行下载分摊时测速失真, 防抖动)。
    摘要缺失 fail-closed: 产物随后会被直接执行, "只看体积"不构成完整性保证。
    应急覆盖: 环境变量 LLAMADSH_ALLOW_UNVERIFIED_UPDATE=1。
    """
    if not expected_digest and os.environ.get("LLAMADSH_ALLOW_UNVERIFIED_UPDATE") != "1":
        raise IOError("该 release 资产无 sha256 摘要, 拒绝仅凭体积校验"
                      "(镜像链任一环都可能返回等长篡改内容); "
                      "应急可用环境变量 LLAMADSH_ALLOW_UNVERIFIED_UPDATE=1 覆盖(不建议)")
    # 大文件下载同一条候选顺序(上次成功的先试), 但**不因为冷却就跳过候选**:
    # 用户已经点了更新, 一次 403/502 只花 1~2s, 把可能唯一可用的候选挡掉才是风险。
    urls = _asset_candidates(url)
    part = dest + ".part"
    last = None
    floor = _dl_min_speed_bps()
    gate_enabled = _active_downloads <= 1 and floor > 0
    gated_off = []
    # 下载面板(CS DlPanel 同语义): 全程喂 _DL_LIVE; 取消 = 全链中止, 收摊不换源
    _DL_CANCEL.clear()
    _DL_LIVE.update({"active": True, "src": "", "got": 0,
                     "total": expected_size or 0, "bps": 0.0, "pct": None,
                     "started": time.time(), "ended": 0.0})
    try:
        for u in urls:
            _DL_LIVE["src"] = _src_label(u)
            try:
                if job_log:
                    job_log("下载: %s" % u)
                _dl_one(u, part, expected_size, expected_digest, timeout_secs, gate_enabled, floor)
                os.replace(part, dest)
                _mark_ok(_DL_STICKY, _DL_COOLDOWN, u, url)
                return dest
            except _DlGated as g:
                last = g
                gated_off.append((u, g.bps))
                if job_log:
                    job_log("下载被闸(%s): %s, 切换下一源" % (u.split("/")[2] if "/" in u else u, g))
                try:
                    os.remove(part)
                except OSError:
                    pass
            except _DlCancelled:
                try:
                    os.remove(part)
                except OSError:
                    pass
                raise
            except Exception as ex:
                last = ex
                if job_log:
                    job_log("下载失败(%s): %s" % (u.split("/")[2] if "/" in u else u, ex))
                try:
                    os.remove(part)
                except OSError:
                    pass
        # 有源是被速度闸门拦下的: 用实测最快的一源无闸门重试(校验保留)
        if gate_enabled and gated_off:
            best = max(gated_off, key=lambda x: x[1])[0]
            if job_log:
                job_log("各源速度均未达标, 改用实测最快的 %s 重试(不再做速度闸门)"
                        % (best.split("/")[2] if "/" in best else best))
            try:
                _dl_one(best, part, expected_size, expected_digest, timeout_secs, False, 0.0)
                os.replace(part, dest)
                _mark_ok(_DL_STICKY, _DL_COOLDOWN, best, url)
                return dest
            except _DlCancelled:
                try:
                    os.remove(part)
                except OSError:
                    pass
                raise
            except Exception as ex:
                last = ex
                try:
                    os.remove(part)
                except OSError:
                    pass
        raise last if last else IOError("下载失败")
    finally:
        _DL_LIVE["active"] = False
        _DL_LIVE["ended"] = time.time()
        _DL_CANCEL.clear()      # 链已收摊, 取消旗不得泄漏进下一次下载


def _disk_precheck(target_dir, need_bytes):
    d = target_dir if os.path.isdir(target_dir) else os.path.dirname(target_dir) or "."
    # 目标/父目录可能尚未创建: 向上找最近存在的祖先再查可用空间
    probe = d
    while not os.path.exists(probe):
        parent = os.path.dirname(probe)
        if parent == probe:
            break
        probe = parent
    free = shutil.disk_usage(probe).free
    need = max(need_bytes, 512 * 1048576)
    return free >= need, free, need


def _extract_tar(archive, dest_dir):
    # filter="data": 拒绝绝对路径成员/.. 穿越/指向解压目录外的软硬链, 剥离特权位
    # (3.12 不传 filter = fully_trusted 语义 + DeprecationWarning)
    with tarfile.open(archive, "r:gz") as tf:
        tf.extractall(dest_dir, filter="data")
    # zipfile/tar 不保证可执行位: 统一给 llama-* 补 755
    for root, _dirs, files in os.walk(dest_dir):
        for fn in files:
            if fn.startswith("llama-") or fn in ("gguf-py", "server"):
                p = os.path.join(root, fn)
                try:
                    os.chmod(p, 0o755)
                except OSError:
                    pass


def _find_dir_containing(root, filename):
    if os.path.isfile(os.path.join(root, filename)):
        return root
    for dirpath, _dirs, files in os.walk(root):
        if filename in files:
            return dirpath
    return None


def _sole_top_level_dir(root):
    """解压目录里**只有一个目录、没有文件**时返回它, 否则 None。

    上游 tar 都带一层归档根目录(llama-bNNNN-…/、cudart-llama-bNNNN-…/)。主包靠
    _find_dir_containing("llama-server") 找到它, 而没有可寻文件名的包(cudart)需要这个
    通用剥壳: 不剥就会把整棵根目录搬进去, 库文件与可执行文件不同目录。
    """
    try:
        names = os.listdir(root)
    except OSError:
        return None
    if len(names) != 1:
        return None
    full = os.path.join(root, names[0])
    return full if os.path.isdir(full) else None


def merge_cudart_tree(cdir, src_dir):
    """把解压好的 cudart 包并入 llama-* 目录, 返回 (.so 数, 说明文本)。

    两个坑叠在一起:
      1) cudart 包与主包一样带一层归档根目录(cudart-llama-bNNNN-bin-…-x64/)。以前直接
         copytree(cdir) ⇒ .so 落到 src_dir/cudart-…/ 里, 而 llama-server 的 rpath 是
         $ORIGIN ⇒ 运行时照样找不到 libcublas(安装流程还会把整棵目录当"用户额外文件"
         在下次更新时迁回来, 越攒越多)。
      2) 说明文本以前无条件写"已并入"。现在按**同目录里真的有 .so** 才这么说, 否则明说
         结构不对, 让用户知道 CUDA 版仍会缺库。
    """
    root = _sole_top_level_dir(cdir) or cdir
    _copy_dir_overwrite(root, src_dir)
    so = [fn for fn in os.listdir(src_dir) if ".so" in fn]
    if so:
        return len(so), " + cudart 运行库已并入(%d 个 .so 与 llama-server 同目录)" % len(so)
    return 0, (" ⚠ cudart 已解压并入, 但 llama-server 同目录里没有 .so(解压结构变化?)"
               " —— CUDA 版很可能仍报缺库")


def _copy_dir_overwrite(src, dst):
    os.makedirs(dst, exist_ok=True)
    for item in os.listdir(src):
        s, d = os.path.join(src, item), os.path.join(dst, item)
        if os.path.isdir(s):
            _copy_dir_overwrite(s, d)
        else:
            try:
                if os.path.exists(d):
                    os.chmod(d, 0o644)
            except OSError:
                pass
            shutil.copy2(s, d)
            try:
                os.chmod(d, 0o755)
            except OSError:
                pass


def llama_running(dir_hint=None):
    """覆盖前运行态预检。dir_hint 给定时只判定该目录的实例
    (变体 A 运行不应阻断变体 B 更新); 不给时保持全机判定。"""
    import glob as _glob
    hint = os.path.realpath(os.path.abspath(dir_hint)) if dir_hint else None
    for pdir in _glob.glob("/proc/[0-9]*"):
        try:
            with open(os.path.join(pdir, "comm")) as f:
                if f.read().strip() not in ("llama-server", "llama-server.exe"):
                    continue
            if hint is None:
                return True
            exe = os.path.realpath(os.path.join(pdir, "exe"))
            if exe.startswith(hint + os.sep) or exe.startswith(hint + "/"):
                return True
        except OSError:
            continue
    return False


def _migrate_extras(old_dir, new_dir):
    """把新构建里没有的条目(用户放的模型/配置等)从旧目录迁回。返回 (警告文本, 是否保留旧目录)。

    迁回失败时**不能**删 old_dir: 警告让用户去那儿找回文件, 紧接着的 rmtree 就把刚说
    要保留的东西删了(以前正是这个顺序)。

    引擎产物(.so 家族)不迁(2026-12-06 真机坐实): 旧包按新包没有的 soname 命名的库
    (如 libggml-base.so.0.28.0, 新包只发 .so.1.2.0)也符合"新目录里没有", 曾被当用户文件
    迁回, 旧版本化库随每次更新**永久累积**。用户自己的文件(模型/配置)不是 .so 命名。
    """
    try:
        for entry in os.listdir(old_dir):
            dst = os.path.join(new_dir, entry)
            if not os.path.exists(dst):
                if entry.endswith(".so") or ".so." in entry:
                    continue          # 旧构建的引擎库残留: 随 .old 目录一并删, 不迁回
                shutil.move(os.path.join(old_dir, entry), dst)
    except OSError as mv_ex:
        keep = os.path.isdir(old_dir)
        return ("\n⚠ 部分旧目录文件未能迁回(%s), %s" % (
            mv_ex, ("原目录已保留: %s(确认无误后可手动删除)" % old_dir)
            if keep else "旧目录本身也已不可读: %s" % old_dir)), keep
    return "", False


def inside_git_checkout(dir_, depth=3):
    """目标目录是否位于 git checkout 内: 向上最多 depth 层找 .git(目录或文件)。

    fork checkout 的 exe 常经 bin→build/bin 命中(甚至 bin 是符号链接), 预编译包覆盖
    会把官方二进制混进源码/构建树。命中返回 checkout 根路径(供文案引用), 否则 None。
    与 Windows 版 InsideGitCheckout 同语义(那边同为 3 层上限)。"""
    d = os.path.abspath(dir_)
    for _ in range(depth):
        if os.path.exists(os.path.join(d, ".git")):
            return d
        nd = os.path.dirname(d)
        if nd == d:
            break
        d = nd
    return None


def repo_has_no_releases(repo, timeout=8):
    """仓库是否明确「没有 GitHub Releases」(releases/latest 回 404——源码 fork 的常态)。

    只在检查更新拿不到结果时用来给用户分叉提示: 无 release → 引导 git 更新;
    否则才是网络/限流。直连优先, 传输类失败再逐个试镜像(直连可能被 TLS 重置,
    镜像能拿到真实状态码); 任何候选明确 404 即判 True, 明确 200 即判 False,
    全部传输失败/其它 4xx5xx → False(判不了, 落回网络问题分支, 不误引导)。
    与 Windows 版 RepoHasNoReleases 同语义。
    总时长封顶: 调用方先用 begin_net_budget() 设了预算时, 剩余时间同时截短单候选
    超时并截断候选数——检查更新失败分支里它叠在上游已耗尽的 ~22s 预算之后,
    不设上限会突破前端 30s 超时(OCR 评审 2026-11-21); 未设预算保持旧行为。"""
    url = GITHUB_API + "/repos/%s/releases/latest" % repo
    for cand in [url] + [m + url for m in MIRRORS]:
        per = timeout
        until = getattr(_NET_LOCAL, "until", 0.0)
        if until > 0:
            left = until - time.time()
            if left <= 0:
                break
            per = min(per, max(1.0, left))
        try:
            http_get(cand, timeout=per)
            return False
        except Exception as ex:
            if getattr(ex, "code", 0) == 404:
                return True
            continue  # 传输类失败/其它状态码: 换下一个候选
    return False


def conflict_msg(name):
    """登记矛盾的完整拒绝文案(给重登记指引, 与 CS 同语义)。"""
    return _CONFLICT_MSG % (name, fork_family_prefix_from_name(name) or "?", _OFFICIAL_REPO)


def apply_llama_update(dir_, release, job_log=None, local_prefix=None):
    """下载 → 解压 → 覆盖 → build 硬校验。返回 (ok, msg)。
    单飞互斥(CS ApplyLlamaUpdateAsync CAS 同语义): 并发第二个请求直接拒绝,
    而不是两条下载/解压链同时写同一目录。"""
    if not try_begin_apply():
        return False, "已有 llama 更新在进行(单飞互斥), 请等当前更新完成再试"
    try:
        return _apply_llama_update_inner(dir_, release, job_log, local_prefix)
    finally:
        end_apply()


def _apply_llama_update_inner(dir_, release, job_log=None, local_prefix=None):
    """apply_llama_update 的实体(单飞锁在薄壳里)。"""
    global _active_downloads
    dir_ = os.path.abspath(dir_)
    # 变体目标闸(2026-12-03 同语义): 内部工作目录/外部托管目录拒绝作为更新落点
    foreign, why_foreign = is_internal_or_foreign_dir(dir_)
    if foreign:
        return False, "拒绝把更新落进%s:\n  %s" % (why_foreign, dir_)
    block = lineage_check(dir_, release, local_prefix)
    if block:
        return False, block
    # 纵深防御: git checkout(fork/自建)不能用预编译包覆盖——会把官方二进制混进
    # 源码/构建树, 且本地自建 build 号与上游 release 不可比(自建常从 1 起计),
    # "发现新版本"是检查对象错配而不是有新版。与 Windows 版 InsideGitCheckout 拒绝同语义。
    git_root = inside_git_checkout(dir_)
    if git_root:
        return False, ("目录在 git checkout 里,不适用预编译包覆盖更新:\n  %s\n(向上找到 .git: %s)\n"
                       "fork/自建目录请 git pull 后自行重建(参考 checkout 根的 BUILD-*.md);\n"
                       "解压式安装的目录(bin/ 这类)才走预编译覆盖。" % (dir_, git_root))
    # 纵深防御: 上游 pick_assets 已白名单, 拼路径前再兜底一次(远端元数据不可信)
    if not is_safe_asset_name(release.get("asset_name") or "") \
            or (release.get("cudart_name") and not is_safe_asset_name(release["cudart_name"])):
        return False, "release 元数据含非法资产名, 已拒绝下载(路径穿越防护)"
    os.makedirs(dir_, exist_ok=True)
    if llama_running(dir_):
        return False, "该目录的 llama-server 正在运行,请先停止再更新(防半套混合二进制)"
    os.makedirs(UPDATE_TMP_ROOT, exist_ok=True)  # 先建缓存目录再做磁盘预检
    need = max(release.get("size", 0) * 3, 512 * 1048576)
    need += release.get("cudart_size", 0)  # cudart 包大小原漏计
    ok, free, need = _disk_precheck(UPDATE_TMP_ROOT, need)
    if not ok:
        return False, "磁盘空间不足(需要约 %.1f GB,可用 %.1f GB)" % (need / GIB, free / GIB)
    # 目标盘与缓存盘可能不同分区: 解压结果最终要落到 dir_, 该盘空间也必须预检
    ok2, free2, _ = _disk_precheck(dir_, need)
    if not ok2:
        return False, "目标磁盘空间不足(需要约 %.1f GB,可用 %.1f GB)" % (need / GIB, free2 / GIB)
    # 在途下载计数: 并发实例(两个变体同时更新)完成时的 rmtree 不得删掉彼此
    # 正在写的 .part/资产文件; 归零才清整个缓存目录
    with _dl_lock:
        _active_downloads += 1
    anchor_release_digests(release)
    main_path = os.path.join(UPDATE_TMP_ROOT, release["asset_name"])
    try:
        download_asset(release["asset_url"], main_path, release.get("size", 0), job_log,
                       expected_digest=release.get("digest", ""))
        # 目录名带 pid: 两个变体并发更新同一个 build 号时, 固定名会让一方的
        # rmtree/解压踩进另一方的现场(最终清理有 _active_downloads 计数, 首次 rmtree 没有)
        ex_dir = os.path.join(UPDATE_TMP_ROOT, "extract_%d_%d" % (release.get("build", 0), os.getpid()))
        shutil.rmtree(ex_dir, ignore_errors=True)
        os.makedirs(ex_dir)
        _extract_tar(main_path, ex_dir)
        src_dir = _find_dir_containing(ex_dir, "llama-server")
        if not src_dir:
            return False, "压缩包内未找到 llama-server(结构变化?)"
        cudart_note = ""
        if release.get("cudart_url"):
            cudart_path = os.path.join(UPDATE_TMP_ROOT, release["cudart_name"])
            try:
                download_asset(release["cudart_url"], cudart_path, release.get("cudart_size", 0), job_log,
                               expected_digest=release.get("cudart_digest", ""))
                cdir = os.path.join(UPDATE_TMP_ROOT, "extract_cudart_%d_%d"
                                    % (release.get("build", 0), os.getpid()))
                shutil.rmtree(cdir, ignore_errors=True)
                os.makedirs(cdir)
                _extract_tar(cudart_path, cdir)
                _so_n, cudart_note = merge_cudart_tree(cdir, src_dir)
                if _so_n == 0 and job_log:
                    job_log("[更新] ⚠ cudart 并入后 %s 里没有找到 .so" % src_dir)
            except Exception as ex:
                cudart_note = "(cudart 下载失败: %s — 启动 CUDA 版可能报缺库, 可改选 Vulkan 资产)" % ex
        # 覆盖安装原子化: 先整体装到 dir_ 同分区的暂存目录, 校验通过后再交换;
        # 失败/断电不留混合二进制(Windows 版"exe 占用预检"的 Linux 等价防护)
        stage = dir_ + ".stage-%d" % os.getpid()
        shutil.rmtree(stage, ignore_errors=True)
        os.makedirs(stage)
        for fn in os.listdir(src_dir):
            s = os.path.join(src_dir, fn)
            if os.path.isfile(s):
                shutil.copy2(s, os.path.join(stage, fn))
                try:
                    os.chmod(os.path.join(stage, fn), 0o755)
                except OSError:
                    pass
            elif os.path.isdir(s):
                _copy_dir_overwrite(s, os.path.join(stage, fn))
        # 落盘自检(d227f3c 硬校验): 暂存目录的 build 必须存在且与 release 一致,
        # 通过后才交换进正式目录(失败只丢暂存, 正式目录完好)
        lb = local_build(stage)
        if lb is None:
            shutil.rmtree(stage, ignore_errors=True)
            return False, "安装后 llama-server 未报告 build 号,安装可能不完整。建议删除该目录后重新安装。"
        rb = release.get("build", 0)
        if rb > 0 and lb != rb:
            shutil.rmtree(stage, ignore_errors=True)
            return False, ("本地 build %d 与上游 %d 不一致(目录里可能是分支/CI 构建)。"
                           "若加载模型报 ggml type 错误,请删除该目录后重新安装。" % (lb, rb))
        # 原子交换: 旧目录改名 .old → 暂存转正 → 用户额外文件(模型等)迁回 → 删旧。
        # 语义对齐 Windows 版"只动二进制不碰模型": swap 不丢 dir_ 里的非构建文件
        old_dir = dir_ + ".old-%d" % os.getpid()
        if os.path.exists(dir_):
            os.rename(dir_, old_dir)
        try:
            os.rename(stage, dir_)
        except OSError:
            if os.path.exists(old_dir) and not os.path.exists(dir_):
                os.rename(old_dir, dir_)  # 回滚
            raise
        # 迁回用户额外文件(新构建里没有的条目 = 用户放的模型/配置等)
        extras_warn, keep_old = _migrate_extras(old_dir, dir_)
        if not keep_old:
            shutil.rmtree(old_dir, ignore_errors=True)
        msg = "llama.cpp 已更新到 %s(build %d)[%s]%s, 本地验证 build %d" % (
            release["tag"], rb, release["asset_name"], cudart_note, lb)
        if extras_warn:
            msg += extras_warn
        if "prismml" in (release.get("repo") or "").lower():
            msg += "\n⚠ PrismML 低比特内核仅覆盖 CUDA/Metal/CPU——AMD/Intel 显卡将走 CPU 回退(较慢)。"
        return True, msg
    except Exception as ex:
        # 契约是 (ok, msg): 下载/解压异常直接 raise 会穿透 run_job 之外的调用方
        return False, "安装失败: %s" % ex
    finally:
        with _dl_lock:
            _active_downloads -= 1
            if _active_downloads <= 0:
                shutil.rmtree(UPDATE_TMP_ROOT, ignore_errors=True)


GIB = 1073741824.0


# ------------------------------------------------------------ 变体管理 ----

def ensure_default_variant(profile):
    """旧配置迁移: LlamaVariants 为空时把现有 LlamaDir 注册为标准变体。"""
    vs = profile.get("LlamaVariants")
    if not vs:
        profile["LlamaVariants"] = [{"Name": "标准 llama.cpp", "Repo": DEFAULT_REPO,
                                     "Dir": profile.get("LlamaDir") or ""}]
        if not profile.get("ActiveLlamaVariant"):
            profile["ActiveLlamaVariant"] = "标准 llama.cpp"
    return profile


def suggest_variant_dir(base_dir, owner):
    """与现有 llama.cpp 并排: <parent>/llama.cpp-<owner>。"""
    base = (base_dir or "").strip().strip('"') or os.path.expanduser("~/llama.cpp")
    parent = os.path.dirname(base.rstrip("/")) or os.path.expanduser("~")
    return os.path.join(parent, "llama.cpp-" + (owner or "variant"))


def switch_variant(profile, name):
    """切换激活变体 = 切换 LlamaDir(运行中由 API 层守卫)。返回 (ok, msg, new_dir)。"""
    ensure_default_variant(profile)
    vs = profile.get("LlamaVariants") or []
    v = next((x for x in vs if x.get("Name") == name), None)
    if v is None:
        return False, "变体不存在: %s" % name, None
    profile["ActiveLlamaVariant"] = name
    d = v.get("Dir") or ""
    profile["LlamaDir"] = d
    if not d:
        return True, "已切换到 '%s',但该变体尚未安装(目录为空)" % name, d
    return True, "已切换到 '%s'(%s)" % (name, d), d


def install_variant(profile, repo_input, name, dir_, job_log=None, backend=None):
    """变体安装全流程: 解析链接 → 查最新 → 下载安装 → 注册变体。返回 (ok, msg)。"""
    repo = parse_repo_input(repo_input)
    if not repo:
        return False, "无法识别仓库链接(支持 主页/.git/tree/releases 深链/裸 owner/repo)"
    if not name:
        name = repo.split("/")[1] or repo.split("/")[0]
    vs = profile.get("LlamaVariants") or []
    dup = next((x for x in vs if x.get("Name") == name and (x.get("Dir") or "") != (dir_ or "")), None)
    if dup:
        return False, "已存在同名但目录不同的变体: %s" % name
    if job_log:
        job_log("查询 %s 最新版本...(网络不通时最多约 1 分钟, 请留意按钮状态)" % repo)
    backend = backend or resolve_backend(profile)
    if job_log:
        job_log("按显卡挑选后端: %s" % backend)
    release = fetch_latest_llama_release(repo, backend, job_log)
    if job_log:
        job_log("最新: %s(build %d) 资产 %s" % (release["tag"], release["build"], release["asset_name"]))
    dir_ = dir_ or suggest_variant_dir(profile.get("LlamaDir"), repo.split("/")[0])
    if os.path.isfile(find_llama_server_exe(dir_) or ""):
        if job_log:
            job_log("⚠ 目标目录已含 llama-server,将覆盖安装;建议先清空防新旧混杂")
    ok, msg = apply_llama_update(dir_, release, job_log)
    if not ok:
        return False, msg
    if job_log:
        job_log(msg)
    # 注册要按**写入时**的变体列表改: 下载安装可能持续几分钟, 期间用户完全可能增删改
    # 其他变体。用下载前抓的 vs 回写会把那些改动静默抹掉(且看不出被抹)。
    vs_now = profile.get("LlamaVariants") or []
    dup2 = next((x for x in vs_now
                 if x.get("Name") == name and (x.get("Dir") or "") != (dir_ or "")), None)
    if dup2:
        return False, ("下载与安装已完成(目录 %s), 但下载期间出现了同名不同目录的变体, "
                       "为避免覆盖未做注册: 请改个名字或先删除同名变体" % dir_)
    entry = {"Name": name, "Repo": repo, "Dir": dir_}
    profile["LlamaVariants"] = [x for x in vs_now if x.get("Name") != name] + [entry]
    profile["ActiveLlamaVariant"] = name
    profile["LlamaDir"] = dir_
    return True, msg
