using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace LlamaDSH_Launcher.Services;

public static class FileSearcher
{
	private static readonly HashSet<string> _blacklist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"$recycle.bin", "system volume information", "windows", "recovery", "perflogs", "boot", "programdata", ".git", ".svn", "node_modules",
		"__pycache__", ".cache", "temp", "tmp", "cache"
	};

	/// <summary>arcint 引擎 exe 名族（小写；Linux 构建常无 .exe 后缀，Windows 侧两种都收）。
	/// 派生自 UpdateService.ArcintBaseNames（基准名 + .exe 变体）——扫描找到的必须就是启动能用的。</summary>
	private static readonly string[] ArcintExeNames = UpdateService.ArcintBaseNames
		.SelectMany(n => new[] { n, n + ".exe" }).ToArray();

	/// <summary>引擎 exe 名组（小写）："llama"→llama-server.exe；
	/// "arcint"→arcint 名族；"all"→两族并集（「🔍 扫描本机」一遍收全部引擎安装）。</summary>
	private static string[] EngineTargets(string? engineKind)
	{
		switch ((engineKind ?? "llama").Trim().ToLowerInvariant())
		{
		case "arcint":
			return ArcintExeNames;
		case "all":
			return new string[1] { "llama-server.exe" }
				.Concat(ArcintExeNames).ToArray();
		default:
			return new string[1] { "llama-server.exe" };
		}
	}

	/// <summary>BFS 排序关键词（优先级启发，不是过滤器）：arcint 多为 libllama 衍生，llama 关键词保留。</summary>
	private static string[] EngineKeywords(string? engineKind)
	{
		switch ((engineKind ?? "llama").Trim().ToLowerInvariant())
		{
		case "arcint":
			return new string[3] { "arcint", "llama", "ggml" };
		case "all":
			return new string[5] { "llama", "llamacpp", "llama.cpp", "ggml", "arcint" };
		default:
			return new string[4] { "llama", "llamacpp", "llama.cpp", "ggml" };
		}
	}

	/// <summary>目标集合是否包含 llama-server.exe（llama 专属阶段——WinGet ggml.llamacpp、
	/// App Paths/scoop/LM Studio 已知位置——只在该引擎参与时执行）。</summary>
	private static bool WantsLlama(string[] targets)
	{
		foreach (string t in targets)
		{
			if (t == "llama-server.exe")
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>目录内是否直接含任一引擎 exe 名（大小写不敏感）。</summary>
	private static bool HasAnyTarget(string dir, string[] targets)
	{
		foreach (string t in targets)
		{
			if (File.Exists(Path.Combine(dir, t)))
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>BFS 逐条目文件名匹配：文件名命中任一引擎 exe 名。</summary>
	private static bool NameMatches(string fileName, string[] targets)
	{
		foreach (string t in targets)
		{
			if (fileName.Equals(t, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>arcint 的已知位置定向探测（llama 专属的 ProbeKnownLlamaServers 补位）：
	/// 引擎工作目录（.dsh_launcher_tools）与用户常见放置目录。命中目录（或其
	/// bin/build\bin/apps 子目录）直接含目标 exe 名。</summary>
	private static List<string> ProbeKnownEngineServers(string[] targets)
	{
		List<string> hits = new List<string>();
		string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		List<string> cands = new List<string>();
		foreach (string baseDir in new string[4] { profile, Path.Combine(profile, "Downloads"), Path.Combine(profile, ".dsh_launcher_tools"), Path.Combine(profile, "Documents") })
		{
			foreach (string leaf in new string[1] { "arcint" })
			{
				cands.Add(Path.Combine(baseDir, leaf));
			}
		}
		string[] subs = new string[4] { "", "bin", "build\\bin", "apps" };
		foreach (string c in cands)
		{
			foreach (string sub in subs)
			{
				string dir = ((sub.Length == 0) ? c : Path.Combine(c, sub));
				if (HasAnyTarget(dir, targets))
				{
					hits.Add(dir);
					break;
				}
			}
		}
		return hits.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
	}

	public static string? FindLlamaServer(Action<string>? cb = null, int timeoutSec = 60, string? engineKind = null)
	{
		string[] targets = EngineTargets(engineKind);
		bool wantLlama = WantsLlama(targets);
		long num = Environment.TickCount64 + (long)timeoutSec * 1000L;
		Emit("Searching " + string.Join(" / ", targets) + " ...");
		Emit("  [S0] WinGet...");
		string[] directories;
		try
		{
			directories = Directory.GetDirectories("C:\\Users");
			foreach (string text in directories)
			{
				if (Environment.TickCount64 >= num)
				{
					break;
				}
				bool flag;
				switch (Path.GetFileName(text).ToLowerInvariant())
				{
				case "public":
				case "default":
				case "all users":
					flag = true;
					break;
				default:
					flag = false;
					break;
				}
				if (flag)
				{
					continue;
				}
				string path = Path.Combine(text, "AppData", "Local", "Microsoft", "WinGet", "Packages");
				if (!Directory.Exists(path))
				{
					continue;
				}
				try
				{
					string[] directories2 = Directory.GetDirectories(path);
					foreach (string text2 in directories2)
					{
						if (wantLlama && Path.GetFileName(text2).ToLowerInvariant().Contains("ggml.llamacpp"))
						{
							string text3 = FindFile(text2, "llama-server.exe", num);
							if (text3 != null)
							{
								string directoryName = Path.GetDirectoryName(text3);
								Emit("  [S0] Hit: " + directoryName);
								return directoryName;
							}
						}
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		Emit("  [S1] PATH...");
		directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
		foreach (string text4 in directories)
		{
			if (Environment.TickCount64 >= num)
			{
				break;
			}
			if (HasAnyTarget(text4.Trim('"'), targets))
			{
				Emit("  [S1] Hit: " + text4.Trim('"'));
				return text4.Trim('"');
			}
		}
		Emit("  [S1b] Known install locations...");
		string? knownLlama = (wantLlama ? ProbeKnownLlamaServer() : ProbeKnownEngineServers(targets).FirstOrDefault());
		if (knownLlama != null)
		{
			Emit("  [S1b] Hit: " + knownLlama);
			return knownLlama;
		}
		Emit("  [S2] Drive roots...");
		string text5 = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").ToUpperInvariant();
		List<(string, int)> list = new List<(string, int)>();
		directories = new string[6] { "Program Files", "Program Files (x86)", "Users", "tools", "dev", "opt" };
		foreach (string path2 in directories)
		{
			string text6 = Path.Combine(text5 + "\\", path2);
			if (Directory.Exists(text6))
			{
				list.Add((text6, 3));
			}
		}
		directories = GetDrives();
		foreach (string text7 in directories)
		{
			if (text7.ToUpperInvariant().StartsWith(text5))
			{
				continue;
			}
			try
			{
				string[] directories2 = Directory.GetDirectories(text7);
				foreach (string item in directories2)
				{
					if (Environment.TickCount64 < num)
					{
						list.Add((item, 2));
						continue;
					}
					break;
				}
			}
			catch
			{
			}
		}
		foreach (var item3 in list)
		{
			string item2 = item3.Item1;
			if (Environment.TickCount64 >= num)
			{
				break;
			}
			if (HasAnyTarget(item2, targets))
			{
				Emit("  [S2] Hit: " + item2);
				return item2;
			}
			try
			{
				directories = Directory.GetDirectories(item2);
				foreach (string text8 in directories)
				{
					if (!Prune(Path.GetFileName(text8), 1, 5) && HasAnyTarget(text8, targets))
					{
						Emit("  [S2] Hit: " + text8);
						return text8;
					}
				}
			}
			catch
			{
			}
		}
		long num2 = Math.Max(5L, (num - Environment.TickCount64) / 1000);
		Emit($"  [S3] BFS ({num2}s)...");
		List<(string, int)> roots = (from d in GetDrives()
			select (d: d, 5)).ToList();
		string text9 = Search(targets, EngineKeywords(engineKind), roots, (string p) => HasAnyTarget(p, targets), Emit, 5, (int)num2);
		if (text9 != null)
		{
			Emit("  [S3] Hit: " + text9);
		}
		else
		{
			Emit("  Not found");
		}
		return text9;
		void Emit(string msg)
		{
			cb?.Invoke(msg);
		}
	}

	public static string? FindDshProject(Action<string>? cb = null, int timeoutSec = 45)
	{
		Emit("Searching DSH project...");
		Emit("  [S0] Known locations...");
		string? knownDsh = ProbeKnownDshRoots();
		if (knownDsh != null)
		{
			Emit("  [S0] Hit: " + knownDsh);
			return knownDsh;
		}
		Emit("  [S1] Common dirs...");
		List<(string, int)> list = new List<(string, int)>();
		string[] drives = GetDrives();
		foreach (string path in drives)
		{
			string[] array = new string[10] { "Program Files", "Program Files (x86)", "Projects", "dev", "code", "src", "repos", "work", "git", "tools" };
			foreach (string path2 in array)
			{
				string text2 = Path.Combine(path, path2);
				if (Directory.Exists(text2))
				{
					list.Add((text2, 3));
				}
			}
		}
		string folderPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		drives = new string[9] { "Projects", "dev", "code", "repos", "src", "git", "github", "Documents", "source" };
		foreach (string path3 in drives)
		{
			string text3 = Path.Combine(folderPath, path3);
			if (Directory.Exists(text3))
			{
				list.Add((text3, 2));
			}
		}
		foreach (var item2 in list)
		{
			string item = item2.Item1;
			if (IsDsh(item))
			{
				Emit("  [S1] Hit: " + item);
				return item;
			}
			try
			{
				drives = Directory.GetDirectories(item);
				foreach (string text4 in drives)
				{
					if (MatchKeyword(Path.GetFileName(text4)) && IsDsh(text4))
					{
						Emit("  [S1] Hit: " + text4);
						return text4;
					}
				}
			}
			catch
			{
			}
		}
		Emit("  [S2] BFS...");
		List<(string, int)> roots = (from d in GetDrives()
			select (d: d, 5)).ToList();
		string text5 = Search(new string[1] { "pnpm-workspace.yaml" }, new string[3] { "deepseek", "dsh", "harness" }, roots, (string p) => IsDsh(Path.GetDirectoryName(p)), Emit, 4, timeoutSec);
		if (text5 != null)
		{
			Emit("  [S2] Hit: " + text5);
		}
		else
		{
			Emit("  Not found");
		}
		return text5;
		void Emit(string msg)
		{
			cb?.Invoke(msg);
		}
		static bool MatchKeyword(string name)
		{
			string n = name.ToLowerInvariant();
			return n.Contains("deepseek") || n.Contains("dsh") || n.Contains("harness");
		}

		static bool IsDsh(string p)
		{
			try
			{
				if (!Directory.Exists(p))
				{
					return false;
				}
				if (File.Exists(Path.Combine(p, "pnpm-workspace.yaml")))
				{
					return true;
				}
				string path4 = Path.Combine(p, "package.json");
				if (File.Exists(path4))
				{
					try
					{
						string text6 = (JsonDocument.Parse(File.ReadAllText(path4)).RootElement.GetProperty("name").GetString() ?? "").ToLowerInvariant();
						if (text6.Contains("deepseek") || text6.Contains("dsh") || text6.Contains("harness"))
						{
							return true;
						}
					}
					catch
					{
					}
				}
			}
			catch
			{
			}
			return false;
		}
	}

	private static string? Search(string[] targetFns, string[] keywords, List<(string root, int pr)> roots, Func<string, bool> isTarget, Action<string>? cb = null, int maxDepth = 5, int timeout = 30)
	{
		long deadline = Environment.TickCount64 + (long)timeout * 1000L;
		int stop = 0;
		ConcurrentBag<string> results = new ConcurrentBag<string>();
		foreach (var root in roots)
		{
			string item = root.root;
			if (Interlocked.CompareExchange(ref stop, 0, 0) != 0)
			{
				break;
			}
			if (isTarget(item))
			{
				return item;
			}
		}
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var root2 in roots)
		{
			string item2 = root2.root;
			try
			{
				hashSet.Add(Path.GetPathRoot(item2) ?? "C:\\");
			}
			catch
			{
			}
		}
		string[] drives = GetDrives();
		foreach (string item3 in drives)
		{
			hashSet.Add(item3);
		}
		Parallel.ForEach(hashSet, new ParallelOptions
		{
			MaxDegreeOfParallelism = Math.Min(hashSet.Count, Math.Min(Environment.ProcessorCount, 6))
		}, delegate(string root)
		{
			Bfs(root, targetFns, keywords, isTarget, maxDepth, deadline, ref stop, results);
		});
		return results.FirstOrDefault();
	}

	private static void Bfs(string root, string[] targetFns, string[] keywords, Func<string, bool> isTarget, int maxDepth, long deadline, ref int stop, ConcurrentBag<string> results)
	{
		SortedSet<(double, int, string)> sortedSet = new SortedSet<(double, int, string)>(Comparer<(double, int, string)>.Create(delegate((double, int, string) a, (double, int, string) b)
		{
			int num = a.Item1.CompareTo(b.Item1);
			if (num != 0)
			{
				return num;
			}
			num = a.Item2.CompareTo(b.Item2);
			return (num != 0) ? num : string.Compare(a.Item3, b.Item3, StringComparison.Ordinal);
		}));
		sortedSet.Add((H(Path.GetFileName(root), keywords), 0, root));
		while (sortedSet.Count > 0 && Interlocked.CompareExchange(ref stop, 0, 0) == 0 && Environment.TickCount64 < deadline)
		{
			(double, int, string) min = sortedSet.Min;
			sortedSet.Remove(min);
			(double, int, string) tuple = min;
			int item = tuple.Item2;
			string item2 = tuple.Item3;
			try
			{
				foreach (string item3 in Directory.EnumerateFileSystemEntries(item2))
				{
					if (Interlocked.CompareExchange(ref stop, 0, 0) != 0 || Environment.TickCount64 >= deadline)
					{
						return;
					}
					try
					{
						if (File.Exists(item3))
						{
							if (NameMatches(Path.GetFileName(item3), targetFns))
							{
								string directoryName = Path.GetDirectoryName(item3);
								if (isTarget(directoryName))
								{
									results.Add(directoryName);
									Interlocked.Exchange(ref stop, 1);
									return;
								}
							}
						}
						else if (Directory.Exists(item3))
						{
							string fileName = Path.GetFileName(item3);
							if (!Prune(fileName, item + 1, maxDepth))
							{
								sortedSet.Add(((double)(item + 1) * 1.5 + H(fileName, keywords), item + 1, item3));
							}
						}
					}
					catch
					{
					}
				}
			}
			catch
			{
			}
		}
	}

	private static double H(string name, string[] kws)
	{
		string text = name.ToLowerInvariant();
		foreach (string text2 in kws)
		{
			if (!string.IsNullOrEmpty(text2))
			{
				if (text.Contains(text2))
				{
					return 0.0;
				}
				if (text2.Length >= 3 && text.StartsWith(text2.Substring(0, 3)))
				{
					return 2.0;
				}
			}
		}
		return 15.0;
	}

	private static bool Prune(string name, int depth, int max)
	{
		if (depth > max)
		{
			return true;
		}
		string text = name.ToLowerInvariant();
		if (_blacklist.Contains(text))
		{
			return true;
		}
		if (text.StartsWith('.') && depth > 1)
		{
			return true;
		}
		return false;
	}

	/// <summary>
	/// 已知安装位置的定向探测（不依赖本机布局）：注册表 App Paths → 包管理器(scoop/choco) →
	/// LM Studio 内置后端 → 常见源码/构建/下载目录。命中即返回，避免只能靠全盘 BFS 撞运气。
	/// </summary>
	public static string? ProbeKnownLlamaServer()
	{
		return ProbeKnownLlamaServers().FirstOrDefault();
	}

	/// <summary>
	/// <see cref="ProbeKnownLlamaServer"/> 的全量收集版：同一批已知位置，收集**全部**命中而非首个
	/// （「🔍 扫描本机」要列全机所有 llama.cpp 安装）。每个命中目录都直接含 llama-server.exe。
	/// </summary>
	public static List<string> ProbeKnownLlamaServers()
	{
		List<string> hits = new List<string>();
		void Add(string dir)
		{
			hits.Add(dir);
		}
		try
		{
			foreach (RegistryKey root in new RegistryKey[2] { Registry.LocalMachine, Registry.CurrentUser })
			{
				foreach (string sub in new string[2]
				{
					"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\App Paths\\llama-server.exe",
					"SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\App Paths\\llama-server.exe"
				})
				{
					try
					{
						using RegistryKey? key = root.OpenSubKey(sub);
						if (key?.GetValue(null) is string exe && exe.Length > 0)
						{
							string? dir = Path.GetDirectoryName(exe);
							if (dir != null && File.Exists(Path.Combine(dir, "llama-server.exe")))
							{
								Add(dir);
							}
						}
					}
					catch
					{
					}
				}
			}
		}
		catch
		{
		}
		string folderPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
		string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
		foreach (string dir2 in new string[6]
		{
			Path.Combine(folderPath, "scoop", "apps", "llama.cpp", "current"),
			Path.Combine(folderPath, "scoop", "apps", "llamacpp", "current"),
			Path.Combine(local, "scoop", "apps", "llama.cpp", "current"),
			Path.Combine(common, "chocolatey", "lib", "llama.cpp", "tools"),
			Path.Combine(common, "chocolatey", "lib", "llamacpp", "tools"),
			Path.Combine(common, "chocolatey", "bin")
		})
		{
			if (File.Exists(Path.Combine(dir2, "llama-server.exe")))
			{
				Add(dir2);
			}
		}
		List<string> bases = new List<string>();
		bases.Add(folderPath);
		bases.Add(Path.Combine(folderPath, "source", "repos"));
		bases.Add(Path.Combine(folderPath, "Documents"));
		bases.Add(Path.Combine(folderPath, "Desktop"));
		bases.Add(Path.Combine(folderPath, "Downloads"));
		bases.Add(Path.Combine(local, "Programs"));
		bases.Add(local);
		foreach (string drive in GetDrives())
		{
			bases.Add(drive);
			bases.Add(Path.Combine(drive, "code"));
			bases.Add(Path.Combine(drive, "dev"));
			bases.Add(Path.Combine(drive, "Apps"));
			bases.Add(Path.Combine(drive, "tools"));
			bases.Add(Path.Combine(drive, "Program Files"));
		}
		string[] names = new string[4] { "llama.cpp", "llamacpp", "llama-cpp", "llama.cpp-master" };
		string[] subs = new string[9] { "", "bin", "build", "build\\bin", "build\\bin\\Release", "build\\bin\\Debug", "Release", "windows", "llama.cpp" };
		foreach (string text7 in bases)
		{
			if (File.Exists(Path.Combine(text7, "llama-server.exe")))
			{
				Add(text7);
			}
			foreach (string text8 in names)
			{
				string text9 = Path.Combine(text7, text8);
				foreach (string text10 in subs)
				{
					string text11 = ((text10.Length == 0) ? text9 : Path.Combine(text9, text10));
					if (File.Exists(Path.Combine(text11, "llama-server.exe")))
					{
						Add(text11);
					}
				}
			}
		}

		// 兜底：LM Studio / 其它编辑器内置的 llama.cpp 后端（版本号由编辑器管理，优先级低于专用安装目录）
		foreach (string backends in new string[4]
		{
			Path.Combine(folderPath, ".lmstudio", "extensions", "backends"),
			Path.Combine(local, ".lmstudio", "extensions", "backends"),
			Path.Combine(roaming, "LM Studio", "extensions", "backends"),
			Path.Combine(local, "LM Studio", "extensions", "backends")
		})
		{
			try
			{
				if (!Directory.Exists(backends))
				{
					continue;
				}
				foreach (string sub2 in Directory.GetDirectories(backends))
				{
					if (File.Exists(Path.Combine(sub2, "llama-server.exe")))
					{
						Add(sub2);
					}
				}
			}
			catch
			{
			}
		}
		return hits;
	}

	/// <summary>
	/// <see cref="FindLlamaServer"/> 的全量收集版（「🔍 扫描本机」）：同一套分阶段策略
	/// （WinGet → PATH → 已知位置 → 盘根优先目录 → 关键词 BFS），但收集**全部**命中、
	/// 不因找到第一个就停。每个命中目录都直接含对应引擎的 serve exe。
	/// 返回值已按路径去重（大小写不敏感）并折叠「父目录 + bin/build 等同一安装」的嵌套命中。
	/// engineKind="all" 一遍收 llama/arcint 两族安装。</summary>
	public static List<string> FindAllLlamaServers(Action<string>? cb = null, int timeoutSec = 60, string? engineKind = null)
	{
		string[] targets = EngineTargets(engineKind);
		bool wantLlama = WantsLlama(targets);
		bool wantEngine = targets.Length > 1 || !wantLlama;
		long deadline = Environment.TickCount64 + (long)timeoutSec * 1000L;
		List<string> hits = new List<string>();
		void Emit(string msg)
		{
			cb?.Invoke(msg);
		}
		Emit("  [S0] WinGet...");
		try
		{
			string[] users = Directory.GetDirectories("C:\\Users");
			foreach (string user in users)
			{
				if (Environment.TickCount64 >= deadline)
				{
					break;
				}
				switch (Path.GetFileName(user).ToLowerInvariant())
				{
				case "public":
				case "default":
				case "all users":
					continue;
				}
				string wg = Path.Combine(user, "AppData", "Local", "Microsoft", "WinGet", "Packages");
				if (!Directory.Exists(wg))
				{
					continue;
				}
				try
				{
					foreach (string pkg in Directory.GetDirectories(wg))
					{
						if (wantLlama && Path.GetFileName(pkg).ToLowerInvariant().Contains("ggml.llamacpp"))
						{
							foreach (string dir in FindAllFiles(pkg, "llama-server.exe", deadline))
							{
								string? parent = Path.GetDirectoryName(dir);
								if (parent != null)
								{
									hits.Add(parent);
									Emit("  [S0] Hit: " + parent);
								}
							}
						}
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		Emit("  [S1] PATH...");
		foreach (string raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
		{
			if (Environment.TickCount64 >= deadline)
			{
				break;
			}
			string p = raw.Trim('"');
			if (HasAnyTarget(p, targets))
			{
				hits.Add(p);
				Emit("  [S1] Hit: " + p);
			}
		}
		Emit("  [S1b] Known install locations...");
		List<string> knownHits = new List<string>();
		if (wantLlama)
		{
			knownHits.AddRange(ProbeKnownLlamaServers());
		}
		if (wantEngine)
		{
			knownHits.AddRange(ProbeKnownEngineServers(targets));
		}
		foreach (string known in knownHits)
		{
			hits.Add(known);
			Emit("  [S1b] Hit: " + known);
		}
		Emit("  [S2] Drive roots...");
		string sysDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").ToUpperInvariant();
		List<string> roots = new List<string>();
		foreach (string common in new string[6] { "Program Files", "Program Files (x86)", "Users", "tools", "dev", "opt" })
		{
			string p = Path.Combine(sysDrive + "\\", common);
			if (Directory.Exists(p))
			{
				roots.Add(p);
			}
		}
		foreach (string drive in GetDrives())
		{
			if (drive.ToUpperInvariant().StartsWith(sysDrive, StringComparison.Ordinal))
			{
				continue;
			}
			try
			{
				roots.AddRange(Directory.GetDirectories(drive));
			}
			catch
			{
			}
		}
		foreach (string root in roots)
		{
			if (Environment.TickCount64 >= deadline)
			{
				break;
			}
			if (HasAnyTarget(root, targets))
			{
				hits.Add(root);
				Emit("  [S2] Hit: " + root);
			}
			try
			{
				foreach (string sub in Directory.GetDirectories(root))
				{
					if (!Prune(Path.GetFileName(sub), 1, 5) && HasAnyTarget(sub, targets))
					{
						hits.Add(sub);
						Emit("  [S2] Hit: " + sub);
					}
				}
			}
			catch
			{
			}
		}
		int leftSec = (int)Math.Max(5L, (deadline - Environment.TickCount64) / 1000);
		Emit($"  [S3] BFS 收集模式 ({leftSec}s)...");
		List<(string, int)> bfsRoots = GetDrives().Select(d => (d, 5)).ToList();
		SearchAll(targets, EngineKeywords(engineKind), bfsRoots,
			(string p) => HasAnyTarget(p, targets), Emit, 5, leftSec, hits);
		Emit($"  共 {hits.Count} 处命中（去重前）");
		return CollapseNested(hits.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
	}

	/// <summary><see cref="FindFile"/> 的收集版：递归找出 startDir 下所有名为 target 的文件
	/// （迭代器不能在带 catch 的 try 里 yield, 这里用 List 收集）。</summary>
	private static List<string> FindAllFiles(string startDir, string target, long deadline)
	{
		List<string> found = new List<string>();
		try
		{
			foreach (string f in Directory.GetFiles(startDir))
			{
				if (Path.GetFileName(f).Equals(target, StringComparison.OrdinalIgnoreCase))
				{
					found.Add(f);
				}
			}
			if (Environment.TickCount64 >= deadline)
			{
				return found;
			}
			foreach (string d in Directory.GetDirectories(startDir))
			{
				found.AddRange(FindAllFiles(d, target, deadline));
			}
		}
		catch
		{
		}
		return found;
	}

	/// <summary><see cref="Search"/> 的收集版：无提前终止/stop 标志，BFS 把**每一处**命中都加进
	/// results（「扫描本机」要列全机所有安装，而不是首个命中即停）。</summary>
	private static void SearchAll(string[] targetFns, string[] keywords, List<(string root, int pr)> roots,
		Func<string, bool> isTarget, Action<string>? cb, int maxDepth, int timeout, List<string> results)
	{
		long deadline = Environment.TickCount64 + (long)timeout * 1000L;
		HashSet<string> driveSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var root in roots)
		{
			try
			{
				driveSet.Add(Path.GetPathRoot(root.root) ?? "C:\\");
			}
			catch
			{
			}
		}
		foreach (string d in GetDrives())
		{
			driveSet.Add(d);
		}
		Parallel.ForEach(driveSet, new ParallelOptions
		{
			MaxDegreeOfParallelism = Math.Min(driveSet.Count, Math.Min(Environment.ProcessorCount, 6))
		}, delegate (string root)
		{
			BfsAll(root, targetFns, keywords, isTarget, maxDepth, deadline, results);
		});
	}

	/// <summary><see cref="Bfs"/> 的收集版：命中后加入 results 继续扫，不设 stop。</summary>
	private static void BfsAll(string root, string[] targetFns, string[] keywords, Func<string, bool> isTarget,
		int maxDepth, long deadline, List<string> results)
	{
		// results 由 Parallel.ForEach 的多分区并发追加，加锁保护
		SortedSet<(double, int, string)> frontier = new SortedSet<(double, int, string)>(Comparer<(double, int, string)>.Create(delegate ((double, int, string) a, (double, int, string) b)
		{
			int num = a.Item1.CompareTo(b.Item1);
			if (num != 0)
			{
				return num;
			}
			num = a.Item2.CompareTo(b.Item2);
			return (num != 0) ? num : string.Compare(a.Item3, b.Item3, StringComparison.Ordinal);
		}));
		frontier.Add((H(Path.GetFileName(root), keywords), 0, root));
		while (frontier.Count > 0 && Environment.TickCount64 < deadline)
		{
			(double, int, string) min = frontier.Min;
			frontier.Remove(min);
			string dir = min.Item3;
			try
			{
				foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
				{
					if (Environment.TickCount64 >= deadline)
					{
						return;
					}
					try
					{
						if (File.Exists(entry))
						{
							if (NameMatches(Path.GetFileName(entry), targetFns))
							{
								string? parent = Path.GetDirectoryName(entry);
								if (parent != null && isTarget(parent))
								{
									lock (results)
									{
										results.Add(parent);
									}
								}
							}
						}
						else if (Directory.Exists(entry))
						{
							string name = Path.GetFileName(entry);
							if (!Prune(name, min.Item2 + 1, maxDepth))
							{
								frontier.Add(((double)(min.Item2 + 1) * 1.5 + H(name, keywords), min.Item2 + 1, entry));
							}
						}
					}
					catch
					{
					}
				}
			}
			catch
			{
			}
		}
	}

	/// <summary>纯结构/构建产物的目录名——作为「同一份安装/checkout」归并时的收拢层。</summary>
	private static readonly HashSet<string> GenericProjectLeaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"bin", "build", "release", "debug", "windows", "target", "dist", "output", "package", "tools", "current", "backends"
	};

	/// <summary>折叠重复命中，一次安装只留一处：
	/// ① 子目录路径恰为父目录 + FindLlamaServerExe 认识的相对段（bin/…）→ 只留父；
	/// ② 同一 checkout 的 bin\ 与 build\bin\ 并存（构建产物双份 exe，2026-11-23 实测 lcsrc-dg/
	/// llama.cpp-dgalli1 各双列）→ 按「项目根」归并，留排序首个（与 FindLlamaServerExe 对
	/// 同一目录的解析序 bin 优先一致）。</summary>
	private static List<string> CollapseNested(List<string> dirs)
	{
		string[] rels = new string[] { "bin", "build\\bin\\Release", "build\\bin", "Release", "windows", "build\\bin\\Debug", "build" };
		List<string> kept = new List<string>();
		Dictionary<string, string> byProjectRoot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string dir in dirs.OrderBy(p => p.Length))
		{
			bool nested = false;
			foreach (string parent in kept)
			{
				try
				{
					string rel = Path.GetRelativePath(parent, dir);
					if (rel.StartsWith("..") || Path.IsPathRooted(rel))
					{
						continue;
					}
					foreach (string r in rels)
					{
						if (string.Equals(rel.TrimEnd('\\'), r, StringComparison.OrdinalIgnoreCase))
						{
							nested = true;
							break;
						}
					}
				}
				catch
				{
				}
				if (nested)
				{
					break;
				}
			}
			if (nested)
			{
				continue;
			}
			string rootKey = ProjectRootKey(dir);
			if (byProjectRoot.ContainsKey(rootKey))
			{
				// 同一项目根的兄弟构建产物目录: 先到者即 FindLlamaServerExe 的解析命中（bin 先于 build\bin）,
				// 后来者丢弃——登记两处只会让「检查更新」对同一份源码树跑两遍
				continue;
			}
			byProjectRoot[rootKey] = dir;
			kept.Add(dir);
		}
		return kept;
	}

	/// <summary>项目根（归并键）：当前层是纯结构名（bin/build/Release 等）就向上收拢（≤3 层，
	/// 不越过盘根），返回小写化路径。proj2\bin 与 proj2\build\bin 因此都收到 proj2、归并为一处。</summary>
	private static string ProjectRootKey(string dir)
	{
		string cur = dir.TrimEnd('\\', '/');
		for (int up = 0; up < 3; up++)
		{
			string leaf = Path.GetFileName(cur);
			if (string.IsNullOrEmpty(leaf) || !GenericProjectLeaves.Contains(leaf))
			{
				break;
			}
			string? parent = Path.GetDirectoryName(cur);
			if (string.IsNullOrEmpty(parent))
			{
				break;
			}
			// 盘根不作收拢目标: C:\bin 与 C:\tools 是两份独立安装, 不因都挂在盘根而合并
			if (string.Equals(Path.GetPathRoot(parent), parent, StringComparison.OrdinalIgnoreCase))
			{
				break;
			}
			cur = parent;
		}
		return cur.ToLowerInvariant();
	}

	/// <summary>DSH 检出目录的已知候选（不再写死本机路径）：家目录/常见代码目录/各盘根 + 关键词子目录。</summary>
	public static string? ProbeKnownDshRoots()
	{
		string folderPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		List<string> list = new List<string>();
		list.Add(Path.Combine(folderPath, "deepseek-harness"));
		list.Add(Path.Combine(folderPath, "dsh"));
		list.Add(Path.Combine(folderPath, "code", "deepseek-harness"));
		list.Add(Path.Combine(folderPath, "source", "repos", "deepseek-harness"));
		list.Add(Path.Combine(folderPath, "Documents", "deepseek-harness"));
		list.Add(Path.Combine(local, "Programs", "deepseek-harness"));
		foreach (string drive in GetDrives())
		{
			list.Add(Path.Combine(drive, "deepseek-harness"));
			list.Add(Path.Combine(drive, "dsh"));
			list.Add(Path.Combine(drive, "code", "deepseek-harness"));
			list.Add(Path.Combine(drive, "dev", "deepseek-harness"));
			list.Add(Path.Combine(drive, "src", "deepseek-harness"));
			list.Add(Path.Combine(drive, "Program files", "deepseek-harness"));
			list.Add(Path.Combine(drive, "Program Files", "deepseek-harness"));
			try
			{
				foreach (string text12 in Directory.GetDirectories(drive))
				{
					string text13 = Path.GetFileName(text12).ToLowerInvariant();
					if (text13.Contains("deepseek") || text13.Contains("dsh") || text13.Contains("harness"))
					{
						list.Add(text12);
					}
				}
			}
			catch
			{
			}
		}
		foreach (string text14 in list)
		{
			if (IsDshProjectDir(text14))
			{
				return text14;
			}
		}
		return null;
	}

	/// <summary>DSH 检出目录判据（供定向探测复用；与 FindDshProject 内 IsDsh 同义）。</summary>
	private static bool IsDshProjectDir(string p)
	{
		try
		{
			if (!Directory.Exists(p))
			{
				return false;
			}
			if (File.Exists(Path.Combine(p, "pnpm-workspace.yaml")))
			{
				return true;
			}
			if (File.Exists(Path.Combine(p, "apps", "cli", "package.json")) && Directory.Exists(Path.Combine(p, "packages")))
			{
				return true;
			}
			string text15 = Path.Combine(p, "package.json");
			if (File.Exists(text15))
			{
				string text16 = (JsonDocument.Parse(File.ReadAllText(text15)).RootElement.GetProperty("name").GetString() ?? "").ToLowerInvariant();
				if (text16.Contains("deepseek") || text16.Contains("dsh") || text16.Contains("harness"))
				{
					return true;
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private static string[] GetDrives()
	{
		return (from d in DriveInfo.GetDrives()
			where d.IsReady
			select d.Name).ToArray();
	}

	private static string? FindFile(string dir, string target, long deadline)
	{
		try
		{
			foreach (string item in Directory.EnumerateFileSystemEntries(dir))
			{
				if (Environment.TickCount64 >= deadline)
				{
					return null;
				}
				try
				{
					if (File.Exists(item) && Path.GetFileName(item).Equals(target, StringComparison.OrdinalIgnoreCase))
					{
						return item;
					}
					if (Directory.Exists(item))
					{
						string text = FindFile(item, target, deadline);
						if (text != null)
						{
							return text;
						}
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		return null;
	}
}
