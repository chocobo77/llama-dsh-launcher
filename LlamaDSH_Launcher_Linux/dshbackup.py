# -*- coding: utf-8 -*-
"""DSH 插件环境完整备份/跨机恢复(Linux 复刻, 对应 Windows LlamaDSH_Launcher_CS/Services/DshBackupService.cs)。

为什么备份要带 node_modules 整树: 很多插件是 file: 本地包/社区发布, 换环境重新收集版本对不上,
所以恢复是**纯文件落位、离线、不跑 pnpm install**。pnpm 的机器特定元数据(.pnpm/ .modules.yaml 等)
内嵌绝对路径、运行时又不需要, 不进包。

- zip 内路径统一 `/`; manifest.json 逐文件 sha256, 恢复前整包校验, 任何问题都在落盘前拒绝。
- 恢复是叠加语义: 同名覆盖、目标机独有保留; 配置层按文件各自合并(见各 merge_* 函数)。
- 目录解析一律在调用时取 compat.profile_dir()/dsh_home()(DSH_HOME 可变, 也让自检能替换接缝)。
"""
import os
import re
import glob
import json
import time
import shutil
import hashlib
import zipfile
import datetime

import compat

FORMAT_ID = "llamadsh-dsh-plugin-backup"
FORMAT_VERSION = 1

# 不进备份的 pnpm 元数据(文件名, 忽略大小写)与目录名
_NM_EXCLUDED_FILES = {".modules.yaml", ".package-map.json", ".pnpm-workspace-state-v1.json"}
_NM_EXCLUDED_DIR = ".pnpm"
_EXCLUDED_NOTE = ["node_modules/.pnpm", ".modules.yaml", ".package-map.json", ".pnpm-workspace-state-v1.json",
                  "pnpm-lock.yaml", "运行数据(sessions/storages/redteam/task-board 等)", ".credentials.yaml"]

# 同一 profile 已有插件操作在跑时最多等多久。C# 是"等 5s 排队提示 + 最长 20 分钟"; 这边沿用
# compat 的"宁可拒绝不排队"口径, 短等之后回忙, 不让一条请求挂 20 分钟。
GATE_WAIT_SECONDS = 5.0

_MANIFEST = "manifest.json"
_RE_DRIVE = re.compile(r"(?<![A-Za-z])[A-Za-z]:[\\/]")
_RE_ABS_FILE_SPEC = re.compile(r'file:\s*"?(?:(?<![A-Za-z])[A-Za-z]:[\\/]|/)')


class BackupError(Exception):
    """备份/恢复被拒绝(包损坏、格式不符、路径穿越、非法 profile 名…)。对应 C# 的
    InvalidDataException/ArgumentException/FileNotFoundException 一族。"""


def _say(log, text):
    if log:
        try:
            log(text)
        except Exception:
            pass


def _decode(data):
    # utf-8-sig: Windows/node 写的文本可能带 BOM; 读不动的字节换成 U+FFFD 而不是让整个恢复中断
    # (C# 的 Encoding.UTF8.GetString 同样是替换而非抛错)
    return data.decode("utf-8-sig", errors="replace")


def _sha256(data):
    return hashlib.sha256(data).hexdigest()


def _write_atomic(path, text):
    compat.write_file_atomic(path, text)


def _write_bytes(path, data):
    tmp = path + ".tmp"
    with open(tmp, "wb") as f:
        f.write(data)
    os.replace(tmp, path)


# ============================== 对外 API ==============================

def backup_environment(profile, zip_path, log=None, dsh_dir=""):
    """备份 profile 的插件环境到 zip(对应 CS `Backup`)。只读磁盘, 允许 DSH 运行中执行。

    profile/package.json 改写成可移植形态后入包(rewrite_deps_for_portability), 其余配置原样;
    node_modules 整树但排除 pnpm 元数据与符号链接。dsh_dir 只用来记 manifest 的 dshHead(可为空)。
    返回 (ok, 摘要消息)。
    """
    try:
        return True, backup_environment_raw(profile, zip_path, log=log, dsh_dir=dsh_dir)
    except Exception as ex:  # 给 UI 的是一句话而不是栈
        return False, _err_text(ex)


def restore_environment(profile, zip_path, log=None, dsh_dir=""):
    """从备份 zip 恢复(对应 CS `Restore`)。调用方必须先确认 DSH 已停止(要写 node_modules)。

    与 compat 的插件写操作共用 profile 锁(begin_profile_op/end_profile_op)。先整包读入并校验,
    任何拒绝条件(缺 manifest/格式不符/版本过新/路径穿越/sha256 不符/未登记条目/未知前缀/
    非法 profile 名)都在落盘前抛出, 目标目录零改动; 然后叠加落位, 最后跑 compat.audit 验收,
    结果计数进返回消息。返回 (ok, 消息)。
    """
    try:
        prof = _validate_profile_name(profile)
        compat.profile_dir(prof)
    except Exception as ex:
        return False, _err_text(ex)
    if not compat.begin_profile_op(prof, "插件环境恢复"):
        # 非阻塞拿锁失败: 短等(与 C# 的 5s 一档对齐), 仍被占就回忙
        if not _wait_gate(prof, GATE_WAIT_SECONDS):
            return False, compat._BUSY_MSG
    try:
        return True, _restore_core(prof, zip_path, log=log, dsh_dir=dsh_dir)
    except Exception as ex:
        return False, _err_text(ex)
    finally:
        # 只有 begin 成功才走到这里(失败分支已 return), 不会给 end_profile_op 记一笔失衡
        compat.end_profile_op(prof)


