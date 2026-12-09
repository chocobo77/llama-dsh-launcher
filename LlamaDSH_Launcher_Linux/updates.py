# -*- coding: utf-8 -*-
"""自动检索(FileSearcher 精简版)与更新服务(UpdateService)。

- 检索:PATH → 常见目录 → 受限 BFS(启发式打分,超时停止)。
- llama.cpp 更新:GitHub Releases,优先 vulkan-x64 的 ubuntu 包,三镜像回退。
- DSH 更新:git fetch + ahead/behind,--ff-only 拉取;本地未提交改动自动
  stash→合并→pop 恢复;直连失败时镜像 fetch 回退(42e897c 同语义)。
"""
import os
import re
import io
import glob
import json
import time
import zipfile
import shutil
import signal
import subprocess
import threading


import procman
import applog

SEARCH_DEADLINE = 45
_DIR_BLACKLIST = {"$recycle.bin", "windows", "node_modules", ".git", "__pycache__",
                  "proc", "sys", "dev", "run", "snap", "boot", "cdrom", "tmp",
                  "var", "docker", "lost+found"}
_HITS = ("llama", "llamacpp", "llama.cpp", "ggml")


def _score_dir(name):
    low = name.lower()
    for h in _HITS:
        if h in low:
            return 0
    return 15


def _bfs(roots, predicate, deadline, max_depth=5):
    """按代价(深度+得分)排序的 BFS。"""
    import queue as _q
    pq = _q.PriorityQueue()
    for r in roots:
        if os.path.isdir(r):
            pq.put((0.0, 0, r))
    while not pq.empty():
        cost, depth, d = pq.get()
        if depth > max_depth or time.time() > deadline:
            continue
        try:
            entries = os.scandir(d)
        except OSError:
            continue
        with entries:
            for e in entries:
                if e.name.startswith(".") or e.name.lower() in _DIR_BLACKLIST:
                    continue
                p = e.path
                if e.is_file(follow_symlinks=False) and predicate(e.name):
                    # 可执行位统一在此校验(谓词只拿得到文件名)
                    if os.access(p, os.X_OK):
                        return p
                    continue
                if e.is_dir(follow_symlinks=False):
                    c = (depth + 2) * 1.5 + _score_dir(e.name)
                    pq.put((c, depth + 1, p))
    return None


def find_llama_server():
    """返回 llama-server 可执行路径或 None。"""
    p = procman.which("llama-server")
    if p:
        return p
    # 常见目录
    home = os.path.expanduser("~")
    roots = [home, "/opt", "/usr/local", "/usr/local/bin", os.path.join(home, ".local"),
             os.path.join(home, "tools"), os.path.join(home, "dev"), os.path.join(home, "code")]
    hits = ("llama-server",)
    deadline = time.time() + SEARCH_DEADLINE

    def pred(name):
        return name == "llama-server"

    # 先浅扫常见根的一级子目录
    for r in list(roots):
        if os.path.isdir(r):
            for e in os.scandir(r):
                if e.is_dir(follow_symlinks=False) and any(h in e.name.lower() for h in _HITS):
                    for sub in (e.path, os.path.join(e.path, "build", "bin"), os.path.join(e.path, "bin")):
                        cand = os.path.join(sub, "llama-server")
                        if os.path.isfile(cand) and os.access(cand, os.X_OK):
                            return cand
    return _bfs([home, "/opt", "/usr/local"], lambda n: n == "llama-server", deadline)


def find_dsh_project(known_only=False):
    """返回包含 pnpm-workspace.yaml 的 DSH 项目目录或 None。

    known_only=True 只查已知位置(几次 stat): 启动路径上用它, 全盘 BFS 最长
    SEARCH_DEADLINE=45s, 放在点"启动"之后的 HTTP 处理线程里就是一次长时间卡死。
    """
    home = os.path.expanduser("~")
    known = [os.path.join(home, ".local", "share", "deepseek-harness"),
             os.path.join(home, "deepseek-harness"),
             os.path.join(home, "code", "deepseek-harness"),
             os.path.join(home, "Projects", "deepseek-harness"),
             os.path.join(home, ".local", "share", "pnpm", "global"),
             "/opt/deepseek-harness"]
    for k in known:
        if os.path.isfile(os.path.join(k, "pnpm-workspace.yaml")) or \
           os.path.isfile(os.path.join(k, "apps", "cli", "package.json")):
            return k
    if known_only:
        return None
    deadline = time.time() + SEARCH_DEADLINE
    roots = [os.path.join(home, "code"), os.path.join(home, "Projects"), os.path.join(home, "dev"), "/opt", home]
    return _bfs(roots, lambda n: n == "pnpm-workspace.yaml", deadline, max_depth=4)


# ============================================================ 扫描本机(🔍 扫描本机)

# 引擎安装全量扫描(LlamaScanService 同语义): 本机所有直接含 llama-server 的目录 →
# 命名(结构叶名上溯) → build 号探测(--version) → fork 仓库识别(.git 上级 +
# git remote origin → owner/repo) → 候选列表供弹窗勾选登记为变体。
# 只读磁盘与进程探查, 不改任何配置状态; 登记动作在调用方(main.api_toolchain_add_installed)。

# 纯结构/构建产物的目录叶名——命名时上溯到更有意义的名字(CS GenericLeaves 同表)
_GENERIC_LEAVES = {"bin", "build", "release", "debug", "current", "linux", "backends",
                   "x64", "x86_64", "avx2", "avx512", "cuda", "rocm", "vulkan", "sycl",
                   "cpu", "opencl", "hip", "tools", "dist", "output", "package", "target"}

# 扫描专用的目录黑名单(在 _DIR_BLACKLIST 之上): 模型仓/启动器内部目录/外部托管目录
# 一律不是安装候选(2026-12-04 变体污染治理: 更新器解包目录与 LM Studio 托管后端
# 被登记成变体后可被官方包覆盖 = 损坏)
_SCAN_BLACKLIST = _DIR_BLACKLIST | {"models", "model", "huggingface", "_llama_update",
                                    "_quarantine", ".cache", ".lmstudio"}
_SCAN_DEADLINE = 60
_MAX_DEPTH_SCAN = 6


def is_internal_or_foreign_path(path):
    """启动器内部/外部托管目录判定(路径形态, Linux 分隔符)。"""
    p = (path or "").replace("\\", "/").lower()
    return ("/_llama_update/" in p or "/_quarantine/" in p or "/.lmstudio/" in p
            or p.rstrip("/").endswith("/_llama_update") or p.rstrip("/").endswith("/_quarantine")
            or "/.cache/llamadsh/" in p)


def name_from_dir(dir_):
    """安装目录 → 显示名: 取目录叶名; 叶名是纯结构名时向上走(≤3 层)取第一个有意义的。"""
    cur = (dir_ or "").rstrip("/")
    for _ in range(4):
        leaf = os.path.basename(cur)
        if leaf and leaf.lower() not in _GENERIC_LEAVES:
            return leaf
        parent = os.path.dirname(cur)
        if not parent or parent == cur:
            break
        cur = parent
    return "llama.cpp"


