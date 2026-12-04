using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// 引擎安装全量扫描（「🔍 扫描本机」）：本机所有直接含 llama-server / arcint
/// 族 exe 的目录 → 引擎归类 → 命名（结构叶名上溯）→ build 号探测（仅 llama 引擎跑
/// --version）→ fork 仓库识别（.git 走上级 + git remote origin → owner/repo）→
/// 候选列表供弹窗勾选登记为变体。
/// 只读磁盘与进程探查，不改任何配置状态；登记动作在调用方（MainWindow）。
/// </summary>
public static class LlamaScanService
{
	public sealed class LlamaScanHit
	{
		/// <summary>安装目录（直接含对应引擎 serve exe，已 NormalizeDir）。</summary>
		public string Dir = "";

		/// <summary>建议显示名（来自目录名；结构叶名已上溯）。</summary>
		public string Name = "";

		/// <summary>引擎归类（"llama"/"arcint"）：按目录内实际存在的 serve exe 判定，
		/// 优先级 arcint→llama（arcint 与 llama.cpp 二进制可能同树，专属名优先才算混装防护同源）。</summary>
		public string Engine = "llama";

		/// <summary>检查更新用的 GitHub 仓库；非 GitHub checkout / 识别失败保持默认官方。</summary>
		public string Repo = "ggml-org/llama.cpp";

		/// <summary>llama-server --version 解析出的 build 号；探测失败（存根/无法执行）为 null。</summary>
		public int? Build;

		/// <summary>该目录已登记为某个变体（调用方按目录对账传入）。</summary>
		public bool AlreadyRegistered;

		/// <summary>目录处于 git checkout（含 fork 自建）——预编译覆盖更新不适用，弹窗据此提示。</summary>
		public bool IsGitCheckout;
	}

	/// <summary>纯结构/构建产物的目录叶名——命名时应上溯到更有意义的名字。</summary>
	private static readonly HashSet<string> GenericLeaves = new(StringComparer.OrdinalIgnoreCase)
	{
		"bin", "build", "release", "debug", "current", "windows", "backends",
		"x64", "x86_64", "avx2", "avx512", "cuda", "rocm", "vulkan", "sycl", "cpu", "opencl", "hip",
		"tools", "dist", "output", "package", "target"
	};

