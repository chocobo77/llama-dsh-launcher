using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// 更新自动化：
/// 1. llama.cpp —— 检查 GitHub Releases（bNNNNN），下载对应预编译包（优先 Vulkan-x64，
///    找不到则回退 AVX2-x64）覆盖到启动器配置的实际 llama.cpp 目录；不碰模型。
/// 2. deepseek-harness —— git fetch 对比上游，落后时 git pull --ff-only，随后由调用方
///    走既有全量重建（clean + build:lib + build:web）。
/// 3. 更新后清理本启动器产生的临时垃圾（下载包、解压目录、旧重建/转换 cmd 与日志等）。
/// </summary>
public static class UpdateService
{
	private static readonly HttpClient Http = new HttpClient
	{
		// 不设整体超时：API 请求用 30s CTS，预编译包下载用 20min CTS（默认 90s 在慢网/大包时必失败）。
		Timeout = Timeout.InfiniteTimeSpan
	};

	/// <summary>llama.cpp 下载/安装过程的 UI 钩子（全部可选）。沿 PullDsh 的 Action&lt;string&gt; log 先例；
	/// 取消用 ShouldAbort 轮询而非 CancellationToken——安装后半程(extract/复制)是同步代码，逐文件轮询更省事。</summary>
	public sealed class LlamaUpdateHooks
	{
		/// <summary>阶段性叙述行（源切换/取消/阶段完成），由调用方决定写日志还是窗口。</summary>
		public Action<string>? Log;

		/// <summary>下载进度，约 1s 一次：(已收字节, 总字节 null=未知, 平均速度 B/s, 源标签)。</summary>
		public Action<long, long?, double, string>? Progress;

		/// <summary>轮询取消：返回 true 时尽快中止并清理 .part，ApplyLlamaUpdateAsync 返回「已取消」。</summary>
		public Func<bool>? ShouldAbort;
	}

	private static readonly string UpdateTempRoot = Path.Combine(
		Path.GetTempPath(), "LlamaDSH_Launcher", "updates");

	// 正在进行的下载数: 清理入口据此跳过 updates 目录, 防并发互删
	private static int _activeDownloads;

	/// <summary>是否有 llama.cpp 下载/安装任务在进行（主窗口与管理窗口共用此互斥提示）。</summary>
	public static bool LlamaApplyBusy => System.Threading.Interlocked.CompareExchange(ref _activeDownloads, 0, 0) > 0;

	// ==================== llama.cpp ====================

	// 资产名来自远端 JSON, 会被 Path.Combine 到临时目录:
	// 绝对路径或 ..\ 会直接逃出 TEMP, 必须先过形态白名单。
	internal static bool IsSafeAssetName(string name)
	{
		return !string.IsNullOrEmpty(name)
			&& name == Path.GetFileName(name)
			&& !name.Contains("..", StringComparison.Ordinal)
			&& Regex.IsMatch(name, @"^[A-Za-z0-9._\-]+$");
	}

	public sealed class LlamaReleaseInfo
	{
		public string Tag = "";
		public int Build;
		public string AssetName = "";
		public string AssetUrl = "";
		public string CudartName = "";
		public long Size;
		public long CudartSize;
		public string CudartUrl = "";
		/// <summary>GitHub API 提供的资产完整性摘要(sha256:...); 镜像链防篡改。</summary>
		public string Digest = "";
		public string CudartDigest = "";
		/// <summary>稳定版标签（如 v0.4.0）；滚动构建时为空。</summary>
		public string StableVersion = "";
		/// <summary>tag 的 fork 前缀（如 prism-b12232-… 的 "prism-"；纯 bNNNNN 官方形态 = ""）。
		/// 血缘校验用：目录现有构建的前缀与本次 release 不符 = 换来源，拒绝。</summary>
		public string ForkPrefix = "";
		/// <summary>SYCL 资产配套的同 release CPU 基包（官方要求 SYCL 包覆盖在 CPU 包之上）。</summary>
		public string CpuBaseName = "";
		public string CpuBaseUrl = "";
		public long CpuBaseSize;
		public string CpuBaseDigest = "";
	}