def detect_git_root(dir_):
    """从安装目录向上 ≤3 层找 .git(目录或 worktree 存根文件均可)。"""
    cur = dir_
    for _ in range(4):
        if not cur:
            return None
        if os.path.exists(os.path.join(cur, ".git")):
            return cur
        parent = os.path.dirname(cur)
        if parent == cur:
            break
        cur = parent
    return None


def detect_repo(checkout_root):
    """git remote origin → GitHub owner/repo(检查更新可直接当 Repo 用); 非 GitHub 返回 None。"""
    try:
        r = subprocess.run(["git", "-C", checkout_root, "remote", "get-url", "origin"],
                           capture_output=True, text=True, timeout=8, env=_git_env())
    except Exception:
        return None
    url = ((r.stdout or "") + (r.stderr or "")).strip()
    m = re.search(r"github\.com[/:]([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+?)(?:\.git)?/?\s*$", url, re.IGNORECASE)
    return m.group(1) if m else None


def _scan_bfs_all(roots, deadline):
    """多命中 BFS: 返回所有直接含可执行 llama-server 的目录(去重 realpath)。"""
    import queue as _q
    found = []
    seen_dirs = set()
    pq = _q.PriorityQueue()
    for r in roots:
        if os.path.isdir(r):
            pq.put((0.0, 0, r))
    while not pq.empty():
        cost, depth, d = pq.get()
        if depth > _MAX_DEPTH_SCAN or time.time() > deadline:
            continue
        if is_internal_or_foreign_path(d):
            continue
        try:
            entries = os.scandir(d)
        except OSError:
            continue
        with entries:
            for e in entries:
                p = e.path
                try:
                    if e.is_file(follow_symlinks=False):
                        if e.name == "llama-server" and os.access(p, os.X_OK):
                            real = os.path.realpath(os.path.dirname(p))
                            if real not in seen_dirs:
                                seen_dirs.add(real)
                                found.append(os.path.dirname(p))
                        continue
                    if not e.is_dir(follow_symlinks=False):
                        continue
                    if e.name.startswith(".") and depth > 0:
                        continue    # 首层允许隐藏目录(~/.local), 更深只进可见目录防 .git/.cache 大漫游
                    if e.name.lower() in _SCAN_BLACKLIST:
                        continue
                    c = (depth + 2) * 1.5 + _score_dir(e.name)
                    pq.put((c, depth + 1, p))
                except OSError:
                    continue
    return found


def scan_llama_installs(log=None, known_dirs=(), roots=None, deadline_secs=None):
    """扫描本机组装候选(供「🔍 扫描本机」弹窗勾选登记)。

    返回 hit dict 列表: {dir, name, build, repo, is_git_checkout, already_registered}。
    build 探测(跑 --version, 每处至多 8s)与 git 探测(起进程 8s)用线程池并发压时长,
    与 CS LlamaScanService 同口径(并发 4)。known_dirs = 已登记变体目录集合(realpath)。
    """
    import concurrent.futures as _cf
    log = log or (lambda t: None)
    home = os.path.expanduser("~")
    # roots/deadline 可注入: selftest 用临时目录树行为级验证, 不真扫全盘
    roots = roots if roots is not None else [home, "/opt", "/usr/local", "/media"]
    deadline = time.time() + (deadline_secs if deadline_secs else _SCAN_DEADLINE)
    log("[扫描] 全盘扫描 llama-server 安装(home/opt/usr/local/挂载盘, 上限 %ds)…" % _SCAN_DEADLINE)
    dirs = _scan_bfs_all(roots, deadline)
    # 排除启动器内部/外部托管目录(变体污染治理, CS IsInternalOrForeignDir 同语义)
    keep = []
    for d in dirs:
        if is_internal_or_foreign_path(d):
            log("[扫描] 跳过(内部/外部托管目录): " + d)
            continue
        keep.append(d)
    log("[扫描] 发现 %d 处 llama-server, 探测版本与仓库(并发 4, 每处至多 8s×2)…" % len(keep))
    known_norm = set()
    for k in known_dirs or ():
        try:
            known_norm.add(os.path.realpath(k))
        except OSError:
            continue

    def _probe(d):
        hit = {"dir": d, "name": name_from_dir(d), "build": None,
               "repo": "", "is_git_checkout": False,
               "already_registered": os.path.realpath(d) in known_norm}
        try:
            hit["build"] = llama_local_version(d)
        except Exception:
            pass
        try:
            root = detect_git_root(d)
            hit["is_git_checkout"] = root is not None
            if root:
                hit["repo"] = detect_repo(root) or ""
        except Exception:
            pass
        return hit

    hits = []
    with _cf.ThreadPoolExecutor(max_workers=4) as ex:
        hits = list(ex.map(_probe, keep))
    hits.sort(key=lambda h: h["name"].lower())
    summary = "、".join(
        "%s%s%s%s%s" % (h["name"],
                        " b%s" % h["build"] if h["build"] else "",
                        "(git checkout%s)" % (": " + h["repo"] if h["repo"] else "") if h["is_git_checkout"] else "",
                        "(已登记)" if h["already_registered"] else "", "")
        for h in hits) or "(无)"
    log("[扫描] 扫描完成: " + summary)
    return hits


# ============================================================ llama.cpp 更新

def llama_local_version(llama_dir):
    """运行 llama-server --version,提取 build 号。

    exe 查找复用 toolchain.find_llama_server_exe(会看 bin/、build/bin/ 等子目录):
    以前只看 <dir>/llama-server 与 PATH, 于是源码树布局(build/bin)的安装被报成
    "目录里跑不出 build 号(没装/不是 llama.cpp 目录?)" —— 与工具链页对同一目录
    能报出 build 号自相矛盾。
    """
    import toolchain as _tc
    exe = _tc.find_llama_server_exe(llama_dir) or procman.which("llama-server") or ""
    if not exe or not os.path.isfile(exe):
        return None
    try:
        r = subprocess.run([exe, "--version"], capture_output=True, text=True, timeout=15)
        out = (r.stdout or "") + (r.stderr or "")  # 新版版本横幅在 stderr
        m = re.search(r"build\s+(\d+)", out)
        return int(m.group(1)) if m else None
    except Exception:
        return None


def llama_update_probe():
    """上游版本探针, 返回 {"build","tag","error"}。

    以前这里自己另写了一套(_GH_API 只直连 + 30s 超时): 本机实测每次都是 32s 后返回
    (None, "") —— 因为直连 api.github.com 通, 但 nightly-tag.txt 的下载资产超时, 而异常
    会跳过同一 try 里本来可用的"latest tag 解析"兜底。工具链那条(fetch_latest_llama_release)
    早就有镜像 + 严格 tag 回退, 两条并存的**分叉本身**就是"检查更新时好时坏"的根因。
    """
    import toolchain as _tc
    try:
        rel = _tc.fetch_latest_llama_release(_tc.DEFAULT_REPO, None, None)
    except Exception as ex:                                  # noqa: BLE001
        return {"build": None, "tag": "", "error": "%s: %s" % (type(ex).__name__, ex)}
    build = int(rel.get("build") or 0)
    if build <= 0:
        return {"build": None, "tag": rel.get("tag", ""),
                "error": "上游 release 列表里没解析出 build 号(tag=%s)" % rel.get("tag", "")}
    return {"build": build, "tag": rel.get("tag", ""), "error": ""}