def inspect_archive(zip_path):
    """只读摘要(供 UI 确认框)。只解 manifest.json, 不读其余条目。

    返回 dict: 成功时 ok=True 并带 format/version/created/source_platform/profile/dsh_head/
    file_count/total_bytes/excluded; 失败时 ok=False + error。
    """
    info = {"ok": False, "format": "", "version": None, "created": "", "source_platform": "",
            "profile": "", "dsh_head": "", "file_count": 0, "total_bytes": 0, "excluded": [],
            "error": ""}
    try:
        if not os.path.isfile(zip_path):
            raise BackupError("备份包不存在: " + zip_path)
        with zipfile.ZipFile(zip_path, "r") as zf:
            try:
                data = zf.read(_MANIFEST)
            except KeyError:
                raise BackupError("备份包缺 manifest.json——不是启动器产出的插件备份")
        files, mprofile = _parse_manifest(data)
        doc = json.loads(data.decode("utf-8-sig"))
        info.update({
            "ok": True,
            "format": FORMAT_ID,
            "version": doc.get("version"),
            "created": str(doc.get("created") or ""),
            "source_platform": str(doc.get("sourcePlatform") or ""),
            "profile": mprofile or "",
            "dsh_head": str(doc.get("dshHead") or ""),
            "file_count": len(files),
            "total_bytes": sum(max(0, int(b)) for _, b in files.values()),
            "excluded": list(doc.get("excluded") or []) if isinstance(doc.get("excluded"), list) else [],
        })
    except Exception as ex:
        info["error"] = _err_text(ex)
    return info


