using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaDSH_Launcher.Services;

public enum DshCompatLevel
{
        Info,
        Warning,
        Error
}

/// <summary>一条兼容性检查结论（供 UI 汇总展示）。</summary>
public sealed class DshCompatItem
{
        public string Category = "";
        public DshCompatLevel Level = DshCompatLevel.Info;
        public string Title = "";
        public string Detail = "";
        /// <summary>是否可自动修复。</summary>
        public bool Repairable;
        /// <summary>修复动作说明。</summary>
        public string Repair = "";

        public override string ToString()
        {
                string tag = Level switch
                {
                        DshCompatLevel.Error => "[错误]",
                        DshCompatLevel.Warning => "[警告]",
                        _ => "[信息]"
                };
                return tag + " " + Category + "：" + Title + (string.IsNullOrEmpty(Detail) ? "" : " —— " + Detail);
        }
}

/// <summary>单个插件/bundle 的兼容性画像。</summary>
public sealed class DshPluginInfo
{
        public string Name = "";
        public string Version = "";
        public string Dir = "";
        public bool Installed;
        public bool IsBundle;
        public bool InBundles;
        /// <summary>该包 bundle 声明的 patch 所插入的 loader 行 id。</summary>
        public List<string> OwnedIds = new();
        /// <summary>被用户 patch 层最后一条 disabled:true 关掉。</summary>
        public bool DisabledByPatch;
        /// <summary>出现在 .dsh-market/state.json 的 disabled 列表。</summary>
        public bool DisabledByMarket;
        /// <summary>面向 UI 的状态标签（已启用/已停用/未激活/…）。</summary>
        public string StateLabel = "";
        /// <summary>peer 快照判定结果：true=兼容 / false=不兼容 / null=未判定。</summary>
        public bool? Compatible;
        public bool Exempted;
        /// <summary>该插件在 profile package.json 中的依赖声明（file:/link: 表示本地/源码安装）。</summary>
        public string Spec = "";
        /// <summary>不兼容的 peer（键=包名，值=声明范围）。</summary>
        public Dictionary<string, string> PeerIssues = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>从插件目录无法解析的依赖/peer。</summary>
        public List<string> MissingSpecs = new();
        public List<string> Errors = new();
        /// <summary>registry 查询到的最新版本（查询失败时为空）。</summary>
        public string LatestVersion = "";
        /// <summary>registry 最新版的 DSH 门禁是否拒绝当前运行时。</summary>
        public bool LatestGateBlocked;
        public string LatestGateName = "";
        public string LatestGateRange = "";
        /// <summary>是否成功查询过 registry（区分“确实最新”和“网络失败”）。</summary>
        public bool RegistryChecked;

        public bool Ok => Installed && (Compatible != false) && MissingSpecs.Count == 0 && Errors.Count == 0;
}

/// <summary>npm registry 上某插件最新版的元数据（用于升级判定，避免只信市场缓存）。</summary>
public sealed class RegistryPackageInfo
{
        public string Name = "";
        public string Version = "";
        public string GateName = "";
        public string GateRange = "";
        public bool GateBlocked;
        public Dictionary<string, string> PeerDependencies = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 用当前 DSH 版本评估插件最新版的 peer 门禁。DSH 插件通常不声明单个 @deepseek-ai/dsh，
        /// 而是逐个声明 dsh-llm / dsh-agent / dsh-tools…，因此要把所有 dsh-* peer 都检查一遍。
        /// 任一范围不满足 → 升级后会被 DSH 门禁拒绝。
        /// </summary>
        public (bool Blocked, string Name, string Range) EvaluateGate(string dshVersion)
        {
                string v = (dshVersion ?? "").Trim().TrimStart('v', 'V');
                if (v.Length == 0 || !char.IsDigit(v[0]))
                {
                        // 版本未知（如 "(未知)"）时不做门禁判断，避免把所有插件误判为会被拒绝。
                        return (false, "", "");
                }
                if (GateRange.Length > 0 && GateName == "engines.dsh" && !SemverUtil.Satisfies(v, GateRange))
                {
                        return (true, GateName, GateRange);
                }
                foreach (KeyValuePair<string, string> kv in PeerDependencies)
                {
                        string key = kv.Key;
                        if (!(key == "@deepseek-ai/dsh" || key.StartsWith("@deepseek-ai/dsh-", StringComparison.Ordinal)))
                        {
                                continue;
                        }
                        if (!SemverUtil.Satisfies(v, kv.Value))
                        {
                                return (true, "peer " + key, kv.Value);
                        }
                }
                return (false, "", "");
        }
}

/// <summary>cordis.patch.yml 中一条失效/需迁移的补丁条目。</summary>
public sealed class DshPatchIssue
{
        public string Id = "";
        /// <summary>NotFound / Alias / NameMismatch / OrphanDisable</summary>
        public string Kind = "NotFound";
        public string Detail = "";
        public string AliasTarget = "";
        public bool Repairable;
}

/// <summary>node_modules 下一条失效链接（junction/symlink）。</summary>
public sealed class DshLinkIssue
{
        public string LinkPath = "";
        public string PackageName = "";
        public string OldTarget = "";
        public string NewTarget = "";
        /// <summary>relink=重连到当前安装；remove=删除失效链接。</summary>
        public string Action = "remove";
        /// <summary>重连目标来源说明。</summary>
        public string Source = "";
}

public sealed class DshCompatReport
{
        public string DshDir = "";
        public string Profile = "web";
        public string ProfileDir = "";
        public string ProfileManifestPath = "";
        public string PatchFilePath = "";
        public string DshVersion = "";
        public string Head = "";
        public bool DshDirExists;
        public bool GitRepo;
        public bool BinBuilt;
        public bool Node24Ok;
        public bool PnpmOk;
        public bool DumpConfigRan;
        public bool DumpConfigOk;
        public int DumpConfigExitCode = -1;
        public List<string> DumpConfigErrors = new();
        public List<string> DumpBundleWarnings = new();
        public List<DshPluginInfo> Plugins = new();
        public List<DshPatchIssue> PatchIssues = new();
        public List<DshLinkIssue> LinkIssues = new();
        public List<DshCompatItem> Items = new();
        /// <summary>需要写入 dsh.profile.bundles 的 bundle。</summary>
        public List<string> BundlesToAdd = new();
        /// <summary>需要从 dsh.profile.bundles 移除的失效项。</summary>
        public List<string> BundlesToRemove = new();
        public bool ManifestRepairNeeded;
        /// <summary>.dsh-market/state.json 路径与其中持久化的停用列表。</summary>
        public string MarketStatePath = "";
        public List<string> MarketDisabled = new();
        /// <summary>本次修复要重新启用的插件（删除其禁用行并清理市场停用记录）。</summary>
        public List<string> ReenabledPlugins = new();
        /// <summary>peer 与 DSH 版本不兼容、且来自 npm registry（可 pnpm add @latest 升级）的插件名。</summary>
        public List<string> PluginsToUpgrade = new();
        /// <summary>入口文件 inject 里声明了、但当前 DSH 永不解析的服务名（自动删除/改名）。</summary>
        public List<DshInjectFix> InjectFixes = new();
        /// <summary>可通过共享 node_modules junction 补齐的缺失 peer/依赖（键=包名，值=DSH 内实体目录）。</summary>
        public Dictionary<string, string> PeerJunctionFixes = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>死依赖：插件声明的 peer/依赖已被上游官方删除、不可满足（自动从 package.json 移除声明）。</summary>
        public List<DshDeadPeerFix> DeadPeerFixes = new();
        /// <summary>compatibility.json 中版本列表不含当前 DSH 版本的豁免条目（陈旧豁免，仅提示）。</summary>
        public List<string> StaleExemptions = new();
        /// <summary>属于“被市场/载体误停用”的补丁行 id，修复时整块删除以恢复插件。</summary>
        public List<string> OrphanDisableIds = new();
        /// <summary>bundle 补丁文件里的失效裸 id 条目（按文件聚合，见 DshBundlePatchFix）。
        /// 修复 = 整块注释；加载器对死目标只 warn+跳过，注释零行为变化。</summary>
        public List<DshBundlePatchFix> BundlePatchFixes = new();
        /// <summary>插件文本里仍引用被 DSH 上游改名/删除的包（preset 行 id + 包名）。
        /// 插件更新/重装/插件环境快照恢复都会把之前的改名重放冲掉，故每次审计重扫。</summary>
        public List<DshPresetRenameFix> PresetRenameFixes = new();
        public bool MarketStateRepairNeeded;
        public bool ProbeRan;
        public List<string> ProbeErrors = new();

        public int ErrorCount => Items.Count((DshCompatItem i) => i.Level == DshCompatLevel.Error);
        public int WarningCount => Items.Count((DshCompatItem i) => i.Level == DshCompatLevel.Warning);
        public int RepairableCount => Items.Count((DshCompatItem i) => i.Repairable);
        public bool HasRepairable => RepairableCount > 0;

        public void Add(DshCompatLevel level, string category, string title, string detail = "", bool repairable = false, string repair = "")
        {
                Items.Add(new DshCompatItem
                {
                        Level = level,
                        Category = category,
                        Title = title,
                        Detail = detail ?? "",
                        Repairable = repairable,
                        Repair = repair ?? ""
                });
        }

        public DshCompatItem? Find(string category, string title)
        {
                return Items.FirstOrDefault((DshCompatItem i) => i.Category == category && i.Title == title);
        }
}

public sealed class DshCompatRepairResult
{
        public List<string> Messages = new();
        public DshCompatReport Report = new();
        public bool ManifestChanged;
        public int RelinkedLinks;
        public int RemovedLinks;
        public int CommentedPatchBlocks;
        public int MigratedPatchAliases;
        /// <summary>为重新启用插件而删除的纯禁用补丁块数量。</summary>
        public int RemovedDisableBlocks;
        public bool MarketStateChanged;
        /// <summary>从 package.json 移除的死依赖声明数量（peer/devDependencies）。</summary>
        public int DeadPeersRemoved;
        /// <summary>从 compatibility.json 移除的陈旧豁免条目数量。</summary>
        public int StaleExemptionsRemoved;
        /// <summary>插件文本（preset yml / 运行时代码）中改名的引用数量。</summary>
        public int PresetRenamesApplied;
        /// <summary>复检后仍存在的错误数（0 表示真正修复完成）。</summary>
        public int RemainingErrors;
        /// <summary>复检后仍可自动修复的项数（0 表示没有待重试的自动修复项）。</summary>
        public int RemainingRepairable;
        public bool Completed => RemainingErrors == 0 && RemainingRepairable == 0;
}


/// <summary>
/// 内置 semver 版本/范围判定（DSH 探针不可用时的离线回退）。
/// 覆盖 npm 常见写法：比较符、^、~、x 通配、|| 并集、连字符区间、
/// 星号与 workspace: 协议；pre-release 按标准 semver 优先级比较。
/// 只用于“近似/兜底”报告，权威判定始终优先使用 DSH 自带的
/// evaluatePluginCompatibility。
/// </summary>
internal static class SemverUtil
{
        private sealed class Ver : IComparable<Ver>
        {
                public int Major;
                public int Minor;
                public int Patch;
                public List<string> Pre = new();
                public bool HasMinor;
                public bool HasPatch;

                public static Ver? Parse(string? text)
                {
                        if (string.IsNullOrWhiteSpace(text))
                        {
                                return null;
                        }
                        Match m = Regex.Match(text.Trim(), @"^[v=\s]*(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:-([0-9A-Za-z.\-]+))?(?:\+[0-9A-Za-z.\-]+)?\s*$");
                        if (!m.Success)
                        {
                                return null;
                        }
                        Ver v = new Ver
                        {
                                Major = int.Parse(m.Groups[1].Value),
                                HasMinor = m.Groups[2].Success,
                                HasPatch = m.Groups[3].Success
                        };
                        v.Minor = v.HasMinor ? int.Parse(m.Groups[2].Value) : 0;
                        v.Patch = v.HasPatch ? int.Parse(m.Groups[3].Value) : 0;
                        if (m.Groups[4].Success)
                        {
                                v.Pre = m.Groups[4].Value.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
                        }
                        return v;
                }

                public int CompareTo(Ver? other)
                {
                        if (other == null)
                        {
                                return 1;
                        }
                        int c = Major.CompareTo(other.Major);
                        if (c != 0) return c;
                        c = Minor.CompareTo(other.Minor);
                        if (c != 0) return c;
                        c = Patch.CompareTo(other.Patch);
                        if (c != 0) return c;
                        if (Pre.Count == 0 && other.Pre.Count == 0) return 0;
                        if (Pre.Count == 0) return 1;
                        if (other.Pre.Count == 0) return -1;
                        for (int i = 0; i < Math.Max(Pre.Count, other.Pre.Count); i++)
                        {
                                if (i >= Pre.Count) return -1;
                                if (i >= other.Pre.Count) return 1;
                                string a = Pre[i];
                                string b = other.Pre[i];
                                bool an = long.TryParse(a, out long ai);
                                bool bn = long.TryParse(b, out long bi);
                                if (an && bn)
                                {
                                        c = ai.CompareTo(bi);
                                }
                                else if (an)
                                {
                                        c = -1;
                                }
                                else if (bn)
                                {
                                        c = 1;
                                }
                                else
                                {
                                        c = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                                }
                                if (c != 0) return c;
                        }
                        return 0;
                }
        }

        public static bool Satisfies(string? version, string? range)
        {
                Ver? v = Ver.Parse(version);
                if (v == null)
                {
                        return false;
                }
                string r = (range ?? "").Trim();
                if (r.Length == 0 || r == "*" || r == "x" || r == "latest")
                {
                        return true;
                }
                if (r.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase))
                {
                        string inner = r.Substring("workspace:".Length).Trim();
                        if (inner.Length == 0 || inner == "*" || inner == "^" || inner == "~")
                        {
                                return true;
                        }
                        r = inner;
                }
                foreach (string alternative in r.Split("||", StringSplitOptions.RemoveEmptyEntries))
                {
                        if (SatisfiesClause(v, alternative.Trim()))
                        {
                                return true;
                        }
                }
                return false;
        }

        private static bool SatisfiesClause(Ver v, string clause)
        {
                if (clause.Length == 0)
                {
                        return true;
                }
                Match hyphen = Regex.Match(clause, @"^(\S+)\s+-\s+(\S+)$");
                if (hyphen.Success)
                {
                        Ver? lo = Ver.Parse(hyphen.Groups[1].Value);
                        Ver? hi = Ver.Parse(hyphen.Groups[2].Value);
                        if (lo == null || hi == null)
                        {
                                return false;
                        }
                        return v.CompareTo(lo) >= 0 && v.CompareTo(UpperOfPartial(hyphen.Groups[2].Value, hi)) < 0;
                }
                foreach (string token in clause.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                        if (!SatisfiesToken(v, token))
                        {
                                return false;
                        }
                }
                return true;
        }

        private static bool SatisfiesToken(Ver v, string token)
        {
                string t = token.Trim();
                if (t.Length == 0 || t == "*" || t == "x" || t == "X")
                {
                        return true;
                }
                if (t.StartsWith("^", StringComparison.Ordinal))
                {
                        Ver? lo = Ver.Parse(t.Substring(1));
                        if (lo == null) return false;
                        Ver hi = CaretUpper(lo);
                        return v.CompareTo(lo) >= 0 && v.CompareTo(hi) < 0;
                }
                if (t.StartsWith("~", StringComparison.Ordinal))
                {
                        Ver? lo = Ver.Parse(t.Substring(1));
                        if (lo == null) return false;
                        Ver hi = TildeUpper(lo);
                        return v.CompareTo(lo) >= 0 && v.CompareTo(hi) < 0;
                }
                Match cmp = Regex.Match(t, @"^(>=|<=|>|<|=)?\s*(.+)$");
                if (!cmp.Success)
                {
                        return false;
                }
                string op = cmp.Groups[1].Value;
                string body = cmp.Groups[2].Value;
                if (body.Contains('*') || body.Equals("x", StringComparison.OrdinalIgnoreCase) || body.Equals("X", StringComparison.Ordinal))
                {
                        return SatisfiesXRange(v, body);
                }
                Ver? ver = Ver.Parse(body);
                if (ver == null)
                {
                        return false;
                }
                if (body.Split('.').Length < 3 && op.Length == 0)
                {
                        return v.CompareTo(ver) >= 0 && v.CompareTo(PartialUpper(body, ver)) < 0;
                }
                int c = v.CompareTo(ver);
                return op switch
                {
                        ">=" => c >= 0,
                        "<=" => c <= 0,
                        ">" => c > 0,
                        "<" => c < 0,
                        "=" => c == 0,
                        _ => c == 0
                };
        }

        private static bool SatisfiesXRange(Ver v, string body)
        {
                string[] parts = body.Split('.');
                Ver? lower = Ver.Parse(Regex.Replace(body, @"[xX*]", "0"));
                if (lower == null)
                {
                        return true;
                }
                Ver upper;
                int defined = parts.Count((string s) => !s.Equals("x", StringComparison.OrdinalIgnoreCase) && s != "*");
                if (defined <= 1)
                {
                        upper = new Ver { Major = lower.Major + 1, HasMinor = true, HasPatch = true };
                }
                else if (defined == 2)
                {
                        upper = new Ver { Major = lower.Major, Minor = lower.Minor + 1, HasMinor = true, HasPatch = true };
                }
                else
                {
                        upper = new Ver { Major = lower.Major, Minor = lower.Minor, Patch = lower.Patch + 1, HasMinor = true, HasPatch = true };
                }
                return v.CompareTo(lower) >= 0 && v.CompareTo(upper) < 0;
        }

        private static Ver CaretUpper(Ver lo)
        {
                if (lo.Major > 0 || !lo.HasMinor)
                {
                        return new Ver { Major = lo.Major + 1, HasMinor = true, HasPatch = true };
                }
                if (lo.Minor > 0 || !lo.HasPatch)
                {
                        return new Ver { Major = lo.Major, Minor = lo.Minor + 1, HasMinor = true, HasPatch = true };
                }
                return new Ver { Major = lo.Major, Minor = lo.Minor, Patch = lo.Patch + 1, HasMinor = true, HasPatch = true };
        }

        private static Ver TildeUpper(Ver lo)
        {
                if (!lo.HasMinor)
                {
                        return new Ver { Major = lo.Major + 1, HasMinor = true, HasPatch = true };
                }
                return new Ver { Major = lo.Major, Minor = lo.Minor + 1, HasMinor = true, HasPatch = true };
        }

        private static Ver PartialUpper(string body, Ver lo)
        {
                int n = body.Split('.').Length;
                if (n <= 1)
                {
                        return new Ver { Major = lo.Major + 1, HasMinor = true, HasPatch = true };
                }
                return new Ver { Major = lo.Major, Minor = lo.Minor + 1, HasMinor = true, HasPatch = true };
        }

        private static Ver UpperOfPartial(string body, Ver hi)
        {
                int n = body.Split('.').Length;
                if (n <= 1)
                {
                        return new Ver { Major = hi.Major + 1, HasMinor = true, HasPatch = true };
                }
                if (n == 2)
                {
                        return new Ver { Major = hi.Major, Minor = hi.Minor + 1, HasMinor = true, HasPatch = true };
                }
                return new Ver { Major = hi.Major, Minor = hi.Minor, Patch = hi.Patch + 1, HasMinor = true, HasPatch = true };
        }

        /// <summary>比较两个版本号：a&gt;b 返回正数，a&lt;b 返回负数，无法解析返回 0（调用方按“不更新”处理）。</summary>
        public static int CompareVersions(string? a, string? b)
        {
                Ver? va = Ver.Parse(a);
                Ver? vb = Ver.Parse(b);
                if (va == null || vb == null)
                {
                        return 0;
                }
                return va.CompareTo(vb);
        }
}


/// <summary>
/// DSH 升级后 / 启动前的“全方面兼容性检查与修复”。
/// 检查面：
///  1) 环境与版本（目录/git/node24/pnpm/编译产物/DSH 版本/HEAD）；
///  2) bundle 激活一致性（依赖声明了 dsh.bundle 却没进 dsh.profile.bundles）；
///  3) 插件 peer 兼容性（优先用 DSH 自带 evaluatePluginCompatibility）；
///  4) cordis.patch.yml 补丁目标（--dump-config 的 entry not found 精确定位）；
///  5) profiles/**/node_modules 失效 junction/symlink；
///  6) 从插件目录解析 peer/依赖的能力（可选 peer 除外）；
///  7) 插件文本对“上游已改名的 DSH 包”的引用（preset 行 id + 包名；旧包已死且新包已在盘上才算）。
/// 修复面：补回/清理 bundle、迁移已知改名补丁、注释失效补丁、重连/清理失效链接、
/// pnpm 升级 peer 不兼容的 registry 插件、把 DSH 安装内实体以 junction 补进共享
/// node_modules 以补齐缺失 peer、把插件里的改名引用重放成新名，全部先备份再写入，最后重新审计确认。
/// </summary>
public static class DshCompatService
{
        public const string DefaultProfile = "web";

        private static readonly object RegistryCacheLock = new();
        private static readonly Dictionary<string, (DateTime At, RegistryPackageInfo? Info)> RegistryCache =
                new(StringComparer.OrdinalIgnoreCase);