def llama_latest_version():
    """兼容旧调用: 只回 (build, tag)。失败原因请用 llama_update_probe()。"""
    p = llama_update_probe()
    return p["build"], p["tag"]


def llama_update(llama_dir, log, job_log, repo=None, backend=None, strict_backend=False):
    """标准版更新: 委托 toolchain 完整链(后端挑选/.part/对账/磁盘预检/build 硬校验)。

    strict_backend=True: 目录里装的是什么后端就只收那个后端的包(不跨后端回退)。"""
    import toolchain as _tc
    repo = repo or _tc.DEFAULT_REPO
    local = llama_local_version(llama_dir)
    backend = backend or _tc.backend_preference()
    # 血缘(2026-11-29 prism 事故): 变体记录 TagPrefix 则按它过滤候选 tag; 未记录且仓库非官方
    # 按"任意 fork 前缀、排除官方"放行
    variant = _variant_for_dir(llama_dir)
    expected_prefix = variant_prefix(variant, repo)
    if expected_prefix:
        log("[更新] tag 前缀过滤: %s" % ("官方" if expected_prefix == "" else expected_prefix.rstrip("-")))
    try:
        release = _tc.fetch_latest_llama_release(repo, backend, job_log, expected_prefix,
                                                 strict_backend=strict_backend)
    except Exception as ex:
        return False, "无法获取上游版本: %s" % ex
    latest = release.get("build", 0)
    if local is not None and latest > 0 and local >= latest:
        return True, "已是最新(build %d ≥ %d)" % (local, latest)
    log("[更新] llama.cpp: build %s → %s(%s)" % (local or "?", latest or release["tag"], release["tag"]))
    ok, msg = _tc.apply_llama_update(llama_dir, release, job_log, variant.get("TagPrefix") if variant else None)
    return ok, msg


def _variant_for_dir(llama_dir):
    """按目录反查方案里的变体记录(供血缘过滤)。找不到返回 None(官方默认)。"""
    try:
        prof = state.load_config().get("Profiles", {}).get(state.load_config().get("CurrentProfile", ""), {})
        norm = _tc.normalize_dir(llama_dir)
        for v in prof.get("LlamaVariants", []) or []:
            if _tc.normalize_dir(v.get("Dir") or "") == norm:
                return v
    except Exception:
        pass
    return None


def variant_prefix(variant, repo):
    """变体的期望 tag 前缀: 显式 TagPrefix 优先; 未记录且仓库非官方 = "?"(任意 fork 前缀)。"""
    if variant is None:
        return ""
    tp = variant.get("TagPrefix")
    if tp is not None:
        return tp
    repo = (repo or "").strip()
    if not repo or repo.lower() == "ggml-org/llama.cpp":
        return ""
    return "?"


# ================================================================== DSH 更新

def _git_env():
    """git 子进程统一 C locale。桌面 LANG=zh_CN 时 git 报「您对下列文件的本地修改将被合并
    操作覆盖」等中文文案, 而 _local_changes_blocked / "no local changes to save" 两处检测
    按英文子串判定——2026-12-09 真机事故: 中文一个都命不中, 自动 stash 闸不触发, 更新卡死
    在「镜像已获取上游,但本地无法快进合并(可能有本地提交/历史分叉)」的误报分支; 同一
    locale 错位若发生在 stash 输出上, 还会把「无可 stash」误判成「已 stash」, 随后 pop
    弹掉用户旧的无关 stash。LC_ALL=C 让输出恒为规范英文, 检测与 locale 解耦——比逐条匹配
    多语言子串稳(翻译文案随 git 版本漂移, 且 stash 误判有数据安全问题)。所有 git 调用
    必须过这里(§51 行为级回归咬住)。"""
    env = dict(os.environ)
    env["LC_ALL"] = "C"
    return env


def _git(cwd, *args, timeout=15):
    r = subprocess.run(["git", "-C", cwd] + list(args), capture_output=True, text=True,
                       timeout=timeout, env=_git_env())
    return r.returncode, (r.stdout or "").strip(), (r.stderr or "").strip()


def _build_head_short():
    try:
        import state
        return (state.load_build_state().get("head") or "")[:8]
    except Exception:
        return ""


def dsh_git_state(dsh_dir):
    """能不能用 git 比对更新: 返回 (cause, hint)。

    cause ∈ ""(可以) / not_dir / not_repo / no_remote / detached。这四类**都不是网络问题**:
    本机实测 ~/.local/share/deepseek-harness 是一个"local source snapshot"提交, 仓库里
    一个 remote 都没配, 旧代码却把它报成"fetch 失败(直连与镜像均不可达)" —— 用户于是反复
    点"检查更新", 看起来就是功能不稳定。
    """
    if not dsh_dir or not os.path.isdir(dsh_dir):
        return "not_dir", "没有指定(或不存在的)DSH 目录: 先在设置里填 DSH 源码目录"
    rc, _, _ = _git(dsh_dir, "rev-parse", "--is-inside-work-tree")
    head = _build_head_short()
    if rc != 0:
        return "not_repo", ("该 DSH 目录不是 git 检出%s, 无法用 git 比对更新。"
                            "DSH 的更新走重装或「🔨 重建 DSH」" %
                            ("(构建基线 commit %s)" % head if head else ""))
    rc, remotes, _ = _git(dsh_dir, "remote")
    if rc != 0 or not remotes:
        return "no_remote", ("该 DSH 目录没有配置 git 远端(不是网络问题):它只是一个本地源码快照"
                             "%s。\n"
                             "启动器可以一键把它指到上游 %s(只 git remote add, 不动工作区和历史), 或手动:\n"
                             "  git -C \"%s\" remote add origin <DSH 源码仓库地址>\n"
                             "之后再点检查更新即可。" %
                             ("(构建基线 commit %s)" % head if head else "", DSH_UPSTREAM, dsh_dir))
    rc, br, _ = _git(dsh_dir, "rev-parse", "--abbrev-ref", "HEAD")
    if br == "HEAD":
        return "detached", "仓库处于 detached HEAD 状态,无法比对更新"
    return "", ""


_DSH_CAUSE_MSG = {"not_dir": "DSH 目录未指定",
                  "not_repo": "DSH 目录不是 git 仓库",
                  "no_remote": "DSH 目录没有配置 git 远端(origin)",
                  "detached": "DSH 仓库处于 detached HEAD"}


# 上游仓库: DSH 各包 package.json 的 repository 字段与 README 都指向这里。本地"源码快照"
# (单提交、无父、无远端)没有别的途径得知上游是谁, 写死一个缺省值, 允许调用方传 url 覆盖。
DSH_UPSTREAM = "https://github.com/deepseek-ai/deepseek-harness.git"


