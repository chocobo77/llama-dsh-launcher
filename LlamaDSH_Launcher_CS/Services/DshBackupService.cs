using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// DSH 插件环境完整备份/跨机恢复。设计锚点（2026-11-27 勘探实证）：
///
/// - 插件文件本体进备份（node_modules 整树，排除 pnpm 元数据），恢复是纯文件落位、
///   **离线完成、不跑 pnpm install**——很多插件是 file: 本地包/社区发布，换环境重新收集
///   太费劲，恢复必须版本分毫不差。pnpm hoisted 布局的真实文件全在顶层（本机 0 符号链接），
///   排除 `.pnpm\`、`.modules.yaml`、`.package-map.json`、`.pnpm-workspace-state-v1.json`
///   （内嵌机器绝对路径的 pnpm 元数据，运行时不需要，将来 pnpm 会重建）。
/// - 配置层五件套：package.json（依赖+bundles）/ cordis.patch.yml / .dsh-market/state.json /
///   pnpm-workspace.yaml（剥 storeDir 与绝对 allowBuilds 键）/ compatibility.json，
///   外加引用的 packages/*.tgz 与 pinned_plugins.json。
/// - 跨平台：绝对 file: 依赖改写为 `file:../../packages/<名>`（相对 profile，双端一致）；
///   zip 内路径统一 `/`；manifest 记录逐文件 sha256，恢复前整包校验，损坏即拒。
/// - DSH_HOME 双端一致（env 或 ~/./.dsh），格式可直接被 Linux 启动器实现。
/// </summary>
public static class DshBackupService
{
	public const string FormatId = "llamadsh-dsh-plugin-backup";
	public const int FormatVersion = 1;

	/// <summary>不进备份的 pnpm 元数据（机器特定，运行时不需要）。</summary>
	private static readonly HashSet<string> NmExcludedFiles = new(StringComparer.OrdinalIgnoreCase)
	{
		".modules.yaml", ".package-map.json", ".pnpm-workspace-state-v1.json"
	};

	private const string NmExcludedDir = ".pnpm";

	// ============================== 备份 ==============================

