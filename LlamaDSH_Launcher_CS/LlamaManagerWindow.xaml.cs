using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LlamaDSH_Launcher.Services;

namespace LlamaDSH_Launcher;

/// <summary>
/// Llama.cpp 独立管理窗口：变体列表（安装/添加已安装/扫描登记/检查更新/设为当前/移除）
/// + 下载任务面板（进度/速度/源/取消）。模式照 PluginManagerWindow：状态以活列表引用从
/// MainWindow 注入（_llamaVariants / _llamaScanHits 原地改），每次变更后经 changed() 回调
/// 由 MainWindow 快照方案并落盘 + 刷新主窗口下拉。
/// </summary>
public partial class LlamaManagerWindow : Window
{
	private readonly List<Models.LlamaVariant> _variants;

	private readonly List<Models.LlamaScanRecord> _scanHits;

	private readonly Func<bool> _isLlamaRunning;

	private readonly Func<string> _getActiveVariant;

	private readonly Func<string, bool> _setActiveVariant;

	private readonly Func<string> _resolveBackend;

	private readonly Func<string> _activeLlamaDir;

	private readonly Action _changed;

	private readonly Action<string>? _hostLog;

	private bool _busy;

	private volatile bool _cancelRequested;

	public LlamaManagerWindow(List<Models.LlamaVariant> variants, List<Models.LlamaScanRecord> scanHits,
		Func<bool> isLlamaRunning, Func<string> getActiveVariant, Func<string, bool> setActiveVariant,
		Func<string> resolveBackend, Func<string> activeLlamaDir, Action changed, Action<string>? hostLog = null)
	{
		InitializeComponent();
		_variants = variants;
		_scanHits = scanHits;
		_isLlamaRunning = isLlamaRunning;
		_getActiveVariant = getActiveVariant;
		_setActiveVariant = setActiveVariant;
		_resolveBackend = resolveBackend;
		_activeLlamaDir = activeLlamaDir;
		_changed = changed;
		_hostLog = hostLog;
		Loaded += (_, _) => RefreshRows();
		Closing += (_, e) =>
		{
			if (_busy)
			{
				MessageBox.Show(this, "有更新任务在后台进行，已转主窗口日志。", "任务进行中",
					MessageBoxButton.OK, MessageBoxImage.Information);
			}
		};
	}