def dsh_set_upstream(dsh_dir, url=""):
    """给**没有任何远端**的本地快照指上游。只做 git remote add, 不碰工作区/历史/分支。

    已有远端时拒绝(绝不改写用户自己配的 origin)。返回 (ok, 消息)。
    """
    url = (url or "").strip() or DSH_UPSTREAM
    if not dsh_dir or not os.path.isdir(dsh_dir):
        return False, "DSH 目录不存在: %r" % (dsh_dir or "")
    rc, remotes, _ = _git(dsh_dir, "remote")
    if rc != 0:
        return False, "该 DSH 目录不是 git 仓库, 无法配置远端"
    remotes = [r for r in (remotes or "").split("\n") if r.strip()]
    if remotes:
        return False, "该仓库已有远端(%s), 不覆盖; 请直接点检查更新" % ", ".join(remotes)
    # 地址形态: 只放行常见协议(2026-12-06 审查: 任意串会给 ext::/ssh:: 这类 transport
    # helper 留门 —— ext::<命令> 会在下一次 fetch 时把命令当 shell 跑)。
    low = url.lower()
    ok_scheme = (low.startswith("https://") or low.startswith("http://")
                 or low.startswith("git@") or low.startswith("ssh://")
                 or low.startswith("file://") or (url.startswith("/") and os.path.exists(url)))
    if not ok_scheme or url.startswith("-") or any(ch.isspace() or ord(ch) < 32 for ch in url):
        return False, ("远端地址非法或协议不受支持(仅 https/http/git@/ssh/file 与本地路径): %r" % url)
    rc, out = _run_git(dsh_dir, ["remote", "add", "origin", url], 30)
    if rc != 0:
        return False, "git remote add 失败: " + (out or "")[-400:]
    return True, url


def _dsh_is_snapshot(dsh_dir):
    """HEAD 的历史只有一个提交(无父的根提交)= 本地源码快照, 与上游历史无关联。

    这种仓库 pull --ff-only 永远不可能成功( ahead≥1 且没有共同祖先 ), 更新只能是
    "保留快照分支 → 把当前分支对齐到上游"。

    2026-12-06 审查补充: 单提交还有两种不是快照的形态 —— `git clone --depth 1` 的浅克隆
    (正是官方安装文档教的装法!)和用户自己建的孤儿分支。浅克隆与上游**有**共同历史,
    走 pull --ff-only 完全可行, 误判成快照会把 stash/pop 的正常更新路径换成 reset --hard,
    且脏树时直接拒绝。所以单提交只是初筛, 最终以 fetch 后"有没有 merge-base"为准。
    """
    rc, n, _ = _git(dsh_dir, "rev-list", "--count", "HEAD")
    return rc == 0 and (n or "").strip() == "1"


def _dsh_unrelated(dsh_dir, remote_ref_fmt, branch):
    """HEAD 与上游分支**没有共同祖先**(才是真快照); 传入的 ref 格式串里 %s 会被替换。

    浅克隆(--depth 1)会误触发单提交判定, 这里用 merge-base 分流: 有共同祖先就不是快照。
    """
    if not _dsh_is_snapshot(dsh_dir):
        return False
    rc, out, _ = _git(dsh_dir, "merge-base", "HEAD", remote_ref_fmt % branch)
    return rc != 0


def _pack_dir(cwd):
    return os.path.join(cwd, ".git", "objects", "pack")


# 抓取前登记 tmp_pack_* 名单, 超时清理时只删名单之外新增的。
# 名单按线程隔离(2026-12-06 OCR 审查 Med-4): ThreadingHTTPServer 下两个并发的
# update/check 会互相覆盖模块级单例的 before 名单, 清理精度退化。每条请求线程持自己的名单。
_pack_scan_tls = threading.local()


def _pack_scan():
    tls = _pack_scan_tls
    if not hasattr(tls, "before"):
        tls.before = set()
        tls.cwd = ""
    return tls


def _pack_scan_snapshot(cwd):
    scan = _pack_scan()
    scan.cwd = cwd
    try:
        scan.before = {f for f in os.listdir(_pack_dir(cwd)) if f.startswith("tmp_pack_")}
    except OSError:
        scan.before = set()


def _git_fetch_budget(args, cwd, timeout):
    """跑 git fetch 并封顶耗时; 超时**整组**杀掉(新会话进程组), 返回 (rc, stderr, 是否超时)。

    subprocess.run(timeout=) 只杀直接子进程 git; 它下面的 git remote-https / index-pack 会变成
    孤儿继续往 .git/objects/pack/tmp_pack_* 里写(2026-12-05 实测: 父进程死了 index-pack 还在跑),
    既占带宽又留几十 MB 的半截包。所以开独立进程组, 超时 killpg, 再清掉本次留下的 tmp_pack。
    """
    _pack_scan_snapshot(cwd)
    p = subprocess.Popen(["git"] + list(args), cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                         text=True, start_new_session=True, env=_git_env())
    timed_out = False
    try:
        _, err = p.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        timed_out = True
        try:
            os.killpg(p.pid, signal.SIGKILL)
        except OSError:
            p.kill()
        try:
            _, err = p.communicate(timeout=10)
        except Exception:
            err = ""
        err = (err or "") + "\n(超过 %ds 未完成, 已中止)" % timeout
        # 只删**本次抓取期间出现的** tmp_pack(2026-12-06 审查): 整目录 glob 会把并发的另一
        # 个 git(用户自己的 pull/clone, 或启动器自己的镜像抓取)正在写的半截包一并 unlink
        try:
            now = {f for f in os.listdir(_pack_dir(cwd)) if f.startswith("tmp_pack_")}
            for f in sorted(now - _pack_scan().before):
                try:
                    os.remove(os.path.join(_pack_dir(cwd), f))
                except OSError:
                    pass
        except OSError:
            pass
    return p.returncode, err or "", timed_out


def _prune_stale_mirrors(dsh_dir):
    """删掉上游已不存在的 refs/mirrors/<branch>(审查 2026-12-06)。

    镜像 refspec `+refs/heads/*:refs/mirrors/*` 的 fetch --prune 只在"这次 fetch 的 refspec"
    范围内修剪, 且直连(origin)抓取根本不写 mirrors —— 陈旧镜像 ref 靠这里显式清: 逐个
    mirrors ref 找它在 refs/heads/*(上次抓下来的完整上游分支表)里的对应项, 缺了就删。
    """
    rc, names, _ = _git(dsh_dir, "for-each-ref", "--format=%(refname)", "refs/mirrors/")
    if rc != 0 or not names:
        return
    rc, heads, _ = _git(dsh_dir, "for-each-ref", "--format=%(refname:short)", "refs/heads/")
    have = set((heads or "").split())
    for full in (names or "").split():
        short = full[len("refs/mirrors/"):]
        if short not in have:
            _git(dsh_dir, "update-ref", "-d", full)