	/// <summary>备份插件环境到 zip。只读磁盘，允许 DSH 运行中执行。返回摘要消息。</summary>
	public static string Backup(string dshDir, string profile, string zipPath, Action<string>? log = null)
	{
		string prof = ValidateProfileName(profile);
		string home = DshCompatService.ResolveDshHome();
		string profileDir = DshCompatService.ResolveProfileDir(prof);
		if (!Directory.Exists(profileDir))
		{
			throw new InvalidOperationException("profile 目录不存在: " + profileDir);
		}
		log?.Invoke("[插件备份] profile=" + prof + "  home=" + home);

		// ---- 配置层（改写为可移植形态后入包）----
		string packageJsonPath = Path.Combine(profileDir, "package.json");
		if (!File.Exists(packageJsonPath))
		{
			throw new InvalidOperationException("profile 缺 package.json（不是合法 profile）: " + packageJsonPath);
		}
		string packageJsonRaw = File.ReadAllText(packageJsonPath);
		string packageJsonPortable = RewriteDepsForPortability(packageJsonRaw);
		int rewritten = CountAbsoluteFileSpecs(packageJsonRaw);
		if (rewritten > 0)
		{
			log?.Invoke($"[插件备份] package.json: {rewritten} 个绝对 file: 依赖已改写为相对 packages/ 形态（跨机可移植）");
		}

		string? workspaceText = ReadIfExists(Path.Combine(profileDir, "pnpm-workspace.yaml"));
		string? workspacePortable = workspaceText == null ? null : StripWorkspaceForPortability(workspaceText, log);

		List<(string ZipPath, byte[] Content)> entries = new();
		void AddText(string zipPath, string text) => entries.Add((zipPath, System.Text.Encoding.UTF8.GetBytes(text)));
		AddText("profile/package.json", packageJsonPortable);
		void AddFileIfExists(string zipPath, string src)
		{
			if (File.Exists(src))
			{
				entries.Add((zipPath, File.ReadAllBytes(src)));
			}
		}
		AddFileIfExists("profile/cordis.patch.yml", Path.Combine(profileDir, "cordis.patch.yml"));
		if (workspacePortable != null)
		{
			AddText("profile/pnpm-workspace.yaml", workspacePortable);
		}
		AddFileIfExists("profile/compatibility.json", Path.Combine(profileDir, "compatibility.json"));
		AddFileIfExists("profile/.dsh-market/state.json", Path.Combine(profileDir, ".dsh-market", "state.json"));
		AddFileIfExists("profile/.npmrc", Path.Combine(profileDir, ".npmrc"));
		AddFileIfExists("profile/.env", Path.Combine(profileDir, ".env"));
		AddFileIfExists("profile/config.toml", Path.Combine(profileDir, "config.toml"));
		AddFileIfExists("pinned_plugins.json", Path.Combine(home, "pinned_plugins.json"));

		// ---- file: 依赖引用的 tgz（相对名从重写后的 package.json 收集）----
		List<string> tgzNames = CollectReferencedTgz(packageJsonPortable);
		foreach (string name in tgzNames)
		{
			string src = Path.Combine(home, "packages", name);
			if (File.Exists(src))
			{
				entries.Add(("packages/" + name, File.ReadAllBytes(src)));
			}
			else
			{
				log?.Invoke("[插件备份] [警告] 依赖引用的本地包缺失: " + src);
			}
		}
		log?.Invoke($"[插件备份] 配置层 {entries.Count} 个文件 + 引用本地包 {tgzNames.Count} 个");

		// ---- node_modules 整树（排除 pnpm 元数据）----
		string nmDir = Path.Combine(profileDir, "node_modules");
		int nmFiles = 0;
		long nmBytes = 0;
		if (Directory.Exists(nmDir))
		{
			// 不跟随 reparse point(junction/symlink)：默认 EnumerateFiles 会展开 pnpm isolated
			// 布局的顶层 junction(.pnpm 虚拟库)与 file:/link: 依赖指向的外部源码树——按路径名做
			// 的 .pnpm 排除失效、备份膨胀数 GB、成环时枚举不终止。hoisted 布局(本机)0 链接不受影响；
			// 链接布局下被跳过的包恢复后由 pnpm 补链，宁可缺不可爆。
			var eo = new EnumerationOptions
			{
				RecurseSubdirectories = true,
				IgnoreInaccessible = true,
				AttributesToSkip = FileAttributes.ReparsePoint,
			};
			foreach (string file in Directory.EnumerateFiles(nmDir, "*", eo))
			{
				string rel = Path.GetRelativePath(nmDir, file);
				string[] parts = rel.Split('\\', '/');
				if (parts.Any(p => string.Equals(p, NmExcludedDir, StringComparison.OrdinalIgnoreCase)))
				{
					continue;
				}
				if (NmExcludedFiles.Contains(Path.GetFileName(file)))
				{
					continue;
				}
				entries.Add(("nm/" + rel.Replace('\\', '/'), File.ReadAllBytes(file)));
				nmFiles++;
				nmBytes += new FileInfo(file).Length;
				if (nmFiles % 2000 == 0)
				{
					log?.Invoke($"[插件备份] node_modules 已收集 {nmFiles} 个文件…");
				}
			}
		}
		else
		{
			log?.Invoke("[插件备份] [警告] profile 没有 node_modules（插件未安装）——只备份配置层");
		}

		// ---- advisory: 配置文件里的机器特定路径 ----
		foreach (string text in new[] { packageJsonPortable, workspacePortable, ReadIfExists(Path.Combine(profileDir, "cordis.patch.yml")) })
		{
			if (text != null)
			{
				AdvisoryScan(text, log);
			}
		}

		// ---- manifest（逐文件 sha256）----
		string head = "";
		try { head = DshMaintenance.GetGitHead(dshDir) ?? ""; } catch { }
		var manifest = new Dictionary<string, object>
		{
			["format"] = FormatId,
			["version"] = FormatVersion,
			["created"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
			["sourcePlatform"] = Environment.OSVersion.Platform.ToString(),
			["profile"] = prof,
			["dshHead"] = head,
			["files"] = entries.Select(delegate ((string ZipPath, byte[] Content) e)
			{
				return new Dictionary<string, object>
				{
					["path"] = e.ZipPath,
					["sha256"] = Convert.ToHexString(SHA256.HashData(e.Content)).ToLowerInvariant(),
					["bytes"] = e.Content.Length,
				};
			}).ToList(),
			["excluded"] = new[] { "node_modules/.pnpm", ".modules.yaml", ".package-map.json", ".pnpm-workspace-state-v1.json", "pnpm-lock.yaml", "运行数据(sessions/storages/redteam/task-board 等)", ".credentials.yaml" },
		};
		entries.Add(("manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest)));

		// ---- 写 zip ----
		string? outDir = Path.GetDirectoryName(Path.GetFullPath(zipPath));
		if (!string.IsNullOrEmpty(outDir))
		{
			Directory.CreateDirectory(outDir);
		}
		log?.Invoke($"[插件备份] 共 {entries.Count} 个条目（node_modules {nmFiles} 个文件 / {nmBytes / 1024 / 1024}MB 原始），写入 {zipPath} …");
		using (FileStream fs = File.Create(zipPath))
		using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Create))
		{
			foreach ((string zipPath2, byte[] content) in entries)
			{
				ZipArchiveEntry e = zip.CreateEntry(zipPath2, CompressionLevel.Optimal);
				using Stream s = e.Open();
				s.Write(content, 0, content.Length);
			}
		}
		long zipBytes = new FileInfo(zipPath).Length;
		string msg = $"插件环境备份完成: {entries.Count} 个条目（插件文件 {nmFiles} 个），zip {zipBytes / 1024 / 1024}MB → {zipPath}";
		log?.Invoke("[插件备份] " + msg);
		return msg;
	}

	// ============================== 恢复 ==============================

	/// <summary>从备份 zip 恢复插件环境——**叠加语义：重复就覆盖，目标机独有的一律保留**。
	/// node_modules 覆盖式叠加（同名文件以备份为准，目标机多出的插件不动）；配置层合并
	/// （package.json 依赖/bundles 并集、patch.yml 块级合并同名覆盖、state/compatibility 深合并、
	/// pnpm-workspace 保留目标机自身只补 allowBuilds）。**调用方必须先确认 DSH 已停止**
	/// （要写 node_modules）；与兼容修复共用 RepairGate 串行。纯文件落位，不联网。</summary>
	public static string Restore(string dshDir, string profile, string zipPath, Action<string>? log = null)
	{
		string prof = ValidateProfileName(profile);
		string home = DshCompatService.ResolveDshHome();
		string profileDir = DshCompatService.ResolveProfileDir(prof);
		log?.Invoke("[插件恢复] profile=" + prof + "  home=" + home + "  包=" + zipPath);

		if (!DshCompatService.RepairGate.Wait(TimeSpan.FromSeconds(5)))
		{
			log?.Invoke("[插件恢复] 另一个兼容修复/恢复正在进行，排队等待 …");
			if (!DshCompatService.RepairGate.Wait(TimeSpan.FromMinutes(20)))
			{
				throw new TimeoutException("等待修复/恢复闸门超时（20 分钟）");
			}
		}
		try
		{
			return RestoreCore(dshDir, prof, home, profileDir, zipPath, log);
		}
		finally
		{
			DshCompatService.RepairGate.Release();
		}
	}

	private static string RestoreCore(string dshDir, string prof, string home, string profileDir, string zipPath, Action<string>? log)
	{
		if (!File.Exists(zipPath))
		{
			throw new FileNotFoundException("备份包不存在: " + zipPath);
		}
		string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff");

		// ---- 第一遍: 全量读入 + 校验（任何问题都在落盘前发现）----
		Dictionary<string, byte[]> contents = new(StringComparer.Ordinal);
		Dictionary<string, (string Sha, long Bytes)>? manifestFiles = null;
		string? manifestProfile = null;
		using (FileStream fs = File.OpenRead(zipPath))
		using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Read))
		{
			foreach (ZipArchiveEntry e in zip.Entries)
			{
				if (string.IsNullOrEmpty(e.Name) && e.FullName.EndsWith("/"))
				{
					continue; // 目录条目
				}
				ValidateEntryPath(e.FullName);
				byte[] data;
				using (Stream s = e.Open())
				using (var ms = new MemoryStream((int)Math.Max(0, (int)e.Length)))
				{
					s.CopyTo(ms);
					data = ms.ToArray();
				}
				if (e.FullName == "manifest.json")
				{
					(manifestFiles, manifestProfile) = ParseManifest(data);
					continue;
				}
				contents[e.FullName] = data;
			}
		}
		if (manifestFiles == null)
		{
			throw new InvalidDataException("备份包缺 manifest.json——不是启动器产出的插件备份");
		}
		if (manifestProfile != null && !string.Equals(manifestProfile, prof, StringComparison.Ordinal))
		{
			log?.Invoke($"[插件恢复] [提示] 备份来自 profile「{manifestProfile}」，恢复到「{prof}」（bundle 清单内的名字不变）");
		}
		int bad = 0;
		List<string> unregistered = new List<string>();
		foreach ((string path, byte[] data) in contents)
		{
			if (manifestFiles.TryGetValue(path, out (string Sha, long Bytes) expect))
			{
				string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
				if (!string.Equals(sha, expect.Sha, StringComparison.Ordinal) || data.Length != expect.Bytes)
				{
					log?.Invoke($"[插件恢复] [错误] 校验失败: {path}");
					bad++;
				}
			}
			else
			{
				// 不是本服务产出的内容混进了包(或 manifest 被换过): sha 无从校验, 一律拒绝——
				// 「整包校验、损坏即拒」的口径不含"未登记但照装"
				unregistered.Add(path);
			}
		}
		if (bad > 0 || unregistered.Count > 0)
		{
			string why = bad > 0 ? $"sha256 校验失败 {bad} 条" : "";
			if (unregistered.Count > 0)
			{
				why += (why.Length > 0 ? "；" : "") + "manifest 未登记条目 " + unregistered.Count
					+ " 条（如 " + string.Join(", ", unregistered.Take(3)) + "）";
			}
			throw new InvalidDataException("备份包校验不通过——" + why + "。文件损坏或不是启动器产出的备份，拒绝恢复");
		}
		log?.Invoke($"[插件恢复] 完整性校验通过: {contents.Count} 个条目");

