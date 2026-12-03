# CompatVerify — 「改名引用」兼容面的端到端验证

`DshCompatService` 的改名重放分两层可测性：

- **纯规则**（注释/标记/名字边界/幂等）在 `LlamaDSH_Launcher_CS/Services/DshPluginRename.cs`，零依赖，
  由 `tests/SmokeTests` 直接以源码方式编译断言（`TestDshPluginRename`，25 条）。
- **闸门 + 写盘 + 复检**（`AuditPresetRenames` / `RepairPresetRenames` / `IsDshPackageDead`）在
  `DshCompatService` 里，依赖整个主工程，SmokeTests 编不进来 —— 本 harness 引用**已构建的主程序 DLL**
  直接调这些公开方法，把这段也变成可复现的验证。

背景（为什么要这套）：DSH 上游把包改名（0.2.3-alpha.3 的
`@deepseek-ai/dsh-tool-executor-ptc` → `dsh-tool-registry-ptc`，preset 行 id 同步改），社区 preset 不跟改时
那一行永不分纤维 → 新建会话报 `agent-preset/invalid: … never started`。启动器每次审计重扫并一键重放，
因为插件更新/重装/插件环境快照恢复都会把重放冲掉。

## 前置

```bash
# DLL 不入库（bin/ 忽略），所以必须先构建主工程 Release
dotnet build -c Release LlamaDSH_Launcher_CS/LlamaDSH_Launcher.csproj
```

## 用法

```bash
# 只读审计真实安装（不写盘）
dotnet run -c Release --project tests/CompatVerify/CompatVerify.csproj -- \
  "D:\Program files\deepseek-harness" \
  "%USERPROFILE%\.dsh\profiles\web" \
  "%USERPROFILE%\.dsh\profiles\web\node_modules\@linxin666\dsh-liangshen" \
  --no-repair
```

参数依次是：DSH harness 仓库目录（闸门在这里判旧包已死/新包在盘）、profile 目录、插件目录。
`--no-repair` 只审计；`--expect=文件数:处数` 让审计结果对不上就以 2 退出（可当回归检查）。
返回码：`0` 干净 / `1` 参数或目录不对 / `2` 与期望不符 / `3` 重放后仍有残留。

## `--full`：复现「DSH 兼容」窗口看到的全部条目

```bash
dotnet run -c Release --project tests/CompatVerify/CompatVerify.csproj -- \
  --full "D:\Program files\deepseek-harness" web
```

走的是 `DshCompatService.Audit` 总入口（和窗口同一份），把每条 `级别 | 类别 | 标题 + 明细 + 是否可自动修复`
打出来，用来核对「屏幕上那条到底是什么」——截图会被压缩掉措辞，条目文本以这里为准。第二个参数是
**profile 名**（`web`/`headless`/…），不是路径：`--dump-config` 只接受 profile 名，传路径会得到
`Error: dsh: invalid profile name`。

**带重放只指向沙箱副本**，绝不指向真实 `~/.dsh`：重放会改写插件文件（虽然改前逐个备份 `.bak-compat-*`）。

## 沙箱复现（已修好的机器上重现「未打补丁」现场）

```bash
SRC="$USERPROFILE/.dsh/profiles/web/node_modules/@linxin666/dsh-liangshen"
SB="/d/Temp/compat_sandbox/web/node_modules/@linxin666/dsh-liangshen"
rm -rf /d/Temp/compat_sandbox && mkdir -p "$(dirname "$SB")" && cp -r "$SRC" "$SB"
cd "$SB"   # 用本机头工补丁留下的 .bak-compat-* 备份把 5 个文件还原成上游原样
for b in $(find . -name "*.bak-compat-*"); do cp "$b" "${b%.bak-compat-*}"; rm -f "$b"; done

dotnet run -c Release --project tests/CompatVerify/CompatVerify.csproj -- \
  "D:\Program files\deepseek-harness" "D:\Temp\compat_sandbox\web" \
  'D:\Temp\compat_sandbox\web\node_modules\@linxin666\dsh-liangshen' --expect=5:8
```

期望（2026-12-01 实测基线）：闸门 `旧包已死=True 新包已死=False` → Error 1 条、
**5 个文件 8 处**（`presets/liangshen/agent.cordis.yml` 2 处含 preset 行、`lib/index.js` 1、
`src/composition.ts` 1、`src/composition.test.ts` 2、`src/announce.test.ts` 2）→ 一键重放返回 8 →
复检 0 条，注释里提到旧名的行原样保留（`agent.cordis.yml:13/220`、`tool-catalog.mjs:14/851`）。
本机已打补丁的真实安装：审计 0 条（规则必须对这种情况沉默）。