def _dsh_fetch(dsh_dir, direct_timeout=120):
    """直连 fetch origin, 失败则镜像 fetch 到 refs/mirrors/*。返回 (ref 前缀格式串, 错误文案)。

    direct_timeout: 直连预算(秒)。对齐快照那一步紧跟在检查更新之后(刚抓过), 没必要再陪直连
    等满 120s —— 实测界面里点完"对齐到上游"又转了两分钟才出结果; 那里给 30s。
    """
    # 直连预算封顶 120s(2026-12-05 实测): GitHub 直连既能"首包一直挂"(低速守卫 20s 判掉),
    # 也能"细水长流"——全量历史拉了 4 分钟还没完, 同一份历史走镜像快的时候 ~35s。低速守卫对
    # 后者无效, 所以整体也封顶: 超时即整组杀掉转镜像。
    rc, err, _ = _git_fetch_budget(
        # --prune 也清 refs/mirrors/*(2026-12-06 审查: 镜像 refspec 从不修剪, 上游删分支后
        # 陈旧 ref 会被 check_update 当更新目标; refmap 空过拉不回任何 ref, prune 负责删陈旧)
        ["-c", "http.lowSpeedLimit=1000", "-c", "http.lowSpeedTime=20", "fetch", "origin", "--prune"],
        dsh_dir, direct_timeout)
    if rc == 0:
        _prune_stale_mirrors(dsh_dir)
        return "origin/%s", ""
    try:
        origin = subprocess.run(["git", "remote", "get-url", "origin"], cwd=dsh_dir,
                                capture_output=True, text=True, timeout=15,
                                env=_git_env()).stdout.strip()
    except Exception:
        origin = ""
    tried, errs = [], []
    for candidate in _mirror_urls(origin):
        tried.append(candidate)
        # 首次要抓全量历史(3 万提交), 实测 35s~96s 不等; 给到 240s
        mrc, merr, _ = _git_fetch_budget(
            ["-c", "http.version=HTTP/1.1", "fetch", "--prune", "--no-tags", "--prune-reflog",
             "--refmap=", candidate, "+refs/heads/*:refs/mirrors/*"], dsh_dir, 240)
        if mrc == 0:
            _prune_stale_mirrors(dsh_dir)
            return "refs/mirrors/%s", ""
        errs.append("%s: %s" % (candidate, (merr or "").strip()[-200:]))
    return "", "fetch 失败(直连与镜像均不可达)\n直连: %s\n镜像: %s" % (
        (err or "").strip()[-300:], "\n  ".join(errs) or "(无镜像候选)")



def _dsh_resync_snapshot(dsh_dir, log):
    """把本地源码快照对齐到上游: 备份分支留住旧快照 → reset --hard 到上游分支头。

    安全闸: 工作区必须完全干净(含未跟踪文件)。reset --hard 会**静默覆盖**同名的未跟踪
    文件, 所以这里不替用户stash, 不干净就拒绝并说明。忽略文件(node_modules/构建产物)不动,
    它们由随后的重建再生。
    """
    log = log or (lambda t: None)
    rc, st, _ = _git(dsh_dir, "status", "--porcelain")
    if rc != 0:
        return False, "git status 失败, 中止(未做任何改动)"
    dirty = [l for l in st.splitlines() if l.strip()]
    if dirty:
        return False, ("工作区不干净(%d 项改动/未跟踪文件), 快照对齐会覆盖它们, 已中止。\n"
                       "请先提交或自行备份这些文件, 再点更新:\n%s" % (len(dirty), "\n".join(dirty[:8])))
    # reset --hard 会覆盖"被忽略但与上游目标树文件同名"的本地文件(node_modules 之外的自建
    # 产物等)。对照树必须是**上游目标提交**(2026-12-06 首版拿本地分支 ls-tree, 本地树里当然
    # 没有上游的新文件, 闸恒空 —— 复现跑被覆盖才抓到), 所以先把上游抓下来再查(审查 2026-12-06)。
    _rcb, _br, _ = _git(dsh_dir, "rev-parse", "--abbrev-ref", "HEAD")
    if _rcb != 0 or not (_br or "").strip() or _br == "HEAD":
        return False, "仓库处于 detached HEAD 状态, 无法对齐快照"
    rc, old_head, _ = _git(dsh_dir, "rev-parse", "HEAD")
    old_head = (old_head or "").strip()
    ref_fmt, err = _dsh_fetch(dsh_dir, direct_timeout=30)
    if err:
        return False, err
    rc, ign, _ = _git(dsh_dir, "ls-files", "--others", "-i", "--exclude-standard", "--directory")
    if rc == 0 and (ign or "").strip():
        clash = []
        for cand in (ref_fmt % _br, ref_fmt % "master"):
            rc, tree, _ = _git(dsh_dir, "ls-tree", "-r", "--name-only", cand)
            if rc != 0:
                continue
            tracks = set((tree or "").split())
            clash = sorted({l.rstrip("/") for l in ign.splitlines()
                            if l.strip() and l.rstrip("/") in tracks})
            if clash:
                break
        if clash:
            return False, ("这些**被忽略**的本地文件与上游目标分支的文件同名, 对齐(reset --hard)会覆盖它们, "
                           "已中止(未做任何改动):\n%s\n确认可以覆盖的, 请自行移走或删除后重试。"
                           % "\n".join(clash[:8]))
    branch = _br
    target = ""
    for cand in (ref_fmt % branch, ref_fmt % "master"):
        rc, h, _ = _git(dsh_dir, "rev-parse", "--verify", "--quiet", cand)
        if rc == 0 and re.fullmatch(r"[0-9a-f]{40}", (h or "").strip()):
            target, target_ref = h.strip(), cand
            break
    if not target:
        return False, "上游没有分支 %s/master, 无法对齐" % branch
    if target == old_head:
        return True, "快照已与上游一致(%s), 无需改动" % target[:8]
    bak = "launcher-snapshot-%s" % old_head[:8]
    rc, out = _run_git(dsh_dir, ["branch", "-f", bak, old_head], 30)
    if rc != 0:
        return False, "创建快照备份分支失败, 中止(未做任何改动): " + (out or "")[-300:]
    log("[更新] 旧快照已保留为分支 %s(%s)" % (bak, old_head[:8]))
    rc, out = _run_git(dsh_dir, ["reset", "--hard", target], 600)
    if rc != 0:
        # reset 被中断时 HEAD 可能已经移动/工作区半切换: 如实说明并给两个方向的找回命令
        _rc2, _head2, _ = _git(dsh_dir, "rev-parse", "HEAD")
        moved = _rc2 == 0 and (_head2 or "").strip() not in ("", old_head)
        return False, ("对齐到上游失败。备份分支 %s 仍在:\n"
                       "  放弃对齐: git -C \"%s\" reset --hard %s\n"
                       "  完成对齐: git -C \"%s\" reset --hard %s\n"
                       "%s\n错误输出: %s" % (
                           bak, dsh_dir, bak, dsh_dir, target,
                           ("⚠ HEAD 在中断前已经移动(%s), 工作区可能是半切换状态, 请按上面任一命令收尾。"
                            % _head2[:8]) if moved else "HEAD 未移动, 工作区保持原样。",
                           (out or "")[-400:]))
    log("[更新] %s 已对齐到上游 %s(%s)" % (branch, target[:8], target_ref))
    return True, ("本地快照已对齐到上游 %s → %s(分支 %s);旧快照保留在分支 %s。"
                  "源码已换, 请「🔨 重建 DSH」后再启动" % (old_head[:8], target[:8], branch, bak))