		// ---- 第二遍: 落盘（叠加语义: 重复就覆盖, 目标机独有保留）----
		Directory.CreateDirectory(profileDir);
		int cfgFiles = 0, tgzFiles = 0, nmFiles = 0;
		foreach ((string path, byte[] data) in contents)
		{
			if (path.StartsWith("profile/", StringComparison.Ordinal))
			{
				string rel = path["profile/".Length..];
				string dest = SafeJoin(profileDir, rel);
				switch (rel)
				{
					case "package.json":
						MergeIntoFile(dest, data, stamp, (t, b) => MergePackageJson(t, b, log), "package.json 依赖/bundles 合并", log);
						break;
				case "cordis.patch.yml":
					MergeIntoFile(dest, data, stamp, (t, b) => MergePatchText(t, b, log), "cordis.patch.yml 块级合并", log);
					break;
				case "pnpm-workspace.yaml":
					MergeIntoFile(dest, data, stamp, (t, b) => MergeWorkspaceText(t, b, log), "pnpm-workspace.yaml 补 allowBuilds", log);
					break;
					case ".dsh-market/state.json":
						MergeIntoFile(dest, data, stamp, (t, b) => MergeJsonDeep(t, b, UnionKey: "disabled", log), "market state 深合并", log);
						break;
					case "compatibility.json":
						MergeIntoFile(dest, data, stamp, (t, b) => MergeJsonDeep(t, b, UnionKey: null, log), "compatibility.json 深合并", log);
						break;
					default:
						WriteWithBackup(dest, data, stamp, log);
						break;
				}
				cfgFiles++;
			}
			else if (path.StartsWith("packages/", StringComparison.Ordinal))
			{
				string dest = SafeJoin(Path.Combine(home, "packages"), path["packages/".Length..]);
				Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
				File.WriteAllBytes(dest, data);
				tgzFiles++;
			}
			else if (path == "pinned_plugins.json")
			{
				WriteWithBackup(SafeJoin(home, "pinned_plugins.json"), data, stamp, log);
				cfgFiles++;
			}
			else if (path.StartsWith("nm/", StringComparison.Ordinal))
			{
				// node_modules 覆盖式叠加放在配置层之后（下方统一处理，这里只计数）
				nmFiles++;
			}
			else
			{
				throw new InvalidDataException("备份包含未知条目前缀: " + path);
			}
		}