def backup_environment_raw(profile, zip_path, log=None, dsh_dir=""):
    """CS `Backup` 的主体, 失败直接抛异常(供已想做异常处理的调用方/自检使用)。"""
    prof = _validate_profile_name(profile)
    home = compat.dsh_home()
    pdir = compat.profile_dir(prof)
    if not os.path.isdir(pdir):
        raise BackupError("profile 目录不存在: " + pdir)
    _say(log, "[插件备份] profile=%s  home=%s" % (prof, home))

    # ---- 配置层(改写为可移植形态后入包) ----
    pj_path = os.path.join(pdir, "package.json")
    if not os.path.isfile(pj_path):
        raise BackupError("profile 缺 package.json（不是合法 profile）: " + pj_path)
    with open(pj_path, "rb") as f:
        pj_raw = f.read().decode("utf-8-sig", errors="replace")
    pj_portable = rewrite_deps_for_portability(pj_raw)
    rewritten = len(_RE_ABS_FILE_SPEC.findall(pj_raw))
    if rewritten > 0:
        _say(log, "[插件备份] package.json: %d 个绝对 file: 依赖已改写为相对 packages/ 形态（跨机可移植）"
            % rewritten)

    ws_text = _read_if_exists(os.path.join(pdir, "pnpm-workspace.yaml"))
    ws_portable = None if ws_text is None else strip_workspace_for_portability(ws_text, log)

    entries = []  # (zip 路径, bytes)

    def add_text(zpath, text):
        entries.append((zpath, text.encode("utf-8")))

    def add_file_if_exists(zpath, src):
        if os.path.isfile(src):
            with open(src, "rb") as f:
                entries.append((zpath, f.read()))

    add_text("profile/package.json", pj_portable)
    add_file_if_exists("profile/cordis.patch.yml", os.path.join(pdir, "cordis.patch.yml"))
    if ws_portable is not None:
        add_text("profile/pnpm-workspace.yaml", ws_portable)
    add_file_if_exists("profile/compatibility.json", os.path.join(pdir, "compatibility.json"))
    add_file_if_exists("profile/.dsh-market/state.json", os.path.join(pdir, ".dsh-market", "state.json"))
    add_file_if_exists("profile/.npmrc", os.path.join(pdir, ".npmrc"))
    add_file_if_exists("profile/.env", os.path.join(pdir, ".env"))
    add_file_if_exists("profile/config.toml", os.path.join(pdir, "config.toml"))
    add_file_if_exists("pinned_plugins.json", os.path.join(home, "pinned_plugins.json"))

    # ---- file: 依赖引用的 tgz(文件名取自改写后的 package.json) ----
    tgz_names = collect_referenced_tgz(pj_portable)
    for name in tgz_names:
        src = os.path.join(home, "packages", name)
        if os.path.isfile(src):
            with open(src, "rb") as f:
                entries.append(("packages/" + name, f.read()))
        else:
            _say(log, "[插件备份] [警告] 依赖引用的本地包缺失: " + src)
    _say(log, "[插件备份] 配置层 %d 个文件 + 引用本地包 %d 个" % (len(entries), len(tgz_names)))

    # ---- node_modules 整树(排除 pnpm 元数据) ----
    nm_dir = os.path.join(pdir, "node_modules")
    nm_files = 0
    nm_bytes = 0
    if os.path.isdir(nm_dir):
        nm_files, nm_bytes = _collect_node_modules(nm_dir, entries, log)
    else:
        _say(log, "[插件备份] [警告] profile 没有 node_modules（插件未安装）——只备份配置层")

    # ---- advisory: 配置文件里的机器特定路径 ----
    for text in (pj_portable, ws_portable, _read_if_exists(os.path.join(pdir, "cordis.patch.yml"))):
        if text is not None:
            _advisory_scan(text, log)

    # ---- manifest(逐文件 sha256) ----
    manifest = {
        "format": FORMAT_ID,
        "version": FORMAT_VERSION,
        "created": datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
        "sourcePlatform": "Unix",  # C# 记 Environment.OSVersion.Platform; Linux 侧固定为 Unix
        "profile": prof,
        "dshHead": _git_head(dsh_dir),
        "files": [{"path": p, "sha256": _sha256(d), "bytes": len(d)} for p, d in entries],
        "excluded": list(_EXCLUDED_NOTE),
    }
    entries.append((_MANIFEST, json.dumps(manifest, ensure_ascii=False, indent=2).encode("utf-8")))

    # ---- 写 zip(先写 .tmp 再原子换名, 中断不留半个包) ----
    zip_path = os.path.abspath(zip_path)
    out_dir = os.path.dirname(zip_path)
    if out_dir:
        os.makedirs(out_dir, exist_ok=True)
    _say(log, "[插件备份] 共 %d 个条目（node_modules %d 个文件 / %dMB 原始），写入 %s …"
        % (len(entries), nm_files, nm_bytes // 1024 // 1024, zip_path))
    tmp = zip_path + ".tmp"
    try:
        with zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED) as zf:
            for zpath, data in entries:
                zf.writestr(zpath, data)
        os.replace(tmp, zip_path)
    except Exception:
        try:
            os.remove(tmp)
        except OSError:
            pass
        raise
    zip_bytes = os.path.getsize(zip_path)
    msg = ("插件环境备份完成: %d 个条目（插件文件 %d 个），zip %dMB → %s"
           % (len(entries), nm_files, zip_bytes // 1024 // 1024, zip_path))
    _say(log, "[插件备份] " + msg)
    return msg


def _restore_core(prof, zip_path, log=None, dsh_dir=""):
    """CS `RestoreCore`: 两遍——先全量读入校验(任何问题落盘前抛出), 再叠加落位。"""
    home = compat.dsh_home()
    pdir = compat.profile_dir(prof)
    _say(log, "[插件恢复] profile=%s  home=%s  包=%s" % (prof, home, zip_path))
    if not os.path.isfile(zip_path):
        raise BackupError("备份包不存在: " + zip_path)
    stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S") + \
        ("%03d" % (datetime.datetime.now().microsecond // 1000))

    # ---- 第一遍: 全量读入 + 校验 ----
    contents = {}
    manifest_files = None
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            for entry in zf.infolist():
                if entry.is_dir():
                    continue
                name = entry.filename
                _validate_entry_path(name)
                name = name.replace("\\", "/")  # zip 内路径统一 '/'
                data = zf.read(entry)  # zipfile 在此校验 CRC, 坏块抛 BadZipFile
                if name == _MANIFEST:
                    manifest_files, manifest_profile = _parse_manifest(data)
                    continue
                contents[name] = data
    except zipfile.BadZipFile as ex:
        raise BackupError("备份包不是合法 zip 或已损坏: %s" % ex)
    except RuntimeError as ex:  # 加密包等
        raise BackupError("备份包无法读取: %s" % ex)
    if manifest_files is None:
        raise BackupError("备份包缺 manifest.json——不是启动器产出的插件备份")
    if manifest_profile and manifest_profile != prof:
        _say(log, "[插件恢复] [提示] 备份来自 profile「%s」，恢复到「%s」（bundle 清单内的名字不变）"
            % (manifest_profile, prof))
    bad = 0
    unregistered = []
    for path, data in contents.items():
        expect = manifest_files.get(path)
        if expect is None:
            # 不是本服务产出的内容混进了包(或 manifest 被换过): sha 无从校验, 一律拒绝
            unregistered.append(path)
        elif _sha256(data) != expect[0] or len(data) != expect[1]:
            _say(log, "[插件恢复] [错误] 校验失败: " + path)
            bad += 1
    if bad > 0 or unregistered:
        why = ("sha256 校验失败 %d 条" % bad) if bad > 0 else ""
        if unregistered:
            why += ("；" if why else "") + "manifest 未登记条目 %d 条（如 %s）" % (
                len(unregistered), ", ".join(unregistered[:3]))
        raise BackupError("备份包校验不通过——" + why + "。文件损坏或不是启动器产出的备份，拒绝恢复")
    _say(log, "[插件恢复] 完整性校验通过: %d 个条目" % len(contents))

    # ---- 落盘前把每个条目的去向算清: 未知前缀/被目录占位都在这里拒绝, 目标零改动 ----
    plan = []  # (zip 路径, 数据, kind, rel, dest)
    for path, data in contents.items():
        kind, rel = _classify_entry(path)
        if kind == "profile":
            dest = _safe_join(pdir, rel)
        elif kind == "packages":
            dest = _safe_join(os.path.join(home, "packages"), rel)
        elif kind == "pinned":
            dest = os.path.join(home, "pinned_plugins.json")
        else:
            dest = _safe_join(os.path.join(pdir, "node_modules"), rel)
        if os.path.exists(dest) and not os.path.isfile(dest):
            raise BackupError("目标位置被目录占用，拒绝恢复: " + dest)
        plan.append((path, data, kind, rel, dest))
    if plan:
        os.makedirs(pdir, exist_ok=True)

    # ---- 第二遍: 落盘(叠加: 重复就覆盖, 目标机独有保留) ----
    cfg_files = tgz_files = nm_files = 0
    for path, data, kind, rel, dest in plan:
        if kind == "profile":
            if rel == "package.json":
                _merge_into_file(dest, data, stamp, lambda t, b: merge_package_json(t, b, log),
                                 "package.json 依赖/bundles 合并", log)
            elif rel == "cordis.patch.yml":
                _merge_into_file(dest, data, stamp, lambda t, b: merge_patch_text(t, b, log),
                                 "cordis.patch.yml 块级合并", log)
            elif rel == "pnpm-workspace.yaml":
                _merge_into_file(dest, data, stamp, lambda t, b: merge_workspace_text(t, b, log),
                                 "pnpm-workspace.yaml 补 allowBuilds", log)
            elif rel == ".dsh-market/state.json":
                _merge_into_file(dest, data, stamp, lambda t, b: merge_json_deep(t, b, "disabled", log),
                                 "market state 深合并", log)
            elif rel == "compatibility.json":
                _merge_into_file(dest, data, stamp, lambda t, b: merge_json_deep(t, b, None, log),
                                 "compatibility.json 深合并", log)
            else:
                _write_with_backup(dest, data, stamp, log)
            cfg_files += 1
        elif kind == "packages":
            os.makedirs(os.path.dirname(dest), exist_ok=True)
            _write_bytes(dest, data)
            tgz_files += 1
        elif kind == "pinned":
            _write_with_backup(dest, data, stamp, log)
            cfg_files += 1
        else:
            nm_files += 1  # node_modules 放在配置层之后统一叠加

    # node_modules: 覆盖式叠加——同名文件以备份为准(覆盖前逐文件留底), 目标机多出的插件目录原样保留
    nm_dir = os.path.join(pdir, "node_modules")
    if nm_files > 0:
        for old in glob.glob(os.path.join(pdir, "node_modules.bak-dshrestore-*")):
            _say(log, "[插件恢复] 清理上一次恢复保留的旧目录: " + os.path.basename(old))
            shutil.rmtree(old, ignore_errors=True)
        os.makedirs(nm_dir, exist_ok=True)
        overwritten = 0
        bak_dir = None
        for path, data, kind, rel, dest in plan:
            if kind != "nm":
                continue
            if os.path.isfile(dest):
                if bak_dir is None:
                    bak_dir = nm_dir + ".bak-dshrestore-" + stamp
                    os.makedirs(bak_dir)
                bak_file = _safe_join(bak_dir, rel)
                os.makedirs(os.path.dirname(bak_file), exist_ok=True)
                shutil.copy2(dest, bak_file)
                overwritten += 1
        for path, data, kind, rel, dest in plan:
            if kind != "nm":
                continue
            os.makedirs(os.path.dirname(dest), exist_ok=True)
            _write_bytes(dest, data)
        _say(log, "[插件恢复] node_modules 叠加完成: 共 %d 个文件（覆盖 %d 个，原文件已留底 %s；目标机独有插件原样保留）"
            % (nm_files, overwritten, "无冲突" if bak_dir is None else os.path.basename(bak_dir)))
        _say(log, "[插件恢复] [提示] 同名插件以备份版本为准；若目标机旧版本在包目录里残留多余文件导致异常，"
                  "删除该插件目录后重新恢复或跑一次插件修复即可。")

    # 兜底再改写一次绝对 file: 依赖——只改指向 <home>/packages 的(与相对形态等价),
    # 目标机自己指向别处的 file: 依赖不动(叠加语义下尤其要保住目标机已有环境)
    pj_path = os.path.join(pdir, "package.json")
    if os.path.isfile(pj_path):
        raw = _read_text(pj_path)
        new = rewrite_home_package_specs(raw, home)
        if new != raw:
            _say(log, "[插件恢复] package.json 指向 <home>/packages 的绝对 file: 依赖已改写为相对形态（跨机等价）")
            _write_atomic(pj_path, new)
    # 旧 lockfile 与重写后的 specifier 不匹配, 且备份本就不携带——目标机如有也删掉
    lock_path = os.path.join(pdir, "pnpm-lock.yaml")
    if os.path.isfile(lock_path):
        shutil.copy2(lock_path, "%s.bak-dshrestore-%s" % (lock_path, stamp))
        os.remove(lock_path)
        _say(log, "[插件恢复] 已移走目标机旧 pnpm-lock.yaml（与恢复后的依赖形态不匹配；.bak-dshrestore-* 留底）")

    _say(log, "[插件恢复] 落位完成: 配置 %d · 本地包 %d · 插件文件 %d" % (cfg_files, tgz_files, nm_files))
    _say(log, "[插件恢复] [提示] 恢复为纯文件落位（离线）。若个别插件含平台原生依赖，在新环境跑一次「插件管理」的安装/修复即可补齐。")

    # 权威验收: dump-config 逐 bundle 实际加载
    _say(log, "[插件恢复] 运行兼容检查验收（--dump-config 逐 bundle 加载）…")
    err, warn, repairable, audit_note = _audit_counts(prof, dsh_dir, log)
    _say(log, "[插件恢复] 验收: 错误 %d · 警告 %d · 可修复 %d" % (err, warn, repairable))
    msg = ("插件环境恢复完成: 配置 %d · 本地包 %d · 插件文件 %d（验收: 错误 %d · 警告 %d）"
           % (cfg_files, tgz_files, nm_files, err, warn))
    if audit_note:
        msg += "（%s）" % audit_note
    return msg


def _audit_counts(prof, dsh_dir, log):
    """跑 compat.audit 并折成 (错误, 警告, 可修复, 备注)。

    compat.audit 内部按 compat.profile_dir() 的**默认值**("web")取目录, 不收 profile 参数; 恢复到
    非默认 profile 时直接调会去验收别的 profile。所以在这一小段里临时把接缝指到本次 profile,
    用完还原(不动 compat.py 本身)。验收本身抛异常不该把已落位的恢复报成失败, 降级为备注。
    """
    real_pd = compat.profile_dir

    def _audit_log(text):
        _say(log, text)

    try:
        compat.profile_dir = lambda profile="web": real_pd(prof)
        rep = compat.audit(dsh_dir, _audit_log, include_dump=True) or {}
    except Exception as ex:
        return 0, 0, 0, "验收未运行: %s" % _err_text(ex)
    finally:
        compat.profile_dir = real_pd
    items = rep.get("items") or []
    return (sum(1 for i in items if i.get("level") == "error"),
            sum(1 for i in items if i.get("level") == "warn"),
            len(rep.get("fixables") or []), "")


def _wait_gate(prof, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        time.sleep(0.2)
        if compat.begin_profile_op(prof, "插件环境恢复"):
            return True
    return False


def _err_text(ex):
    text = str(ex)
    return text if text else type(ex).__name__


# ============================== 备份辅助 ==============================

def _collect_node_modules(nm_dir, entries, log):
    """遍历 node_modules 入包, 返回 (文件数, 原始字节数)。

    不跟随符号链接(对应 C# 不跟 reparse point): pnpm isolated 布局的顶层链接与 file:/link: 依赖
    指向的外部源码树一旦展开, 备份会膨胀数 GB 甚至成环; 链接布局下被跳过的包恢复后由 pnpm 补链,
    宁可缺不可爆。路径中任一段是 .pnpm、或文件名在排除表里的跳过(忽略大小写)。
    """
    nm_files = 0
    nm_bytes = 0
    skipped_links = 0

    def on_error(err):
        _say(log, "[插件备份] [警告] node_modules 下有目录读不动，已跳过: %s" % (getattr(err, "filename", err)))

    for root, dirs, files in os.walk(nm_dir, followlinks=False, onerror=on_error):
        keep = []
        for d in sorted(dirs):
            full = os.path.join(root, d)
            if d.lower() == _NM_EXCLUDED_DIR:
                continue
            if os.path.islink(full):
                skipped_links += 1
                continue
            keep.append(d)
        dirs[:] = keep
        for fn in sorted(files):
            if fn.lower() in _NM_EXCLUDED_FILES:
                continue
            full = os.path.join(root, fn)
            if os.path.islink(full):
                skipped_links += 1
                continue
            try:
                with open(full, "rb") as f:
                    data = f.read()
            except OSError as ex:
                _say(log, "[插件备份] [警告] 文件读不动，已跳过: %s（%s）" % (full, ex))
                continue
            rel = os.path.relpath(full, nm_dir).replace(os.sep, "/")
            entries.append(("nm/" + rel, data))
            nm_files += 1
            nm_bytes += len(data)
            if nm_files % 2000 == 0:
                _say(log, "[插件备份] node_modules 已收集 %d 个文件…" % nm_files)
    if skipped_links:
        _say(log, "[插件备份] 已跳过 %d 个符号链接（不跟随，恢复后由 pnpm 补链）" % skipped_links)
    return nm_files, nm_bytes


def _read_if_exists(path):
    if os.path.isfile(path):
        return _read_text(path)
    return None


def _read_text(path):
    with open(path, "rb") as f:
        return f.read().decode("utf-8-sig", errors="replace")


def _git_head(dsh_dir):
    """DSH 仓库当前提交(写进 manifest 供人核对), 读不到返回空串。只读 .git 文件不调 git。"""
    try:
        dsh_dir = (dsh_dir or "").strip().strip('"')
        if not dsh_dir:
            return ""
        gd = os.path.join(dsh_dir, ".git")
        if os.path.isfile(gd):  # worktree/子模块: "gitdir: <路径>"
            with open(gd, "r", encoding="utf-8", errors="replace") as f:
                m = re.match(r"gitdir:\s*(.+)", f.read().strip())
            if not m:
                return ""
            gd = m.group(1).strip()
            if not os.path.isabs(gd):
                gd = os.path.join(dsh_dir, gd)
        with open(os.path.join(gd, "HEAD"), "r", encoding="utf-8", errors="replace") as f:
            head = f.read().strip()
        m = re.match(r"ref:\s*(.+)", head)
        if not m:
            return head if re.fullmatch(r"[0-9a-f]{40}", head) else ""
        ref = m.group(1).strip()
        ref_file = os.path.join(gd, *ref.split("/"))
        if os.path.isfile(ref_file):
            with open(ref_file, "r", encoding="utf-8", errors="replace") as f:
                return f.read().strip()
        packed = os.path.join(gd, "packed-refs")
        if os.path.isfile(packed):
            with open(packed, "r", encoding="utf-8", errors="replace") as f:
                for line in f:
                    parts = line.split()
                    if len(parts) == 2 and parts[1] == ref:
                        return parts[0]
    except Exception:
        return ""
    return ""


def _advisory_scan(text, log):
    """CS `AdvisoryScan`: 配置文本里的机器特定路径只提示不改写(patch 的 !!js 运行时解析)。"""
    drive = len(_RE_DRIVE.findall(text))
    unix_users = len(re.findall(r"/Users/|/home/", text))
    if drive > 0 or unix_users > 0:
        _say(log, "[插件备份] [提示] 配置中含 %d 处机器特定路径（盘符//Users//home）——跨机恢复时如该插件行为异常优先排查这里"
            % (drive + unix_users))


# ============================== 改写与校验 ==============================

def _validate_profile_name(profile):
    """CS `ValidateProfileName`: 空名落到默认 profile "web"; 拒绝分隔符/.. 与 node_modules。
    更严的一层(保留字、控制字符、点开头)由 compat.profile_dir 自己的校验兜住。"""
    name = ("" if profile is None else str(profile)).strip()
    if not name:
        name = "web"
    if "/" in name or "\\" in name or ".." in name or name.lower() == "node_modules":
        raise BackupError("非法 profile 名: " + name)
    return name


def _validate_entry_path(full_name):
    """CS `ValidateEntryPath`(zip-slip): 禁绝对路径/盘符/.. 越界。Windows 写的包也按同一口径查,
    所以盘符形态与反斜杠开头一并拒绝。"""
    p = full_name.replace("\\", "/")
    if full_name.startswith(("\\", "/")) or os.path.isabs(full_name) or p.startswith("/") \
            or ".." in p or re.match(r"^[A-Za-z]:", p):
        raise BackupError("备份包含非法条目路径（疑似路径穿越）: " + full_name)


def _safe_join(root, rel):
    """CS `SafeJoin`: 把条目相对路径拼到根下, 落点必须在根内(词法 + 真实路径双保险)。"""
    dest = os.path.join(root, *rel.split("/"))
    real_root = os.path.realpath(root)
    real_dest = os.path.realpath(dest)
    if real_dest != real_root and not real_dest.startswith(real_root.rstrip(os.sep) + os.sep):
        raise BackupError("条目越界: " + rel)
    return dest


def _classify_entry(path):
    if path.startswith("profile/"):
        return "profile", path[len("profile/"):]
    if path.startswith("packages/"):
        return "packages", path[len("packages/"):]
    if path == "pinned_plugins.json":
        return "pinned", path
    if path.startswith("nm/"):
        return "nm", path[len("nm/"):]
    raise BackupError("备份包含未知条目前缀: " + path)


def _file_name(path):
    """对应 C# 的 Path.GetFileName(把 / 归一成分隔符后取尾段): 两种分隔符都认, 尾段为空返回 ''。"""
    return path.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1]


def rewrite_deps_for_portability(package_json_text):
    """CS `RewriteDepsForPortability`: dependencies 里的绝对 file:(盘符或 / 开头)改写成
    `file:../../packages/<文件名>`(相对 profile, 双端一致)。已是相对的 file: 与 registry spec 不动;
    解析不动就原样返回(恢复后 advisory 会提示)。只有真改了才重新序列化(缩进 2)。"""
    try:
        root = json.loads(package_json_text)
        deps = root.get("dependencies") if isinstance(root, dict) else None
        if not isinstance(deps, dict):
            return package_json_text
        changed = False
        for key, val in list(deps.items()):
            if not isinstance(val, str) or not val[:5].lower() == "file:":
                continue
            path = val[5:].strip()
            if not (re.match(r"^[A-Za-z]:[\\/]", path) or path.startswith("/")):
                continue
            if re.fullmatch(r"[A-Za-z]:", path):  # 只有盘符没有文件名
                continue
            file_name = _file_name(path)
            if not file_name or file_name in (".", ".."):
                continue
            deps[key] = "file:../../packages/" + file_name
            changed = True
        if not changed:
            return package_json_text
        return json.dumps(root, indent=2, ensure_ascii=False)
    except Exception:
        return package_json_text


def strip_workspace_for_portability(text, log=None):
    """CS `StripWorkspaceForPortability`: pnpm-workspace.yaml 去机器化——剥 storeDir 行与含盘符
    绝对路径的行(allowBuilds 的过期机器键), 其余原样。行尾统一成 \\n。"""
    kept = []
    for raw in text.replace("\r\n", "\n").split("\n"):
        if re.match(r"^\s*storeDir\s*:", raw):
            _say(log, "[插件备份] pnpm-workspace.yaml: 剥离 storeDir（机器特定，恢复机用默认 store）")
            continue
        if _RE_DRIVE.search(raw):
            _say(log, "[插件备份] pnpm-workspace.yaml: 剥离含机器绝对路径的行: " + raw.strip())
            continue
        kept.append(raw)
    return "\n".join(kept)


def collect_referenced_tgz(package_json_text):
    """CS `CollectReferencedTgz`: 从(可移植化后的)package.json 收集 file: 依赖引用的文件名, 去重保序。"""
    names = []
    try:
        deps = json.loads(package_json_text).get("dependencies")
        if isinstance(deps, dict):
            for spec in deps.values():
                if isinstance(spec, str) and spec[:5].lower() == "file:":
                    file_name = _file_name(spec[5:])
                    if file_name and file_name not in names:
                        names.append(file_name)
    except Exception:
        pass
    return names


def rewrite_home_package_specs(package_json_text, home):
    """CS `RewriteHomePackageSpecs`: 只把指向 <home>/packages 的绝对 file: 依赖改写为相对形态
    (同一台机器上两种写法等价, 跨机也安全); 目标机指向别处的 file: 依赖一字不动。"""
    try:
        root = json.loads(package_json_text)
        deps = root.get("dependencies") if isinstance(root, dict) else None
        if not isinstance(deps, dict):
            return package_json_text
        home_pkgs = os.path.join(os.path.normpath(os.path.abspath(home)), "packages") + os.sep
        changed = False
        for key, val in list(deps.items()):
            if not isinstance(val, str) or val[:5].lower() != "file:":
                continue
            path = val[5:].strip()
            if not (re.match(r"^[A-Za-z]:[\\/]", path) or path.startswith("/")):
                continue
            full = os.path.normpath(os.path.abspath(path))
            if not full.startswith(home_pkgs):
                continue
            file_name = _file_name(full)
            if not file_name or file_name in (".", ".."):
                continue
            deps[key] = "file:../../packages/" + file_name
            changed = True
        return json.dumps(root, indent=2, ensure_ascii=False) if changed else package_json_text
    except Exception:
        return package_json_text


def _parse_manifest(data):
    """CS `ParseManifest`: 校验 format 与 version(过新即拒), 返回 ({path: (sha256, bytes)}, profile)。"""
    try:
        root = json.loads(data.decode("utf-8-sig"))
    except Exception:
        raise BackupError("manifest.json 解析失败——不是启动器产出的插件备份")
    if not isinstance(root, dict):
        raise BackupError("manifest.json 顶层不是对象——不是启动器产出的插件备份")
    fmt = root.get("format")
    if fmt != FORMAT_ID:
        raise BackupError("manifest format 不匹配: %s（期望 %s）" % (fmt, FORMAT_ID))
    version = root.get("version")
    if "version" in root:
        # C# 的 GetInt32 对非整数(含 null)会直接抛: 这里同样把"版本号写得不像个数"当成不符
        if isinstance(version, bool) or not isinstance(version, int):
            raise BackupError("manifest version 非法: %r（期望整数 ≤ %d）" % (version, FORMAT_VERSION))
        if version > FORMAT_VERSION:
            raise BackupError("备份格式版本过新（%d > %d），请升级启动器" % (version, FORMAT_VERSION))
    profile = root.get("profile")
    profile = profile if isinstance(profile, str) else None
    files = {}
    arr = root.get("files")
    if isinstance(arr, list):
        for item in arr:
            if not isinstance(item, dict):
                continue
            path, sha = item.get("path"), item.get("sha256")
            bytes_ = item.get("bytes")
            if isinstance(path, str) and path and isinstance(sha, str) and sha:
                files[path] = (sha, bytes_ if isinstance(bytes_, int)
                               and not isinstance(bytes_, bool) else -1)
    return files, profile


# ============================== 叠加合并 ==============================

def _write_with_backup(dest, data, stamp, log):
    """CS `WriteWithBackup`: 目标已有则先留底 .bak-dshrestore-<时间戳> 再整文件覆盖。"""
    d = os.path.dirname(dest)
    if d:
        os.makedirs(d, exist_ok=True)
    if os.path.isfile(dest):
        shutil.copy2(dest, "%s.bak-dshrestore-%s" % (dest, stamp))
        _say(log, "[插件恢复] 已留底: %s.bak-dshrestore-%s" % (os.path.basename(dest), stamp))
    _write_bytes(dest, data)


def _merge_into_file(dest, backup_data, stamp, merge, what, log):
    """CS `MergeIntoFile`: 目标不存在直接写备份内容; 存在则 merged=merge(目标, 备份), 有变化才
    留底并原子覆盖, 没变化跳过(不动原文件)。"""
    if not os.path.isfile(dest):
        d = os.path.dirname(dest)
        if d:
            os.makedirs(d, exist_ok=True)
        _write_bytes(dest, backup_data)
        _say(log, "[插件恢复] " + what + ": 目标原本不存在，直接写入")
        return
    target = _read_text(dest)
    merged = merge(target, _decode(backup_data))
    if merged == target:
        _say(log, "[插件恢复] " + what + ": 目标已包含备份内容，跳过")
        return
    shutil.copy2(dest, "%s.bak-dshrestore-%s" % (dest, stamp))
    _say(log, "[插件恢复] %s（原文件留底 %s.bak-dshrestore-%s）" % (what, os.path.basename(dest), stamp))
    _write_atomic(dest, merged)


def _json_same(a, b):
    """严格相等: bool/int/float 互不相等(1 不等于 1.0/true), 对象不看键序。对应 C# JsonNode.DeepEquals。"""
    if isinstance(a, bool) or isinstance(b, bool):
        return isinstance(a, bool) and isinstance(b, bool) and a == b
    if isinstance(a, (int, float)) or isinstance(b, (int, float)):
        return type(a) is type(b) and a == b
    if isinstance(a, dict) and isinstance(b, dict):
        return set(a) == set(b) and all(_json_same(a[k], b[k]) for k in a)
    if isinstance(a, list) and isinstance(b, list):
        return len(a) == len(b) and all(_json_same(x, y) for x, y in zip(a, b))
    if type(a) is not type(b):
        return False
    return a == b


def merge_package_json(target_raw, backup_raw, log=None):
    """CS `MergePackageJson`: dependencies 按键覆盖(备份胜出、目标机独有保留); dsh.profile.bundles
    取并集(目标顺序在前、备份独有追加)。任一侧解析失败回退为整文件覆盖(返回备份原文)。"""
    try:
        t = json.loads(target_raw)
        b = json.loads(backup_raw)
        if not isinstance(t, dict) or not isinstance(b, dict):
            return backup_raw
        added = overridden = 0
        b_deps = b.get("dependencies")
        if isinstance(b_deps, dict):
            t_deps = t.get("dependencies")
            if not isinstance(t_deps, dict):
                t_deps = {}
            for key, bval in b_deps.items():
                if key in t_deps:
                    if not _json_same(t_deps[key], bval):
                        t_deps[key] = bval
                        overridden += 1
                else:
                    t_deps[key] = bval
                    added += 1
            t["dependencies"] = t_deps
        bundles_added = 0
        b_dsh = b.get("dsh")
        b_prof = b_dsh.get("profile") if isinstance(b_dsh, dict) else None
        b_bundles = b_prof.get("bundles") if isinstance(b_prof, dict) else None
        if isinstance(b_bundles, list):
            t_dsh = t.get("dsh")
            if not isinstance(t_dsh, dict):
                t_dsh = {}
            t_prof = t_dsh.get("profile")
            if not isinstance(t_prof, dict):
                t_prof = {}
            t_bundles = t_prof.get("bundles")
            if not isinstance(t_bundles, list):
                t_bundles = []
            existing = []
            for n in t_bundles:
                if n is None:
                    continue
                if not isinstance(n, str):
                    raise TypeError("bundle 不是字符串")
                if n not in existing:
                    existing.append(n)
            for bn in b_bundles:
                if bn is None:
                    continue
                if not isinstance(bn, str):
                    raise TypeError("bundle 不是字符串")
                if bn not in existing:
                    existing.append(bn)
                    t_bundles.append(bn)
                    bundles_added += 1
            t_prof["bundles"] = t_bundles
            t_dsh["profile"] = t_prof
            t["dsh"] = t_dsh
        _say(log, "[插件恢复] package.json 合并: 新增依赖 %d · 覆盖同名 %d · bundles 追加 %d（目标机独有依赖/插件保留）"
            % (added, overridden, bundles_added))
        return json.dumps(t, indent=2, ensure_ascii=False)
    except Exception:
        return backup_raw


class _PatchBlock(object):
    __slots__ = ("lines", "top_key", "label", "is_insert", "ids")

    def __init__(self):
        self.lines = []
        self.top_key = None    # ("id", 名) 或 ("path", 名); 首行既无 id 也无 path 时为 None
        self.label = ""
        self.is_insert = False
        self.ids = []


_RE_TOP_START = re.compile(r"^-\s")
_RE_TOP_ID = re.compile(r"^-\s*id:\s*(.+?)\s*$")
_RE_TOP_PATH = re.compile(r"^-\s*path:\s*(.+?)\s*$")
_RE_TOP_INSERT = re.compile(r"^-\s*insert\s*:")
_RE_ANY_ID = re.compile(r"^\s*-\s*id:\s*(.+?)\s*$")


def split_patch_blocks(text):
    """CS `SplitPatchBlocks`: 把 cordis.patch.yml 切成顶层块(行首 `- ` 起到下一个顶层块止)。

    真实形态是**顶层 YAML 数组、每项一个条目**(compat._walk_patch_entries 按条目层的 id 或 path
    认条目), 所以块的身份证取首行的 id, 没有 id 再取 path; `insert:` 块记内层全部 id。首个顶层块
    之前的注释/空行作为 header 原样保留。纯行级切分, 不经 YAML 往返——非合并部分的字节不动。
    """
    lines = text.replace("\r\n", "\n").split("\n")
    while lines and not lines[-1].strip():
        lines.pop()
    blocks = []
    header = []
    i = 0
    while i < len(lines) and not _RE_TOP_START.match(lines[i]):
        header.append(lines[i])
        i += 1
    while i < len(lines):
        blk = _PatchBlock()
        m_id = _RE_TOP_ID.match(lines[i])
        m_path = None if m_id else _RE_TOP_PATH.match(lines[i])
        if m_id:
            blk.top_key = ("id", m_id.group(1).strip().strip("'\""))
            blk.ids.append(blk.top_key[1])
        elif m_path:
            blk.top_key = ("path", m_path.group(1).strip().strip("'\""))
        blk.label = blk.top_key[1] if blk.top_key else ""
        if _RE_TOP_INSERT.match(lines[i]):
            blk.is_insert = True
        while True:
            m = _RE_ANY_ID.match(lines[i])
            if m:
                inner = m.group(1).strip().strip("'\"")
                if inner not in blk.ids:
                    blk.ids.append(inner)
            blk.lines.append(lines[i])
            i += 1
            if i >= len(lines) or _RE_TOP_START.match(lines[i]):
                break
        while blk.lines and not blk.lines[-1].strip():
            blk.lines.pop()
        blocks.append(blk)
    return header, blocks


def merge_patch_text(target_raw, backup_raw, log=None):
    """CS `MergePatchText`: 块级合并(叠加、重复就覆盖)。目标机块保留; 备份的顶层条目与目标同
    id/path → 整块替换(备份胜出, 块内容完全相同时不记替换, 免得只为空行排版重写文件); 备份
    insert 块的内层 id 已在目标出现 → 跳过(避免重复插行); 全新块追加到文件尾。块间以一个空行
    分隔, 目标机的换行风格(LF/CRLF)保留; 没有任何变化返回原文。"""
    crlf = "\r\n" in target_raw
    header, t_blocks = split_patch_blocks(target_raw)
    b_blocks = split_patch_blocks(backup_raw)[1]
    top_index = {}
    all_ids = set()
    for i, blk in enumerate(t_blocks):
        if blk.top_key is not None and blk.top_key not in top_index:
            top_index[blk.top_key] = i
        all_ids.update(blk.ids)
    replaced = skipped = appended = 0
    for blk in b_blocks:
        if blk.top_key is not None and blk.top_key in top_index:
            idx = top_index[blk.top_key]
            if t_blocks[idx].lines == blk.lines:
                continue
            t_blocks[idx] = blk
            replaced += 1
            _say(log, "[插件恢复] patch.yml: 同名条目以备份覆盖: " + blk.label)
            continue
        if any(x in all_ids for x in blk.ids):
            skipped += 1
            _say(log, "[插件恢复] patch.yml: 备份条目的 id 已存在于目标，跳过: " + ",".join(blk.ids))
            continue
        t_blocks.append(blk)
        all_ids.update(blk.ids)
        appended += 1
        _say(log, "[插件恢复] patch.yml: 追加新条目: " + (blk.label or ",".join(blk.ids)))
    if replaced == 0 and skipped == 0 and appended == 0:
        return target_raw
    joined = list(header)
    for i, blk in enumerate(t_blocks):
        joined.extend(blk.lines)
        if i < len(t_blocks) - 1:
            joined.append("")
    nl = "\r\n" if crlf else "\n"
    return nl.join(joined) + nl


def merge_workspace_text(target_raw, backup_raw, log=None):
    """CS `MergeWorkspaceText`: pnpm-workspace.yaml 合并——目标机文件整体保留(storeDir 等是它
    自己的机器事实), 只把备份 allowBuilds 的子项里目标没有的插进目标的 allowBuilds 段(没有该段
    就在文件尾新建)。缺了构建脚本白名单, 装包时会反复询问。"""
    crlf = "\r\n" in target_raw
    t_lines = target_raw.replace("\r\n", "\n").split("\n")
    b_lines = backup_raw.replace("\r\n", "\n").split("\n")
    b_children = []
    in_allow = False
    for line in b_lines:
        if re.match(r"allowBuilds\s*:", line):
            in_allow = True
            continue
        if in_allow:
            if not line.strip() or line.startswith((" ", "\t")):
                if line.strip():
                    b_children.append(line.rstrip())
                continue
            in_allow = False
    if not b_children:
        return target_raw
    t_trim = {l.strip() for l in t_lines}
    missing = [c for c in b_children
               if c.strip() not in t_trim and c.strip().lstrip("- ").strip() not in t_trim]
    if not missing:
        return target_raw
    lst = list(t_lines)
    while lst and not lst[-1].strip():
        lst.pop()
    allow_idx = -1
    for i, l in enumerate(lst):
        if re.match(r"allowBuilds\s*:", l):
            allow_idx = i
            break
    nl = "\r\n" if crlf else "\n"
    if allow_idx >= 0:
        end = allow_idx + 1
        while end < len(lst) and (lst[end].startswith((" ", "\t")) or not lst[end].strip()):
            if not lst[end].strip() and end + 1 < len(lst) and not lst[end + 1].startswith((" ", "\t")):
                break
            end += 1
        lst[end:end] = missing
    else:
        lst.extend(["", "allowBuilds:"] + missing)
    _say(log, "[插件恢复] pnpm-workspace.yaml: 追加 %d 条 allowBuilds（目标机 storeDir 等自身配置保留）"
        % len(missing))
    return nl.join(lst) + nl


def merge_json_deep(target_raw, backup_raw, union_key=None, log=None):
    """CS `MergeJsonDeep`: JSON 深合并(叠加、重复就覆盖)——对象递归合并; union_key 指定的键
    (state.json 的 disabled 数组)在任意层级取并集(目标在前、备份独有追加); 其余标量/数组备份胜出。
    任一侧不是对象或解析失败, 回退为整文件覆盖。"""
    try:
        t = json.loads(target_raw)
        b = json.loads(backup_raw)
        if not isinstance(t, dict) or not isinstance(b, dict):
            return backup_raw
        _merge_node(t, b, union_key)
        return json.dumps(t, indent=2, ensure_ascii=False)
    except Exception:
        return backup_raw


def _merge_node(target, backup, union_key):
    for key, bv in backup.items():
        tv = target.get(key)
        if isinstance(tv, dict) and isinstance(bv, dict):
            _merge_node(tv, bv, union_key)
            continue
        if key == union_key and isinstance(tv, list) and isinstance(bv, list):
            seen = [json.dumps(n, sort_keys=True, ensure_ascii=False) for n in tv if n is not None]
            for item in bv:
                if item is None:
                    continue
                s = json.dumps(item, sort_keys=True, ensure_ascii=False)
                if s not in seen:
                    seen.append(s)
                    tv.append(item)
            continue
        target[key] = bv