        /// <summary>已知补丁 id 改名：旧 id → 新 id + 配置键映射。</summary>
        private static readonly Dictionary<string, (string NewId, Dictionary<string, string> Keys)> PatchAliases =
                new Dictionary<string, (string, Dictionary<string, string>)>(StringComparer.OrdinalIgnoreCase)
                {
                        ["code-runtime"] = ("ptc-runtime", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                                ["computeMs"] = "timeoutMs",
                                ["maxWallMs"] = "maxTimeoutMs"
                        }),
                        ["code-runtime-worker-thread"] = ("ptc-runtime", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                                ["computeMs"] = "timeoutMs",
                                ["maxWallMs"] = "maxTimeoutMs"
                        })
                };

        /// <summary>已知 DSH 包改名（上游删旧包、发新包，preset 行 id 同步改）：
        /// 引用片段旧 → 新 + 对应的完整包名（用于「旧包已死、新包已存在」闸门）。
        /// 片段同时覆盖 preset 行 id（tool-executor-ptc）与包名短尾（dsh-tool-executor-ptc）。
        /// 与 PatchAliases 的区别：那是一张表改的是启动器自己的补丁层，这里改的是第三方插件的文件。</summary>
        private static readonly List<(string OldToken, string NewToken, string OldPackage, string NewPackage)> PackageRenames = new()
        {
                ("tool-executor-ptc", "tool-registry-ptc",
                        "@deepseek-ai/dsh-tool-executor-ptc", "@deepseek-ai/dsh-tool-registry-ptc")
        };

        /// <summary>DSH 安装自带的 bundle，不属于 profile 依赖，也不应被清理。</summary>
        private static readonly HashSet<string> InstallationBundles = new(StringComparer.OrdinalIgnoreCase)
        {
                "@deepseek-ai/dsh-base",
                "@deepseek-ai/dsh-web-app",
                "@deepseek-ai/dsh-headless",
                "@deepseek-ai/dsh-acp-app",
                "@deepseek-ai/dsh-sdk-app",
                "@deepseek-ai/dsh-sdk-minimal",
                "@deepseek-ai/dsh-experimental-voice-input-bundle",
                "@deepseek-ai/dsh-experimental-agent-team-profile"
        };

        // ============================== 插件管理（锁定停用 / 启停 / 升级 / 豁免 / 卸载） ==============================

        /// <summary>锁定停用持久化路径：profile → 保持停用的插件名列表。
        /// DSH 网页端插件管理 / 市场插件会把 bundle 写回 dsh.profile.bundles，
        /// 启动器审计发现锁定列表中的包被写回时自动移除并提示。</summary>
        public static string PinnedPluginsPath => Path.Combine(ResolveDshHome(), "pinned_plugins.json");

        public static List<string> ReadPinnedInactive(string profile)
        {
            try
            {
                if (!File.Exists(PinnedPluginsPath))
                {
                    return new List<string>();
                }
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(PinnedPluginsPath, Encoding.UTF8));
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(profile, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
                {
                    return new List<string>();
                }
                List<string> result = new();
                foreach (JsonElement e in arr.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.String && e.GetString() is string s && s.Length > 0)
                    {
                        result.Add(s);
                    }
                }
                return result;
            }
            catch
            {
                return new List<string>();
            }
        }

        public static void PinInactive(string profile, string name)
        {
            Dictionary<string, List<string>> all;
            try
            {
                // 同 ExemptPlugin: 解析失败中止, 不以空表覆盖历史锁定
                all = File.Exists(PinnedPluginsPath)
                    ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(PinnedPluginsPath, Encoding.UTF8)) ?? new()
                    : new(StringComparer.Ordinal);
            }
            catch
            {
                return;
            }
            List<string> list = all.TryGetValue(profile, out List<string>? v) ? v : new List<string>();
            if (!list.Contains(name, StringComparer.Ordinal))
            {
                list.Add(name);
            }
            all[profile] = list;
            string json = JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            try
            {
                if (File.Exists(PinnedPluginsPath))
                {
                    File.Copy(PinnedPluginsPath, PinnedPluginsPath + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff"), true);
                }
            }
            catch
            {
            }
            WriteFileAtomic(PinnedPluginsPath, json);
        }

        public static void UnpinInactive(string profile, string name)
        {
            try
            {
                if (!File.Exists(PinnedPluginsPath))
                {
                    return;
                }
                Dictionary<string, List<string>>? all = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(PinnedPluginsPath, Encoding.UTF8));
                if (all != null && all.TryGetValue(profile, out List<string>? list))
                {
                    list.RemoveAll((string x) => x == name);
                    all[profile] = list;
                    WriteFileAtomic(PinnedPluginsPath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                }
            }
            catch
            {
            }
        }

        /// <summary>启用/停用 bundle：增删 dsh.profile.bundles（先备份）。停用写回锁定列表。</summary>
        public static string SetBundleActive(string profile, string name, bool active, Action<string>? log = null)
        {
            string manifest = Path.Combine(ResolveProfileDir(profile), "package.json");
            if (!File.Exists(manifest))
            {
                return "profile package.json 不存在";
            }
            try
            {
                JsonNode? root = JsonNode.Parse(File.ReadAllText(manifest, Encoding.UTF8));
                JsonArray? bundles = root?["dsh"]?["profile"]?["bundles"] as JsonArray;
                if (bundles == null)
                {
                    return "package.json 中没有 dsh.profile.bundles";
                }
                List<string> names = bundles.Select(NodeString).Where((string? s) => !string.IsNullOrEmpty(s)).Select((string? s) => s!).ToList();
                bool changed = false;
                if (active && !names.Contains(name, StringComparer.Ordinal))
                {
                    names.Add(name);
                    changed = true;
                }
                else if (!active)
                {
                    changed = names.RemoveAll((string x) => x == name) > 0;
                }
                if (!changed)
                {
                    return "无需变更";
                }
                string backup = manifest + ".bak-mgr-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(manifest, backup, true);
                JsonArray rebuilt = new();
                foreach (string n in names)
                {
                    rebuilt.Add(n);
                }
                root!["dsh"]!["profile"]!["bundles"] = rebuilt;
                JsonSerializerOptions opt = new() { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
                WriteFileAtomic(manifest, root.ToJsonString(opt) + Environment.NewLine);
                if (active)
                {
                    UnpinInactive(profile, name);
                    log?.Invoke("[插件管理] 已激活 bundle: " + name);
                    return "已激活（DSH 重启后生效）";
                }
                PinInactive(profile, name);
                log?.Invoke("[插件管理] 已停用并锁定 bundle: " + name);
                return "已停用并锁定（DSH 重启后生效；被外部写回时启动器会自动移除）";
            }
            catch (Exception ex)
            {
                return "操作失败: " + ex.Message;
            }
        }

        /// <summary>卸载插件：从 bundles 移除 + pnpm remove（需已停止 DSH）。</summary>
        public static string UninstallPlugin(string profile, string name, Action<string>? log = null)
        {
            string msg = SetBundleActive(profile, name, false, log);
            string dir = ResolveProfileDir(profile);
            (int ExitCode, string StdOut, string StdErr)? r = RunCapture("cmd.exe",
                new[] { "/c", "pnpm", "remove", name }, dir, 600);
            if (r == null)
            {
                return msg + "；pnpm remove 启动失败（插件文件仍在）";
            }
            if (r.Value.ExitCode != 0)
            {
                return msg + "；pnpm remove 失败: " + Tail(r.Value.StdErr.Length > 0 ? r.Value.StdErr : r.Value.StdOut, 400);
            }
            log?.Invoke("[插件管理] 已卸载插件包: " + name);
            return msg + "；插件包已卸载";
        }

        /// <summary>升级插件到最新版（需已停止 DSH）。</summary>
        /// <summary>升级插件到最新版（需已停止 DSH）。先查 registry，升级后读回实际版本，避免“exit 0 但没变”。</summary>
        public static string UpgradePlugin(string profile, string name, Action<string>? log = null)
        {
                if (Toolchain.ResolvePnpmExe() == null)
                {
                        return "未找到 pnpm：无法执行插件升级（已查找 PATH/PNPM_HOME/%APPDATA%\\npm/%LOCALAPPDATA%\\pnpm/node 目录）";
                }
                string dir = ResolveProfileDir(profile);
                string before = ReadInstalledPluginVersion(dir, name) ?? "";
                RegistryPackageInfo? reg = QueryRegistryPackage(name, dir, 30, force: true);
                if (reg == null)
                {
                        return "无法查询 npm registry 最新版（网络异常或 registry 不可达），未执行升级";
                }
                if (reg.GateRange.Length > 0)
                {
                        string dshVersion = GetDshVersion(Toolchain.ResolveDshDir("", allowFullSearch: false) ?? "") ?? "";
                        if (dshVersion.Length > 0 && !SemverUtil.Satisfies(dshVersion, reg.GateRange))
                        {
                                return "最新版 " + reg.Version + " 的 " + reg.GateName + " = " + reg.GateRange
                                        + " 不含当前 DSH " + dshVersion + "，升级会被门禁拒绝";
                        }
                }
                if (before.Length > 0 && SemverUtil.CompareVersions(reg.Version, before) <= 0)
                {
                        return "已是最新版本 " + before + "（registry 无更新）";
                }
                log?.Invoke("[插件管理] pnpm add " + name + "@latest（registry 最新 " + reg.Version + "）...");
                (int ExitCode, string StdOut, string StdErr)? r = RunCapture("cmd.exe",
                        new[] { "/c", "pnpm", "add", name + "@latest", PnpmFetchTimeoutArg }, dir, 900);
                if (r == null || r.Value.ExitCode != 0)
                {
                        log?.Invoke("[插件管理] 默认 registry 失败，改用 registry.npmmirror.com 重试 ...");
                        (int ExitCode, string StdOut, string StdErr)? r2 = RunCapture("cmd.exe",
                                new[] { "/c", "pnpm", "add", name + "@latest", PnpmFetchTimeoutArg,
                                        "--registry=https://registry.npmmirror.com" }, dir, 900);
                        if (r2 == null || r2.Value.ExitCode != 0)
                        {
                                string tail = Tail((r?.StdErr?.Length ?? 0) > 0 ? r!.Value.StdErr : (r?.StdOut ?? ""), 500);
                                if (string.IsNullOrEmpty(tail) && r2 != null)
                                {
                                        tail = Tail(r2.Value.StdErr.Length > 0 ? r2.Value.StdErr : r2.Value.StdOut, 500);
                                }
                                return "升级失败（默认 registry 与 npmmirror 均失败）: " + tail;
                        }
                        r = r2;
                }
                string after = ReadInstalledPluginVersion(dir, name) ?? "";
                if (after.Length == 0)
                {
                        return "升级命令已执行，但读不到安装版本（node_modules 可能未生成）";
                }
                if (before.Length > 0 && string.Equals(after, before, StringComparison.Ordinal))
                {
                        return "升级未生效：pnpm 返回成功，但版本仍为 " + after + "（请检查 registry/缓存）";
                }
                return "已升级 " + (before.Length > 0 ? before + " → " : "→ ") + after;
        }

        /// <summary>
        /// 安装本地插件：支持“目录”与“.tgz”两种来源。
        /// 目录会先 pnpm pack 到 ~/.dsh/packages（稳定快照，避免依赖开发目录）；失败则回退直接 file: 目录。
        /// 安装成功后，若包声明了 dsh.bundle，则自动加入 profile 的 bundles 激活表。
        /// 全程使用解析到的 pnpm / profile 目录，不依赖固定盘符，其他电脑同样可用。
        /// </summary>
        public static string InstallLocalPlugin(string profile, string sourcePath, Action<string>? log = null)
        {
                if (Toolchain.ResolvePnpmExe() == null)
                {
                        return "未找到 pnpm：无法安装本地插件（已查找 PATH/PNPM_HOME/%APPDATA%\\npm/%LOCALAPPDATA%\\pnpm/node 目录）";
                }
                string src = (sourcePath ?? "").Trim().Trim('"');
                if (src.Length == 0)
                {
                        return "未选择插件目录或 .tgz 文件";
                }
                try
                {
                        src = Path.GetFullPath(src);
                }
                catch (Exception ex)
                {
                        return "路径无效: " + ex.Message;
                }
                bool isDir = Directory.Exists(src);
                bool isTgz = File.Exists(src) && (src.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
                        || src.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase));
                if (!isDir && !isTgz)
                {
                        return "本地插件不存在或不是目录/.tgz: " + src;
                }

                string dir = ResolveProfileDir(profile);
                string packagesDir = Path.Combine(ResolveDshHome(), "packages");
                string? packTemp = null;
                string spec;
                string? packageName = null;
                string? packageVersion = null;
                try
                {
                        if (isDir)
                        {
                                (string? n, string? v) = ReadPackageIdentity(src);
                                if (string.IsNullOrEmpty(n))
                                {
                                        return "插件目录缺少可读的 package.json（name 为空）: " + src;
                                }
                                packageName = n;
                                packageVersion = v;
                                string safeName = n.Replace('/', '-').Replace('\\', '-');
                                packTemp = Path.Combine(Path.GetTempPath(), "LlamaDSH_pack_" + Guid.NewGuid().ToString("N"));
                                Directory.CreateDirectory(packTemp);
                                log?.Invoke("[插件安装] 打包 " + n + "@" + (v ?? "?") + " ...");
                                (int ExitCode, string StdOut, string StdErr)? pack = RunCapture("cmd.exe",
                                        new[] { "/c", "pnpm", "pack", "--pack-destination", packTemp }, src, 600);
                                string? tgz = null;
                                try
                                {
                                        tgz = Directory.GetFiles(packTemp, "*.tgz").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                                }
                                catch
                                {
                                }
                                if (pack == null || pack.Value.ExitCode != 0 || tgz == null)
                                {
                                        // 常见于另一台电脑没有安装 devDependencies：prepack 里的 tsc 不存在。
                                        // 不退化成“直接 file: 目录”（会踩 profile 里旧 tgz 缺失/再次触发 build），
                                        // 而是复制一份源码、去掉 prepack/prepare 后用 pnpm pack 生成稳定 tgz。
                                        log?.Invoke("[插件安装] pnpm pack 失败，尝试无构建脚本打包: " + Tail(pack?.StdErr ?? "", 300));
                                        try
                                        {
                                                if (Directory.Exists(packTemp))
                                                {
                                                        foreach (string f in Directory.GetFiles(packTemp))
                                                        {
                                                                File.Delete(f);
                                                        }
                                                }
                                        }
                                        catch
                                        {
                                        }
                                        tgz = TryPackStagedPackage(src, packTemp, n, v, log);
                                }
                                if (tgz == null)
                                {
                                        // 最后兜底：直接安装目录。若 profile 里已有同名旧声明，下面的 remove 会先清掉。
                                        string? missingEntry = MissingBuildEntry(src);
                                        if (missingEntry != null)
                                        {
                                                return "插件目录缺少构建产物 " + missingEntry + "：请先在源目录执行 pnpm install && pnpm build，再重新安装。";
                                        }
                                        log?.Invoke("[插件安装] 无构建脚本打包仍失败，回退直接安装目录");
                                        spec = "file:" + src.Replace('\\', '/');
                                }
                                else
                                {
                                        Directory.CreateDirectory(packagesDir);
                                        string version = string.IsNullOrWhiteSpace(v) ? "0.0.0" : v;
                                        string dest = Path.Combine(packagesDir, safeName + "-" + version + ".tgz");
                                        File.Copy(tgz, dest, true);
                                        spec = "file:" + dest.Replace('\\', '/');
                                        log?.Invoke("[插件安装] 已生成稳定安装包: " + dest);
                                }
                        }
                        else
                        {
                                (string? n, string? v) = ReadTarballIdentity(src);
                                packageName = n;
                                packageVersion = v;
                                Directory.CreateDirectory(packagesDir);
                                string dest = Path.Combine(packagesDir, Path.GetFileName(src));
                                if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                                {
                                        File.Copy(src, dest, true);
                                }
                                spec = "file:" + dest.Replace('\\', '/');
                                log?.Invoke("[插件安装] 使用本地包: " + dest);
                        }

                        string manifest = Path.Combine(dir, "package.json");
                        string lockFile = Path.Combine(dir, "pnpm-lock.yaml");
                        string manifestBackup = File.Exists(manifest) ? File.ReadAllText(manifest) : "";
                        string lockBackup = File.Exists(lockFile) ? File.ReadAllText(lockFile) : "";
                        Dictionary<string, string> before = ReadDependencies(dir);

                        // 关键：profile 里可能残留指向已删除旧 tgz 的同名依赖（另一台电脑的实测 ENOENT）。
                        // 同名旧 spec 与新 spec 不一致时先 pnpm remove，再 add，避免 pnpm 解析旧 tarball。
                        if (!string.IsNullOrEmpty(packageName)
                                && before.TryGetValue(packageName, out string? oldSpec)
                                && !string.Equals(oldSpec, spec, StringComparison.OrdinalIgnoreCase))
                        {
                                log?.Invoke("[插件安装] 清理同名旧依赖 " + packageName + "（原 " + oldSpec + "）...");
                                (int ExitCode, string StdOut, string StdErr)? rm = RunCapture("cmd.exe",
                                        new[] { "/c", "pnpm", "remove", packageName }, dir, 300);
                                if (rm == null || rm.Value.ExitCode != 0)
                                {
                                        log?.Invoke("[插件安装] 清理旧依赖失败: " + Tail(rm?.StdErr ?? "", 300));
                                }
                                before = ReadDependencies(dir);
                        }

                        log?.Invoke("[插件安装] pnpm add " + spec + " ...");
                        (int ExitCode, string StdOut, string StdErr)? r = RunCapture("cmd.exe",
                                new[] { "/c", "pnpm", "add", spec, PnpmFetchTimeoutArg }, dir, 900);
                        if (r == null || r.Value.ExitCode != 0)
                        {
                                // 失败回滚 package.json / lock，避免留下半安装状态。
                                try
                                {
                                        if (manifestBackup.Length > 0) File.WriteAllText(manifest, manifestBackup);
                                        if (lockBackup.Length > 0) File.WriteAllText(lockFile, lockBackup);
                                }
                                catch
                                {
                                }
                                string tail = Tail(r?.StdErr ?? "", 600);
                                if (string.IsNullOrEmpty(tail)) tail = Tail(r?.StdOut ?? "", 600);
                                return "本地插件安装失败: " + tail;
                        }

                        Dictionary<string, string> after = ReadDependencies(dir);
                        string? installed = packageName;
                        if (string.IsNullOrEmpty(installed))
                        {
                                // 同名插件升级时依赖键不变，但 spec 会变；两者任一变化都算本次安装目标。
                                installed = after.FirstOrDefault((KeyValuePair<string, string> kv) =>
                                        !before.ContainsKey(kv.Key) || !string.Equals(before[kv.Key], kv.Value, StringComparison.Ordinal)).Key;
                        }
                        if (string.IsNullOrEmpty(installed))
                        {
                                return "安装命令成功，但未识别出新增/变化的包名（可能已安装同一版本）。请在插件列表点刷新确认。";
                        }

                        string installedPj = Path.Combine(dir, "node_modules",
                                installed.Replace('/', Path.DirectorySeparatorChar), "package.json");
                        bool hasBundle = false;
                        string installedVersion = "";
                        try
                        {
                                if (File.Exists(installedPj))
                                {
                                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(installedPj, Encoding.UTF8));
                                        installedVersion = doc.RootElement.TryGetProperty("version", out JsonElement ve) ? (ve.GetString() ?? "") : "";
                                        hasBundle = doc.RootElement.TryGetProperty("dsh", out JsonElement dsh)
                                                && dsh.TryGetProperty("bundle", out _);
                                }
                        }
                        catch
                        {
                        }

                        string bundleMsg;
                        if (hasBundle)
                        {
                                bundleMsg = SetBundleActive(profile, installed, true, log);
                        }
                        else
                        {
                                bundleMsg = "已作为普通依赖安装，但包内没有 dsh.bundle，未加入 profile bundles";
                        }
                        log?.Invoke("[插件安装] " + installed + " 完成: " + bundleMsg);
                        return "已安装 " + installed + (installedVersion.Length > 0 ? "@" + installedVersion : "")
                                + "（" + spec + "）；" + bundleMsg + "。请重启 DSH 生效。";
                }
                catch (Exception ex)
                {
                        return "本地插件安装异常: " + ex.Message;
                }
                finally
                {
                        if (packTemp != null)
                        {
                                try { Directory.Delete(packTemp, true); } catch { }
                        }
                }
        }

        private static (string? Name, string? Version) ReadPackageIdentity(string dir)
        {
                try
                {
                        string pj = Path.Combine(dir, "package.json");
                        if (!File.Exists(pj))
                        {
                                return (null, null);
                        }
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(pj, Encoding.UTF8));
                        string name = doc.RootElement.TryGetProperty("name", out JsonElement ne) ? (ne.GetString() ?? "") : "";
                        string version = doc.RootElement.TryGetProperty("version", out JsonElement ve) ? (ve.GetString() ?? "") : "";
                        return (name, version);
                }
                catch
                {
                        return (null, null);
                }
        }

        /// <summary>读取 .tgz 内 package/package.json 的 name/version；用于旧依赖清理与安装结果识别。</summary>
        private static (string? Name, string? Version) ReadTarballIdentity(string tgzPath)
        {
                try
                {
                        using FileStream fs = File.OpenRead(tgzPath);
                        using GZipStream gz = new(fs, CompressionMode.Decompress);
                        using TarReader reader = new(gz);
                        TarEntry? entry;
                        while ((entry = reader.GetNextEntry()) != null)
                        {
                                string entryName = entry.Name.Replace('\\', '/');
                                if (!entryName.EndsWith("package.json", StringComparison.OrdinalIgnoreCase)
                                        || (entryName != "package.json" && !entryName.EndsWith("/package.json", StringComparison.OrdinalIgnoreCase)))
                                {
                                        continue;
                                }
                                // 只接受包根目录的 package.json（package/package.json），忽略嵌套示例。
                                if (entryName.Count((char c) => c == '/') > 1)
                                {
                                        continue;
                                }
                                using Stream? stream = entry.DataStream;
                                if (stream == null)
                                {
                                        continue;
                                }
                                // .tgz 里的 package.json 也可能带 BOM；JsonDocument.Parse(Stream) 不做 BOM 检测，
                                // 必须经 StreamReader（detectEncodingFromByteOrderMarks）中转一次。
                                using StreamReader sr = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                                using JsonDocument doc = JsonDocument.Parse(sr.ReadToEnd());
                                string name = doc.RootElement.TryGetProperty("name", out JsonElement ne) ? (ne.GetString() ?? "") : "";
                                string version = doc.RootElement.TryGetProperty("version", out JsonElement ve) ? (ve.GetString() ?? "") : "";
                                return (name, version);
                        }
                }
                catch
                {
                }
                return (null, null);
        }

        /// <summary>目录插件的 package.json main 指向的文件是否存在（用于提前发现未 build 的源码）。</summary>
        private static string? MissingBuildEntry(string dir)
        {
                try
                {
                        string pj = Path.Combine(dir, "package.json");
                        if (!File.Exists(pj))
                        {
                                return null;
                        }
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(pj, Encoding.UTF8));
                        if (!doc.RootElement.TryGetProperty("main", out JsonElement me))
                        {
                                return null;
                        }
                        string main = me.GetString() ?? "";
                        if (string.IsNullOrWhiteSpace(main))
                        {
                                return null;
                        }
                        string full = Path.Combine(dir, main.Replace('/', Path.DirectorySeparatorChar));
                        return File.Exists(full) ? null : main;
                }
                catch
                {
                        return null;
                }
        }

        private static readonly HashSet<string> PackIgnoredNames = new(StringComparer.OrdinalIgnoreCase)
        {
                "node_modules", ".git", ".pnpm", ".pnpm-store", ".svn", "tests", "test", "docs", "scripts",
                ".github", ".vscode", ".idea", "coverage", "__pycache__", "pnpm-lock.yaml", "pnpm-workspace.yaml",
                ".npmrc", ".gitignore"
        };

        /// <summary>
        /// 没有 devDependencies（另一台电脑常见）时，pnpm pack 会在 prepack 的 tsc 处失败。
        /// 复制一份插件运行所需文件到临时目录，去掉 prepack/prepare/postinstall 后再 pack，
        /// 从而保留 dist 等已构建产物，得到可安装的稳定 tgz。
        /// </summary>
        private static string? TryPackStagedPackage(string sourceDir, string outDir, string name, string? version, Action<string>? log)
        {
                string stage = Path.Combine(Path.GetTempPath(), "LlamaDSH_packstage_" + Guid.NewGuid().ToString("N"));
                try
                {
                        Directory.CreateDirectory(stage);
                        Directory.CreateDirectory(outDir);
                        string sourcePj = Path.Combine(sourceDir, "package.json");
                        JsonNode? rootNode = JsonNode.Parse(File.ReadAllText(sourcePj, Encoding.UTF8));
                        if (rootNode is not JsonObject root)
                        {
                                return null;
                        }
                        string? missingEntry = MissingBuildEntry(sourceDir);
                        if (missingEntry != null)
                        {
                                log?.Invoke("[插件安装] 插件目录缺少构建产物 " + missingEntry + "，无法在没有 devDependencies 的机器上打包；请先在源目录执行 pnpm install && pnpm build");
                                return null;
                        }
                        List<string> entries = new();
                        if (root["files"] is JsonArray files)
                        {
                                foreach (JsonNode? f in files)
                                {
                                        string item = f?.ToString() ?? "";
                                        if (item.Length > 0)
                                        {
                                                entries.Add(item.Replace('\\', '/').TrimStart('.', '/'));
                                        }
                                }
                        }
                        else
                        {
                                foreach (string entry in Directory.GetFileSystemEntries(sourceDir))
                                {
                                        string leaf = Path.GetFileName(entry);
                                        if (!PackIgnoredNames.Contains(leaf))
                                        {
                                                entries.Add(leaf);
                                        }
                                }
                        }
                        foreach (string entry in entries.Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                                CopyPath(Path.Combine(sourceDir, entry), Path.Combine(stage, entry), PackIgnoredNames);
                        }
                        // package.json 与 bundle patch 必须在，即使 files 没列。
                        CopyPath(sourcePj, Path.Combine(stage, "package.json"), null);
                        string? patch = root["dsh"]?["bundle"]?["patch"]?.ToString();
                        if (!string.IsNullOrEmpty(patch))
                        {
                                string rel = patch.Replace('\\', '/').TrimStart('.', '/');
                                CopyPath(Path.Combine(sourceDir, rel), Path.Combine(stage, rel), PackIgnoredNames);
                        }

                        JsonNode? stagedNode = JsonNode.Parse(File.ReadAllText(Path.Combine(stage, "package.json"), Encoding.UTF8));
                        if (stagedNode is JsonObject staged && staged["scripts"] is JsonObject scripts)
                        {
                                foreach (string script in new[] { "prepack", "prepare", "postinstall" })
                                {
                                        scripts.Remove(script);
                                }
                                if (scripts.Count == 0)
                                {
                                        staged.Remove("scripts");
                                }
                                File.WriteAllText(Path.Combine(stage, "package.json"),
                                        staged.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                        }
                        log?.Invoke("[插件安装] 无构建脚本打包 " + name + "@" + (version ?? "?") + " ...");
                        (int ExitCode, string StdOut, string StdErr)? pack = RunCapture("cmd.exe",
                                new[] { "/c", "pnpm", "pack", "--pack-destination", outDir }, stage, 300);
                        if (pack == null || pack.Value.ExitCode != 0)
                        {
                                log?.Invoke("[插件安装] 无构建脚本打包失败: " + Tail(pack?.StdErr ?? "", 300));
                                return null;
                        }
                        return Directory.GetFiles(outDir, "*.tgz").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                }
                catch (Exception ex)
                {
                        log?.Invoke("[插件安装] 无构建脚本打包异常: " + ex.Message);
                        return null;
                }
                finally
                {
                        try { Directory.Delete(stage, true); } catch { }
                }
        }

        private static void CopyPath(string source, string dest, HashSet<string>? ignored)
        {
                try
                {
                        if (File.Exists(source))
                        {
                                string? parent = Path.GetDirectoryName(dest);
                                if (!string.IsNullOrEmpty(parent))
                                {
                                        Directory.CreateDirectory(parent);
                                }
                                File.Copy(source, dest, true);
                                return;
                        }
                        if (!Directory.Exists(source))
                        {
                                return;
                        }
                        Directory.CreateDirectory(dest);
                        foreach (string entry in Directory.GetFileSystemEntries(source))
                        {
                                string leaf = Path.GetFileName(entry);
                                if (ignored != null && ignored.Contains(leaf))
                                {
                                        continue;
                                }
                                CopyPath(entry, Path.Combine(dest, leaf), ignored);
                        }
                }
                catch
                {
                }
        }

        private static Dictionary<string, string> ReadDependencies(string profileDir)
        {
                Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
                try
                {
                        string pj = Path.Combine(profileDir, "package.json");
                        if (!File.Exists(pj))
                        {
                                return map;
                        }
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(pj, Encoding.UTF8));
                        if (doc.RootElement.TryGetProperty("dependencies", out JsonElement deps) && deps.ValueKind == JsonValueKind.Object)
                        {
                                foreach (JsonProperty p in deps.EnumerateObject())
                                {
                                        map[p.Name] = p.Value.GetString() ?? "";
                                }
                        }
                }
                catch
                {
                }
                return map;
        }

        /// <summary>
        /// 修复后仍不兼容、且未被豁免的已装插件 —— 即“需要用户决定是否放行”的候选。
        /// 工具不代替用户接受风险：修复只做能自动做的事，放行（写精确版本豁免）必须由用户逐次确认。
        /// </summary>
        public static List<DshPluginInfo> ExemptCandidates(DshCompatReport report)
        {
                return report.Plugins
                        .Where((DshPluginInfo p) => p.Installed && p.Compatible == false && !p.Exempted)
                        .ToList();
        }

        /// <summary>
        /// 原子写文本文件: 先写同目录 .tmp-atomic 再 File.Replace/Move。
        /// 进程被杀/断电时不会留下截断的目标文件(修复类写回的第一安全属性)。
        /// </summary>
        internal static void WriteFileAtomic(string path, string content)
        {
            // 唯一 tmp 名: 固定名下两个并发写者会互相截断对方的 tmp,
            // 随后 File.Replace 把半截 JSON "原子地"写进目标
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp-atomic";
            try
            {
                File.WriteAllText(tmp, content, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Replace(tmp, path, null);
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>写入版本豁免（compatibility.json）：name@version → dsh 版本。</summary>
        public static string ExemptPlugin(string profile, string name, string version, string dshVersion)
        {
            string path = Path.Combine(ResolveProfileDir(profile), "compatibility.json");
            Dictionary<string, List<string>> map;
            try
            {
                // 损坏文件静默清空重写会丢光历史豁免: 解析失败直接中止
                map = File.Exists(path)
                    ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(path, Encoding.UTF8)) ?? new()
                    : new(StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                return "豁免写入已中止（compatibility.json 解析失败，文件可能已损坏：" + ex.Message + "）";
            }
            string key = name + "@" + version;
            List<string> versions = map.TryGetValue(key, out List<string>? v) ? v : new List<string>();
            if (!versions.Contains(dshVersion, StringComparer.Ordinal))
            {
                versions.Add(dshVersion);
            }
            map[key] = versions;
            // 放行是不可逆的授权动作：写入前必须留备份，备份失败就中止（不拿“写入成功”赌）
            string backup = "";
            if (File.Exists(path))
            {
                try
                {
                    backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                    File.Copy(path, backup, true);
                }
                catch (Exception ex)
                {
                    return "豁免写入已中止（无法备份 compatibility.json：" + ex.Message + "）";
                }
            }
            WriteFileAtomic(path, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return "已豁免 " + key + " @ dsh " + dshVersion
                + (backup.Length > 0 ? "（改前已备份 " + Path.GetFileName(backup) + "）" : "");
        }

        // ============================== 基础路径/工具 ==============================

        public static string ResolveDshHome()
        {
                string? env = Environment.GetEnvironmentVariable("DSH_HOME");
                if (!string.IsNullOrWhiteSpace(env))
                {
                        return env.Trim().Trim('"');
                }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
        }

        public static string ResolveProfileDir(string profile)
        {
                string name = string.IsNullOrWhiteSpace(profile) ? DefaultProfile : profile.Trim();
                return Path.Combine(ResolveDshHome(), "profiles", name);
        }

        /// <summary>读取 profile 的 node_modules 里插件实际安装版本（升级后用于校验 exit 0 是否真的生效）。</summary>
        public static string? ReadInstalledPluginVersion(string profileDir, string name)
        {
                try
                {
                        string pj = Path.Combine(profileDir, "node_modules",
                                name.Replace('/', Path.DirectorySeparatorChar), "package.json");
                        if (!File.Exists(pj))
                        {
                                return null;
                        }
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(pj, Encoding.UTF8));
                        return doc.RootElement.TryGetProperty("version", out JsonElement v) ? v.GetString() : null;
                }
                catch
                {
                        return null;
                }
        }

        public static string? GetDshVersion(string dshDir)
        {
                foreach (string candidate in new[]
                {
                        Path.Combine(dshDir, "apps", "cli", "package.json"),
                        Path.Combine(dshDir, "package.json")
                })
                {
                        try
                        {
                                if (!File.Exists(candidate))
                                {
                                        continue;
                                }
                                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(candidate, Encoding.UTF8));
                                if (doc.RootElement.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String)
                                {
                                        string? s = v.GetString();
                                        if (!string.IsNullOrWhiteSpace(s))
                                        {
                                                return s;
                                        }
                                }
                        }
                        catch
                        {
                        }
                }
                return null;
        }

        public static string? ResolveNodeExe()
        {
                // 统一由 Toolchain 解析：Program Files / nvm / scoop / winget / PATH 都覆盖，且校验 v24+。
                return Toolchain.ResolveNode24Exe();
        }

        private static (int ExitCode, string StdOut, string StdErr)? RunCapture(string fileName, IEnumerable<string> args, string? workDir, int timeoutSec)
        {
                try
                {
                        ProcessStartInfo psi = new ProcessStartInfo
                        {
                                FileName = fileName,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true,
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                StandardOutputEncoding = Encoding.UTF8,
                                StandardErrorEncoding = Encoding.UTF8
                        };
                        if (!string.IsNullOrEmpty(workDir))
                        {
                                psi.WorkingDirectory = workDir;
                        }
                        foreach (string a in args)
                        {
                                psi.ArgumentList.Add(a);
                        }
                        // 不同机器 node/pnpm/git 不在 PATH 时，cmd /c pnpm 会直接失败；这里统一补齐。
                        Toolchain.AugmentPath(psi);
                        using Process? p = Process.Start(psi);
                        if (p == null)
                        {
                                return null;
                        }
                        StringBuilder stdout = new StringBuilder();
                        StringBuilder stderr = new StringBuilder();
                        p.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
                        p.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        if (!p.WaitForExit(Math.Max(5, timeoutSec) * 1000))
                        {
                                try { p.Kill(true); } catch { }
                                // 等 async 输出回调随进程终止落定, 再读 StringBuilder;
                                // 必须限时: 无参 WaitForExit 在孙进程继承管道句柄时永不返回。
                                p.WaitForExit(5000);
                                return (-1, stdout.ToString(), "timeout");
                        }
                        p.WaitForExit(3000); // 同上: 限时等输出落定, 不无限吊死
                        return (p.ExitCode, stdout.ToString(), stderr.ToString());
                }
                catch (Exception ex)
                {
                        return (-1, "", ex.Message);
                }
        }

        private static bool CommandAvailable(string command, string workDir)
        {
                try
                {
                        (int ExitCode, string StdOut, string StdErr)? r = RunCapture("cmd.exe", new[] { "/c", command }, workDir, 20);
                        return r.HasValue && r.Value.ExitCode == 0;
                }
                catch
                {
                        return false;
                }
        }

        // ============================== 审计入口 ==============================

        public static DshCompatReport Audit(string dshDir, string profile, Action<string>? log = null, bool includeDumpConfig = true)
        {
                DshCompatReport r = new DshCompatReport
                {
                        DshDir = (dshDir ?? "").Trim().Trim('"'),
                        Profile = string.IsNullOrWhiteSpace(profile) ? DefaultProfile : profile.Trim()
                };
                if (r.DshDir.Length == 0)
                {
                        // 不写死盘符：按状态文件/Running 进程/profile junction/常见位置快速探测。
                        r.DshDir = Toolchain.ResolveDshDir("", allowFullSearch: false) ?? "";
                }
                r.ProfileDir = ResolveProfileDir(r.Profile);
                r.ProfileManifestPath = Path.Combine(r.ProfileDir, "package.json");
                r.PatchFilePath = Path.Combine(r.ProfileDir, "cordis.patch.yml");

                try
                {
                        r.DshDirExists = Directory.Exists(r.DshDir);
                        if (!r.DshDirExists)
                        {
                                if (r.DshDir.Length == 0)
                                {
                                        r.Add(DshCompatLevel.Error, "环境", "未找到 DSH 安装目录",
                                                "请在“DSH 项目目录”填写实际路径，或点“🔍 自动检索”（启动器也会按状态文件/运行进程/profile 链接/常见位置探测）");
                                }
                                else
                                {
                                        r.Add(DshCompatLevel.Error, "环境", "DSH 目录不存在", r.DshDir);
                                }
                                return r;
                        }
                        log?.Invoke("[兼容] DSH 目录: " + r.DshDir);
                        r.GitRepo = Directory.Exists(Path.Combine(r.DshDir, ".git"));
                        r.DshVersion = GetDshVersion(r.DshDir) ?? "(未知)";
                        r.Head = DshMaintenance.GetGitHead(r.DshDir) ?? "";
                        r.BinBuilt = File.Exists(Path.Combine(r.DshDir, "apps", "cli", "lib", "bin.js"));
                        r.Node24Ok = Toolchain.ResolveNode24Exe() != null;
                        r.PnpmOk = Toolchain.ResolvePnpmExe() != null && CommandAvailable("pnpm --version", r.DshDir);
                        log?.Invoke("[兼容] 版本 " + r.DshVersion + " · HEAD " + Short(r.Head) + " · node24=" + (r.Node24Ok ? "OK" : "缺失") + " · pnpm=" + (r.PnpmOk ? "OK" : "缺失") + " · 编译产物=" + (r.BinBuilt ? "OK" : "缺失"));

                        if (!r.GitRepo)
                        {
                                r.Add(DshCompatLevel.Info, "环境", "DSH 目录不是 git 仓库", "跳过 git 版本对比；仅做静态检查（npx 模式不受影响）");
                        }
                        if (!r.Node24Ok)
                        {
                                r.Add(DshCompatLevel.Error, "环境", "未找到 node24",
                                        Toolchain.ResolveNodeExe(require24: false) is string anyNode
                                                ? "当前 node: " + anyNode + "（DSH/pnpm11 必须使用 v24+；请安装 node24 或把它加入 PATH）"
                                                : "已查找 Program Files / nvm / scoop / winget / PATH，均未找到 node.exe（DSH/pnpm11 必须使用 v24+）");
                        }
                        if (!r.PnpmOk)
                        {
                                r.Add(DshCompatLevel.Warning, "环境", "pnpm 不可用",
                                        "无法安装/修复插件依赖；请安装 pnpm 或把它加入 PATH（启动器也会查找 %APPDATA%\\npm、%LOCALAPPDATA%\\pnpm、node 目录）", false, "");
                        }
                        if (!r.BinBuilt)
                        {
                                r.Add(DshCompatLevel.Warning, "环境", "未找到编译产物 apps/cli/lib/bin.js", "重启启动器会自动触发全量重建", false, "");
                        }
                        if (!Directory.Exists(r.ProfileDir))
                        {
                                r.Add(DshCompatLevel.Error, "配置", "profile 目录不存在", r.ProfileDir);
                                return r;
                        }

                        // 1) manifest / bundle 激活
                        AuditManifestAndBundles(r, log);

                        // 2) dump-config 与插件探针是两个相互独立的 node 子进程，并行跑——
                        //    串行时它们是插件扫描里最大的两个固定耗时点。子进程结果先落纯数据，
                        //    回到主线程再合并进 report（后台任务只读 r，不产生竞态）。
                        DumpData dump = new DumpData();
                        Task<DumpData>? dumpTask = (includeDumpConfig && r.BinBuilt && r.Node24Ok)
                                ? Task.Run(() => RunDumpConfigCore(r, log))
                                : null;
                        Task<ProbeData?> probeTask = (r.BinBuilt && r.Node24Ok)
                                ? Task.Run(() => RunNodeProbeCore(r, log))
                                : null;
                        if (dumpTask != null)
                        {
                                dump = MergeDumpConfig(r, dumpTask.GetAwaiter().GetResult(), log);
                        }
                        else if (includeDumpConfig && !r.BinBuilt)
                        {
                                r.Add(DshCompatLevel.Info, "补丁", "跳过 --dump-config", "编译产物缺失，无法离线合成配置树");
                        }

                        // 3) cordis.patch.yml 静态检查（结合 dead id）
                        AuditPatchFile(r, dump, log);

                        // 3b) 插件行 inject 永不解析（fiber 永久 pending）+ bundle 补丁裸 id 静默失效
                        AuditInject(r, dump, log);
                        AuditBundlePatchRows(r, dump, log);

                        // 3b.2) bundle 层失效条目修复就绪 → 升级「存在 N 条失效补丁目标」聚合警告的
                        // 可修复态（AuditPatchFile 里它只按 profile 层的 PatchIssues 判定，而用户机器上
                        // 这 6 条全来自 bundle 层——不升级就会一直显示「可修复 0」）
                        if (r.BundlePatchFixes.Count > 0)
                        {
                                DshCompatItem? agg = r.Items.FirstOrDefault(delegate (DshCompatItem i)
                                {
                                        return i.Category == "补丁"
                                                && i.Title.StartsWith("存在 ", StringComparison.Ordinal)
                                                && i.Title.EndsWith(" 条失效补丁目标", StringComparison.Ordinal);
                                });
                                if (agg != null && !agg.Repairable)
                                {
                                        agg.Repairable = true;
                                        agg.Repair = "已知改名自动迁移；profile 层失效非 insert 条目整体注释；bundle 层失效条目整块注释（均先备份 .bak-compat-*）";
                                }
                        }

                        // 4) 插件 peer 兼容 + 解析
                        AuditPlugins(r, log, probeTask?.GetAwaiter().GetResult());

                        // 4b) 插件文本仍引用被上游改名/删除的 DSH 包（preset 行永不 start →
                        //     该 preset 的每次新建会话被拒）。插件更新/重装/插件环境快照恢复会把
                        //     改名重放冲掉，所以每次审计重扫；已打过的补丁行（含标记）不再复现。
                        AuditPresetRenames(r, log);

                        // 5) node_modules 失效链接
                        AuditLinks(r, log);

                        // 6) dsh-market 日志：历史更新失败 / 回滚 / 反复停用失败
                        AuditMarketLog(r, log);

                        // 7) 升级预检：缓存里的最新版会不会被门禁拒绝 / 带入已删除依赖
                        AuditUpdatePreview(r, log);

                        log?.Invoke("[兼容] 检查完成：错误 " + r.ErrorCount + " · 警告 " + r.WarningCount + " · 可修复 " + r.RepairableCount);
                }
                catch (Exception ex)
                {
                        r.Add(DshCompatLevel.Error, "检查器", "兼容性检查异常终止", ex.Message);
                }
                return r;
        }

        private static string Short(string? head)
        {
                if (string.IsNullOrEmpty(head))
                {
                        return "(无)";
                }
                return head.Length >= 7 ? head.Substring(0, 7) : head;
        }

        // ============================== dump-config ==============================

        private sealed class DumpData
        {
                public bool Ran;
                public int ExitCode = -1;
                public string StdOut = "";
                public string StdErr = "";
                /// <summary>子进程没跑起来时的说明（MergeDumpConfig 落成 report 警告）。</summary>
                public string SpawnMessage = "";
                /// <summary>非零退出码时的 stderr 尾部（MergeDumpConfig 落成 report 错误）。</summary>
                public string ExitFailureDetail = "";
                public HashSet<string> EntryIds = new(StringComparer.Ordinal);
                /// <summary>合成树里的每个 loader 行：(行 id, 模块名 name)。字面 disabled: true 的行不入内。</summary>
                public List<(string RowId, string ModuleName)> Rows = new();
                public HashSet<string> DeadPatchIds = new(StringComparer.Ordinal);
                public HashSet<string> NameMismatchIds = new(StringComparer.Ordinal);
                public List<string> BundleWarnings = new();
        }

        /// <summary>跑 --dump-config 子进程（纯数据，不碰 report）：失败信息写进 DumpData，由 MergeDumpConfig 落到 report。</summary>
        private static DumpData RunDumpConfigCore(DshCompatReport r, Action<string>? log)
        {
                DumpData d = new DumpData();
                string bin = Path.Combine(r.DshDir, "apps", "cli", "lib", "bin.js");
                string? node = ResolveNodeExe();
                if (!File.Exists(bin) || node == null)
                {
                        return d;
                }
                log?.Invoke("[兼容] 运行 --dump-config 合成配置树 ...");
                (int ExitCode, string StdOut, string StdErr)? res = RunCapture(node,
                        new[] { bin, "--profile", r.Profile, "--dump-config" }, r.DshDir, 180);
                if (!res.HasValue)
                {
                        d.SpawnMessage = "node 进程启动失败；跳过补丁目标检查";
                        return d;
                }
                d.Ran = true;
                d.ExitCode = res.Value.ExitCode;
                d.StdOut = res.Value.StdOut ?? "";
                d.StdErr = res.Value.StdErr ?? "";
                if (d.ExitCode != 0)
                {
                        d.ExitFailureDetail = Tail(d.StdErr, 1200);
                }
                ParseDumpOutput(d);
                return d;
        }

        /// <summary>把 DumpData 的结果落进 report（与拆分前 RunDumpConfig 对 report 的副作用一一对应）。</summary>
        private static DumpData MergeDumpConfig(DshCompatReport r, DumpData d, Action<string>? log)
        {
                if (!d.Ran)
                {
                        if (d.SpawnMessage.Length > 0)
                        {
                                r.Add(DshCompatLevel.Warning, "补丁", "--dump-config 无法启动", d.SpawnMessage);
                        }
                        return d;
                }
                r.DumpConfigRan = true;
                r.DumpConfigExitCode = d.ExitCode;
                r.DumpConfigOk = d.ExitCode == 0;
                if (d.ExitCode != 0)
                {
                        r.DumpConfigErrors.Add(d.ExitFailureDetail);
                        r.Add(DshCompatLevel.Error, "补丁", "--dump-config 退出码 " + d.ExitCode, d.ExitFailureDetail, false, "");
                }
                return d;
        }

        private static void ParseDumpOutput(DumpData d)
        {
                d.Rows.Clear();
                d.Rows.AddRange(ParseDumpRows(d.StdOut));
                foreach (string raw in (d.StdOut ?? "").Replace("\r\n", "\n").Split('\n'))
                {
                        Match m = Regex.Match(raw, @"^\s*-\s+id:\s*(.+?)\s*$");
                        if (!m.Success)
                        {
                                continue;
                        }
                        string id = m.Groups[1].Value.Trim().Trim('\'', '"');
                        if (id.Length > 0)
                        {
                                d.EntryIds.Add(id);
                        }
                }
                foreach (string raw in (d.StdErr ?? "").Replace("\r\n", "\n").Split('\n'))
                {
                        string line = raw.Trim();
                        if (line.Length == 0)
                        {
                                continue;
                        }
                        Match dead = Regex.Match(line, "patch(?:\\s+insert)?:\\s*entry\\s+\"(?<id>[^\"]+)\"\\s+not found");
                        if (dead.Success)
                        {
                                d.DeadPatchIds.Add(dead.Groups["id"].Value);
                                continue;
                        }
                        Match insertGroup = Regex.Match(line, "patch insert:\\s*entry\\s+\"(?<id>[^\"]+)\"\\s+is not a group");
                        if (insertGroup.Success)
                        {
                                d.DeadPatchIds.Add(insertGroup.Groups["id"].Value);
                                continue;
                        }
                        Match mismatch = Regex.Match(line, "patch:\\s*name mismatch for\\s+\"(?<id>[^\"]+)\"");
                        if (mismatch.Success)
                        {
                                d.NameMismatchIds.Add(mismatch.Groups["id"].Value);
                                continue;
                        }
                        Match skip = Regex.Match(line, "skipping profile bundle\\s+\"(?<name>[^\"]+)\":\\s*(?<why>.+)$");
                        if (skip.Success)
                        {
                                d.BundleWarnings.Add(skip.Groups["name"].Value + " —— " + skip.Groups["why"].Value.Trim());
                        }
                }
        }

        private static string Tail(string text, int max)
        {
                string t = (text ?? "").Trim();
                if (t.Length <= max)
                {
                        return t;
                }
                return "…" + t.Substring(t.Length - max);
        }


        // ============================== manifest / bundle ==============================

        /// <summary>
        /// 读取 JSON 文本并去掉 BOM。某些工具（含部分编辑器/打包步骤）写出的 package.json 带 UTF-8 BOM，
        /// System.Text.Json 会直接报 "0xEF is an invalid start of a value"，看起来像文件损坏，实际只是多了 3 个字节。
        /// </summary>
        private static string ReadJsonText(string path)
        {
                string text = File.ReadAllText(path, Encoding.UTF8);
                if (text.Length > 0 && text[0] == '\uFEFF')
                {
                        text = text.Substring(1);
                }
                return text;
        }

        private static JsonNode? TryReadManifest(string path)
        {
                try
                {
                        return File.Exists(path) ? JsonNode.Parse(ReadJsonText(path)) : null;
                }
                catch (Exception ex)
                {
                        // 以前这里裸吞异常，上层只会看到"name 为空"这类误导性结论；至少把真实原因留在日志里。
                        LlamaDSH_Launcher.AppLog.WriteError("读取 manifest 失败: " + path + " -> " + ex.Message);
                        return null;
                }
        }

        private static bool IsBundleManifest(JsonNode? manifest)
        {
                if (manifest == null)
                {
                        return false;
                }
                JsonNode? patch = manifest["dsh"]?["bundle"]?["patch"];
                return patch != null && patch.ToString().Length > 0;
        }

        /// <summary>读取 bundle 声明的 patch 文件（含约定 cordis.patch.yml）中 insert 块插入的 loader 行 id。</summary>
        public static List<string> BundleInsertedIds(string packageDir)
        {
                List<string> ids = new List<string>();
                if (string.IsNullOrEmpty(packageDir) || !Directory.Exists(packageDir))
                {
                        return ids;
                }
                List<string> files = new List<string>();
                JsonNode? manifest = TryReadManifest(Path.Combine(packageDir, "package.json"));
                string? declared = NodeString(manifest?["dsh"]?["bundle"]?["patch"]);
                if (!string.IsNullOrWhiteSpace(declared))
                {
                        files.Add(Path.Combine(packageDir, declared!));
                }
                string conventional = Path.Combine(packageDir, "cordis.patch.yml");
                if (File.Exists(conventional) && !files.Contains(conventional, StringComparer.OrdinalIgnoreCase))
                {
                        files.Add(conventional);
                }
                foreach (string file in files)
                {
                        if (!File.Exists(file))
                        {
                                continue;
                        }
                        try
                        {
                                string[] lines = File.ReadAllLines(file, Encoding.UTF8);
                                bool inInsert = false;
                                foreach (string raw in lines)
                                {
                                        if (Regex.IsMatch(raw, @"^-\s*insert\s*:"))
                                        {
                                                inInsert = true;
                                                continue;
                                        }
                                        if (Regex.IsMatch(raw, @"^-\s") ) // 下一个顶层补丁块
                                        {
                                                inInsert = false;
                                        }
                                        if (!inInsert)
                                        {
                                                continue;
                                        }
                                        Match m = Regex.Match(raw, @"^\s*-\s*id:\s*(?<id>.+?)\s*$");
                                        if (m.Success)
                                        {
                                                string id = m.Groups["id"].Value.Trim().Trim('\'', '"');
                                                if (id.Length > 0 && !ids.Contains(id, StringComparer.Ordinal))
                                                {
                                                        ids.Add(id);
                                                }
                                        }
                                }
                        }
                        catch
                        {
                        }
                }
                return ids;
        }

        /// <summary>读取 .dsh-market/state.json 的持久化停用列表（不存在/损坏时为空）。</summary>
        public static List<string> ReadMarketDisabled(string statePath)
        {
                List<string> disabled = new List<string>();
                try
                {
                        if (!File.Exists(statePath))
                        {
                                return disabled;
                        }
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(statePath, Encoding.UTF8));
                        if (doc.RootElement.TryGetProperty("disabled", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                                foreach (JsonElement e in arr.EnumerateArray())
                                {
                                        if (e.ValueKind == JsonValueKind.String && e.GetString() is string s && !string.IsNullOrWhiteSpace(s))
                                        {
                                                disabled.Add(s);
                                        }
                                }
                        }
                }
                catch
                {
                }
                return disabled;
        }

        /// <summary>按 profile → DSH 安装的顺序解析已安装包目录。</summary>
        public static string? ResolveInstalledPackageDir(string name, string profileDir, string dshDir)
        {
                if (string.IsNullOrWhiteSpace(name))
                {
                        return null;
                }
                string rel = name.Replace('/', Path.DirectorySeparatorChar);
                string[] bases =
                {
                        Path.Combine(profileDir, "node_modules"),
                        Path.Combine(dshDir, "apps", "cli", "node_modules"),
                        Path.Combine(dshDir, "apps", "web", "node_modules"),
                        Path.Combine(dshDir, "node_modules")
                };
                foreach (string b in bases)
                {
                        try
                        {
                                string dir = Path.Combine(b, rel);
                                if (File.Exists(Path.Combine(dir, "package.json")))
                                {
                                        return dir;
                                }
                        }
                        catch
                        {
                        }
                }
                return null;
        }

        private static void AuditManifestAndBundles(DshCompatReport r, Action<string>? log)
        {
                if (!File.Exists(r.ProfileManifestPath))
                {
                        r.Add(DshCompatLevel.Error, "配置", "profile package.json 不存在", r.ProfileManifestPath);
                        return;
                }
                JsonNode? root;
                try
                {
                        root = JsonNode.Parse(ReadJsonText(r.ProfileManifestPath));
                }
                catch (Exception ex)
                {
                        r.Add(DshCompatLevel.Error, "配置", "package.json 解析失败", ex.Message);
                        return;
                }
                JsonObject? deps = root?["dependencies"] as JsonObject;
                JsonArray? bundlesNode = root?["dsh"]?["profile"]?["bundles"] as JsonArray;
                List<string> bundleNames = new List<string>();
                if (bundlesNode != null)
                {
                        foreach (JsonNode? n in bundlesNode)
                        {
                                string? s = NodeString(n); // 脏数据(对象/数字)时 GetValue<string>() 会抛, 一次就毁掉整轮审计
                                if (!string.IsNullOrWhiteSpace(s))
                                {
                                        bundleNames.Add(s!);
                                }
                        }
                }
                HashSet<string> bundleSet = new HashSet<string>(bundleNames, StringComparer.Ordinal);
                r.MarketStatePath = Path.Combine(r.ProfileDir, ".dsh-market", "state.json");
                r.MarketDisabled = ReadMarketDisabled(r.MarketStatePath);

                if (deps != null)
                {
                        foreach (KeyValuePair<string, JsonNode?> kv in deps)
                        {
                                string name = kv.Key;
                                string? dir = ResolveInstalledPackageDir(name, r.ProfileDir, r.DshDir);
                                DshPluginInfo info = new DshPluginInfo
                                {
                                        Name = name,
                                        Dir = dir ?? "",
                                        Installed = dir != null,
                                        InBundles = bundleSet.Contains(name)
                                };
                                info.DisabledByMarket = r.MarketDisabled.Contains(name, StringComparer.Ordinal);
                                if (dir != null)
                                {
                                        JsonNode? m = TryReadManifest(Path.Combine(dir, "package.json"));
                                        info.Version = m?["version"]?.GetValue<string>() ?? "";
                                        info.IsBundle = IsBundleManifest(m);
                                        info.OwnedIds = BundleInsertedIds(dir);
                                }
                                else
                                {
                                        r.Add(DshCompatLevel.Warning, "插件", "依赖未安装: " + name, "node_modules 中找不到，pnpm 安装可能未完成");
                                }
                                if (info.IsBundle && !info.InBundles)
                                {
                                        r.BundlesToAdd.Add(name);
                                        r.Add(DshCompatLevel.Warning, "插件", "bundle 未激活: " + name,
                                                "该包声明了 dsh.bundle 但不在 dsh.profile.bundles 中，它的补丁目标会全部报 entry not found",
                                                true, "补进 dsh.profile.bundles");
                                }
                                r.Plugins.Add(info);
                        }
                }
                foreach (string b in bundleNames)
                {
                        string? dir = ResolveInstalledPackageDir(b, r.ProfileDir, r.DshDir);
                        if (dir == null && !InstallationBundles.Contains(b))
                        {
                                r.BundlesToRemove.Add(b);
                                r.Add(DshCompatLevel.Warning, "插件", "bundle 已失效: " + b,
                                        "既不在 profile 依赖中，也无法从 DSH 安装解析", true, "从 dsh.profile.bundles 移除");
                        }
                        else if (!r.Plugins.Any((DshPluginInfo x) => string.Equals(x.Name, b, StringComparison.Ordinal)))
                        {
                                r.Plugins.Add(new DshPluginInfo
                                {
                                        Name = b,
                                        Dir = dir ?? "",
                                        Installed = dir != null,
                                        InBundles = true,
                                        IsBundle = true,
                                        Version = dir == null ? "" : (TryReadManifest(Path.Combine(dir, "package.json"))?["version"]?.GetValue<string>() ?? "")
                                });
                        }
                }
                // 锁定停用检测：被用户在启动器中"停用并锁定"的插件被外部（DSH 网页端/市场插件）
                // 写回 dsh.profile.bundles 时，报错并纳入修复（复用 BundlesToRemove 移除链路）
                List<string> pinned = ReadPinnedInactive(r.Profile);
                foreach (string p in pinned)
                {
                    if (bundleNames.Contains(p, StringComparer.Ordinal))
                    {
                        if (!r.BundlesToRemove.Contains(p, StringComparer.Ordinal))
                        {
                            r.BundlesToRemove.Add(p);
                        }
                        r.Add(DshCompatLevel.Error, "插件", "插件被外部重新激活: " + p,
                                "该插件已在启动器中停用并锁定（peer 版本错位/导入失败），但被外部写回激活表；修复将再次移除并保持锁定", true, "从 dsh.profile.bundles 移除并保持锁定");
                    }
                    else
                    {
                        DshPluginInfo? pi = r.Plugins.FirstOrDefault((DshPluginInfo x) => x.Name == p);
                        if (pi != null)
                        {
                            pi.StateLabel = "已锁定停用";
                        }
                    }
                }
                r.ManifestRepairNeeded = r.BundlesToAdd.Count > 0 || r.BundlesToRemove.Count > 0;
                if (r.ManifestRepairNeeded)
                {
                        r.Add(DshCompatLevel.Info, "插件", "bundle 激活表需要修复",
                                "待补: " + (r.BundlesToAdd.Count == 0 ? "无" : string.Join(", ", r.BundlesToAdd))
                                + "；待移除: " + (r.BundlesToRemove.Count == 0 ? "无" : string.Join(", ", r.BundlesToRemove)),
                                true, "更新 dsh.profile.bundles（修改前自动备份 package.json）");
                }
                foreach (DshPluginInfo info in r.Plugins)
                {
                        if (info.Installed && info.DisabledByMarket)
                        {
                                r.MarketStateRepairNeeded = true;
                                r.Add(DshCompatLevel.Warning, "插件", "市场记录为已停用: " + info.Name,
                                        "出现在 .dsh-market/state.json 的 disabled 列表；修复可重新启用（删除对应禁用行并清理该记录）",
                                        true, "从 state.json 移除并删除其禁用补丁行");
                        }
                }
                if (r.MarketStateRepairNeeded)
                {
                        r.Add(DshCompatLevel.Info, "插件", "市场停用记录需要修复",
                                string.Join(", ", r.MarketDisabled), true, "更新 .dsh-market/state.json（修改前备份）");
                }
                log?.Invoke("[兼容] bundle: 已激活 " + bundleNames.Count + " 个，依赖 " + (deps?.Count ?? 0) + " 个；市场停用记录 " + r.MarketDisabled.Count + " 条");
        }

        // ============================== cordis.patch.yml ==============================

        private sealed class PatchBlock
        {
                public int Start;
                public int End;
                public string Id = "";
                public bool HasInsert;
                public bool HasConfig;
                public bool HasName;
                public List<string> DisabledValues = new();
                public List<(int Line, string Key, string NewKey)> KeyMigrations = new();
        }

        private static List<PatchBlock> ParsePatchBlocks(string[] lines)
        {
                List<PatchBlock> blocks = new List<PatchBlock>();
                int i = 0;
                while (i < lines.Length)
                {
                        if (!Regex.IsMatch(lines[i], @"^-\s"))
                        {
                                i++;
                                continue;
                        }
                        int start = i;
                        int j = i + 1;
                        while (j < lines.Length && !Regex.IsMatch(lines[j], @"^-\s"))
                        {
                                j++;
                        }
                        int end = j - 1;
                        while (end > start && string.IsNullOrWhiteSpace(lines[end]))
                        {
                                end--;
                        }
                        PatchBlock b = new PatchBlock { Start = start, End = end };
                        for (int k = start; k <= end; k++)
                        {
                                Match idm = Regex.Match(lines[k], @"^\s*-\s*id:\s*(?<id>.+?)\s*$");
                                if (idm.Success && b.Id.Length == 0)
                                {
                                        b.Id = idm.Groups["id"].Value.Trim().Trim('\'', '"');
                                }
                                if (Regex.IsMatch(lines[k], @"^\s*(?:-\s*)?insert\s*:"))
                                {
                                        b.HasInsert = true;
                                }
                                if (Regex.IsMatch(lines[k], @"^\s*config:\s*"))
                                {
                                        b.HasConfig = true;
                                }
                                if (Regex.IsMatch(lines[k], @"^\s*name:\s*"))
                                {
                                        b.HasName = true;
                                }
                                Match dm = Regex.Match(lines[k], @"^\s*disabled:\s*(?<v>true|false)\s*(?:#.*)?$", RegexOptions.IgnoreCase);
                                if (dm.Success)
                                {
                                        b.DisabledValues.Add(dm.Groups["v"].Value.ToLowerInvariant());
                                }
                        }
                        blocks.Add(b);
                        i = j;
                }
                return blocks;
        }

        private static void AuditPatchFile(DshCompatReport r, DumpData dump, Action<string>? log)
        {
                if (!File.Exists(r.PatchFilePath))
                {
                        r.Add(DshCompatLevel.Info, "补丁", "cordis.patch.yml 不存在", "首次启动 DSH 时会自动生成空模板");
                        return;
                }
                string[] lines;
                try
                {
                        lines = File.ReadAllLines(r.PatchFilePath, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                        r.Add(DshCompatLevel.Error, "补丁", "cordis.patch.yml 读取失败", ex.Message);
                        return;
                }
                List<PatchBlock> blocks = ParsePatchBlocks(lines);

                // 同一 id 的 disabled 取值（后出现者生效）
                Dictionary<string, string> lastDisabled = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (PatchBlock b in blocks)
                {
                        if (b.Id.Length > 0 && b.DisabledValues.Count > 0)
                        {
                                lastDisabled[b.Id] = b.DisabledValues[b.DisabledValues.Count - 1];
                        }
                }
                foreach (DshPluginInfo info in r.Plugins)
                {
                        info.DisabledByPatch = info.OwnedIds.Any((string id) =>
                                lastDisabled.TryGetValue(id, out string? dv) && dv == "true");
                }
                // 被市场持久化停用 / bundle 未激活 → 视为“误停用”，修复时删除禁用行以重新启用
                foreach (DshPluginInfo info in r.Plugins)
                {
                        if (!info.Installed)
                        {
                                continue;
                        }
                        bool marketOff = info.DisabledByMarket;
                        bool bundleOff = r.BundlesToAdd.Contains(info.Name, StringComparer.Ordinal);
                        if (!marketOff && !bundleOff)
                        {
                                continue;
                        }
                        if (marketOff && !r.ReenabledPlugins.Contains(info.Name, StringComparer.Ordinal))
                        {
                                r.ReenabledPlugins.Add(info.Name);
                        }
                        foreach (string id in info.OwnedIds)
                        {
                                if (!lastDisabled.TryGetValue(id, out string? dv) || dv != "true")
                                {
                                        continue;
                                }
                                if (!r.OrphanDisableIds.Contains(id, StringComparer.Ordinal))
                                {
                                        r.OrphanDisableIds.Add(id);
                                }
                                if (!r.PatchIssues.Any((DshPatchIssue x) => x.Id == id && x.Kind == "OrphanDisable"))
                                {
                                        r.PatchIssues.Add(new DshPatchIssue
                                        {
                                                Id = id,
                                                Kind = "OrphanDisable",
                                                Repairable = true,
                                                Detail = "被市场/载体操作误停用（bundle 未激活或市场记录为停用）；修复时删除该 disabled:true 行以重新启用"
                                        });
                                }
                        }
                }
                if (r.ReenabledPlugins.Count > 0)
                {
                        r.Add(DshCompatLevel.Warning, "插件", "检测到被市场停用的插件 " + r.ReenabledPlugins.Count + " 个",
                                string.Join(", ", r.ReenabledPlugins), true, "删除对应 disabled:true 补丁行，并清理 .dsh-market/state.json");
                }

                if (dump.Ran)
                {
                        foreach (string id in dump.DeadPatchIds.OrderBy((string x) => x, StringComparer.Ordinal))
                        {
                                if (r.OrphanDisableIds.Contains(id, StringComparer.Ordinal))
                                {
                                        continue; // 已在“误停用”里处理，修复动作是删除而不是注释
                                }
                                bool alias = PatchAliases.TryGetValue(id, out (string NewId, Dictionary<string, string> Keys) map);
                                bool targetOk = alias && dump.EntryIds.Contains(map.NewId);
                                PatchBlock? block = blocks.FirstOrDefault((PatchBlock b) => string.Equals(b.Id, id, StringComparison.Ordinal));
                                DshPatchIssue issue = new DshPatchIssue
                                {
                                        Id = id,
                                        Kind = targetOk ? "Alias" : "NotFound",
                                        AliasTarget = targetOk ? map.NewId : "",
                                        Repairable = targetOk || (block != null && !block.HasInsert),
                                        Detail = targetOk
                                                ? "已知改名: " + id + " → " + map.NewId + "（配置键 " + string.Join(",", map.Keys.Select((KeyValuePair<string, string> k) => k.Key + "→" + k.Value)) + "）"
                                                : (block == null
                                                        ? "补丁目标在合成树中不存在（可能来自 bundle 内层补丁）"
                                                        : (block.HasInsert ? "insert 目标不存在（保留不动，需人工确认）" : "补丁目标在合成树中不存在"))
                                };
                                r.PatchIssues.Add(issue);
                        }
                        foreach (string id in dump.NameMismatchIds.OrderBy((string x) => x, StringComparer.Ordinal))
                        {
                                r.PatchIssues.Add(new DshPatchIssue
                                {
                                        Id = id,
                                        Kind = "NameMismatch",
                                        Repairable = false,
                                        Detail = "补丁的 name 与合成树中的行不一致，DSH 会跳过该补丁（需人工确认新 name）"
                                });
                        }
                }

                // 同一 id 同时出现 disabled:true / false（冲突，人工确认）
                foreach (IGrouping<string, PatchBlock> g in blocks.Where((PatchBlock b) => b.Id.Length > 0).GroupBy((PatchBlock b) => b.Id, StringComparer.Ordinal))
                {
                        List<string> vals = g.SelectMany((PatchBlock b) => b.DisabledValues).Distinct().ToList();
                        if (vals.Count > 1)
                        {
                                r.Add(DshCompatLevel.Warning, "补丁", "补丁 disabled 冲突: " + g.Key,
                                        "同一 id 同时存在 disabled 的 true/false（后出现者生效），非自动修复范围，请人工确认插件启停意图", false, "");
                        }
                }

                if (dump.Ran && r.PatchIssues.Count > 0)
                {
                        List<DshPatchIssue> fixable = r.PatchIssues.Where((DshPatchIssue x) => x.Repairable).ToList();
                        string ids = string.Join(", ", r.PatchIssues.Take(12).Select((DshPatchIssue x) => x.Id));
                        if (r.PatchIssues.Count > 12)
                        {
                                ids += " 等 " + r.PatchIssues.Count + " 项";
                        }
                        r.Add(DshCompatLevel.Warning, "补丁", "存在 " + r.PatchIssues.Count + " 条失效补丁目标",
                                ids, fixable.Count > 0, "已知改名自动迁移；其余失效非 insert 条目整体注释（先备份 cordis.patch.yml）");
                }
                foreach (string bw in dump.BundleWarnings)
                {
                        r.Add(DshCompatLevel.Error, "插件", "bundle 加载失败", bw, false, "");
                }
                log?.Invoke("[兼容] 补丁: 条目 " + blocks.Count + " 个，失效目标 " + dump.DeadPatchIds.Count + " 个");
        }

        // ============================== 死依赖（dead peer）判定 ==============================

        private static readonly Dictionary<string, HashSet<string>> _shippedNamesCache = new();

        /// <summary>
        /// DSH 源码树中仍存在的包名集合：覆盖 pnpm-workspace 的全部工作区根
        /// （packages/*/*、apps/*、vendor/*、native/system*、benchmarks、website）+ 仓库根 package.json，
        /// 排除 node_modules/.pnpm。只扫 packages/apps 会把 dsh-root、vendor 里的 cordis 系列等误判为死依赖。
        /// </summary>
        public static HashSet<string> ShippedDshPackageNames(string dshDir)
        {
                lock (_shippedNamesCache)
                {
                        string key = Path.GetFullPath(dshDir);
                        if (_shippedNamesCache.TryGetValue(key, out HashSet<string>? cached))
                        {
                                return cached;
                        }
                        HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
                        string? rootName = TryReadManifest(Path.Combine(dshDir, "package.json"))?["name"]?.ToString();
                        if (!string.IsNullOrEmpty(rootName))
                        {
                                names.Add(rootName!);
                        }
                        foreach (string root in new[]
                        {
                                Path.Combine(dshDir, "packages"),
                                Path.Combine(dshDir, "apps"),
                                Path.Combine(dshDir, "vendor"),
                                Path.Combine(dshDir, "native"),
                                Path.Combine(dshDir, "benchmarks"),
                                Path.Combine(dshDir, "website")
                        })
                        {
                                if (!Directory.Exists(root))
                                {
                                        continue;
                                }
                                Stack<string> dirs = new();
                                dirs.Push(root);
                                while (dirs.Count > 0)
                                {
                                        string dir = dirs.Pop();
                                        JsonNode? m = TryReadManifest(Path.Combine(dir, "package.json"));
                                        string? n = m?["name"]?.ToString();
                                        if (!string.IsNullOrEmpty(n))
                                        {
                                                names.Add(n!);
                                        }
                                        try
                                        {
                                                foreach (string sub in Directory.EnumerateDirectories(dir))
                                                {
                                                        string leaf = Path.GetFileName(sub);
                                                        if (leaf == ".pnpm" || leaf == "node_modules")
                                                        {
                                                                continue;
                                                        }
                                                        dirs.Push(sub);
                                                }
                                        }
                                        catch
                                        {
                                        }
                                }
                        }
                        _shippedNamesCache[key] = names;
                        return names;
                }
        }

        /// <summary>判定 DSH 包是否已被上游删除（死依赖）：所有 node_modules farm 均未安装，且 DSH 源码树中已无该 workspace 包。</summary>
        public static bool IsDshPackageDead(string packageName, string dshDir, string profileDir)
        {
                if (!packageName.StartsWith("@deepseek-ai/", StringComparison.Ordinal))
                {
                        return false; // 只判定 DSH 命名空间内的包
                }
                string shortName = packageName.Substring("@deepseek-ai/".Length);
                List<string> farms = new()
                {
                        Path.Combine(dshDir, "node_modules"),
                        Path.Combine(dshDir, "apps", "cli", "node_modules"),
                        Path.Combine(dshDir, "apps", "web", "node_modules"),
                        Path.Combine(dshDir, "apps", "desktop", "node_modules"),
                        Path.Combine(dshDir, "apps", "desktop-host", "node_modules"),
                        Path.Combine(profileDir, "node_modules")
                };
                string? profileParent = Path.GetDirectoryName(Path.GetFullPath(profileDir));
                if (profileParent != null)
                {
                        farms.Insert(0, Path.Combine(profileParent, "node_modules")); // 共享 DSH 运行时 farm（.dsh/profiles/node_modules）
                }
                foreach (string farm in farms)
                {
                        if (Directory.Exists(Path.Combine(farm, "@deepseek-ai", shortName)))
                        {
                                return false;
                        }
                }
                return !ShippedDshPackageNames(dshDir).Contains(packageName);
        }

        private static void AddDeadPeerFix(DshCompatReport r, DshPluginInfo info, string peerName)
        {
                bool exists = r.DeadPeerFixes.Any((DshDeadPeerFix f) =>
                        f.PluginName == info.Name && f.PeerName == peerName);
                if (exists)
                {
                        return;
                }
                r.DeadPeerFixes.Add(new DshDeadPeerFix
                {
                        PluginName = info.Name,
                        PackageJsonPath = Path.Combine(info.Dir, "package.json"),
                        PeerName = peerName
                });
        }

        /// <summary>扫描 compatibility.json 豁免：对应插件已不再安装、或版本列表不含当前 DSH 版本的条目记为陈旧。</summary>
        public static void ScanStaleExemptions(DshCompatReport r, Dictionary<string, List<string>> exemptions)
        {
                foreach (KeyValuePair<string, List<string>> kv in exemptions)
                {
                        int at = kv.Key.LastIndexOf('@');
                        if (at <= 0 || at >= kv.Key.Length - 1)
                        {
                                continue;
                        }
                        string pname = kv.Key.Substring(0, at);
                        string pver = kv.Key.Substring(at + 1);
                        bool installed = r.Plugins.Any((DshPluginInfo x) => x.Installed && x.Name == pname && x.Version == pver);
                        if (!installed)
                        {
                                r.StaleExemptions.Add(kv.Key);
                                r.Add(DshCompatLevel.Warning, "豁免", "陈旧豁免条目: " + kv.Key,
                                        "对应插件已不在 profile 中安装（或版本不符），该 compatibility.json 豁免不再生效；启动器可自动清理", true,
                                        "从 compatibility.json 移除该条目");
                        }
                        else if (!kv.Value.Contains(r.DshVersion, StringComparer.Ordinal))
                        {
                                r.StaleExemptions.Add(kv.Key);
                                r.Add(DshCompatLevel.Warning, "豁免", "陈旧豁免条目: " + kv.Key,
                                        "该豁免的 DSH 版本列表（" + string.Join(", ", kv.Value) + "）不含当前 " + r.DshVersion + "；启动器可自动清理", true,
                                        "从 compatibility.json 移除该条目");
                        }
                }
        }

        // ============================== 上游改名引用（preset 行 id / 包名） ==============================

        /// <summary>插件目录下待扫的文本扩展名：preset 声明 + 插件自己的运行时代码与 TS 真源。
        /// 不含 .json —— package.json 里的死依赖声明归「死依赖清理」管，两处都写会互相打架。</summary>
        private static readonly HashSet<string> RenameScanExt = new(StringComparer.OrdinalIgnoreCase)
        {
                ".yml", ".yaml", ".js", ".cjs", ".mjs", ".ts", ".mts", ".cts"
        };

        /// <summary>列插件目录里可能引用 DSH 包名的文本文件：跳过 node_modules/隐藏目录/
        /// .bak-* 备份/超大文件。<paramref name="maxFiles"/> 封顶时把 preset 声明（yaml）排到最前——
        /// 阻断级 Error 只可能来自那一两个文件，排在几百个 js 之后就整条漏报。
        /// 第二个返回位 = 有候选文件因封顶未纳入扫描，第三个 = 被“超大文件”挡掉的数量；
        /// 两者都必须让调用方能报出来，漏报阻断项不能是静默的。</summary>
        private static (List<string> Files, bool Capped, int Oversized) EnumerateRenameScanFiles(string pluginDir, int maxFiles)
        {
                List<string> presetDecl = new();
                List<string> codeFiles = new();
                int oversized = 0;
                Stack<string> dirs = new();
                dirs.Push(pluginDir);
                while (dirs.Count > 0)
                {
                        string dir = dirs.Pop();
                        try
                        {
                                foreach (string sub in Directory.EnumerateDirectories(dir))
                                {
                                        string leaf = Path.GetFileName(sub);
                                        if (leaf.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                                                || leaf.StartsWith(".", StringComparison.Ordinal))
                                        {
                                                continue;
                                        }
                                        dirs.Push(sub);
                                }
                                foreach (string file in Directory.EnumerateFiles(dir))
                                {
                                        if (!RenameScanExt.Contains(Path.GetExtension(file))
                                                || file.Contains(".bak-", StringComparison.OrdinalIgnoreCase))
                                        {
                                                continue;
                                        }
                                        try
                                        {
                                                if (new FileInfo(file).Length > 8000000)
                                                {
                                                        oversized++;
                                                        continue;
                                                }
                                        }
                                        catch
                                        {
                                                continue;
                                        }
                                        if (IsPresetDeclarationFile(file))
                                        {
                                                presetDecl.Add(file);
                                        }
                                        else
                                        {
                                                codeFiles.Add(file);
                                        }
                                }
                        }
                        catch
                        {
                        }
                }
                List<string> files = new();
                foreach (string f in presetDecl)
                {
                        if (files.Count >= maxFiles)
                        {
                                break;
                        }
                        files.Add(f);
                }
                foreach (string f in codeFiles)
                {
                        if (files.Count >= maxFiles)
                        {
                                break;
                        }
                        files.Add(f);
                }
                bool capped = files.Count < presetDecl.Count + codeFiles.Count;
                return (files, capped, oversized);
        }

        /// <summary>preset 声明文件（yaml）里的旧名是真正的阻断项：那一行不会分纤维，
        /// DSH 的 auditRows() 判 failed → retain() 抛 agent-preset/invalid → 该 preset 的
        /// 每一次新建会话都被拒（never started）。代码文件里的旧行 id 只会静默失效。</summary>
        private static bool IsPresetDeclarationFile(string file)
        {
                string ext = Path.GetExtension(file);
                return ext.Equals(".yml", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>审计插件文本里对“已被上游改名的 DSH 包”的引用。闸门是
        /// 「旧包已死 且 新包已在盘上/源码树里」——老 DSH 上旧引用本来就是对的，不能误改。
        /// 只算生效的声明与代码：注释行跳过（DshPluginRename 的注释判定），
        /// 否则上游 preset 自己的说明注释会让本机已经修好的插件永远挂着一条 Error。
        /// 必须每次重扫：插件更新、重装、从插件环境备份快照恢复都会把改名重放冲掉。</summary>
        public static void AuditPresetRenames(DshCompatReport r, Action<string>? log)
        {
                if (string.IsNullOrWhiteSpace(r.DshDir) || !Directory.Exists(r.DshDir) || r.Plugins.Count == 0)
                {
                        return;
                }
                int total = 0;
                List<string> cappedPlugins = new();
                int oversizedTotal = 0;
                foreach ((string oldToken, string newToken, string oldPackage, string newPackage) in PackageRenames)
                {
                        if (!IsDshPackageDead(oldPackage, r.DshDir, r.ProfileDir)
                                || IsDshPackageDead(newPackage, r.DshDir, r.ProfileDir))
                        {
                                continue; // 旧包还在（旧 DSH），或新包还没出现（改名未落地）→ 现有引用是对的
                        }
                        foreach (DshPluginInfo info in r.Plugins)
                        {
                                if (!info.Installed || string.IsNullOrWhiteSpace(info.Dir) || !Directory.Exists(info.Dir))
                                {
                                        continue;
                                }
                                List<DshPresetRenameFix> fixes = new();
                                bool presetHit = false;
                                int pluginHits = 0;
                                (List<string> ScanFiles, bool Capped, int Oversized) scan =
                                        EnumerateRenameScanFiles(info.Dir, 600);
                                oversizedTotal += scan.Oversized;
                                if (scan.Capped && !cappedPlugins.Contains(info.Name))
                                {
                                        cappedPlugins.Add(info.Name);
                                }
                                foreach (string file in scan.ScanFiles)
                                {
                                        string text;
                                        try
                                        {
                                                text = File.ReadAllText(file, Encoding.UTF8);
                                        }
                                        catch
                                        {
                                                continue;
                                        }
                                        // 与修复用同一个助手，报告处数与实际改一处数不会分叉
                                        DshPluginRename.Rename(text, file, oldToken, newToken, out int n);
                                        if (n == 0)
                                        {
                                                continue;
                                        }
                                        bool preset = IsPresetDeclarationFile(file);
                                        if (preset)
                                        {
                                                presetHit = true;
                                        }
                                        fixes.Add(new DshPresetRenameFix
                                        {
                                                PluginName = info.Name,
                                                File = file,
                                                OldToken = oldToken,
                                                NewToken = newToken,
                                                Hits = n,
                                                PresetRow = preset
                                        });
                                        pluginHits += n;
                                }
                                if (fixes.Count == 0)
                                {
                                        continue;
                                }
                                r.PresetRenameFixes.AddRange(fixes);
                                total += pluginHits;
                                string fileList = string.Join("、", fixes.Take(6)
                                        .Select((DshPresetRenameFix f) =>
                                        {
                                                try
                                                {
                                                        return Path.GetRelativePath(info.Dir, f.File).Replace('\\', '/');
                                                }
                                                catch
                                                {
                                                        return Path.GetFileName(f.File);
                                                }
                                        }));
                                string coverage = (scan.Capped
                                        ? "注意：该插件的待扫文本文件超过 600 个上限（preset 声明已优先纳入），仍可能有未覆盖的文件。\n" : "")
                                        + (scan.Oversized > 0
                                        ? "注意：另有 " + scan.Oversized + " 个超过 8MB 的文本文件未扫。\n" : "");
                                string detail = "DSH 上游把 " + oldPackage + " 改名为 " + newPackage
                                        + "（preset 行 id 同步改为 " + newToken + "），" + info.Name + " 的 "
                                        + fixes.Count + " 个文件里仍写旧名（共 " + pluginHits + " 处）：" + fileList + "。\n"
                                        + (presetHit
                                                ? "preset 声明里的这一行不会分纤维 → DSH 的 preset 审计判 failed："
                                                  + "新建会话报 agent-preset/invalid: " + oldToken + " (" + oldPackage
                                                  + "): never started，用该 preset 的每一次新建会话都被拒。\n"
                                                : "只有运行时代码里的旧行 id 比较不再命中（相关开关静默失效，不阻断启动）。\n")
                                        + "「" + oldToken + "/…」这种路径式引用刻意不改：那是插件给别的包打补丁的入口路径，"
                                        + "改名等于把补丁指向另一个包。\n"
                                        + "只计算真正生效的代码/preset 声明：注释与文档文字里的旧名不算（不惊改上游说明）；"
                                        + "旧名两侧是名字字符（如别家包名以该名收尾）也不算。\n"
                                        + coverage
                                        + "插件更新/重装/插件环境快照恢复都会把这次改名冲掉，故每次审计重扫。";
                                r.Add(presetHit ? DshCompatLevel.Error : DshCompatLevel.Warning, "改名引用",
                                        "插件仍引用已改名的包: " + info.Name, detail, true,
                                        "把 " + oldToken + " 改名为 " + newToken + "（" + fixes.Count + " 个文件 / "
                                        + pluginHits + " 处，改前备份 .bak-compat-*；改完必须重启 DSH host —— preset 组成每进程只读一次）");
                        }
                }
                // 封顶/超大导致的漏扫必须显式说：这里漏的是阻断级 Error（preset 声明写旧名），
                // 静默跳过会让用户以为兼容审计干净。
                string coverageNote = "";
                if (cappedPlugins.Count > 0)
                {
                        coverageNote += "；已封顶(600 文件/插件)未扫全: " + string.Join("、", cappedPlugins.Take(6))
                                + "（preset 声明已优先纳入，其余可能有遗漏）";
                }
                if (oversizedTotal > 0)
                {
                        coverageNote += "；跳过 >8MB 文本文件 " + oversizedTotal + " 个";
                }
                log?.Invoke("[兼容] 上游改名引用检查: 待重放 " + total + " 处" + coverageNote);
        }

        /// <summary>启动链专用轻量审计(移植 Linux compat.audit_preset_renames): 只跑插件枚举 + 改名引用扫描,
        /// 不做 --dump-config/环境探针/node 版本探测/registry 查询 —— 启动链要的是"改名引用在不在",
        /// 不是全维体检。与全量 Audit 共用同一份规则(PackageRenames + AuditPresetRenames + DshPluginRename),
        /// 报告处数与修复处数不分叉。</summary>
        public static DshCompatReport AuditPresetRenamesLight(string dshDir, string? profile, Action<string>? log)
        {
                DshCompatReport r = new DshCompatReport
                {
                        DshDir = (dshDir ?? "").Trim().Trim('"'),
                        Profile = string.IsNullOrWhiteSpace(profile) ? DefaultProfile : profile.Trim()
                };
                if (r.DshDir.Length == 0)
                {
                        // 不写死盘符: 与 Audit 同口径按快速已知位置探测(状态文件/Running 进程/profile junction/常见位置), 不全盘检索
                        r.DshDir = Toolchain.ResolveDshDir("", allowFullSearch: false) ?? "";
                }
                r.ProfileDir = ResolveProfileDir(r.Profile);
                r.ProfileManifestPath = Path.Combine(r.ProfileDir, "package.json");
                if (string.IsNullOrWhiteSpace(r.DshDir) || !Directory.Exists(r.DshDir))
                {
                        return r;      // 目录无效: 不值得继续(调用方 AuditRenamesAsync 已把关, 这里是兜底)
                }
                // 插件枚举对齐 Linux audit_plugins 的直接依赖口径: profile manifest 的 dependencies → 解析安装目录。
                // pnpm 传递依赖不是插件、不参与改名扫描; 扫描只需要"装了哪些插件、目录在哪"。
                try
                {
                        JsonNode? root = TryReadManifest(r.ProfileManifestPath);
                        JsonObject? deps = root?["dependencies"] as JsonObject;
                        if (deps != null)
                        {
                                foreach (KeyValuePair<string, JsonNode?> kv in deps)
                                {
                                        string? dir = ResolveInstalledPackageDir(kv.Key, r.ProfileDir, r.DshDir);
                                        r.Plugins.Add(new DshPluginInfo
                                        {
                                                Name = kv.Key,
                                                Dir = dir ?? "",
                                                Installed = dir != null
                                        });
                                }
                        }
                }
                catch
                {
                        // manifest 读不动: 插件列表为空, AuditPresetRenames 自然跳过(与"没有插件"同形, 不拦启动链)
                }
                AuditPresetRenames(r, log);
                return r;
        }

        /// <summary>启动链专用: 轻量审计 + 仅对**阻断级**(preset 声明仍写旧名)的改名引用做重放修复。
        /// 修复走与手动「检查/修复」完全相同的代码路径(RepairPresetRenamesCore: 按文件聚合、守恒校验、
        /// .bak-compat-* 备份、原子写) —— 守恒校验不过的文件整份回退不写盘。
        /// 非阻断(仅运行时代码里的旧行 id 比较)只报告不自动改: 那不影响新建会话, 改不改由用户决定。
        /// 返回 (阻断处数, 实际写盘文件数)。</summary>
        public static (int Blocking, int FilesWritten) AuditAndRepairPresetRenamesForStartup(string dshDir, string? profile, Action<string>? log)
        {
                DshCompatReport r = AuditPresetRenamesLight(dshDir, profile, log);
                List<DshPresetRenameFix> blocking = r.PresetRenameFixes.Where((DshPresetRenameFix f) => f.PresetRow).ToList();
                int nonBlocking = r.PresetRenameFixes.Count - blocking.Count;
                if (nonBlocking > 0)
                {
                        // 非阻断级只报告不改(Linux repair_preset_renames 同口径: 只重放 preset 声明仍写旧名的)
                        log?.Invoke("[兼容] 启动改名检查: 另有 " + nonBlocking + " 处非阻断级旧名引用(仅运行时代码, 不阻断启动), 只报告不自动修改");
                }
                if (blocking.Count == 0)
                {
                        return (0, 0);
                }
                // 报告收缩到阻断级条目后走既有修复路径 —— 规则/守恒校验/备份/原子写都是同一份代码
                DshCompatReport only = new DshCompatReport();
                only.PresetRenameFixes.AddRange(blocking);
                // 返回值是"处理处数", 写盘文件数在 out 参数 —— 启动审计的「已重放修复 M 个文件」必须用后者(Linux 同口径);
                // 曾把返回值当文件数用(out _ 丢弃真值), 处数≠文件数时报告数字虚高
                RepairPresetRenamesCore(only, log, out int filesWritten);
                return (blocking.Count, filesWritten);
        }

        // ============================== 插件 peer / 解析 ==============================
        /// <summary>插件 peer 兼容审计。preloadedProbe: Audit 已并行预取的探针结果（null = 同步补跑）。
        /// 仅内部调用；probe 数据类型是私有的，故本方法收为 internal。</summary>
        internal static void AuditPlugins(DshCompatReport r, Action<string>? log, ProbeData? preloadedProbe = null)
        {
                Dictionary<string, List<string>> exemptions = ReadExemptions(r.ProfileDir);

                foreach (DshPluginInfo info in r.Plugins)
                {
                        if (!info.Installed || info.Dir.Length == 0)
                        {
                                continue;
                        }
                        JsonNode? m = TryReadManifest(Path.Combine(info.Dir, "package.json"));
                        if (m == null)
                        {
                                info.Errors.Add("package.json 不可读");
                                continue;
                        }
                        info.IsBundle = IsBundleManifest(m);
                        JsonNode? peers = m["peerDependencies"];
                        if (peers is JsonObject po)
                        {
                                foreach (KeyValuePair<string, JsonNode?> kv in po)
                                {
                                        string pname = kv.Key;
                                        if (!(pname == "@deepseek-ai/dsh" || pname.StartsWith("@deepseek-ai/dsh-", StringComparison.Ordinal)))
                                        {
                                                continue;
                                        }
                                        string range = kv.Value?.ToString() ?? "";
                                        if (!SemverUtil.Satisfies(r.DshVersion, range))
                                        {
                                                info.PeerIssues[pname] = range;
                                                // peer 包已被 DSH 上游删除 → 不可满足的死依赖（自动移除声明）
                                                if (IsDshPackageDead(pname, r.DshDir, r.ProfileDir))
                                                {
                                                        AddDeadPeerFix(r, info, pname);
                                                }
                                        }
                                }
                        }
                        // devDependencies：不影响安装/运行，但指向已删除上游包的引用属死声明（如 dsh-invariants）
                        JsonNode? devDeps = m["devDependencies"];
                        if (devDeps is JsonObject ddpo)
                        {
                                foreach (KeyValuePair<string, JsonNode?> kv in ddpo)
                                {
                                        string pname = kv.Key;
                                        if (!(pname == "@deepseek-ai/dsh" || pname.StartsWith("@deepseek-ai/dsh-", StringComparison.Ordinal)))
                                        {
                                                continue;
                                        }
                                        if (IsDshPackageDead(pname, r.DshDir, r.ProfileDir))
                                        {
                                                AddDeadPeerFix(r, info, pname);
                                        }
                                }
                        }
                        info.Compatible = info.PeerIssues.Count == 0;
                        string key = info.Name + "@" + info.Version;
                        info.Exempted = exemptions.ContainsKey(key) && exemptions[key].Contains(r.DshVersion, StringComparer.Ordinal);
                        if (info.Exempted)
                        {
                                info.Compatible = true;
                        }
                }
                ScanStaleExemptions(r, exemptions);

                MergeNodeProbe(r, log, preloadedProbe);

                // Registry 预热：冷缓存时逐个串行 npm view 是插件扫描的最大耗时点（每插件最长 25s×3 档回退）。
                // 按两个汇总循环将来会查询的插件名并行预热缓存（并发上限 6），循环里的查询全部落在缓存上。
                List<string> prefetch = new List<string>();
                foreach (DshPluginInfo x in r.Plugins.Where((DshPluginInfo p) => p.Installed))
                {
                        bool fromRegistry = x.Spec.Length > 0
                                && !x.Spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                                && !x.Spec.StartsWith("link:", StringComparison.OrdinalIgnoreCase)
                                && !x.Spec.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase)
                                && !Path.IsPathRooted(x.Spec);
                        if (!fromRegistry)
                        {
                                continue;
                        }
                        bool hasDeadPeer = r.DeadPeerFixes.Any((DshDeadPeerFix f) => f.PluginName == x.Name);
                        if ((x.Compatible == false && !x.Exempted && !hasDeadPeer) || x.Exempted)
                        {
                                prefetch.Add(x.Name);
                        }
                }
                PrefetchRegistry(prefetch.Distinct(StringComparer.Ordinal).ToArray(), r.ProfileDir, log);

                // 汇总不兼容插件：registry 依赖 → 可自动升级；本地/源码安装 → 只提示
                foreach (DshPluginInfo info in r.Plugins.Where((DshPluginInfo x) => x.Installed && x.Compatible == false))
                {
                        if (info.Exempted)
                        {
                                continue;
                        }
                        string peers = string.Join("; ", info.PeerIssues.Select((KeyValuePair<string, string> kv) => kv.Key + " " + kv.Value));
                        bool fromRegistry = info.Spec.Length > 0
                                && !info.Spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                                && !info.Spec.StartsWith("link:", StringComparison.OrdinalIgnoreCase)
                                && !info.Spec.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase)
                                && !Path.IsPathRooted(info.Spec);
                        // 死 peer（包已被 DSH 上游删除）：升级无法解决，不进升级列表，改为自动移除声明
                        bool hasDeadPeer = info.PeerIssues.Keys.Any((string k) =>
                                r.DeadPeerFixes.Any((DshDeadPeerFix f) => f.PluginName == info.Name && f.PeerName == k));
                        // registry 最新版：市场 discovery 缓存可能过期（实测 dsh-pua 缓存 0.3.28、registry 已 1.0.1），
                        // 因此以实时查询为准，缓存仅作查询失败时的回退。
                        RegistryPackageInfo? reg = (fromRegistry && !hasDeadPeer)
                                ? QueryRegistryPackage(info.Name, r.ProfileDir, 25)
                                : null;
                        if (reg != null)
                        {
                                info.RegistryChecked = true;
                                info.LatestVersion = reg.Version;
                                (bool evalBlocked, string evalName, string evalRange) = reg.EvaluateGate(r.DshVersion);
                                info.LatestGateBlocked = evalBlocked;
                                info.LatestGateName = evalName;
                                info.LatestGateRange = evalRange;
                        }
                        string? latestCached = fromRegistry ? LatestCachedVersion(info.Name, r.ProfileDir) : null;
                        string? latest = reg?.Version ?? latestCached;
                        bool hasNewer = latest != null && SemverUtil.CompareVersions(latest, info.Version) > 0;
                        bool upToDate = latest != null && !hasNewer;
                        bool gateBlocked = info.LatestGateBlocked;
                        bool canAutoFix = fromRegistry && !hasDeadPeer && hasNewer && !gateBlocked;
                        if (canAutoFix && !r.PluginsToUpgrade.Contains(info.Name, StringComparer.Ordinal))
                        {
                                r.PluginsToUpgrade.Add(info.Name);
                        }
                        string suggestion;
                        if (hasDeadPeer)
                        {
                                suggestion = "peer 包已被 DSH 上游删除，属不可满足的死依赖：从插件 package.json 移除该声明（启动器可自动移除）";
                        }
                        else if (!fromRegistry)
                        {
                                suggestion = "本地/源码安装（" + (info.Spec.Length > 0 ? info.Spec : "未知来源") + "），请在源码项目放宽 peerDependencies 并重新构建安装；或显式 allow-version 接受风险";
                        }
                        else if (latest == null)
                        {
                                suggestion = "无法查询 npm registry 最新版（网络异常或 registry 不可达）；可稍后在“插件管理”里点升级重试，或显式接受风险: dsh plugin --profile " + r.Profile + " allow-version " + info.Name + "@" + info.Version + " --dsh-version " + r.DshVersion + " --accept-risk";
                        }
                        else if (gateBlocked)
                        {
                                suggestion = "registry 最新版 " + latest + " 的 " + info.LatestGateName + " = " + info.LatestGateRange + " 不含当前 DSH " + r.DshVersion + "：升级会被门禁拒绝（需插件作者发版）；如需继续使用请显式接受风险: dsh plugin --profile " + r.Profile + " allow-version " + info.Name + "@" + info.Version + " --dsh-version " + r.DshVersion + " --accept-risk";
                        }
                        else if (upToDate)
                        {
                                suggestion = "registry 最新版就是当前已装的 " + latest + "，其 peer 声明不含当前 DSH " + r.DshVersion + "：升级无法解决（需插件作者发版）；如需继续使用请显式接受风险: dsh plugin --profile " + r.Profile + " allow-version " + info.Name + "@" + info.Version + " --dsh-version " + r.DshVersion + " --accept-risk";
                        }
                        else
                        {
                                suggestion = "升级该插件到 " + latest + "（启动器可自动执行 pnpm add " + info.Name + "@latest）；或显式接受风险: dsh plugin --profile " + r.Profile + " allow-version " + info.Name + "@" + info.Version + " --dsh-version " + r.DshVersion + " --accept-risk";
                        }
                        r.Add(DshCompatLevel.Error, "插件", "插件与 DSH 不兼容: " + info.Name,
                                "已安装 " + info.Name + "@" + info.Version + "，peer " + peers + "；" + suggestion, canAutoFix,
                                hasDeadPeer ? "移除死依赖声明（先停止 DSH）" : (canAutoFix ? "pnpm add " + info.Name + "@latest（先停止 DSH）" : ""));
                }
                // 已豁免但仍停留在旧版的插件：若 registry 最新版兼容当前 DSH，优先升级（升级后旧豁免键自然失效）。
                foreach (DshPluginInfo info in r.Plugins.Where((DshPluginInfo x) => x.Installed && x.Exempted))
                {
                        bool fromRegistry = info.Spec.Length > 0
                                && !info.Spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                                && !info.Spec.StartsWith("link:", StringComparison.OrdinalIgnoreCase)
                                && !info.Spec.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase)
                                && !Path.IsPathRooted(info.Spec);
                        if (!fromRegistry)
                        {
                                continue;
                        }
                        RegistryPackageInfo? reg = QueryRegistryPackage(info.Name, r.ProfileDir, 20);
                        if (reg == null)
                        {
                                continue;
                        }
                        info.RegistryChecked = true;
                        info.LatestVersion = reg.Version;
                        (bool evalBlocked, string evalName, string evalRange) = reg.EvaluateGate(r.DshVersion);
                        info.LatestGateBlocked = evalBlocked;
                        info.LatestGateName = evalName;
                        info.LatestGateRange = evalRange;
                        if (evalBlocked)
                        {
                                r.Add(DshCompatLevel.Info, "插件", "已豁免，最新版仍不兼容: " + info.Name,
                                        "当前 " + info.Version + " 通过 compatibility.json 豁免；registry 最新 " + reg.Version
                                        + " 的 " + evalName + " = " + evalRange + " 仍不含当前 DSH " + r.DshVersion + "，保持豁免即可",
                                        false, "");
                                continue;
                        }
                        if (SemverUtil.CompareVersions(reg.Version, info.Version) <= 0)
                        {
                                continue;
                        }
                        if (!r.PluginsToUpgrade.Contains(info.Name, StringComparer.Ordinal))
                        {
                                r.PluginsToUpgrade.Add(info.Name);
                        }
                        r.Add(DshCompatLevel.Warning, "插件", "已豁免但存在兼容新版: " + info.Name,
                                "当前 " + info.Version + " 通过 compatibility.json 豁免；registry 最新 " + reg.Version
                                + " 与 DSH " + r.DshVersion + " 兼容，建议升级（升级后旧豁免键自然失效）",
                                true, "pnpm add " + info.Name + "@latest（先停止 DSH）");
                }

                // 不影响兼容性的死依赖声明（仅 devDependencies）：提示并给出自动移除
                foreach (DshDeadPeerFix fix in r.DeadPeerFixes)
                {
                        DshPluginInfo? owner = r.Plugins.FirstOrDefault((DshPluginInfo x) => x.Name == fix.PluginName);
                        if (owner != null && owner.PeerIssues.ContainsKey(fix.PeerName))
                        {
                                continue; // 已由上面的“不兼容”报告覆盖
                        }
                        r.Add(DshCompatLevel.Warning, "依赖", "死依赖声明: " + fix.PluginName,
                                fix.PluginName + " 的 devDependencies 引用了已被上游删除的 DSH 包 " + fix.PeerName + "（不在运行时路径）；启动器可自动移除该声明", true,
                                "从该插件 package.json 移除 " + fix.PeerName);
                }

                // 规划：缺失 peer 中能从 DSH 安装内找到实体的 → 修复时在共享 node_modules 建 junction
                foreach (DshPluginInfo info in r.Plugins.Where((DshPluginInfo x) => x.Installed && x.MissingSpecs.Count > 0))
                {
                        foreach (string spec in info.MissingSpecs)
                        {
                                if (spec.Length == 0 || !spec.StartsWith('@') || r.PeerJunctionFixes.ContainsKey(spec))
                                {
                                        continue;
                                }
                                string? target = FindPackageDir(spec, r.DshDir, r.ProfileDir);
                                if (target != null && !target.StartsWith(r.ProfileDir, StringComparison.OrdinalIgnoreCase))
                                {
                                        r.PeerJunctionFixes[spec] = target;
                                }
                        }
                }

                // 关键依赖解析
                foreach (DshPluginInfo info in r.Plugins.Where((DshPluginInfo x) => x.MissingSpecs.Count > 0))
                {
                        bool junctionFixable = info.MissingSpecs.All((string s) => r.PeerJunctionFixes.ContainsKey(s));
                        r.Add(DshCompatLevel.Warning, "解析", "插件依赖无法解析: " + info.Name,
                                string.Join(", ", info.MissingSpecs.Distinct()), junctionFixable,
                                junctionFixable ? "在共享 node_modules 建立 junction 指向 DSH 安装内实体" : "请用 pnpm 重装该插件依赖，或由启动器重连失效链接");
                }

                if (!r.ProbeRan && r.BinBuilt && ResolveNodeExe() != null)
                {
                        r.Add(DshCompatLevel.Info, "解析", "DSH 兼容性探针未产出结果", string.Join("；", r.ProbeErrors.Take(2)));
                }
                FilterBundleActivation(r);
                List<string> pinnedInactive = ReadPinnedInactive(r.Profile);
                // 插件状态画像（面向“智能检测/修复插件”）
                foreach (DshPluginInfo info in r.Plugins)
                {
                        bool pinned = pinnedInactive.Contains(info.Name, StringComparer.Ordinal);
                        if (!info.Installed)
                        {
                                info.StateLabel = pinned ? "已锁定停用" : "未安装";
                        }
                        else if (pinned)
                        {
                                info.StateLabel = "已锁定停用";
                        }
                        else if (info.Compatible == false)
                        {
                                info.StateLabel = "不兼容";
                        }
                        else if (info.MissingSpecs.Count > 0)
                        {
                                info.StateLabel = "缺依赖";
                        }
                        else if (info.IsBundle && !info.InBundles)
                        {
                                info.StateLabel = r.BundlesToAdd.Contains(info.Name, StringComparer.Ordinal)
                                        ? "bundle 未激活"
                                        : "bundle 保持不激活";
                        }
                        else if (info.DisabledByMarket || info.DisabledByPatch)
                        {
                                info.StateLabel = "已停用";
                        }
                        else
                        {
                                info.StateLabel = "已启用";
                        }
                }
                List<DshPluginInfo> abnormal = r.Plugins.Where((DshPluginInfo x) => x.Installed && x.StateLabel != "已启用" && x.StateLabel != "bundle 保持不激活" && x.StateLabel != "已锁定停用").ToList();
                if (abnormal.Count > 0)
                {
                        r.Add(DshCompatLevel.Warning, "插件", "插件状态异常 " + abnormal.Count + " 个",
                                string.Join("；", abnormal.Select((DshPluginInfo x) => x.Name + "=" + x.StateLabel)),
                                abnormal.Any((DshPluginInfo x) => x.StateLabel == "bundle 未激活" || x.StateLabel == "已停用"),
                                "恢复未激活 bundle 并删除误停用行，使插件回到已启用");
                }
                log?.Invoke("[兼容] 插件: 共 " + r.Plugins.Count + " 个，不兼容 " + r.Plugins.Count((DshPluginInfo x) => x.Compatible == false) + " 个，解析缺失 " + r.Plugins.Count((DshPluginInfo x) => x.MissingSpecs.Count > 0) + " 个，状态异常 " + abnormal.Count + " 个");
        }

        /// <summary>
        /// bundle 自动激活守卫：peer 与当前 DSH 版本不匹配（含已豁免）/ 缺依赖 / 有错误的包，
        /// 不自动补进 dsh.profile.bundles —— 版本检查能豁免，但 client 模块表是构建期对齐的，
        /// 强行激活会在 web boot 报 "missed the module table" 加载失败（如 better-locale）。
        /// 同时回写 bundle 未激活警告的措辞与 ManifestRepairNeeded。
        /// </summary>
        private static void FilterBundleActivation(DshCompatReport r)
        {
                if (r.BundlesToAdd.Count == 0)
                {
                        return;
                }
                foreach (string name in r.BundlesToAdd.ToList())
                {
                        DshPluginInfo? info = r.Plugins.FirstOrDefault((DshPluginInfo x) => string.Equals(x.Name, name, StringComparison.Ordinal));
                        if (info == null)
                        {
                                continue;
                        }
                        bool peerMismatch = info.Compatible == false || (info.Exempted && info.PeerIssues.Count > 0);
                        // 用户锁定停用的包永远不自动激活
                        if (!peerMismatch && info.MissingSpecs.Count == 0 && info.Errors.Count == 0 && !ReadPinnedInactive(r.Profile).Contains(name, StringComparer.Ordinal))
                        {
                                continue;
                        }
                        r.BundlesToAdd.Remove(name);
                        string why = peerMismatch
                                ? "peer 与当前 DSH 版本不匹配" + (info.Exempted ? "（版本检查已豁免）" : "")
                                : (info.MissingSpecs.Count > 0 ? "依赖无法解析: " + string.Join(", ", info.MissingSpecs) : "插件自身状态异常");
                        DshCompatItem? warn = r.Find("插件", "bundle 未激活: " + name);
                        if (warn != null)
                        {
                                warn.Level = DshCompatLevel.Info;
                                warn.Title = "bundle 保持不激活: " + name;
                                warn.Detail = why + "；激活会导致 client 模块加载失败（module table 漂移），保持不激活。待插件发布兼容版本后再激活";
                                warn.Repairable = false;
                                warn.Repair = "";
                        }
                        else
                        {
                                r.Add(DshCompatLevel.Info, "插件", "bundle 保持不激活: " + name,
                                        why + "；激活会导致 client 模块加载失败，保持不激活", false, "");
                        }
                }
                r.ManifestRepairNeeded = r.BundlesToAdd.Count > 0 || r.BundlesToRemove.Count > 0;
                DshCompatItem? infoItem = r.Find("插件", "bundle 激活表需要修复");
                if (infoItem != null)
                {
                        if (!r.ManifestRepairNeeded)
                        {
                                r.Items.Remove(infoItem);
                        }
                        else
                        {
                                infoItem.Detail = "待补: " + (r.BundlesToAdd.Count == 0 ? "无" : string.Join(", ", r.BundlesToAdd))
                                        + "；待移除: " + (r.BundlesToRemove.Count == 0 ? "无" : string.Join(", ", r.BundlesToRemove));
                        }
                }
        }

        private static Dictionary<string, List<string>> ReadExemptions(string profileDir)
        {
                Dictionary<string, List<string>> result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                try
                {
                        string path = Path.Combine(profileDir, "compatibility.json");
                        if (!File.Exists(path))
                        {
                                return result;
                        }
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                        if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        {
                                return result;
                        }
                        foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                        {
                                if (p.Value.ValueKind != JsonValueKind.Array)
                                {
                                        continue;
                                }
                                List<string> versions = new List<string>();
                                foreach (JsonElement e in p.Value.EnumerateArray())
                                {
                                        if (e.ValueKind == JsonValueKind.String && e.GetString() is string s)
                                        {
                                                versions.Add(s);
                                        }
                                }
                                result[p.Name] = versions;
                        }
                }
                catch
                {
                }
                return result;
        }


        // ============================== node_modules 失效链接 ==============================

        private static void AuditLinks(DshCompatReport r, Action<string>? log)
        {
                List<string> roots = new List<string>();
                string profileModules = Path.Combine(r.ProfileDir, "node_modules");
                if (Directory.Exists(profileModules))
                {
                        roots.Add(profileModules);
                }
                string? profilesDir = Path.GetDirectoryName(r.ProfileDir);
                string shared = profilesDir == null ? "" : Path.Combine(profilesDir, "node_modules");
                if (shared.Length > 0 && Directory.Exists(shared))
                {
                        roots.Add(shared);
                }
                if (roots.Count == 0)
                {
                        return;
                }

                foreach (string root in roots)
                {
                        foreach (FileSystemInfo entry in EnumerateReparsePoints(root, 3))
                        {
                                bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                                if (!IsBrokenLink(entry.FullName, isDir))
                                {
                                        continue;
                                }
                                string pkg = PackageNameFromLink(entry.FullName);
                                string? replacement = FindPackageDir(pkg, r.DshDir, r.ProfileDir);
                                string action = replacement != null ? "relink" : "remove";
                                // profile 本地已有同名包时，共享层的失效回退链接可直接清理
                                try
                                {
                                        string localPkg = Path.Combine(profileModules, pkg.Replace('/', Path.DirectorySeparatorChar));
                                        if (replacement != null && File.Exists(Path.Combine(localPkg, "package.json")))
                                        {
                                                action = "remove";
                                                replacement = null;
                                        }
                                }
                                catch
                                {
                                }
                                r.LinkIssues.Add(new DshLinkIssue
                                {
                                        LinkPath = entry.FullName,
                                        PackageName = pkg,
                                        Action = action,
                                        NewTarget = replacement ?? "",
                                        Source = replacement == null ? "(无重连目标)" : "当前 DSH 安装"
                                });
                        }
                }
                if (r.LinkIssues.Count > 0)
                {
                        int relink = r.LinkIssues.Count((DshLinkIssue x) => x.Action == "relink");
                        int remove = r.LinkIssues.Count - relink;
                        r.Add(DshCompatLevel.Warning, "链接", "node_modules 存在 " + r.LinkIssues.Count + " 条失效链接",
                                "可重连 " + relink + " 条 / 可清理 " + remove + " 条（旧 DSH 安装路径残留，会导致插件解析失败）",
                                true, "按包名重连到当前 DSH 安装，找不到替代则删除失效 junction");
                }
                log?.Invoke("[兼容] 链接: 根 " + roots.Count + " 个，失效 " + r.LinkIssues.Count + " 条");
        }

        /// <summary>枚举目录下所有 reparse point，但不递归进入链接本身，避免环路与巨量目标。</summary>
        private static IEnumerable<FileSystemInfo> EnumerateReparsePoints(string root, int maxDepth)
        {
                if (!Directory.Exists(root))
                {
                        yield break;
                }
                Stack<(string Dir, int Depth)> stack = new Stack<(string, int)>();
                stack.Push((root, 0));
                while (stack.Count > 0)
                {
                        (string dir, int depth) = stack.Pop();
                        FileSystemInfo[] entries;
                        try
                        {
                                entries = new DirectoryInfo(dir).GetFileSystemInfos("*", SearchOption.TopDirectoryOnly);
                        }
                        catch
                        {
                                continue;
                        }
                        foreach (FileSystemInfo e in entries)
                        {
                                FileAttributes at;
                                try
                                {
                                        at = e.Attributes;
                                }
                                catch
                                {
                                        continue;
                                }
                                if ((at & FileAttributes.ReparsePoint) != 0)
                                {
                                        yield return e;
                                        continue;
                                }
                                if ((at & FileAttributes.Directory) == 0)
                                {
                                        continue;
                                }
                                string name = e.Name;
                                if (name == ".pnpm" || name == ".bin" || name.StartsWith(".", StringComparison.Ordinal))
                                {
                                        continue;
                                }
                                if (depth + 1 <= maxDepth)
                                {
                                        stack.Push((e.FullName, depth + 1));
                                }
                        }
                }
        }

        private static bool IsBrokenLink(string path, bool isDir)
        {
                if (!isDir)
                {
                        try
                        {
                                return !File.Exists(path);
                        }
                        catch
                        {
                                return true;
                        }
                }
                try
                {
                        using IEnumerator<string> e = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                        e.MoveNext();
                        return false;
                }
                catch (DirectoryNotFoundException)
                {
                        return true;
                }
                catch (IOException)
                {
                        return true;
                }
                catch (UnauthorizedAccessException)
                {
                        return false;
                }
                catch
                {
                        return false;
                }
        }

        private static string PackageNameFromLink(string path)
        {
                int idx = path.LastIndexOf("node_modules", StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                        return Path.GetFileName(path);
                }
                string rel = path.Substring(idx + "node_modules".Length).Trim('\\', '/');
                return rel.Replace('\\', '/');
        }

        /// <summary>在当前 DSH 安装 / pnpm store / profile 中查找同名包目录（作为失效链接的重连目标）。</summary>
        public static string? FindPackageDir(string packageName, string dshDir, string profileDir)
        {
                if (string.IsNullOrWhiteSpace(packageName))
                {
                        return null;
                }
                string rel = packageName.Replace('/', Path.DirectorySeparatorChar);
                string[] bases =
                {
                        Path.Combine(dshDir, "apps", "cli", "node_modules"),
                        Path.Combine(dshDir, "node_modules"),
                        Path.Combine(dshDir, "apps", "web", "node_modules"),
                        Path.Combine(dshDir, "apps", "desktop", "node_modules"),
                        Path.Combine(dshDir, "apps", "desktop-host", "node_modules"),
                        Path.Combine(profileDir, "node_modules")
                };
                foreach (string b in bases)
                {
                        try
                        {
                                string dir = Path.Combine(b, rel);
                                if (File.Exists(Path.Combine(dir, "package.json")))
                                {
                                        return dir;
                                }
                        }
                        catch
                        {
                        }
                }
                string mangled = packageName.Replace('/', '+');
                foreach (string store in new[]
                {
                        Path.Combine(dshDir, "node_modules", ".pnpm"),
                        Path.Combine(dshDir, "apps", "cli", "node_modules", ".pnpm"),
                        Path.Combine(dshDir, "apps", "web", "node_modules", ".pnpm")
                })
                {
                        if (!Directory.Exists(store))
                        {
                                continue;
                        }
                        try
                        {
                                foreach (string d in Directory.GetDirectories(store, mangled + "@*"))
                                {
                                        string inner = Path.Combine(d, "node_modules", rel);
                                        if (File.Exists(Path.Combine(inner, "package.json")))
                                        {
                                                return inner;
                                        }
                                }
                        }
                        catch
                        {
                        }
                }
                return null;
        }

        // ============================== Node 探针（权威判定 + 解析） ==============================

        internal sealed class ProbePlugin
        {
                public string Name = "";
                public bool Installed;
                public string Dir = "";
                public string Version = "";
                public bool IsBundle;
                public bool InBundles;
                /// <summary>探针给出 compatible 字段时置位（三态：未给出 = 保持现状）。</summary>
                public bool CompatibleSet;
                public bool Compatible;
                public bool Exempted;
                public string Spec = "";
                public Dictionary<string, string> PeerIssues = new(StringComparer.Ordinal);
                public List<string> MissingSpecs = new();
                public List<string> Errors = new();
        }

        /// <summary>探针子进程的纯数据结果（RunNodeProbeCore 产出，MergeNodeProbe 合并）。</summary>
        internal sealed class ProbeData
        {
                /// <summary>进程跑完且 JSON 解析成功。</summary>
                public bool Ran;
                /// <summary>失败清单（生成时已按旧口径打好 Tail），合并时直接进 report.ProbeErrors。</summary>
                public List<string> Failures = new();
                /// <summary>探针脚本自己报的运行时错误（区别于进程失败）。</summary>
                public List<string> Errors = new();
                public string RuntimeVersion = "";
                public List<ProbePlugin> Plugins = new();
        }

        /// <summary>跑插件探针子进程并解析成纯数据（不碰 report）。node 缺失/产物未编译返回 null。</summary>
        private static ProbeData? RunNodeProbeCore(DshCompatReport r, Action<string>? log)
        {
                string? node = ResolveNodeExe();
                if (node == null || !r.BinBuilt)
                {
                        return null;
                }
                ProbeData d = new ProbeData();
                // GUID 名: 固定名在写入与执行之间可被同用户进程改写(node 完整语义), 且并发实例会互踩
                string script = Path.Combine(Path.GetTempPath(), "LlamaDSH_dsh_compat_probe_" + Guid.NewGuid().ToString("N") + ".mjs");
                try
                {
                        File.WriteAllText(script, NodeProbeScript, new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                        d.Failures.Add("探针写入失败: " + ex.Message);
                        return d;
                }
                (int ExitCode, string StdOut, string StdErr)? res;
                try
                {
                        res = RunCapture(node, new[] { script, r.DshDir, r.ProfileDir }, r.DshDir, 180);
                }
                finally
                {
                        try { File.Delete(script); } catch { }
                }
                if (!res.HasValue || res.Value.ExitCode != 0)
                {
                        d.Failures.Add(Tail(res?.StdErr ?? "node 启动失败", 800));
                        return d;
                }
                string json = ExtractJson(res.Value.StdOut);
                if (json.Length == 0)
                {
                        d.Failures.Add(Tail(res.Value.StdErr, 800));
                        return d;
                }
                try
                {
                        using JsonDocument doc = JsonDocument.Parse(json);
                        JsonElement root = doc.RootElement;
                        if (root.TryGetProperty("runtimeVersion", out JsonElement rv) && rv.ValueKind == JsonValueKind.String)
                        {
                                string? s = rv.GetString();
                                if (!string.IsNullOrWhiteSpace(s))
                                {
                                        d.RuntimeVersion = s!;
                                }
                        }
                        if (root.TryGetProperty("errors", out JsonElement errs) && errs.ValueKind == JsonValueKind.Array)
                        {
                                foreach (JsonElement e in errs.EnumerateArray())
                                {
                                        if (e.ValueKind == JsonValueKind.String)
                                        {
                                                d.Errors.Add(e.GetString() ?? "");
                                        }
                                }
                        }
                        if (root.TryGetProperty("plugins", out JsonElement plugins) && plugins.ValueKind == JsonValueKind.Array)
                        {
                                foreach (JsonElement p in plugins.EnumerateArray())
                                {
                                        string name = p.TryGetProperty("name", out JsonElement ne) ? ne.GetString() ?? "" : "";
                                        if (name.Length == 0)
                                        {
                                                continue;
                                        }
                                        ProbePlugin info = new ProbePlugin { Name = name };
                                        info.Installed = p.TryGetProperty("installed", out JsonElement ie) && ie.ValueKind == JsonValueKind.True;
                                        if (p.TryGetProperty("dir", out JsonElement de) && de.ValueKind == JsonValueKind.String)
                                        {
                                                info.Dir = de.GetString() ?? info.Dir;
                                        }
                                        if (p.TryGetProperty("version", out JsonElement ve) && ve.ValueKind == JsonValueKind.String)
                                        {
                                                info.Version = ve.GetString() ?? info.Version;
                                        }
                                        info.IsBundle = p.TryGetProperty("isBundle", out JsonElement be) && be.ValueKind == JsonValueKind.True;
                                        info.InBundles = p.TryGetProperty("inBundles", out JsonElement ib) && ib.ValueKind == JsonValueKind.True;
                                        if (p.TryGetProperty("compatible", out JsonElement ce))
                                        {
                                                info.Compatible = ce.ValueKind == JsonValueKind.True;
                                                info.CompatibleSet = true;
                                        }
                                        info.Exempted = p.TryGetProperty("exempted", out JsonElement ex) && ex.ValueKind == JsonValueKind.True;
                                        if (p.TryGetProperty("spec", out JsonElement sp) && sp.ValueKind == JsonValueKind.String)
                                        {
                                                info.Spec = sp.GetString() ?? "";
                                        }
                                        if (p.TryGetProperty("peers", out JsonElement pes) && pes.ValueKind == JsonValueKind.Object)
                                        {
                                                foreach (JsonProperty kv in pes.EnumerateObject())
                                                {
                                                        info.PeerIssues[kv.Name] = kv.Value.ToString();
                                                }
                                        }
                                        if (p.TryGetProperty("missing", out JsonElement miss) && miss.ValueKind == JsonValueKind.Array)
                                        {
                                                foreach (JsonElement e in miss.EnumerateArray())
                                                {
                                                        if (e.ValueKind == JsonValueKind.String && e.GetString() is string spec)
                                                        {
                                                                info.MissingSpecs.Add(spec);
                                                        }
                                                }
                                        }
                                        if (p.TryGetProperty("errors", out JsonElement pe) && pe.ValueKind == JsonValueKind.Array)
                                        {
                                                foreach (JsonElement e in pe.EnumerateArray())
                                                {
                                                        if (e.ValueKind == JsonValueKind.String)
                                                        {
                                                                info.Errors.Add(e.GetString() ?? "");
                                                        }
                                                }
                                        }
                                        d.Plugins.Add(info);
                                }
                        }
                        d.Ran = true;
                }
                catch (Exception ex)
                {
                        d.Failures.Add("探针 JSON 解析失败: " + ex.Message);
                }
                return d;
        }

        /// <summary>把探针结果合并进 report。pre=null 时同步跑一次（旧路径），并行化调用点传入预取数据。
        /// 合并是原子的：解析中途失败不再留下半更新的 report（旧实现边解析边写 report）。</summary>
        private static void MergeNodeProbe(DshCompatReport r, Action<string>? log, ProbeData? pre = null)
        {
                ProbeData? d = pre ?? RunNodeProbeCore(r, log);
                if (d == null)
                {
                        return;
                }
                foreach (string f in d.Failures)
                {
                        r.ProbeErrors.Add(f);
                }
                if (!d.Ran)
                {
                        return;
                }
                if (!string.IsNullOrWhiteSpace(d.RuntimeVersion))
                {
                        r.DshVersion = d.RuntimeVersion;
                }
                foreach (ProbePlugin p in d.Plugins)
                {
                        DshPluginInfo? info = r.Plugins.FirstOrDefault((DshPluginInfo x) => string.Equals(x.Name, p.Name, StringComparison.Ordinal));
                        if (info == null)
                        {
                                info = new DshPluginInfo { Name = p.Name };
                                r.Plugins.Add(info);
                        }
                        info.Installed = p.Installed;
                        if (p.Dir.Length > 0)
                        {
                                info.Dir = p.Dir;
                        }
                        if (p.Version.Length > 0)
                        {
                                info.Version = p.Version;
                        }
                        info.IsBundle = p.IsBundle;
                        info.InBundles = p.InBundles;
                        if (p.CompatibleSet)
                        {
                                info.Compatible = p.Compatible;
                        }
                        info.Exempted = p.Exempted;
                        if (p.Spec.Length > 0)
                        {
                                info.Spec = p.Spec;
                        }
                        info.PeerIssues.Clear();
                        foreach (KeyValuePair<string, string> kv in p.PeerIssues)
                        {
                                info.PeerIssues[kv.Key] = kv.Value;
                        }
                        info.MissingSpecs.Clear();
                        foreach (string spec in p.MissingSpecs)
                        {
                                info.MissingSpecs.Add(spec);
                        }
                        info.Errors.Clear();
                        foreach (string e in p.Errors)
                        {
                                info.Errors.Add(e);
                        }
                }
                r.ProbeRan = true;
                log?.Invoke("[兼容] DSH 探针: 权威判定完成（runtime " + r.DshVersion + "）");
        }

        private static string ExtractJson(string stdout)
        {
                string s = stdout ?? "";
                int start = s.IndexOf('{');
                int end = s.LastIndexOf('}');
                if (start < 0 || end <= start)
                {
                        return "";
                }
                return s.Substring(start, end - start + 1);
        }

        private const string NodeProbeScript = """
import { readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';

const dshDir = process.argv[2];
const profileDir = process.argv[3];
const out = { ok: false, runtimeVersion: null, plugins: [], errors: [] };
const BASE = ['@deepseek-ai/cordis', '@deepseek-ai/schemastery'];

function readJson(p) { try { return JSON.parse(readFileSync(p, 'utf8')); } catch (e) { return null; } }
function resolveDir(name) {
  const cands = [
    join(profileDir, 'node_modules', name),
    join(dshDir, 'apps', 'cli', 'node_modules', name),
    join(dshDir, 'apps', 'web', 'node_modules', name),
    join(dshDir, 'node_modules', name)
  ];
  for (const c of cands) { if (existsSync(join(c, 'package.json'))) { return c; } }
  return null;
}

let appBoot = null;
try {
  appBoot = await import(pathToFileURL(join(dshDir, 'apps', 'cli', 'node_modules', '@deepseek-ai', 'dsh-app-boot', 'lib', 'index.js')).href);
} catch (e) {
  out.errors.push('app-boot 导入失败: ' + String((e && e.message) || e));
}
if (appBoot) {
  try { out.runtimeVersion = appBoot.getDshRuntimeVersion(); } catch (e) { out.errors.push('runtime: ' + String((e && e.message) || e)); }
}
let exemptions = {};
if (appBoot) {
  try { exemptions = (appBoot.readProfileCompatibility(profileDir) || {}).exemptions || {}; } catch (e) { out.errors.push('compatibility.json: ' + String((e && e.message) || e)); }
}

const manifest = readJson(join(profileDir, 'package.json')) || {};
const bundles = new Set(((manifest.dsh || {}).profile || {}).bundles || []);
const deps = new Set(Object.keys(manifest.dependencies || {}));
const names = Array.from(new Set([...bundles, ...deps]));

for (const name of names) {
  const dir = resolveDir(name);
  const rec = { name, dir: dir || null, installed: !!dir, version: null, isBundle: false, inBundles: bundles.has(name), compatible: null, exempted: false, peers: {}, missing: [], errors: [], spec: (manifest.dependencies || {})[name] || null };
  if (!dir) { out.plugins.push(rec); continue; }
  const pj = readJson(join(dir, 'package.json'));
  if (!pj) { rec.errors.push('package.json 不可读'); out.plugins.push(rec); continue; }
  rec.version = pj.version || null;
  rec.isBundle = !!(pj.dsh && pj.dsh.bundle && pj.dsh.bundle.patch);
  if (appBoot) {
    try {
      const issue = appBoot.evaluatePluginCompatibility(pj, exemptions, out.runtimeVersion);
      if (issue === undefined) { rec.compatible = true; }
      else { rec.compatible = !!issue.exempted; rec.exempted = !!issue.exempted; rec.peers = issue.peers || {}; }
    } catch (e) { rec.errors.push('compat: ' + String((e && e.message) || e)); }
  }
  const optional = new Set(Object.entries(pj.peerDependenciesMeta || {}).filter(([, v]) => v && v.optional).map(([k]) => k));
  const specs = new Set([...Object.keys(pj.peerDependencies || {}), ...Object.keys(pj.dependencies || {}), ...BASE].filter((s) => !optional.has(s)));
  const anchor = pathToFileURL(join(dir, 'package.json')).href;
  let req = null;
  try { req = createRequire(anchor); } catch (e) { req = null; }
  for (const spec of specs) {
    let ok = false;
    if (req) {
      try { req.resolve(spec); ok = true; }
      catch (e) { if (e && e.code && e.code !== 'MODULE_NOT_FOUND') { ok = true; } }
    }
    if (!ok) { try { import.meta.resolve(spec, anchor); ok = true; } catch (e) { } }
    if (!ok) { rec.missing.push(spec); }
  }
  out.plugins.push(rec);
}
out.ok = true;
process.stdout.write(JSON.stringify(out));
""";


        // ============================== 修复 ==============================

        /// <summary>
        /// 执行自动修复：bundle 激活表 → 失效补丁 → 失效链接，全部先备份再写入，
        /// 完成后重新审计并返回结果。
        /// </summary>
        /// <summary>
        /// 只重连/清理 node_modules 失效链接，不碰 bundle 激活表与补丁。
        /// 用于"DSH 启动失败且日志出现 ERR_MODULE_NOT_FOUND"时的快速自愈：
        /// pnpm 的 workspace 链接存的是绝对路径，DSH 目录被移动/复制后全部悬空，
        /// 表现为 Cannot find package '@deepseek-ai/...'。
        /// includeDumpConfig=false 可跳过跑 node 的探针，扫描快很多。
        /// </summary>
        public static (int Detected, int Relinked, int Removed, int Failed) RepairBrokenLinksOnly(string dshDir, string profile, Action<string>? log = null)
        {
                DshCompatReport report = Audit(dshDir, profile, log, includeDumpConfig: false);
                int detected = report.LinkIssues.Count;
                if (detected == 0)
                {
                        return (0, 0, 0, 0);
                }
                (int relinked, int removed, int failed) = RepairLinks(report, log);
                return (detected, relinked, removed, failed);
        }

        /// <summary>修复互斥闸门：手动修复与 agent 修复（以及并发的多个 agent 调用）必须串行——
        /// 备份/cordis.patch.yml/链接/junction 各步骤交错执行会互相踩同一 checkout。
        /// internal 供 DshBackupService 共用：恢复插件环境同样写 profile 补丁层与 node_modules，
        /// 与兼容修复并发会互相踩同一份文件。</summary>
        internal static readonly SemaphoreSlim RepairGate = new(1, 1);

        /// <summary>对外入口：过修复闸门后执行 RepairCore。排队与超时都显式记录，不静默。</summary>
        public static DshCompatRepairResult Repair(string dshDir, string profile, DshCompatReport report, Action<string>? log = null)
        {
                if (!RepairGate.Wait(TimeSpan.FromSeconds(5)))
                {
                        log?.Invoke("[兼容修复] 另一个兼容修复正在进行，排队等待 ...");
                        if (!RepairGate.Wait(TimeSpan.FromMinutes(20)))
                        {
                                DshCompatRepairResult r0 = new DshCompatRepairResult();
                                r0.Messages.Add("修复超时: 已有兼容修复超过 20 分钟未结束，本次未执行");
                                return r0;
                        }
                }
                try
                {
                        return RepairCore(dshDir, profile, report, log);
                }
                finally
                {
                        RepairGate.Release();
                }
        }

        private static DshCompatRepairResult RepairCore(string dshDir, string profile, DshCompatReport report, Action<string>? log)
        {
                DshCompatRepairResult res = new DshCompatRepairResult();
                string dir = string.IsNullOrWhiteSpace(dshDir) ? report.DshDir : dshDir.Trim().Trim('"');
                string prof = string.IsNullOrWhiteSpace(profile) ? report.Profile : profile.Trim();
                // 每个修复步骤独立兜底: 一步抛穿会让"备份已建、后续补丁/链接/插件全不修"，
                // 用户只看到一行"修复异常"。步骤之间没有依赖顺序上的强耦合，失败只记账继续走。
                void Step(string name, Action step)
                {
                        try
                        {
                                step();
                        }
                        catch (Exception ex)
                        {
                                res.Messages.Add(name + "失败: " + ex.Message);
                                log?.Invoke("[兼容修复] " + name + "异常: " + ex.Message);
                        }
                }
                try
                {
                        // 0) 统一先重审: 传入的 report 是用户看确认框之前的快照,
                        //    确认期间 DSH 自身/插件管理窗口可能已改动, 全部修复决策基于当前状态
                        log?.Invoke("[兼容修复] 重新审计以获取当前状态 ...");
                        DshCompatReport fresh = Audit(dir, prof, log, includeDumpConfig: true);
                        // 结论基准戳: 修复决策与最终结论都锚定在这份重审上（版本/HEAD/时刻），
                        // 报告被用户/agent 引用时可以对照是否已过期。
                        res.Messages.Add("结论基准: 重审于 " + DateTime.Now.ToString("HH:mm:ss")
                                + " · DSH " + fresh.DshVersion + " @ " + Short(fresh.Head)
                                + " · 错误 " + fresh.ErrorCount + " · 可修复 " + fresh.RepairableCount);

                        // 1) bundle 激活表
                        if (fresh.ManifestRepairNeeded)
                        {
                                try
                                {
                                        string msg = RepairManifest(fresh, log);
                                        res.ManifestChanged = true;
                                        res.Messages.Add(msg);
                                        log?.Invoke("[兼容修复] " + msg);
                                }
                                catch (Exception ex)
                                {
                                        // 单步异常不撤销其余步骤: 否则备份已建而补丁/链接/插件全不修
                                        res.Messages.Add("bundle 激活表修复失败: " + ex.Message);
                                        log?.Invoke("[兼容修复] bundle 修复异常: " + ex.Message);
                                }
                        }

                        // 3) cordis.patch.yml：改名迁移 + 注释失效 + 删除误停用行（重新启用插件）
                        HashSet<string> removeIds = new HashSet<string>(fresh.OrphanDisableIds, StringComparer.Ordinal);
                        if (fresh.PatchIssues.Any((DshPatchIssue x) => x.Repairable) || removeIds.Count > 0)
                        {
                                Step("补丁文件", () =>
                                {
                                        (int commented, int migrated, int removedBlocks, bool changed) = RepairPatchFile(fresh.PatchFilePath, fresh.PatchIssues, removeIds, log);
                                        res.CommentedPatchBlocks = commented;
                                        res.MigratedPatchAliases = migrated;
                                        res.RemovedDisableBlocks = removedBlocks;
                                        if (changed)
                                        {
                                                string msg = "补丁修复: 迁移 " + migrated + " 条改名，注释 " + commented + " 条失效条目，重新启用删除 " + removedBlocks + " 条禁用行（已备份 cordis.patch.yml）";
                                                res.Messages.Add(msg);
                                                log?.Invoke("[兼容修复] " + msg);
                                        }
                                });
                        }

                        // 3a) bundle 补丁文件里的失效裸 id 条目：加载器对不存在的目标只 warn+跳过，
                        //     整块注释零行为变化（与 profile 层同语义）；bundle 更新/重装会还原文件，
                        //     上游若修了死条目则自然消失
                        if (fresh.BundlePatchFixes.Count > 0)
                        {
                                Step("bundle 补丁修复", () =>
                                {
                                        (int bfiles, int bids) = RepairBundlePatchFiles(fresh.BundlePatchFixes, log);
                                        if (bids > 0)
                                        {
                                                string msg = "bundle 补丁修复: 注释 " + bids + " 条失效条目（"
                                                        + bfiles + " 个文件，改前已备份 .bak-compat-*）";
                                                res.Messages.Add(msg);
                                                log?.Invoke("[兼容修复] " + msg);
                                        }
                                });
                        }

                        // 3b) 清理 .dsh-market/state.json 中对应的停用记录
                        if (fresh.MarketStateRepairNeeded && fresh.ReenabledPlugins.Count > 0)
                        {
                                Step("市场 state 清理", () =>
                                {
                                        string mmsg = RepairMarketState(fresh, log);
                                        res.MarketStateChanged = true;
                                        res.Messages.Add(mmsg);
                                        log?.Invoke("[兼容修复] " + mmsg);
                                });
                        }

                        // 3c) 入口文件里永不解析的 inject 服务名
                        if (fresh.InjectFixes.Count > 0)
                        {
                                Step("inject 改写", () =>
                                {
                                        string imsg = RepairInjectFixes(fresh, log);
                                        res.Messages.Add(imsg);
                                        log?.Invoke("[兼容修复] " + imsg);
                                });
                        }
                        // 3d) 死依赖声明：peer/devDep 引用已被 DSH 上游删除的包
                        if (fresh.DeadPeerFixes.Count > 0)
                        {
                                Step("死依赖清理", () =>
                                {
                                        int dremoved = RepairDeadPeerFixes(fresh, log);
                                        res.DeadPeersRemoved += dremoved;
                                        string msg = "死依赖清理: 移除 " + dremoved + " 条死声明（涉及 "
                                                + fresh.DeadPeerFixes.Select((DshDeadPeerFix f) => f.PluginName).Distinct().Count() + " 个插件，改前已备份）";
                                        res.Messages.Add(msg);
                                        log?.Invoke("[兼容修复] " + msg);
                                });
                        }

                        // 3e) compatibility.json 陈旧豁免条目
                        if (fresh.StaleExemptions.Count > 0)
                        {
                                Step("豁免清理", () =>
                                {
                                        int sremoved = RepairStaleExemptions(fresh, log);
                                        res.StaleExemptionsRemoved += sremoved;
                                        string msg = "豁免清理: 移除 compatibility.json 中 " + sremoved + " 条陈旧条目（改前已备份）";
                                        res.Messages.Add(msg);
                                        log?.Invoke("[兼容修复] " + msg);
                                });
                        }

                        // 3f) 插件文本里被上游改名的包引用（preset 行 id + 包名）：纯改名重放。
                        //     插件更新/重装/插件环境快照恢复都会把上一次重放冲掉，故可反复执行。
                        if (fresh.PresetRenameFixes.Count > 0)
                        {
                                Step("改名引用重放", () =>
                                {
                                        int nre = RepairPresetRenames(fresh, log);
                                        res.PresetRenamesApplied += nre;
                                        if (nre > 0)
                                        {
                                                string msg = "改名引用重放: 改名 " + nre + " 处（涉及 "
                                                        + fresh.PresetRenameFixes.Select((DshPresetRenameFix f) => f.PluginName).Distinct().Count()
                                                        + " 个插件，改前已备份 .bak-compat-*；需重启 DSH host 生效）";
                                                res.Messages.Add(msg);
                                                log?.Invoke("[兼容修复] " + msg);
                                        }
                                });
                        }

                        // 4) node_modules 失效链接
                        Step("链接修复", () =>
                        {
                                (int relinked, int removed, int failed) = RepairLinks(fresh, log);
                                res.RelinkedLinks = relinked;
                                res.RemovedLinks = removed;
                                if (relinked > 0 || removed > 0 || failed > 0)
                                {
                                        string msg = "链接修复: 重连 " + relinked + " 条，清理 " + removed + " 条" + (failed > 0 ? "，失败 " + failed + " 条" : "");
                                        res.Messages.Add(msg);
                                        log?.Invoke("[兼容修复] " + msg);
                                }
                        });

                        // 4b) peer 与 DSH 版本不兼容 → pnpm 升级到最新（registry 依赖）
                        if (fresh.PluginsToUpgrade.Count > 0)
                        {
                                Step("插件升级", () =>
                                {
                                        string msg = RepairUpgradePlugins(fresh, log);
                                        res.Messages.Add(msg);
                                        log?.Invoke("[兼容修复] " + msg);
                                });
                        }

                        // 升级后重审一次：下面的 4b.2（死依赖）与 4c（缺失 peer junction）都基于这份新状态
                        DshCompatReport afterUpgrade = fresh;
                        if (fresh.PluginsToUpgrade.Count > 0)
                        {
                                Step("升级后重审", () =>
                                {
                                        afterUpgrade = Audit(dir, prof, log, includeDumpConfig: false);
                                });
                        }
                        // 4b.2) 升级后的新版可能又带来死依赖声明（如最新版仍声明 dsh-invariants）：
                        // 3d 清的是升级前那份清单，这里基于升级后重审再清一次，避免要等到下一次修复。
                        if (fresh.PluginsToUpgrade.Count > 0 && afterUpgrade.DeadPeerFixes.Count > 0)
                        {
                                Step("升级后死依赖清理", () =>
                                {
                                        int dremoved2 = RepairDeadPeerFixes(afterUpgrade, log);
                                        if (dremoved2 > 0)
                                        {
                                                res.DeadPeersRemoved += dremoved2;
                                                string msg = "升级后死依赖清理: 移除 " + dremoved2 + " 条声明";
                                                res.Messages.Add(msg);
                                                log?.Invoke("[兼容修复] " + msg);
                                        }
                                });
                        }
                        // 4b.3) 同理，升级带回来的新版可能又把旧名写回（上游没跟改）：
                        // 基于升级后重审的清单再重放一次，不必等下一次修复。
                        if (fresh.PluginsToUpgrade.Count > 0 && afterUpgrade.PresetRenameFixes.Count > 0)
                        {
                                Step("升级后改名引用重放", () =>
                                {
                                        int nre2 = RepairPresetRenames(afterUpgrade, log);
                                        if (nre2 > 0)
                                        {
                                                res.PresetRenamesApplied += nre2;
                                                string msg = "升级后改名引用重放: 改名 " + nre2 + " 处（需重启 DSH host 生效）";
                                                res.Messages.Add(msg);
                                                log?.Invoke("[兼容修复] " + msg);
                                        }
                                });
                        }
                        // 4c) 缺失 peer → 在共享 node_modules 建 junction（覆盖新装插件的缺失项）
                        if (afterUpgrade.PeerJunctionFixes.Count > 0)
                        {
                                Step("peer junction 补齐", () =>
                                {
                                        (int linked, int jfailed) = RepairPeerJunctions(afterUpgrade, log);
                                        if (linked > 0 || jfailed > 0)
                                        {
                                                string msg = "peer 补齐: junction " + linked + " 条" + (jfailed > 0 ? "，失败 " + jfailed + " 条" : "");
                                                res.Messages.Add(msg);
                                                log?.Invoke("[兼容修复] " + msg);
                                        }
                                });
                        }

                        // 5) 复检：复检本身出错也不能把报告丢掉，退回修复前那份给调用方
                        log?.Invoke("[兼容修复] 修复完成，重新检查 ...");
                        try
                        {
                                res.Report = Audit(dir, prof, log, includeDumpConfig: true);
                                res.Messages.Add("复检：错误 " + res.Report.ErrorCount + " · 警告 " + res.Report.WarningCount + " · 可修复 " + res.Report.RepairableCount);
                                res.RemainingErrors = res.Report.ErrorCount;
                                res.RemainingRepairable = res.Report.RepairableCount;
                        }
                        catch (Exception ex)
                        {
                                res.Report = fresh;
                                res.Messages.Add("复检失败: " + ex.Message);
                                log?.Invoke("[兼容修复] 复检异常（结论取自修复前那份报告）: " + ex.Message);
                        }
                }
                catch (Exception ex)
                {
                        res.Messages.Add("修复异常: " + ex.Message);
                        try
                        {
                                res.Report = Audit(dir, prof, log, includeDumpConfig: false);
                        }
                        catch
                        {
                        }
                        res.RemainingErrors = Math.Max(1, res.Report.ErrorCount);
                        res.RemainingRepairable = res.Report.RepairableCount;
                }
                return res;
        }

        private static string RepairManifest(DshCompatReport report, Action<string>? log)
        {
                string path = report.ProfileManifestPath;
                if (!File.Exists(path))
                {
                        return "package.json 不存在，跳过 bundle 修复";
                }
                string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                File.Copy(path, backup, true);
                JsonNode? root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
                if (root == null)
                {
                        return "package.json 解析为空，跳过";
                }
                JsonObject dsh = root["dsh"] as JsonObject ?? new JsonObject();
                root["dsh"] = dsh;
                JsonObject profileObj = dsh["profile"] as JsonObject ?? new JsonObject();
                dsh["profile"] = profileObj;
                JsonArray bundles = profileObj["bundles"] as JsonArray ?? new JsonArray();
                profileObj["bundles"] = bundles;

                List<string> names = new List<string>();
                foreach (JsonNode? n in bundles)
                {
                        // 只用 TryGetValue 取值：GetValue<string>() 遇到对象/数字/null 会抛
                        // InvalidOperationException，整次 Repair 会在第 1 步中断（备份已建、后续全不执行）。
                        if (n is JsonValue jv && jv.TryGetValue<string>(out string? s) && !string.IsNullOrWhiteSpace(s))
                        {
                                names.Add(s);
                        }
                }
                int removed = names.RemoveAll((string x) => report.BundlesToRemove.Contains(x, StringComparer.Ordinal));
                foreach (string add in report.BundlesToAdd)
                {
                        if (!names.Contains(add, StringComparer.Ordinal))
                        {
                                names.Add(add);
                        }
                }
                JsonArray rebuilt = new JsonArray();
                foreach (string n in names)
                {
                        rebuilt.Add(n);
                }
                profileObj["bundles"] = rebuilt;

                JsonSerializerOptions opt = new JsonSerializerOptions
                {
                        WriteIndented = true,
                        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
                };
                WriteFileAtomic(path, root.ToJsonString(opt) + Environment.NewLine);
                return "bundle 激活表已更新（补 " + report.BundlesToAdd.Count + "，移除 " + removed + "），备份: " + Path.GetFileName(backup);
        }

        /// <summary>清理 .dsh-market/state.json 中「被重新启用」插件的停用记录（先备份）。</summary>
        private static string RepairMarketState(DshCompatReport report, Action<string>? log)
        {
                string path = report.MarketStatePath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                        return "market state.json 不存在，跳过停用记录清理";
                }
                try
                {
                        JsonNode? root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
                        if (root == null || root["disabled"] is not JsonArray arr)
                        {
                                return "market state.json 无可清理的 disabled 列表";
                        }
                        HashSet<string> keepOff = new HashSet<string>(report.ReenabledPlugins, StringComparer.Ordinal);
                        JsonArray next = new JsonArray();
                        List<string> removedNames = new List<string>();
                        foreach (JsonNode? node in arr)
                        {
                                string? s = node?.GetValue<string>();
                                if (string.IsNullOrWhiteSpace(s))
                                {
                                        continue;
                                }
                                if (keepOff.Contains(s))
                                {
                                        removedNames.Add(s);
                                }
                                else
                                {
                                        next.Add(s);
                                }
                        }
                        if (removedNames.Count == 0)
                        {
                                return "market state.json 无需清理";
                        }
                        string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                        File.Copy(path, backup, true);
                        root["disabled"] = next;
                        JsonSerializerOptions opt = new JsonSerializerOptions
                        {
                                WriteIndented = false,
                                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
                        };
                        WriteFileAtomic(path, root.ToJsonString(opt) + Environment.NewLine);
                        return "market 停用记录已清理: " + string.Join(", ", removedNames) + "（已备份 state.json）";
                }
                catch (Exception ex)
                {
                        return "market state.json 清理失败: " + ex.Message;
                }
        }

        /// <summary>注释失效补丁、迁移已知改名、删除误停用行。只处理非 insert 的顶层补丁块；
        /// 写入前备份整个文件。返回 (注释块数, 迁移块数, 删除的禁用块数, 是否有改动)。</summary>
        private static (int Commented, int Migrated, int Removed, bool Changed) RepairPatchFile(string path, List<DshPatchIssue> issues, HashSet<string> removeIds, Action<string>? log)
        {
                if (!File.Exists(path))
                {
                        return (0, 0, 0, false);
                }
                Dictionary<string, string> renames = new Dictionary<string, string>(StringComparer.Ordinal);
                HashSet<string> commentIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (DshPatchIssue issue in issues)
                {
                        if (!issue.Repairable)
                        {
                                continue;
                        }
                        if (issue.Kind == "Alias" && issue.AliasTarget.Length > 0)
                        {
                                renames[issue.Id] = issue.AliasTarget;
                        }
                        else if (issue.Kind == "NotFound")
                        {
                                commentIds.Add(issue.Id);
                        }
                }
                if (renames.Count == 0 && commentIds.Count == 0 && (removeIds == null || removeIds.Count == 0))
                {
                        return (0, 0, 0, false);
                }
                string raw = File.ReadAllText(path, Encoding.UTF8);
                string nl = raw.Contains("\r\n") ? "\r\n" : "\n";
                string[] lines = raw.Replace("\r\n", "\n").Split('\n');
                List<PatchBlock> blocks = ParsePatchBlocks(lines);
                HashSet<int> deleteLines = new HashSet<int>();
                int commented = 0;
                int migrated = 0;
                int removed = 0;
                foreach (PatchBlock b in blocks)
                {
                        if (b.Id.Length == 0 || b.HasInsert)
                        {
                                continue;
                        }
                        // 被市场/载体误停用的纯禁用行：整块删除 = 重新启用插件
                        if (removeIds != null && removeIds.Contains(b.Id) && !b.HasConfig && !b.HasName && b.DisabledValues.Count > 0)
                        {
                                for (int k = b.Start; k <= b.End; k++)
                                {
                                        deleteLines.Add(k);
                                }
                                int after = b.End + 1;
                                if (after < lines.Length && string.IsNullOrWhiteSpace(lines[after]))
                                {
                                        deleteLines.Add(after);
                                }
                                removed++;
                                log?.Invoke("[兼容修复] 重新启用插件，移除禁用行: " + b.Id);
                                continue;
                        }
                        if (renames.TryGetValue(b.Id, out string? newId))
                        {
                                PatchAliases.TryGetValue(b.Id, out (string NewId, Dictionary<string, string> Keys) map);
                                for (int k = b.Start; k <= b.End; k++)
                                {
                                        if (Regex.IsMatch(lines[k], @"^\s*-\s*id:\s*"))
                                        {
                                                lines[k] = Regex.Replace(lines[k], @"^(\s*-\s*id:\s*).*$", "${1}" + newId);
                                        }
                                        if (map.Keys.Count > 0)
                                        {
                                                Match km = Regex.Match(lines[k], @"^(?<ind>\s*)(?<key>[A-Za-z0-9_.\-]+)(?<rest>\s*:.*)$");
                                                if (km.Success && map.Keys.TryGetValue(km.Groups["key"].Value, out string? nk))
                                                {
                                                        lines[k] = km.Groups["ind"].Value + nk + km.Groups["rest"].Value;
                                                }
                                        }
                                }
                                migrated++;
                                log?.Invoke("[兼容修复] 补丁改名 " + b.Id + " → " + newId);
                        }
                        else if (commentIds.Contains(b.Id))
                        {
                                for (int k = b.Start; k <= b.End; k++)
                                {
                                        if (string.IsNullOrWhiteSpace(lines[k]) || lines[k].TrimStart().StartsWith("#", StringComparison.Ordinal))
                                        {
                                                continue;
                                        }
                                        lines[k] = "# " + lines[k];
                                }
                                commented++;
                                log?.Invoke("[兼容修复] 注释失效补丁: " + b.Id);
                        }
                }
                if (commented == 0 && migrated == 0 && removed == 0)
                {
                        return (0, 0, 0, false);
                }
                string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                File.Copy(path, backup, true);
                if (deleteLines.Count > 0)
                {
                        List<string> kept = new List<string>();
                        for (int k = 0; k < lines.Length; k++)
                        {
                                if (!deleteLines.Contains(k))
                                {
                                        kept.Add(lines[k]);
                                }
                        }
                        lines = kept.ToArray();
                }
                WriteFileAtomic(path, string.Join(nl, lines));
                return (commented, migrated, removed, true);
        }

        /// <summary>
        /// 修复 bundle 补丁文件里的失效裸 id 条目（<see cref="DshBundlePatchFix"/>）：
        /// 加载器（vendor/include/src/patch.ts applyPatches）对不存在的目标只 warn+跳过，整块注释
        /// 与保留在加载器层面等价、零行为变化，但清掉「失效补丁目标/裸 id 可疑」两类检查结论。
        /// 沿用 profile 层修复的先例：整块注释（可回溯）+ .bak-compat-* 备份 + WriteFileAtomic，
        /// 保留原换行风格与 !!js 表达式；insert 块、合成树中存在的有效裸 id 一律不动。
        /// 紧贴死块上方、无空行分隔的注释行一并注释——它们是对该死块的说明
        /// （如「关掉旧的独立红队包行…」）；上溯遇到空行或非注释行即停，绝不波及文件头/其它块的注释。
        /// 无 manifest/校验和需要同步（dsh.bundle.patch 只是路径，每次启动重读）。
        /// </summary>
        private static (int Files, int Ids) RepairBundlePatchFiles(List<DshBundlePatchFix> fixes, Action<string>? log)
        {
                int touched = 0;
                int totalIds = 0;
                foreach (DshBundlePatchFix fix in fixes)
                {
                        string path = fix.PatchFile;
                        if (string.IsNullOrEmpty(path) || !File.Exists(path) || fix.Ids.Count == 0)
                        {
                                continue;
                        }
                        try
                        {
                                string raw = File.ReadAllText(path, Encoding.UTF8);
                                string nl = raw.Contains("\r\n") ? "\r\n" : "\n";
                                string[] lines = raw.Replace("\r\n", "\n").Split('\n');
                                List<PatchBlock> blocks = ParsePatchBlocks(lines);
                                HashSet<string> ids = new HashSet<string>(fix.Ids, StringComparer.Ordinal);
                                HashSet<int> commentLines = new HashSet<int>();
                                int done = 0;
                                foreach (PatchBlock b in blocks)
                                {
                                        // 只注释顶层裸 id 死块: insert 块是新增行语义, 动了就是行为变化
                                        if (b.Id.Length == 0 || b.HasInsert || !ids.Contains(b.Id))
                                        {
                                                continue;
                                        }
                                        for (int k = b.Start; k <= b.End; k++)
                                        {
                                                if (string.IsNullOrWhiteSpace(lines[k]) || lines[k].TrimStart().StartsWith("#", StringComparison.Ordinal))
                                                {
                                                        continue;
                                                }
                                                commentLines.Add(k);
                                        }
                                        for (int k = b.Start - 1; k >= 0 && lines[k].TrimStart().StartsWith("#", StringComparison.Ordinal); k--)
                                        {
                                                commentLines.Add(k);
                                        }
                                        done++;
                                        log?.Invoke("[兼容修复] bundle " + fix.BundleName + " 注释失效条目: " + b.Id + " → " + path);
                                }
                                if (done == 0)
                                {
                                        continue;
                                }
                                string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                                File.Copy(path, backup, true);
                                List<string> kept = new List<string>();
                                for (int k = 0; k < lines.Length; k++)
                                {
                                        kept.Add(commentLines.Contains(k) ? "# " + lines[k] : lines[k]);
                                }
                                WriteFileAtomic(path, string.Join(nl, kept));
                                touched++;
                                totalIds += done;
                        }
                        catch (Exception ex)
                        {
                                log?.Invoke("[兼容修复] bundle 补丁修复异常 (" + path + "): " + ex.Message);
                        }
                }
                return (touched, totalIds);
        }

        private static (int Relinked, int Removed, int Failed) RepairLinks(DshCompatReport report, Action<string>? log)
        {
                int relinked = 0;
                int removed = 0;
                int failed = 0;
                foreach (DshLinkIssue issue in report.LinkIssues)
                {
                        try
                        {
                                FileSystemInfo? entry = GetExistingReparsePoint(issue.LinkPath);
                                if (entry == null)
                                {
                                        continue;
                                }
                                bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                                if (!IsBrokenLink(entry.FullName, isDir))
                                {
                                        continue;
                                }
                                bool wantRelink = issue.Action == "relink"
                                        && issue.NewTarget.Length > 0
                                        && Directory.Exists(issue.NewTarget)
                                        && File.Exists(Path.Combine(issue.NewTarget, "package.json"));
                                RemoveLink(entry.FullName);
                                if (wantRelink && CreateJunction(entry.FullName, issue.NewTarget))
                                {
                                        relinked++;
                                        log?.Invoke("[兼容修复] 重连 " + issue.PackageName + " → " + issue.NewTarget);
                                }
                                else
                                {
                                        removed++;
                                        log?.Invoke("[兼容修复] 清理失效链接 " + issue.PackageName + (issue.NewTarget.Length > 0 ? "（无可用替代）" : ""));
                                }
                        }
                        catch (Exception ex)
                        {
                                failed++;
                                log?.Invoke("[兼容修复] 链接处理失败 " + issue.PackageName + ": " + ex.Message);
                        }
                }
                return (relinked, removed, failed);
        }

        /// <summary>
        /// peer 与 DSH 不兼容的 registry 插件 → pnpm add @latest 一次性升级（需已停止 DSH）。
        /// 升级前先过 discovery 预检：缓存显示最新版会被门禁拒绝的直接跳过，避免升完才发现失败。
        /// </summary>
        public static string RepairUpgradePlugins(DshCompatReport report, Action<string>? log)
        {
                if (!report.PnpmOk || Toolchain.ResolvePnpmExe() == null)
                {
                        return "pnpm 不可用，跳过插件升级（已查找 PATH/PNPM_HOME/%APPDATA%\\npm/%LOCALAPPDATA%\\pnpm/node 目录）";
                }
                List<string> names = new();
                List<string> skipped = new();
                List<string> noUpdate = new();
                List<string> unknown = new();
                foreach (string name in report.PluginsToUpgrade)
                {
                        DshPluginInfo? info = report.Plugins.FirstOrDefault((DshPluginInfo x) => x.Name == name);
                        string installed = info?.Version ?? "";
                        // 审计阶段已实时查过 registry；若没有（网络抖动），这里再强制查一次，避免拿过期缓存做决定。
                        if (info != null && !info.RegistryChecked)
                        {
                                RegistryPackageInfo? reg = QueryRegistryPackage(name, report.ProfileDir, 25, force: true);
                                if (reg != null)
                                {
                                        info.RegistryChecked = true;
                                        info.LatestVersion = reg.Version;
                                        (bool evalBlocked, string evalName, string evalRange) = reg.EvaluateGate(report.DshVersion);
                                        info.LatestGateBlocked = evalBlocked;
                                        info.LatestGateName = evalName;
                                        info.LatestGateRange = evalRange;
                                }
                        }
                        string latest = info?.LatestVersion ?? "";
                        if (latest.Length == 0)
                        {
                                unknown.Add(name + "@" + installed + "（registry 查询失败）");
                                log?.Invoke("[兼容修复] 跳过升级 " + name + "：无法查询 registry 最新版（网络异常）");
                                continue;
                        }
                        if (info != null && info.LatestGateBlocked)
                        {
                                skipped.Add(name + "（最新 " + latest + " 的 " + info.LatestGateName + " = "
                                        + info.LatestGateRange + "，当前 DSH " + report.DshVersion + " 不满足）");
                                log?.Invoke("[兼容修复] 跳过升级 " + name + "：最新版会被门禁拒绝（"
                                        + info.LatestGateName + " = " + info.LatestGateRange + "）");
                                continue;
                        }
                        if (SemverUtil.CompareVersions(latest, installed) <= 0)
                        {
                                noUpdate.Add(name + "@" + installed + "（registry 已是最新；其 peer 声明不含当前 DSH "
                                        + report.DshVersion + "，需上游发版）");
                                log?.Invoke("[兼容修复] " + name + " 已是最新 " + installed
                                        + "，registry 无更新版本 → 跳过 pnpm add（不兼容来自上游 peer 范围）");
                                continue;
                        }
                        names.Add(name);
                }
                if (names.Count == 0)
                {
                        List<string> parts = new();
                        if (skipped.Count > 0)
                        {
                                parts.Add("门禁预判被拒 " + skipped.Count + " 个（" + string.Join("；", skipped) + "）");
                        }
                        if (noUpdate.Count > 0)
                        {
                                parts.Add("registry 无更新 " + noUpdate.Count + " 个（" + string.Join("；", noUpdate) + "）");
                        }
                        if (unknown.Count > 0)
                        {
                                parts.Add("registry 查询失败 " + unknown.Count + " 个（" + string.Join("；", unknown) + "）");
                        }
                        return "插件升级：未执行 pnpm add —— " + string.Join("，", parts);
                }
                string args = string.Join(" ", names.Select((string n) => n + "@latest"));
                log?.Invoke("[兼容修复] pnpm add " + args + "（可能需要数分钟）...");
                List<string> addArgs = new List<string> { "/c", "pnpm", "add" };
                addArgs.AddRange(names.Select((string n) => n + "@latest"));
                addArgs.Add(PnpmFetchTimeoutArg);
                (int ExitCode, string StdOut, string StdErr)? r = RunCapture("cmd.exe", addArgs, report.ProfileDir, 900);
                if (r == null || r.Value.ExitCode != 0)
                {
                        // 默认 registry 超时/被墙时，用国内镜像重试一次（不改本机 .npmrc）。
                        log?.Invoke("[兼容修复] 默认 registry 升级失败，改用 registry.npmmirror.com 重试 ...");
                        List<string> mirrorArgs = new List<string> { "/c", "pnpm", "add" };
                        mirrorArgs.AddRange(names.Select((string n) => n + "@latest"));
                        mirrorArgs.Add(PnpmFetchTimeoutArg);
                        mirrorArgs.Add("--registry=https://registry.npmmirror.com");
                        (int ExitCode, string StdOut, string StdErr)? r2 = RunCapture("cmd.exe", mirrorArgs, report.ProfileDir, 900);
                        if (r2 != null && r2.Value.ExitCode == 0)
                        {
                                r = r2;
                        }
                }
                if (r == null)
                {
                        return "pnpm 启动失败，插件升级未执行";
                }
                string tail = Tail(r.Value.StdErr.Length > 0 ? r.Value.StdErr : r.Value.StdOut, 600);
                List<string> notes = new();
                if (skipped.Count > 0)
                {
                        notes.Add("另跳过 " + skipped.Count + " 个（预判被门禁拒绝）：" + string.Join("；", skipped));
                }
                if (noUpdate.Count > 0)
                {
                        notes.Add("另 " + noUpdate.Count + " 个 registry 已是最新（需上游发版）：" + string.Join("；", noUpdate));
                }
                if (unknown.Count > 0)
                {
                        notes.Add("另 " + unknown.Count + " 个 registry 查询失败：" + string.Join("；", unknown));
                }
                string skipNote = notes.Count > 0 ? "；" + string.Join("；", notes) : "";
                if (r.Value.ExitCode != 0)
                {
                        return "插件升级失败（exit " + r.Value.ExitCode + "，默认 registry 与 npmmirror 均失败）：" + tail + skipNote;
                }
                // 不信任 exit 0：读回实际安装版本，确认真的变了（pnpm 有时会“成功但没装”）。
                List<string> done = new();
                List<string> unchanged = new();
                foreach (string name in names)
                {
                        string before = report.Plugins.FirstOrDefault((DshPluginInfo x) => x.Name == name)?.Version ?? "";
                        string after = ReadInstalledPluginVersion(report.ProfileDir, name) ?? "";
                        if (after.Length > 0 && !string.Equals(after, before, StringComparison.Ordinal))
                        {
                                done.Add(name + " " + before + " → " + after);
                        }
                        else
                        {
                                unchanged.Add(name + (after.Length > 0 ? " 仍为 " + after : " 未安装"));
                        }
                }
                if (done.Count == 0)
                {
                        return "插件升级未生效（pnpm exit 0 但版本未变化）：" + string.Join("；", unchanged) + skipNote;
                }
                return "插件已升级: " + string.Join(", ", done)
                        + (unchanged.Count > 0 ? "；未变化：" + string.Join("；", unchanged) : "") + skipNote;
        }

        /// <summary>把 DSH 安装内存在的缺失 peer 以 junction 补进共享 node_modules，使插件目录可解析。</summary>
        private static (int Linked, int Failed) RepairPeerJunctions(DshCompatReport report, Action<string>? log)
        {
                string? profilesDir = Path.GetDirectoryName(report.ProfileDir);
                if (string.IsNullOrEmpty(profilesDir))
                {
                        return (0, 0);
                }
                string shared = Path.Combine(profilesDir, "node_modules");
                int linked = 0;
                int failed = 0;
                foreach (KeyValuePair<string, string> kv in report.PeerJunctionFixes)
                {
                        try
                        {
                                string linkPath = Path.Combine(shared, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                                if (Directory.Exists(linkPath) && File.Exists(Path.Combine(linkPath, "package.json")))
                                {
                                        continue; // 已可解析，无需处理
                                }
                                Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
                                FileSystemInfo? existing = GetExistingReparsePoint(linkPath);
                                if (existing != null)
                                {
                                        RemoveLink(existing.FullName);
                                }
                                else if (Directory.Exists(linkPath) && Directory.GetFileSystemEntries(linkPath).Length > 0)
                                {
                                        failed++;
                                        log?.Invoke("[兼容修复] peer 补齐跳过（目录非空且非链接）: " + kv.Key);
                                        continue;
                                }
                                if (CreateJunction(linkPath, kv.Value))
                                {
                                        linked++;
                                        log?.Invoke("[兼容修复] 补齐 peer 链接 " + kv.Key + " → " + kv.Value);
                                }
                                else
                                {
                                        failed++;
                                }
                        }
                        catch (Exception ex)
                        {
                                failed++;
                                log?.Invoke("[兼容修复] peer 补齐失败 " + kv.Key + ": " + ex.Message);
                        }
                }
                return (linked, failed);
        }

        private static FileSystemInfo? GetExistingReparsePoint(string path)
        {
                try
                {
                        FileSystemInfo fi = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
                        if (!fi.Exists && fi.Attributes == (FileAttributes)(-1))
                        {
                                return null;
                        }
                        // 只有真正的链接(junction/符号链接)才算 reparse point;
                        // 普通目录/文件返回 null, 让调用方"非空目录跳过"的保护能够生效,
                        // 避免 RemoveLink 误删真实目录。
                        if ((fi.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                                return null;
                        }
                        return fi;
                }
                catch
                {
                        return null;
                }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "RemoveDirectoryW")]
        private static extern bool RemoveDirectoryNative(string path);

        private static void RemoveLink(string path)
        {
                try
                {
                        Directory.Delete(path, false);
                        return;
                }
                catch
                {
                }
                try
                {
                        File.Delete(path);
                        return;
                }
                catch
                {
                }
                // 兜底: 直接调 RemoveDirectoryW 删除 reparse point(等价于 cmd 的 rmdir, 只删链接不动目标)。
                // 不走 cmd.exe——手工拼引号在 cmd 语义下不成立, 路径含 & 等元字符还会构成命令注入。
                try
                {
                        if (RemoveDirectoryNative(path))
                        {
                                return;
                        }
                }
                catch
                {
                }
        }

        private static bool CreateJunction(string linkPath, string target)
        {
                try
                {
                        string? parent = Path.GetDirectoryName(linkPath);
                        if (!string.IsNullOrEmpty(parent))
                        {
                                Directory.CreateDirectory(parent);
                        }
                        if (Directory.Exists(linkPath) || File.Exists(linkPath))
                        {
                                RemoveLink(linkPath);
                        }
                        (int ExitCode, string StdOut, string StdErr)? r = RunCapture("cmd.exe",
                                new[] { "/c", "mklink", "/J", linkPath, target }, parent, 30);
                        if (r.HasValue && r.Value.ExitCode != 0)
                        {
                                return false;
                        }
                        return File.Exists(Path.Combine(linkPath, "package.json")) || Directory.Exists(linkPath);
                }
                catch
                {
                        return false;
                }
        }

        // ============================== inject 服务 / bundle 补丁裸 id ==============================

        /// <summary>dsh.bundle.patch 声明是包内相对路径（常带 ./ 前缀），归一化成绝对路径——
        /// 修复队列/日志里的文件路径才不会出现「\pkg\./cordis.patch.yml」式混合分隔符。</summary>
        private static string NormalizePackagePath(string packageDir, string rel)
        {
                try
                {
                        return Path.GetFullPath(Path.Combine(packageDir, rel));
                }
                catch
                {
                        return Path.Combine(packageDir, rel);
                }
        }

        /// <summary>bundle 补丁文件里的行 id：insert 块插入的 id，与只覆盖已有行的顶层裸 id。</summary>
        public sealed class DshBundlePatchIds
        {
                public List<string> InsertIds = new();
                public List<string> BareIds = new();
                /// <summary>裸 id → 声明它的补丁文件（同名 id 多文件时首个声明者胜出）。
                /// 修复要精确到文件，不能只有包级聚合。</summary>
                public Dictionary<string, string> BareIdFile = new(StringComparer.Ordinal);
        }

        /// <summary>
        /// 从 --dump-config 输出解析每个 loader 行：(行 id, 紧随其后的模块名 name)。
        /// name 带缩进或不带都接受；行体内出现字面 disabled: true 的行视为未挂载，跳过。
        /// </summary>
        public static List<(string RowId, string ModuleName)> ParseDumpRows(string? stdout)
        {
                List<(string RowId, string ModuleName)> rows = new List<(string, string)>();
                string[] lines = (stdout ?? "").Replace("\r\n", "\n").Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                        Match m = Regex.Match(lines[i], @"^(\s*)-\s+id:\s*(?<id>.+?)\s*$");
                        if (!m.Success)
                        {
                                continue;
                        }
                        string id = m.Groups["id"].Value.Trim().Trim('\'', '"');
                        if (id.Length == 0)
                        {
                                continue;
                        }
                        int baseIndent = m.Groups[1].Value.Length;
                        string name = "";
                        bool disabled = false;
                        for (int j = i + 1; j < lines.Length && j <= i + 24; j++)
                        {
                                string line = lines[j];
                                if (line.Trim().Length == 0)
                                {
                                        break;
                                }
                                string trimmed = line.TrimStart();
                                int indent = line.Length - trimmed.Length;
                                if (trimmed.StartsWith("#", StringComparison.Ordinal))
                                {
                                        break;
                                }
                                if (indent <= baseIndent && trimmed.StartsWith("- ", StringComparison.Ordinal))
                                {
                                        break;
                                }
                                if (indent <= baseIndent + 2)
                                {
                                        if (Regex.IsMatch(trimmed, @"^disabled:\s*true\s*$"))
                                        {
                                                disabled = true;
                                                break;
                                        }
                                        Match nm = Regex.Match(trimmed, @"^name:\s*(?<v>.+?)\s*$");
                                        if (nm.Success && name.Length == 0)
                                        {
                                                name = nm.Groups["v"].Value.Trim().Trim('\'', '"');
                                        }
                                }
                        }
                        if (disabled || name.Length == 0)
                        {
                                continue;
                        }
                        rows.Add((id, name));
                }
                return rows;
        }

        /// <summary>
        /// 从插件入口 js 文本提取 inject 声明的服务名。支持单引号/双引号、跨行缩进
        /// 与 inject: [...] 形式；只认 inject 数组本身，不递归其它数组。
        /// </summary>
        public static List<string> ExtractInjectNames(string? jsText)
        {
                List<string> names = new List<string>();
                string text = jsText ?? "";
                foreach ((int start, int length) in FindInjectArraySpans(text))
                {
                        if (start < 0 || length <= 0 || start + length > text.Length)
                        {
                                continue;
                        }
                        string body = text.Substring(start, length);
                        foreach (Match m in Regex.Matches(body, "['\"](?<n>[A-Za-z_$][A-Za-z0-9_$.-]*)['\"]"))
                        {
                                string n = m.Groups["n"].Value;
                                if (n.Length > 0 && !names.Contains(n, StringComparer.Ordinal))
                                {
                                        names.Add(n);
                                }
                        }
                }
                return names;
        }

        /// <summary>定位文本里每个 inject 数组的括号内容区（左闭右开偏移）。</summary>
        private static List<(int Start, int Length)> FindInjectArraySpans(string text)
        {
                List<(int Start, int Length)> spans = new List<(int, int)>();
                if (text.Length == 0)
                {
                        return spans;
                }
                foreach (Match m in Regex.Matches(text, @"(?<![\w$.])inject\s*[:=]\s*\["))
                {
                        int open = m.Index + m.Length - 1;
                        int depth = 0;
                        for (int k = open; k < text.Length && k - open < 20000; k++)
                        {
                                if (text[k] == '[')
                                {
                                        depth++;
                                }
                                else if (text[k] == ']')
                                {
                                        depth--;
                                        if (depth == 0)
                                        {
                                                spans.Add((open + 1, k - open - 1));
                                                break;
                                        }
                                }
                        }
                }
                return spans;
        }

        /// <summary>
        /// 从入口文本的 inject 数组里删除（或改名）一个服务名，返回新文本。
        /// 只改 inject 数组内的字符串字面量，绝不碰 ctx.logger 这类运行时引用。
        /// </summary>
        public static string RemoveFromInjectService(string text, string service, string replacement, out int count)
        {
                count = 0;
                if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(service))
                {
                        return text;
                }
                List<(int Start, int Length)> spans = FindInjectArraySpans(text);
                for (int i = spans.Count - 1; i >= 0; i--)
                {
                        int start = spans[i].Start;
                        int length = spans[i].Length;
                        if (start < 0 || length < 0 || start + length > text.Length)
                        {
                                continue;
                        }
                        string body = text.Substring(start, length);
                        string dq = "\"" + service + "\"";
                        string sq = "'" + service + "'";
                        int at = body.IndexOf(dq, StringComparison.Ordinal);
                        int len = dq.Length;
                        if (at < 0)
                        {
                                at = body.IndexOf(sq, StringComparison.Ordinal);
                                len = sq.Length;
                        }
                        if (at < 0)
                        {
                                continue;
                        }
                        string quote = body[at] == '\'' ? "'" : "\"";
                        string newBody;
                        if (replacement.Length > 0)
                        {
                                newBody = body.Substring(0, at) + quote + replacement + quote + body.Substring(at + len);
                        }
                        else
                        {
                                newBody = CleanupInjectArray(body.Remove(at, len));
                        }
                        text = text.Substring(0, start) + newBody + text.Substring(start + length);
                        count++;
                }
                return text;
        }

        /// <summary>删掉一个数组元素后收拾多余逗号（保留尾逗号之外的空格与换行）。</summary>
        private static string CleanupInjectArray(string body)
        {
                string prev;
                do
                {
                        prev = body;
                        body = Regex.Replace(body, @",\s*,", ",");
                        body = Regex.Replace(body, @"^\s*,", "");
                        body = Regex.Replace(body, @",\s*$", "");
                }
                while (!string.Equals(body, prev, StringComparison.Ordinal));
                return body;
        }

        /// <summary>
        /// 把 loader 行的模块名（包名，或 包名/子路径）解析成真正会执行的入口 js 文件：
        /// 按 package.json exports（含条件对象）→ module → main → 约定 index.js 逐级回退。
        /// </summary>
        public static string? ResolveModuleEntryFile(string moduleName, string dshDir, string profileDir)
        {
                string name = (moduleName ?? "").Trim();
                if (name.Length == 0)
                {
                        return null;
                }
                string pkgName = name;
                string subPath = "";
                int slash = name.IndexOf('/');
                if (name.StartsWith("@", StringComparison.Ordinal))
                {
                        int second = slash >= 0 ? name.IndexOf('/', slash + 1) : -1;
                        if (second > 0)
                        {
                                pkgName = name.Substring(0, second);
                                subPath = name.Substring(second + 1);
                        }
                }
                else if (slash > 0)
                {
                        pkgName = name.Substring(0, slash);
                        subPath = name.Substring(slash + 1);
                }
                string? dir = ResolveInstalledPackageDir(pkgName, profileDir, dshDir)
                        ?? FindPackageDir(pkgName, dshDir, profileDir);
                if (dir == null || !Directory.Exists(dir))
                {
                        return null;
                }
                try
                {
                        JsonNode? manifest = TryReadManifest(Path.Combine(dir, "package.json"));
                        if (manifest != null)
                        {
                                string key = subPath.Length == 0 ? "." : "./" + subPath;
                                string? rel = null;
                                if (manifest["exports"] is JsonObject exports
                                        && exports.TryGetPropertyValue(key, out JsonNode? entry))
                                {
                                        rel = ExportTargetPath(entry);
                                }
                                if (rel == null && subPath.Length == 0)
                                {
                                        rel = ExportTargetPath(manifest["exports"])
                                                ?? ExportTargetPath(manifest["module"])
                                                ?? ExportTargetPath(manifest["main"]);
                                }
                                if (rel != null)
                                {
                                        string? file = ResolveRelativeFile(dir, rel);
                                        if (file != null)
                                        {
                                                return file;
                                        }
                                }
                        }
                }
                catch
                {
                }
                return ResolveRelativeFile(dir, subPath.Length == 0 ? "index.js" : subPath);
        }

        /// <summary>从 exports 目标值（字符串，或 default/import/require 条件对象）取默认入口路径。</summary>
        private static string? ExportTargetPath(JsonNode? node)
        {
                for (int depth = 0; node != null && depth < 5; depth++)
                {
                        if (node is JsonValue value)
                        {
                                try
                                {
                                        string s = value.GetValue<string>();
                                        return string.IsNullOrWhiteSpace(s) ? null : s;
                                }
                                catch
                                {
                                        return null;
                                }
                        }
                        if (node is not JsonObject obj)
                        {
                                return null;
                        }
                        JsonNode? next = null;
                        foreach (string key in new[] { "default", "import", "module", "require", "node" })
                        {
                                if (obj.TryGetPropertyValue(key, out JsonNode? candidate) && candidate != null)
                                {
                                        next = candidate;
                                        break;
                                }
                        }
                        node = next;
                }
                return null;
        }

        /// <summary>把包内相对路径解析成存在的文件（补 .js/.mjs/.cjs 扩展名与 index 回退）。</summary>
        private static string? ResolveRelativeFile(string dir, string rel)
        {
                if (string.IsNullOrWhiteSpace(rel))
                {
                        return null;
                }
                try
                {
                        string path = Path.GetFullPath(Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar)));
                        if (File.Exists(path))
                        {
                                return path;
                        }
                        foreach (string ext in new[] { ".js", ".mjs", ".cjs" })
                        {
                                if (File.Exists(path + ext))
                                {
                                        return path + ext;
                                }
                        }
                        foreach (string index in new[] { "index.js", "index.mjs", "index.cjs" })
                        {
                                string candidate = Path.Combine(path, index);
                                if (File.Exists(candidate))
                                {
                                        return candidate;
                                }
                        }
                }
                catch
                {
                }
                return null;
        }

        /// <summary>pnpm fetch 超时常量：大包（含原生二进制）常被 pnpm 默认 per-request 超时中断（dsh-market 日志 2026-09-29 实证）。
        /// 注意必须用 kebab-case --fetch-timeout：pnpm 11 下 --config.fetchTimeout 会被解析成带换行的字符串，
        /// 真正触发下载时抛 "delay argument must be number"，导致所有 pnpm add 必然失败（2026-10-19 实测）。</summary>
        public const string PnpmFetchTimeoutArg = "--fetch-timeout=600000";

        /// <summary>
        /// 分析 dsh-market 的 log.ndjson 文本：只看 nowUtc 往前 window 内的记录，归类可疑项
        /// （错误、更新回滚、反复停用失败、fetch 超时重试、被会话阻塞的操作）。
        /// </summary>
        public static List<DshMarketLogFinding> AnalyzeMarketLog(string text, DateTime nowUtc, TimeSpan window)
        {
                List<DshMarketLogFinding> findings = new();
                if (string.IsNullOrWhiteSpace(text))
                {
                        return findings;
                }
                DateTime cutoff = nowUtc - window;
                int errors = 0;
                string lastErrorAt = "";
                string lastErrorEvent = "";
                string lastErrorDetail = "";
                int rollbacks = 0;
                string lastRollbackAt = "";
                string lastRollbackDetail = "";
                int fetchRetries = 0;
                string lastFetchAt = "";
                int blocked = 0;
                string lastBlockedAt = "";
                Dictionary<string, (int Count, string LastAt)> toggles = new(StringComparer.Ordinal);
                foreach (string raw in text.Split('\n'))
                {
                        string line = raw.Trim();
                        if (line.Length == 0)
                        {
                                continue;
                        }
                        JsonNode? node;
                        try
                        {
                                node = JsonNode.Parse(line);
                        }
                        catch
                        {
                                continue; // 坏行忽略
                        }
                        if (node is not JsonObject o)
                        {
                                continue;
                        }
                        string at = o["at"]?.ToString() ?? "";
                        DateTime atUtc;
                        if (!DateTime.TryParse(at, CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out atUtc))
                        {
                                continue;
                        }
                        if (atUtc < cutoff)
                        {
                                continue;
                        }
                        string level = o["level"]?.ToString() ?? "";
                        string ev = o["event"]?.ToString() ?? "";
                        string detail = o["detail"]?.ToString() ?? "";
                        if (string.Equals(level, "error", StringComparison.Ordinal))
                        {
                                errors++;
                                lastErrorAt = at;
                                lastErrorEvent = ev;
                                lastErrorDetail = detail;
                        }
                        else if (string.Equals(ev, "update-rollback", StringComparison.Ordinal))
                        {
                                rollbacks++;
                                lastRollbackAt = at;
                                lastRollbackDetail = detail;
                        }
                        else if (detail.Contains("fetchTimeout", StringComparison.OrdinalIgnoreCase)
                                || detail.Contains("fetch timeout", StringComparison.OrdinalIgnoreCase)
                                || detail.Contains("fetch-timeout", StringComparison.OrdinalIgnoreCase))
                        {
                                fetchRetries++;
                                lastFetchAt = at;
                        }
                        else if (ev.EndsWith("-blocked", StringComparison.Ordinal))
                        {
                                blocked++;
                                lastBlockedAt = at;
                        }
                        else if (string.Equals(ev, "toggle", StringComparison.Ordinal) && detail.Contains("-> off", StringComparison.Ordinal))
                        {
                                if (toggles.TryGetValue(detail, out (int Count, string LastAt) cur))
                                {
                                        toggles[detail] = (cur.Count + 1, at);
                                }
                                else
                                {
                                        toggles[detail] = (1, at);
                                }
                        }
                }
                if (errors > 0)
                {
                        findings.Add(new DshMarketLogFinding
                        {
                                Kind = "error",
                                Title = "市场日志有 " + errors + " 条错误记录",
                                Detail = lastErrorEvent + ": " + Tail(lastErrorDetail, 300) + "（最近 " + lastErrorAt + "）",
                                Count = errors,
                                LastAt = lastErrorAt
                        });
                }
                if (rollbacks > 0)
                {
                        findings.Add(new DshMarketLogFinding
                        {
                                Kind = "rollback",
                                Title = "市场更新失败并已回滚 " + rollbacks + " 次",
                                Detail = Tail(lastRollbackDetail, 300) + "（最近 " + lastRollbackAt + "）",
                                Count = rollbacks,
                                LastAt = lastRollbackAt
                        });
                }
                foreach (KeyValuePair<string, (int Count, string LastAt)> kv in toggles
                        .Where((KeyValuePair<string, (int Count, string LastAt)> k) => k.Value.Count >= 5)
                        .OrderByDescending((KeyValuePair<string, (int Count, string LastAt)> k) => k.Value.Count))
                {
                        findings.Add(new DshMarketLogFinding
                        {
                                Kind = "toggle-loop",
                                Title = "插件停用反复失败 " + kv.Value.Count + " 次",
                                Detail = kv.Key + "（最近 " + kv.Value.LastAt + "；fiber 未退出，重启 DSH 后再试）",
                                Count = kv.Value.Count,
                                LastAt = kv.Value.LastAt
                        });
                }
                if (fetchRetries > 0)
                {
                        findings.Add(new DshMarketLogFinding
                        {
                                Kind = "fetch-timeout",
                                Title = "pnpm 下载曾因 fetch 超时中断 " + fetchRetries + " 次",
                                Detail = "启动器执行 pnpm add 时会附带 " + PnpmFetchTimeoutArg + "（最近 " + lastFetchAt + "）",
                                Count = fetchRetries,
                                LastAt = lastFetchAt
                        });
                }
                if (blocked > 0)
                {
                        findings.Add(new DshMarketLogFinding
                        {
                                Kind = "blocked",
                                Title = "有 " + blocked + " 次操作因 agent 运行被拒绝",
                                Detail = "属会话安全保护（最近 " + lastBlockedAt + "）；如需更新/卸载请先结束运行中的 agent",
                                Count = blocked,
                                LastAt = lastBlockedAt
                        });
                }
                return findings;
        }

        /// <summary>dsh-market 日志检查：把历史更新失败/回滚/反复停用失败带进兼容报告（近 30 天）。</summary>
        public static void AuditMarketLog(DshCompatReport r, Action<string>? log)
        {
                string path = Path.Combine(r.ProfileDir, ".dsh-market", "log.ndjson");
                if (!File.Exists(path))
                {
                        log?.Invoke("[兼容] 市场日志: 未找到 " + path);
                        return;
                }
                string text;
                try
                {
                        FileInfo fi = new FileInfo(path);
                        if (fi.Length > 32000000)
                        {
                                log?.Invoke("[兼容] 市场日志: 文件过大，跳过（" + fi.Length + " 字节）");
                                return;
                        }
                        text = File.ReadAllText(path, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                        log?.Invoke("[兼容] 市场日志: 读取失败 —— " + ex.Message);
                        return;
                }
                List<DshMarketLogFinding> findings = AnalyzeMarketLog(text, DateTime.UtcNow, TimeSpan.FromDays(30));
                foreach (DshMarketLogFinding f in findings)
                {
                        r.Add(DshCompatLevel.Warning, "市场日志", f.Title, f.Detail, false, "");
                }
                log?.Invoke("[兼容] 市场日志: 可疑记录 " + findings.Count + " 项（近 30 天）");
        }

        /// <summary>
        /// 升级前预检：读市场 discovery 兼容缓存（.dsh-market/discovery-compatibility-v1.json），
        /// 对被装插件预测“升到缓存里的最新版会不会被门禁拒绝 / 带入已删除依赖”，避免升完才回滚。
        /// </summary>
        /// <summary>
        /// 直接查询 npm registry 的最新版与 peer/engines 门禁，避免市场 discovery 缓存过期
        /// 导致“明明有兼容新版却判定已是最新/升级无法解决”。查询失败返回 null（由调用方回退缓存）。
        /// </summary>
        /// <summary>并行预热 registry 查询缓存（并发上限 6，总窗口 120s）：结果进 RegistryCache，
        /// 后续逐插件查询全部落在缓存上。单插件查询失败静默——汇总循环里的串行查询会自己兜底。</summary>
        private static void PrefetchRegistry(string[] names, string profileDir, Action<string>? log)
        {
                if (names.Length == 0)
                {
                        return;
                }
                int cold = 0;
                lock (RegistryCacheLock)
                {
                        foreach (string n in names)
                        {
                                if (!RegistryCache.TryGetValue(n, out var hit)
                                        || DateTime.UtcNow - hit.At >= (hit.Info == null ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(10)))
                                {
                                        cold++;
                                }
                        }
                }
                if (cold == 0)
                {
                        return;
                }
                log?.Invoke("[兼容] registry 预热: " + cold + "/" + names.Length + " 个插件并行查询 ...");
                using SemaphoreSlim gate = new SemaphoreSlim(6, 6);
                List<Task> tasks = new List<Task>();
                foreach (string n in names)
                {
                        tasks.Add(Task.Run(delegate
                        {
                                gate.Wait();
                                try
                                {
                                        QueryRegistryPackage(n, profileDir, 25);
                                }
                                catch
                                {
                                }
                                finally
                                {
                                        gate.Release();
                                }
                        }));
                }
                try
                {
                        Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(120));
                }
                catch
                {
                }
        }

        public static RegistryPackageInfo? QueryRegistryPackage(string name, string profileDir, int timeoutSec = 30, bool force = false)
        {
                string key = name.Trim();
                if (key.Length == 0)
                {
                        return null;
                }
                lock (RegistryCacheLock)
                {
                        if (!force && RegistryCache.TryGetValue(key, out var hit))
                        {
                                TimeSpan ttl = hit.Info == null ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(10);
                                if (DateTime.UtcNow - hit.At < ttl)
                                {
                                        return hit.Info;
                                }
                        }
                }
                if (Toolchain.ResolvePnpmExe() == null)
                {
                        return null;
                }
                string workDir = Directory.Exists(profileDir) ? profileDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                // 优先 npm view：它支持 --fetch-timeout/--fetch-retries，断网时能快速失败而不是卡 60s；
                // 没有 npm 时再退回 pnpm view。
                (int ExitCode, string StdOut, string StdErr)? r = RunCapture("cmd.exe",
                        new[] { "/c", "npm", "view", key, "version", "peerDependencies", "engines", "--json",
                                "--fetch-timeout=20000", "--fetch-retries=0" }, workDir, timeoutSec);
                if (r == null || r.Value.ExitCode != 0 || string.IsNullOrWhiteSpace(r.Value.StdOut))
                {
                        r = RunCapture("cmd.exe",
                                new[] { "/c", "pnpm", "view", key, "version", "peerDependencies", "engines", "--json" }, workDir, timeoutSec);
                }
                if (r == null || r.Value.ExitCode != 0 || string.IsNullOrWhiteSpace(r.Value.StdOut))
                {
                        // 默认 registry 被墙/超时时，用国内镜像再查一次（只读操作，不改本机配置）。
                        r = RunCapture("cmd.exe",
                                new[] { "/c", "npm", "view", key, "version", "peerDependencies", "engines", "--json",
                                        "--fetch-timeout=20000", "--fetch-retries=0",
                                        "--registry=https://registry.npmmirror.com" }, workDir, timeoutSec);
                }
                RegistryPackageInfo? info = null;
                if (r != null && r.Value.ExitCode == 0 && !string.IsNullOrWhiteSpace(r.Value.StdOut))
                {
                        info = ParseRegistryPackage(key, r.Value.StdOut);
                }
                lock (RegistryCacheLock)
                {
                        RegistryCache[key] = (DateTime.UtcNow, info);
                }
                return info;
        }

        private static RegistryPackageInfo? ParseRegistryPackage(string name, string json)
        {
                try
                {
                        string text = json.Trim();
                        JsonNode? root = JsonNode.Parse(text);
                        if (root is JsonArray arr && arr.Count > 0)
                        {
                                root = arr[arr.Count - 1];
                        }
                        if (root is not JsonObject obj)
                        {
                                return null;
                        }
                        string version = obj["version"]?.ToString() ?? "";
                        if (version.Length == 0)
                        {
                                return null;
                        }
                        RegistryPackageInfo info = new() { Name = name, Version = version };
                        if (obj["peerDependencies"] is JsonObject peers)
                        {
                                foreach (KeyValuePair<string, JsonNode?> kv in peers)
                                {
                                        string val = kv.Value?.ToString() ?? "";
                                        if (val.Length > 0)
                                        {
                                                info.PeerDependencies[kv.Key] = val;
                                        }
                                }
                        }
                        if (info.PeerDependencies.TryGetValue("@deepseek-ai/dsh", out string? v))
                        {
                                info.GateName = "peer @deepseek-ai/dsh";
                                info.GateRange = v;
                        }
                        else if (obj["engines"] is JsonObject engines && engines["dsh"] is JsonNode dshGate)
                        {
                                info.GateName = "engines.dsh";
                                info.GateRange = dshGate.ToString();
                        }
                        return info;
                }
                catch
                {
                        return null;
                }
        }

        /// <summary>市场 discovery 缓存里该插件的最新版本号；缓存无此条目返回 null。</summary>
        public static string? LatestCachedVersion(string name, string profileDir)
        {
                JsonObject? entries = ReadDiscoveryEntries(profileDir);
                if (entries?[name] is not JsonObject entry || entry["facts"] is not JsonObject facts)
                {
                        return null;
                }
                string v = facts["version"]?.ToString() ?? "";
                return v.Length > 0 ? v : null;
        }

        private static string DiscoveryCachePath(string profileDir)
        {
                return Path.Combine(profileDir, ".dsh-market", "discovery-compatibility-v1.json");
        }

        /// <summary>读市场 discovery 缓存的 entries；文件不存在/过大/结构不认识返回 null。</summary>
        private static JsonObject? ReadDiscoveryEntries(string profileDir)
        {
                string path = DiscoveryCachePath(profileDir);
                if (!File.Exists(path))
                {
                        return null;
                }
                try
                {
                        FileInfo fi = new FileInfo(path);
                        if (fi.Length > 64000000)
                        {
                                return null;
                        }
                        JsonNode? root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
                        return root?["entries"] as JsonObject;
                }
                catch
                {
                        return null;
                }
        }

        /// <summary>对单条缓存 facts 求值；返回 null 表示无更新（已是最新/版本未知）。</summary>
        private static DshUpdatePreview? EvaluateCandidate(string name, string installedVersion, JsonObject facts,
                string dshDir, string profileDir, string dshVersion)
        {
                string latest = facts["version"]?.ToString() ?? "";
                if (latest.Length == 0 || string.Equals(latest, installedVersion, StringComparison.Ordinal))
                {
                        return null;
                }
                DshUpdatePreview preview = new()
                {
                        PluginName = name,
                        InstalledVersion = installedVersion,
                        LatestVersion = latest,
                        GateName = "engines.dsh"
                };
                string range = facts["enginesDsh"]?.ToString() ?? "";
                if (range.Length == 0 && facts["peerDependencies"] is JsonObject peerOfDsh)
                {
                        range = peerOfDsh["@deepseek-ai/dsh"]?.ToString() ?? "";
                        preview.GateName = "peer @deepseek-ai/dsh";
                }
                preview.GateRange = range;
                preview.GateBlocked = range.Length > 0 && !SemverUtil.Satisfies(dshVersion, range);
                if (facts["peerDependencies"] is JsonObject pdLatest)
                {
                        foreach (KeyValuePair<string, JsonNode?> kv in pdLatest)
                        {
                                if (kv.Key.StartsWith("@deepseek-ai/", StringComparison.Ordinal)
                                        && IsDshPackageDead(kv.Key, dshDir, profileDir))
                                {
                                        preview.DeadPeers.Add(kv.Key);
                                }
                        }
                }
                return preview;
        }

        /// <summary>
        /// 单个插件的升级预检（供"升级"按钮在动手前拦截）。
        /// 缓存里没有该插件、或已是最新时返回 null。
        /// </summary>
        public static DshUpdatePreview? PreviewPluginUpdate(string name, string installedVersion, string dshDir,
                string profileDir, string dshVersion)
        {
                // 先查 registry：市场 discovery 缓存可能过期（dsh-pua 0.3.28 vs registry 1.0.1 实测）。
                RegistryPackageInfo? reg = QueryRegistryPackage(name, profileDir, 20);
                if (reg != null)
                {
                        if (installedVersion.Length > 0 && SemverUtil.CompareVersions(reg.Version, installedVersion) <= 0)
                        {
                                return null;
                        }
                        DshUpdatePreview live = new DshUpdatePreview
                        {
                                PluginName = name,
                                InstalledVersion = installedVersion,
                                LatestVersion = reg.Version,
                                GateName = reg.GateName,
                                GateRange = reg.GateRange
                        };
                        (bool evalBlocked, string evalName, string evalRange) = reg.EvaluateGate(dshVersion);
                        live.GateBlocked = evalBlocked;
                        live.GateName = evalName;
                        live.GateRange = evalRange;
                        foreach (KeyValuePair<string, string> kv in reg.PeerDependencies)
                        {
                                if (kv.Key.StartsWith("@deepseek-ai/", StringComparison.Ordinal)
                                        && IsDshPackageDead(kv.Key, dshDir, profileDir))
                                {
                                        live.DeadPeers.Add(kv.Key);
                                }
                        }
                        return live;
                }
                JsonObject? entries = ReadDiscoveryEntries(profileDir);
                if (entries?[name] is not JsonObject entry || entry["facts"] is not JsonObject facts)
                {
                        return null;
                }
                return EvaluateCandidate(name, installedVersion, facts, dshDir, profileDir, dshVersion);
        }

        /// <summary>
        /// 升级前预检：读市场 discovery 兼容缓存（.dsh-market/discovery-compatibility-v1.json），
        /// 对被装插件预测“升到缓存里的最新版会不会被门禁拒绝 / 带入已删除依赖”，避免升完才回滚。
        /// </summary>
        public static void AuditUpdatePreview(DshCompatReport r, Action<string>? log)
        {
                if (!File.Exists(DiscoveryCachePath(r.ProfileDir)))
                {
                        log?.Invoke("[兼容] 升级预检: 未找到 " + DiscoveryCachePath(r.ProfileDir));
                        return;
                }
                JsonObject? entries = ReadDiscoveryEntries(r.ProfileDir);
                if (entries == null)
                {
                        log?.Invoke("[兼容] 升级预检: 缓存不可读或结构不认识");
                        return;
                }
                int inCache = 0;
                int updates = 0;
                int blocked = 0;
                int deadPeers = 0;
                foreach (DshPluginInfo info in r.Plugins.Where((DshPluginInfo x) => x.Installed))
                {
                        if (entries[info.Name] is not JsonObject entry || entry["facts"] is not JsonObject facts)
                        {
                                continue;
                        }
                        inCache++;
                        DshUpdatePreview? preview = EvaluateCandidate(info.Name, info.Version, facts, r.DshDir, r.ProfileDir, r.DshVersion);
                        if (preview == null)
                        {
                                continue;
                        }
                        updates++;
                        if (preview.GateBlocked)
                        {
                                blocked++;
                                r.Add(DshCompatLevel.Warning, "升级预检", "最新版会被门禁拒绝: " + info.Name,
                                        "已装 " + info.Version + " → 最新 " + preview.LatestVersion + "，其 " + preview.GateName + " 为 "
                                        + preview.GateRange + "，当前 DSH " + r.DshVersion + " 不满足；直接更新很可能 exit=1 并回滚",
                                        false, "");
                        }
                        if (preview.DeadPeers.Count > 0)
                        {
                                deadPeers++;
                                r.Add(DshCompatLevel.Warning, "升级预检", "最新版仍声明已删除依赖: " + info.Name,
                                        "最新 " + preview.LatestVersion + " 的 peerDependencies 含已被 DSH 上游删除的 "
                                        + string.Join(", ", preview.DeadPeers)
                                        + "；升级不会解决该问题（升级后可由死依赖清理移除声明）",
                                        false, "");
                        }
                }
                if (updates > 0)
                {
                        r.Add(DshCompatLevel.Info, "升级预检", "待更新插件 " + updates + " 个（预判被拒 " + blocked + "）",
                                "缓存内已装插件 " + inCache + " 个；预检只覆盖市场 discovery 缓存收录的包", false, "");
                }
                log?.Invoke("[兼容] 升级预检: 缓存内已装 " + inCache + " 个，待更新 " + updates
                        + " 个，预判被拒 " + blocked + " 个，带入死依赖 " + deadPeers + " 个");
        }

        /// <summary>已知“永不解析”的服务名分类：是否命中、原因、替代服务（空=只能删除）。</summary>
        private static bool TryResolveDeadService(string service, string dshVersion, out string reason, out string replacement)
        {
                reason = "";
                replacement = "";
                if (string.Equals(service, "logger", StringComparison.Ordinal))
                {
                        reason = "cordis 4 里 ctx.logger 是上下文普通属性、不是可注入服务（ctx.get('logger') 为 undefined）";
                        return true;
                }
                if (string.Equals(service, "webRuntime", StringComparison.Ordinal)
                        && SemverUtil.Satisfies(dshVersion, ">=0.2.1-alpha.1"))
                {
                        reason = "DSH " + dshVersion + " 起 Web profile 不再提供 webRuntime，改由 web-startup 行提供 webStartup";
                        replacement = "webStartup";
                        return true;
                }
                if (string.Equals(service, "invariants", StringComparison.Ordinal)
                        && SemverUtil.Satisfies(dshVersion, ">=0.2.0-rc.2"))
                {
                        reason = "@deepseek-ai/dsh-invariants 与 invariants 服务自 DSH 0.2.0-rc.2 起已整包删除";
                        return true;
                }
                return false;
        }

        /// <summary>匹配 ctx.<服务> 的运行时代码写法：ctx.svc / ctx?.svc / ctx['svc'] / ctx.get('svc')。</summary>
        private static Regex CtxServiceAccessRegex(string service)
        {
                string esc = Regex.Escape(service);
                string quotes = new string(new[] { (char)39, (char)34 }); // ' 与 "
                return new Regex(
                        "\\bctx\\??\\.(" + esc + ")\\b"
                        + "|\\bctx\\??\\[\\s*(?<q>[" + quotes + "])(" + esc + ")\\k<q>\\s*\\]"
                        + "|\\bctx\\??\\.get\\(\\s*(?<q>[" + quotes + "])(" + esc + ")\\k<q>\\s*\\)",
                        RegexOptions.Compiled);
        }

        /// <summary>
        /// 轻量 JS 词法状态机: 判定 pos 处是否处于"代码"上下文(非字符串/模板/注释/正则)。
        /// 正则字面量用经典启发识别: '/' 出现在"表达式开始位置"(前一个非空白字符属于
        /// ( , = : [ ! &amp; | ? { } ; + - * % ~ ^ &lt; &gt; 或行首)时视为正则开头, 其余按除法。
        /// 除法前的 ) 标识符 数字 ] 都会正确落回除法; 启发仍可能个别误判, 但误判只会把
        /// 正则里的字符当字符串边界——此前正则里的引号会把整段后续代码误标成字符串。
        /// </summary>
        private static bool IsInCodeAtContext(string text, int pos)
        {
                static bool RegexAllowedAfter(char prev)
                {
                        return prev == '\0'
                                || prev == '(' || prev == ',' || prev == '=' || prev == ':' || prev == '['
                                || prev == '!' || prev == '&' || prev == '|' || prev == '?' || prev == '{'
                                || prev == '}' || prev == ';' || prev == '+' || prev == '-' || prev == '*'
                                || prev == '%' || prev == '~' || prev == '^' || prev == '<' || prev == '>';
                }
                bool sq = false, dq = false, bt = false, lineC = false, blockC = false, rx = false, rxClass = false;
                char prev = '\0'; // 代码上下文里最近一个非空白字符
                for (int i = 0; i < pos; i++)
                {
                        char c = text[i];
                        char n = i + 1 < text.Length ? text[i + 1] : '\0';
                        if (lineC) { if (c == '\n') lineC = false; continue; }
                        if (blockC) { if (c == '*' && n == '/') { blockC = false; i++; } continue; }
                        if (rx)
                        {
                                if (c == '\\') { i++; continue; }
                                if (rxClass) { if (c == ']') rxClass = false; continue; }
                                if (c == '[') { rxClass = true; continue; }
                                if (c == '/') { rx = false; continue; }
                                continue;
                        }
                        if (sq) { if (c == '\\') { i++; continue; } if (c == '\'') sq = false; continue; }
                        if (dq) { if (c == '\\') { i++; continue; } if (c == '"') dq = false; continue; }
                        if (bt) { if (c == '\\') { i++; continue; } if (c == '`') bt = false; continue; }
                        if (c == '/' && n == '/') { lineC = true; i++; continue; }
                        if (c == '/' && n == '*') { blockC = true; i++; continue; }
                        if (c == '/' && RegexAllowedAfter(prev)) { rx = true; continue; }
                        if (c == '\'') sq = true;
                        else if (c == '"') dq = true;
                        else if (c == '`') bt = true;
                        if (!char.IsWhiteSpace(c))
                        {
                                prev = c;
                        }
                }
                return !lineC && !blockC && !sq && !dq && !bt && !rx;
            }

        /// <summary>入口文件运行时代码里是否直接访问了 ctx.&lt;服务&gt;(只认代码上下文的命中)。</summary>
        public static bool HasCtxServiceAccess(string text, string service)
        {
                if (text.Length == 0 || service.Length == 0)
                {
                        return false;
                }
                foreach (Match m in CtxServiceAccessRegex(service).Matches(text))
                {
                        if (IsInCodeAtContext(text, m.Index))
                        {
                                return true;
                        }
                }
                return false;
        }

        /// <summary>把入口文件里对 ctx.&lt;旧服务&gt; 的访问改写为 ctx.&lt;新服务&gt;，输出命中次数。</summary>
        public static string RenameCtxServiceAccess(string text, string service, string replacement, out int count)
        {
                count = 0;
                if (text.Length == 0 || service.Length == 0 || replacement.Length == 0)
                {
                        return text;
                }
                int n = 0;
                string result = CtxServiceAccessRegex(service).Replace(text, (Match m) =>
                {
                        // 字符串/注释里的同名片段不是运行时访问, 改了就是误修
                        if (!IsInCodeAtContext(text, m.Index))
                        {
                                return m.Value;
                        }
                        n++;
                        return m.Value.Replace(service, replacement);
                });
                count = n;
                return result;
        }

        /// <summary>
        /// 逐行检查合成树里的 loader 行：入口文件 inject 里若声明了当前 DSH 永不解析的服务名，
        /// 该行会永久 pending（apply 从不执行）。logger 任何 cordis 4 版本都错；
        /// webRuntime 自 0.2.1-alpha.1 被 webStartup 取代；invariants 自 0.2.0-rc.2 整包删除。
        /// </summary>
        private static void AuditInject(DshCompatReport r, DumpData dump, Action<string>? log)
        {
                if (!dump.Ran || dump.Rows.Count == 0)
                {
                        log?.Invoke("[兼容] inject 检查: 跳过（无 --dump-config 行）");
                        return;
                }
                int resolved = 0;
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                foreach ((string rowId, string moduleName) in dump.Rows)
                {
                        string? entry = ResolveModuleEntryFile(moduleName, r.DshDir, r.ProfileDir);
                        if (entry == null)
                        {
                                continue;
                        }
                        resolved++;
                        string text;
                        try
                        {
                                FileInfo fi = new FileInfo(entry);
                                if (!fi.Exists || fi.Length > 8000000)
                                {
                                        continue;
                                }
                                text = File.ReadAllText(entry, Encoding.UTF8);
                        }
                        catch
                        {
                                continue;
                        }
                        foreach (string service in ExtractInjectNames(text))
                        {
                                if (!TryResolveDeadService(service, r.DshVersion, out string reason, out string replacement))
                                {
                                        continue;
                                }
                                string key = entry.ToLowerInvariant() + "|" + service;
                                if (!seen.Add(key))
                                {
                                        continue;
                                }
                                r.InjectFixes.Add(new DshInjectFix
                                {
                                        File = entry,
                                        Service = service,
                                        Replacement = replacement,
                                        RowId = rowId,
                                        Module = moduleName
                                });
                                string fixHint = replacement.Length > 0
                                        ? "把入口 inject 里的 " + service + " 改名为 " + replacement + "（改前自动备份 .bak-compat-*）"
                                        : "从入口 inject 里删除 " + service + "（改前自动备份 .bak-compat-*）";
                                r.Add(DshCompatLevel.Error, "插件", "插件行 inject 永不解析: " + rowId + " → " + service,
                                        "行 id " + rowId + "（模块 " + moduleName + "）的入口 " + entry
                                        + " 把 " + service + " 列在 inject 中：" + reason
                                        + "，该行会一直 pending、插件永不生效（--dump-config 不报错）", true, fixHint);
                        }
                        // inject 之外：运行时代码直接访问 ctx.<已删除服务>。inject 改名修不到这里，
                        // 市场把插件更新回 registry 版本后尤其容易残留（better-sidebar 0.26.0 实例）。
                        foreach (string candidate in new[] { "webRuntime", "invariants" })
                        {
                                if (!TryResolveDeadService(candidate, r.DshVersion, out string ctxReason, out string ctxReplacement))
                                {
                                        continue;
                                }
                                if (!HasCtxServiceAccess(text, candidate))
                                {
                                        continue;
                                }
                                string ctxKey = entry.ToLowerInvariant() + "|" + candidate;
                                if (!seen.Add(ctxKey))
                                {
                                        continue;
                                }
                                r.InjectFixes.Add(new DshInjectFix
                                {
                                        File = entry,
                                        Service = candidate,
                                        Replacement = ctxReplacement,
                                        RowId = rowId,
                                        Module = moduleName,
                                        RuntimeAccess = true
                                });
                                bool ctxFixable = ctxReplacement.Length > 0;
                                string ctxHint = ctxFixable
                                        ? "把入口文件里对 ctx." + candidate + " 的访问改名为 ctx." + ctxReplacement + "（改前自动备份 .bak-compat-*）"
                                        : "入口运行时代码仍在访问已删除的服务 ctx." + candidate + "，无替代服务，需人工处理";
                                r.Add(DshCompatLevel.Error, "插件", "入口访问已删除的服务: " + rowId + " → ctx." + candidate,
                                        "行 id " + rowId + "（模块 " + moduleName + "）的入口 " + entry + " 在运行时代码里访问 ctx." + candidate + "：" + ctxReason
                                        + (ctxFixable ? "；inject 声明即使已经改对，这里仍会抛 TypeError" : "；该访问必然失败"),
                                        ctxFixable, ctxHint);
                        }
                }
                log?.Invoke("[兼容] inject 检查: dump 行 " + dump.Rows.Count + " 个，定位入口 " + resolved
                        + " 个，问题 " + r.InjectFixes.Count + " 项");
        }

        /// <summary>安全读取 JSON 字符串标量；数组/对象/数字返回 null 而不抛异常。</summary>
        private static string? NodeString(JsonNode? node)
        {
                if (node is not JsonValue value)
                {
                        return null;
                }
                try
                {
                        string s = value.GetValue<string>();
                        return string.IsNullOrWhiteSpace(s) ? null : s;
                }
                catch
                {
                        return null;
                }
        }

        /// <summary>
        /// 读取 bundle 声明的补丁文件（含约定 cordis.patch.yml）里的 id：
        /// insert 块内插入的 id，与顶层裸 - id:（只覆盖已有行、不插入新行）。
        /// </summary>
        public static DshBundlePatchIds BundlePatchIds(string packageDir)
        {
                DshBundlePatchIds res = new DshBundlePatchIds();
                if (string.IsNullOrEmpty(packageDir) || !Directory.Exists(packageDir))
                {
                        return res;
                }
                List<string> files = new List<string>();
                JsonNode? manifest = TryReadManifest(Path.Combine(packageDir, "package.json"));
                JsonNode? patchNode = null;
                try
                {
                        patchNode = manifest?["dsh"]?["bundle"]?["patch"];
                }
                catch
                {
                        patchNode = null;
                }
                if (patchNode is JsonArray patchArray)
                {
                        foreach (JsonNode? node in patchArray)
                        {
                                string? rel = NodeString(node);
                                if (!string.IsNullOrWhiteSpace(rel))
                                {
                                        files.Add(NormalizePackagePath(packageDir, rel!));
                                }
                        }
                }
                else
                {
                        string? declared = NodeString(patchNode);
                        if (!string.IsNullOrWhiteSpace(declared))
                        {
                                files.Add(NormalizePackagePath(packageDir, declared!));
                        }
                }
                string conventional = Path.Combine(packageDir, "cordis.patch.yml");
                if (File.Exists(conventional) && !files.Contains(conventional, StringComparer.OrdinalIgnoreCase))
                {
                        files.Add(conventional);
                }
                foreach (string file in files)
                {
                        if (!File.Exists(file))
                        {
                                continue;
                        }
                        try
                        {
                                bool inInsert = false;
                                foreach (string raw in File.ReadAllLines(file, Encoding.UTF8))
                                {
                                        if (Regex.IsMatch(raw, @"^-\s*insert\s*:"))
                                        {
                                                inInsert = true;
                                                continue;
                                        }
                                        if (Regex.IsMatch(raw, @"^-\s"))
                                        {
                                                inInsert = false;
                                        }
                                        Match m = Regex.Match(raw, @"^\s*-\s*id:\s*(?<id>.+?)\s*$");
                                        if (!m.Success)
                                        {
                                                continue;
                                        }
                                        string id = m.Groups["id"].Value.Trim().Trim('\'', '"');
                                        if (id.Length == 0)
                                        {
                                                continue;
                                        }
                                        if (inInsert)
                                        {
                                                if (!res.InsertIds.Contains(id, StringComparer.Ordinal))
                                                {
                                                        res.InsertIds.Add(id);
                                                }
                                        }
                                        else if (Regex.IsMatch(raw, @"^-\s*id:"))
                                        {
                                                if (!res.BareIds.Contains(id, StringComparer.Ordinal))
                                                {
                                                        res.BareIds.Add(id);
                                                }
                                                if (!res.BareIdFile.ContainsKey(id))
                                                {
                                                        res.BareIdFile[id] = file;
                                                }
                                        }
                                }
                        }
                        catch
                        {
                        }
                }
                return res;
        }

        /// <summary>
        /// 检出静默失效的 bundle 补丁：顶层裸 - id: X 只覆盖已有行，绝不会插入新行，
        /// 且 id 不存在时 DSH 连 stderr 都不报（dsh-rea 的真实案例）。判据：
        /// 该文件里的裸 id X 既不在合成树中，也不在该文件 insert 块的 id 集合里。
        /// </summary>
        private static void AuditBundlePatchRows(DshCompatReport r, DumpData dump, Action<string>? log)
        {
                if (!dump.Ran)
                {
                        return;
                }
                int suspicious = 0;
                Dictionary<string, DshBundlePatchFix> fixMap = new Dictionary<string, DshBundlePatchFix>(StringComparer.OrdinalIgnoreCase);
                foreach (DshPluginInfo info in r.Plugins.Where((DshPluginInfo x) => x.Installed && x.IsBundle && x.Dir.Length > 0))
                {
                        DshBundlePatchIds ids = BundlePatchIds(info.Dir);
                        foreach (string id in ids.BareIds)
                        {
                                if (dump.EntryIds.Contains(id))
                                {
                                        continue;
                                }
                                if (ids.InsertIds.Contains(id, StringComparer.Ordinal))
                                {
                                        continue;
                                }
                                suspicious++;
                                r.Add(DshCompatLevel.Warning, "补丁", "补丁裸 id 从未插入新行: " + id,
                                        "bundle " + info.Name + " 的补丁文件用顶层 - id: " + id
                                        + " 定义了一行，但该 id 既不在合成树（--dump-config）里，也不在该文件的 insert 块里；"
                                        + "裸 - id: 只覆盖已有行，新增行必须写成 - insert: 再在内层列 - id:（DSH 对此静默通过）",
                                        true, "修复时整块注释该条目（DSH 对它只警告+跳过，注释零行为变化，可回溯；改前备份 .bak-compat-*）");
                                // 结构化修复队列: 精确到文件（同包可能声明多个补丁文件）
                                if (ids.BareIdFile.TryGetValue(id, out string? file) && !string.IsNullOrEmpty(file))
                                {
                                        string key = info.Name + "|" + file;
                                        if (!fixMap.TryGetValue(key, out DshBundlePatchFix? fx))
                                        {
                                                fx = new DshBundlePatchFix { BundleName = info.Name, PatchFile = file };
                                                fixMap[key] = fx;
                                        }
                                        if (!fx.Ids.Contains(id, StringComparer.Ordinal))
                                        {
                                                fx.Ids.Add(id);
                                        }
                                }
                        }
                }
                r.BundlePatchFixes.AddRange(fixMap.Values);
                log?.Invoke("[兼容] bundle 补丁裸 id 检查: 可疑 " + suspicious + " 条，可自动注释 " + r.BundlePatchFixes.Sum((DshBundlePatchFix f) => f.Ids.Count) + " 条");
        }

        /// <summary>按 inject 审计结论改写入口文件：删除永不解析的服务名；改名（webRuntime→webStartup）时同步改写运行时代码里的 ctx.&lt;服务&gt; 访问。</summary>
        public static string RepairInjectFixes(DshCompatReport report, Action<string>? log)
        {
                int files = 0;
                int changed = 0;
                int failed = 0;
                foreach (IGrouping<string, DshInjectFix> group in report.InjectFixes.GroupBy((DshInjectFix f) => f.File, StringComparer.OrdinalIgnoreCase))
                {
                        string path = group.Key;
                        try
                        {
                                FileInfo fi = new FileInfo(path);
                                if (!fi.Exists || fi.Length > 8000000)
                                {
                                        failed++;
                                        continue;
                                }
                                string text = File.ReadAllText(path, Encoding.UTF8);
                                string original = text;
                                foreach (DshInjectFix fix in group)
                                {
                                        text = RemoveFromInjectService(text, fix.Service, fix.Replacement, out int n);
                                        changed += n;
                                        if (fix.Replacement.Length > 0)
                                        {
                                                // 只改 inject 声明会漏掉 ctx.<服务> 的运行时代码访问，必须一起改
                                                text = RenameCtxServiceAccess(text, fix.Service, fix.Replacement, out int m);
                                                changed += m;
                                        }
                                }
                                if (string.Equals(text, original, StringComparison.Ordinal))
                                {
                                        continue;
                                }
                                string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                                File.Copy(path, backup, true);
                                WriteFileAtomic(path, text);
                                files++;
                                log?.Invoke("[兼容修复] inject 已改写: " + path + "（备份 " + Path.GetFileName(backup) + "）");
                        }
                        catch (Exception ex)
                        {
                                failed++;
                                log?.Invoke("[兼容修复] inject 改写失败: " + path + " —— " + ex.Message);
                        }
                }
                return "inject 修复: 改写 " + files + " 个入口文件（处理 " + changed + " 处）"
                        + (failed > 0 ? "，失败 " + failed : "") + "；改前已备份 .bak-compat-*";
        }
        /// <summary>从插件 package.json 移除死依赖声明（peer/devDep 指向已被上游删除的包）。</summary>
        public static int RepairDeadPeerFixes(DshCompatReport report, Action<string>? log)
        {
                int files = 0;
                int changed = 0;
                int failed = 0;
                foreach (IGrouping<string, DshDeadPeerFix> group in report.DeadPeerFixes.GroupBy((DshDeadPeerFix f) => f.PackageJsonPath, StringComparer.OrdinalIgnoreCase))
                {
                        string path = group.Key;
                        try
                        {
                                FileInfo fi = new FileInfo(path);
                                if (!fi.Exists || fi.Length > 8000000)
                                {
                                        failed++;
                                        continue;
                                }
                                JsonNode? root = TryReadManifest(path);
                                if (root is not JsonObject jo)
                                {
                                        failed++;
                                        continue;
                                }
                                bool any = false;
                                foreach (DshDeadPeerFix fix in group)
                                {
                                        foreach (string section in new[] { "peerDependencies", "devDependencies" })
                                        {
                                                if (jo[section] is JsonObject sec && sec.Remove(fix.PeerName))
                                                {
                                                        any = true;
                                                }
                                        }
                                }
                                if (!any)
                                {
                                        continue; // 声明已不存在，无需改写
                                }
                                string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                                File.Copy(path, backup, true);
                                string text = JsonSerializer.Serialize(jo, new JsonSerializerOptions
                                {
                                        WriteIndented = true,
                                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                                });
                                WriteFileAtomic(path, text);
                                files++;
                                changed += group.Count();
                                log?.Invoke("[兼容修复] 死依赖已移除: " + path + "（" + string.Join(", ", group.Select((DshDeadPeerFix f) => f.PeerName)) + "，备份 " + Path.GetFileName(backup) + "）");
                        }
                        catch (Exception ex)
                        {
                                failed++;
                                log?.Invoke("[兼容修复] 死依赖移除失败: " + path + " —— " + ex.Message);
                        }
                }
                if (files > 0 || failed > 0)
                {
                        log?.Invoke("[兼容修复] 死依赖清理: 改写 " + files + " 个 package.json（处理 " + changed + " 条声明）" + (failed > 0 ? "，失败 " + failed : ""));
                }
                return changed;
        }

        /// <summary>从 compatibility.json 移除陈旧豁免条目（插件已不再安装 / 版本列表不含当前 DSH）。</summary>
        public static int RepairStaleExemptions(DshCompatReport report, Action<string>? log)
        {
                string path = Path.Combine(report.ProfileDir, "compatibility.json");
                if (!File.Exists(path))
                {
                        return 0;
                }
                int removed = 0;
                try
                {
                        JsonNode? root = TryReadManifest(path);
                        if (root is not JsonObject jo)
                        {
                                return 0;
                        }
                        foreach (string key in report.StaleExemptions)
                        {
                                if (jo.Remove(key))
                                {
                                        removed++;
                                }
                        }
                        if (removed == 0)
                        {
                                return 0;
                        }
                        string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                        File.Copy(path, backup, true);
                        string text = JsonSerializer.Serialize(jo, new JsonSerializerOptions
                        {
                                WriteIndented = true,
                                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                        });
                        WriteFileAtomic(path, text);
                        log?.Invoke("[兼容修复] 陈旧豁免已移除: " + path + "（" + string.Join(", ", report.StaleExemptions) + "，备份 " + Path.GetFileName(backup) + "）");
                }
                catch (Exception ex)
                {
                        log?.Invoke("[兼容修复] 陈旧豁免清理失败 —— " + ex.Message);
                }
                return removed;
        }

        /// <summary>重放上游包改名：把插件文本里的旧 token 改成新 token（跳过补丁标记行与路径式用法），
        /// 改过的文件先备份 .bak-compat-*。纯改名，不动结构与缩进。</summary>
        public static int RepairPresetRenames(DshCompatReport report, Action<string>? log)
                => RepairPresetRenamesCore(report, log, out _);

        /// <summary>RepairPresetRenames 的实际实现；filesWritten = 实际写盘的文件数
        /// （守恒校验不过 / 已被上游或上次重放改好的文件不计入）。启动链的阻断级重放复用本入口
        /// （见 AuditAndRepairPresetRenamesForStartup），守恒校验、.bak-compat-* 备份、原子写同一条路径。</summary>
        private static int RepairPresetRenamesCore(DshCompatReport report, Action<string>? log, out int filesWritten)
        {
                int files = 0;
                int changed = 0;
                int failed = 0;
                foreach (IGrouping<string, DshPresetRenameFix> group in report.PresetRenameFixes
                        .GroupBy((DshPresetRenameFix f) => f.File, StringComparer.OrdinalIgnoreCase))
                {
                        string path = group.Key;
                        try
                        {
                                FileInfo fi = new FileInfo(path);
                                if (!fi.Exists || fi.Length > 8000000)
                                {
                                        failed++;
                                        continue;
                                }
                                string text = File.ReadAllText(path, Encoding.UTF8);
                                string original = text;
                                int fileChanged = 0;
                                foreach (DshPresetRenameFix fix in group)
                                {
                                        string before = text;
                                        text = DshPluginRename.Rename(text, path, fix.OldToken, fix.NewToken, out int n);
                                        // 写前守恒校验：输出与输入只允许差在 token 替换上（12-03 purge core.js 被
                                        // 写成 305KB 垂直垃圾的事故——有这道闸时最坏是拒绝写盘，不是插件静默写死）
                                        if (!DshPluginRename.VerifyReplacement(before, text, fix.OldToken, fix.NewToken))
                                        {
                                                text = original;
                                                failed++;
                                                log?.Invoke("[兼容修复] 改名重放守恒校验失败（输出差异超出 token 替换），该文件不写盘: " + path);
                                                break;
                                        }
                                        fileChanged += n;
                                }
                                if (string.Equals(text, original, StringComparison.Ordinal))
                                {
                                        continue; // 已被上游或上次重放改好（含校验失败回退的文件）
                                }
                                changed += fileChanged; // 只有真写盘才计入总处数，汇总口径不虚报
                                string backup = path + ".bak-compat-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                                File.Copy(path, backup, true);
                                WriteFileAtomic(path, text);
                                files++;
                                log?.Invoke("[兼容修复] 改名引用已重放: " + path + "（" + group.First().OldToken
                                        + " → " + group.First().NewToken + "，备份 " + Path.GetFileName(backup) + "）");
                        }
                        catch (Exception ex)
                        {
                                failed++;
                                log?.Invoke("[兼容修复] 改名引用重放失败: " + path + " —— " + ex.Message);
                        }
                }
                if (files > 0 || failed > 0)
                {
                        log?.Invoke("[兼容修复] 改名引用重放: 改写 " + files + " 个文件（处理 " + changed + " 处）"
                                + (failed > 0 ? "，失败 " + failed : "") + "；改前已备份 .bak-compat-*");
                }
                filesWritten = files;
                return changed;
        }

}

