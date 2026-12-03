using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LlamaDSH_Launcher.Services;

// 「上游改名引用」兼容面的端到端验证：用真实 harness 仓库判定闸门（旧包已死 / 新包在盘），
// 对指定插件目录跑审计 →（可选）一键重放 → 复检归零。
// 只读审计可指向真实 ~/.dsh 安装；带重放时必须给沙箱副本（见 csproj 注释的用法）。
internal static class Program
{
        private const string OldPkg = "@deepseek-ai/dsh-tool-executor-ptc";
        private const string NewPkg = "@deepseek-ai/dsh-tool-registry-ptc";

        private static int CountOf(string haystack, string needle)
        {
                int n = 0;
                int at = 0;
                while ((at = haystack.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
                {
                        n++;
                        at += needle.Length;
                }
                return n;
        }

        private static DshCompatReport Audit(string dshDir, string profile, string pluginDir, string name)
        {
                DshCompatReport r = new DshCompatReport { DshDir = dshDir, ProfileDir = profile };
                r.Plugins.Add(new DshPluginInfo { Name = name, Version = "?", Dir = pluginDir, Installed = true });
                DshCompatService.AuditPresetRenames(r, delegate (string m) { Console.WriteLine("  log: " + m); });
                return r;
        }

        private static void Dump(DshCompatReport r, string pluginDir)
        {
                Console.WriteLine("  条目 " + r.Items.Count + " / 待重放文件 " + r.PresetRenameFixes.Count
                        + " / 共 " + r.PresetRenameFixes.Sum((DshPresetRenameFix f) => f.Hits) + " 处");
                foreach (DshCompatItem it in r.Items)
                {
                        Console.WriteLine("  [" + it.Level + "] " + it.Category + " | " + it.Title + " | 可自动修复=" + it.Repairable);
                        Console.WriteLine("    修复动作: " + it.Repair);
                }
                foreach (DshPresetRenameFix f in r.PresetRenameFixes)
                {
                        Console.WriteLine("    fix: " + Path.GetRelativePath(pluginDir, f.File)
                                + " 处数=" + f.Hits + " preset声明行=" + f.PresetRow);
                }
        }

        private static int Main(string[] args)
        {
                Console.OutputEncoding = Encoding.UTF8;
                // dotnet run 会把字面量 "--" 也传进来，先剥掉分隔符再取位置参数
                List<string> rest = args.Where((string a) => a != "--").ToList();
                bool repair = !rest.Contains("--no-repair");
                string[] pos = rest.Where((string a) => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
                // --full：跑整个兼容审计（就是「DSH 兼容」窗口看到的那份），用来复现屏幕上的条目
                if (rest.Contains("--full"))
                {
                        Console.OutputEncoding = Encoding.UTF8;
                        string fullDsh = pos.Length > 0 ? pos[0]
                                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
                        string fullProfile = pos.Length > 1 ? pos[1]
                                : Path.Combine(fullDsh, @"profiles\web");
                        Console.WriteLine("全量审计: DSH=" + fullDsh + " profile=" + fullProfile);
                        DshCompatReport full = DshCompatService.Audit(fullDsh, fullProfile,
                                delegate (string m) { Console.WriteLine("  log: " + m); });
                        foreach (DshCompatItem it in full.Items)
                        {
                                Console.WriteLine("[" + it.Level + "] " + it.Category + " | " + it.Title);
                                Console.WriteLine("    " + it.Detail);
                                Console.WriteLine("    可自动修复=" + it.Repairable + " 动作=" + it.Repair);
                        }
                        Console.WriteLine("合计条目 " + full.Items.Count + " / 死依赖声明 " + full.DeadPeerFixes.Count
                                + " / 改名重放 " + full.PresetRenameFixes.Count + " 文件");
                        foreach (DshDeadPeerFix f in full.DeadPeerFixes)
                        {
                                Console.WriteLine("    deadPeer: " + f.PluginName + " → " + f.PeerName);
                        }
                        return 0;
                }
                // --rename-file <文件路径> [旧token] [新token]：用真实文件验证改名实现的守恒性
                // （12-03 purge core.js 写坏事故的夹具）。跑两遍改名 + 五条守恒断言，违规以 2 退出。
                if (rest.Contains("--rename-file"))
                {
                        string rf = pos.Length > 0 ? pos[0] : "";
                        if (string.IsNullOrWhiteSpace(rf) || !File.Exists(rf))
                        {
                                Console.WriteLine("用法: CompatVerify --rename-file <文件路径> [旧token] [新token]");
                                return 1;
                        }
                        string oldT = pos.Length > 1 ? pos[1] : OldPkg.Substring(OldPkg.LastIndexOf('/') + 1);
                        string newT = pos.Length > 2 ? pos[2] : NewPkg.Substring(NewPkg.LastIndexOf('/') + 1);
                        string src = File.ReadAllText(rf, Encoding.UTF8);
                        Console.WriteLine("输入: " + rf + " " + src.Length + " B, 行数 " + src.Split('\n').Length
                                + ", CRLF " + CountOf(src, "\r\n"));
                        string once = DshPluginRename.Rename(src, rf, oldT, newT, out int hits);
                        string twice = DshPluginRename.Rename(once, rf, oldT, newT, out int hits2);
                        bool linesOk = once.Split('\n').Length == src.Split('\n').Length;
                        bool crlfOk = CountOf(once, "\r\n") == CountOf(src, "\r\n");
                        bool residueOk = DshPluginRename.VerifyReplacement(src, once, oldT, newT);
                        bool idemOk = hits2 == 0 && ReferenceEquals(twice, once);
                        Console.WriteLine("命中 " + hits + " / 行数守恒 " + (linesOk ? "✓" : "✗")
                                + " / CRLF 守恒 " + (crlfOk ? "✓" : "✗")
                                + " / 只差 token " + (residueOk ? "✓" : "✗")
                                + " / 二次幂等 " + (idemOk ? "✓" : "✗"));
                        Console.WriteLine("输出 " + once.Length + " B（Δ=" + (once.Length - src.Length)
                                + "，命中×(新-旧)长应为 " + (hits * (newT.Length - oldT.Length)) + "）");
                        string tmpOut = rf + ".renamed-verify.tmp";
                        File.WriteAllText(tmpOut, once, new UTF8Encoding(false));
                        Console.WriteLine("产物已写 " + tmpOut);
                        return linesOk && crlfOk && residueOk && idemOk && hits > 0
                                && once.Length - src.Length == hits * (newT.Length - oldT.Length) ? 0 : 2;
                }
                string dshDir = pos.Length > 0 ? pos[0]
                        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"..\.dsh");
                string profile = pos.Length > 1 ? pos[1] : "";
                string pluginDir = pos.Length > 2 ? pos[2] : "";
                string expect = rest.FirstOrDefault((string a) => a.StartsWith("--expect=", StringComparison.Ordinal))
                        ?.Substring("--expect=".Length);
                if (string.IsNullOrWhiteSpace(profile) || string.IsNullOrWhiteSpace(pluginDir))
                {
                        Console.WriteLine("用法: CompatVerify <DSH仓库目录> <profile目录> <插件目录> [--no-repair] [--expect=文件数:处数]");
                        Console.WriteLine("  例: CompatVerify \"D:\\Program files\\deepseek-harness\" "
                                + "\"%USERPROFILE%\\.dsh\\profiles\\web\" \"<沙箱>\\node_modules\\@linxin666\\dsh-liangshen\" --expect=5:8");
                        return 1;
                }
                if (!Directory.Exists(dshDir))
                {
                        Console.WriteLine("DSH 仓库目录不存在: " + dshDir + "（闸门判不出旧包是否已死）");
                        return 1;
                }

                Console.WriteLine("DSH 仓库: " + dshDir);
                Console.WriteLine("插件目录: " + pluginDir);
                Console.WriteLine("闸门: 旧包已死=" + DshCompatService.IsDshPackageDead(OldPkg, dshDir, profile)
                        + " 新包已死=" + DshCompatService.IsDshPackageDead(NewPkg, dshDir, profile)
                        + "（两者须为 True/False，否则改名未落地，审计本来就该沉默）");

                string name = Path.GetFileName(Path.GetDirectoryName(pluginDir)) + "/" + Path.GetFileName(pluginDir);
                Dump(Audit(dshDir, profile, pluginDir, name), pluginDir);

                if (!string.IsNullOrWhiteSpace(expect))
                {
                        string[] parts = expect.Split(':');
                        DshCompatReport chk = Audit(dshDir, profile, pluginDir, name);
                        int files = chk.PresetRenameFixes.Count;
                        int hits = chk.PresetRenameFixes.Sum((DshPresetRenameFix f) => f.Hits);
                        bool ok = parts.Length == 2 && int.TryParse(parts[0], out int ef) && int.TryParse(parts[1], out int eh)
                                && files == ef && hits == eh;
                        Console.WriteLine("期望 " + expect + " → 实际 " + files + ":" + hits + (ok ? " ✓" : " ✗"));
                        if (!ok)
                        {
                                return 2;
                        }
                }
                if (!repair)
                {
                        return 0;
                }

                int backupsBefore = Directory.GetFiles(pluginDir, "*.bak-compat-*", SearchOption.AllDirectories).Length;
                int changed = DshCompatService.RepairPresetRenames(Audit(dshDir, profile, pluginDir, name),
                        delegate (string m) { Console.WriteLine("  " + m); });
                Console.WriteLine("重放返回处数: " + changed);

                DshCompatReport r2 = Audit(dshDir, profile, pluginDir, name);
                int residual = 0;
                foreach (string file in Directory.GetFiles(pluginDir, "*", SearchOption.AllDirectories))
                {
                        string ext = Path.GetExtension(file);
                        if (file.Contains(".bak-")
                                || ext is not (".yml" or ".yaml" or ".js" or ".cjs" or ".mjs" or ".ts" or ".mts" or ".cts"))
                        {
                                continue;
                        }
                        residual += File.ReadAllLines(file).Count((string l) => l.Contains("tool-executor-ptc"));
                }
                Console.WriteLine("重放后再审计: 条目 " + r2.Items.Count + " / 待重放 " + r2.PresetRenameFixes.Count
                        + " / 只剩注释里提到旧名的行 " + residual
                        + " / 新增备份 " + (Directory.GetFiles(pluginDir, "*.bak-compat-*", SearchOption.AllDirectories).Length - backupsBefore));
                foreach (DshPresetRenameFix f in r2.PresetRenameFixes)
                {
                        Console.WriteLine("    残留 fix: " + Path.GetRelativePath(pluginDir, f.File) + " 处数=" + f.Hits);
                }
                return r2.Items.Count == 0 ? 0 : 3;
        }
}