def dsh_check_update(dsh_dir):
    """返回 dict:branch/ahead/behind/head;失败时 error + cause + hint。

    no_remote 时附 adoptable/upstream(前端据此给"一键指上游"); HEAD 是单提交快照时附
    snapshot=True(此时 ahead 恒 ≥1, 但含义不是"用户有本地提交", 更新走对齐而非 ff-only)。
    """
    cause, hint = dsh_git_state(dsh_dir)
    if cause:
        out = {"error": _DSH_CAUSE_MSG.get(cause, "DSH 仓库状态无法比对更新"),
               "cause": cause, "hint": hint}
        if cause == "no_remote":
            out["adoptable"] = True
            out["upstream"] = DSH_UPSTREAM
        return out
    remote_ref, fetch_err = _dsh_fetch(dsh_dir)
    if fetch_err:
        return {"error": fetch_err, "cause": "network"}
    try:
        branch = subprocess.run(["git", "rev-parse", "--abbrev-ref", "HEAD"], cwd=dsh_dir,
                                capture_output=True, text=True, timeout=15,
                                env=_git_env()).stdout.strip()
        if branch == "HEAD":
            return {"error": "仓库处于 detached HEAD 状态,无法比对更新", "cause": "detached"}
        head = subprocess.run(["git", "rev-parse", "HEAD"], cwd=dsh_dir,
                              capture_output=True, text=True, timeout=15,
                              env=_git_env()).stdout.strip()
        upstream = remote_ref % branch
        # 单提交但与上游有共同祖先(典型: --depth 1 浅克隆): 走普通 pull 路径, 不进快照对齐。
        # behind 先照常比较; 只是**浅克隆的比较不完整**(没抓全历史), 在响应里声明 shallow,
        # 前端不拿这个数说"已是最新", 而是提示"深化后再拉"(dsh_pull 对浅克隆先 --deepen)。
        shallow = _dsh_is_snapshot(dsh_dir) and not _dsh_unrelated(dsh_dir, remote_ref, branch)
        rl = subprocess.run(["git", "rev-list", "--left-right", "--count", "HEAD...%s" % upstream],
                            cwd=dsh_dir, capture_output=True, text=True, timeout=30,
                            env=_git_env())
        if rl.returncode != 0:
            # 2026-12-06 审查发现: 失败不能按 0/0 走 —— 本地分支名不叫 master/main 而上游只有
            # master 时, 旧代码会把"没比上"报成"已是最新", 永远不给更新入口
            return {"error": "与上游比对失败(本地分支 %s 在上游不存在?): %s" % (
                branch, ((rl.stderr or "").strip()[-200:] or rl.returncode)),
                    "cause": "no_upstream_branch", "branch": branch}
        cnt = (rl.stdout or "").strip()
        ahead, behind = (cnt.split() + ["0", "0"])[:2]
        # snapshot 的对外含义是"更新走对齐(reset --hard)", 浅克隆走 pull, 所以浅克隆必须报
        # snapshot=False(2026-12-06 审查: 浅克隆快照判定双真会把前端引进对齐对话框)
        out = {"branch": branch, "head": head[:8], "ahead": int(ahead), "behind": int(behind),
                "build_baseline": _build_head_short(),
                "compared_via": "mirror" if remote_ref != "origin/%s" else "origin",
                "snapshot": bool(_dsh_is_snapshot(dsh_dir)) and not shallow}
        if shallow:
            out["shallow"] = True
        return out
    except Exception as ex:
        return {"error": str(ex), "cause": "compare"}


def _cleanup_git_lock(repo_dir):
    """git 失败/超时后清理本仓库的 index.lock。

    保守条件: 仅当"本仓库路径"没有存活 git 进程在工作时才删
    (pgrep -x git 是全系统匹配, 用户在别的仓库跑 git 会误阻止 —— 改为按
    /proc/<pid>/cwd 比对仓库路径;pgrep 缺失时保守拒绝而非放行)。"""
    lock = os.path.join(repo_dir, ".git", "index.lock")
    if not os.path.exists(lock):
        return False
    repo_real = os.path.realpath(repo_dir)
    try:
        r = subprocess.run(["pgrep", "-x", "git"], capture_output=True, text=True, timeout=10)
        if r.returncode != 0:
            return False  # pgrep 缺失/异常: 保守拒绝删锁
        for pid in (r.stdout or "").split():
            try:
                cwd = os.path.realpath(os.path.join("/proc", pid, "cwd"))
                if cwd == repo_real or repo_real.startswith(cwd + os.sep):
                    return False  # 该仓库确有 git 进程在工作
            except OSError:
                continue
    except FileNotFoundError:
        return False  # 无 procps: 保守拒绝
    except Exception:
        return False
    try:
        os.remove(lock)
        return True
    except OSError:
        return False


def _run_git(repo_dir, args, timeout):
    try:
        r = subprocess.run(["git"] + args, cwd=repo_dir,
                           capture_output=True, text=True, timeout=timeout, env=_git_env())
        return r.returncode, ((r.stdout or "") + (r.stderr or "")).strip()
    except subprocess.TimeoutExpired:
        if _cleanup_git_lock(repo_dir):
            return -1, "git 执行超时(%d 秒); 已自动清理残留的 .git/index.lock" % timeout
        return -1, "git 执行超时(%d 秒); .git/index.lock 仍在(可能有 git 进程运行中)" % timeout
    except FileNotFoundError:
        return -1, "未找到 git,请安装 git 并加入 PATH"
    except Exception as ex:
        if "index.lock" in str(ex) and _cleanup_git_lock(repo_dir):
            return -1, "git 报锁冲突; 已自动清理残留的 .git/index.lock"
        return -1, str(ex)