		// node_modules: 覆盖式叠加——同名文件以备份为准（覆盖前逐文件留底），目标机多出的
		// 插件目录原样保留（叠加/重复覆盖，正是「不重新收集」与「不毁掉目标机已有环境」的交集）
		string nmDir = Path.Combine(profileDir, "node_modules");
		if (nmFiles > 0)
		{
			foreach (string old in Directory.GetDirectories(profileDir, "node_modules.bak-dshrestore-*"))
			{
				log?.Invoke("[插件恢复] 清理上一次恢复保留的旧目录: " + Path.GetFileName(old));
				try { Directory.Delete(old, recursive: true); } catch { }
			}
			Directory.CreateDirectory(nmDir);
			int overwritten = 0;
			string? bakDir = null;
			foreach ((string path, byte[] data) in contents)
			{
				if (!path.StartsWith("nm/", StringComparison.Ordinal))
				{
					continue;
				}
				string rel = path["nm/".Length..];
				string dest = SafeJoin(nmDir, rel);
				if (File.Exists(dest))
				{
					if (bakDir == null)
					{
						bakDir = nmDir + ".bak-dshrestore-" + stamp;
						Directory.CreateDirectory(bakDir);
					}
					string bakFile = SafeJoin(bakDir, rel);
					Directory.CreateDirectory(Path.GetDirectoryName(bakFile)!);
					File.Copy(dest, bakFile, true);
					overwritten++;
				}
			}
			foreach ((string path, byte[] data) in contents)
			{
				if (!path.StartsWith("nm/", StringComparison.Ordinal))
				{
					continue;
				}
				string dest = SafeJoin(nmDir, path["nm/".Length..]);
				Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
				File.WriteAllBytes(dest, data);
			}
			log?.Invoke($"[插件恢复] node_modules 叠加完成: 共 {nmFiles} 个文件（覆盖 {overwritten} 个，原文件已留底 "
				+ (bakDir == null ? "无冲突" : Path.GetFileName(bakDir)) + "；目标机独有插件原样保留）");
			log?.Invoke("[插件恢复] [提示] 同名插件以备份版本为准；若目标机旧版本在包目录里残留多余文件导致异常，删除该插件目录后重新恢复或跑一次插件修复即可。");
		}

		// 恢复时兜底再改写一次绝对 file: 依赖——只改指向 <home>\packages 的（与相对形态等价），
		// 目标机自己指向别处的 file: 依赖不动（叠加语义下尤其要保住目标机已有环境）
		string pjPath = Path.Combine(profileDir, "package.json");
		if (File.Exists(pjPath))
		{
			string raw = File.ReadAllText(pjPath);
			string rewritten = RewriteHomePackageSpecs(raw, home);
			if (rewritten != raw)
			{
				log?.Invoke("[插件恢复] package.json 指向 <home>\\packages 的绝对 file: 依赖已改写为相对形态（跨机等价）");
				DshCompatService.WriteFileAtomic(pjPath, rewritten);
			}
		}
		// 旧 lockfile 与重写后的 specifier 不匹配，且备份本就不携带——目标机如有也删掉
		string lockPath = Path.Combine(profileDir, "pnpm-lock.yaml");
		if (File.Exists(lockPath))
		{
			File.Copy(lockPath, lockPath + ".bak-dshrestore-" + stamp, true);
			File.Delete(lockPath);
			log?.Invoke("[插件恢复] 已移走目标机旧 pnpm-lock.yaml（与恢复后的依赖形态不匹配；.bak-dshrestore-* 留底）");
		}

		log?.Invoke($"[插件恢复] 落位完成: 配置 {cfgFiles} · 本地包 {tgzFiles} · 插件文件 {nmFiles}");
		log?.Invoke("[插件恢复] [提示] 恢复为纯文件落位（离线）。若个别插件含平台原生依赖，在新环境跑一次「插件管理」的安装/修复即可补齐。");

