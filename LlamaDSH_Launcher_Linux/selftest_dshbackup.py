#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""dshbackup.py(插件环境备份/恢复, 复刻 C# DshBackupService)的独立行为自检。

跑法: python3 selftest_dshbackup.py   退出码 = 失败数。
临时目录里搭合成 DSH_HOME(profiles/<p>/package.json、cordis.patch.yml、.dsh-market/state.json、
pnpm-workspace.yaml、node_modules 含 .pnpm 与 .modules.yaml、packages/*.tgz、compatibility.json、
pinned_plugins.json), 走真实的 backup_environment / restore_environment / inspect_archive。
compat.profile_dir / dsh_home / audit 的替换在本文件自管, 结束前恢复。
"""
import os
import sys
import json
import glob
import hashlib
import shutil
import tempfile
import threading
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import compat
import dshbackup

PASS, FAILS = [], []


def check(name, cond, detail=""):
    if cond:
        PASS.append(name)
        print("PASS %s" % name)
    else:
        FAILS.append(name)
        print("FAIL %s%s" % (name, (": " + str(detail)[:400]) if detail else ""))


def sha(data):
    return hashlib.sha256(data).hexdigest()


def put(path, text_or_bytes):
    d = os.path.dirname(path)
    if d:
        os.makedirs(d, exist_ok=True)
    mode = "wb" if isinstance(text_or_bytes, bytes) else "w"
    with open(path, mode) as f:
        f.write(text_or_bytes)


def read(path):
    with open(path, "rb") as f:
        return f.read()


def tree(root):
    """目录快照: 相对路径 -> sha256(只列普通文件), 用来证明"被拒后目标零改动"。"""
    out = {}
    for r, _, files in os.walk(root):
        for fn in files:
            p = os.path.join(r, fn)
            if os.path.islink(p) or not os.path.isfile(p):
                continue  # 悬空链接只记名字, 读不了内容
            out[os.path.relpath(p, root)] = sha(read(p))
    return out


def zip_entries(zp):
    out = {}
    with zipfile.ZipFile(zp, "r") as zf:
        for n in zf.namelist():
            out[n] = zf.read(n)
    return out


def rewrite_zip(src, dst, change):
    """读 src 的全部条目, 交给 change(字典)改写后写成 dst。"""
    ents = zip_entries(src)
    ents = change(ents) or ents
    with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED) as zf:
        for n, d in ents.items():
            zf.writestr(n, d)


# ---------------------------------------------------------------- 合成环境
HOME = tempfile.mkdtemp(prefix="dshbk_home_")
REAL_PD, REAL_DH, REAL_AUDIT = compat.profile_dir, compat.dsh_home, compat.audit
compat.dsh_home = lambda: HOME
# profile_dir 不替换: 真实实现每次调用现取 dsh_home(), 只要 dsh_home 指向临时目录, 它自己的
# profile 名校验(穿越/保留字/点开头)就在被测路径上真实生效


def build_source():
    p = os.path.join(HOME, "profiles", "web")
    pj = {
        "name": "dsh-profile-web", "private": True,
        "dependencies": {
            "@scope/registry-pkg": "^1.2.3",
            "win-local": "file:C:\\Users\\u\\.dsh\\packages\\win-local-1.0.0.tgz",
            "unix-local": "file:/home/u/.dsh/packages/unix-local-2.0.0.tgz",
            "rel-local": "file:../../packages/rel-local-0.1.0.tgz",
            "dir-dep": "file:/opt/src/dir-dep",
        },
        "dsh": {"profile": {"name": "web", "bundles": ["@deepseek-ai/dsh-web-app", "local-bundle-a"]}},
    }
    put(os.path.join(p, "package.json"), json.dumps(pj, indent=2))
    put(os.path.join(p, "cordis.patch.yml"),
        "# a top-level YAML array of loader patch entries\n"
        "# 第二行注释\n"
        "- id: foo\n"
        "  config:\n"
        "    a: 1\n"
        "    models:\n"
        "      - id: inner-model\n"
        "        name: m1\n"
        "\n"
        "- id: bar\n"
        "  disabled: false\n"
        "\n"
        "- insert:\n"
        "    before: base\n"
        "    entries:\n"
        "      - id: ins-one\n"
        "        name: x\n"
        "      - id: ins-two\n"
        "        name: y\n"
        "\n"
        "- path: /patched/thing\n"
        "  set:\n"
        "    k: old\n"
        "    homeDir: /home/u/work\n")
    put(os.path.join(p, ".dsh-market", "state.json"),
        json.dumps({"version": 1, "disabled": ["mkt-a"], "nested": {"x": 1, "y": "src"}, "list": [1, 2]}))
    put(os.path.join(p, "pnpm-workspace.yaml"),
        "packages:\n  - '.'\nstoreDir: /home/u/.local/share/pnpm/store\n"
        "allowBuilds:\n  esbuild: true\n  \"C:\\\\Users\\\\u\\\\AppData\\\\Local\\\\pnpm\\\\store\": false\n"
        "  node-pty: false\n")
    put(os.path.join(p, "compatibility.json"),
        json.dumps({"schema": 1, "peer": {"a": {"min": "1.0"}, "b": "src"}, "flags": {"x": True}}))
    nm = os.path.join(p, "node_modules")
    put(os.path.join(nm, "@scope", "a", "index.js"), "console.log('a v2');\n")
    put(os.path.join(nm, "@scope", "a", "sub", "deep.js"), "// deep\n")
    put(os.path.join(nm, "@scope", "a", ".package-map.json"), "{}")
    put(os.path.join(nm, "b", "lib.js"), "// b\n")
    put(os.path.join(nm, "b", ".modules.yaml"), "x")
    put(os.path.join(nm, ".modules.yaml"), "layoutVersion: 5\nstoreDir: /home/u/.pnpm-store\n")
    put(os.path.join(nm, ".pnpm", "locked", "z.js"), "// pnpm virtual store\n")
    put(os.path.join(nm, ".PNPM", "case", "z.js"), "// 大小写不敏感的 .pnpm\n")
    put(os.path.join(nm, ".pnpm-workspace-state-v1.json"), "{}")
    put(os.path.join(nm, "c", ".pnpm", "inner", "z.js"), "// 嵌套 .pnpm\n")
    put(os.path.join(p, "pnpm-lock.yaml"), "lockfileVersion: '9.0'\n")
    put(os.path.join(p, ".npmrc"), "registry=https://registry.npmmirror.com\n")
    os.symlink("/nonexistent/outside", os.path.join(nm, "b", "link.js"))
    os.symlink("/nonexistent/dir", os.path.join(nm, "linkdir"))
    pk = os.path.join(HOME, "packages")
    put(os.path.join(pk, "win-local-1.0.0.tgz"), b"TGZ-WIN")
    put(os.path.join(pk, "unix-local-2.0.0.tgz"), b"TGG-UNIX")
    put(os.path.join(pk, "rel-local-0.1.0.tgz"), b"TGZ-REL")
    put(os.path.join(pk, "not-referenced.tgz"), b"TGZ-OTHER")
    put(os.path.join(HOME, "pinned_plugins.json"), json.dumps({"pins": {"web": ["x@1.0.0"]}}))


def build_overlay_target():
    """目标机上已有的环境: 与备份部分重名、部分独有。"""
    p = os.path.join(HOME, "profiles", "web2")
    pj = {
        "name": "dsh-profile-web2",
        "dependencies": {"@scope/registry-pkg": "0.0.1-old", "own-only": "^9.9.9",
                         "unix-local": "file:%s/packages/unix-local-2.0.0.tgz" % HOME,
                         "elsewhere": "file:/opt/other/e-1.0.0.tgz"},
        "dsh": {"profile": {"name": "web2", "bundles": ["own-bundle"]}},
    }
    put(os.path.join(p, "package.json"), json.dumps(pj))
    put(os.path.join(p, "cordis.patch.yml"),
        "# 目标机自己的文件头\r\n"
        "- id: tgt-only\r\n"
        "  config:\r\n"
        "    keep: yes\r\n"
        "\r\n"
        "- id: foo\r\n"
        "  config:\r\n"
        "    a: 0\r\n"
        "\r\n"
        "- insert:\r\n"
        "    before: base\r\n"
        "    entries:\r\n"
        "      - id: ins-one\r\n"
        "        name: x-target\r\n"
        "\r\n"
        "- id: bar\r\n"
        "  disabled: false\r\n"
        "\r\n"
        "- path: /patched/thing\r\n"
        "  set:\r\n"
        "    k: target-old\r\n")
    put(os.path.join(p, ".dsh-market", "state.json"),
        json.dumps({"version": 9, "disabled": ["mkt-b"], "nested": {"y": "target", "z": 3}}))
    put(os.path.join(p, "pnpm-workspace.yaml"),
        "packages:\n  - '.'\nstoreDir: /target/store\nallowBuilds:\n  esbuild: true\n  target-only: true\n")
    put(os.path.join(p, "compatibility.json"),
        json.dumps({"schema": 1, "peer": {"a": {"min": "0.5", "extra": 1}}, "flags": {"t": 1}}))
    nm = os.path.join(p, "node_modules")
    put(os.path.join(nm, "@scope", "a", "index.js"), "console.log('a v1');\n")
    put(os.path.join(nm, "@scope", "a", "extra.js"), "// 目标机独有\n")
    put(os.path.join(nm, "own-plugin", "index.js"), "// own\n")
    put(os.path.join(nm, ".modules.yaml"), "layoutVersion: 5\n")
    put(os.path.join(nm, ".PNPM", "case", "old.js"), "// 目标机旧 .pnpm\n")
    put(os.path.join(p, "pnpm-lock.yaml"), "lockfileVersion: '9.0'\nold\n")
    put(os.path.join(p, ".npmrc"), "registry=https://registry.npmjs.org\n")
    old_bak = os.path.join(p, "node_modules.bak-dshrestore-20200101-000000000")
    put(os.path.join(old_bak, "stale.js"), "// 上一次恢复的留底\n")
    put(os.path.join(HOME, "packages", "e-1.0.0.tgz"), b"TGZ-ELSEWHERE")


AUDIT_CALLS = []


def fake_audit(dsh_dir, log, include_dump=True):
    AUDIT_CALLS.append({"dsh_dir": dsh_dir, "dump": include_dump, "pdir": compat.profile_dir("web")})
    log("[兼容] ✓ 假验收")
    return {"items": [{"level": "error", "text": "e"}, {"level": "warn", "text": "w"},
                      {"level": "warn", "text": "w2"}, {"level": "ok", "text": "k"}],
            "fixables": [{"kind": "a"}, {"kind": "b"}, {"kind": "c"}], "version": "", "probes": {}}


def logs_of(fn, *a, **k):
    buf = []
    r = fn(*a, log=buf.append, **k)
    return r, buf


def main():
    build_source()
    build_overlay_target()
    compat.audit = fake_audit
    DSH_DIR = os.path.join(tempfile.mkdtemp(prefix="dshbk_dsh_"))
    zp = os.path.join(tempfile.mkdtemp(prefix="dshbk_out_"), "env.zip")
    pj_out = os.path.join(HOME, "profiles", "web", "package.json")

    # ---- 备份 ----
    before = read(pj_out)
    (ok, msg), logs = logs_of(dshbackup.backup_environment, "web", zp, dsh_dir=DSH_DIR)
    check("backup: 返回成功", ok, msg)
    check("backup: 产出 zip", os.path.isfile(zp), msg)
    check("backup: 只读磁盘, 源 package.json 未被改写", read(pj_out) == before)
    check("backup: 无 .tmp 残留", not os.path.exists(zp + ".tmp"))
    check("backup: msg 含条目数", "个条目" in msg and "插件文件" in msg, msg)
    check("backup: 日志含改写提示", any("3 个绝对 file: 依赖已改写" in l for l in logs), logs[:4])
    check("backup: 日志含 storeDir 剥离", any("剥离 storeDir" in l for l in logs))
    check("backup: 日志含机器路径 advisory", any("机器特定路径" in l for l in logs))
    check("backup: 日志含符号链接跳过", any("符号链接" in l for l in logs))
    ents = zip_entries(zp)
    names = sorted(ents)
    check("backup: 常量与 C# 同值",
          dshbackup.FORMAT_ID == "llamadsh-dsh-plugin-backup" and dshbackup.FORMAT_VERSION == 1)
    check("backup: 配置层入包",
          {"profile/package.json", "profile/cordis.patch.yml", "profile/.dsh-market/state.json",
           "profile/pnpm-workspace.yaml", "profile/compatibility.json", "profile/.npmrc",
           "pinned_plugins.json"} <= set(names), names)
    check("backup: 引用的 tgz 入包, 未引用的不入包",
          {"packages/win-local-1.0.0.tgz", "packages/unix-local-2.0.0.tgz", "packages/rel-local-0.1.0.tgz"} <= set(names)
          and "packages/not-referenced.tgz" not in names and "packages/dir-dep" not in names, names)
    check("backup: node_modules 文件入包(nm/ 前缀)",
          {"nm/@scope/a/index.js", "nm/@scope/a/sub/deep.js", "nm/b/lib.js"} <= set(names))
    meta = [n for n in names if n.startswith("nm/") and (
        "/.pnpm/" in n.lower() or n.rsplit("/", 1)[-1].lower() in
        {".modules.yaml", ".package-map.json", ".pnpm-workspace-state-v1.json"})]
    check("backup: pnpm 元数据被排除(含大小写/嵌套)", not meta, meta)
    check("backup: 符号链接不跟随", "nm/b/link.js" not in names and not any(n.startswith("nm/linkdir") for n in names))
    check("backup: pnpm-lock/运行数据不入包", "profile/pnpm-lock.yaml" not in names)
    check("backup: 无目录条目", not any(n.endswith("/") for n in names))
    man = json.loads(ents["manifest.json"].decode("utf-8"))
    listed = {f["path"]: f for f in man["files"]}
    check("backup: manifest 字段齐全",
          man["format"] == dshbackup.FORMAT_ID and man["version"] == 1 and man["profile"] == "web"
          and man["sourcePlatform"] == "Unix" and "created" in man and "dshHead" in man
          and isinstance(man["excluded"], list), man.keys())
    check("backup: manifest 逐文件登记, 不含自身",
          set(listed) == set(names) - {"manifest.json"}, set(names) ^ set(listed))
    bad = [p for p, f in listed.items() if f["sha256"] != sha(ents[p]) or f["bytes"] != len(ents[p])]
    check("backup: manifest sha256/bytes 逐文件正确", not bad, bad)
    check("backup: manifest 路径分隔符统一为 /", all("\\" not in p and not p.startswith("/") for p in listed))
    zpj = json.loads(ents["profile/package.json"].decode("utf-8"))
    deps = zpj["dependencies"]
    check("backup: 盘符 file: 改写为 file:../../packages/<名>",
          deps["win-local"] == "file:../../packages/win-local-1.0.0.tgz", deps)
    check("backup: 绝对 unix file: 改写", deps["unix-local"] == "file:../../packages/unix-local-2.0.0.tgz", deps)
    check("backup: 已相对的 file: 与 registry spec 不动",
          deps["rel-local"] == "file:../../packages/rel-local-0.1.0.tgz" and deps["@scope/registry-pkg"] == "^1.2.3")
    # C# 的 Path.GetFileName 对目录型 spec 也取尾段 → 同样被改写; 引用的本地包缺失只告警不阻断
    check("backup: 目录型 file: 依赖按 C# 同样取尾段改写", deps["dir-dep"] == "file:../../packages/dir-dep")
    check("backup: 日志提示引用的本地包缺失", any("依赖引用的本地包缺失" in l for l in logs), logs)
    check("backup: package.json 其余字段保留",
          zpj["dsh"]["profile"]["bundles"] == ["@deepseek-ai/dsh-web-app", "local-bundle-a"] and zpj["name"] == "dsh-profile-web")
    ws = ents["profile/pnpm-workspace.yaml"].decode("utf-8")
    check("backup: workspace 剥 storeDir 与盘符行, 留其余",
          "storeDir" not in ws and "C:" not in ws and "esbuild: true" in ws and "node-pty: false" in ws
          and "packages:" in ws, ws)
    check("backup: 非 manifest 文件原样入包", ents["profile/.npmrc"] == b"registry=https://registry.npmmirror.com\n"
          and ents["pinned_plugins.json"] == read(os.path.join(HOME, "pinned_plugins.json"))
          and ents["profile/cordis.patch.yml"] == read(os.path.join(HOME, "profiles", "web", "cordis.patch.yml")))

    # ---- inspect ----
    info = dshbackup.inspect_archive(zp)
    check("inspect: 字段",
          info.get("ok") is True and info["format"] == dshbackup.FORMAT_ID and info["version"] == 1
          and info["profile"] == "web" and info["source_platform"] == "Unix"
          and info["file_count"] == len(listed) and info["total_bytes"] == sum(len(ents[p]) for p in listed)
          and info["created"] == man["created"] and info["dsh_head"] == "" and info["excluded"] == man["excluded"], info)
    check("inspect: 缺文件", dshbackup.inspect_archive(zp + ".nope").get("ok") is False)
    nozip = os.path.join(os.path.dirname(zp), "plain.zip")
    with zipfile.ZipFile(nozip, "w") as zf:
        zf.writestr("a.txt", "x")
    check("inspect: 缺 manifest", dshbackup.inspect_archive(nozip).get("ok") is False
          and "manifest" in dshbackup.inspect_archive(nozip)["error"])

    # ---- 备份的拒绝条件 ----
    put(os.path.join(HOME, "profiles", "nopj", "x.txt"), "x")
    ok, msg = dshbackup.backup_environment("  ", zp + ".default.zip")
    check("backup: 空 profile 名落到默认 profile web", ok, msg)
    ok, msg = dshbackup.backup_environment("nopj", zp + ".nopj.zip")
    check("backup: 缺 package.json 被拒", not ok and "package.json" in msg, msg)
    ok, msg = dshbackup.backup_environment("ghost", zp + ".ghost.zip")
    check("backup: profile 不存在被拒", not ok and "profile 目录不存在" in msg, msg)
    ok, msg = dshbackup.backup_environment("bad/name", zp + ".bad.zip")
    check("backup: 非法 profile 名被拒", not ok and "非法 profile 名" in msg, msg)

    # ---- 恢复到空 profile ----
    tgt = os.path.join(HOME, "profiles", "tgt")
    (ok, msg), logs = logs_of(dshbackup.restore_environment, "tgt", zp, dsh_dir=DSH_DIR)
    check("restore(空): 成功", ok, msg)
    check("restore(空): msg 含计数与验收计数",
          msg.startswith("插件环境恢复完成: 配置 7 · 本地包 3 · 插件文件 3") and "错误 1 · 警告 2" in msg, msg)
    check("restore: 日志含验收可修复计数", any("验收: 错误 1 · 警告 2 · 可修复 3" in l for l in logs))
    check("restore: 日志含 profile 名不同提示", any("备份来自 profile「web」" in l for l in logs))
    check("restore: 锁已释放", not compat.inflight_ops(), compat.inflight_ops())
    check("restore: audit 以目标 profile 目录 + include_dump 验收",
          AUDIT_CALLS and AUDIT_CALLS[-1]["pdir"] == tgt and AUDIT_CALLS[-1]["dump"] is True
          and AUDIT_CALLS[-1]["dsh_dir"] == DSH_DIR, AUDIT_CALLS[-1:])
    def landed(p):
        if p.startswith("profile/"):
            return os.path.join(tgt, p[len("profile/"):])
        if p.startswith("nm/"):
            return os.path.join(tgt, "node_modules", p[len("nm/"):])
        return os.path.join(HOME, p)
    mismatch = [p for p in listed if read(landed(p)) != ents[p]]
    check("restore(空): nm/profile/packages/pinned 全部落位且 sha256 全对", not mismatch, mismatch)
    tdeps = json.loads(read(os.path.join(tgt, "package.json")))["dependencies"]
    check("restore(空): package.json 即备份的可移植形态",
          tdeps["win-local"] == "file:../../packages/win-local-1.0.0.tgz", tdeps)
    check("restore(空): pnpm 元数据未被带下来",
          not glob.glob(os.path.join(tgt, "node_modules", "**", ".modules.yaml"), recursive=True)
          and not os.path.exists(os.path.join(tgt, "node_modules", ".pnpm")))
    check("restore: 未产生留底(空 profile 无冲突)", not glob.glob(os.path.join(tgt, "*.bak-dshrestore-*")))
    # 第二次: 空恢复时 state/compatibility 是紧凑 JSON 落的盘, 深合并后重排成缩进形态(留底一次);
    # 第三次起内容不再变化 —— 此后必须零改动、不再新增留底
    logs_of(dshbackup.restore_environment, "tgt", zp)
    again, nbak = tree(tgt), len(glob.glob(os.path.join(tgt, "*.bak-dshrestore-*")))
    (ok2, msg2), logs2 = logs_of(dshbackup.restore_environment, "tgt", zp)
    now = tree(tgt)

    def live(t_):
        return {k: v for k, v in t_.items() if ".bak-dshrestore-" not in k}
    # 同 C#: node_modules 的同名文件每次都重新留底(旧留底目录先清), 所以只断言"只留最新一份"
    check("restore(重复): 幂等, 除 node_modules 留底外目标零改动",
          ok2 and live(now) == live(again)
          and len(glob.glob(os.path.join(tgt, "*.bak-dshrestore-*"))) == nbak
          and len(glob.glob(os.path.join(tgt, "node_modules.bak-dshrestore-*"))) == 1, msg2)
    check("restore(重复): 五个合并文件都报'已包含', node_modules 报覆盖",
          sum("目标已包含备份内容，跳过" in l for l in logs2) == 5
          and any("覆盖 3 个，原文件已留底" in l for l in logs2), logs2)

    # ---- 叠加恢复 ----
    o = os.path.join(HOME, "profiles", "web2")
    own_index_before = read(os.path.join(o, "node_modules", "@scope", "a", "index.js"))
    (ok, msg), logs = logs_of(dshbackup.restore_environment, "web2", zp)
    check("restore(叠加): 成功", ok, msg)
    check("restore(叠加): 日志含覆盖数与留底目录名",
          any("覆盖 1 个，原文件已留底 node_modules.bak-dshrestore-" in l for l in logs)
          and any("清理上一次恢复保留的旧目录" in l for l in logs), [l for l in logs if "node_modules" in l])
    baks = glob.glob(os.path.join(o, "node_modules.bak-dshrestore-*"))
    check("restore(叠加): 旧 bak 目录被清, 新 bak 只含被覆盖文件",
          len(baks) == 1 and not os.path.exists(os.path.join(o, "node_modules.bak-dshrestore-20200101-000000000"))
          and sorted(os.path.relpath(os.path.join(r, f), baks[0]) for r, _, fs in os.walk(baks[0]) for f in fs)
          == ["@scope/a/index.js"] and read(os.path.join(baks[0], "@scope", "a", "index.js")) == own_index_before, baks)
    nm = os.path.join(o, "node_modules")
    check("restore(叠加): 同名文件以备份为准", read(os.path.join(nm, "@scope", "a", "index.js")) == ents["nm/@scope/a/index.js"])
    check("restore(叠加): 目标机独有文件/插件保留",
          read(os.path.join(nm, "@scope", "a", "extra.js")) == "// 目标机独有\n".encode("utf-8")
          and os.path.exists(os.path.join(nm, "own-plugin", "index.js"))
          and read(os.path.join(nm, ".PNPM", "case", "old.js")) == "// 目标机旧 .pnpm\n".encode("utf-8")
          and read(os.path.join(nm, ".modules.yaml")) == b"layoutVersion: 5\n")
    check("restore(叠加): 备份独有文件补齐", read(os.path.join(nm, "b", "lib.js")) == ents["nm/b/lib.js"]
          and read(os.path.join(nm, "@scope", "a", "sub", "deep.js")) == ents["nm/@scope/a/sub/deep.js"])
    tj = json.loads(read(os.path.join(o, "package.json")))
    check("restore(叠加): dependencies 同名覆盖、独有保留",
          tj["dependencies"]["@scope/registry-pkg"] == "^1.2.3" and tj["dependencies"]["own-only"] == "^9.9.9"
          and tj["dependencies"]["win-local"] == "file:../../packages/win-local-1.0.0.tgz"
          and tj["name"] == "dsh-profile-web2", tj)
    check("restore(叠加): bundles 并集(目标在前)",
          tj["dsh"]["profile"]["bundles"] == ["own-bundle", "@deepseek-ai/dsh-web-app", "local-bundle-a"]
          and tj["dsh"]["profile"]["name"] == "web2", tj["dsh"])
    check("restore(叠加): 指向 <home>/packages 的绝对 file: 相对化, 别处的不动",
          tj["dependencies"]["unix-local"] == "file:../../packages/unix-local-2.0.0.tgz"
          and tj["dependencies"]["elsewhere"] == "file:/opt/other/e-1.0.0.tgz", tj["dependencies"])
    check("restore: package.json 留底存在", len(glob.glob(os.path.join(o, "package.json.bak-dshrestore-*"))) == 1)
    ids, why = compat._parse_patch_entries(os.path.join(o, "cordis.patch.yml"))
    check("restore(叠加): 合并后的 patch.yml 仍是合法顶层数组, compat 能读出条目",
          not why and ids == ["tgt-only", "foo", "ins-one", "bar", "/patched/thing"], (ids, why))
    pt = read(os.path.join(o, "cordis.patch.yml"))
    ptl = pt.decode("utf-8").replace("\r\n", "\n")
    check("restore(叠加): patch 目标独有块原样保留", "- id: tgt-only\r\n  config:\r\n    keep: yes\r\n" in pt.decode("utf-8"))
    check("restore(叠加): patch 同名块以备份覆盖", "    a: 1\n" in ptl and "a: 0" not in ptl)
    check("restore(叠加): insert 块内层 id 已存在 → 跳过不重复插行", ptl.count("ins-one") == 1 and "x-target" in ptl)
    check("restore(叠加): path 条目同名 → 备份覆盖", "target-old" not in ptl and "k: old" in ptl
          and "- path: /patched/thing" in ptl)
    check("restore(叠加): 内容相同的块(bar)不动", "  disabled: false\r\n" in pt.decode("utf-8"))
    check("restore(叠加): 目标换行风格(CRLF)保留", "\r\n" in pt.decode("utf-8") and "\n" not in pt.decode("utf-8").replace("\r\n", ""))
    st = json.loads(read(os.path.join(o, ".dsh-market", "state.json")))
    check("restore(叠加): state.json 深合并, disabled 并集(目标在前)",
          st == {"version": 1, "disabled": ["mkt-b", "mkt-a"], "nested": {"x": 1, "y": "src", "z": 3}, "list": [1, 2]}, st)
    cj = json.loads(read(os.path.join(o, "compatibility.json")))
    check("restore(叠加): compatibility.json 深合并",
          cj == {"schema": 1, "peer": {"a": {"min": "1.0", "extra": 1}, "b": "src"}, "flags": {"x": True, "t": 1}}, cj)
    ws = read(os.path.join(o, "pnpm-workspace.yaml")).decode("utf-8")
    check("restore(叠加): workspace 保留自身 storeDir, 只补 allowBuilds",
          "storeDir: /target/store" in ws and "target-only: true" in ws and "node-pty: false" in ws
          and "C:" not in ws and ws.count("esbuild: true") == 1, ws)
    check("restore: 旧 pnpm-lock 被移走并留底",
          not os.path.exists(os.path.join(o, "pnpm-lock.yaml"))
          and len(glob.glob(os.path.join(o, "pnpm-lock.yaml.bak-dshrestore-*"))) == 1)
    check("restore(叠加): .npmrc 覆盖前留底", read(os.path.join(o, ".npmrc")) == ents["profile/.npmrc"]
          and len(glob.glob(os.path.join(o, ".npmrc.bak-dshrestore-*"))) == 1)
    check("restore: packages 与 pinned 落位",
          read(os.path.join(HOME, "packages", "win-local-1.0.0.tgz")) == b"TGZ-WIN"
          and read(os.path.join(HOME, "packages", "e-1.0.0.tgz")) == b"TGZ-ELSEWHERE"
          and read(os.path.join(HOME, "pinned_plugins.json")) == ents["pinned_plugins.json"])

    # ---- 恢复的拒绝条件(目标零改动) ----
    empty = os.path.join(HOME, "profiles", "rej")
    os.makedirs(empty)
    put(os.path.join(empty, "package.json"), '{"keep": 1}')

    def expect_reject(name, path, needle, profile="rej"):
        snap = tree(empty)
        (ok, msg), _ = logs_of(dshbackup.restore_environment, profile, path)
        check(name, not ok and needle in msg and tree(empty) == snap
              and not os.path.exists(os.path.join(HOME, "profiles", "rej", "node_modules")),
              (ok, msg, [l for l in logs if "[错误]" in l]))

    victim = "nm/@scope/a/index.js"
    rewrite_zip(zp, zp + ".tamper.zip", lambda e: e.__setitem__(victim, b"tampered\n"))
    expect_reject("restore: 篡改文件后 sha256 不符被拒, 目标未改动", zp + ".tamper.zip", "sha256 校验失败 1 条")
    rewrite_zip(zp, zp + ".extra.zip", lambda e: e.__setitem__("nm/evil.js", b"x"))
    expect_reject("restore: 未登记条目被拒", zp + ".extra.zip", "未登记条目 1 条")
    rewrite_zip(zp, zp + ".nomanifest.zip", lambda e: e.pop("manifest.json") and None)
    expect_reject("restore: 缺 manifest 被拒", zp + ".nomanifest.zip", "缺 manifest.json")

    def reman(ents, **over):
        m = json.loads(ents["manifest.json"])
        m.update(over)
        ents["manifest.json"] = json.dumps(m).encode("utf-8")
        return ents
    rewrite_zip(zp, zp + ".fmt.zip", lambda e: reman(e, format="other"))
    expect_reject("restore: format 不匹配被拒", zp + ".fmt.zip", "format 不匹配")
    rewrite_zip(zp, zp + ".ver.zip", lambda e: reman(e, version=2))
    expect_reject("restore: 版本过新被拒", zp + ".ver.zip", "版本过新")
    rewrite_zip(zp, zp + ".vers.zip", lambda e: reman(e, version="1"))
    expect_reject("restore: version 非整数被拒", zp + ".vers.zip", "version 非法")
    def no_version(ents):
        ents = reman(ents)
        m = json.loads(ents["manifest.json"])
        m.pop("version")
        ents["manifest.json"] = json.dumps(m).encode("utf-8")
        return ents
    rewrite_zip(zp, zp + ".nullver.zip", lambda e: reman(e, version=None))
    expect_reject("restore: version 为 null 被拒", zp + ".nullver.zip", "version 非法")
    rewrite_zip(zp, zp + ".nover.zip", no_version)
    (ok, msg) = dshbackup.restore_environment("rej2", zp + ".nover.zip")
    check("restore: manifest 无 version 字段可接受", ok, msg)

    def evil(name):
        def f(ents):
            ents[name] = b"x"
            m = json.loads(ents["manifest.json"])
            m["files"].append({"path": name, "sha256": sha(b"x"), "bytes": 1})
            ents["manifest.json"] = json.dumps(m).encode("utf-8")
            return ents
        return f
    rewrite_zip(zp, zp + ".slip.zip", evil("../evil.js"))
    expect_reject("restore: 路径穿越(..)被拒", zp + ".slip.zip", "路径穿越")
    rewrite_zip(zp, zp + ".abs.zip", evil("/tmp/evil.js"))
    expect_reject("restore: 绝对路径被拒", zp + ".abs.zip", "路径穿越")
    rewrite_zip(zp, zp + ".drv.zip", evil("C:\\evil.js"))
    expect_reject("restore: 盘符路径被拒", zp + ".drv.zip", "路径穿越")
    rewrite_zip(zp, zp + ".pre.zip", evil("whatever/x.js"))
    expect_reject("restore: 未知条目前缀被拒", zp + ".pre.zip", "未知条目前缀")
    check("restore: 穿越文件没有落到 profiles 之外", not os.path.exists(os.path.join(HOME, "profiles", "evil.js"))
          and not os.path.exists("/tmp/evil.js"))
    (ok, msg) = dshbackup.restore_environment("rej", nozip)
    check("restore: 缺 manifest(无 manifest 的 zip)被拒", not ok and "manifest" in msg, msg)
    (ok, msg) = dshbackup.restore_environment("rej", zp + ".nope.zip")
    check("restore: 包不存在被拒", not ok and "备份包不存在" in msg, msg)
    with open(zp + ".corrupt.zip", "wb") as f:
        f.write(b"PK\x03\x04 not really a zip at all, truncated")
    (ok, msg) = dshbackup.restore_environment("rej", zp + ".corrupt.zip")
    check("restore: 非 zip/损坏包被拒", not ok, msg)
    for bad_profile in ("a/b", "..", "node_modules", ".hidden", "x\\y", "a:b"):
        snap = tree(HOME)
        (ok, msg) = dshbackup.restore_environment(bad_profile, zp)
        check("restore: 非法 profile 名被拒 %r" % bad_profile, not ok and "非法 profile" in msg and tree(HOME) == snap, msg)
        (ok, msg) = dshbackup.backup_environment(bad_profile, zp + ".x.zip")
        check("backup: 非法 profile 名被拒 %r" % bad_profile, not ok and "非法 profile 名" in msg, msg)
    check("restore: 非法 profile 名拒绝后没有留下在途操作", not compat.inflight_ops())

    # 目标位置被目录占用 → 落盘前拒绝
    busy_dir = os.path.join(HOME, "profiles", "rejdir")
    os.makedirs(os.path.join(busy_dir, ".npmrc"))
    (ok, msg) = dshbackup.restore_environment("rejdir", zp)
    check("restore: 目标被目录占用被拒且其余文件未落", not ok and "目录占用" in msg
          and not os.path.exists(os.path.join(busy_dir, "package.json")), msg)

    # profile 锁被占
    held = threading.Event()
    release = threading.Event()

    def holder():
        if compat.begin_profile_op("web2", "测试持锁者"):
            held.set()
            release.wait(10)
            compat.end_profile_op("web2")

    dshbackup.GATE_WAIT_SECONDS = 0.3
    imbalance_before = len(compat.op_imbalance())
    th = threading.Thread(target=holder)
    th.start()
    held.wait(5)
    try:
        (ok, msg), _ = logs_of(dshbackup.restore_environment, "web2", zp)
        check("restore: profile 正忙时回忙且不改动目标", not ok and "正在进行" in msg, msg)
    finally:
        release.set()
        th.join()
    check("restore: 回忙后没有破坏锁账(失衡未新增)", len(compat.op_imbalance()) == imbalance_before, compat.op_imbalance())

    # ---- Linux 恢复 Windows 做的包 ----
    def to_windows(ents):
        m = json.loads(ents["manifest.json"])
        m["sourcePlatform"] = "Win32NT"
        m["created"] = "2026-11-27 10:00:00"
        m["dshHead"] = "0123456789abcdef0123456789abcdef01234567"
        ents["manifest.json"] = json.dumps(m, ensure_ascii=True).encode("utf-8")
        return ents
    rewrite_zip(zp, zp + ".win.zip", to_windows)
    info = dshbackup.inspect_archive(zp + ".win.zip")
    check("inspect: Windows 包的来源平台/创建时间/dshHead",
          info["ok"] and info["source_platform"] == "Win32NT" and info["created"] == "2026-11-27 10:00:00"
          and info["dsh_head"].startswith("0123456789ab"), info)
    (ok, msg), _ = logs_of(dshbackup.restore_environment, "fromwin", zp + ".win.zip")
    fw = os.path.join(HOME, "profiles", "fromwin")
    check("restore: Linux 恢复 Windows 做的包成功", ok and read(os.path.join(fw, "package.json")) == ents["profile/package.json"]
          and read(os.path.join(fw, "node_modules", "@scope", "a", "index.js")) == ents["nm/@scope/a/index.js"], msg)

    # ---- 合并函数的单元级行为 ----
    check("merge: package.json 任一侧坏 JSON → 整文件覆盖",
          dshbackup.merge_package_json("{bad", '{"a":1}') == '{"a":1}' and dshbackup.merge_package_json('{"a":1}', "{bad") == "{bad")
    check("merge: package.json 非 dict 依赖不崩",
          json.loads(dshbackup.merge_package_json('{"dependencies":"x"}', '{"dependencies":{"a":"1"}}'))["dependencies"] == {"a": "1"})
    check("merge: 1 与 true 不算相等(会覆盖)",
          json.loads(dshbackup.merge_package_json('{"dependencies":{"a":1}}', '{"dependencies":{"a":true}}'))["dependencies"]["a"] is True)
    check("merge: json 深合并坏 JSON → 覆盖", dshbackup.merge_json_deep("{", '{"a":1}') == '{"a":1}')
    check("merge: 顶层非对象 → 覆盖", dshbackup.merge_json_deep("[1]", '{"a":1}') == '{"a":1}')
    check("merge: json 深合并 disabled 并集去重",
          json.loads(dshbackup.merge_json_deep('{"disabled":["a",{"x":1}]}', '{"disabled":["a",{"x":1},{"x":2}]}', "disabled"))
          ["disabled"] == ["a", {"x": 1}, {"x": 2}])
    check("merge: workspace 目标没有 allowBuilds → 文件尾新建",
          dshbackup.merge_workspace_text("packages:\n  - '.'\n", "allowBuilds:\n  esbuild: true\n")
          == "packages:\n  - '.'\n\nallowBuilds:\n  esbuild: true\n")
    check("merge: workspace 备份无 allowBuilds → 原样",
          dshbackup.merge_workspace_text("packages:\n  - '.'\n", "storeDir: x\n") == "packages:\n  - '.'\n")
    check("merge: workspace allowBuilds 已含全部条目 → 原样",
          dshbackup.merge_workspace_text("allowBuilds:\n  esbuild: true\n  x: false\n", "allowBuilds:\n  esbuild: true\n")
          == "allowBuilds:\n  esbuild: true\n  x: false\n")
    check("merge: workspace 插在目标的 allowBuilds 段尾、不动其后的顶层键",
          dshbackup.merge_workspace_text("allowBuilds:\n  esbuild: true\n\noverrides: []\n", "allowBuilds:\n  x: false\n")
          == "allowBuilds:\n  esbuild: true\n  x: false\n\noverrides: []\n")
    check("merge: patch 全新/全无变化 → 原样返回",
          dshbackup.merge_patch_text("- id: a\n  x: 1\n", "- id: a\n  x: 1\n") == "- id: a\n  x: 1\n"
          and dshbackup.merge_patch_text("", "- id: a\n") == "- id: a\n")
    check("merge: patch 头部注释保留", dshbackup.merge_patch_text("# h\n# h2\n- id: a\n", "- id: b\n")
          == "# h\n# h2\n- id: a\n\n- id: b\n")
    hdr, blocks = dshbackup.split_patch_blocks("# c\n- id: foo\n  models:\n    - id: m\n\n- insert:\n    entries:\n      - id: i1\n")
    check("split: 顶层 id/insert/内层 id",
          hdr == ["# c"] and len(blocks) == 2 and blocks[0].top_key == ("id", "foo") and blocks[0].ids == ["foo", "m"]
          and blocks[1].is_insert and blocks[1].ids == ["i1"], [(b.top_key, b.ids, b.is_insert) for b in blocks])
    check("rewrite: 坏 JSON 原样返回", dshbackup.rewrite_deps_for_portability("{bad") == "{bad")
    check("rewrite: 只改 <home>/packages 下的绝对 file:",
          json.loads(dshbackup.rewrite_home_package_specs(json.dumps({"dependencies": {
              "a": "file:%s/packages/a-1.tgz" % HOME, "b": "file:%s-other/packages/b.tgz" % HOME,
              "c": "file:../../packages/c.tgz", "d": "^1"}}), HOME))["dependencies"]
          == {"a": "file:../../packages/a-1.tgz", "b": "file:%s-other/packages/b.tgz" % HOME,
              "c": "file:../../packages/c.tgz", "d": "^1"})
    gd = os.path.join(DSH_DIR, ".git")
    put(os.path.join(gd, "HEAD"), "ref: refs/heads/main\n")
    put(os.path.join(gd, "refs", "heads", "main"), "abc123\n")
    check("manifest: dsh_dir 无 .git 时 dshHead 为空串", man["dshHead"] == "")
    dshbackup.backup_environment("web", zp + ".head.zip", dsh_dir=DSH_DIR)
    check("manifest: dshHead 取自 dsh_dir/.git",
          json.loads(zip_entries(zp + ".head.zip")["manifest.json"])["dshHead"] == "abc123")
    put(os.path.join(gd, "HEAD"), "ref: refs/heads/pk\n")
    put(os.path.join(gd, "refs", "heads", "main"), "")
    put(os.path.join(gd, "packed-refs"), "# pack\nabc\n0000000000000000000000000000000000000001 refs/heads/pk\n")
    check("manifest: dshHead 回退到 packed-refs",
          dshbackup.backup_environment("web", zp + ".head.zip", dsh_dir=DSH_DIR)[0]
          and json.loads(zip_entries(zp + ".head.zip")["manifest.json"])["dshHead"] == "0000000000000000000000000000000000000001")


def _cleanup():
    compat.profile_dir, compat.dsh_home, compat.audit = REAL_PD, REAL_DH, REAL_AUDIT
    if compat.inflight_ops():
        for p in list(set(x.split("profile ")[1].rstrip(")") for x in compat.inflight_ops())):
            try:
                compat.end_profile_op(p)
            except Exception:
                pass
    shutil.rmtree(HOME, ignore_errors=True)


if __name__ == "__main__":
    try:
        main()
    except Exception:
        import traceback
        traceback.print_exc()
        FAILS.append("未捕获异常")
    finally:
        _cleanup()
    print("\n%d 项通过, %d 项失败" % (len(PASS), len(FAILS)))
    sys.exit(len(FAILS))