def _mirror_urls(origin):
    """从 origin URL 推导 GitHub 镜像候选(UpdateService.MirrorUrls 同语义):
    支持 LLAMADSH_GIT_MIRROR 环境变量(分号分隔,{url} 占位可选)+ 三个固定前缀。"""
    u = (origin or "").strip()
    if not u:
        return []
    if u.startswith("git@github.com:"):
        u = "https://github.com/" + u[len("git@github.com:"):]
    elif u.startswith("ssh://git@github.com/"):
        u = "https://github.com/" + u[len("ssh://git@github.com/"):]
    if "github.com" not in u.lower():
        return []
    u = u.split("?", 1)[0].rstrip("/")
    if u.lower().endswith(".git"):
        u = u[:-4]
    out, seen = [], set()

    def add(url):
        if url.lower() not in seen:
            seen.add(url.lower())
            out.append(url)

    # env 未配置时下面三个固定前缀仍必须可达(2026-12-09 真机事故): 旧代码
    # `if not custom: return []` 让未配 LLAMADSH_GIT_MIRROR 的机器兜底链恒空——
    # GitHub 直连超时(低速守卫 20s 判掉)后报"fetch 失败(直连与镜像均不可达)
    # … 镜像: (无镜像候选)", 检查更新完全不可用。Windows MirrorUrls 同样不看
    # env 恒附固定前缀, 本修对齐两侧语义: 自定义在前、固定兜底随后、seen 去重。
    custom = os.environ.get("LLAMADSH_GIT_MIRROR") or ""
    for item in custom.split(";"):
        item = item.strip()
        if not item:
            continue
        if "{url}" in item.lower():
            # 大小写不敏感替换占位符
            idx = item.lower().index("{url}")
            add(item[:idx] + u + item[idx + 5:])
        else:
            add(item.rstrip("/") + "/" + u)
    for prefix in ("https://gh-proxy.com/", "https://ghfast.top/", "https://ghproxy.net/"):
        if u.startswith(prefix):
            continue
        add(prefix + u)
    return out


def _local_changes_blocked(git_output):
    """git 输出表明合并被本地未提交改动挡住。

    只认英文子串是**有意的**: 所有 git 调用经 _git_env() 强制 LC_ALL=C, 输出恒为规范英文
    (2026-12-09 事故: 桌面 zh_CN locale 下中文输出命不中本判定, 自动 stash 闸失效)。
    不要改成匹配多语言文案——翻译随 git 版本漂移, 且同族的 stash 判定误翻有弹错 stash
    的数据安全问题。§51 在 zh_CN 环境下做行为级回归。"""
    t = (git_output or "").lower()
    return ("would be overwritten" in t or "please commit your changes" in t
            or "local changes" in t)


def _stash_head(repo_dir):
    """refs/stash 栈顶条目 SHA;仓库没有 stash 条目时返回空串。"""
    rc, out, _ = _git(repo_dir, "rev-parse", "-q", "--verify", "refs/stash")
    return out.strip() if rc == 0 else ""


def _collect_unmerged(repo_dir):
    """解析 git status --porcelain -z 里的未合并(冲突)文件列表。

    -z 是 NUL 分帧、路径不转义(真 git 实测 "UU <path>\\0");未合并码 = XY 含 U 或
    AA/DD。用索引状态判定而不解析 git 文案——文案随 locale/版本漂移(与
    _local_changes_blocked 的 LC_ALL=C 教训同源)。"""
    rc, out, _ = _git(repo_dir, "status", "--porcelain", "-z")
    files = []
    if rc != 0:
        return files
    for seg in (out or "").split("\0"):
        if len(seg) < 4:
            continue
        code = seg[:2]
        if "U" in code or code in ("AA", "DD"):
            files.append(seg[3:])
    return files


def dsh_rebuild_guard(dsh_dir):
    """重建前置闸(2026-12-09 Windows 侧事件汇报同步, e33774f 同形): 工作区有未解决
    合并冲突(UU/AA/DD 等)时 pnpm 必踩冲突标记(package.json JSON 解析失败 → 重建
    失败)。更新链的 pop 冲突已在 dsh_pull 层拦截, 本闸覆盖其余路径(手动「🔨 重建
    DSH」、Agent API、外部 git 操作留下的现场)。返回拒绝文案(含文件列表), 无冲突
    放行;git 本身跑不动时不拦截(fail-open——仓库都坏了重建自会响亮地失败)。"""
    conflicts = _collect_unmerged(dsh_dir)
    if not conflicts:
        return ""
    return ("无法重建: DSH 工作区存在未解决的合并冲突:\n%s\n\n"
            "请先处理冲突(解决后 git add, 或 git checkout HEAD -- <文件> 放弃本地版本), 再重建。"
            % "\n".join(conflicts))


def _stash_pop_safe(repo_dir, sha, log):
    """只恢复本次创建的那一条;pop 冲突时还原冲突文件并返回冲突列表。

    栈顶不是本次条目(空弹、或中途 stash 栈被别的会话动过)就跳过 pop——否则弹出的
    是用户与本次无关的 stash@{0} 并在成功后把它删掉(Windows StashPopSafe 的 sha
    比对同语义)。pop 冲突处置(Windows 侧 2026-12-09 事件汇报同步): git 已把冲突
    标记写进工作区并保留 stash 条目;收集未合并文件 → checkout HEAD -- 还原为更新
    后上游版本(工作区恢复可构建), 改动完整保留在 stash 条目里绝不丢弃。返回冲突
    文件列表(空 = 无冲突可拦), 调用方不得据此把更新报成完全成功。"""
    if not sha or len(sha) < 40:
        return []
    if _stash_head(repo_dir) != sha:
        log("[更新] ⚠ stash 栈顶不是本次自动 stash 的条目,已跳过 pop(用户 stash 未改动,本次改动仍在 %s)" % sha[:12])
        return []
    rc, out = _run_git(repo_dir, ["stash", "pop"], 60)
    if rc == 0:
        log("[更新] 本地未提交改动已恢复(stash pop)")
        return []
    conflicts = _collect_unmerged(repo_dir)
    if not conflicts:
        # 非冲突的其它失败(如 untracked 恢复失败): 维持旧提示, 不做还原动作
        log("[更新] ⚠ 更新完成,但本地改动恢复失败——改动仍保留在 stash 中。请在 DSH 目录手动处理:\n" + out[-500:])
        return []
    rc2, out2 = _run_git(repo_dir, ["checkout", "HEAD", "--"] + conflicts, 60)
    log("[更新] ⚠ 本地改动与上游改动冲突,无法自动恢复(冲突文件: %s)\n"
        "   改动完整保留在 stash 条目 %s(git stash list 可见);冲突文件已%s\n"
        "   恢复办法: git stash show -p %s 查看改动后手动重新应用需要的部分。\n"
        "   本次更新不会报为完全成功——请先处理冲突。" % (
            ", ".join(conflicts), sha[:12],
            "还原为更新后的上游版本,工作区可构建。" if rc2 == 0 else
            "还原失败(git checkout HEAD -- 报错),请手动处理:" + out2[-200:],
            sha[:12]))
    return conflicts