	/// <summary>启动器内部目录与外部工具托管目录**不作为安装候选**（2026-12-04 事故：
	/// 更新器的 _llama_update 解包目录与 _quarantine 隔离目录被扫描登记成变体，
	/// 下拉里堆满"各个版本"；LM Studio 等外部工具管理的后端被官方包覆盖即损坏）。
	/// dir 须已 NormalizeDir（反斜杠）。判定对大小写不敏感。</summary>
	public static bool IsInternalOrForeignDir(string dir)
	{
		string d = dir.Replace('/', '\\');
		return d.Contains("\\_llama_update\\", StringComparison.OrdinalIgnoreCase)
			|| d.Contains("\\_quarantine\\", StringComparison.OrdinalIgnoreCase)
			|| d.Contains("\\.lmstudio\\", StringComparison.OrdinalIgnoreCase)
			|| d.EndsWith("\\_llama_update", StringComparison.OrdinalIgnoreCase)
			|| d.EndsWith("\\_quarantine", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>扫描全机并组装候选。knownDirs = 已登记变体的 NormalizeDir 集合（大小写不敏感），
	/// 命中其中的标 AlreadyRegistered。log 回调逐阶段写日志面板。</summary>
	public static List<LlamaScanHit> Scan(Action<string>? log, HashSet<string>? knownDirs = null)
	{
		List<string> dirs = FileSearcher.FindAllLlamaServers(log, 60, "all");
		List<LlamaScanHit> hits = new List<LlamaScanHit>();
		foreach (string raw in dirs)
		{
			string dir = Toolchain.NormalizeDir(raw);
			if (dir.Length == 0 || hits.Any(h => string.Equals(h.Dir, dir, StringComparison.OrdinalIgnoreCase)))
			{
				continue;
			}
			if (IsInternalOrForeignDir(dir))
			{
				log?.Invoke("跳过（启动器内部/外部工具托管目录，不作为安装候选）: " + dir);
				continue;
			}
			hits.Add(new LlamaScanHit
			{
				Dir = dir,
				Name = NameFromDir(dir),
				Engine = EngineOfServeDir(dir),
				AlreadyRegistered = knownDirs?.Contains(dir) ?? false,
			});
		}
		log?.Invoke($"发现 {hits.Count} 处引擎安装（llama/arcint），探测版本与仓库（每处至多 8s×2，并发 4）…");
		// build 探测要跑 --version（8s/处）、git 探测要起进程（8s/处）——并发压时长
		Parallel.ForEach(hits, new ParallelOptions { MaxDegreeOfParallelism = 4 }, delegate (LlamaScanHit h)
		{
			try
			{
				// arcint 无 bNNNNN build 口径（无 release 链），不白跑 8s 探测
				if (h.Engine == "llama")
				{
					h.Build = UpdateService.GetLocalLlamaBuild(h.Dir);
				}
			}
			catch
			{
			}
			try
			{
				string? checkoutRoot = DetectGitRoot(h.Dir);
				h.IsGitCheckout = checkoutRoot != null;
				if (checkoutRoot != null)
				{
					string? repo = DetectRepo(checkoutRoot);
					if (repo != null)
					{
						h.Repo = repo;
					}
				}
			}
			catch
			{
			}
		});
		log?.Invoke("扫描完成: " + string.Join("、", hits.Select(delegate (LlamaScanHit h)
		{
			string e = h.Engine != "llama" ? "〔" + h.Engine + "〕" : "";
			string b = h.Build is int n ? $" b{n}" : "";
			string g = h.IsGitCheckout ? "（git checkout" + (h.Repo != "ggml-org/llama.cpp" ? ": " + h.Repo : "") + "）" : "";
			string reg = h.AlreadyRegistered ? "（已登记）" : "";
			return $"{h.Name}{e}{b}{g}{reg}";
		})));
		return hits;
	}

	/// <summary>安装目录的引擎归类：按目录内实际存在的 serve exe 判定（与启动链
	/// UpdateService.FindEngineServeExe 同一张名字表，回显与真实行为同源）。优先级
	/// arcint→llama：arcint 是 libllama 衍生、同树可能带 llama-server.exe，专属名先赢
	/// （llama 血缘防护同思路，误归 llama 会让「检查更新」把 fork 当官方盖二进制）。</summary>
	public static string EngineOfServeDir(string dir)
	{
		if (UpdateService.FindArcintExe(dir) != null)
		{
			return "arcint";
		}
		return "llama";
	}

	/// <summary>安装目录 → 显示名：取目录叶名；叶名是纯结构名（bin/build/Release/backend 代号等）
	/// 时向上走（≤3 层）取第一个有意义的名字。</summary>
	public static string NameFromDir(string dir)
	{
		string cur = dir.TrimEnd('\\', '/');
		for (int up = 0; up <= 3 && cur.Length > 0; up++)
		{
			string leaf = Path.GetFileName(cur);
			if (!string.IsNullOrWhiteSpace(leaf) && !GenericLeaves.Contains(leaf))
			{
				return leaf;
			}
			string? parent = Path.GetDirectoryName(cur);
			if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
			{
				break;
			}
			cur = parent;
		}
		return "llama.cpp";
	}

	/// <summary>从安装目录向上 ≤3 层找 .git（目录或 worktree 存根文件均可）。返回含 .git 的那层目录。</summary>
	public static string? DetectGitRoot(string dir)
	{
		string? cur = dir;
		for (int up = 0; up <= 3 && !string.IsNullOrEmpty(cur); up++)
		{
			string dotGit = Path.Combine(cur, ".git");
			if (Directory.Exists(dotGit) || File.Exists(dotGit))
			{
				return cur;
			}
			cur = Path.GetDirectoryName(cur);
		}
		return null;
	}

	/// <summary>git remote origin → GitHub owner/repo（检查更新可直接当 Repo 用）。
	/// 非 GitHub 远端返回 null（调用方保持官方默认）。</summary>
	public static string? DetectRepo(string checkoutRoot)
	{
		string? git = Toolchain.ResolveGitExe();
		if (git == null)
		{
			return null;
		}
		ProcessResult run = ProcessRunner.Run(git, new[] { "-C", checkoutRoot, "remote", "get-url", "origin" }, 8000);
		if (!run.Started || !run.Success)
		{
			return null;
		}
		string url = (run.StdOut + run.StdErr).Trim();
		Match m = Regex.Match(url, @"github\.com[/:]([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+?)(?:\.git)?/?\s*$",
			RegexOptions.IgnoreCase);
		return m.Success ? m.Groups[1].Value : null;
	}
}