	/// <summary>从配置目录解析 llama-server.exe 完整路径（兼容目录或 exe 直填）。</summary>
	public static string? FindLlamaServerExe(string dir)
	{
		try
		{
			string raw = (dir ?? "").Trim().Trim('"');
			if (string.IsNullOrEmpty(raw))
			{
				return null;
			}
			if (Directory.Exists(raw))
			{
				string exe = Path.Combine(raw, "llama-server.exe");
				if (File.Exists(exe))
				{
					return exe;
				}
				// 有些发行包把二进制放在 bin / build\bin\Release / Release 子目录
				foreach (string sub in new[] { "bin", "build\\bin\\Release", "build\\bin", "Release", "windows" })
				{
					string candidate = Path.Combine(raw, sub, "llama-server.exe");
					if (File.Exists(candidate))
					{
						return candidate;
					}
				}
				return null;
			}
			if (File.Exists(raw))
			{
				return raw;
			}
			if (File.Exists(raw + ".exe"))
			{
				return raw + ".exe";
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>arcint 引擎 exe 基准名族（小写、不含后缀）。FileSearcher 的扫描名族由这里派生
	/// （基准名 + .exe 变体）——扫描找到的必须就是启动能用的，两张表不许各自漂移。</summary>
	public static readonly string[] ArcintBaseNames = { "arcint-serve", "arcint-server", "arcint" };

	/// <summary>Engine=arcint（Intel Arc, libllama+OpenCL）的服务端定位：目录或 bin/build/apps
	/// 子目录下的 arcint / arcint-serve / arcint-server（Linux 构建常无 .exe 后缀；Windows 侧
	/// 也试 .exe 变体——File.Exists 不解析 PATHEXT，只认无后缀名会把扫描命中的 arcint.exe 漏掉）。</summary>
	public static string? FindArcintExe(string dir)
	{
		try
		{
			string raw = (dir ?? "").Trim().Trim('"');
			if (string.IsNullOrEmpty(raw))
			{
				return null;
			}
			if (Directory.Exists(raw))
			{
				foreach (string name in ArcintBaseNames)
				{
					foreach (string leaf in new[] { name, name + ".exe" })
					{
						string exe = Path.Combine(raw, leaf);
						if (File.Exists(exe))
						{
							return exe;
						}
						foreach (string sub in new[] { "bin", "build", "apps" })
						{
							string candidate = Path.Combine(raw, sub, leaf);
							if (File.Exists(candidate))
							{
								return candidate;
							}
						}
					}
				}
				return null;
			}
			if (File.Exists(raw))
			{
				return raw;
			}
			if (File.Exists(raw + ".exe"))
			{
				return raw + ".exe";
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>按引擎类型定位服务端可执行文件（BuildCmd/校验共用）。</summary>
	public static string? FindEngineServeExe(string dir, string engineKind)
	{
		return engineKind switch
		{
			"arcint" => FindArcintExe(dir),
			_ => FindLlamaServerExe(dir),
		};
	}

	public static string DetectBackend(string dir)
	{
		try
		{
			string? exe = FindLlamaServerExe(dir);
			string probe = exe != null ? Path.GetDirectoryName(exe)! : (dir ?? "").Trim().Trim('"');
			if (!string.IsNullOrEmpty(probe) && Directory.Exists(probe))
			{
				if (File.Exists(Path.Combine(probe, "ggml-hip.dll")) || File.Exists(Path.Combine(probe, "rocm_kpack.dll")))
				{
					return "ROCm";
				}
				if (File.Exists(Path.Combine(probe, "ggml-cuda.dll")) || Directory.GetFiles(probe, "cudart64*.dll").Length > 0)
				{
					return "CUDA";
				}
				if (File.Exists(Path.Combine(probe, "ggml-vulkan.dll")))
				{
					return "Vulkan";
				}
				// 2026-12-06 补 SYCL（对齐 Linux toolchain._BACKEND_LIBS 的 libggml-sycl）：
				// 探测不到 SYCL 会让 SYCL 目录在更新时落到「按显卡/手选」的非严格口径
				if (File.Exists(Path.Combine(probe, "ggml-sycl.dll")) || File.Exists(Path.Combine(probe, "libsycl-proxy.dll")))
				{
					return "SYCL";
				}
			}
		}
		catch
		{
		}
		return "CPU";
	}

	/// <summary>
	/// 更新链用的后端探测：把 DetectBackend 的展示值映射成取包 token（小写 rocm/cuda/vulkan/sycl），
	/// 探不到（CPU 构建、空目录、旧配置）返回 ""。
	/// 2026-12-05 Linux 真机事故回移（2026-12-06 双端审查）：装了 ROCm 的目录，方案后端为空时 AMD
	/// 自动后端是 vulkan，「检查更新/更新」按 vulkan 挑包并用它整目录覆盖 ROCm 安装。已装目录取包必须
	/// 以目录里实际装的后端为准（非空 → strict 锁定该后端）；只有探不到才回落方案后端（允许回退）。
	/// 对齐 Linux toolchain.detect_backend / update_backend。
	/// </summary>
	public static string DetectedUpdateBackend(string dir)
	{
		string d = DetectBackend(dir).Trim().ToLowerInvariant();
		switch (d)
		{
			case "rocm":
			case "cuda":
			case "vulkan":
			case "sycl":
				return d;
			default:
				// "cpu"/未知 = 探测不到既定后端（Linux 侧返回 ""，同样按非严格口径回落）
				return "";
		}
	}

	/// <summary>严格闸门命中「该后端没有预编译包」时给用户的文案（对齐 Linux toolchain.py:721-723）。</summary>
	public static string StrictBackendMissMessage(string repo, string backend, string dir)
	{
		return "上游 " + repo + " 这版没有 " + backend + " 的预编译包。\n"
			+ "目标目录里装的就是 " + backend + " 构建：\n  " + (string.IsNullOrWhiteSpace(dir) ? "(未设置目录)" : dir)
			+ "\n已禁止回退成别的后端的包去覆盖它（那等于换掉你的安装）；本次不更新。\n\n"
			+ "等上游出这个后端的包，或在「Llama 后端」里手动换成你想装的后端后用「＋ 安装新变体」另装一份"
			+ "（不要直接覆盖现有目录）。";
	}

	/// <summary>
	/// 与 v 指向同一目录（realpath）的**其它**变体名。
	/// 2026-12-06 回移 Linux main.py:1566-1585 _dir_shared_with：同一目录被多个变体登记时，
	/// 「更新变体 A」实际把 B、C 的程序也一起换了——落盘前必须点明并拒绝，不替用户猜哪个才是要更新的。
	/// Windows 路径大小写不敏感，realpath 用 Path.GetFullPath 归一（含尾部分隔符与 \.\ 段）。
	/// </summary>
	public static List<string> VariantsSharingDir(List<Models.LlamaVariant>? variants, Models.LlamaVariant? self, string dir)
	{
		List<string> outNames = new List<string>();
		string p = Toolchain.NormalizeDir(dir);
		if (p.Length == 0 || variants == null)
		{
			return outNames;
		}
		string? rp = RealPath(p);
		if (rp == null)
		{
			return outNames;
		}
		foreach (Models.LlamaVariant x in variants)
		{
			if (ReferenceEquals(x, self))
			{
				continue;
			}
			string xd = Toolchain.NormalizeDir(x.Dir);
			if (xd.Length == 0)
			{
				continue;
			}
			string? xr = RealPath(xd);
			if (xr != null && string.Equals(xr, rp, StringComparison.OrdinalIgnoreCase))
			{
				outNames.Add(string.IsNullOrWhiteSpace(x.Name) ? "?" : x.Name);
			}
		}
		return outNames;
	}

	/// <summary>Path.GetFullPath 的安全包装（非法/超长路径返回 null）。</summary>
	private static string? RealPath(string p)
	{
		try
		{
			return Path.GetFullPath(p.TrimEnd('\\', '/'));
		}
		catch
		{
			return null;
		}
	}

	/// <summary>运行 llama-server --version，解析 build 号（如 10605）。失败返回 null。</summary>
	public static int? GetLocalLlamaBuild(string dir)
	{
		return GetLocalLlamaVersion(dir)?.build;
	}

	/// <summary>本地 llama-server 完整版本指纹：(build, commit 短哈希, fork 前缀)。
	/// commit 取 "commit XXXXXXXXX" 段前 6 位；prefix 现阶段只能从 build 差异与运行时指纹推断，
	/// 这里恒为 null（tag 前缀是远端属性，本地输出不含）。</summary>
	public static (int build, string commit, string? prefix)? GetLocalLlamaVersion(string dir)
	{
		try
		{
			string? exe = FindLlamaServerExe(dir);
			if (exe == null)
			{
				return null;
			}
			// 统一走 ProcessRunner：内部同时异步读两流并带 8s 超时，避免“先读后等”让超时失效。
			ProcessResult result = ProcessRunner.Run(exe, new[] { "--version" }, 8000);
			if (!result.Started)
			{
				return null;
			}
			string output = result.StdOut + result.StdErr;
			Match m = Regex.Match(output, @"build\s+(\d+)", RegexOptions.IgnoreCase);
			if (!m.Success)
			{
				return null;
			}
			Match cm = Regex.Match(output, @"commit\s+([0-9a-fA-F]{6,})", RegexOptions.IgnoreCase);
			string commit = cm.Success ? cm.Groups[1].Value[..6].ToLowerInvariant() : "";
			return (int.Parse(m.Groups[1].Value), commit, null);
		}
		catch
		{
			return null;
		}
	}

	/// <summary>目录内运行时套件混装指纹：同族 DLL 出现两个版本号才算混装
	/// （2026-11-29 prism 事故的实证形态：sycl8.dll + sycl9.dll 并存 / mkl_core.2 + mkl_core.3 并存）。
	/// syclN 与 mklN 并存是 SYCL 包的正常组成，不算。返回混装族描述（如 "sycl8 + sycl9"），空=干净。</summary>
	public static List<string> RuntimeSuites(string dir)
	{
		var syclVers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
		var mklVers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
		try
		{
			string? exe = FindLlamaServerExe(dir);
			string probe = exe != null ? Path.GetDirectoryName(exe)! : (dir ?? "").Trim().Trim('"');
			if (string.IsNullOrEmpty(probe) || !Directory.Exists(probe))
			{
				return new List<string>();
			}
			foreach (string f in Directory.GetFiles(probe, "*.dll"))
			{
				string n = Path.GetFileName(f);
				Match m = Regex.Match(n, @"^sycl(\d+)\.dll$", RegexOptions.IgnoreCase);
				if (m.Success)
				{
					syclVers.Add("sycl" + m.Groups[1].Value);
					continue;
				}
				m = Regex.Match(n, @"^mkl_core\.(\d+)\.dll$", RegexOptions.IgnoreCase);
				if (m.Success)
				{
					mklVers.Add("mkl" + m.Groups[1].Value);
				}
			}
		}
		catch
		{
		}
		// 只有同族出现 ≥2 个版本才是混装; 跨族并存(sycl9+mkl3)是 SYCL 包的正常形态
		var mixed = new List<string>();
		if (syclVers.Count > 1)
		{
			mixed.Add(string.Join(" + ", syclVers));
		}
		if (mklVers.Count > 1)
		{
			mixed.Add(string.Join(" + ", mklVers));
		}
		return mixed;
	}

	/// <summary>血缘预检（2026-11-29 prism 事故层3）：localPrefix = 目录现有构建的 tag 前缀
	/// （变体记录 TagPrefix，未知传 null）。与本次 release 的 ForkPrefix 不一致 = 换来源，拒绝——
	/// 换来源必须走「＋安装新变体」装新目录，绝不覆盖解压出混合运行时。返回 null=通过，否则拒绝理由。</summary>
	public static string? LineageMismatch(string dir, LlamaReleaseInfo release, string? localPrefix)
	{
		var localSuites = RuntimeSuites(dir);
		if (localSuites.Count > 0)
		{
			return "目录内已存在混装运行时（" + string.Join("；", localSuites)
				+ "）——上一次更新可能已混装。请清空该目录后用「＋ 安装新变体」重新安装，本次更新拒绝在混装目录上继续。";
		}
		string want = (release.ForkPrefix ?? "").ToLowerInvariant();
		string have = (localPrefix ?? "").ToLowerInvariant();
		// 两侧都未知（首次安装/旧配置没记录）→ 放行，交给装后校验; 已知且不同 → 拒绝
		if (localPrefix == null || (have == want))
		{
			return null;
		}
		var local = GetLocalLlamaVersion(dir);
		string haveDesc = local != null
			? "build " + local.Value.build + (string.IsNullOrEmpty(local.Value.commit) ? "" : "（" + local.Value.commit + "）")
			: (string.IsNullOrEmpty(have) ? "官方" : have.TrimEnd('-')) + " 构建";
		string wantDesc = (string.IsNullOrEmpty(want) ? "官方" : want.TrimEnd('-')) + " " + release.Tag;
		return $"换来源保护：目录当前是 {haveDesc} 的「{(string.IsNullOrEmpty(have) ? "ggml-org" : have.TrimEnd('-'))}」来源构建，本次更新来自 {wantDesc}。\n" +
			"不同来源的二进制覆盖更新会留下两套运行时与不配套的工具（2026-11-29 prism 事故即此形态）。如确要换来源，请用「＋ 安装新变体」安装到新目录，或先清空本目录。";
	}

	/// <summary>
	/// 查询 llama.cpp 最新可更新版本。
	/// llama.cpp 的 release 结构：
	///  - 稳定版标签（v0.4.0）本身没有二进制，只有 nightly-tag.txt 指向对应的 bNNNNN 构建；
	///  - 真正含预编译二进制的 release 是 bNNNNN（GitHub 标记为 prerelease）。
	/// 因此优先读 stable release 的 nightly-tag.txt → 定位稳定构建资产；
	/// 失败时回退扫描最近 releases 列表取最新 bNNNNN（滚动构建）。
	/// 非严格入口（安装新变体等「目录里还没有既定后端」的场景）：允许 BackendChoice 的回退链。
	/// </summary>
	public static LlamaReleaseInfo? FetchLatestLlamaRelease(string repo = "ggml-org/llama.cpp", string backend = "vulkan", int? localBuild = null, string expectedPrefix = null)
	{
		bool _unused;
		return FetchLatestLlamaRelease(repo, backend, localBuild, expectedPrefix, false, out _unused);
	}

	/// <summary>
	/// 严格取包入口（2026-12-05 Linux 真机事故回移，2026-12-06 双端审查）：目标目录里已经装了 X 后端
	/// （DetectBackend 探得到）时，检查更新/更新只能按 X 取包——上游那版没有 X 的预编译包就判定「不更新」，
	/// 绝不回退成别的后端的包去整目录覆盖（ROCm 安装被 Vulkan 包换掉即此事故）。
	/// strictBackendMiss：true = release 查到了、但该后端没有可用资产（与网络不通区分开，调用方据此给专门文案）。
	/// </summary>
	public static LlamaReleaseInfo? FetchLatestLlamaRelease(string repo, string backend, int? localBuild, string expectedPrefix, bool strictBackend, out bool strictBackendMiss)
	{
		strictBackendMiss = false;
		bool releasesSeen = false;
		// 1) 稳定版：latest release 里读 nightly-tag.txt
		try
		{
			string? latestJson = HttpGetRace($"https://api.github.com/repos/{repo}/releases/latest", 10);
			if (latestJson != null)
			{
				releasesSeen = true;
				using (JsonDocument doc = JsonDocument.Parse(latestJson))
				{
					JsonElement root = doc.RootElement;
					string stableTag = root.TryGetProperty("tag_name", out JsonElement se) ? se.GetString() ?? "" : "";
						// 稳定版已比本地新：latest 的资产本身就是答案，跳过 nightly 追链（省 2 个请求，
					// 其中 1 个是整份 release JSON 的重复下载）。安装变体路径不传 localBuild（恒追最新 nightly）。
					int? tagBuildEarly = ParseBuildFromTag(stableTag);
					if (localBuild.HasValue && tagBuildEarly.HasValue && tagBuildEarly.Value > localBuild.Value
						&& PrefixOk(stableTag, expectedPrefix))
					{
						LlamaReleaseInfo? ri = BuildFromReleaseJson(root, tagBuildEarly.Value, backend, strictBackend);
						if (ri != null)
						{
							ri.StableVersion = stableTag;
							ri.ForkPrefix = ForkPrefixOfTag(stableTag) ?? "";
							return ri;
						}
					}
					string? nightlyUrl = null;
					if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
					{
						foreach (JsonElement a in assets.EnumerateArray())
						{
							string name = a.TryGetProperty("name", out JsonElement ne) ? ne.GetString() ?? "" : "";
							if (string.Equals(name, "nightly-tag.txt", StringComparison.OrdinalIgnoreCase))
							{
								nightlyUrl = a.TryGetProperty("browser_download_url", out JsonElement ue) ? ue.GetString() : null;
								break;
							}
						}
					}
						if (!string.IsNullOrEmpty(nightlyUrl))
					{
						string content = HttpGetRace(nightlyUrl, 10) ?? "";
						int? build = ParseBuildFromTag(content.Trim());
						if (build != null && PrefixOk(content.Trim(), expectedPrefix))
						{
							LlamaReleaseInfo? ri = FetchBuildRelease(build.Value, repo, backend, strictBackend);
							if (ri != null)
							{
								ri.StableVersion = stableTag;
								ri.ForkPrefix = ForkPrefixOfTag(ri.Tag) ?? ForkPrefixOfTag(content.Trim()) ?? "";
								return ri;
							}
						}
					}
					// 无 nightly-tag 资产的分支(如 PrismML): latest 的 tag 内嵌 build, 直接用其资产
					int? tagBuild = ParseBuildFromTag(stableTag);
					if (tagBuild != null && PrefixOk(stableTag, expectedPrefix))
					{
						LlamaReleaseInfo? ri = BuildFromReleaseJson(root, tagBuild.Value, backend, strictBackend);
						if (ri != null)
						{
							ri.StableVersion = stableTag;
							ri.ForkPrefix = ForkPrefixOfTag(stableTag) ?? "";
							return ri;
						}
					}
				}
			}
		}
		catch
		{
		}

		// 2) 回退：滚动构建（最新 bNNNNN）
		try
		{
			string? listJson = HttpGetRace($"https://api.github.com/repos/{repo}/releases?per_page=20", 10);
			if (listJson != null)
			{
				releasesSeen = true;
				using (JsonDocument doc = JsonDocument.Parse(listJson))
				{
					foreach (JsonElement r in doc.RootElement.EnumerateArray())
					{
						string tag = r.TryGetProperty("tag_name", out JsonElement te) ? te.GetString() ?? "" : "";
						// 滚动扫描用严格形态: 纯 bNNNNN 或 内嵌build+hex短哈希(PrismML 形态);
						// 宽松解析会把 topic-b12345-fix 之类普通 tag 误判成 build
						Match sm = Regex.Match(tag, @"^(?:b(\d+)$|^[A-Za-z0-9_-]*b(\d{3,})-[0-9a-fA-F]{6,}$)");
						int? build = sm.Success && int.TryParse(sm.Groups[1].Success ? sm.Groups[1].Value : sm.Groups[2].Value, out int sb2) ? sb2 : null;
						if (build == null)
						{
							continue;
						}
						// 血缘过滤: 前缀与期望不符的候选直接跳过(2026-11-29 prism 混装事故——形态校验
						// 不校来源, fork tag 与官方 tag 都能命中同一份列表)
						if (!PrefixOk(tag, expectedPrefix))
						{
							continue;
						}
						LlamaReleaseInfo? ri = BuildFromReleaseJson(r, build.Value, backend, strictBackend);
						if (ri != null)
						{
							ri.ForkPrefix = ForkPrefixOfTag(tag) ?? "";
							return ri;
						}
					}
				}
			}
		}
		catch
		{
		}
		// 严格模式且 release 确实查到了(网络是通的) → 缺的就是这个后端的包, 告诉调用方别报"网络不通"
		strictBackendMiss = strictBackend && releasesSeen;
		return null;
	}

	/// <summary>血缘过滤: 期望前缀为 null/空 = 官方形态，候选必须是官方 bNNNNN；
	/// 期望前缀非空 = 候选 tag 必须以该 fork 前缀开头。形态外的 tag（稳定标签等）一律不匹配。
	/// 2026-11-29 prism 混装事故的层1防线：形态校验不校来源，fork 目录点更新拿到上游 bNNNNN
	/// 会把两套运行时混进同一目录。</summary>
	private static bool PrefixOk(string tag, string expectedPrefix)
	{
		if (string.IsNullOrEmpty(expectedPrefix))
		{
			// 期望官方: 纯 bNNNNN 或纯数字才算
			return Regex.IsMatch((tag ?? "").Trim(), @"^(?:b\d+|\d+)$", RegexOptions.IgnoreCase);
		}
		if (expectedPrefix == "?")
		{
			// 任意 fork 前缀但排除官方形态（TagPrefix 未记录的非官方仓库）
			return ForkPrefixOfTag(tag) is string p && p.Length > 0;
		}
		string? p2 = ForkPrefixOfTag(tag);
		return p2 != null && string.Equals(p2, expectedPrefix, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>按 bNNNNN 标签拉取对应 release 并解析 Windows 预编译资产。
	/// strictBackend=true 时只按该后端取包（无跨后端回退），见 BuildFromReleaseJson。</summary>
	private static LlamaReleaseInfo? FetchBuildRelease(int build, string repo, string backend = "vulkan", bool strictBackend = false, string expectedPrefix = null)
	{
		// nightly-tag 链给的 build 对应官方 bNNNNN 形态 tag; fork 仓库 nightly 内容也应是
		// PrefixOk 已验证过的形态——按期望前缀拼 tag 名
		string tagName = string.IsNullOrEmpty(expectedPrefix) ? "b" + build : expectedPrefix + "b" + build;
		string? json = HttpGetRace($"https://api.github.com/repos/{repo}/releases/tags/{Uri.EscapeDataString(tagName)}", 10);
		if (json == null)
		{
			return null;
		}
		using (JsonDocument doc = JsonDocument.Parse(json))
		{
			LlamaReleaseInfo? ri = BuildFromReleaseJson(doc.RootElement, build, backend, strictBackend);
			if (ri != null)
			{
				ri.ForkPrefix = ForkPrefixOfTag(ri.Tag) ?? expectedPrefix ?? "";
			}
			return ri;
		}
	}

	private static LlamaReleaseInfo? BuildFromReleaseJson(JsonElement release, int build, string backend = "vulkan", bool strictBackend = false)
	{
		string tag = release.TryGetProperty("tag_name", out JsonElement te) ? te.GetString() ?? ("b" + build) : ("b" + build);
		// 收集全部 Windows x64 预编译主包候选（排除 cudart 纯运行库与 arm64）
		var cands = new List<(string, string, string)>();
		var sizes = new Dictionary<string, long>();
		Dictionary<string, string> digests = new(StringComparer.OrdinalIgnoreCase);
		if (release.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement a in assets.EnumerateArray())
			{
				string name = a.TryGetProperty("name", out JsonElement ne) ? ne.GetString() ?? "" : "";
				string url = a.TryGetProperty("browser_download_url", out JsonElement ue) ? ue.GetString() ?? "" : "";
				if (!IsSafeAssetName(name))
				{
					if (name.Length > 0)
					{
						AppLog.WriteError($"UpdateService.BuildFromReleaseJson: 资产名形态非法, 已跳过: {name}");
					}
					continue;
				}
				if (!name.Contains("-bin-win-") || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				if (name.Contains("cudart", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				if (!name.Contains("x64", StringComparison.OrdinalIgnoreCase) || name.Contains("arm64", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				long aSize = a.TryGetProperty("size", out JsonElement se2) && se2.ValueKind == JsonValueKind.Number ? se2.GetInt64() : 0;
				string aDigest = a.TryGetProperty("digest", out JsonElement de2) && de2.ValueKind == JsonValueKind.String ? de2.GetString() ?? "" : "";
				cands.Add((name, url, aDigest));
				sizes[name] = aSize;
				digests[name] = aDigest;
			}
		}
		// 按后端挑预编译包: CUDA 取版本号最高的 cuda-X.Y-x64; 其余按 BackendChoice 的 token 链逐级回退。
		// 后端可以是方案里显式选的(自动/vulkan/rocm/cuda/sycl), 也可以是按显卡厂商自动探测的。
		// 2026-12-06 回移 Linux 的 strict 闸门（2026-12-05 真机事故）: 目标目录里已经装了某后端时
		// (strictBackend=true, 由 DetectedUpdateBackend 探测决定), 链换成 BackendChoice.StrictTokens
		// ——只有该后端自己的 token, 没有 vulkan/cpu 这些跨后端回退, 下面的 cands[0] 兜底也必须跳过。
		// 否则「装的是 ROCm、自动后端是 vulkan」的目录会被 Vulkan 包整目录覆盖（等于换掉用户的安装）。
		(string name, string url, string digest)? chosen = (backend == "cuda") ? PickCudaAsset(cands) : null;
		string[] chain = strictBackend ? BackendChoice.StrictTokens(backend) : BackendChoice.FallbackTokens(backend);
		for (int ci = 0; ci < chain.Length && chosen == null; ci++)
		{
			chosen = PickAsset(cands, chain[ci]);
		}
		if (!strictBackend)
		{
			chosen ??= cands.Count > 0 ? cands[0] : null;
		}
		if (chosen == null)
		{
			if (strictBackend)
			{
				AppLog.WriteError($"UpdateService.BuildFromReleaseJson: 严格模式(tag={tag}, 后端={backend})在该 release 的 "
					+ cands.Count + " 个 win-x64 候选里没有该后端的预编译包, 已按闸门拒绝回退成别的后端");
			}
			return null;
		}
		// SYCL 基包配对（2026-11-29 prism 事故层5）: 官方 win-sycl 包只含 SYCL 后端+运行库，
		// 必须覆盖在同 release 的 bin-win-cpu-x64 包之上才是完整程序。此前单包逻辑装出的
		// SYCL 目录缺全部工具 exe。CUDA 的 cudart 配对不适用此逻辑（cudart 已单独处理）。
		string cpuBaseName = "";
		string cpuBaseUrl = "";
		long cpuBaseSize = 0;
		string cpuBaseDigest = "";
		if (chosen.Value.name.Contains("-bin-win-sycl-", StringComparison.OrdinalIgnoreCase))
		{
			string wantCpu = Regex.Replace(chosen.Value.name, @"-bin-win-sycl-", "-bin-win-cpu-", RegexOptions.IgnoreCase);
			if (release.TryGetProperty("assets", out JsonElement assets3) && assets3.ValueKind == JsonValueKind.Array)
			{
				foreach (JsonElement a in assets3.EnumerateArray())
				{
					string name = a.TryGetProperty("name", out JsonElement ne3) ? ne3.GetString() ?? "" : "";
					if (!IsSafeAssetName(name) || !string.Equals(name, wantCpu, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
					cpuBaseUrl = a.TryGetProperty("browser_download_url", out JsonElement ue3) ? ue3.GetString() ?? "" : "";
					cpuBaseName = name;
					if (a.TryGetProperty("size", out JsonElement se4) && se4.ValueKind == JsonValueKind.Number)
					{
						cpuBaseSize = se4.GetInt64();
					}
					cpuBaseDigest = a.TryGetProperty("digest", out JsonElement de4) && de4.ValueKind == JsonValueKind.String ? de4.GetString() ?? "" : "";
					break;
				}
			}
			if (string.IsNullOrEmpty(cpuBaseUrl))
			{
				AppLog.WriteError($"UpdateService.BuildFromReleaseJson: 选中 SYCL 包 {chosen.Value.name} 但同 release 无对应 CPU 基包({wantCpu})——该 release 的 SYCL 资产不完整, 拒绝");
				return null;
			}
		}
		// CUDA 主包按 cuda-X.Y 版本号配对 cudart 运行库
		string cudartName = "";
		string cudartUrl = "";
		Match cv = Regex.Match(chosen.Value.name, @"cuda-([\d.]+)-x64", RegexOptions.IgnoreCase);
		if (cv.Success && release.TryGetProperty("assets", out JsonElement assets2) && assets2.ValueKind == JsonValueKind.Array)
		{
			string want = "cudart-llama-bin-win-cuda-" + cv.Groups[1].Value + "-x64.zip";
			foreach (JsonElement a in assets2.EnumerateArray())
			{
				string name = a.TryGetProperty("name", out JsonElement ne2) ? ne2.GetString() ?? "" : "";
				if (!IsSafeAssetName(name))
				{
					continue;
				}
				if (a.TryGetProperty("size", out JsonElement se3) && se3.ValueKind == JsonValueKind.Number)
				{
					sizes[name] = se3.GetInt64();
				}
				if (string.Equals(name, want, StringComparison.OrdinalIgnoreCase))
				{
					cudartName = name;
					cudartUrl = a.TryGetProperty("browser_download_url", out JsonElement ue2) ? ue2.GetString() ?? "" : "";
					break;
				}
			}
		}
		sizes.TryGetValue(chosen.Value.name, out long chosenSz);
		sizes.TryGetValue(cudartName, out long cudartSz);
		string chosenDigest = digests.TryGetValue(chosen.Value.name, out var cd) ? cd : "";
		string cudartDigest = cudartName.Length > 0 && digests.TryGetValue(cudartName, out var cdd) ? cdd : "";
		return new LlamaReleaseInfo { Tag = tag, Build = build, AssetName = chosen.Value.name, AssetUrl = chosen.Value.url, Size = chosenSz, CudartName = cudartName, CudartUrl = cudartUrl, CudartSize = cudartSz, Digest = chosenDigest, CudartDigest = cudartDigest, CpuBaseName = cpuBaseName, CpuBaseUrl = cpuBaseUrl, CpuBaseSize = cpuBaseSize, CpuBaseDigest = cpuBaseDigest };
	}

	private static (string name, string url, string digest)? PickAsset(List<(string name, string url, string digest)> cands, string token)
	{
		foreach (var c in cands)
		{
			if (c.name.Contains(token, StringComparison.OrdinalIgnoreCase))
			{
				return c;
			}
		}
		return null;
	}

	private static (string name, string url, string digest)? PickCudaAsset(List<(string name, string url, string digest)> cands)
	{
		(string name, string url, string digest)? best = null;
		Version bestV = new Version(0, 0);
		foreach (var c in cands)
		{
			Match m = Regex.Match(c.name, @"cuda-([\d.]+)-x64", RegexOptions.IgnoreCase);
			if (!m.Success)
			{
				continue;
			}
			if (Version.TryParse(m.Groups[1].Value, out Version? v) && v > bestV)
			{
				bestV = v;
				best = c;
			}
		}
		return best;
	}

	private static string? HttpGetString(string url, int timeoutSec = 30)
	{
		// 直连 + GitHub 代理镜像；部分网络只封锁 api.github.com，镜像可直接透传 JSON。
		List<string> candidates = new() { url };
		if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase))
		{
			candidates.Add("https://gh-proxy.com/" + url);
			candidates.Add("https://ghfast.top/" + url);
		}
		foreach (string candidate in candidates)
		{
			for (int attempt = 0; attempt < 2; attempt++)
			{
				try
				{
					using CancellationTokenSource cts = new(TimeSpan.FromSeconds(timeoutSec));
					using HttpRequestMessage req = new(HttpMethod.Get, candidate);
					req.Headers.TryAddWithoutValidation("User-Agent", "LlamaDSH_Launcher");
					using HttpResponseMessage resp = Http.Send(req, cts.Token);
					if (!resp.IsSuccessStatusCode)
					{
						break;
					}
					return resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
				}
				catch
				{
					if (attempt == 0)
					{
						System.Threading.Thread.Sleep(400);
					}
				}
			}
		}
		return null;
	}

	/// <summary>只走直连的 GET(不试镜像), 用于把 GitHub 元数据锚定到官方源。</summary>
	private static string? HttpGetStringDirect(string url, int timeoutSec = 15)
	{
		try
		{
			using CancellationTokenSource cts = new(TimeSpan.FromSeconds(timeoutSec));
			using HttpRequestMessage req = new(HttpMethod.Get, url);
			req.Headers.TryAddWithoutValidation("User-Agent", "LlamaDSH_Launcher");
			using HttpResponseMessage resp = Http.Send(req, cts.Token);
			if (!resp.IsSuccessStatusCode)
			{
				return null;
			}
			return resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
		}
		catch
		{
			return null;
		}
	}

	/// <summary>仓库是否明确「没有 GitHub Releases」（releases/latest 回 404——源码 fork 的常态）。
	/// 只在检查更新拿不到结果时用来给用户分叉提示：无 release → 引导 git 更新；否则才是网络/限流。
	/// 直连优先，传输类失败再逐个试镜像（直连可能被 TLS 重置，镜像能拿到真实状态码）；
	/// 任何候选明确 404 即 true，明确 200 即 false，全部传输失败/其它 4xx5xx → false（判不了，
	/// 落回网络问题分支，不误引导）。与 Linux 版 toolchain.repo_has_no_releases 同语义。</summary>
	public static bool RepoHasNoReleases(string repo, int timeoutSec = 8)
	{
		string url = $"https://api.github.com/repos/{repo}/releases/latest";
		foreach (string cand in new[] { url, "https://gh-proxy.com/" + url, "https://ghfast.top/" + url })
		{
			try
			{
				using HttpRequestMessage req = new(HttpMethod.Get, cand);
				req.Headers.TryAddWithoutValidation("User-Agent", "LlamaDSH_Launcher");
				using CancellationTokenSource cts = new(TimeSpan.FromSeconds(timeoutSec));
				using HttpResponseMessage resp = Http.Send(req, cts.Token);
				if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
				{
					return true;
				}
				if (resp.IsSuccessStatusCode)
				{
					return false;
				}
			}
			catch
			{
				// 传输类失败: 换下一个候选
			}
		}
		return false;
	}

	/// <summary>并行竞速直连与镜像：谁先返回 200 用谁。串行重试梯在网络坏时是
	/// 直连×2 + 每个镜像×2 的顺序烧超时（最坏 ~60s/请求、检查三个请求最坏 ~180s）；
	/// 竞速后单请求最坏=单次超时，直连可用时仍以直连快为先到者。整体 timeoutSec 兜底封顶。</summary>
	private static string? HttpGetRace(string url, int timeoutSec = 10)
	{
		List<string> candidates = new() { url };
		if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase))
		{
			candidates.Add("https://gh-proxy.com/" + url);
			candidates.Add("https://ghfast.top/" + url);
		}
		if (candidates.Count == 1)
		{
			return HttpGetString(url, timeoutSec);
		}
		string? first = null;
		try
		{
			using CancellationTokenSource race = new(TimeSpan.FromSeconds(timeoutSec));
			List<Task<string?>> tasks = new();
			foreach (string candidate in candidates)
			{
				tasks.Add(Task.Run<string?>(delegate
				{
					try
					{
						using HttpRequestMessage req = new(HttpMethod.Get, candidate);
						req.Headers.TryAddWithoutValidation("User-Agent", "LlamaDSH_Launcher");
						using HttpResponseMessage resp = Http.Send(req, race.Token);
						if (!resp.IsSuccessStatusCode)
						{
							return null;
						}
						return resp.Content.ReadAsStringAsync(race.Token).GetAwaiter().GetResult();
					}
					catch
					{
						return null;
					}
				}));
			}
			try
			{
				while (first == null && tasks.Any(t => !t.IsCompleted))
				{
					int idx = Task.WaitAny(tasks.Cast<Task>().ToArray(), race.Token);
					Task<string?> t = tasks[idx];
					if (t.Status == TaskStatus.RanToCompletion && !string.IsNullOrEmpty(t.Result))
					{
						first = t.Result;
					}
					else
					{
						if (t.IsFaulted)
						{
							_ = t.Exception; // 观察异常，避免 UnobservedTaskException
						}
						tasks.RemoveAll(x => x.IsCompleted);
					}
				}
			}
			catch (OperationCanceledException)
			{
			}
			finally
			{
				race.Cancel(); // 落选者立刻停手，不留悬空连接
			}
		}
		catch (ObjectDisposedException)
		{
		}
		return first;
	}

	/// <summary>
	/// 从 AssetUrl(github.com/&lt;owner&gt;/&lt;repo&gt;/releases/download/&lt;tag&gt;/&lt;asset&gt;)反推 API 地址,
	/// 直连 GitHub 取主包与 cudart 的 digest 覆盖镜像通道的值; 直连失败保持原状。
	/// </summary>
	private static void AnchorReleaseDigests(LlamaReleaseInfo release)
	{
		try
		{
			Uri? u;
			try
			{
				u = new Uri(release.AssetUrl);
			}
			catch
			{
				return;
			}
			if (!string.Equals(u.Host, "github.com", StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			string[] segs = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
			if (segs.Length < 5 || !string.Equals(segs[2], "releases", StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(segs[3], "download", StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			string api = $"https://api.github.com/repos/{segs[0]}/{segs[1]}/releases/tags/{Uri.EscapeDataString(segs[4])}";
			string? json = HttpGetStringDirect(api, 15);
			if (json == null)
			{
				AppLog.WriteInfo("UpdateService.AnchorReleaseDigests: 直连 api.github.com 不可达, 沿用当前通道摘要(可能来自镜像)。");
				return;
			}
			using JsonDocument doc = JsonDocument.Parse(json);
			if (!doc.RootElement.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
			{
				return;
			}
			foreach (JsonElement a in assets.EnumerateArray())
			{
				string name = a.TryGetProperty("name", out JsonElement ne) ? ne.GetString() ?? "" : "";
				string dig = a.TryGetProperty("digest", out JsonElement de) && de.ValueKind == JsonValueKind.String ? de.GetString() ?? "" : "";
				if (dig.Length == 0)
				{
					continue;
				}
				if (string.Equals(name, release.AssetName, StringComparison.OrdinalIgnoreCase))
				{
					if (release.Digest.Length > 0 && !string.Equals(dig, release.Digest, StringComparison.OrdinalIgnoreCase))
					{
						AppLog.WriteError($"UpdateService.AnchorReleaseDigests: {name} 的摘要与直连 GitHub 不一致(镜像可疑), 以直连为准。");
					}
					release.Digest = dig;
				}
				else if (release.CudartName.Length > 0 && string.Equals(name, release.CudartName, StringComparison.OrdinalIgnoreCase))
				{
					release.CudartDigest = dig;
				}
			}
		}
		catch (Exception ex)
		{
			AppLog.WriteError("UpdateService.AnchorReleaseDigests 异常: " + ex.Message);
		}
	}

	private static int? ParseBuildFromTag(string tag)
	{
		string t = (tag ?? "").Trim();
		Match m = Regex.Match(t, @"^b(\d+)$", RegexOptions.IgnoreCase);
		if (m.Success && int.TryParse(m.Groups[1].Value, out int build))
		{
			return build;
		}
		// 兼容纯数字内容（如 nightly-tag.txt 只写 10809）
		m = Regex.Match(t, @"^(\d+)$");
		if (m.Success && int.TryParse(m.Groups[1].Value, out build))
		{
			return build;
		}
		// 分支 tag 内嵌 build 号（如 PrismML 的 prism-b10831-9d9efea → 10831）
		m = Regex.Match(t, @"b(\d{3,})", RegexOptions.IgnoreCase);
		if (m.Success && int.TryParse(m.Groups[1].Value, out build))
		{
			return build;
		}
		return null;
	}

	/// <summary>提取 tag 的 fork 前缀：prism-b12232-f702476 → "prism-"；纯 bNNNNN/纯数字 → ""（官方形态）。
	/// 形态之外的 tag（v0.4.0 稳定标签等）返回 null（无血缘信息）。血缘校验的比对单位。</summary>
	public static string? ForkPrefixOfTag(string tag)
	{
		string t = (tag ?? "").Trim();
		if (Regex.IsMatch(t, @"^b\d+$", RegexOptions.IgnoreCase) || Regex.IsMatch(t, @"^\d+$"))
		{
			return "";
		}
		// 先锚定尾部 bNNNN(-suffix)?，再截其前的 fork 段——前缀组带 '-' 字符类时会回吞吃掉 bNNNN
		Match m = Regex.Match(t, @"-?b(\d{3,})(?:-[0-9a-zA-Z]{1,})?$", RegexOptions.IgnoreCase);
		if (!m.Success)
		{
			return null;
		}
		string prefix = t[..m.Index].TrimEnd('-').Trim();
		if (prefix.Length == 0 || !char.IsLetter(prefix[0]))
		{
			return null;
		}
		return prefix.ToLowerInvariant() + "-";
	}

	/// <summary>下载 llama.cpp 预编译 zip 并覆盖到目标目录（最小更新：只换二进制，不碰模型）。
	/// hooks 可选：进度/日志/取消（见 LlamaUpdateHooks）。</summary>
	public static async Task<(bool ok, string message)> ApplyLlamaUpdateAsync(string dir, LlamaReleaseInfo release, LlamaUpdateHooks? hooks = null, string? localPrefix = null)
	{
		// 单飞互斥: 0→1 抢占失败=已有任务(主窗口/管理窗口共用)。装器双写同一目录会交错出混合二进制,
		// 顶部的 exe FileShare 检查只拦"运行中的 llama-server", 拦不住另一路安装器, 必须在此拦。
		if (Interlocked.CompareExchange(ref _activeDownloads, 1, 0) != 0)
		{
			return (false, "已有 llama.cpp 下载/安装任务进行中, 请等待其完成或取消后再试。");
		}
		try
		{
		try
		{
			string targetDir = (dir ?? "").Trim().Trim('"');
			if (!Directory.Exists(targetDir))
			{
				return (false, "llama.cpp 目录不存在: " + targetDir);
			}
			// 血缘预检（2026-11-29 prism 事故层3）：目录现有来源与本次 release 来源不同 = 换来源，
			// 覆盖更新会留两套运行时——直接拒绝。stage+swap 只保证「整目录换」，不裁决该不该换。
			// 记录没给 localPrefix 时从目录名补一层家族推导（prism-b12232… → "prism-"）：
			// 旧登记（防护前）没有血缘字段，纯按记录放行曾把官方包喂进 fork 目录（2026-12-01 实测）。
			if (localPrefix == null)
			{
				localPrefix = LlamaLineage.ForkFamilyPrefixFromName(Path.GetFileName(targetDir.TrimEnd('\\', '/')));
			}
			string? lineageBlock = LineageMismatch(targetDir, release, localPrefix);
			if (lineageBlock != null)
			{
				return (false, lineageBlock);
			}
			// 目标 exe 被占用(服务运行中)时提前失败, 避免复制到一半留下混合二进制
			string targetExe = Path.Combine(targetDir, "llama-server.exe");
			if (File.Exists(targetExe))
			{
				try
				{
					using (new FileStream(targetExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
					{
					}
				}
				catch
				{
					return (false, "目标 llama-server.exe 正在运行或被占用, 请先停止 Llama 服务再更新/安装。");
				}
			}
			Directory.CreateDirectory(UpdateTempRoot);
			// 磁盘空间预检: 主包 + cudart + 解压副本, 按 3 倍估
			long needBytes = Math.Max(release.Size * 3, 512L * 1024 * 1024);
			try
			{
				DriveInfo di = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(UpdateTempRoot))!);
				if (di.AvailableFreeSpace < needBytes)
				{
					return (false, $"磁盘空间不足: 需要约 {needBytes / 1048576.0:F0}MB, 剩余 {di.AvailableFreeSpace / 1048576.0:F0}MB ({di.Name})");
				}
			}
			catch
			{
			}
			// 纵深防御: 上游解析已白名单, 拼路径前再兜底一次(远端元数据不可信)
			if (!IsSafeAssetName(release.AssetName) || (!string.IsNullOrEmpty(release.CudartName) && !IsSafeAssetName(release.CudartName)))
			{
				return (false, "release 元数据含非法资产名, 已拒绝下载(路径穿越防护)。");
			}
			// 摘要锚定: release JSON 可能经镜像取得(镜像与载荷同源, 可自证一致)。
			// 这里尽力直连 api.github.com 复核一次; 直连不通则沿用现有摘要,
			// 摘要缺失时 DownloadAssetAsync 会 fail-closed(拒绝仅凭体积放行)。
			AnchorReleaseDigests(release);
			string zipPath = Path.Combine(UpdateTempRoot, release.AssetName);
			string extractDir = Path.Combine(UpdateTempRoot, "extract_" + release.Build);
			if (Directory.Exists(extractDir))
			{
				Directory.Delete(extractDir, true);
			}
			// 本轮产物定点清理: CleanupUpdateTemp 在自身 _activeDownloads=1 期间是空操作(总闸跳过),
			// 内部调用它等于不清理——装完/失败/取消都要靠这里把本轮 zip/解压目录立刻删掉
			void CleanThisRun()
			{
				try
				{
					if (File.Exists(zipPath))
					{
						File.Delete(zipPath);
					}
					if (Directory.Exists(extractDir))
					{
						Directory.Delete(extractDir, true);
					}
					string? cudartName = release.CudartName;
					if (!string.IsNullOrEmpty(cudartName))
					{
						string czip2 = Path.Combine(UpdateTempRoot, cudartName);
						string cext2 = Path.Combine(UpdateTempRoot, "extract_cudart_" + release.Build);
						if (File.Exists(czip2))
						{
							File.Delete(czip2);
						}
						if (Directory.Exists(cext2))
						{
							Directory.Delete(cext2, true);
						}
					}
				}
				catch
				{
				}
			}

			// 下载：直连 GitHub，失败依次尝试 ghproxy/ghfast 镜像
			string[] urls = new string[]
			{
				release.AssetUrl,
				"https://gh-proxy.com/" + release.AssetUrl,
				"https://ghfast.top/" + release.AssetUrl,
				"https://ghproxy.net/" + release.AssetUrl
			};
			hooks?.Log?.Invoke("开始下载 " + release.AssetName + (release.Size > 0 ? "（" + (release.Size / 1048576.0).ToString("F0") + "MB）" : ""));
			Stopwatch dlClock = Stopwatch.StartNew();
			(bool downloaded, bool cancelled) = await DownloadAssetAsync(urls, zipPath, release.Size, release.Digest, hooks);
			dlClock.Stop();
			if (cancelled)
			{
				hooks?.Log?.Invoke("下载已取消，临时文件已清理");
				return (false, "已取消");
			}
			if (!downloaded)
			{
				return (false, "下载 llama.cpp 预编译包失败（GitHub/镜像均不可达、文件过小、或该 release 资产无 sha256 摘要被安全策略拦截——详见 AppLog）");
			}
			hooks?.Log?.Invoke("下载完成 " + (release.Size / 1048576.0).ToString("F0") + "MB 用时 " + dlClock.Elapsed.TotalSeconds.ToString("F0") + "s（均速 " + (release.Size / 1048576.0 / Math.Max(dlClock.Elapsed.TotalSeconds, 0.1)).ToString("F1") + "MB/s）");

			// CUDA 主包需配套 cudart 运行库, 一并下载
			string? cudartDir = null;
			string cudartNote = "";
			if (!string.IsNullOrEmpty(release.CudartUrl))
			{
				string czip = Path.Combine(UpdateTempRoot, release.CudartName);
				string cext = Path.Combine(UpdateTempRoot, "extract_cudart_" + release.Build);
				if (Directory.Exists(cext))
				{
					Directory.Delete(cext, true);
				}
				(bool cudartOk, bool cudartCancelled) = await DownloadAssetAsync(new[] { release.CudartUrl, "https://gh-proxy.com/" + release.CudartUrl, "https://ghfast.top/" + release.CudartUrl, "https://ghproxy.net/" + release.CudartUrl }, czip, release.CudartSize, release.CudartDigest, hooks);
				if (cudartCancelled)
				{
					return (false, "已取消");
				}
				if (cudartOk)
				{
					ZipFile.ExtractToDirectory(czip, cext);
					cudartDir = FindDirContainingAnyDll(cext);
				}
				if (cudartDir == null)
				{
					cudartNote = "（警告: 配套 cudart 运行库未就位, 启动 CUDA 版可能报缺 DLL）";
				}
			}

			// 取消检查点: 下载后/解压/组装三处边界, 越过后不再中途放弃(避免半写状态)
			if (hooks?.ShouldAbort?.Invoke() == true)
			{
				CleanThisRun();
				return (false, "已取消");
			}
			ZipFile.ExtractToDirectory(zipPath, extractDir);
			string? srcBin = extractDir;
			// 官方包解压后通常直接是 exe/dll，也可能有一层子目录，自动定位含 llama-server.exe 的目录
			if (!File.Exists(Path.Combine(srcBin, "llama-server.exe")))
			{
				string? found = FindDirContaining(extractDir, "llama-server.exe");
				if (found == null)
				{
					return (false, "预编译包内未找到 llama-server.exe，可能不是 Windows 二进制包");
				}
				srcBin = found;
			}

			// ---- stage 组装（2026-11-29 prism 事故层2）：在 targetDir+".stage-PID" 组装完整新目录
			//（SYCL 时 CPU 基包先铺、SYCL 包后铺；cudart 最后），stage 内校验通过才原子 swap。
			// 旧实现 CopyDirOverwrite 直铺目标目录——只增不删，换来源时旧构建的 dll/exe 全部残留，
			// 出过「sycl8+sycl9 两套运行时并存」的混装。
			string stageDir = targetDir + ".stage-" + Environment.ProcessId;
			string oldDir = targetDir + ".old-" + Environment.ProcessId;
			try
			{
				if (Directory.Exists(stageDir))
				{
					Directory.Delete(stageDir, true);
				}
				Directory.CreateDirectory(stageDir);

				// 铺底顺序: SYCL 时 CPU 基包在最下, SYCL 包(或普通主包)盖在上面, cudart 最后
				if (!string.IsNullOrEmpty(release.CpuBaseUrl))
				{
					string bzip = Path.Combine(UpdateTempRoot, release.CpuBaseName);
					string bext = Path.Combine(UpdateTempRoot, "extract_cpubase_" + release.Build);
					if (Directory.Exists(bext))
					{
						Directory.Delete(bext, true);
					}
					hooks?.Log?.Invoke("SYCL 包需配套 CPU 基包: 下载 " + release.CpuBaseName + "…");
					(bool bOk, bool bCancelled) = await DownloadAssetAsync(new[] { release.CpuBaseUrl, "https://gh-proxy.com/" + release.CpuBaseUrl, "https://ghfast.top/" + release.CpuBaseUrl, "https://ghproxy.net/" + release.CpuBaseUrl }, bzip, release.CpuBaseSize, release.CpuBaseDigest, hooks);
					if (bCancelled)
					{
						CleanThisRun();
						return (false, "已取消");
					}
					if (!bOk)
					{
						return (false, "SYCL 包的 CPU 基包（" + release.CpuBaseName + "）下载失败——SYCL 资产必须覆盖在 CPU 包之上， refusing 半套安装。");
					}
					ZipFile.ExtractToDirectory(bzip, bext);
					string? bBin = FindDirContaining(bext, "llama-server.exe") ?? bext;
					CopyDirOverwrite(bBin, stageDir);
				}
				CopyDirOverwrite(srcBin, stageDir);
				if (cudartDir != null)
				{
					CopyDirOverwrite(cudartDir, stageDir);
				}

				// stage 校验: build 号必须对上（在 stage 上做, 坏包到不了目标目录）
				if (hooks?.ShouldAbort?.Invoke() == true)
				{
					CleanThisRun();
					return (false, "已取消");
				}
				int? stageBuild = GetLocalLlamaBuild(stageDir);
				if (!stageBuild.HasValue)
				{
					CleanThisRun();
					return (false, "组装后的目录 llama-server --version 未报告 build 号, 二进制可能不完整（已放弃安装, 目标目录未被改动）。");
				}
				if (release.Build > 0 && stageBuild.Value != release.Build)
				{
					CleanThisRun();
					return (false, $"组装后的 build {stageBuild.Value} 与上游 release build {release.Build} 不一致（已放弃安装, 目标目录未被改动）。");
				}
				var stageSuites = RuntimeSuites(stageDir);
				if (stageSuites.Count > 0)
				{
					CleanThisRun();
					return (false, "组装后的目录存在混装运行时（" + string.Join("；", stageSuites) + "），拒绝落盘（目标目录未被改动）。");
				}

				// 原子 swap: 旧目录让位 → stage 上位 → 删旧。swap 失败回滚。
				try
				{
					if (Directory.Exists(oldDir))
					{
						Directory.Delete(oldDir, true);
					}
					if (Directory.Exists(targetDir))
					{
						Directory.Move(targetDir, oldDir);
					}
					Directory.Move(stageDir, targetDir);
				}
				catch (Exception swapEx)
				{
					// 回滚: stage 退场、旧目录归位
					try
					{
						if (!Directory.Exists(targetDir) && Directory.Exists(oldDir))
						{
							Directory.Move(oldDir, targetDir);
						}
						if (Directory.Exists(stageDir))
						{
							Directory.Delete(stageDir, true);
						}
					}
					catch
					{
					}
					string rollNote = Directory.Exists(oldDir) ? "；旧目录完整保留在 " + oldDir : "（回滚也失败, 旧目录在 " + oldDir + "）";
					return (false, "目录切换失败（目标可能被占用）: " + swapEx.Message + rollNote);
				}

				// 清理旧目录（stage 已上位成功）。个别文件被占用时不致命——留给下次 CleanThisRun。
				try
				{
					Directory.Delete(oldDir, true);
					oldDir = "";
				}
				catch
				{
				}

				// swap 后复核: 目标目录 llama-server --version 必须报告 release 的 build 号
				int? localBuild = GetLocalLlamaBuild(targetDir);
				// 硬校验: build 缺失或不一致都按失败处理 —— 混入旧/异源二进制会导致
				// 加载模型时报 ggml type 错误(此前只拼警告仍返回成功, 假安装藏不住)
				if (!localBuild.HasValue)
				{
					CleanThisRun();
					return (false, "安装后本地 llama-server --version 未报告 build 号, 二进制可能不完整; 建议删除该目录后重新安装。");
				}
				if (release.Build > 0 && localBuild.Value != release.Build)
				{
					CleanThisRun();
					return (false, $"安装后本地 build {localBuild.Value} 与上游 release build {release.Build} 不一致, 目录内可能混有旧/异源二进制; 建议删除该目录后重新安装。");
				}
				string verify = "本地验证 build " + localBuild.Value + (stageSuites.Count > 0 ? "（" + stageSuites[0] + " 运行时）" : "");

				// 清理本次下载/解压临时文件
				CleanThisRun();
				string oldNote = string.IsNullOrEmpty(oldDir) ? "" : "；旧构建未删尽, 见 " + oldDir;
				return (true, "llama.cpp 已更新到 " + release.Tag + "（build " + release.Build + "）[" + release.AssetName + "]" + cudartNote + ", " + verify + oldNote);
			}
			catch (Exception stageEx)
			{
				// stage 组装/swap 异常: 目标目录未被污染(stage 独立目录), 清理后如实报错
				try
				{
					if (Directory.Exists(stageDir) && !Directory.Exists(targetDir + ".old-" + Environment.ProcessId))
					{
						Directory.Delete(stageDir, true);
					}
				}
				catch
				{
				}
				return (false, "更新失败: " + stageEx.Message);
			}
		}
		catch (Exception ex)
		{
			return (false, "更新失败: " + ex.Message);
		}
		}
		finally
		{
			Interlocked.Decrement(ref _activeDownloads);
		}
	}

	/// <summary>慢源闸门下限(bytes/s)：默认 256KB/s；env LLAMADSH_DL_MIN_SPEED 可覆盖（0=关闸）。</summary>
	private static double DlMinSpeedBps()
	{
		string raw = Environment.GetEnvironmentVariable("LLAMADSH_DL_MIN_SPEED") ?? "";
		return double.TryParse(raw, out double v) && v >= 0 ? v : 262144;
	}

	/// <summary>下载源显示标签：直连 GitHub 标明「直连」，镜像显示域名。</summary>
	private static string SourceLabel(string url)
	{
		if (url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
		{
			return "GitHub 直连";
		}
		try
		{
			return new Uri(url).Host;
		}
		catch
		{
			return url;
		}
	}

	private enum DlOutcome { Success, NextSource, Cancelled }

	/// <summary>
	/// 按顺序尝试下载（直连 + 镜像），带进度回调、慢源闸门与取消（hooks 可空，空=原行为）。
	/// 写 .part 临时文件, 成功后原子改名; expectedSize>0 时校验长度(±1%), 防镜像返回错误页/截断包;
	/// sha256 fail-closed。慢源闸门: 开跑 8s 平均速度低于下限(默认 256KB/s)或 10s 零字节 → 弃源换下一个;
	/// 全部被闸门拦下时用实测最快的一源重试一次(不设闸门, 校验保留)——保证有产出而非四连败。
	/// _activeDownloads>1 时跳过闸门(带宽被并行下载分摊时测速失真, 防抖动)。
	/// </summary>
	/// <returns>(ok, cancelled)：cancelled=true 表示用户取消，.part 已清理。</returns>
	private static async Task<(bool ok, bool cancelled)> DownloadAssetAsync(IEnumerable<string> urls, string destPath, long expectedSize, string expectedDigest, LlamaUpdateHooks? hooks)
	{
		string partPath = destPath + ".part";
		double floor = DlMinSpeedBps();
		bool gateEnabled = _activeDownloads <= 1 && floor > 0;
		var gatedOff = new List<(string url, double bps)>();

		foreach (string u in urls)
		{
			string label = SourceLabel(u);
			(DlOutcome outcome, _, double bps, bool wasGated) = await TryDownloadOne(u, partPath, destPath, expectedSize, expectedDigest, hooks, label, gateEnabled, floor);
			if (outcome == DlOutcome.Success)
			{
				return (true, false);
			}
			if (outcome == DlOutcome.Cancelled)
			{
				return (false, true);
			}
			if (wasGated)
			{
				gatedOff.Add((u, bps));
			}
		}

		// 有源是被速度闸门拦下的: 用实测最快的一源无闸门重试(校验保留)
		if (gateEnabled && gatedOff.Count > 0)
		{
			(string bestUrl, _) = gatedOff.OrderByDescending(a => a.bps).First();
			hooks?.Log?.Invoke("各源速度均未达标，改用实测最快的 " + SourceLabel(bestUrl) + " 重试（不再做速度闸门）");
			(DlOutcome outcome, _, _, _) = await TryDownloadOne(bestUrl, partPath, destPath, expectedSize, expectedDigest, hooks, SourceLabel(bestUrl), gateEnabled: false, floor: 0);
			if (outcome == DlOutcome.Success)
			{
				return (true, false);
			}
			if (outcome == DlOutcome.Cancelled)
			{
				return (false, true);
			}
		}
		return (false, false);
	}

	/// <summary>对单个源做一次完整下载尝试（含长度/哈希校验）。失败/被闸/取消分别以结局返回，.part 统一清理。</summary>
	private static async Task<(DlOutcome outcome, long bytes, double bps, bool gatedOff)> TryDownloadOne(
		string u, string partPath, string destPath, long expectedSize, string expectedDigest, LlamaUpdateHooks? hooks, string label, bool gateEnabled, double floor)
	{
		// 取消轮询器: ShouldAbort 只在数据 tick 里轮询, 卡死连接(ReadAsync 永不返回)永远走不到 tick——
		// 用 linked CTS + 1s 周期任务, 命中止标记即 Cancel(), 把阻塞中的读立刻断开, 且中止后不再继续下一源。
		int abortFlag = 0;
		using CancellationTokenSource dlCts = new(TimeSpan.FromMinutes(20));
		using CancellationTokenSource linkCts = CancellationTokenSource.CreateLinkedTokenSource(dlCts.Token);
		_ = Task.Run(async delegate
		{
			try
			{
				while (true)
				{
					await Task.Delay(1000, linkCts.Token).ConfigureAwait(false);
					if (hooks?.ShouldAbort?.Invoke() == true)
					{
						Interlocked.Exchange(ref abortFlag, 1);
						linkCts.Cancel();
						return;
					}
				}
			}
			catch
			{
				// linkCts 取消/释放使 Task.Delay 抛 OCE/ObjectDisposed——正常退出路径
			}
		});
		try
		{
			using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, u))
			{
				req.Headers.TryAddWithoutValidation("User-Agent", "LlamaDSH_Launcher");
				using (HttpResponseMessage resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkCts.Token))
				{
					if (!resp.IsSuccessStatusCode)
					{
						return (DlOutcome.NextSource, 0, 0, false);
					}
					long? total = expectedSize > 0 ? expectedSize : resp.Content.Headers.ContentLength;
					long received = 0;
					double avgBps = 0;
				var sw = Stopwatch.StartNew();
				var lastTick = TimeSpan.Zero;
				long stallBytes = -1;
				var stallSince = TimeSpan.Zero;

				using (FileStream fs = File.Create(partPath))
					{
						using (Stream ns = await resp.Content.ReadAsStreamAsync(linkCts.Token))
						{
							var buffer = new byte[81920];
							int n;
							while ((n = await ns.ReadAsync(buffer, linkCts.Token)) > 0)
							{
								await fs.WriteAsync(buffer.AsMemory(0, n), linkCts.Token);
								received += n;
								TimeSpan now = sw.Elapsed;
								if ((now - lastTick).TotalMilliseconds >= 1000)
								{
									avgBps = received / Math.Max(now.TotalSeconds, 0.001);
									hooks?.Progress?.Invoke(received, total, avgBps, label);
									if (hooks?.ShouldAbort?.Invoke() == true)
									{
										return (DlOutcome.Cancelled, received, avgBps, false);
									}
									if (gateEnabled)
									{
										if (now.TotalSeconds >= 8 && avgBps < floor)
										{
											hooks?.Log?.Invoke($"源 {label} 平均 {avgBps / 1048576.0:F1}MB/s 低于下限 {floor / 1048576.0:F1}MB/s，切换下一源");
											return (DlOutcome.NextSource, received, avgBps, true);
										}
										if (received == stallBytes && (now - stallSince).TotalSeconds >= 10)
										{
											hooks?.Log?.Invoke($"源 {label} 已 10s 零字节，切换下一源");
											return (DlOutcome.NextSource, received, avgBps, true);
										}
									}
									lastTick = now;
									if (received != stallBytes)
									{
										stallBytes = received;
										stallSince = now;
									}
								}
							}
						}
					}
					avgBps = received / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
					hooks?.Progress?.Invoke(received, total, avgBps, label);

					long len = new FileInfo(partPath).Length;
					if (len < 1000000) // 1MB 下限: 拒几百 KB 的错误页/报告文件冒充安装包
					{
						return (DlOutcome.NextSource, received, avgBps, false);
					}
					if (expectedSize > 0 && Math.Abs(len - expectedSize) > expectedSize / 100)
					{
						return (DlOutcome.NextSource, received, avgBps, false);
					}
					// 内容哈希校验: 镜像链(gh-proxy/ghfast/ghproxy)任一环可返回等长篡改内容,
					// GitHub API 的 asset digest(sha256:...)是唯一强校验来源。
					// 摘要缺失时默认 fail-closed——"只看体积"的通道不构成完整性保证
					// (产物随后会被启动器直接执行)。应急覆盖: 环境变量 LLAMADSH_ALLOW_UNVERIFIED_UPDATE=1。
					if (string.IsNullOrEmpty(expectedDigest))
					{
						if (Environment.GetEnvironmentVariable("LLAMADSH_ALLOW_UNVERIFIED_UPDATE") != "1")
						{
							AppLog.WriteError($"下载中止({u}): release 资产无 sha256 摘要, 拒绝仅凭体积校验; 应急可用 LLAMADSH_ALLOW_UNVERIFIED_UPDATE=1 覆盖(不建议)。");
							return (DlOutcome.NextSource, received, avgBps, false);
						}
						AppLog.WriteError($"下载 {partPath}: 无摘要, 已按 LLAMADSH_ALLOW_UNVERIFIED_UPDATE=1 只做体积校验。");
					}
					else
					{
						string want = expectedDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
							? expectedDigest[7..].ToLowerInvariant() : expectedDigest.ToLowerInvariant();
						using (var sha = System.Security.Cryptography.SHA256.Create())
						using (FileStream fs = File.OpenRead(partPath))
						{
							string got = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
							if (got != want)
							{
								AppLog.WriteError($"下载校验失败({u}): sha256 不匹配(得 {got[..16]}… 期望 {want[..16]}…), 换下一镜像");
								return (DlOutcome.NextSource, received, avgBps, false);
							}
						}
					}
					File.Move(partPath, destPath, overwrite: true);
					return (DlOutcome.Success, received, avgBps, false);
				}
			}
		}
		catch
		{
			// dlCts 20min 超时与 linkCts 用户中止都走 OCE——按中止标记区分; 中止不换下一源
			bool userAbort = Interlocked.CompareExchange(ref abortFlag, 0, 0) == 1;
			return (userAbort ? DlOutcome.Cancelled : DlOutcome.NextSource, 0, 0, false);
		}
		finally
		{
			linkCts.Cancel(); // 停掉轮询器
			try
			{
				if (File.Exists(partPath))
				{
					File.Delete(partPath);
				}
			}
			catch
			{
			}
		}
	}

	private static string? FindDirContainingAnyDll(string root)
	{
		try
		{
			foreach (string f in Directory.GetFiles(root, "*.dll", SearchOption.AllDirectories))
			{
				return Path.GetDirectoryName(f);
			}
		}
		catch
		{
		}
		return null;
	}

	private static string? FindDirContaining(string root, string fileName)
	{
		try
		{
			foreach (string d in Directory.GetDirectories(root, "*", SearchOption.AllDirectories))
			{
				if (File.Exists(Path.Combine(d, fileName)))
				{
					return d;
				}
			}
		}
		catch
		{
		}
		return null;
	}

	private static void CopyDirOverwrite(string src, string dst)
	{
		Directory.CreateDirectory(dst);
		foreach (string f in Directory.GetFiles(src))
		{
			string dstFile = Path.Combine(dst, Path.GetFileName(f));
			try
			{
				File.Copy(f, dstFile, overwrite: true);
			}
			catch (UnauthorizedAccessException)
			{
				// 只读目标(压缩包属性带出/安全软件置位): 解只读后重试一次
				if (File.Exists(dstFile))
				{
					File.SetAttributes(dstFile, FileAttributes.Normal);
					File.Copy(f, dstFile, overwrite: true);
				}
				else
				{
					throw;
				}
			}
		}
		foreach (string d in Directory.GetDirectories(src))
		{
			CopyDirOverwrite(d, Path.Combine(dst, Path.GetFileName(d)));
		}
	}

	// ==================== deepseek-harness ====================

	public sealed class DshUpdateInfo
	{
		public string Branch = "";
		public string LocalHead = "";
		public string RemoteHead = "";
		public int Ahead;
		public int Behind;
		/// <summary>实际使用的 remote 名或镜像 URL（origin 表示直连成功）。</summary>
		public string Mirror = "origin";
	}

	/// <summary>
	/// git fetch 上游并返回本地/远程 HEAD 与领先/落后计数。
	/// 直连失败时自动尝试 gh-proxy/ghfast/ghproxy 镜像（HTTP/1.1，规避代理下 git 的 malloc 问题），
	/// 并通过 error 返回具体原因（不是笼统的“网络异常”）。
	/// </summary>
	public static DshUpdateInfo? CheckDshUpdate(string repoDir, out string error)
	{
		error = "";
		string dir = (repoDir ?? "").Trim().Trim('"');
		if (dir.Length == 0)
		{
			error = "DSH 目录为空：请先自动检索或手动选择 deepseek-harness 仓库目录。";
			return null;
		}
		if (!Directory.Exists(Path.Combine(dir, ".git")))
		{
			error = "不是 git 仓库（找不到 " + Path.Combine(dir, ".git") + "）：请确认“DSH 项目目录”指向源码 checkout。";
			return null;
		}
		if (Toolchain.ResolveGitExe() == null)
		{
			error = "未找到 git.exe：请安装 Git for Windows，或把 git 加入 PATH（启动器也会查找 Program Files\\Git\\cmd 等常见位置）。";
			return null;
		}
		string branch = RunGit(dir, "rev-parse --abbrev-ref HEAD", 15).Output.Trim();
		if (string.IsNullOrEmpty(branch) || branch == "HEAD")
		{
			error = "无法确定当前分支（可能处于 detached HEAD）：请先 git switch 到 master/main。";
			return null;
		}
		string local = RunGit(dir, "rev-parse HEAD", 15).Output.Trim();
		if (local.Length != 40)
		{
			error = "无法读取本地 HEAD：仓库可能损坏，或 git 不可用。";
			return null;
		}

		string originUrl = RunGit(dir, "remote get-url origin", 15).Output.Trim();
		string remote = "";
		string mirror = "origin";
		// 快路径：ls-remote 只取引用通告（协议 v2 按 ref 服务端过滤），不传任何对象——
		// "已是最新"（大多数检查）在此直接得出结论，省掉整段 fetch。大仓库直连被 reset 时，
		// 旧流程要先烧 ~20s 再排队 240s 的 HTTP/1.1 重试，最后才轮到镜像；探针直连 8s 封顶。
		// 探针 sha 只当哨兵用：真要拉对象仍走下方 fetch 阶梯（直连优先、镜像兜底）。
		string? probeSha = null;
		string probeVia = "origin";
		(int ExitCode, string Output) lsr = RunGit(dir, "ls-remote origin refs/heads/" + branch, 8);
		if (lsr.ExitCode == 0)
		{
			probeSha = ExtractLsRemoteSha(lsr.Output, branch);
		}
		if (probeSha == null && Environment.GetEnvironmentVariable("LLAMADSH_PROBE_MIRROR") != "0")
		{
			// 镜像探针的 sha 结论默认可信（与既有 fetch 镜像兜底同一信任级别）；镜像若缓存滞后会
			// 把"有更新"误判成"已最新"——对这种顾虑设 LLAMADSH_PROBE_MIRROR=0 整体关闭镜像探针。
			foreach (string candidate in MirrorUrls(originUrl))
			{
				(int ExitCode, string Output) ml = RunGit(dir,
					"-c http.version=HTTP/1.1 ls-remote \"" + candidate + "\" refs/heads/" + branch, 12);
				if (ml.ExitCode == 0)
				{
					probeSha = ExtractLsRemoteSha(ml.Output, branch);
					if (probeSha != null)
					{
						probeVia = candidate;
						break;
					}
				}
			}
		}
		if (probeSha != null && string.Equals(probeSha, local, StringComparison.OrdinalIgnoreCase))
		{
			return new DshUpdateInfo
			{
				Branch = branch,
				LocalHead = local,
				RemoteHead = probeSha,
				Ahead = 0,
				Behind = 0,
				Mirror = probeVia
			};
		}
		// 慢路径：上游有新提交（或探针全不可用）才真正 fetch 拿领先/落后计数。
		// 只抓当前分支（--no-tags 单分支），不再全量 --prune——检查用不到 prune，
		// 而大仓库的全分支 fetch 是检查慢的主因之一。
		(int ExitCode, string Output) fetch = RunGit(dir, "fetch --no-tags origin " + branch, 180);
		string lastMirrorError = "";
		if (fetch.ExitCode != 0)
		{
			// 一些代理/网络对 HTTP/2 支持不好，会报 RPC failed / malloc failed；用 HTTP/1.1 重试直连。
			(int ExitCode, string Output) retry = RunGit(dir, "-c http.version=HTTP/1.1 fetch --no-tags origin " + branch, 240);
			if (retry.ExitCode == 0)
			{
				fetch = retry;
			}
		}
		if (fetch.ExitCode == 0)
		{
			remote = RunGit(dir, "rev-parse origin/" + branch, 15).Output.Trim();
			if (remote.Length != 40)
			{
				remote = RunGit(dir, "rev-parse FETCH_HEAD", 15).Output.Trim();
			}
		}
		else
		{
			foreach (string candidate in MirrorUrls(originUrl))
			{
				(int ExitCode, string Output) mf = RunGit(dir,
					"-c http.version=HTTP/1.1 fetch --no-tags \"" + candidate + "\" " + branch, 120);
				if (mf.ExitCode == 0)
				{
					remote = RunGit(dir, "rev-parse FETCH_HEAD", 15).Output.Trim();
					mirror = candidate;
					break;
				}
				lastMirrorError = mf.Output;
			}
			if (remote.Length != 40)
			{
				error = ExplainGitFailure(fetch.Output + "\n" + lastMirrorError, "fetch");
				return null;
			}
		}
		if (remote.Length != 40)
		{
			error = "fetch 成功但无法解析远端 HEAD（分支 origin/" + branch + " 不存在？）。";
			return null;
		}
		string counts = RunGit(dir, "rev-list --left-right --count HEAD..." + remote, 15).Output.Trim();
		string[] parts = counts.Split('\t', StringSplitOptions.RemoveEmptyEntries);
		int ahead = parts.Length > 0 && int.TryParse(parts[0], out int a) ? a : 0;
		int behind = parts.Length > 1 && int.TryParse(parts[1], out int b) ? b : 0;
		return new DshUpdateInfo
		{
			Branch = branch,
			LocalHead = local,
			RemoteHead = remote,
			Ahead = ahead,
			Behind = behind,
			Mirror = mirror
		};
	}

	/// <summary>从 ls-remote 输出提取指定分支的 40 位 sha；任何格式不对一律 null（宁可走慢路径，不猜）。</summary>
	private static string? ExtractLsRemoteSha(string output, string branch)
	{
		foreach (string line in output.Split('\n'))
		{
			string t = line.Trim();
			if (t.Length < 41 || t[40] != '\t')
			{
				continue;
			}
			string sha = t.Substring(0, 40);
			bool hex = true;
			foreach (char c in sha)
			{
				if (!Uri.IsHexDigit(c))
				{
					hex = false;
					break;
				}
			}
			if (!hex)
			{
				continue;
			}
			if (string.Equals(t.Substring(41).Trim(), "refs/heads/" + branch, StringComparison.Ordinal))
			{
				return sha;
			}
		}
		return null;
	}

	/// <summary>执行 git pull --ff-only；直连失败时用镜像 fetch 后本地快进合并（不产生 merge 提交）。</summary>
	public static (bool ok, string message) PullDsh(string repoDir, Action<string>? log = null)
	{
		try
		{
			string dir = (repoDir ?? "").Trim().Trim('"');
			if (Toolchain.ResolveGitExe() == null)
			{
				return (false, "未找到 git.exe：请安装 Git for Windows 或把 git 加入 PATH。");
			}
			(int ExitCode, string Output) pull = RunGit(dir, "pull --ff-only", 240);
			bool stashed = false;
			string stashSha = "";
			// 本地未提交改动会挡住合并——而且直连 pull 因网络失败时, 输出里根本没有
			// "local changes"字样, 后续镜像 merge 才会被改动挡住(曾在 merge 处误诊为
			// "历史分叉")。所以只要 pull 失败就预检工作区脏状态, 统一先 stash,
			// 覆盖直连 pull 与镜像 merge 两条路径(改动是用户/其它会话的真实补丁,
			// 绝不丢弃; pop 冲突时保留在 stash 供手动处理)。
			if (pull.ExitCode != 0 && (LocalChangesBlocked(pull.Output) || HasLocalChanges(dir)))
			{
				(bool ok, string err, string sha) = TryStash(dir, log);
				if (!ok)
				{
					return (false, "本地有未提交改动且自动 stash 失败：\n" + err);
				}
				// 只有真的产生了条目才算"我们 stash 过": push 在无可存内容时也返回 0
				// ("No local changes to save", 典型场景是 untracked 文件挡合并),
				// 此时若照样 pop, 弹出的就是用户与本次无关的 stash@{0} 并把它删掉。
				stashSha = sha;
				stashed = sha.Length >= 40;
				pull = RunGit(dir, "pull --ff-only", 240);
				if (pull.ExitCode == 0)
				{
					string head = RunGit(dir, "rev-parse HEAD", 15).Output.Trim();
					if (head.Length != 40)
					{
						StashPopSafe(dir, stashSha, log);
						return (false, "pull 成功但无法读取新 HEAD");
					}
					// pop 冲突必须在 PullDsh 层拦下(2026-12-09 事件汇报): 旧版 StashPopSafe 只记日志,
					// 这里照样返回成功 → 调用方接着全量重建 → pnpm 在带冲突标记的 package.json 上
					// JSON 解析失败(EXITCODE=1)。冲突文件已被还原为上游版本, 改动完整在 stash 里。
					List<string> conflicts = StashPopSafe(dir, stashSha, log);
					if (conflicts.Count > 0)
					{
						return (false, "源码已更新到 " + head.Substring(0, 7)
							+ "，但本地改动与上游改动冲突，无法自动恢复（冲突文件: "
							+ string.Join(", ", conflicts) + "）。改动完整保留在 stash "
							+ stashSha.Substring(0, 12) + "，冲突文件已还原为上游版本（工作区可构建）。"
							+ "请处理冲突后再重建（详情见日志）。");
					}
					return (true, head);
				}
			}
			// 直连拉取失败：尝试镜像 fetch + merge --ff-only
			string branch = RunGit(dir, "rev-parse --abbrev-ref HEAD", 15).Output.Trim();
			string origin = RunGit(dir, "remote get-url origin", 15).Output.Trim();
			if (!string.IsNullOrEmpty(branch) && branch != "HEAD")
			{
				foreach (string candidate in MirrorUrls(origin))
				{
					(int ExitCode, string Output) mf = RunGit(dir,
						"-c http.version=HTTP/1.1 fetch --no-tags \"" + candidate + "\" " + branch, 120);
					if (mf.ExitCode != 0)
					{
						continue;
					}
					log?.Invoke("[更新] 已通过镜像获取上游: " + candidate);
					(int ExitCode, string Output) merge = RunGit(dir, "merge --ff-only FETCH_HEAD", 120);
					if (merge.ExitCode == 0)
					{
						string head = RunGit(dir, "rev-parse HEAD", 15).Output.Trim();
						if (head.Length == 40)
						{
							if (stashed)
							{
								List<string> conflicts = StashPopSafe(dir, stashSha, log);
								if (conflicts.Count > 0)
								{
									return (false, "源码已经镜像更新到 " + head.Substring(0, 7)
										+ "，但本地改动与上游改动冲突，无法自动恢复（冲突文件: "
										+ string.Join(", ", conflicts) + "）。改动完整保留在 stash "
										+ stashSha.Substring(0, 12) + "，冲突文件已还原为上游版本（工作区可构建）。"
										+ "请处理冲突后再重建（详情见日志）。");
								}
							}
							return (true, head);
						}
						if (stashed)
						{
							StashPopSafe(dir, stashSha, log);
						}
						return (false, "镜像拉取成功但无法读取新 HEAD");
					}
					if (stashed)
					{
						StashPopSafe(dir, stashSha, log); // 合并仍失败: 先把工作区还原再说
					}
					return (false, "镜像已获取上游，但本地无法快进合并（" + (LocalChangesBlocked(merge.Output) ? (stashed ? "stash 后仍被本地改动挡住" : "被本地未跟踪文件挡住：stash 不含未跟踪文件，请先提交或移走这些文件") : "可能有本地提交/历史分叉") + "）：\n" + Tail(merge.Output, 800));
				}
			}
			if (stashed)
			{
				StashPopSafe(dir, stashSha, log);
			}
			return (false, ExplainGitFailure(pull.Output, "pull"));
		}
		catch (Exception ex)
		{
			return (false, ex.Message);
		}
	}

	/// <summary>git 输出表明合并被本地未提交改动挡住（would be overwritten / local changes）。</summary>
	private static bool LocalChangesBlocked(string gitOutput)
	{
		string t = gitOutput ?? "";
		return t.Contains("would be overwritten", StringComparison.OrdinalIgnoreCase)
			|| t.Contains("Please commit your changes", StringComparison.OrdinalIgnoreCase)
			|| t.Contains("local changes", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>工作区是否有未提交的已跟踪改动(untracked 不算: stash push 默认不 stash 它们)。
	/// untracked 仍可能挡快进合并("would be overwritten")，那种情况下 stash 会是空弹，由 TryStash 识别。</summary>
	private static bool HasLocalChanges(string dir)
	{
		(int ExitCode, string Output) st = RunGit(dir, "status --porcelain -uno", 15);
		return st.ExitCode == 0 && !string.IsNullOrWhiteSpace(st.Output);
	}

	/// <summary>refs/stash 栈顶条目的 SHA；仓库没有 stash 条目时返回空串。</summary>
	private static string StashHead(string dir)
	{
		return RunGit(dir, "rev-parse -q --verify refs/stash", 15).Output.Trim();
	}

	/// <summary>
	/// 返回 (是否成功, 错误, 本次产生的 stash 条目 SHA)。
	/// "无可存内容"时 `git stash push` 同样返回 0 且不产生条目("No local changes to save")，
	/// 所以只能以 refs/stash 前后是否变化判定；sha 为空表示本次没有可恢复条目，调用方必须据此跳过 pop。
	/// </summary>
	private static (bool ok, string err, string sha) TryStash(string dir, Action<string>? log)
	{
		string before = StashHead(dir);
		(int ExitCode, string Output) st = RunGit(dir, "stash push -m \"LlamaDSH auto-stash before update\"", 60);
		if (st.ExitCode != 0)
		{
			return (false, Tail(st.Output, 400), "");
		}
		string created = StashHead(dir);
		if (created.Length < 40 || string.Equals(created, before, StringComparison.Ordinal))
		{
			log?.Invoke("[更新] 已跟踪文件没有改动，本次未产生 stash 条目（不会执行 stash pop，用户既有 stash 不受影响）");
			return (true, "", "");
		}
		log?.Invoke("[更新] 检测到本地未提交改动，已自动 stash（更新完成后自动恢复）");
		return (true, "", created);
	}

	/// <summary>解析 `git status --porcelain -z` 输出里的未合并(冲突)文件列表。
	/// -z 是 NUL 分帧、路径不做转义(真 git 实测 "UU <path>\0"); 未合并码 = XY 里含 U
	/// 或 AA/DD。用索引状态判定而不解析 git 文案——文案随 locale/版本漂移。</summary>
	private static List<string> CollectUnmerged(string porcelainZ)
	{
		List<string> files = new List<string>();
		foreach (string seg in (porcelainZ ?? "").Split('\0'))
		{
			if (seg.Length < 4)
			{
				continue;
			}
			string code = seg.Substring(0, 2);
			if (code[0] == 'U' || code[1] == 'U' || code == "AA" || code == "DD")
			{
				files.Add(seg.Substring(3));
			}
		}
		return files;
	}

	/// <summary>工作区是否有未解决的合并冲突文件(重建前置闸用, 2026-12-09 事件汇报:
	/// 带冲突标记的 package.json 让 pnpm 全线失败)。git 跑不动/仓库读不出时不拦截
	/// (fail-open, 与 HasLocalChanges 同口径——仓库都坏了重建自会响亮地失败)。</summary>
	public static bool HasUnmergedFiles(string dir, out string fileList)
	{
		fileList = "";
		List<string> files = CollectUnmerged(RunGit(dir, "status --porcelain -z", 15).Output);
		if (files.Count == 0)
		{
			return false;
		}
		fileList = string.Join("\n", files);
		return true;
	}

	/// <summary>
	/// 只恢复本次创建的那一条：栈顶不是它（空弹、或中途 stash 栈被别的会话动过）就直接返回，
	/// 否则弹出的就是用户与本次无关的 stash@{0} 并在成功后把它删掉。
	/// 返回 pop 冲突残留的未合并文件列表（空 = 无冲突可拦）。
	/// pop 冲突处置（2026-12-09 事件汇报）：git 已把冲突标记写进工作区并保留 stash 条目；
	/// 旧版只记日志就完事，调用方当普通成功继续 → 重建在带 <<<<<<< 标记的 package.json 上
	/// JSON 解析失败、pnpm 全线报错。现在收集未合并文件 → checkout HEAD -- 还原为更新后
	/// 上游版本（工作区恢复可构建），改动完整保留在 stash 条目里绝不丢弃；调用方必须
	/// 据返回值拦截重建/启动。
	/// </summary>
	private static List<string> StashPopSafe(string dir, string sha, Action<string>? log)
	{
		if (sha.Length < 40)
		{
			return new List<string>();
		}
		if (!string.Equals(StashHead(dir), sha, StringComparison.Ordinal))
		{
			log?.Invoke("[更新] ⚠ stash 栈顶不是本次自动 stash 的条目，已跳过 pop（用户 stash 未改动，本次改动仍在 " + sha[..12] + "）");
			return new List<string>();
		}
		(int ExitCode, string Output) pop = RunGit(dir, "stash pop", 60);
		if (pop.ExitCode == 0)
		{
			log?.Invoke("[更新] 本地未提交改动已恢复（stash pop）");
			return new List<string>();
		}
		// pop 非零: 典型是冲突(git 保留条目并已把冲突标记写进工作区)。按未合并索引判定,
		// 不解析 git 文案(翻译/locale 不可靠); status --porcelain -z 的 XY 码与 NUL 分帧
		// 是机器协议(真 git 实测: "UU <path>\0")。
		List<string> conflicts = CollectUnmerged(RunGit(dir, "status --porcelain -z", 15).Output);
		if (conflicts.Count == 0)
		{
			// 非冲突的其它失败(如 untracked 恢复失败): 维持旧提示, 不做还原动作
			log?.Invoke("[更新] ⚠ 更新完成，但本地改动恢复失败——改动仍保留在 stash 中。请在 DSH 目录手动处理：\n" + Tail(pop.Output, 500));
			return new List<string>();
		}
		string quoted = "";
		foreach (string f in conflicts)
		{
			quoted += (quoted.Length > 0 ? " " : "") + "\"" + f + "\"";
		}
		(int rc2, string out2) = RunGit(dir, "checkout HEAD -- " + quoted, 60);
		log?.Invoke("[更新] ⚠ 本地改动与上游改动冲突，无法自动恢复（冲突文件: " + string.Join(", ", conflicts) + "）\n"
			+ "   改动完整保留在 stash 条目 " + sha[..12] + "（git stash list 可见）；冲突文件已"
			+ (rc2 == 0 ? "还原为更新后的上游版本，工作区可构建。" : "还原失败（git checkout HEAD -- 报错），请手动处理：" + Tail(out2, 200))
			+ "\n   恢复办法: git stash show -p " + sha[..12] + " 查看改动后手动重新应用需要的部分。"
			+ "\n   本次更新不会进入重建——请先处理冲突。");
		return conflicts;
	}

	/// <summary>从 origin URL 推导 GitHub 镜像地址；支持环境变量 LLAMADSH_GIT_MIRROR 自定义（{url} 占位）。</summary>
	private static IEnumerable<string> MirrorUrls(string? origin)
	{
		string u = (origin ?? "").Trim();
		if (u.Length == 0)
		{
			yield break;
		}
		if (u.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
		{
			u = "https://github.com/" + u.Substring("git@github.com:".Length);
		}
		else if (u.StartsWith("ssh://git@github.com/", StringComparison.OrdinalIgnoreCase))
		{
			u = "https://github.com/" + u.Substring("ssh://git@github.com/".Length);
		}
		if (!u.Contains("github.com", StringComparison.OrdinalIgnoreCase))
		{
			yield break;
		}
		int q = u.IndexOf('?');
		if (q >= 0)
		{
			u = u.Substring(0, q);
		}
		u = u.TrimEnd('/');
		if (u.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
		{
			u = u.Substring(0, u.Length - 4);
		}
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		string? custom = Environment.GetEnvironmentVariable("LLAMADSH_GIT_MIRROR");
		if (!string.IsNullOrWhiteSpace(custom))
		{
			foreach (string item in custom.Split(';', StringSplitOptions.RemoveEmptyEntries))
			{
				string c = item.Trim();
				if (c.Length == 0)
				{
					continue;
				}
				string url = c.Contains("{url}", StringComparison.OrdinalIgnoreCase)
					? c.Replace("{url}", u, StringComparison.OrdinalIgnoreCase)
					: c.TrimEnd('/') + "/" + u;
				if (seen.Add(url))
				{
					yield return url;
				}
			}
		}
		foreach (string prefix in new[] { "https://gh-proxy.com/", "https://ghfast.top/", "https://ghproxy.net/" })
		{
			if (u.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			string url = prefix + u;
			if (seen.Add(url))
			{
				yield return url;
			}
		}
	}

	private static string ExplainGitFailure(string output, string action)
	{
		string text = (output ?? "").Trim();
		string lower = text.ToLowerInvariant();
		string tail = Tail(text, 800);
		if (lower.Contains("not found") || lower.Contains("不是内部或外部命令") || lower.Contains("no such file"))
		{
			return "未找到 git 命令：请安装 Git for Windows 并重开启动器。" + (tail.Length > 0 ? "\n" + tail : "");
		}
		if (lower.Contains("could not resolve host") || lower.Contains("failed to connect")
			|| lower.Contains("connection timed out") || lower.Contains("operation timed out")
			|| lower.Contains("unable to access") || lower.Contains("schannel")
			|| lower.Contains("ssl") || lower.Contains("tls") || lower.Contains("empty reply")
			|| lower.Contains("rpc failed") || lower.Contains("connection reset")
			|| lower.Contains("network is unreachable") || lower.Contains("proxy"))
		{
			return "网络不可达或被拦截（GitHub 直连失败，已尝试 gh-proxy/ghfast/ghproxy 镜像）：\n" + tail
				+ "\n\n请检查代理/DNS，或设置环境变量 LLAMADSH_GIT_MIRROR 指定可用镜像前缀后重试。";
		}
		if (lower.Contains("authentication") || lower.Contains("permission denied")
			|| lower.Contains("could not read username") || lower.Contains("terminal prompts disabled"))
		{
			return "git 认证失败（需要 GitHub 凭据或 SSH key）：\n" + tail;
		}
		if (lower.Contains("not possible to fast-forward") || lower.Contains("would be overwritten")
			|| lower.Contains("local changes"))
		{
			return "本地有未提交改动或历史分叉，无法快进更新：请先 commit/stash 后重试。\n" + tail;
		}
		return (action == "pull" ? "git pull 失败：" : "git fetch 失败：") + "\n" + tail;
	}

	private static string Tail(string text, int max)
	{
		string t = (text ?? "").Trim();
		return t.Length <= max ? t : t.Substring(t.Length - max);
	}

	private static (int ExitCode, string Output) RunGit(string repoDir, string args, int timeoutSec)
	{
		try
		{
			string? git = Toolchain.ResolveGitExe();
			if (git == null)
			{
				return (-1, "未找到 git.exe");
			}
			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName = git,
				Arguments = args,
				WorkingDirectory = repoDir,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				StandardOutputEncoding = System.Text.Encoding.UTF8,
				StandardErrorEncoding = System.Text.Encoding.UTF8
			};
			// 禁止凭据/SSH 交互式提示，否则无人值守更新会一直挂到超时。
			psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
			psi.Environment["GCM_INTERACTIVE"] = "never";
			psi.Environment["GIT_ASKPASS"] = "echo";
			psi.Environment["SSH_ASKPASS"] = "echo";
			Toolchain.AugmentPath(psi);
			using Process? p = Process.Start(psi);
			if (p == null)
			{
				return (-1, "git 启动失败");
			}
			Task<string> stdout = p.StandardOutput.ReadToEndAsync();
			Task<string> stderr = p.StandardError.ReadToEndAsync();
			if (!p.WaitForExit(timeoutSec * 1000))
			{
				try
				{
					p.Kill(true);
				}
				catch
				{
				}
				// 超时强杀会留下 .git/index.lock, 之后所有 git 命令都会报锁存在:
				// 确认无存活 git 进程时自动清理该锁
				string lockFile = Path.Combine(repoDir, ".git", "index.lock");
				if (File.Exists(lockFile) && Process.GetProcessesByName("git").Length == 0)
				{
					try
					{
						File.Delete(lockFile);
						return (-1, "git 执行超时（" + timeoutSec + " 秒）; 已自动清理残留的 .git/index.lock, 可直接重试");
					}
					catch
					{
					}
				}
				return (-1, "git 执行超时（" + timeoutSec + " 秒）");
			}
			return (p.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
		}
		catch (Exception ex)
		{
			return (-1, ex.Message);
		}
	}

	// ==================== 垃圾清理 ====================

	/// <summary>
	/// 清理启动器更新/转换/重建过程产生的临时垃圾：
	/// updates 下载与解压根目录、旧重建 cmd/log、旧转换 cmd、gpu_perf.ps1。
	/// 不删除正在使用的转换/重建日志（带锁保护），不碰模型、node_modules、配置。
	/// </summary>
	public static void CleanupLauncherTemp()
	{
		try
		{
			CleanupUpdateTemp();
		}
		catch
		{
		}
		// 只清理静置超过 1 小时的残留: 正在被监控/转换/提权探针使用的文件不误删。
		DateTime ageCut = DateTime.UtcNow.AddHours(-1);
		try
		{
			string launcherTemp = Path.Combine(Path.GetTempPath(), "LlamaDSH_Launcher");
			if (Directory.Exists(launcherTemp))
			{
				foreach (string pattern in new[] { "*.ps1", "*.cmd", "*.log" })
				{
					foreach (string f in Directory.GetFiles(launcherTemp, pattern))
					{
						if (OlderThan(f, ageCut))
						{
							TryDelete(f);
						}
					}
				}
				// 转换 GUID 子目录里的引导 .cmd: cmd.exe 会逐行解析运行中的 .cmd,
				// 转换上限 3 小时, 故 8 小时内不清, 防删掉正在运行的引导脚本。
				string convDir = Path.Combine(launcherTemp, "convert");
				if (Directory.Exists(convDir))
				{
					DateTime convCut = DateTime.UtcNow.AddHours(-8);
					foreach (string f in Directory.GetFiles(convDir, "*.cmd"))
					{
						if (OlderThan(f, convCut))
						{
							TryDelete(f);
						}
					}
				}
			}
		}
		catch
		{
		}
		// 根临时目录下的旧重建/转换引导文件与提权探针残留
		string tmp = Path.GetTempPath();
		foreach (string f in new string[]
		{
			Path.Combine(tmp, "LlamaDSH_dsh_rebuild.cmd"),
			Path.Combine(tmp, "LlamaDSH_dsh_rebuild.log"),
			Path.Combine(tmp, "llamadsh_convert.cmd"),
			Path.Combine(tmp, "conversion_kit.zip")
		})
		{
			if (OlderThan(f, ageCut))
			{
				TryDelete(f);
			}
		}
		foreach (string f in Directory.GetFiles(tmp, "LlamaDSH_dsh_rebuild_*.cmd"))
		{
			if (OlderThan(f, ageCut))
			{
				TryDelete(f);
			}
		}
		foreach (string f in Directory.GetFiles(tmp, "LlamaDSH_dsh_rebuild_*.log"))
		{
			if (OlderThan(f, ageCut))
			{
				TryDelete(f);
			}
		}
		foreach (string f in Directory.GetFiles(tmp, "LlamaDSH_GameAccessProbe*.ps1"))
		{
			if (OlderThan(f, ageCut))
			{
				TryDelete(f);
			}
		}
		foreach (string f in Directory.GetFiles(tmp, "LlamaDSH_dsh_compat_probe_*.mjs"))
		{
			if (OlderThan(f, ageCut))
			{
				TryDelete(f);
			}
		}
	}

	private static bool OlderThan(string path, DateTime utcCut)
	{
		try
		{
			return File.GetLastWriteTimeUtc(path) < utcCut;
		}
		catch
		{
			return false;
		}
	}

	public static void CleanupUpdateTemp()
	{
		try
		{
			// 下载流程正在写这个目录时跳过, 否则会删掉别的调用正在下载的 .part/摘要锚定文件
			if (_activeDownloads > 0 || !Directory.Exists(UpdateTempRoot))
			{
				return;
			}
			Directory.Delete(UpdateTempRoot, true);
		}
		catch
		{
		}
	}

	private static void TryDelete(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}
		catch
		{
		}
	}
}