		// 权威验收: dump-config 逐 bundle 实际加载
		log?.Invoke("[插件恢复] 运行兼容检查验收（--dump-config 逐 bundle 加载）…");
		DshCompatReport rep = DshCompatService.Audit(dshDir, prof, log, includeDumpConfig: true);
		log?.Invoke("[插件恢复] 验收: 错误 " + rep.ErrorCount + " · 警告 " + rep.WarningCount + " · 可修复 " + rep.RepairableCount);
		return $"插件环境恢复完成: 配置 {cfgFiles} · 本地包 {tgzFiles} · 插件文件 {nmFiles}（验收: 错误 {rep.ErrorCount} · 警告 {rep.WarningCount}）";
	}

	// ============================== 改写与校验 ==============================

	/// <summary>profile 名穿越拒绝（对齐 Linux compat.py 语义）。</summary>
	private static string ValidateProfileName(string profile)
	{
		string name = (profile ?? "").Trim();
		if (name.Length == 0)
		{
			name = DshCompatService.DefaultProfile;
		}
		if (name.Contains('/') || name.Contains('\\') || name.Contains("..") ||
			string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase))
		{
			throw new ArgumentException("非法 profile 名: " + name);
		}
		return name;
	}

	/// <summary>zip 条目路径校验（zip-slip）：禁绝对路径/盘符/.. 越界，移植 Linux filter="data" 语义。</summary>
	private static void ValidateEntryPath(string fullName)
	{
		string p = fullName.Replace('\\', '/');
		if (Path.IsPathRooted(fullName) || p.StartsWith('/') || p.Contains("..") ||
			Regex.IsMatch(p, @"^[A-Za-z]:"))
		{
			throw new InvalidDataException("备份包含非法条目路径（疑似路径穿越）: " + fullName);
		}
	}

	/// <summary>把 entry 相对路径拼到根下（已过 ValidateEntryPath，双保险）。</summary>
	private static string SafeJoin(string root, string rel)
	{
		string dest = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
		string fullRoot = Path.GetFullPath(root + Path.DirectorySeparatorChar);
		if (!Path.GetFullPath(dest).StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidDataException("条目越界: " + rel);
		}
		return dest;
	}

	private static string? ReadIfExists(string path)
	{
		return File.Exists(path) ? File.ReadAllText(path) : null;
	}

	/// <summary>依赖里绝对 file:（盘符//开头）→ file:../../packages/&lt;文件名&gt;（相对 profile，双端一致）。
	/// 已是相对的 file: 与 registry spec 不动。</summary>
	public static string RewriteDepsForPortability(string packageJsonText)
	{
		try
		{
			JsonNode? root = JsonNode.Parse(packageJsonText);
			JsonNode? deps = root?["dependencies"];
			if (deps is not JsonObject obj)
			{
				return packageJsonText;
			}
			bool changed = false;
			foreach (string key in obj.Select(kvp => kvp.Key).ToList())
			{
				if (!(obj[key] is JsonValue val && val.TryGetValue<string>(out string? spec) && spec != null))
				{
					continue;
				}
				if (!spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				string path = spec["file:".Length..].Trim();
				bool absolute = Regex.IsMatch(path, @"^[A-Za-z]:[\\/]") || path.StartsWith('/');
				if (!absolute)
				{
					continue;
				}
				string fileName = Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar));
				if (fileName.Length == 0)
				{
					continue;
				}
				obj[key] = "file:../../packages/" + fileName;
				changed = true;
			}
			if (!changed)
			{
				return packageJsonText;
			}
			return root!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
		}
		catch
		{
			return packageJsonText; // 解析不动就原样带/原样落, 恢复后 advisory 会提示
		}
	}

	/// <summary>pnpm-workspace.yaml 去机器化：剥 storeDir 行与含盘符绝对路径的行（allowBuilds 的
	/// 过期机器键），其余原样。</summary>
	public static string StripWorkspaceForPortability(string text, Action<string>? log = null)
	{
		List<string> kept = new();
		foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
		{
			if (Regex.IsMatch(raw, @"^\s*storeDir\s*:"))
			{
				log?.Invoke("[插件备份] pnpm-workspace.yaml: 剥离 storeDir（机器特定，恢复机用默认 store）");
				continue;
			}
			if (Regex.IsMatch(raw, @"(?<![A-Za-z])[A-Za-z]:[\\/]"))
			{
				log?.Invoke("[插件备份] pnpm-workspace.yaml: 剥离含机器绝对路径的行: " + raw.Trim());
				continue;
			}
			kept.Add(raw);
		}
		return string.Join("\n", kept);
	}

	/// <summary>配置文本里的机器特定路径扫描——只提示不改写（patch 的 !!js 运行时解析，无需改）。</summary>
	private static void AdvisoryScan(string text, Action<string>? log)
	{
		// 负向后视排除 https:// 里的 "s:/" 误报: 盘符前的字符不能再是字母
		int drive = Regex.Matches(text, @"(?<![A-Za-z])[A-Za-z]:[\\/]").Count;
		int unixUsers = Regex.Matches(text, @"/Users/|/home/").Count;
		if (drive > 0 || unixUsers > 0)
		{
			log?.Invoke($"[插件备份] [提示] 配置中含 {drive + unixUsers} 处机器特定路径（盘符//Users//home）——跨机恢复时如该插件行为异常优先排查这里");
		}
	}

	private static int CountAbsoluteFileSpecs(string packageJsonText)
	{
		return Regex.Matches(packageJsonText, @"file:\s*""?(?:(?<![A-Za-z])[A-Za-z]:[\\/]|/)").Count;
	}

	/// <summary>从（可移植化后的）package.json 收集 file: 依赖引用的 tgz 文件名。</summary>
	public static List<string> CollectReferencedTgz(string packageJsonText)
	{
		List<string> names = new();
		try
		{
			if (JsonNode.Parse(packageJsonText)?["dependencies"] is JsonObject obj)
			{
				foreach ((string _, JsonNode? node) in obj)
				{
					if (node is JsonValue val && val.TryGetValue<string>(out string? spec) && spec != null &&
						spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
					{
						string fileName = Path.GetFileName(spec["file:".Length..].Replace('/', Path.DirectorySeparatorChar));
						if (fileName.Length > 0 && !names.Contains(fileName, StringComparer.Ordinal))
						{
							names.Add(fileName);
						}
					}
				}
			}
		}
		catch
		{
		}
		return names;
	}

	// ============================== 叠加合并 ==============================

	/// <summary>配置文件级合并落盘：目标存在则 merged=merge(target, backup)，不同才留底覆盖；
	/// 目标不存在直接写备份内容。写入统一 UTF-8 无 BOM 原子写。</summary>
	private static void MergeIntoFile(string dest, byte[] backupData, string stamp,
		Func<string, string, string> merge, string what, Action<string>? log)
	{
		string backupText = System.Text.Encoding.UTF8.GetString(backupData);
		if (!File.Exists(dest))
		{
			Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
			File.WriteAllText(dest, backupText, new System.Text.UTF8Encoding(false));
			log?.Invoke("[插件恢复] " + what + ": 目标原本不存在，直接写入");
			return;
		}
		string target = File.ReadAllText(dest);
		string merged = merge(target, backupText);
		if (merged == target)
		{
			log?.Invoke("[插件恢复] " + what + ": 目标已包含备份内容，跳过");
			return;
		}
		string bak = dest + ".bak-dshrestore-" + stamp;
		File.Copy(dest, bak, true);
		log?.Invoke("[插件恢复] " + what + "（原文件留底 " + Path.GetFileName(bak) + "）");
		DshCompatService.WriteFileAtomic(dest, merged);
	}

	/// <summary>package.json 合并：dependencies 按键覆盖（备份胜出、目标机独有保留）；
	/// dsh.profile.bundles 并集（目标顺序在前、备份独有追加）。任一侧解析失败回退为整文件覆盖。</summary>
	public static string MergePackageJson(string targetRaw, string backupRaw, Action<string>? log = null)
	{
		try
		{
			JsonNode? t = JsonNode.Parse(targetRaw);
			JsonNode? b = JsonNode.Parse(backupRaw);
			if (t is not JsonObject tObj || b is not JsonObject bObj)
			{
				return backupRaw;
			}
			int added = 0, overridden = 0;
			if (bObj["dependencies"] is JsonObject bDeps)
			{
				JsonObject tDeps = tObj["dependencies"] as JsonObject ?? new JsonObject();
				foreach (string key in bDeps.Select(kvp => kvp.Key).ToList())
				{
					if (tDeps.ContainsKey(key))
					{
						if (!JsonNode.DeepEquals(tDeps[key], bDeps[key]))
						{
							tDeps[key] = bDeps[key]?.DeepClone();
							overridden++;
						}
					}
					else
					{
						tDeps[key] = bDeps[key]?.DeepClone();
						added++;
					}
				}
				tObj["dependencies"] = tDeps;
			}
			int bundlesAdded = 0;
			if (bObj["dsh"]?["profile"]?["bundles"] is JsonArray bBundles)
			{
				JsonObject tDsh = tObj["dsh"] as JsonObject ?? new JsonObject();
				JsonObject tProfile = tDsh["profile"] as JsonObject ?? new JsonObject();
				JsonArray tBundles = tProfile["bundles"] as JsonArray ?? new JsonArray();
				var existing = tBundles.Where(n => n != null).Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
				foreach (JsonNode? bn in bBundles)
				{
					if (bn == null)
					{
						continue;
					}
					string name = bn.GetValue<string>();
					if (existing.Add(name))
					{
						tBundles.Add(JsonValue.Create(name));
						bundlesAdded++;
					}
				}
				tProfile["bundles"] = tBundles;
				tDsh["profile"] = tProfile;
				tObj["dsh"] = tDsh;
			}
			log?.Invoke($"[插件恢复] package.json 合并: 新增依赖 {added} · 覆盖同名 {overridden} · bundles 追加 {bundlesAdded}（目标机独有依赖/插件保留）");
			return tObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
		}
		catch
		{
			return backupRaw;
		}
	}

	private sealed class PatchBlockLite
	{
		public List<string> Lines = new();
		public string? TopId;
		public bool IsInsert;
		public HashSet<string> Ids = new(StringComparer.Ordinal);
	}

	/// <summary>把补丁文本切成顶层块（`- ` 开头起，到下一个顶层块止）。TopId=顶层 `- id:`；
	/// IsInsert=顶层 `- insert:`；Ids=块内全部 id（含 insert 内层）。</summary>
	private static (List<string> Header, List<PatchBlockLite> Blocks) SplitPatchBlocks(string text)
	{
		List<string> lines = text.Replace("\r\n", "\n").Split('\n').ToList();
		while (lines.Count > 0 && lines[^1].Trim().Length == 0)
		{
			lines.RemoveAt(lines.Count - 1);
		}
		var blocks = new List<PatchBlockLite>();
		var header = new List<string>();
		int i = 0;
		// 头部（首个顶层块之前的注释/空行）原样保留
		while (i < lines.Count && !Regex.IsMatch(lines[i], @"^-\s"))
		{
			header.Add(lines[i]);
			i++;
		}
		while (i < lines.Count)
		{
			var blk = new PatchBlockLite();
			Match topId = Regex.Match(lines[i], @"^-\s*id:\s*(?<id>.+?)\s*$");
			if (topId.Success)
			{
				blk.TopId = topId.Groups["id"].Value.Trim().Trim('\'', '"');
				blk.Ids.Add(blk.TopId);
			}
			if (Regex.IsMatch(lines[i], @"^-\s*insert\s*:"))
			{
				blk.IsInsert = true;
			}
			blk.Lines.Add(lines[i]);
			i++;
			while (i < lines.Count && !Regex.IsMatch(lines[i], @"^-\s"))
			{
				Match im = Regex.Match(lines[i], @"^\s*-\s*id:\s*(?<id>.+?)\s*$");
				if (im.Success)
				{
					blk.Ids.Add(im.Groups["id"].Value.Trim().Trim('\'', '"'));
				}
				blk.Lines.Add(lines[i]);
				i++;
			}
			while (blk.Lines.Count > 0 && blk.Lines[^1].Trim().Length == 0)
			{
				blk.Lines.RemoveAt(blk.Lines.Count - 1);
			}
			blocks.Add(blk);
		}
		return (header, blocks);
	}

	/// <summary>cordis.patch.yml 块级合并（叠加、重复就覆盖）：目标机块保留；备份的顶层裸 id 块
	/// 与目标同名 → 整块替换（备份版本胜出）；备份 insert 块的内层 id 已在目标中出现 → 跳过
	/// （避免重复插行）；全新块追加到文件尾。目标机的换行风格保留。</summary>
	public static string MergePatchText(string targetRaw, string backupRaw, Action<string>? log = null)
	{
		bool crlf = targetRaw.Contains("\r\n");
		(List<string> Header, List<PatchBlockLite> Blocks) t = SplitPatchBlocks(targetRaw);
		List<PatchBlockLite> b = SplitPatchBlocks(backupRaw).Blocks;
		Dictionary<string, int> topIndex = new(StringComparer.Ordinal);
		HashSet<string> allIds = new(StringComparer.Ordinal);
		for (int i = 0; i < t.Blocks.Count; i++)
		{
			if (t.Blocks[i].TopId != null && !topIndex.ContainsKey(t.Blocks[i].TopId!))
			{
				topIndex[t.Blocks[i].TopId!] = i;
			}
			foreach (string id in t.Blocks[i].Ids)
			{
				allIds.Add(id);
			}
		}
		int replaced = 0, skipped = 0, appended = 0;
		foreach (PatchBlockLite blk in b)
		{
			if (blk.TopId != null && topIndex.TryGetValue(blk.TopId, out int idx))
			{
				t.Blocks[idx] = blk;
				replaced++;
				log?.Invoke("[插件恢复] patch.yml: 同名条目以备份覆盖: " + blk.TopId);
				continue;
			}
			if (blk.Ids.Any(allIds.Contains))
			{
				skipped++;
				log?.Invoke("[插件恢复] patch.yml: 备份条目的 id 已存在于目标，跳过: " + string.Join(",", blk.Ids));
				continue;
			}
			t.Blocks.Add(blk);
			foreach (string id in blk.Ids)
			{
				allIds.Add(id);
			}
			appended++;
			log?.Invoke("[插件恢复] patch.yml: 追加新条目: " + (blk.TopId ?? string.Join(",", blk.Ids)));
		}
		if (replaced == 0 && skipped == 0 && appended == 0)
		{
			return targetRaw;
		}
		IEnumerable<string> joined = t.Header
			.Concat(t.Blocks.SelectMany((PatchBlockLite blk, int i) => blk.Lines
				.Select(line => line)
				.Concat((i < t.Blocks.Count - 1) ? new[] { "" } : Array.Empty<string>())));
		string nl = crlf ? "\r\n" : "\n";
		return string.Join(nl, joined) + nl;
	}

	/// <summary>pnpm-workspace.yaml 合并：目标机文件整体保留（storeDir 等是它自己的机器事实），
	/// 只把备份的 allowBuilds 子项中目标没有的追加进去（构建脚本白名单缺了会在装包时反复询问）。</summary>
	public static string MergeWorkspaceText(string targetRaw, string backupRaw, Action<string>? log = null)
	{
		bool crlf = targetRaw.Contains("\r\n");
		string[] tLines = targetRaw.Replace("\r\n", "\n").Split('\n');
		string[] bLines = backupRaw.Replace("\r\n", "\n").Split('\n');
		// 备份的 allowBuilds 子项
		List<string> bChildren = new();
		bool inAllow = false;
		foreach (string line in bLines)
		{
			if (Regex.IsMatch(line, @"^allowBuilds\s*:"))
			{
				inAllow = true;
				continue;
			}
			if (inAllow)
			{
				if (line.Trim().Length == 0 || line.StartsWith(" ") || line.StartsWith("\t"))
				{
					if (line.Trim().Length > 0)
					{
						bChildren.Add(line.TrimEnd());
					}
					continue;
				}
				inAllow = false;
			}
		}
		if (bChildren.Count == 0)
		{
			return targetRaw;
		}
		var tTrim = tLines.Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal);
		List<string> missing = bChildren.Where(c => !tTrim.Contains(c.Trim()) && !tTrim.Contains(c.Trim().TrimStart('-', ' '))).ToList();
		if (missing.Count == 0)
		{
			return targetRaw;
		}
		var list = tLines.ToList();
		while (list.Count > 0 && list[^1].Trim().Length == 0)
		{
			list.RemoveAt(list.Count - 1);
		}
		int allowIdx = list.FindIndex(l => Regex.IsMatch(l, @"^allowBuilds\s*:"));
		string nl = crlf ? "\r\n" : "\n";
		if (allowIdx >= 0)
		{
			int end = allowIdx + 1;
			while (end < list.Count && (list[end].StartsWith(" ") || list[end].StartsWith("\t") || list[end].Trim().Length == 0))
			{
				if (list[end].Trim().Length == 0 && end + 1 < list.Count && !list[end + 1].StartsWith(" ") && !list[end + 1].StartsWith("\t"))
				{
					break;
				}
				end++;
			}
			list.InsertRange(end, missing);
		}
		else
		{
			list.Add("");
			list.Add("allowBuilds:");
			list.AddRange(missing);
		}
		log?.Invoke($"[插件恢复] pnpm-workspace.yaml: 追加 {missing.Count} 条 allowBuilds（目标机 storeDir 等自身配置保留）");
		return string.Join(nl, list) + nl;
	}

	/// <summary>JSON 深合并（叠加、重复就覆盖）：对象递归合并；UnionKey 指定的键（如 state.json 的
	/// disabled 数组）取并集（目标在前、备份独有追加）；其余标量/数组备份胜出。
	/// 任一侧解析失败回退为整文件覆盖。</summary>
	public static string MergeJsonDeep(string targetRaw, string backupRaw, string? UnionKey, Action<string>? log = null)
	{
		try
		{
			JsonNode? t = JsonNode.Parse(targetRaw);
			JsonNode? b = JsonNode.Parse(backupRaw);
			if (t is not JsonObject tObj || b is not JsonObject bObj)
			{
				return backupRaw;
			}
			MergeNode(tObj, bObj, UnionKey);
			return tObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
		}
		catch
		{
			return backupRaw;
		}
	}

	private static void MergeNode(JsonObject target, JsonObject backup, string? unionKey)
	{
		foreach (string key in backup.Select(kvp => kvp.Key).ToList())
		{
			JsonNode? bv = backup[key];
			if (target[key] is JsonObject tChild && bv is JsonObject bChild)
			{
				MergeNode(tChild, bChild, unionKey);
				continue;
			}
			if (key == unionKey && target[key] is JsonArray tArr && bv is JsonArray bArr)
			{
				var seen = tArr.Where(n => n != null).Select(n => n!.ToJsonString()).ToHashSet(StringComparer.Ordinal);
				foreach (JsonNode? item in bArr)
				{
					if (item == null)
					{
						continue;
					}
					string s = item.ToJsonString();
					if (seen.Add(s))
					{
						tArr.Add(item.DeepClone());
					}
				}
				continue;
			}
			target[key] = bv?.DeepClone();
		}
	}

	/// <summary>只把指向 &lt;home&gt;\packages 的绝对 file: 依赖改写为相对形态（两种写法在同一台机器上
	/// 等价，跨机也安全）；目标机指向别处的 file: 依赖一字不动。</summary>
	public static string RewriteHomePackageSpecs(string packageJsonText, string home)
	{
		try
		{
			JsonNode? root = JsonNode.Parse(packageJsonText);
			if (root?["dependencies"] is not JsonObject obj)
			{
				return packageJsonText;
			}
			string homePkgs = Path.GetFullPath(Path.Combine(home, "packages")) + Path.DirectorySeparatorChar;
			bool changed = false;
			foreach (string key in obj.Select(kvp => kvp.Key).ToList())
			{
				if (!(obj[key] is JsonValue val && val.TryGetValue<string>(out string? spec) && spec != null &&
					spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase)))
				{
					continue;
				}
				string path = spec["file:".Length..].Trim();
				if (!(Regex.IsMatch(path, @"^[A-Za-z]:[\\/]") || path.StartsWith('/')))
				{
					continue;
				}
				string full;
				try { full = Path.GetFullPath(path); } catch { continue; }
				if (!full.StartsWith(homePkgs, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				string fileName = Path.GetFileName(full);
				if (fileName.Length == 0)
				{
					continue;
				}
				obj[key] = "file:../../packages/" + fileName;
				changed = true;
			}
			return changed ? root!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) : packageJsonText;
		}
		catch
		{
			return packageJsonText;
		}
	}

	private static (Dictionary<string, (string Sha, long Bytes)> Files, string? Profile) ParseManifest(byte[] data)
	{
		using JsonDocument doc = JsonDocument.Parse(data);
		JsonElement root = doc.RootElement;
		string? format = root.TryGetProperty("format", out JsonElement f) ? f.GetString() : null;
		if (!string.Equals(format, FormatId, StringComparison.Ordinal))
		{
			throw new InvalidDataException("manifest format 不匹配: " + format + "（期望 " + FormatId + "）");
		}
		if (root.TryGetProperty("version", out JsonElement v) && v.GetInt32() > FormatVersion)
		{
			throw new InvalidDataException("备份格式版本过新（" + v.GetInt32() + " > " + FormatVersion + "），请升级启动器");
		}
		string? profile = root.TryGetProperty("profile", out JsonElement p) ? p.GetString() : null;
		Dictionary<string, (string, long)> files = new(StringComparer.Ordinal);
		if (root.TryGetProperty("files", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement item in arr.EnumerateArray())
			{
				string? path = item.TryGetProperty("path", out JsonElement pp) ? pp.GetString() : null;
				string? sha = item.TryGetProperty("sha256", out JsonElement ss) ? ss.GetString() : null;
				long bytes = item.TryGetProperty("bytes", out JsonElement bb) && bb.TryGetInt64(out long b) ? b : -1;
				if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(sha))
				{
					files[path] = (sha, bytes);
				}
			}
		}
		return (files, profile);
	}

	private static void WriteWithBackup(string dest, byte[] data, string stamp, Action<string>? log)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
		if (File.Exists(dest))
		{
			string bak = dest + ".bak-dshrestore-" + stamp;
			File.Copy(dest, bak, true);
			log?.Invoke("[插件恢复] 已留底: " + Path.GetFileName(bak));
		}
		File.WriteAllBytes(dest, data);
	}
}