/// <summary>一条可自动修复的 inject 服务名：入口文件、服务名与改法。</summary>
public sealed class DshInjectFix
{
        public string File = "";
        public string Service = "";
        /// <summary>非空表示"改名"，为空表示"删除"。</summary>
        public string Replacement = "";
        public string RowId = "";
        public string Module = "";
        /// <summary>true=命中运行时代码里的 ctx.&lt;服务&gt; 访问（inject 数组本身可能已经是正确的）。</summary>
        public bool RuntimeAccess;
}

/// <summary>一条可自动修复的死依赖：插件声明的 peer/依赖指向已被上游官方删除的 DSH 包（不可满足）。</summary>
public sealed class DshDeadPeerFix
{
        public string PluginName = "";
        public string PackageJsonPath = "";
        public string PeerName = "";
}

/// <summary>一个 bundle 补丁文件里待修复的静默失效条目集合：顶层裸 - id: 且 id 不在合成树
/// （加载器 applyPatches 只 warn+跳过，bundle 更新/重装会还原文件）。修复 = 整块注释——
/// 与 profile 层 RepairPatchFile 同款语义，可回溯；绝不包成 - insert:（disabled 行包 insert
/// 会挂出无名 loader 行，是另一种破坏）。</summary>
public sealed class DshBundlePatchFix
{
        public string BundleName = "";
        public string PatchFile = "";
        public List<string> Ids = new();
}