	private void Log(string m)
	{
		Dispatcher.BeginInvoke((Action)delegate
		{
			MgrLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + m + "\r\n");
			MgrLog.ScrollToEnd();
		});
		_hostLog?.Invoke(m);
	}

	private void Notice(string msg, bool isError = false)
	{
		MessageBox.Show(this, msg, isError ? "出错" : "提示", MessageBoxButton.OK, isError ? MessageBoxImage.Warning : MessageBoxImage.Information);
	}

	// ══════════ 变体列表 ══════════

	public sealed class VariantRow
	{
		public string Name { get; set; } = "";
		public string EngineText { get; set; } = "";
		public string ActiveText { get; set; } = "";
		public string BuildText { get; set; } = "";
		public string Backend { get; set; } = "";
		public string Repo { get; set; } = "";
		public string Dir { get; set; } = "";
	}

	private void RefreshRows()
	{
		string active = _getActiveVariant();
		List<VariantRow> rows;
		// DetectBackend 探测只对 llama 变体有意义（DLL/后端目录形态）；arcint 的「后端」
		// 显示登记的 EngineBackend，不白跑探测
		var dirs = _variants.Where(v => v.EngineKind == "llama" && !string.IsNullOrWhiteSpace(v.Dir))
			.Select(v => v.Dir!).Distinct().ToList();
		if (dirs.Count > 3)
		{
			var map = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			Parallel.ForEach(dirs, d => map[d] = UpdateService.DetectBackend(d));
			rows = _variants.Select(v => MakeRow(v, active, map.TryGetValue(v.Dir ?? "", out string b) ? b : "CPU")).ToList();
		}
		else
		{
			rows = _variants.Select(v => MakeRow(v, active, v.EngineKind == "llama" ? UpdateService.DetectBackend(v.Dir ?? "") : "")).ToList();
		}
		VariantList.ItemsSource = rows;
		bool hasSel = VariantList.SelectedIndex >= 0;
		bool llamaRun = _isLlamaRunning();
		UpdateButtons(hasSel, llamaRun);
		TxtHeader.Text = "当前激活: " + active + " · 变体 " + _variants.Count + " 个"
			+ (llamaRun ? " · ⚠ 引擎运行中（切换/更新被禁）" : "");
	}

	private static VariantRow MakeRow(Models.LlamaVariant v, string active, string backend)
	{
		// 已安装判定按变体引擎找对应 serve exe（llama→llama-server、
		// arcint→arcint 族），与启动链 FindEngineServeExe 同一张名字表
		bool installed = UpdateService.FindEngineServeExe(v.Dir ?? "", v.EngineKind) != null;
		bool isLlama = v.EngineKind == "llama";
		return new VariantRow
		{
			Name = v.Name,
			EngineText = Models.LlamaVariant.EngineDisplayName(v.EngineKind),
			ActiveText = v.Name == active ? "★ 当前" : (installed ? "" : "未安装"),
			// arcint 无 bNNNNN build 口径（无 release 链），恒「—」
			BuildText = !isLlama ? "—" : (v.Build is int b ? "b" + b : (installed ? "?" : "—")),
			Backend = isLlama ? backend : v.BackendKind,
			Repo = v.Repo ?? "",
			Dir = v.Dir ?? "",
		};
	}

	private void UpdateButtons(bool hasSel, bool llamaRun)
	{
		// arcint 变体不走 llama 的 release 更新链（无 release 链）——检查更新置灰
		bool selIsLlama = SelectedVariant()?.EngineKind == "llama";
		BtnCheckUpdate.IsEnabled = hasSel && !_busy && selIsLlama;
		BtnSetActive.IsEnabled = hasSel && !_busy && !llamaRun;
		BtnRemove.IsEnabled = hasSel && !_busy && _variants.Count > 1;
		BtnInstall.IsEnabled = !_busy;
		BtnAddInstalled.IsEnabled = !_busy;
		BtnScan.IsEnabled = !_busy;
		BtnRefresh.IsEnabled = !_busy;
	}

	private void VariantList_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		UpdateButtons(VariantList.SelectedIndex >= 0, _isLlamaRunning());
	}

	private void VariantList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
	{
		// 双击行 = 设为当前（与按钮同路径, 复用守卫）
		SetActive_Click(sender, e);
	}

	private Models.LlamaVariant? SelectedVariant()
	{
		int i = VariantList.SelectedIndex;
		return i >= 0 && i < _variants.Count ? _variants[i] : null;
	}

	private void Refresh_Click(object sender, RoutedEventArgs e)
	{
		RefreshRows();
	}

	// ══════════ 下载任务面板 ══════════

	private void ShowDlPanel(string title)
	{
		_cancelRequested = false;
		TxtDlTitle.Text = title;
		TxtDlSpeed.Text = "";
		BarDl.IsIndeterminate = false;
		BarDl.Value = 0;
		DlPanel.Visibility = Visibility.Visible;
		BtnCancelDl.IsEnabled = true;
	}

	private void HideDlPanel()
	{
		DlPanel.Visibility = Visibility.Collapsed;
	}

	private void OnDlProgress(long bytes, long? total, double bps, string source)
	{
		if (total > 0)
		{
			BarDl.IsIndeterminate = false;
			BarDl.Value = Math.Min(100.0, bytes * 100.0 / total.Value);
			TxtDlTitle.Text = "下载中 " + (bytes * 100.0 / total.Value).ToString("F0") + "%（"
				+ (bytes / 1048576.0).ToString("F0") + "/" + (total.Value / 1048576.0).ToString("F0") + "MB）· 源 " + source;
		}
		else
		{
			BarDl.IsIndeterminate = true;
			TxtDlTitle.Text = "下载中 " + (bytes / 1048576.0).ToString("F0") + "MB · 源 " + source;
		}
		TxtDlSpeed.Text = (bps / 1048576.0).ToString("F1") + "MB/s";
	}

	private void CancelDl_Click(object sender, RoutedEventArgs e)
	{
		_cancelRequested = true;
		BtnCancelDl.IsEnabled = false;
		Log("请求取消下载…");
	}

	private UpdateService.LlamaUpdateHooks MakeHooks()
	{
		return new UpdateService.LlamaUpdateHooks
		{
			Log = m => Log(m),
			Progress = OnDlProgress,
			ShouldAbort = () => _cancelRequested,
		};
	}

	// ══════════ ＋ 安装新变体（自 MainWindow.AddLlamaVariant_Click 迁入, 逻辑不变） ══════════

	private void Install_Click(object sender, RoutedEventArgs e)
	{
		var win = new Window
		{
			Title = "安装 llama.cpp 变体",
			Width = 620,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x1a, 0x2e)),
			ResizeMode = ResizeMode.NoResize,
		};
		var root = new StackPanel { Margin = new Thickness(16) };
		var urlBox = new TextBox { Margin = new Thickness(0, 4, 0, 0) };
		var nameBox = new TextBox { Margin = new Thickness(0, 4, 0, 0) };
		var dirRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
		var dirBox = new TextBox();
		var browse = new Button { Content = "浏览...", Margin = new Thickness(6, 0, 0, 0) };
		dirRow.Children.Add(browse);
		dirRow.Children.Add(dirBox);
		var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
		var cancel = new Button { Content = "取消", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0) };
		var ok = new Button { Content = "⬇ 检查并安装", Padding = new Thickness(14, 4, 14, 4), Background = new SolidColorBrush(Color.FromRgb(0x23, 0x86, 0x36)), Foreground = Brushes.White };
		btnRow.Children.Add(cancel);
		btnRow.Children.Add(ok);
		root.Children.Add(new TextBlock
		{
			Text = "仓库链接（GitHub 仓库主页地址）",
			Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)),
			FontSize = 11,
		});
		root.Children.Add(urlBox);
		root.Children.Add(new TextBlock
		{
			Text = "示例: https://github.com/PrismML-Eng/llama.cpp",
			Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)),
			FontSize = 10,
			Margin = new Thickness(0, 2, 0, 0),
		});
		root.Children.Add(new TextBlock { Text = "显示名称", Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)), FontSize = 11, Margin = new Thickness(0, 10, 0, 0) });
		root.Children.Add(nameBox);
		root.Children.Add(new TextBlock { Text = "安装目录（下载解压到此处, 与其它变体并存互不覆盖）", Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)), FontSize = 11, Margin = new Thickness(0, 10, 0, 0) });
		root.Children.Add(dirRow);
		root.Children.Add(btnRow);
		win.Content = root;

		bool nameEdited = false;
		bool dirEdited = false;
		nameBox.TextChanged += (_, _) => nameEdited = true;
		dirBox.TextChanged += (_, _) => dirEdited = true;

		string DefaultDir(string owner)
		{
			string parent = "";
			try
			{
				string nd = Toolchain.NormalizeDir(_activeLlamaDir());
				if (!string.IsNullOrWhiteSpace(nd))
				{
					parent = Directory.GetParent(nd.TrimEnd('\\', '/'))?.FullName ?? "";
				}
			}
			catch
			{
			}
			return string.IsNullOrEmpty(parent) ? "" : Path.Combine(parent, "llama.cpp-" + owner);
		}

		urlBox.TextChanged += (_, _) =>
		{
			var m = ParseRepoInput(urlBox.Text);
			if (m == null)
			{
				return;
			}
			if (!nameEdited)
			{
				nameBox.Text = m.Value.owner;
			}
			if (!dirEdited)
			{
				dirBox.Text = DefaultDir(m.Value.owner);
			}
		};
		browse.Click += (_, _) =>
		{
			string? d = PickFolder("选择变体安装目录", dirBox.Text);
			if (d != null)
			{
				dirBox.Text = d;
				dirEdited = true;
			}
		};
		cancel.Click += (_, _) => win.Close();
		ok.Click += async (_, _) =>
		{
			try
			{
				var parsed = ParseRepoInput(urlBox.Text);
				if (parsed == null)
				{
					Notice("仓库链接无法识别，填 GitHub 主页地址或 owner/repo。", isError: true);
					return;
				}
				string repo = parsed.Value.repo;
				Log($"[变体] 查询 {repo} 最新版本...(网络不通时最多约 1 分钟, 请留意按钮状态)");
				string name = string.IsNullOrWhiteSpace(nameBox.Text) ? parsed.Value.owner : nameBox.Text.Trim();
				string dir = dirBox.Text.Trim();
				if (string.IsNullOrEmpty(dir))
				{
					Notice("请填写安装目录。", isError: true);
					return;
				}
				if (_variants.Any(v => v.Name == name && v.Dir != dir))
				{
					Notice($"名称「{name}」已被其它变体占用, 换一个名称。", isError: true);
					return;
				}
				if (_isLlamaRunning())
				{
					Notice("Llama 服务运行中，请先停止再安装/更新变体。", isError: true);
					return;
				}
				if (_busy || UpdateService.LlamaApplyBusy)
				{
					Notice("已有更新/安装任务进行中，请稍候。", isError: true);
					return;
				}
				_busy = true;
				UpdateButtons(VariantList.SelectedIndex >= 0, _isLlamaRunning());
				ok.IsEnabled = false;
				ok.Content = "⏳ 获取版本...";
				string backendSel = _resolveBackend();
				Log("[后端] 安装变体按 " + backendSel + " 取预编译包");
				var latest = await Task.Run(() => UpdateService.FetchLatestLlamaRelease(repo, backendSel));
				if (latest == null)
				{
					_busy = false;
					UpdateButtons(VariantList.SelectedIndex >= 0, _isLlamaRunning());
					ok.IsEnabled = true;
					ok.Content = "⬇ 检查并安装";
					Notice($"无法获取 {repo} 的最新版本（网络不通/GitHub 限流, 或该仓库未提供 win-x64 预编译包）。", isError: true);
					return;
				}
				ok.Content = "⏳ 下载安装中...";
				ShowDlPanel("下载 " + latest.AssetName + "（" + (latest.Size / 1048576.0).ToString("F0") + "MB）");
				try
				{
					Directory.CreateDirectory(dir);
				}
				catch (Exception ex)
				{
					_busy = false;
					HideDlPanel();
					UpdateButtons(VariantList.SelectedIndex >= 0, _isLlamaRunning());
					ok.IsEnabled = true;
					ok.Content = "⬇ 检查并安装";
					Notice("创建目录失败: " + ex.Message, isError: true);
					return;
				}
				if (File.Exists(Path.Combine(dir, "llama-server.exe")))
				{
					Log("[变体] 目标目录已存在 llama-server.exe, 将直接覆盖。若之前装过非 release 渠道的构建(官网/CI), 建议先清空目录避免新旧文件混杂。");
				}
				var (okR, msgR) = await UpdateService.ApplyLlamaUpdateAsync(dir, latest, MakeHooks());
				UpdateService.CleanupLauncherTemp();
				HideDlPanel();
				if (!okR)
				{
					_busy = false;
					UpdateButtons(VariantList.SelectedIndex >= 0, _isLlamaRunning());
					ok.IsEnabled = true;
					ok.Content = "⬇ 检查并安装";
					Notice("安装失败: " + msgR, isError: true);
					return;
				}
				_busy = false;
				win.Close();
				var exist = _variants.FirstOrDefault(v => v.Name == name);
				if (exist != null)
				{
					exist.Repo = repo;
					exist.Dir = dir;
					exist.Build = latest.Build;
				}
				else
				{
					_variants.Add(new Models.LlamaVariant { Name = name, Repo = repo, Dir = dir, Build = latest.Build });
					LlamaScanHitsAdd(name, dir, repo, latest.Build, false);
				}
				if (!_setActiveVariant(name))
				{
					Log($"[变体] 「{name}」已安装但未能自动切换为当前变体（服务可能在运行），请手动切换。");
				}
				_changed();
				RefreshRows();
				Log($"[变体] 已安装 {name}（{repo}）→ {dir}");
				Log("[变体] " + msgR);
				// PrismML 模型卡明确其低比特内核只覆盖 CUDA/Metal/CPU，AMD/Intel 无法 GPU 加速
				string note = repo.Contains("PrismML", StringComparison.OrdinalIgnoreCase)
					? "\n\n⚠ PrismML 内核仅 CUDA/Metal/CPU 加速——AMD/Intel 显卡走 CPU（较慢）。"
					: "";
				Notice($"变体「{name}」安装完成。\n{dir}\n{msgR}{note}");
			}
			catch (Exception ex)
			{
				_busy = false;
				HideDlPanel();
				UpdateButtons(VariantList.SelectedIndex >= 0, _isLlamaRunning());
				ok.IsEnabled = true;
				ok.Content = "⬇ 检查并安装";
				AppLog.WriteError("安装 llama.cpp 变体: " + ex);
				Log("安装出错: " + ex.Message);
				Notice("安装出错: " + ex.Message, isError: true);
			}
		};
		win.Show();
	}

	// ══════════ ＋ 添加已安装（自 MainWindow.AddInstalledVariant_Click 迁入, 逻辑不变） ══════════

	private void AddInstalled_Click(object sender, RoutedEventArgs e)
	{
		// 引擎选择: llama.cpp / arcint（Intel Arc）
		var engPick = new Window
		{
			Title = "选择引擎类型",
			Width = 420,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x1a, 0x2e)),
			ResizeMode = ResizeMode.NoResize,
		};
		var engRoot = new StackPanel { Margin = new Thickness(16) };
		engRoot.Children.Add(new TextBlock
		{
			Text = "该变体使用哪种推理引擎？",
			Foreground = new SolidColorBrush(Color.FromRgb(0xc9, 0xd1, 0xd9)),
			Margin = new Thickness(0, 0, 0, 8),
		});
		var engCombo = new ComboBox { MinWidth = 280 };
		foreach (var (label, val) in new[] {
			("llama.cpp（GGUF, 全后端）", "llama"),
			("ArcInt · Intel（arcint, Arc Pro B60/B70）", "arcint:intel"),
		})
		{
			engCombo.Items.Add(new ComboBoxItem { Content = label, Tag = val });
		}
		engCombo.SelectedIndex = 0;
		engRoot.Children.Add(engCombo);
		var engBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
		string? picked = null;
		var engOk = new Button { Content = "下一步", Padding = new Thickness(14, 4, 14, 4) };
		var engCancel = new Button { Content = "取消", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0) };
		engOk.Click += (_, _) => { picked = (engCombo.SelectedItem as ComboBoxItem)?.Tag as string; engPick.Close(); };
		engCancel.Click += (_, _) => engPick.Close();
		engBtns.Children.Add(engOk);
		engBtns.Children.Add(engCancel);
		engRoot.Children.Add(engBtns);
		engPick.Content = engRoot;
		engPick.ShowDialog();
		if (picked == null)
		{
			return;
		}
		var parts = picked.Split(':');
		string engine = parts[0];
		string backend = parts.Length > 1 ? parts[1] : "nvidia";

		var dlg = new Microsoft.Win32.OpenFolderDialog
		{
			Title = engine == "llama"
				? "选择 llama.cpp 目录（含 llama-server.exe）"
				: "选择 arcint 目录（Linux 构建产物）",
			InitialDirectory = _activeLlamaDir() is string d && Directory.Exists(d)
				? d
				: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
		};
		if (dlg.ShowDialog(this) != true)
		{
			return;
		}
		string dir = Toolchain.NormalizeDir(dlg.FolderName);
		string? engineExe = UpdateService.FindEngineServeExe(dir, engine);
		if (engineExe == null)
		{
			Notice(engine == "llama"
				? "所选目录下没有 llama-server.exe（找过 bin 等子目录）。"
				: "所选目录下没有引擎服务端（arcint，找过 bin 等子目录）。", isError: true);
			return;
		}
		string defaultName = Path.GetFileName(dir.TrimEnd('\\', '/'));
		if (string.IsNullOrWhiteSpace(defaultName))
		{
			defaultName = "手动添加的版本";
		}
		var win = new Window
		{
			Title = "添加已安装的推理引擎版本",
			Width = 620,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x1a, 0x2e)),
			ResizeMode = ResizeMode.NoResize,
		};
		var root = new StackPanel { Margin = new Thickness(16) };
		var nameBox = new TextBox { Margin = new Thickness(0, 4, 0, 0), Text = defaultName };
		var repoBox = new TextBox { Margin = new Thickness(0, 4, 0, 0), Text = "ggml-org/llama.cpp" };
		var tmplBox = new TextBox { Margin = new Thickness(0, 4, 0, 0) };
		if (engine != "llama")
		{
			// arcint 无 release 更新链, repo 字段隐藏; LaunchTemplate 只在非原生直启时需要
			root.Children.Add(new TextBlock
			{
				Text = "启动模板（arcint 为 Linux 构建——必填，如 wsl -d Ubuntu -- {exe} {args}）:",
				Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)),
				FontSize = 11,
				Margin = new Thickness(0, 10, 0, 0),
			});
			root.Children.Add(tmplBox);
		}
		var dirBox = new TextBox
		{
			Text = dir,
			IsReadOnly = true,
			Background = new SolidColorBrush(Color.FromRgb(0x0d, 0x11, 0x17)),
		};
		var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
		var cancel = new Button { Content = "取消", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0) };
		var ok = new Button { Content = "✓ 添加", Padding = new Thickness(14, 4, 14, 4), Background = new SolidColorBrush(Color.FromRgb(0x23, 0x86, 0x36)), Foreground = Brushes.White };
		btnRow.Children.Add(cancel);
		btnRow.Children.Add(ok);
		root.Children.Add(new TextBlock
		{
			Text = "版本名称（下拉菜单里显示的名字）",
			Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)),
			FontSize = 11,
		});
		root.Children.Add(nameBox);
		root.Children.Add(new TextBlock
		{
			Text = "检查更新用的 GitHub 仓库（官方构建留默认；fork 版填其仓库链接或 owner/repo）",
			Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)),
			FontSize = 11,
			Margin = new Thickness(0, 10, 0, 0),
		});
		root.Children.Add(repoBox);
		root.Children.Add(new TextBlock
		{
			Text = "程序目录（已校验 llama-server.exe）",
			Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)),
			FontSize = 11,
			Margin = new Thickness(0, 10, 0, 0),
		});
		root.Children.Add(dirBox);
		root.Children.Add(btnRow);
		win.Content = root;
		cancel.Click += (_, _) => win.Close();
		ok.Click += (_, _) =>
		{
			string name = nameBox.Text.Trim();
			if (name.Length == 0)
			{
				Notice("请填写版本名称。", isError: true);
				return;
			}
			if (_variants.Any(v => v.Name == name && Toolchain.NormalizeDir(v.Dir) != Toolchain.NormalizeDir(dir)))
			{
				Notice($"名称「{name}」已被其它目录的变体占用，换一个名称。", isError: true);
				return;
			}
			if (_isLlamaRunning())
			{
				Notice("Llama 服务运行中，请先停止再添加/切换版本。", isError: true);
				return;
			}
			string repo = "ggml-org/llama.cpp";
			string repoInput = repoBox.Text.Trim();
			if (repoInput.Length > 0 && !string.Equals(repoInput, repo, StringComparison.OrdinalIgnoreCase))
			{
				var parsed = ParseRepoInput(repoInput);
				if (parsed == null)
				{
					Notice("仓库无法识别，填 GitHub 链接或 owner/repo。", isError: true);
					return;
				}
				repo = parsed.Value.repo;
			}
			string launchTemplate = tmplBox.Text.Trim();
			var exist = _variants.FirstOrDefault(v => v.Name == name);
			if (exist != null)
			{
				// 同名同目录 = 就地更新引擎指向; 同名不同目录已在上面拦下
				exist.Repo = repo;
				exist.Dir = dir;
				exist.Engine = engine;
				exist.EngineBackend = engine != "llama" ? backend : null;
				exist.LaunchTemplate = launchTemplate.Length > 0 ? launchTemplate : null;
			}
			else
			{
				_variants.Add(new Models.LlamaVariant
				{
					Name = name,
					Repo = repo,
					Dir = dir,
					Engine = engine,
					EngineBackend = engine != "llama" ? backend : null,
					LaunchTemplate = launchTemplate.Length > 0 ? launchTemplate : null,
				});
			}
			_setActiveVariant(name);
			// 全局扫描结果登记: arcint 也进全局表（记录带 Engine, 其它方案加载时按引擎合并）
			LlamaScanHitsAdd(name, dir, repo, null, false, engine);
			_changed();
			RefreshRows();
			Log($"[变体] 已添加已安装版本 {name}（引擎 {engine}{(engine != "llama" ? "/" + backend : "")}）→ {dir}");
			win.Close();
		};
		win.ShowDialog();
	}

	// ══════════ 🔍 扫描本机（自 MainWindow.ScanLlamaVariants_Click + ShowScanResultDialog 迁入） ══════════

	private void Scan_Click(object sender, RoutedEventArgs e)
	{
		if (!BtnScan.IsEnabled)
		{
			return;
		}
		BtnScan.IsEnabled = false;
		BtnScan.Content = "⏳ 扫描中…";
		var knownDirs = _variants
			.Where(v => !string.IsNullOrWhiteSpace(v.Dir))
			.Select(v => Toolchain.NormalizeDir(v.Dir))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		Log("[扫描] 开始全机检索引擎安装（llama-server / arcint 族；WinGet/PATH/已知位置/盘根/关键词 BFS）…");
		Task.Run(delegate
		{
			List<LlamaScanService.LlamaScanHit> hits;
			try
			{
				hits = LlamaScanService.Scan(m => Log("[扫描] " + m), knownDirs);
			}
			catch (Exception ex)
			{
				AppLog.WriteError("扫描本机 llama.cpp 安装: " + ex);
				Dispatcher.BeginInvoke((Action)delegate
				{
					BtnScan.IsEnabled = !_busy;
					BtnScan.Content = "🔍 扫描本机";
					Log("[扫描] 失败: " + ex.Message);
				});
				return;
			}
			Dispatcher.BeginInvoke((Action)delegate
			{
				BtnScan.IsEnabled = !_busy;
				BtnScan.Content = "🔍 扫描本机";
				ShowScanResultDialog(hits);
			});
		});
	}

	private void ShowScanResultDialog(List<LlamaScanService.LlamaScanHit> hits)
	{
		if (hits.Count == 0)
		{
			Notice("本机没有检索到引擎安装（llama.cpp / ArcInt）。", isError: true);
			return;
		}
		int fresh = hits.Count(h => !h.AlreadyRegistered);
		var win = new Window
		{
			Title = "扫描本机引擎安装（llama.cpp / ArcInt）",
			Width = 780,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x1a, 0x2e)),
			ResizeMode = ResizeMode.NoResize,
		};
		var root = new StackPanel { Margin = new Thickness(16) };
		root.Children.Add(new TextBlock
		{
			Text = $"发现 {hits.Count} 处引擎安装（llama.cpp / ArcInt，未登记 {fresh} 处）。勾选要登记为版本的项:",
			Foreground = new SolidColorBrush(Color.FromRgb(0xc9, 0xd1, 0xd9)),
			Margin = new Thickness(0, 0, 0, 8),
			TextWrapping = TextWrapping.Wrap,
		});
		var list = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
		var boxes = new List<(LlamaScanService.LlamaScanHit Hit, CheckBox Box)>();
		foreach (var h in hits)
		{
			string engTag = h.Engine != "llama" ? "〔" + Models.LlamaVariant.EngineDisplayName(h.Engine) + "〕" : "";
			string build = h.Build is int b ? $" — build {b}" : "";
			string repo = h.IsGitCheckout
				? (h.Repo != "ggml-org/llama.cpp" ? $" / 仓库 {h.Repo}" : " / git checkout（仓库未识别，可登记后改）")
				: "";
			string reg = h.AlreadyRegistered ? "（已登记）" : "";
			var box = new CheckBox
			{
				Content = $"{h.Name}{engTag}{reg}{build}{repo}",
				IsChecked = !h.AlreadyRegistered,
				IsEnabled = !h.AlreadyRegistered,
				Foreground = h.AlreadyRegistered
					? new SolidColorBrush(Color.FromRgb(0x6e, 0x76, 0x81))
					: new SolidColorBrush(Color.FromRgb(0xc9, 0xd1, 0xd9)),
				Margin = new Thickness(0, 6, 0, 0),
			};
			var dirText = new TextBlock
			{
				Text = "      " + h.Dir,
				Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x94, 0x9e)),
				FontSize = 11,
				TextTrimming = TextTrimming.CharacterEllipsis,
				ToolTip = h.Dir,
				Margin = new Thickness(0, 0, 0, 2),
			};
			list.Children.Add(box);
			list.Children.Add(dirText);
			boxes.Add((h, box));
		}
		root.Children.Add(new ScrollViewer
		{
			Content = list,
			MaxHeight = 420,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
		});
		root.Children.Add(new TextBlock
		{
			Text = "登记只加进版本列表、不复制/移动任何文件，也不切换当前选中的版本；Llama 运行中可登记。\n"
				+ "git checkout 目录（fork 自建）不适用预编译「检查更新」覆盖，其更新方式是 git pull 后重建。",
			Foreground = new SolidColorBrush(Color.FromRgb(0x8e, 0x97, 0x9f)),
			FontSize = 11,
			Margin = new Thickness(0, 10, 0, 0),
			TextWrapping = TextWrapping.Wrap,
		});
		var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
		var cancel = new Button { Content = "取消", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0) };
		var ok = new Button { Content = $"✓ 登记所选 ({fresh})", Padding = new Thickness(14, 4, 14, 4), Background = new SolidColorBrush(Color.FromRgb(0x23, 0x86, 0x36)), Foreground = Brushes.White };
		btnRow.Children.Add(cancel);
		btnRow.Children.Add(ok);
		root.Children.Add(btnRow);
		win.Content = root;
		cancel.Click += (_, _) => win.Close();
		ok.Click += (_, _) =>
		{
			var chosen = boxes.Where(t => t.Box.IsChecked == true && !t.Hit.AlreadyRegistered)
				.Select(t => t.Hit).ToList();
			if (chosen.Count == 0)
			{
				win.Close();
				return;
			}
			var taken = _variants.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
			int added = 0;
			try
			{
				foreach (var h in chosen)
				{
					string name = UniqueVariantName(h.Name, taken);
					taken.Add(name);
					_variants.Add(new Models.LlamaVariant
					{
						Name = name,
						Repo = h.Repo,
						Dir = Toolchain.NormalizeDir(h.Dir),
						Build = h.Build,
						Engine = h.Engine,
					});
					// 全局扫描结果同步登记: 其它方案加载变体表时自动补齐, 无需重新扫描
					LlamaScanHitsAdd(h.Name, h.Dir, h.Repo, h.Build, h.IsGitCheckout, h.Engine);
					Log($"[变体] 扫描登记「{name}」→ {h.Dir}（引擎 {h.Engine}，仓库 {h.Repo}"
						+ (h.Build is int b ? $"，b{b}" : "") + (h.IsGitCheckout ? "，git checkout" : "") + "）");
					added++;
				}
				// 已登记目录本次也扫到了: 顺手回填 build 展示（不动 Repo/Dir/激活变体）
				var hitBuildByDir = hits.Where(h => h.Build.HasValue)
					.GroupBy(h => Toolchain.NormalizeDir(h.Dir), StringComparer.OrdinalIgnoreCase)
					.ToDictionary(g => g.Key, g => g.First().Build!.Value, StringComparer.OrdinalIgnoreCase);
				foreach (var v in _variants)
				{
					if (!string.IsNullOrWhiteSpace(v.Dir)
						&& hitBuildByDir.TryGetValue(Toolchain.NormalizeDir(v.Dir), out int b)
						&& v.Build != b)
					{
						v.Build = b;
						Log($"[变体] 「{v.Name}」版本号回填 b{b}（扫描实测 --version）");
					}
				}
				var hitByDir = hits.GroupBy(h => Toolchain.NormalizeDir(h.Dir), StringComparer.OrdinalIgnoreCase)
					.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
				foreach (Models.LlamaScanRecord r in _scanHits)
				{
					if (hitByDir.TryGetValue(Toolchain.NormalizeDir(r.Dir), out LlamaScanService.LlamaScanHit h))
					{
						// 旧扫描记录顺带回填引擎归类（扫描覆盖 arcint, 记录带 Engine）
						r.Engine = h.Engine;
						if (h.Build is int rb)
						{
							r.Build = rb;
						}
					}
				}
			}
			finally
			{
			}
			_changed();
			RefreshRows();
			Log($"[扫描] 登记完成: 新增 {added} 处（已写入全局扫描结果, 各方案自动可用；激活变体未切换）");
			win.Close();
		};
		win.ShowDialog();
	}

	/// <summary>扫描登记的名称去重：与现有变体或本批登记冲突时追加 " (2)"、" (3)"。</summary>
	private static string UniqueVariantName(string baseName, HashSet<string> taken)
	{
		string name = baseName;
		int n = 2;
		while (taken.Contains(name))
		{
			name = $"{baseName} ({n++})";
		}
		return name;
	}

	// ══════════ 🔄 检查更新（选中变体；主窗口版 CheckLlamaUpdateAsync 面向激活变体, 此处已知少量重复） ══════════

	private void CheckUpdate_Click(object sender, RoutedEventArgs e)
	{
		_ = CheckUpdateAsync();
	}

	private static bool InsideGitCheckout(string dir)
	{
		string? d = dir;
		for (int i = 0; d != null && i < 3; i++)
		{
			if (Directory.Exists(Path.Combine(d, ".git")) || File.Exists(Path.Combine(d, ".git")))
			{
				return true;
			}
			d = Path.GetDirectoryName(d);
		}
		return false;
	}

	private async Task CheckUpdateAsync()
	{
		Models.LlamaVariant? v = SelectedVariant();
		if (v == null || _busy)
		{
			return;
		}
		try
		{
			string dir = Toolchain.NormalizeDir(v.Dir);
			bool llamaRun = _isLlamaRunning();
			if (llamaRun)
			{
				Notice("Llama 服务正在运行，请先停止再更新。", isError: true);
				return;
			}
			if (UpdateService.FindLlamaServerExe(dir) == null)
			{
				Notice($"变体「{v.Name}」尚未安装（目录无 llama-server.exe）——请先用「＋ 安装新变体」完成安装。", isError: true);
				return;
			}
			// 12-04 更新目标闸: 更新器中间目录(_llama_update/_quarantine)与外部工具托管目录
			// (.lmstudio 等后端) 不作为更新目标——覆盖外部工具管理的安装就是"错误更新各个版本"
			if (Services.LlamaScanService.IsInternalOrForeignDir(dir))
			{
				Notice($"「{v.Name}」是启动器更新/隔离的内部目录或外部工具托管的安装（如 LM Studio 后端），不作为更新目标。\n建议「移除」该登记；LM Studio 的后端请在 LM Studio 内更新。", isError: true);
				return;
			}
			_busy = true;
			UpdateButtons(true, llamaRun);
			BtnCheckUpdate.Content = "⏳ 检查中...";
			int? local = await Task.Run(() => UpdateService.GetLocalLlamaBuild(dir));
			// 2026-12-06 回移 Linux 的 strict 后端闸门（2026-12-05 真机事故）：目录里已经装了某后端
			// （DetectBackend 探得到）时取包后端就是它，且禁止跨后端回退；探不到才回落 _resolveBackend
			// （方案手选/显卡自动，允许回退）。主窗口 CheckLlamaUpdateAsync 与此处必须同源。
			string detectedBackend = await Task.Run(() => UpdateService.DetectedUpdateBackend(dir));
			bool strictBackend = detectedBackend.Length > 0;
			string backendUpd = strictBackend ? detectedBackend : _resolveBackend();
			// 血缘（2026-11-29 prism 事故）：变体记录 TagPrefix 则按它过滤；未记录且仓库非官方
			// 按「任意 fork 前缀、排除官方形态」放行
			string expectedPrefix = v.TagPrefix ?? (v.Repo.Trim().Equals("ggml-org/llama.cpp", StringComparison.OrdinalIgnoreCase) ? "" : "?");
			// 层4½（2026-12-01 另一台机实测放行）：名字声明了 fork 家族而登记说官方 = 登记矛盾
			//（防护上线前的旧登记没有血缘字段）。不弹覆盖确认直接拒绝，给出重登记路径——
			// 对这种情况弹「是/否」就是在邀请用户亲手触发混装事故。
			string? family = LlamaLineage.ForkFamilyPrefixFromName(v.Name);
			if (family != null && LlamaLineage.IsOfficialRepo(v.Repo))
			{
				Notice($"变体「{v.Name}」名字带 fork 家族前缀「{family.TrimEnd('-')}」，登记仓库却是官方 {v.Repo}——登记矛盾，已拒绝预编译覆盖更新。\n请「移除」该变体后用「＋ 添加已安装」重登记选对来源仓库；若它其实想跟官方更新，请改名去掉该前缀。", isError: true);
				Log($"[更新] 已拒绝: 变体名声明 fork 家族 {family.TrimEnd('-')} 但登记仓库为官方 ({v.Name})");
				return;
			}
			// 共用目录（Linux main.py:1620 同口径）：检查阶段只提示，下载前那道闸才拒绝
			List<string> sharedAtCheck = UpdateService.VariantsSharingDir(_variants, v, dir);
			Log($"[更新] 检查变体「{v.Name}」: 目录 {dir}，仓库 {v.Repo}，后端 {backendUpd}（{(strictBackend ? "按目录里已装的" : "按显卡/手选")}）" + (expectedPrefix.Length > 0 ? $"，tag 前缀 {(expectedPrefix == "?" ? "fork(未记录)" : expectedPrefix.TrimEnd('-'))}" : "")
				+ (sharedAtCheck.Count > 0 ? "；⚠ 该目录另被变体共用: " + string.Join("、", sharedAtCheck) : ""));
			bool strictMiss = false;
			UpdateService.LlamaReleaseInfo? latest = await Task.Run(delegate
			{
				bool miss;
				UpdateService.LlamaReleaseInfo? r = UpdateService.FetchLatestLlamaRelease(v.Repo, backendUpd, local, expectedPrefix, strictBackend, out miss);
				strictMiss = miss;
				return r;
			});
			BtnCheckUpdate.Content = "🔄 检查更新";
			UpdateButtons(true, llamaRun);
			if (latest == null)
			{
				if (strictMiss)
				{
					// 严格闸门命中：上游有 release，但没有目录里那个后端的包——不是网络问题
					string strictMsg = UpdateService.StrictBackendMissMessage(v.Repo, backendUpd, dir);
					Log("[更新] 变体「" + v.Name + "」: " + strictMsg.Replace("\n", " "));
					Notice(strictMsg, isError: true);
					return;
				}
				bool noRel = await Task.Run(() => UpdateService.RepoHasNoReleases(v.Repo));
				if (noRel)
				{
					Log("[更新] 仓库 " + v.Repo + " 没有 GitHub Releases（源码 fork）——预编译检查不适用");
					Notice("仓库 " + v.Repo + " 没有 GitHub Releases（源码 fork）——更新请 git pull 自行重建。");
				}
				else
				{
					Notice("无法获取 llama.cpp 最新版本（网络不通或 GitHub 限流——匿名 API 每小时 60 次）。", isError: true);
				}
				return;
			}
			if (latest.Build > 0 && local.HasValue && latest.Build <= local.Value)
			{
				string upstream = string.IsNullOrEmpty(latest.StableVersion)
					? latest.Tag + "（滚动构建）"
					: latest.Tag + "（" + latest.StableVersion + " 稳定版）";
				string mismatch = "";
				if (local.Value != latest.Build)
				{
					mismatch = InsideGitCheckout(dir)
						? "\n\n⚠ 目录在 git checkout 里，build 不可比——更新请走 git pull + 重建。"
						: "\n\n⚠ 本地 build 与上游 release 不一致，可能是异源构建；加载报错时请重装该变体。";
				}
				Log("[更新] llama.cpp 已是最新: build " + local.Value + "（上游 " + upstream + "）");
				v.Build = local.Value;
				_changed();
				RefreshRows();
				Notice("llama.cpp 已是最新版本。\n当前: build " + local.Value + "\n上游: " + upstream + mismatch);
				return;
			}
			if (InsideGitCheckout(dir))
			{
				// fork/自建的 git checkout：预编译包覆盖会把官方二进制混进源码/构建树，直接阻止
				Notice("变体「" + v.Name + "」的目录在 git checkout 里，不能用预编译包覆盖——fork 请 git pull 自行重建。\n  " + dir, isError: true);
				Log("[更新] 已阻止: 目标目录在 git checkout 里，不能用预编译包覆盖 (" + dir + ")");
				return;
			}
			string current = local.HasValue ? "build " + local.Value : "未知";
			string latestDesc = string.IsNullOrEmpty(latest.StableVersion)
				? latest.Tag + "（滚动构建, build " + latest.Build + "）"
				: latest.Tag + "（" + latest.StableVersion + " 稳定版, build " + latest.Build + "）";
			string msg = "发现 llama.cpp 新版本:\n\n"
				+ "  变体: " + v.Name + "\n"
				+ "  当前: " + current + "\n"
				+ "  来源仓库: " + v.Repo + "\n"
				+ "  上游: " + latestDesc + "\n"
				+ "  预编译包: " + latest.AssetName + "\n\n"
				+ "将下载并覆盖更新到:\n  " + dir + "\n\n"
				+ "（仅更新二进制，不触碰模型）";
			if (MessageBox.Show(this, msg, "更新 llama.cpp", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
			{
				Log("[更新] 用户取消 llama.cpp 更新");
				return;
			}
			// 确认框期间服务可能已被启动: 复检, 不带锁覆盖运行中的 exe
			if (_isLlamaRunning())
			{
				Notice("Llama 已在运行，更新已取消。请先停止服务再更新。", isError: true);
				return;
			}
			// 共用目录闸（2026-12-06 回移 Linux main.py:1566-1585/1683-1685）：同一目录被多个变体登记时，
			// 「更新这个变体」实际把其它变体的程序也一并换了——点名拒绝，让用户先移除多余登记。
			List<string> sharedWith = UpdateService.VariantsSharingDir(_variants, v, dir);
			if (sharedWith.Count > 0)
			{
				Log("[更新] 已拒绝: 目录 " + dir + " 被变体 " + string.Join("、", sharedWith) + " 与「" + v.Name + "」共用");
				Notice("变体「" + v.Name + "」的目录同时被 " + string.Join("、", sharedWith) + " 登记:\n  " + dir
					+ "\n更新它会一并改掉这些变体的程序。请先「移除」多余的登记（保留一个），再更新。", isError: true);
				return;
			}
			BtnCheckUpdate.Content = "⏳ 下载更新中...";
			ShowDlPanel("下载 " + latest.AssetName + "（" + (latest.Size / 1048576.0).ToString("F0") + "MB）");
			var hooks = MakeHooks();
			(bool ok, string m) = await UpdateService.ApplyLlamaUpdateAsync(dir, latest, hooks, v.TagPrefix);
			UpdateService.CleanupLauncherTemp();
			HideDlPanel();
			BtnCheckUpdate.Content = "🔄 检查更新";
			Log("[更新] " + m);
			if (ok)
			{
				v.Build = latest.Build;
				v.TagPrefix = string.IsNullOrEmpty(latest.ForkPrefix) ? (v.TagPrefix ?? "") : latest.ForkPrefix;
				var ver = UpdateService.GetLocalLlamaVersion(dir);
				if (ver != null && !string.IsNullOrEmpty(ver.Value.commit))
				{
					v.Commit = ver.Value.commit;
				}
				// 2026-12-06 回写实际装上的后端（Linux main.py:1714-1715 同语义）。CS 的 LlamaVariant 没有
				// Linux 的 Backend 字段，可存后端的只有 EngineBackend（文档语义是 arcint 的厂商后端，llama
				// 变体各消费点按 llama 忽略、BackendKind 对不认识的值仍归一 nvidia），这里借用它留痕。
				string installedBackend = UpdateService.DetectedUpdateBackend(dir);
				if (installedBackend.Length > 0)
				{
					v.EngineBackend = installedBackend;
				}
				_changed();
				RefreshRows();
				Notice("更新完成。\n" + m);
			}
			else
			{
				Notice("更新失败:\n" + m, isError: true);
			}
		}
		catch (Exception ex)
		{
			AppLog.WriteError("llama.cpp 更新(" + v?.Name + "): " + ex);
			Log("更新出错: " + ex.Message);
			Notice("更新出错: " + ex.Message, isError: true);
		}
		finally
		{
			_busy = false;
			HideDlPanel();
			BtnCheckUpdate.Content = "🔄 检查更新";
			UpdateButtons(VariantList.SelectedIndex >= 0, _isLlamaRunning());
		}
	}

	// ══════════ ⭐ 设为当前 / 🗑 移除 ══════════

	private void SetActive_Click(object sender, RoutedEventArgs e)
	{
		Models.LlamaVariant? v = SelectedVariant();
		if (v == null || _busy || _isLlamaRunning())
		{
			if (_isLlamaRunning())
			{
				Notice("Llama 服务运行中，请先停止再切换变体。", isError: true);
			}
			return;
		}
		if (_setActiveVariant(v.Name))
		{
			Log($"[变体] 已切换当前变体: {v.Name}");
			RefreshRows();
		}
		else
		{
			Notice("切换被主窗口拒绝（Llama 服务运行中）。", isError: true);
		}
	}

	private void Remove_Click(object sender, RoutedEventArgs e)
	{
		Models.LlamaVariant? v = SelectedVariant();
		if (v == null || _busy)
		{
			return;
		}
		if (_variants.Count <= 1)
		{
			Notice("至少保留一个变体。", isError: true);
			return;
		}
		if (MessageBox.Show(this, $"从列表移除变体「{v.Name}」？\n（不删除磁盘上的程序文件）", "移除变体", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
		{
			return;
		}
		string removedDir = v.Dir ?? "";
		_variants.Remove(v);
		// 全局反注册: 移除变体 = 从全局扫描结果里也拿掉, 否则下个方案加载又合并回来
		LlamaScanHitsRemoveByDir(removedDir);
		_changed();
		RefreshRows();
		Log($"[变体] 已移除 {v.Name}（全局扫描结果同步移除）");
	}

	// ══════════ 共享帮手 ══════════

	private void LlamaScanHitsAdd(string name, string dir, string repo, int? build, bool gitCheckout, string engine = "llama")
	{
		string norm = Toolchain.NormalizeDir(dir);
		if (string.IsNullOrWhiteSpace(norm))
		{
			return;
		}
		Models.LlamaScanRecord? hit = _scanHits.FirstOrDefault(h => Toolchain.NormalizeDir(h.Dir) == norm);
		if (hit == null)
		{
			_scanHits.Add(new Models.LlamaScanRecord { Name = name, Dir = norm, Repo = repo, Build = build, GitCheckout = gitCheckout, Engine = engine });
		}
		else
		{
			hit.Name = name;
			hit.Repo = repo;
			if (build.HasValue)
			{
				hit.Build = build;
			}
			hit.GitCheckout = gitCheckout;
			hit.Engine = engine;
		}
	}

	private void LlamaScanHitsRemoveByDir(string dir)
	{
		string norm = Toolchain.NormalizeDir(dir);
		if (string.IsNullOrWhiteSpace(norm))
		{
			return;
		}
		for (int i = _scanHits.Count - 1; i >= 0; i--)
		{
			if (Toolchain.NormalizeDir(_scanHits[i].Dir) == norm)
			{
				_scanHits.RemoveAt(i);
			}
		}
	}

	private static string? PickFolder(string title, string? initialDir)
	{
		Microsoft.Win32.OpenFolderDialog dialog = new Microsoft.Win32.OpenFolderDialog
		{
			Title = title
		};
		if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
		{
			dialog.InitialDirectory = initialDir;
		}
		return dialog.ShowDialog() == true ? dialog.FolderName : null;
	}

	/// <summary>仓库链接 → (owner, owner/repo)。支持 主页地址/.git/tree/branch/releases 等深链/裸 owner/repo。</summary>
	private static (string owner, string repo)? ParseRepoInput(string? input)
	{
		string t = (input ?? "").Trim();
		if (t.Length == 0)
		{
			return null;
		}
		foreach (var pre in new[] { "https://github.com/", "http://github.com/", "https://www.github.com/", "http://www.github.com/", "github.com/", "www.github.com/" })
		{
			if (t.StartsWith(pre, StringComparison.OrdinalIgnoreCase))
			{
				t = t[pre.Length..];
				break;
			}
		}
		int hash = t.IndexOf('#');
		if (hash >= 0)
		{
			t = t[..hash];
		}
		var seg = t.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (seg.Length < 2)
		{
			return null;
		}
		string owner = seg[0];
		string repo = seg[1];
		if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
		{
			repo = repo[..^4];
		}
		if (owner.Length == 0 || repo.Length == 0)
		{
			return null;
		}
		return (owner, owner + "/" + repo);
	}
}
