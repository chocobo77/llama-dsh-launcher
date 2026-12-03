using System.Collections.Generic;

namespace LlamaDSH_Launcher.Models;

public class ConfigFile
{
	/// <summary>窗口尺寸缺失时的兜底值，与 MainWindow.xaml 的默认窗口大小保持一致。</summary>
	public const double DefaultWindowWidth = 1400;

	public const double DefaultWindowHeight = 950;

	/// <summary>当前方案缺失时的兜底名，与 MainWindow 的初始方案名保持一致。</summary>
	public const string DefaultProfileName = "默认方案";

	private string _currentProfile = DefaultProfileName;

	private double _windowWidth = DefaultWindowWidth;

	private double _windowHeight = DefaultWindowHeight;

	public Dictionary<string, ProfileConfig> Profiles { get; set; } = new Dictionary<string, ProfileConfig>();

	/// <summary>本机 llama.cpp 安装的机器级扫描注册表（「🔍 扫描本机」已登记的安装）。
	/// 全局层而非方案层：任何方案加载变体表时自动补齐其中缺失的安装，切换方案不再需要重新扫描。
	/// 注意 Linux 端配置写入器暂不认识此字段（同步前由 Linux 保存会抹掉条目，重新扫描即可恢复）。</summary>
	public List<LlamaScanRecord> LlamaScanHits { get; set; } = new List<LlamaScanRecord>();

	/// <summary>
	/// 当前方案名；空串/空白回落默认方案名（兼容旧配置）。
	/// 若旧配置的方案表里没有默认名，则依次回退到 "Default" / 第一个方案，避免整套配置读不到。
	/// </summary>
	public string CurrentProfile
	{
		get
		{
			if (!string.IsNullOrWhiteSpace(_currentProfile))
			{
				return _currentProfile;
			}
			if (Profiles != null)
			{
				if (Profiles.ContainsKey(DefaultProfileName))
				{
					return DefaultProfileName;
				}
				if (Profiles.ContainsKey("Default"))
				{
					return "Default";
				}
				string? first = Profiles.Keys.FirstOrDefault();
				if (!string.IsNullOrEmpty(first))
				{
					return first;
				}
			}
			return DefaultProfileName;
		}
		set => _currentProfile = value;
	}

	/// <summary>窗口宽；0/负数（旧配置或首次启动）回落默认宽度。</summary>
	public double WindowWidth
	{
		get => _windowWidth > 100.0 ? _windowWidth : DefaultWindowWidth;
		set => _windowWidth = value;
	}

	/// <summary>窗口高；0/负数（旧配置或首次启动）回落默认高度。</summary>
	public double WindowHeight
	{
		get => _windowHeight > 100.0 ? _windowHeight : DefaultWindowHeight;
		set => _windowHeight = value;
	}
}

/// <summary>「🔍 扫描本机」登记的一条本机 llama.cpp 安装（机器级，跨方案共享）。
/// 存于 ConfigFile.LlamaScanHits（LlamaDSH_Launcher_config.json 顶层，全局层）。</summary>
public class LlamaScanRecord
{
	public string Name { get; set; } = "";

	public string Dir { get; set; } = "";

	public string Repo { get; set; } = "ggml-org/llama.cpp";

	/// <summary>扫描时实测的 build 号（--version），展示缓存；null=未知。</summary>
	public int? Build { get; set; }

	/// <summary>构建 tag 的 fork 前缀（如 "prism-"；官方形态空串）。null=旧配置未记录。</summary>
	public string? TagPrefix { get; set; }

	/// <summary>构建 commit 短哈希（--version）。null=未知。</summary>
	public string? Commit { get; set; }

	public bool GitCheckout { get; set; }

	/// <summary>引擎类型（"llama"/"arcint"，口径同 LlamaVariant.Engine）。
	/// null=旧配置缺省，按 llama 处理；旧配置里的 "ninfer"（2026-11-30 移除）同样按 llama 兜底。
	/// 「🔍 扫描本机」覆盖 arcint 后写入。</summary>
	public string? Engine { get; set; }
}