/// <summary>插件文件里一处对“已被 DSH 上游改名的包”的引用：文件、旧新 token、处数。
/// 修复 = 纯改名重放（跳过补丁标记行与 `旧名/…` 路径式用法）；preset 声明里的旧行 id
/// 会让整条 preset 审计失败（新建会话被拒），代码里的旧行 id 只会静默失效。</summary>
public sealed class DshPresetRenameFix
{
        public string PluginName = "";
        public string File = "";
        public string OldToken = "";
        public string NewToken = "";
        public int Hits;
        /// <summary>true=命中 preset 声明（阻断级），false=只有运行时代码引用。</summary>
        public bool PresetRow;
}

/// <summary>单个插件的升级预检结论（兼容报告与插件管理窗口共用）。</summary>
public sealed class DshUpdatePreview
{
        public string PluginName = "";
        public string InstalledVersion = "";
        public string LatestVersion = "";
        /// <summary>门禁字段名（engines.dsh / peer @deepseek-ai/dsh）；无门禁信息时为空。</summary>
        public string GateName = "";
        public string GateRange = "";
        /// <summary>true=最新版门禁范围不满足当前 DSH，直接升级很可能被拒绝。</summary>
        public bool GateBlocked;
        /// <summary>最新版仍声明、但已被 DSH 上游删除的包。</summary>
        public List<string> DeadPeers = new();
        public bool HasConcern => GateBlocked || DeadPeers.Count > 0;

        /// <summary>面向对话框的多行说明；无风险返回空串。</summary>
        public string Describe()
        {
                List<string> lines = new();
                if (GateBlocked)
                {
                        lines.Add("· 最新版 " + LatestVersion + " 的 " + GateName + " = " + GateRange
                                + "，当前 DSH 不满足 —— 直接更新很可能 exit=1 并回滚。");
                }
                if (DeadPeers.Count > 0)
                {
                        lines.Add("· 最新版仍声明已被 DSH 上游删除的 " + string.Join("、", DeadPeers)
                                + " —— 升级不会解决该问题（升级后可由「死依赖清理」移除声明）。");
                }
                return lines.Count == 0 ? "" : string.Join("\n", lines);
        }
}

/// <summary>dsh-market 日志里的一条可疑记录（纯分析结果，便于测试）。</summary>
public sealed class DshMarketLogFinding
{
        /// <summary>error / rollback / toggle-loop / fetch-timeout / blocked。</summary>
        public string Kind = "";
        public string Title = "";
        public string Detail = "";
        public int Count;
        public string LastAt = "";
}