def dsh_pull(dsh_dir, log=None):
    """git pull --ff-only;本地未提交改动挡合并时 stash→合并→pop 恢复;
    直连失败时镜像 fetch + merge --ff-only 回退(不产生 merge 提交)。
    所有失败路径先 pop 还原工作区再报错,不留半套状态(42e897c 同语义)。"""
    log = log or (lambda t: None)
    # 先把"根本不是 git 检出/没有远端"这类**结构性问题**分出来: 否则 git 的 stderr 会被
    # 汇进"直连与镜像拉取均失败", 把一个"没配 origin"的本地快照说成网络问题(与检查更新同病灶)。
    cause, hint = dsh_git_state(dsh_dir)
    if cause:
        return False, _DSH_CAUSE_MSG.get(cause, "DSH 仓库状态无法更新") + (("\n" + hint) if hint else "")
    brc0, branch0 = _run_git(dsh_dir, ["rev-parse", "--abbrev-ref", "HEAD"], 15)
    if brc0 == 0 and branch0 and branch0 != "HEAD":
        ref0, err0 = _dsh_fetch(dsh_dir)
        if not err0 and not _dsh_unrelated(dsh_dir, ref0, branch0):
            # 浅克隆等"有共同历史"的单提交仓库: 深化后再正常 pull, 不走快照对齐
            rc0, out0 = _run_git(dsh_dir, ["fetch", "--deepen", "200", "origin"], 600)
            if rc0 == 0:
                rc0, out0 = _run_git(dsh_dir, ["pull", "--ff-only"], 600)
                if rc0 == 0:
                    return True, (out0 or "浅克隆已深化并更新")[-500:]
            # 深化失败/被黑洞: 常规镜像路径在下面统一处理(它们对浅克隆同样有效)
    if _dsh_is_snapshot(dsh_dir):
        # 单提交且与上游无共同祖先: pull --ff-only 必然失败, 走"备份分支 + 对齐"
        return _dsh_resync_snapshot(dsh_dir, log)
    rc, out = _run_git(dsh_dir, ["pull", "--ff-only"], 240)
    stashed = False
    stash_sha = ""
    if rc == 0:
        return True, out[-500:]
    if rc > 0 and _local_changes_blocked(out):
        # 本地补丁挡住快进: stash 带标记,更新完自动恢复,绝不丢弃。
        # -u 连未跟踪文件一起收进 stash(untracked 挡 merge 是常见形态);
        # 是否真产生条目按 refs/stash 前后位移判定(Windows TryStash 同形), 不解析
        # push 文案——"No local changes to save" 时 push 也返回 0, 误判成已 stash
        # 会让随后 pop 弹掉用户与本次无关的 stash@{0} 并把它删掉
        sha_before = _stash_head(dsh_dir)
        rc2, out2 = _run_git(dsh_dir, ["stash", "push", "-u", "-m", "LlamaDSH auto-stash before update"], 60)
        if rc2 != 0:
            return False, "本地有未提交改动且自动 stash 失败:\n" + out2[-400:]
        sha_after = _stash_head(dsh_dir)
        if sha_after and sha_after != sha_before:
            stash_sha = sha_after
            stashed = True
            log("[更新] 检测到本地未提交改动,已自动 stash(更新完成后自动恢复)")
        rc, out = _run_git(dsh_dir, ["pull", "--ff-only"], 240)
        if rc == 0:
            # pop 冲突不得报完全成功(2026-12-09 Windows 事件汇报同步): 冲突文件已被
            # 还原为上游版本、改动完整在 stash 里, 调用方须中止后续(重建/启动)
            conflicts = _stash_pop_safe(dsh_dir, stash_sha, log)
            if conflicts:
                _hrc, hnew = _run_git(dsh_dir, ["rev-parse", "HEAD"], 15)
                return False, ("源码已更新到 %s,但本地改动与上游改动冲突,无法自动恢复(冲突文件: %s)。"
                               "改动完整保留在 stash %s,冲突文件已还原为上游版本(工作区可构建)。"
                               "请处理冲突后再重建(详情见日志)。"
                               % (((hnew or "").strip()[:7]) or "?", ", ".join(conflicts), stash_sha[:12]))
            return True, out[-500:]
    # 直连拉取失败: 镜像 fetch 当前分支 + 本地快进合并
    brc, branch = _run_git(dsh_dir, ["rev-parse", "--abbrev-ref", "HEAD"], 15)
    if brc == 0 and branch and branch != "HEAD":
        orc, origin = _run_git(dsh_dir, ["remote", "get-url", "origin"], 15)
        last_mirror_err = ""
        for candidate in _mirror_urls(origin if orc == 0 else ""):
            mrc, mout = _run_git(dsh_dir,
                                 ["-c", "http.version=HTTP/1.1", "fetch", "--no-tags", candidate, branch], 120)
            if mrc == 0:
                mrc2, head = _run_git(dsh_dir, ["rev-parse", "FETCH_HEAD"], 15)
                if mrc2 == 0 and re.fullmatch(r"[0-9a-f]{40}", head):
                    mmrc, mmerge = _run_git(dsh_dir, ["merge", "--ff-only", head], 120)
                    if mmrc > 0 and _local_changes_blocked(mmerge) and not stashed:
                        # 镜像合并也被本地未提交改动挡(2026-12-09 第二起事故): 直连不通时
                        # 首拉报的是网络错而非本地改动错, 上面的 stash 闸不触发, 这里脏树
                        # 直接 merge 必被挡, 还误报"可能有本地提交/历史分叉"。与直连同闸:
                        # stash → merge → pop(stashed=True 说明工作区已干净, 不会再被挡,
                        # 合并结果按原路处理; stash 本身失败则落到下方如实归因)。
                        # 是否真产生条目按 refs/stash 位移判定(与直连闸同形, 不解析文案)。
                        sha_before = _stash_head(dsh_dir)
                        rc2, out2 = _run_git(dsh_dir, ["stash", "push", "-u", "-m", "LlamaDSH auto-stash before update"], 60)
                        if rc2 == 0:
                            sha_after = _stash_head(dsh_dir)
                            if sha_after and sha_after != sha_before:
                                stash_sha = sha_after
                                stashed = True
                                log("[更新] 检测到本地未提交改动,已自动 stash(更新完成后自动恢复)")
                            mmrc, mmerge = _run_git(dsh_dir, ["merge", "--ff-only", head], 120)
                    if mmrc == 0:
                        if stashed:
                            conflicts = _stash_pop_safe(dsh_dir, stash_sha, log)
                            if conflicts:
                                return False, ("源码已经镜像更新到 %s,但本地改动与上游改动冲突,无法自动恢复(冲突文件: %s)。"
                                               "改动完整保留在 stash %s,冲突文件已还原为上游版本(工作区可构建)。"
                                               "请处理冲突后再重建(详情见日志)。"
                                               % (head[:8], ", ".join(conflicts), stash_sha[:12]))
                        log("[更新] 已通过镜像完成更新: %s" % candidate)
                        return True, "镜像更新成功(%s): %s" % (candidate, head[:8])
                    if stashed:
                        _stash_pop_safe(dsh_dir, stash_sha, log)  # 合并仍失败: 先还原工作区
                    why = ("本地未提交改动挡住快进合并(自动 stash 也失败, 改动仍在工作区)"
                           if _local_changes_blocked(mmerge) else
                           "可能有本地提交/历史分叉")
                    return False, "镜像已获取上游,但%s:\n" % why + mmerge[-800:]
                break
            last_mirror_err = mout
        if stashed:
            _stash_pop_safe(dsh_dir, stash_sha, log)  # 镜像全失败: 先还原工作区再报错
        return False, "直连与镜像拉取均失败:\n" + (out + "\n" + last_mirror_err)[-800:]
    if stashed:
        _stash_pop_safe(dsh_dir, stash_sha, log)
    return False, out[-500:]
