using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// llama.cpp 血缘命名推导（层4½，2026-12-01 另一台机实测放行）：变体名/目录名形如
/// <family>-bNNNNN… 时名字本身就在声明 fork 来源，而防护（2026-11-29 prism 事故五层）
/// 上线前的旧登记只写了默认官方仓库、没有血缘字段——纯按记录推导会把官方包喂进
/// fork 目录（prism 混装事故的原始形态）。纯 BCL，SmokeTests 直接编译本文件。
/// </summary>
public static class LlamaLineage
{
	private static readonly string[] KnownForkFamiliesInner = { "prism" };

	/// <summary>已知 fork 命名家族（只读视图，勿在别处反射回数组改元素）。只认得明的家族参与
	/// 推断——不认识的前缀不误伤 llama.cpp-vulkan-b12110 这类描述性官方名。</summary>
	public static readonly IReadOnlyList<string> KnownForkFamilies = Array.AsReadOnly(KnownForkFamiliesInner);

	/// <summary>官方仓库判定（名字声明 fork 家族 + 登记仓库官方 = 登记矛盾，与 TagPrefix 取值
	/// 无关都要拦——TagPrefix 已回填 prism- 但仓库仍是官方时同样矛盾，此前会落进
	/// 「候选全被过滤 → 误报网络不通」的歧路）。</summary>
	public static bool IsOfficialRepo(string? repo)
	{
		return string.IsNullOrWhiteSpace(repo) || repo.Trim().Equals("ggml-org/llama.cpp", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>从变体名/目录名推导已知 fork 家族的规范前缀（带尾 "-"）；非家族名返回 null。
	/// prism-b12232-sycl / llama-prism-b12232 → "prism-"；llama.cpp-vulkan-b12110 / llama-b12774 → null。
	/// 家族词必须独立成段且紧跟 -bNNNN（prismml-b12232 / suprism-b12232 不匹配）。
	/// CultureInvariant：IgnoreCase 默认随当前区域做大小写映射，土耳其语区域 I→ı 会让
	/// PRISM-B12232 漏匹配（评审第十八轮第 1 条）。</summary>
	public static string? ForkFamilyPrefixFromName(string? name)
	{
		string n = (name ?? "").Trim();
		if (n.Length == 0)
		{
			return null;
		}
		foreach (string f in KnownForkFamiliesInner)
		{
			// ^ 锚定: 家族词必须出现在名字开头（或 llama- 前缀后），不吃 suprism/prismml 这类子串
			if (Regex.IsMatch(n, @"^(?:llama[-.])?" + Regex.Escape(f) + @"[-_]?b\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
			{
				return f.ToLowerInvariant() + "-";
			}
		}
		return null;
	}
}
