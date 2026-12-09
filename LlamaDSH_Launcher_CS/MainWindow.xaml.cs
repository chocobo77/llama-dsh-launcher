using System;
using System.CodeDom.Compiler;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using UniformGrid = System.Windows.Controls.Primitives.UniformGrid;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LlamaDSH_Launcher.Models;
using LlamaDSH_Launcher.Services;
using Microsoft.Win32;

namespace LlamaDSH_Launcher;

public partial class MainWindow : Window, IComponentConnector, IParamState
{
	private static readonly string CFG_DIR = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal));

	private const string CFG_FILE = "LlamaDSH_Launcher_config.json";

	private Process? _llamaProc;

	private ProcessTracker? _dshTracker;

	private Process? _dshProc;
	private bool _dshAdminMode; // DSH 是否以管理员提权方式运行（影响停止回退与状态显示）

	private readonly GpuMonitor _gpuMonitor;

	private CancellationTokenSource? _perfCts;

	private Thread? _perfThread;

	private PerformanceCounter? _cpuCounter;

	private string _lastLogLine;

	private int _dshHiddenCount;

	private int _dshRetriesLeft;

	private string? _dshBootLogPath;

	// boot log 里的令牌横幅是否属于**当前**进程(等价 Linux _boot_log_owns): 只有本次会话由启动器
	// 拉起的 DSH 才会把 `dsh web: …?token=…` 横幅写进 _dshBootLogPath(WMI/提权/普通三条启动路径
	// 都把 stdout 重定向到该文件)。接管/收编的外部 DSH 不写这个文件, 里面残留的是上一次启动会话
	// 的旧令牌 —— 拿旧令牌开浏览器只会撞同一堵墙还更迷惑, 所以宁可回退裸 URL。
	// 此标志是 DshWebUrl() 取不取令牌的闸门(启动成功置真; 接管/停止置假)。
	private volatile bool _dshBootLogOwned;

	private CancellationTokenSource? _dshTailCts;

	// ===== 活体接管(12-03: DSH 内自主重启会让面板丢失进程控制) =====
	// 刚点过"停止"后的抑制窗口(毫秒时刻, Environment.TickCount64 口径): 端口还没释放的
	// 退出期不能把"正在死掉的旧实例"当成新实例接回来, 否则停止流程被接管分支抢跑
	private long _dshTakeoverSuppressUntil;

	private long _llamaTakeoverSuppressUntil;

	// DSH 活体重接的后台身份探针单飞(含 HTTP 指纹, 最多 1.2s, 不能上 UI 线程)
	private volatile bool _dshLiveAdoptInFlight;

	// 去重缓存: 3080 属主探针只在新 pid 首次出现时做完整身份判定(WARN/收编都不刷屏)
	private int _lastExternal3080Pid;

	private int _lastRetakeWarnPid;

	// llama 日志尾随(接管实例配了 --log-file 时续接日志源; 与 DSH 尾随互不干扰)
	private CancellationTokenSource? _llamaTailCts;

	private CancellationTokenSource? _envChainCts;

	// 最近一次 AutoFill 提示集合（用于去重，避免击键刷屏）
	private string? _lastAutoFillHints;

	// 上一次由 AutoFill 写入的 alias 值(区分用户手改与自动值)
	private string? _lastAutoFilledAlias;

	// DSH 升级自动重建 (git HEAD 变化 → clean + build:lib + build:web)
	private DispatcherTimer? _dshRebuildTimer;
	private string _dshRebuildLogPath = "";
	private long _dshRebuildLogPos;
	private string _dshRebuildHead = "";
	private Action? _dshRebuildDone;
	private DateTime _dshRebuildDeadline;

	private string _dshRebuildDir = "";

	private bool _dshCompatRunning;
	private bool _dshPluginsRunning;
	private bool _dshBackupRunning;
	private bool _dirSearchRunning;

	private DispatcherTimer? _dshVerifyTimer;

	private DateTime _dshVerifyDeadline;

	private bool _vramBreakerTriggered;

	private readonly string _stateFile;

	private readonly string _cfgPathFile;

	private readonly string _windowStateFile;

	// 运行日志环形缓冲: (序号, 级别, 文本)。容量与 Linux 侧 LogHub.ring 对齐为 2000,
	// agent 的 logs 端点与 run.log 是同一份内容的两个视图(以前是两个独立真相)。
	private readonly Queue<(long seq, DateTimeOffset ts, string level, string text)> _runRing = new Queue<(long, DateTimeOffset, string, string)>();

	private readonly object _runLogLock;

	// 运行日志的单调行序号(agent logs 游标基准)
	private long _runLogSeq;

	// 已落盘到的序号: run.log 增量写用它当游标(以前只在退出时整段落盘,
	// 崩溃或被 taskkill 就把本次会话的日志全丢掉)
	private long _runLogFlushedSeq;

	private long _runLogLastFlushTick;

	private const int RunLogMaxLines = 2000;

	// 攒这么多行或距上次落盘这么久就写一次 run.log
	private const int RunLogFlushLines = 200;

	private const long RunLogFlushMs = 5000L;

	private string _configDir;

	private string _configFilename;

	private Dictionary<string, ProfileConfig> _profiles;

	private string _currentProfile;

	private string _lastCmd;

	/// <summary>命令预览里手动追加的自定义参数（橙色显示，实际启动时追加到末尾）。</summary>
	private List<string> _customArgs = new();

	/// <summary>命令预览是否处于编辑态；编辑期间 RefreshCmd 不覆盖用户输入。</summary>
	private bool _cmdEditing;

	/// <summary>进入编辑态时的基础命令 token（自定义参数只能是它后面的追加部分）。</summary>
	private List<string> _cmdEditBase = new();

	/// <summary>日志是否跟随到底部：用户向上滚动后置 false，滚回底部再置 true。</summary>
	private bool _logAutoFollow = true;

	private readonly DispatcherTimer _healthTimer;

	/// <summary>UI 日志批量通道：(文本, run.log 级别)。FlushLogs 每 100ms 合并 400 行一次 AppendText。
	/// 字段初始化器直接建队: XAML 解析期间 IsSelected 触发的 SelectionChanged 处理器就可能调 Log,
	/// 等到构造函数赋值就晚了(旧实现靠 BeginInvoke 延迟躲过, 批量通道是同步入队)。</summary>
	private readonly ConcurrentQueue<(string Text, string Level)> _logPending = new();

	private readonly DispatcherTimer _logTimer;

	private const int LogMaxLines = 2000;

	private const int LogTrimKeep = 1700;

	private NotifyIcon? _trayIcon;

	/// <summary>提示条自动隐藏计时器（懒创建，见 ShowNotice）。</summary>
	private System.Windows.Threading.DispatcherTimer? _noticeTimer;

	/// <summary>本次点击"启动"后是否已经尝试过"重连 node_modules 链接"自愈，避免反复触发。</summary>
	private bool _dshModuleHealTried;

	/// <summary>本次启动就绪后是否已经自动开过界面（Web 方式弹系统浏览器；每次手动"启动 DSH"只开一次）。</summary>
	private bool _dshFrontAutoOpened;

	/// <summary>Web 就绪探测等待在途（TryAutoOpenWeb 的后台轮询单飞）。</summary>
	private volatile bool _webReadyWaitInFlight;

	/// <summary>界面方式=桌面壳时本面板拉起的壳进程（host 由壳自管，面板只负责拉起与停止）。</summary>
	private Process? _dshShellProc;

	/// <summary>桌面壳停止流程在途（FinishStopShellAsync 收尾中）：HealthCheck 的壳状态收敛此时不抢标签。</summary>
	private bool _dshShellStopping;

	// 启动前检查(残留锁/升级检测)进行中标记: 检查已移出 UI 线程, 期间再点按钮会并发两次
	private bool _dshPrepareBusy;

	// 启动链改名审计单飞(等价 Linux _rename_audit_pending): 同一时刻只跑一份(重试/连点启动不重复扫插件目录)
	private volatile bool _dshRenameAuditPending;

	/// <summary>测试启动时临时打开了 --log-verbose，停止后需要还原。</summary>
	private bool _vramTestVerboseRestore;

	private List<ParamDefinition> _paramDefs;

	private ParamSchemaLoadResult _paramSchema = new();

	private List<ParamGroupDef> _paramGroups = new();

	/// <summary>最近一次 BuildCmd 依赖/校验未通过的参数清单（启动时弹窗确认）。</summary>
	private List<string> _lastViolations = new();

	private bool _inDepEval;

	private readonly Dictionary<string, (System.Windows.Controls.CheckBox ec, System.Windows.Controls.Control vw)> _pw;

	private readonly Dictionary<string, System.Windows.Controls.CheckBox> _pbw;

	/// <summary>参数行索引（过滤用）：每行记录所属组、子组与行元素。</summary>
	private readonly List<(string GrpId, string GrpTitle, string Sub, UIElement Row, ParamDefinition Def)> _paramRows = new();
	// 每个参数行下方的真实启动参数回显标签
	private readonly Dictionary<string, System.Windows.Controls.TextBlock> _argLabels = new Dictionary<string, System.Windows.Controls.TextBlock>();
	/// <summary>参数 flag → 悬停提示宿主（bool 行=CheckBox、值行=整行 DockPanel）。行级统一提示后，
	/// requires 动态警告也要改写宿主上的提示，经此索引定位。</summary>
	private readonly Dictionary<string, System.Windows.DependencyObject> _rowTipHost = new();
	private ParamBuildResult? _lastParamBuild;

	/// <summary>子组内容面板缓存（key = 组id + 子组名），导航切换时挂到 ParamContent。</summary>
	private readonly Dictionary<string, FrameworkElement> _subPanels = new();

	/// <summary>左侧导航条目（用于选中态与过滤徽章更新）。</summary>
	private readonly List<(Border Item, TextBlock Title, TextBlock Badge, string GrpId, string GrpTitle, string Sub, int Count)> _navItems = new();

	private (string GrpId, string Sub)? _currentSub;

	public MainWindow()
	{
		//IL_00bf: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c4: Unknown result type (might be due to invalid IL or missing references)
		//IL_00dd: Expected O, but got Unknown
		//IL_00e9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ee: Unknown result type (might be due to invalid IL or missing references)
		//IL_0107: Expected O, but got Unknown
		//IL_01c0: Unknown result type (might be due to invalid IL or missing references)
		//IL_01ca: Expected O, but got Unknown
		_gpuMonitor = new GpuMonitor();
		_lastLogLine = "";
		_stateFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh_launcher_state.json");
		_cfgPathFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".llamadsh_config_path.json");
		_windowStateFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".llamadsh_window.json");
		_runLogLock = new object();
		_profiles = new Dictionary<string, ProfileConfig>();
		_currentProfile = "默认方案";
		_lastCmd = "";
		_healthTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(5.0)
		};
		_logTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(100.0)
		};
		_pw = new Dictionary<string, (System.Windows.Controls.CheckBox, System.Windows.Controls.Control)>();
		_pbw = new Dictionary<string, System.Windows.Controls.CheckBox>();
		
		_configDir = CFG_DIR;
		_configFilename = "LlamaDSH_Launcher_config.json";
		_paramSchema = ParamSchemaService.Load();
		_paramDefs = _paramSchema.Defs;
		_paramGroups = _paramSchema.Groups;
		if (_paramSchema.Errors.Count > 0 || _paramSchema.Warnings.Count > 0)
		{
			string schemaMsg = string.Join("\n", _paramSchema.Errors.Concat(_paramSchema.Warnings));
			Dispatcher.BeginInvoke(new Action(delegate
			{
				ShowNotice(schemaMsg, isError: true);
			}));
		}
		LoadConfigDirFromFile();
		InitializeComponent();
		LogArea.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(LogArea_ScrollChanged));
		ChkAutoScroll.Checked += delegate
		{
			_logAutoFollow = true;
			LogArea.ScrollToEnd();
		};
		ChkAutoScroll.Unchecked += delegate
		{
			_logAutoFollow = false;
		};
		BuildParamGroups();
		ShowSection("path");
		SetupTray();
		WireLiveRefresh();
		RefreshCmdNow();
		StartPerfMonitor();
		LoadState();
		ApplyAdminModeScopeHint();
		// 界面方式控件灰显按当前选择收敛（XAML 默认=桌面壳；profile 异步加载后 ApplyConfig 会再刷一次）
		ApplyDshFrontUiState();
		TryStartAgentApi();
		_healthTimer.Tick += HealthCheck;
		_healthTimer.Start();
		_logTimer.Tick += delegate
		{
			FlushLogs();
		};
		_logTimer.Start();
		base.IsVisibleChanged += new DependencyPropertyChangedEventHandler(OnVisibilityChanged);
		// 最小化到任务栏同样进轻量模式(托盘路径在 Window_Closing 的 Hide 分支)
		StateChanged += (_, _) =>
		{
			if (base.WindowState == WindowState.Minimized)
			{
				EnterTrayLightMode();
			}
			else
			{
				ExitTrayLightMode();
			}
		};
	}

	private void BuildParamGroups()
	{
		_paramRows.Clear();
		_argLabels.Clear();
		_rowTipHost.Clear();
		_subPanels.Clear();
		_navItems.Clear();
		_currentSub = null;
		InputParamFilter.TextChanged -= InputParamFilter_TextChanged;
		InputParamFilter.Clear();
		InputParamFilter.TextChanged += InputParamFilter_TextChanged;
		ParamNavPanel.Children.Clear();
		ParamContent.Children.Clear();
		foreach (ParamGroupDef g in _paramGroups.OrderBy((ParamGroupDef x) => x.Order))
		{
			List<ParamDefinition> items = _paramDefs.Where((ParamDefinition p) => p.Group == g.Id && !p.Hidden).ToList();
			if (items.Count == 0)
			{
				continue;
			}
			// 左侧导航: 组标题(一级标题 = 大号 + 加粗 + accent 色, 与子组条目拉开层级;
			// 与 Linux 端 webui 的 .navGrpTitle 同一套规格)
			ParamNavPanel.Children.Add(new System.Windows.Controls.TextBlock
			{
				Text = g.Title,
				Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3a, 0xa9, 0xff)),
				FontSize = 14.0,
				FontWeight = FontWeights.Bold,
				Margin = new Thickness(4, 12, 0, 4)
			});
			// 子组聚合: 同一子组的参数聚拢（即使 yml 中不连续）
			foreach (IGrouping<string, ParamDefinition> sg in items.GroupBy((ParamDefinition p) => p.Subgroup ?? ""))
			{
				Grid grid = new Grid();
				// 一参数一行：单列布局，输入框可横跨整行（原先左右两列各塞一个参数，长值与下拉都过窄）
				grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
				int idx = 0;
				foreach (ParamDefinition item in sg)
				{
					if (item.Type == ParamType.Bool)
					{
						System.Windows.Controls.CheckBox checkBox = new System.Windows.Controls.CheckBox
						{
							Content = item.Label,
							IsChecked = string.Equals(item.DefaultValue, "true", StringComparison.OrdinalIgnoreCase),
							Foreground = System.Windows.Media.Brushes.White,
							Margin = new Thickness(0.0, 1.0, 0.0, 1.0)
						};
						checkBox.Checked += delegate
						{
							RefreshCmd();
						};
						checkBox.Unchecked += delegate
						{
							RefreshCmd();
						};
						_pbw[item.Flag] = checkBox;
						_rowTipHost[item.Flag] = checkBox;
						AttachRowTip(checkBox, RowTipText(item));
						PlaceParamRow(grid, checkBox, ref idx);
						_paramRows.Add((g.Id, g.Title, sg.Key, checkBox, item));
						System.Windows.Controls.TextBlock boolArg = new System.Windows.Controls.TextBlock
						{
							Text = "--" + item.Flag,
							FontFamily = new System.Windows.Media.FontFamily("Consolas"),
							FontSize = 12.0,
							TextWrapping = TextWrapping.Wrap,
							Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(139, 154, 169)),
							Margin = new Thickness(20.0, 0.0, 0.0, 4.0)
						};
						_argLabels[item.Flag] = boolArg;
						PlaceParamRow(grid, boolArg, ref idx);
						continue;					}
					DockPanel dockPanel = new DockPanel
					{
						Margin = new Thickness(0.0, 1.0, 0.0, 1.0),
						// 透明底让整行（含空白区）可命中——提示挂整行后才不会只在文字上偶发触发
						Background = System.Windows.Media.Brushes.Transparent
					};
					System.Windows.Controls.CheckBox checkBox2 = new System.Windows.Controls.CheckBox
					{
						IsChecked = item.Enabled,
						VerticalAlignment = VerticalAlignment.Center,
						Margin = new Thickness(0.0, 0.0, 6.0, 0.0)
					};
					System.Windows.Controls.Label element = new System.Windows.Controls.Label
					{
						Content = item.Label + ":",
						Width = 160.0,
						Foreground = System.Windows.Media.Brushes.White,
						VerticalAlignment = VerticalAlignment.Center,
						Padding = new Thickness(0.0)
					};
					System.Windows.Controls.Control control;
					if (item.Type == ParamType.Combo && item.Options != null)
					{
						NoScrollComboBox noScrollComboBox = new NoScrollComboBox
						{
							IsEditable = true,
							MinWidth = 70.0,
							MaxWidth = item.Wide ? double.PositiveInfinity : 420.0,
							HorizontalAlignment = item.Wide ? System.Windows.HorizontalAlignment.Stretch : System.Windows.HorizontalAlignment.Left
						};
						foreach (string option in item.Options)
						{
							noScrollComboBox.Items.Add(option);
						}
						noScrollComboBox.Text = item.DefaultValue.ToString() ?? "";
						control = noScrollComboBox;
						checkBox2.Checked += delegate
						{
							RefreshCmd();
						};
						checkBox2.Unchecked += delegate
						{
							RefreshCmd();
						};
						noScrollComboBox.SelectionChanged += delegate
						{
							RefreshCmd();
						};
					}
					else
					{
						System.Windows.Controls.TextBox obj = new System.Windows.Controls.TextBox
						{
							Text = (item.DefaultValue.ToString() ?? ""),
							TextWrapping = TextWrapping.Wrap,
							MinWidth = 70.0,
							MaxWidth = item.Wide ? double.PositiveInfinity : 420.0,
							HorizontalAlignment = item.Wide ? System.Windows.HorizontalAlignment.Stretch : System.Windows.HorizontalAlignment.Left
						};
						control = obj;
						checkBox2.Checked += delegate
						{
							RefreshCmd();
						};
						checkBox2.Unchecked += delegate
						{
							RefreshCmd();
						};
						obj.TextChanged += delegate
						{
							RefreshCmd();
						};
					}
					DockPanel.SetDock(checkBox2, Dock.Left);
					dockPanel.Children.Add(checkBox2);
					DockPanel.SetDock(element, Dock.Left);
					dockPanel.Children.Add(element);
					dockPanel.Children.Add(control);
					_pw[item.Flag] = (checkBox2, control);
					_rowTipHost[item.Flag] = dockPanel;
					// 行级统一提示: 一行一份文案(旗标名 + 说明), 悬停行内任何位置都是同一段,
					// 不再因横移过 勾选框(旗标名)/标签(说明)/输入框(说明) 三个提示区而闪断
					AttachRowTip(dockPanel, RowTipText(item));
					PlaceParamRow(grid, dockPanel, ref idx, item.Wide);
					_paramRows.Add((g.Id, g.Title, sg.Key, dockPanel, item));
					System.Windows.Controls.TextBlock argLbl = new System.Windows.Controls.TextBlock
					{
						FontFamily = new System.Windows.Media.FontFamily("Consolas"),
						FontSize = 12.0,
						TextWrapping = TextWrapping.Wrap,
						Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(139, 154, 169)),
						Margin = new Thickness(184.0, 0.0, 0.0, 4.0)
					};
					_argLabels[item.Flag] = argLbl;
					PlaceParamRow(grid, argLbl, ref idx);
				}
				_subPanels[g.Id + "\u0001" + sg.Key] = grid;
				AddNavItem(g, sg.Key, sg.Count());
			}
		}
		if (_navItems.Count > 0)
		{
			SelectSubgroup(_navItems[0].GrpId, _navItems[0].Sub);
		}
		ApplyParamFilter();
	}

	/// <summary>行提示的基础文案（旗标名 + 说明）。初建（BuildParamGroups）与依赖评估覆盖写
	/// （EvaluateDepUI）两处共用同一组装，⚠ 前置未满足 只追加在其后——否则覆盖写会把旗标
	/// 前缀抹掉、说明为空的参数还会丢掉 --flag 兜底提示（评审第十七轮第 1 条）。</summary>
	private static string RowTipText(ParamDefinition d)
	{
		return string.IsNullOrEmpty(d.Tooltip) ? "--" + d.Flag : "--" + d.Flag + "\n" + d.Tooltip;
	}

	/// <summary>参数页悬停提示统一入口（文案 + 触发节奏一次设齐）。触发不稳的三处根因——
	/// 默认约 400ms 起显延迟让快速扫览永远等不到弹出、默认 5 秒后自动消失打断阅读、
	/// 行内子控件各挂各的提示横移即闪断——分别处理：起显压到 300ms、驻留拉长到 30 秒、
	/// 500ms 内换行免延迟；文案本体（超长说明换行渲染）由 App.xaml 的 ToolTip 全局样式负责。</summary>
	private static void AttachRowTip(System.Windows.DependencyObject host, string? tip)
	{
		System.Windows.Controls.ToolTipService.SetToolTip(host, string.IsNullOrEmpty(tip) ? null : tip);
		System.Windows.Controls.ToolTipService.SetInitialShowDelay(host, 300);
		System.Windows.Controls.ToolTipService.SetShowDuration(host, 30000);
		System.Windows.Controls.ToolTipService.SetBetweenShowDelay(host, 500);
	}

	/// <summary>添加左侧导航子组条目（名称 + 参数计数徽章），点击切换右侧内容。</summary>
	private void AddNavItem(ParamGroupDef g, string sub, int count)
	{
		System.Windows.Controls.TextBlock title = new System.Windows.Controls.TextBlock
		{
			Text = sub,
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(201, 209, 217)),
			VerticalAlignment = VerticalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		System.Windows.Controls.TextBlock badge = new System.Windows.Controls.TextBlock
		{
			Text = count.ToString(),
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194)),
			FontSize = 12.0,
			VerticalAlignment = VerticalAlignment.Center
		};
		title.FontSize = 13.0;                     // 二级标题: 比组标题(13)小一号、常规色
		DockPanel.SetDock(badge, Dock.Right);
		DockPanel dp = new DockPanel();
		dp.Children.Add(badge);
		dp.Children.Add(title);
		Border item = new Border
		{
			Child = dp,
			CornerRadius = new CornerRadius(4),
			Padding = new Thickness(9, 5, 8, 5),
			Margin = new Thickness(12, 1, 0, 1),   // 二级条目相对一级标题缩进

			Background = System.Windows.Media.Brushes.Transparent,
			Cursor = System.Windows.Input.Cursors.Hand
		};
		AttachRowTip(item, g.Title + " ▸ " + sub + "（" + count + " 个参数）");
		string grpId = g.Id;
		string grpTitle = g.Title;
		item.MouseEnter += delegate
		{
			if (_currentSub != (grpId, sub))
			{
				item.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(33, 38, 45));
			}
		};
		item.MouseLeave += delegate
		{
			if (_currentSub != (grpId, sub))
			{
				item.Background = System.Windows.Media.Brushes.Transparent;
			}
		};
		item.MouseLeftButtonUp += delegate
		{
			SelectSubgroup(grpId, sub);
		};
		ParamNavPanel.Children.Add(item);
		_navItems.Add((item, title, badge, grpId, grpTitle, sub, count));
	}

	private static string SubKey(string grpId, string sub)
	{
		return grpId + "\u0001" + sub;
	}

	/// <summary>切换右侧显示的子组，并更新导航选中态与面包屑。</summary>
	private void SelectSubgroup(string grpId, string sub)
	{
		_currentSub = (grpId, sub);
		string? grpTitle = _navItems.FirstOrDefault(n => n.GrpId == grpId && n.Sub == sub).GrpTitle;
		ParamContent.Children.Clear();
		if (_subPanels.TryGetValue(SubKey(grpId, sub), out FrameworkElement? panel))
		{
			ParamContent.Children.Add(panel);
		}
		int count = _navItems.FirstOrDefault(n => n.GrpId == grpId && n.Sub == sub).Count;
		// 面包屑按层级着色: 组名一级(accent/加粗/13px) ▸ 子组二级(亮色) · 计数弱色,
		// 与左侧导航的层级规格一致(Linux 端 breadcrumb 同步这套样式)
		ParamBreadcrumb.Inlines.Clear();
		ParamBreadcrumb.Inlines.Add(new System.Windows.Documents.Run(grpTitle ?? grpId)
		{
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3a, 0xa9, 0xff)),
			FontSize = 14.0,
			FontWeight = FontWeights.Bold
		});
		ParamBreadcrumb.Inlines.Add(new System.Windows.Documents.Run("  ▸  ")
		{
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194)),
			FontSize = 13.0
		});
		ParamBreadcrumb.Inlines.Add(new System.Windows.Documents.Run(sub)
		{
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 237, 243)),
			FontSize = 13.0
		});
		ParamBreadcrumb.Inlines.Add(new System.Windows.Documents.Run("   ·   " + count + " 个参数")
		{
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194)),
			FontSize = 12.0
		});
		foreach (var n in _navItems)
		{
			bool sel = n.GrpId == grpId && n.Sub == sub;
			n.Item.Background = sel ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(38, 79, 120)) : System.Windows.Media.Brushes.Transparent;
			n.Title.Foreground = new SolidColorBrush(sel ? System.Windows.Media.Color.FromRgb(255, 255, 255) : System.Windows.Media.Color.FromRgb(201, 209, 217));
			n.Badge.Foreground = new SolidColorBrush(sel ? System.Windows.Media.Color.FromRgb(255, 255, 255) : System.Windows.Media.Color.FromRgb(166, 179, 194));
		}
	}

	private static bool ParamMatches(ParamDefinition d, string sub, string grpTitle, string q)
	{
		return d.Flag.Contains(q, StringComparison.OrdinalIgnoreCase)
			|| d.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
			|| sub.Contains(q, StringComparison.OrdinalIgnoreCase)
			|| d.Tooltip.Contains(q, StringComparison.OrdinalIgnoreCase)
			|| grpTitle.Contains(q, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>按关键词全局过滤：右侧聚合显示所有命中的子组（分节标题 + 命中行），
	/// 左侧导航显示命中数、无命中的条目淡化；空关键词恢复选中子组视图。</summary>
	private void ApplyParamFilter()
	{
		string q = (InputParamFilter.Text ?? "").Trim();
		bool filtering = q.Length > 0;
		BtnClearParamFilter.Visibility = filtering ? Visibility.Visible : Visibility.Collapsed;
		if (!filtering)
		{
			foreach (var r in _paramRows)
			{
				r.Row.Visibility = Visibility.Visible;
			}
			foreach (var n in _navItems)
			{
				n.Item.Opacity = 1;
				n.Badge.Text = n.Count.ToString();
			}
			if (_currentSub.HasValue)
			{
				SelectSubgroup(_currentSub.Value.GrpId, _currentSub.Value.Sub);
			}
			return;
		}
		ParamContent.Children.Clear();
		int total = 0;
		bool any = false;
		foreach (var n in _navItems)
		{
			var rows = _paramRows.Where(r => r.GrpId == n.GrpId && r.Sub == n.Sub).ToList();
			var hits = rows.Where(r => ParamMatches(r.Def, n.Sub, n.GrpTitle, q)).ToList();
			if (hits.Count == 0)
			{
				n.Item.Opacity = 0.35;
				n.Badge.Text = "0";
				continue;
			}
			any = true;
			total += hits.Count;
			n.Item.Opacity = 1;
			n.Badge.Text = hits.Count.ToString();
			ParamContent.Children.Add(new System.Windows.Controls.TextBlock
			{
				Text = n.GrpTitle + "  ▸  " + n.Sub + "   ·   " + hits.Count + " 项",
				Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(210, 168, 83)),
				FontSize = 13.0,
				FontWeight = FontWeights.SemiBold,
				Margin = new Thickness(0, 8, 0, 3)
			});
			string key = SubKey(n.GrpId, n.Sub);
			if (_subPanels.TryGetValue(key, out FrameworkElement? panel))
			{
				foreach (var r in rows)
				{
					r.Row.Visibility = hits.Contains(r) ? Visibility.Visible : Visibility.Collapsed;
					// 回显行是独立 Grid 行, 不随主行折叠会变成无归属的孤儿
					if (_argLabels.TryGetValue(r.Def.Flag, out System.Windows.Controls.TextBlock? lbl))
					{
						lbl.Visibility = r.Row.Visibility;
					}
				}
				panel.Visibility = Visibility.Visible;
				ParamContent.Children.Add(panel);
			}
		}
		if (!any)
		{
			ParamContent.Children.Add(new System.Windows.Controls.TextBlock
			{
				Text = "没有匹配 \"" + q + "\" 的参数",
				Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194)),
				Margin = new Thickness(0, 12, 0, 0)
			});
		}
		ParamBreadcrumb.Text = "🔍  \"" + q + "\"   ·   命中 " + total + " 个参数 / " + _navItems.Count(n => n.Item.Opacity == 1) + " 个分类";
	}

	private void InputParamFilter_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
	{
		ApplyParamFilter();
	}

	private void ClearParamFilter_Click(object sender, RoutedEventArgs e)
	{
		InputParamFilter.Clear();
	}

	/// <summary>一参数一行：每个参数独占一行（原先两列每行塞两个，长值/下拉过窄）。wide 仅表达“值较长”，由控件 MaxWidth 决定铺满与否。</summary>
	private static void PlaceParamRow(Grid g, UIElement el, ref int idx, bool wide = false)
	{
		while (g.RowDefinitions.Count <= idx)
		{
			g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		}
		Grid.SetRow(el, idx);
		Grid.SetColumn(el, 0);
		g.Children.Add(el);
		idx++;
	}

	// ==================== 参数依赖引擎（配置驱动） ====================

	// IParamState 显式实现：规则引擎（ParamRules）与 UI 状态之间的唯一接线点
	// —— 参数面板的勾选/输入即状态源，规则判定本身不依赖 WPF，可单测。
	bool IParamState.IsOn(ParamDefinition d)
	{
		return IsEffectivelyOn(d);
	}

	string IParamState.EffectiveValue(ParamDefinition d)
	{
		return EffectiveValue(d);
	}

	ParamDefinition? IParamState.ByFlag(string flag)
	{
		return _paramDefs.FirstOrDefault((ParamDefinition x) => x.Flag == flag);
	}

	/// <summary>参数是否处于"生效"状态：bool 已勾选；值参数已勾选且值非空。</summary>
	private bool IsEffectivelyOn(ParamDefinition d)
	{
		if (d.Type == ParamType.Bool)
		{
			return _pbw.TryGetValue(d.Flag, out System.Windows.Controls.CheckBox cb) && cb.IsChecked == true;
		}
		if (_pw.TryGetValue(d.Flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) p) && p.Item1.IsChecked == true)
		{
			string v = ((p.Item2 is System.Windows.Controls.ComboBox c) ? c.Text.Trim() : ((System.Windows.Controls.TextBox)p.Item2).Text.Trim());
			return v.Length > 0;
		}
		return false;
	}

	/// <summary>用于 ==/!= 比较的有效值：未生效时回退 offValue（如 spec-type 未勾选视为 "none"），否则默认值。</summary>
	private string EffectiveValue(ParamDefinition d)
	{
		if (d.Type == ParamType.Bool)
		{
			return (_pbw.TryGetValue(d.Flag, out System.Windows.Controls.CheckBox cb) && cb.IsChecked == true) ? "true" : "false";
		}
		string text = "";
		bool hasCtl = _pw.TryGetValue(d.Flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) p);
		if (hasCtl)
		{
			text = ((p.Item2 is System.Windows.Controls.ComboBox c) ? c.Text.Trim() : ((System.Windows.Controls.TextBox)p.Item2).Text.Trim());
		}
		bool on = hasCtl && p.Item1.IsChecked == true && text.Length > 0;
		if (on)
		{
			return text;
		}
		if (!string.IsNullOrEmpty(d.OffValue))
		{
			return d.OffValue;
		}
		return d.DefaultValue ?? "";
	}

	/// <summary>
	/// 推测解码是否激活：spec-type 已勾选且有效值 != none（none 为其 offValue）。
	/// --model-draft 的发射以此为准，避免"填了草稿模型路径但推测已关闭"时 llama-server 自行启用推测。
	/// </summary>
	private bool IsSpecDecodingActive()
	{
		ParamDefinition? d = RoleDef("spec_type");
		if (d == null || !IsEffectivelyOn(d))
		{
			return false;
		}
		return !string.Equals(EffectiveValue(d), "none", StringComparison.OrdinalIgnoreCase);
	}

	private bool RuleMet(ParamRule r)
	{
		return ParamRules.RuleMet(r, this);
	}

	/// <summary>按 role 查找参数定义（启动器内部逻辑的绑定入口）。</summary>
	private ParamDefinition? RoleDef(string role)
	{
		return _paramDefs.FirstOrDefault((ParamDefinition d) => d.Role == role);
	}

	private bool RoleText(string role, out string value)
	{
		value = "";
		ParamDefinition? d = RoleDef(role);
		return d != null && TryGetParamValue(d.Flag, out value);
	}

	private bool RoleBool(string role)
	{
		ParamDefinition? d = RoleDef(role);
		return d != null && _pbw.TryGetValue(d.Flag, out System.Windows.Controls.CheckBox cb) && cb.IsChecked == true;
	}

	/// <summary>
	/// UI 层依赖评估：前置条件不满足 → 控件灰显并在悬浮提示标注原因。
	/// 在 RefreshCmd 中调用（任何勾选/输入变化都会触发），收敛无递归。
	/// </summary>
	private void EvaluateDepUI()
	{
		if (_inDepEval || _paramDefs == null)
		{
			return;
		}
		_inDepEval = true;
		try
		{
			// 联动：本参数生效 → 自动勾选目标（bool 勾选 / 值参数勾启用框）
			foreach (ParamDefinition dImp in _paramDefs)
			{
				if (dImp.Hidden || dImp.Implies == null || dImp.Implies.Count == 0 || !IsEffectivelyOn(dImp))
				{
					continue;
				}
				foreach (string t in dImp.Implies)
				{
					if (_pbw.TryGetValue(t, out System.Windows.Controls.CheckBox tcb) && tcb.IsChecked != true)
					{
						tcb.IsChecked = true;
					}
					if (_pw.TryGetValue(t, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) tp) && tp.Item1.IsChecked != true)
					{
						tp.Item1.IsChecked = true;
					}
				}
			}
			// 多轮收敛：A 依赖 B、B 又依赖 C 时，一轮可能只清掉一层。
			for (int pass = 0; pass < 4; pass++)
			{
				bool changed = false;
				foreach (ParamDefinition d in _paramDefs)
				{
					if (d.Hidden || d.Requires == null || d.Requires.Count == 0)
					{
						continue;
					}
					bool ok = d.Requires.All(RuleMet);
					if (_pbw.TryGetValue(d.Flag, out System.Windows.Controls.CheckBox bcb))
					{
						if (!ok && bcb.IsChecked == true)
						{
							// 前置未满足时后置参数必须失效：清掉勾选，避免“灰显但仍被注入命令行”。
							bcb.IsChecked = false;
							changed = true;
						}
						bcb.IsEnabled = ok;
					}
					if (_pw.TryGetValue(d.Flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) pair))
					{
						if (!ok && pair.Item1.IsChecked == true)
						{
							pair.Item1.IsChecked = false;
							changed = true;
						}
						pair.Item1.IsEnabled = ok;
						pair.Item2.IsEnabled = ok;
					}
					// 提示统一挂在行宿主(bool=CheckBox / 值行=DockPanel), 未满足时把原因追加进去;
					// 基础文案经 RowTipText 与初建同源, 覆盖写不再抹掉旗标前缀
					if (_rowTipHost.TryGetValue(d.Flag, out System.Windows.DependencyObject host))
					{
						AttachRowTip(host, ok ? RowTipText(d) : RowTipText(d) + "\n⚠ 前置未满足: " + string.Join(" 且 ", d.Requires.Select((ParamRule r) => r.Describe())));
					}
				}
				if (!changed)
				{
					break;
				}
			}
		}
		catch
		{
		}
		finally
		{
			_inDepEval = false;
		}
	}

	/// <summary>启动时输出软性提示：废弃参数在用、suggests 依赖缺失。仅日志，不阻断。</summary>
	private void LogParamHints()
	{
		try
		{
			HashSet<string> on = new HashSet<string>();
			foreach (ParamDefinition d in _paramDefs)
			{
				if (!d.Hidden && d.Flag != "model" && d.Flag != "model-draft" && IsEffectivelyOn(d))
				{
					on.Add(d.Flag);
				}
			}
			foreach (ParamDefinition d in _paramDefs)
			{
				if (!on.Contains(d.Flag))
				{
					continue;
				}
				if (d.Deprecated)
				{
					Log("[参数] ⚠ --" + d.Flag + " 已废弃，建议从参数面板取消勾选");
				}
				if (d.Suggests is { Count: > 0 } && !d.Suggests.Any((string s) => on.Contains(s)))
				{
					Log("[参数] 提示: --" + d.Flag + " 通常配合 " + string.Join(" / ", d.Suggests.Select((string s) => "--" + s)) + " 使用");
				}
			}
		}
		catch
		{
		}
	}

	/// <summary>单参数依赖/互斥/校验检查。返回 null=通过，否则返回剔除原因。</summary>
	private string? CheckParam(ParamDefinition d, HashSet<string> on)
	{
		return ParamRules.CheckParam(d, on, this);
	}

	private void SetupTray()
	{
		string text = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app.ico");
		Icon icon;
		try
		{
			icon = (File.Exists(text) ? new Icon(text) : SystemIcons.Application);
		}
		catch (Exception value)
		{
			AppLog.WriteError($"托盘图标加载失败: {value}");
			icon = SystemIcons.Application;
		}
		_trayIcon = new NotifyIcon
		{
			Icon = icon,
			Text = "Llama 启动器",
			Visible = true
		};
		_trayIcon.DoubleClick += delegate
		{
			ShowFromTray();
		};
		ContextMenuStrip contextMenuStrip = new ContextMenuStrip();
		contextMenuStrip.Items.Add("显示窗口", null, delegate
		{
			ShowFromTray();
		});
		// 轻量化模式复选(对齐 Linux 侧 tray.py "轻量化模式(后台低频保活)")
		System.Windows.Forms.ToolStripMenuItem lightItem = new System.Windows.Forms.ToolStripMenuItem("轻量化模式(后台低频保活)");
		lightItem.Checked = _lightOn;
		lightItem.Click += delegate
		{
			bool on = !_lightOn;
			_lightOn = on;
			lightItem.Checked = on;
			_perfPulse = true;
			Log("[轻量化] " + (on ? "开: 重采样降至 30s(全空闲 60s 零采样), 熔断保持 3s 探针" : "关: 恢复正常采样节奏"));
		};
		_trayLightItem = lightItem;
		contextMenuStrip.Items.Add(lightItem);
		contextMenuStrip.Items.Add("退出程序", null, delegate
		{
			QuitApp();
		});
		_trayIcon.ContextMenuStrip = contextMenuStrip;
	}

	private void ShowFromTray()
	{
		ExitTrayLightMode();
		Show();
		base.WindowState = WindowState.Normal;
		Activate();
	}

	/// <summary>进入托盘轻量模式: _trayMode + 自动开轻量化(_lightOn, 对齐 Linux 侧关窗自动置位),
	/// 一次性 GC 清理 + 提示条隐藏; 采样走 30s/60s 低频档。</summary>
	private void EnterTrayLightMode()
	{
		if (_trayMode)
		{
			return;
		}
		_trayMode = true;
		_lightOn = true;
		SyncTrayLightItem();
		// 进轻量档前把熔断配置缓存拉齐(UI 线程直读), 3s 探针第一拍就能正确门控
		SyncBreakerProbeCache();
		try
		{
			// 软件渲染 + 长时间运行积累的托管对象, 隐藏后无 UI 压力, 一次性回收
			GC.Collect(2, GCCollectionMode.Forced, blocking: true);
			GC.WaitForPendingFinalizers();
			GC.Collect(2, GCCollectionMode.Forced, blocking: true);
		}
		catch
		{
		}
	}

	private void ExitTrayLightMode()
	{
		if (!_trayMode)
		{
			return;
		}
		_trayMode = false;
		// 恢复窗口 = 有人在看了: 关轻量化并打断长休眠立刻补拍(Linux 侧 _watched 的等价物)
		_lightOn = false;
		SyncTrayLightItem();
		_perfPulse = true;
		// 立即用最近一拍全量刷新(轻量模式期间跳过了视觉重建)
		if (_lastPerfDict != null)
		{
			OnPerf(_lastPerfDict, _lastPerfGpus ?? new List<GpuDevInfo>());
		}
	}

	/// <summary>托盘菜单"轻量化模式"勾与真实开关同步(Linux 侧 tray._sync_lightweight 同理)。</summary>
	private void SyncTrayLightItem()
	{
		System.Windows.Forms.ToolStripMenuItem? item = _trayLightItem;
		if (item != null)
		{
			item.Checked = _lightOn;
		}
	}

	private void UpdateTray()
	{
		if (_trayIcon != null)
		{
			string text = (IsAlive(_llamaProc) ? "运行中" : "已停止");
			// 桌面壳方式的存活：面板拉起的壳进程或 3090 端口有监听（托盘不跑按名扫描，够判常见情形）
			bool shellUp = (_dshShellProc != null && IsAlive(_dshShellProc)) || ProcessHelper.FindProcessByPort(3090).HasValue;
			string text2 = ((HasDsh() || shellUp) ? "运行中" : "已停止");
			_trayIcon.Text = "Llama:" + text + " | DSH:" + text2;
		}
	}

	private void OnVisibilityChanged(object? s, DependencyPropertyChangedEventArgs e)
	{
		if (base.IsVisible)
		{
			_gpuMonitor.TempEnabled = true;
			_gpuMonitor.StartGpuTempLoop();
		}
		else
		{
			_gpuMonitor.TempEnabled = false;
			_gpuMonitor.StopGpuTempLoop();
		}
	}

	private void QuitApp()
	{
		bool flag = IsAlive(_llamaProc);
		// 桌面壳在跑也算"有服务在运行"：ExitCore→StopDsh 已含壳的收尾
		bool flag2 = HasDsh() || ShellUp();
		bool flag3 = true;
		if (flag | flag2)
		{
			string text = "检测到以下服务正在运行：\n\n";
			if (flag)
			{
				text += "  • Llama Server\n";
			}
			if (HasDsh())
			{
				text += "  • DSH Web\n";
			}
			if (ShellUp())
			{
				text += "  • DSH 桌面壳\n";
			}
			text += "\n请选择操作：\n\n  是(Y) — 停止所有服务并退出\n  否(N) — 不停止服务直接退出\n  取消 — 返回程序";
			MessageBoxResult messageBoxResult = System.Windows.MessageBox.Show(text, "确认退出", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
			if (messageBoxResult == MessageBoxResult.Cancel)
			{
				return;
			}
			flag3 = messageBoxResult == MessageBoxResult.Yes;
		}
		_exiting = true;
		ExitCore(flag3);
		System.Windows.Application.Current.Shutdown();
	}

	/// <summary>退出收尾：托盘「退出程序」与窗口关闭共用同一份逻辑。
	/// Stop 里的杀树是 fire-and-forget，而 Shutdown 不等后台线程池——托盘这条路径此前先删状态文件
	/// 再退出，结果是孤儿 llama-server/DSH 常驻（显存不释放），下次启动既接管不到（状态文件已删）
	/// 又停不下来，只能报「端口已被占用」。</summary>
	private void ExitCore(bool stopServices)
	{
		if (stopServices)
		{
			int? llamaPid = _llamaProc?.Id;
			int? dshPid = _dshTracker?.Pid ?? _dshProc?.Id;
			StopLlama();
			StopDsh();
			try
			{
				if (llamaPid.HasValue)
				{
					ProcessHelper.KillProcessTree(llamaPid.Value);
				}
			}
			catch (Exception ex)
			{
				LogError(ex, "退出时补杀 llama 进程树失败");
			}
			try
			{
				if (dshPid.HasValue)
				{
					ProcessHelper.KillProcessTree(dshPid.Value);
				}
			}
			catch (Exception ex)
			{
				LogError(ex, "退出时补杀 DSH 进程树失败");
			}
			ClearStateFile();
		}
		else
		{
			SaveState();
		}
		SaveWindowSize();
		try
		{
			_envChainCts?.Cancel();
		}
		catch (Exception ex)
		{
			LogError(ex, "取消环境自动化链失败");
		}
		StopPerf();
		FlushRunLog();
		try
		{
			_agentApi?.Stop();
		}
		catch (Exception ex)
		{
			LogError(ex, "停止 Agent 接口失败");
		}
		_trayIcon?.Dispose();
		_trayIcon = null; // 重入的托盘分支会对已 Dispose 的 NotifyIcon 调方法
	}

	private void BrowseModel_Click(object s, RoutedEventArgs e)
	{
		Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
		{
			Filter = "模型文件|*.gguf;*.safetensors|GGUF|*.gguf"
		};
		if (openFileDialog.ShowDialog() == true)
		{
			InputModelPath.Text = openFileDialog.FileName;
		}
	}

	private void BrowseModelDir_Click(object s, RoutedEventArgs e)
	{
		string? dir = PickFolder("选择模型目录：分片 GGUF 自动取第一片，safetensors 需先转 GGUF", InputModelPath.Text);
		if (dir != null)
		{
			InputModelPath.Text = dir;
		}
	}

	/// <summary>
	/// 用 WPF 原生目录选择器（.NET 8 自带 Microsoft.Win32.OpenFolderDialog），
	/// 取代 WinForms 的 FolderBrowserDialog——后者是 Win95 风格弹窗，且会引入 WinForms 依赖。
	/// 返回 null 表示用户取消。
	/// </summary>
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

	private void BrowseMtp_Click(object s, RoutedEventArgs e)
	{
		Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
		{
			Filter = "GGUF|*.gguf"
		};
		if (openFileDialog.ShowDialog() == true)
		{
			InputMtpPath.Text = openFileDialog.FileName;
		}
	}

	private void BrowseMmproj_Click(object s, RoutedEventArgs e)
	{
		Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
		{
			Filter = "GGUF|*.gguf"
		};
		if (openFileDialog.ShowDialog() == true)
		{
			InputMmprojPath.Text = openFileDialog.FileName;
		}
	}

	private void BrowseLlama_Click(object s, RoutedEventArgs e)
	{
		string? dir = PickFolder("选择 llama.cpp 程序目录（含 llama-server.exe）", InputLlamaDir.Text);
		if (dir != null)
		{
			InputLlamaDir.Text = dir;
		}
	}

	private void BrowseDsh_Click(object s, RoutedEventArgs e)
	{
		string? dir = PickFolder("选择 DeepSeek Harness 目录（含 apps/cli）", InputDshDir.Text);
		if (dir != null)
		{
			InputDshDir.Text = dir;
		}
	}

	private void SearchLlama_Click(object s, RoutedEventArgs e)
	{
		System.Windows.Controls.Button b = (System.Windows.Controls.Button)s;
		b.IsEnabled = false;
		b.Content = "⏳ 检索中...";
		string eng = ActiveEngineKind(); // 按激活变体引擎检索（llama-server/arcint 族）; UI 线程读取后传后台
		Task.Run(delegate
		{
			string r = FileSearcher.FindLlamaServer(delegate(string m)
			{
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
				{
					Log(m);
				}, Array.Empty<object>());
			}, 60, eng);
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
			{
				b.IsEnabled = true;
				b.Content = "\ud83d\udd0d 自动检索";
				if (r != null)
				{
					InputLlamaDir.Text = r;
					Log("Found:" + r);
				}
				else
				{
					Log("Not found");
				}
			}, Array.Empty<object>());
		});
	}

	private void SearchDsh_Click(object s, RoutedEventArgs e)
	{
		System.Windows.Controls.Button b = (System.Windows.Controls.Button)s;
		b.IsEnabled = false;
		b.Content = "⏳ 检索中...";
		Task.Run(delegate
		{
			string r = FileSearcher.FindDshProject(delegate(string m)
			{
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
				{
					Log(m);
				}, Array.Empty<object>());
			});
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
			{
				b.IsEnabled = true;
				b.Content = "\ud83d\udd0d 自动检索";
				if (r != null)
				{
					InputDshDir.Text = r;
					Log("Found:" + r);
				}
				else
				{
					Log("Not found");
				}
			}, Array.Empty<object>());
		});
	}

	// ==================== 更新：llama.cpp / deepseek-harness ====================

	// ══════════ llama.cpp 变体管理(标准/PrismML 等分支并存切换) ══════════
	private void LoadLlamaVariants(Models.ProfileConfig c)
	{
		_variantGuard = true;
		try
		{
			// 12-04 清理: 更新器中间目录(_llama_update/_quarantine)与外部工具托管目录(.lmstudio 等)
			// 曾被扫描登记成变体——下拉堆满"各个版本"且可被错误覆盖更新。加载时一律剔除(配置也会随存盘收缩)。
			int beforeVars = (c.LlamaVariants ?? new List<Models.LlamaVariant>()).Count;
			int beforeHits = (_llamaScanHits ?? new List<Models.LlamaScanRecord>()).Count;
			_llamaVariants = (c.LlamaVariants ?? new List<Models.LlamaVariant>())
				.Where(v => !Services.LlamaScanService.IsInternalOrForeignDir(Toolchain.NormalizeDir(v.Dir)))
				.ToList();
			_llamaScanHits = (_llamaScanHits ?? new List<Models.LlamaScanRecord>())
				.Where(h => !Services.LlamaScanService.IsInternalOrForeignDir(Toolchain.NormalizeDir(h.Dir)))
				.ToList();
			if (_llamaVariants.Count != beforeVars || _llamaScanHits.Count != beforeHits)
			{
				Log($"[变体] 清理了 {beforeVars - _llamaVariants.Count} 个变体 / {beforeHits - _llamaScanHits.Count} 条扫描登记（更新器中间目录与外部工具托管目录不再作为安装候选）");
			}
			if (_llamaVariants.Count == 0)
			{
				// 旧配置迁移: 现有目录注册为标准变体
				_llamaVariants.Add(new Models.LlamaVariant { Name = "标准 llama.cpp", Repo = "ggml-org/llama.cpp", Dir = c.LlamaDir ?? "" });
			}
			// 全局扫描结果合并(LlamaDSH_Launcher_config.json 顶层 LlamaScanHits): 扫描登记的安装
			// 属于整台机器而非某个方案——本方案缺哪条就补哪条, 切换方案不再需要重新扫描。
			// 目录已在变体表里(方案自带/上一方案同名)跳过; 名称被占时追加序号(同算法同序, 各方案一致)。
			foreach (Models.LlamaScanRecord h in _llamaScanHits)
			{
				if (string.IsNullOrWhiteSpace(h.Dir))
				{
					continue;
				}
				string nd = Toolchain.NormalizeDir(h.Dir);
				if (_llamaVariants.Any(v => Toolchain.NormalizeDir(v.Dir) == nd))
				{
					continue;
				}
				var taken = _llamaVariants.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
				string name = h.Name;
				int k = 2;
				while (taken.Contains(name))
				{
					name = $"{h.Name} ({k++})";
				}
				_llamaVariants.Add(new Models.LlamaVariant { Name = name, Repo = h.Repo, Dir = h.Dir, Build = h.Build, Engine = h.Engine });
				Log($"[变体] 从全局扫描结果合并本方案缺失的安装: {name} → {h.Dir}");
			}
			_activeVariant = string.IsNullOrEmpty(c.ActiveLlamaVariant) ? _llamaVariants[0].Name : c.ActiveLlamaVariant;
			if (_llamaVariants.All(v => v.Name != _activeVariant))
			{
				_activeVariant = _llamaVariants[0].Name;
			}
			var cur = _llamaVariants.FirstOrDefault(v => v.Name == _activeVariant);
			if (cur != null && !string.IsNullOrWhiteSpace(cur.Dir) && Toolchain.NormalizeDir(cur.Dir) != Toolchain.NormalizeDir(InputLlamaDir.Text))
			{
				InputLlamaDir.Text = cur.Dir;
			}
			RefreshLlamaVariantCombo();
		}
		finally
		{
			_variantGuard = false;
		}
	}

	private void RefreshLlamaVariantCombo()
	{
		_variantGuard = true;
		try
		{
			ComboLlamaVariant.Items.Clear();
			foreach (var v in _llamaVariants)
			{
				// 展示后缀: 引擎标记（arcint 一眼可辨, 命名表与状态行/管理窗共用）
				// / 未安装 / 已装带 build 号（Build 是展示缓存, 真实判定以 --version 现跑为准）
				string engineTag = v.EngineKind != "llama"
					? "〔" + Models.LlamaVariant.EngineDisplayName(v.EngineKind) + "〕"
					: "";
				string suffix = string.IsNullOrEmpty(v.Dir)
					? "（未安装）"
					: (v.Build is int b && b > 0 ? $"（b{b}）" : "");
				ComboLlamaVariant.Items.Add(v.Name + engineTag + suffix);
			}
			int i = _llamaVariants.FindIndex(v => v.Name == _activeVariant);
			ComboLlamaVariant.SelectedIndex = i >= 0 ? i : 0;
		}
		finally
		{
			_variantGuard = false;
		}
		RefreshEngineChrome();
	}

	/// <summary>回填变体的 build 号（下拉显示「（bNNNNN）」）。仅展示缓存；检查更新等真实判定
	/// 仍以 llama-server --version 现跑为准。变体名不存在/值没变时不动。</summary>
	private void SetVariantBuild(string variantName, int? build)
	{
		var v = _llamaVariants.FirstOrDefault(x => x.Name == variantName);
		if (v == null || v.Build == build)
		{
			return;
		}
		_variantGuard = true;
		try
		{
			v.Build = build;
		}
		finally
		{
			_variantGuard = false;
		}
		RefreshLlamaVariantCombo();
	}

	// ==================== 全局扫描结果维护(LlamaDSH_Launcher_config.json 顶层 LlamaScanHits) ====================

	/// <summary>按目录更新/追加一条全局扫描结果（目录为键，重复登记只刷新元数据；
	/// engine = 引擎归类 llama/arcint，2026-11-30 起随记录落盘）。</summary>
	private void LlamaScanHitsAdd(string name, string dir, string repo, int? build, bool gitCheckout, string engine = "llama")
	{
		string nd = Toolchain.NormalizeDir(dir);
		if (nd.Length == 0)
		{
			return;
		}
		Models.LlamaScanRecord? ex = _llamaScanHits.FirstOrDefault((Models.LlamaScanRecord r) => Toolchain.NormalizeDir(r.Dir) == nd);
		if (ex != null)
		{
			ex.Name = name;
			ex.Repo = repo;
			ex.Build = build;
			ex.GitCheckout = gitCheckout;
			ex.Engine = engine;
			return;
		}
		_llamaScanHits.Add(new Models.LlamaScanRecord { Name = name, Dir = nd, Repo = repo, Build = build, GitCheckout = gitCheckout, Engine = engine });
	}

	/// <summary>按目录移除全局扫描结果（移除变体 = 全局反注册，否则下个方案加载又合并回来）。</summary>
	private void LlamaScanHitsRemoveByDir(string dir)
	{
		string nd = Toolchain.NormalizeDir(dir);
		if (nd.Length == 0)
		{
			return;
		}
		_llamaScanHits.RemoveAll((Models.LlamaScanRecord r) => Toolchain.NormalizeDir(r.Dir) == nd);
	}

	private string CurrentLlamaRepo()
	{
		return _llamaVariants.FirstOrDefault(v => v.Name == _activeVariant)?.Repo ?? "ggml-org/llama.cpp";
	}

	/// <summary>当前激活变体的引擎类型（"llama"/"arcint"）。控制参数 schema、BuildCmd 分支与
	/// 更新/扫描链路是否适用。</summary>
	private string ActiveEngineKind()
	{
		return _llamaVariants.FirstOrDefault(v => v.Name == _activeVariant)?.EngineKind ?? "llama";
	}

	// 状态行配色（收口前散落在各写入点，同一组 RGB 重复十几次）
	private static readonly System.Windows.Media.Color StatusOrange = System.Windows.Media.Color.FromRgb(240, 136, 62);
	private static readonly System.Windows.Media.Color StatusGreen = System.Windows.Media.Color.FromRgb(63, 185, 80);
	private static readonly System.Windows.Media.Color StatusGray = System.Windows.Media.Color.FromRgb(166, 179, 194);
	private static readonly System.Windows.Media.Color StatusRed = System.Windows.Media.Color.FromRgb(218, 54, 51);

	/// <summary>Llama 状态行唯一写入口：非 llama 引擎自动追加「 · arcint」后缀——arcint
	/// 跑着时主窗状态必须与 llama 一眼可分（以前 11 处写入口径全写 llama，状态具象不出引擎）。
	/// 仅 UI 线程。</summary>
	private void SetLlamaStatus(string core, System.Windows.Media.Color color)
	{
		string kind = ActiveEngineKind();
		LblLlamaStatus.Text = core + (kind != "llama" ? " · " + kind : "");
		LblLlamaStatus.Foreground = new SolidColorBrush(color);
	}

	/// <summary>引擎化界面外壳（变体下拉刷新/切换后调用）：三个标签前缀、引擎提示行、
	/// 启动/停止/重启按钮文字、非 llama 引擎禁用 llama 预编译后端下拉、趋势来源徽标。
	/// 全部读 ActiveEngineKind/EngineDisplayName——与启动、更新链行为同源。</summary>
	private void RefreshEngineChrome()
	{
		if (LblEngineHint == null || BtnLlamaStart == null)
		{
			return; // 初始化早期尚未建好
		}
		Models.LlamaVariant? v = _llamaVariants.FirstOrDefault(x => x.Name == _activeVariant);
		string kind = v?.EngineKind ?? "llama";
		string label = kind == "llama" ? "Llama" : kind; // 「arcint 程序目录:」等
		LblLlamaDirLabel.Content = label + " 程序目录:";
		LblLlamaVariantLabel.Content = label + " 版本:";
		LblLlamaBackendLabel.Content = label + " 后端:";
		LblEngineHint.Text = kind switch
		{
			"arcint" => "引擎: arcint（Intel Arc, libllama）—— 直接吃 GGUF；二进制常需 WSL2 启动模板；无 release 更新链",
			_ => "引擎: llama.cpp（llama-server）—— 检查更新按变体仓库与后端下载预编译包",
		};
		string btn = kind == "llama" ? "Llama" : kind;
		BtnLlamaStart.Content = "▶ 启动 " + btn;
		BtnLlamaStop.Content = "⏹ 停止 " + btn;
		BtnLlamaRestart.Content = "⟳ 重启 " + btn;
		ComboLlamaBackend.IsEnabled = kind == "llama"; // arcint 没有 llama 预编译包可言
		RefreshBackendHint();
		if (LblTrendSource != null)
		{
			LblTrendSource.Text = kind;
		}
	}

	/// <summary>arcint-serve 命令组装（Engine=arcint 分支）：arcint 基于 libllama，模型走 -m 旗标，
	/// 旗标面板复用 llama schema；启动模板（LaunchTemplate）由 StartLlama 落地时展开——
	/// BuildCmd 保持「exe + args」纯列表。</summary>
	private List<string> BuildArcintCmd(bool includeCustomArgs)
	{
		string kind = ActiveEngineKind();
		string dir = EffectiveLlamaDir();
		string? serveExe = UpdateService.FindEngineServeExe(dir, kind);
		if (serveExe == null)
		{
			throw new FileNotFoundException(kind + " serve binary not found: " + dir);
		}
		var list = new List<string> { serveExe };
		string artifact = ResolveModelPath(throwOnError: true) ?? "";
		if (artifact.Length > 0)
		{
			list.AddRange(new[] { "-m", artifact });
		}
		ParamBuildResult paramBuild = ParamRules.Build(_paramDefs, this);
		_lastParamBuild = paramBuild;
		list.AddRange(paramBuild.Args);
		_lastViolations = paramBuild.Violations;
		if (includeCustomArgs && _customArgs.Count > 0)
		{
			list.AddRange(_customArgs);
		}
		return list;
	}

	/// <summary>启动模板展开：模板为空 = 原生直启（list[0]=exe）；有模板则 {exe}/{args} 替换后
	/// 按空格分词返回新 argv（模板首元素作为 FileName）。{args} 引号包裹整体防旗标值被拆。</summary>
	private List<string> ExpandLaunchTemplate(List<string> argv)
	{
		Models.LlamaVariant? v = _llamaVariants.FirstOrDefault(x => x.Name == _activeVariant);
		string template = v?.LaunchTemplate?.Trim() ?? "";
		if (template.Length == 0)
		{
			return argv;
		}
		// {exe}/{args} 都预加引号后内插——exe 路径含空格时模板不会被 tokenizer 断词
		// (约定: 模板里占位符本身不再包引号)
		string args = string.Join(" ", argv.Skip(1).Select(a => "\"" + a + "\""));
		string expanded = template.Replace("{exe}", "\"" + argv[0] + "\"").Replace("{args}", args);
		var parts = new List<string>();
		foreach (Match m in Regex.Matches(expanded, "\"([^\"]*)\"|(\\S+)"))
		{
			parts.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
		}
		return parts;
	}

	/// <summary>检查更新的期望 tag 前缀（2026-11-29 prism 事故层1）：变体显式记录了 TagPrefix
	/// 就用它；未记录且仓库非官方 = 任意 fork 前缀但排除官方形态（"?"，PrefixOk 特判）；官方仓库
	/// = 官方形态（""）。</summary>
	private static string ExpectedPrefixFor(Models.LlamaVariant? variant, string repo)
	{
		if (variant != null && variant.TagPrefix != null)
		{
			return variant.TagPrefix;
		}
		bool upstream = string.IsNullOrWhiteSpace(repo) || repo.Trim().Equals("ggml-org/llama.cpp", StringComparison.OrdinalIgnoreCase);
		return upstream ? "" : "?";
	}

	/// <summary>装后/核对时回写变体的血缘元数据（TagPrefix + Commit），触发方负责随后落盘。
	/// prefix 未给时从目录名/资产名推导（llama-prism-b12232-… → "prism-"）；推导不出保持原值。</summary>
	private void BackfillVariantLineage(string variantName, string dir, string? prefix = null)
	{
		try
		{
			Models.LlamaVariant? v = _llamaVariants.FirstOrDefault(x => x.Name == variantName);
			if (v == null)
			{
				return;
			}
			var ver = UpdateService.GetLocalLlamaVersion(dir);
			if (ver != null)
			{
				v.Build = ver.Value.build;
				if (!string.IsNullOrEmpty(ver.Value.commit))
				{
					v.Commit = ver.Value.commit;
				}
			}
			if (!string.IsNullOrEmpty(prefix))
			{
				v.TagPrefix = prefix;
			}
			else if (string.IsNullOrEmpty(v.TagPrefix))
			{
				// 从目录名推导: llama-<prefix>bNNNN… / <prefix>llama-bNNNN…
				Match dm = Regex.Match(Path.GetFileName(dir.TrimEnd('\\', '/')), @"(?:^llama-|^)([A-Za-z][A-Za-z0-9._-]*?)-?b\d{3,}", RegexOptions.IgnoreCase);
				if (dm.Success && !string.IsNullOrEmpty(dm.Groups[1].Value) && !dm.Groups[1].Value.Equals("llama", StringComparison.OrdinalIgnoreCase))
				{
					v.TagPrefix = dm.Groups[1].Value.ToLowerInvariant() + "-";
				}
				else if (dir.Contains("ggml-org", StringComparison.OrdinalIgnoreCase) || dir.Contains("llama.cpp-", StringComparison.OrdinalIgnoreCase))
				{
					// 官方解压目录（llama.cpp-ggml-org / llama.cpp-bNNNNN）标记为官方形态
					v.TagPrefix = "";
				}
			}
			// 同步全局扫描层（若有该目录的记录）
			Models.LlamaScanRecord? hit = _llamaScanHits.FirstOrDefault(h => Toolchain.NormalizeDir(h.Dir) == Toolchain.NormalizeDir(dir));
			if (hit != null)
			{
				if (v.Build.HasValue)
				{
					hit.Build = v.Build;
				}
				hit.TagPrefix = v.TagPrefix;
				hit.Commit = v.Commit;
			}
		}
		catch
		{
		}
	}

	private void LlamaVariant_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
	{
		if (_variantGuard)
		{
			return;
		}
		int i = ComboLlamaVariant.SelectedIndex;
		if (i < 0 || i >= _llamaVariants.Count)
		{
			return;
		}
		var v = _llamaVariants[i];
		string prevName = _activeVariant;
		if (IsLlamaRunning())
		{
			ShowNotice("Llama 运行中，先停止再切换变体。", isError: true);
			_variantGuard = true;
			int pi = _llamaVariants.FindIndex(x => x.Name == prevName);
			if (pi >= 0)
			{
				ComboLlamaVariant.SelectedIndex = pi;
			}
			_variantGuard = false;
			return;
		}
		_activeVariant = v.Name;
		if (!string.IsNullOrWhiteSpace(v.Dir))
		{
			InputLlamaDir.Text = v.Dir;
		}
		else
		{
			// 未安装变体不同步目录会让 UI 标注与实际启动目录不一致: 显式清空
			InputLlamaDir.Text = "";
			Log($"[变体] 「{v.Name}」尚未安装，请点“＋ 安装新变体”完成安装后再启动。");
		}
		Log($"[变体] 切换版本: {v.Name}（引擎 {v.EngineKind}，仓库 {v.Repo}）");
		RefreshEngineChrome(); // 标签前缀/按钮文字/引擎提示/后端下拉可用性随引擎走
	}

	private void InputLlamaDir_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
	{
		if (_variantGuard)
		{
			return;
		}
		var v = _llamaVariants.FirstOrDefault(x => x.Name == _activeVariant);
		if (v != null)
		{
			v.Dir = InputLlamaDir.Text;
		}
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

	// ══════════ llama.cpp 变体管理结束 ══════════

	private void CheckLlamaUpdate_Click(object s, RoutedEventArgs e)
	{
		// arcint 引擎闸门在 CheckLlamaUpdateAsync 顶部（启动后台自动检查已移除, 仅按钮入口）。
		_ = CheckLlamaUpdateAsync();
	}

	private void CheckDshUpdate_Click(object s, RoutedEventArgs e)
	{
		_ = CheckDshUpdateAsync();
	}

	private string EffectiveLlamaDir()
	{
		string dir = Toolchain.NormalizeDir(InputLlamaDir.Text);
		// 不同机器可能装在任意盘符/目录：配置为空或失效时按已知位置快速探测，不写死 D:\llama.cpp。
		string resolved = Toolchain.ResolveLlamaDir(dir) ?? dir;
		// 统一返回“llama-server.exe 所在目录”，兼容 exe 直填和 bin/ 子目录布局；更新时只覆盖该目录。
		string? exe = UpdateService.FindLlamaServerExe(resolved);
		if (exe != null)
		{
			return Path.GetDirectoryName(exe) ?? resolved;
		}
		if (File.Exists(resolved))
		{
			return Path.GetDirectoryName(resolved) ?? resolved;
		}
		return resolved;
	}

	private string EffectiveDshDir()
	{
		string dir = Toolchain.NormalizeDir(InputDshDir.Text);
		// 不同机器安装路径不同：优先用配置，失效时按状态/Running 进程/profile junction/常见位置探测。
		return Toolchain.ResolveDshDir(dir) ?? dir;
	}

	/// <summary>
	/// 启动时校正目录：配置为空/失效时先快速探测（状态文件、运行进程、profile junction、常见位置），
	/// 仍找不到再后台全盘检索；找到后写回输入框。不同电脑安装路径不同也不会卡在写死路径上。
	/// </summary>
	private void EnsureDirsDetected()
	{
		try
		{
			string dsh = Toolchain.NormalizeDir(InputDshDir.Text);
			if (!Toolchain.IsDshDir(dsh))
			{
				string? found = Toolchain.ResolveDshDir(dsh);
				if (found != null && !string.Equals(found, dsh, StringComparison.OrdinalIgnoreCase))
				{
					InputDshDir.Text = found;
					Log("[目录] 自动定位 DSH 安装目录: " + found);
				}
				else
				{
					Log("[目录] 未找到 DSH 安装目录，后台全盘检索中（也可点“🔍 自动检索”）...");
					StartBackgroundDshSearch();
				}
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "自动定位 DSH 目录");
		}
		try
		{
			string llama = Toolchain.NormalizeDir(InputLlamaDir.Text);
			if (!Toolchain.IsLlamaDir(llama))
			{
				string? found = Toolchain.ResolveLlamaDir(llama);
				if (found != null && !string.Equals(found, llama, StringComparison.OrdinalIgnoreCase))
				{
					InputLlamaDir.Text = found;
					Log("[目录] 自动定位 llama.cpp 目录: " + found);
				}
				else
				{
					Log("[目录] 未找到 llama-server.exe，后台全盘检索中（也可点“🔍 自动检索”）...");
					StartBackgroundLlamaSearch();
				}
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "自动定位 llama.cpp 目录");
		}
	}

	private void StartBackgroundDshSearch()
	{
		if (_dirSearchRunning)
		{
			return;
		}
		_dirSearchRunning = true;
		Task.Run(delegate
		{
			string? found = null;
			try
			{
				found = FileSearcher.FindDshProject(delegate (string m)
				{
					Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
				});
			}
			catch (Exception ex)
			{
				Dispatcher.BeginInvoke((Action)delegate { LogError(ex, "后台检索 DSH 目录"); }, Array.Empty<object>());
			}
			Dispatcher.BeginInvoke((Action)delegate
			{
				_dirSearchRunning = false;
				if (found != null && !Toolchain.IsDshDir(InputDshDir.Text))
				{
					InputDshDir.Text = found;
					Log("[目录] 后台检索到 DSH 安装目录: " + found);
				}
			}, Array.Empty<object>());
		});
	}

	private void StartBackgroundLlamaSearch()
	{
		string eng = ActiveEngineKind(); // 后台检索也按激活引擎找 serve exe（UI 线程读取后传后台）
		Task.Run(delegate
		{
			string? found = null;
			try
			{
				found = FileSearcher.FindLlamaServer(delegate (string m)
				{
					Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
				}, 60, eng);
			}
			catch (Exception ex)
			{
				Dispatcher.BeginInvoke((Action)delegate { LogError(ex, "后台检索 llama.cpp 目录"); }, Array.Empty<object>());
			}
			Dispatcher.BeginInvoke((Action)delegate
			{
				if (found != null && !Toolchain.IsLlamaDir(InputLlamaDir.Text))
				{
					InputLlamaDir.Text = found;
					Log("[目录] 后台检索到 llama.cpp 目录: " + found);
				}
			}, Array.Empty<object>());
		});
	}

	private bool IsLlamaRunning()
	{
		if (_llamaProc != null && IsAlive(_llamaProc))
		{
			return true;
		}
		try
		{
			return ProcessHelper.FindProcessByPort(GetLlamaPort()).HasValue;
		}
		catch
		{
			return false;
		}
	}

	private bool IsDshRunning()
	{
		try
		{
			return (_dshProc != null && IsAlive(_dshProc))
				|| ProcessHelper.FindProcessByPort(3080).HasValue
				|| Services.DshMaintenance.NodeHostRunning();
		}
		catch
		{
			return false;
		}
	}

	/// <summary>打开插件管理窗口（停用并锁定/启用、升级、豁免、卸载）。</summary>
	private void OpenPluginManager_Click(object s, RoutedEventArgs e)
	{
		PluginManagerWindow dlg = new PluginManagerWindow(EffectiveDshDir(), DshCompatService.DefaultProfile, IsDshRunning, delegate (string m)
		{
			Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
		});
		dlg.Owner = this;
		dlg.ShowDialog();
	}

	/// <summary>打开 Llama.cpp 管理窗口（变体列表/安装/扫描/检查更新/下载进度）。
	/// 状态以活列表引用传入；窗口内变更经 NotifyLlamaConfigChanged 快照方案并落盘。</summary>
	private void OpenLlamaManager_Click(object s, RoutedEventArgs e)
	{
		LlamaManagerWindow dlg = new LlamaManagerWindow(
			_llamaVariants, _llamaScanHits,
			IsLlamaRunning, () => _activeVariant, TrySetActiveVariantFromManager,
			ResolveBackend, EffectiveLlamaDir,
			NotifyLlamaConfigChanged,
			delegate (string m)
			{
				Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
			});
		dlg.Owner = this;
		dlg.ShowDialog();
		// 窗口内的安装/更新可能改了变体表与 build 缓存: 关闭后再刷一次下拉展示
		RefreshLlamaVariantCombo();
	}

	/// <summary>管理窗口的变更回调: 与既有逐操作落盘语义一致——内存变体表快照回方案再整体落盘, 刷新下拉。</summary>
	private void NotifyLlamaConfigChanged()
	{
		_profiles[_currentProfile] = BuildConfig();
		SaveConfigFile();
		RefreshLlamaVariantCombo();
	}

	/// <summary>管理窗口「设为当前」的落点: 运行中拒绝(与下拉切换同规则), 否则同步目录框并刷新。</summary>
	private bool TrySetActiveVariantFromManager(string name)
	{
		if (IsLlamaRunning() || !_llamaVariants.Any(v => v.Name == name))
		{
			return false;
		}
		_activeVariant = name;
		Models.LlamaVariant? v = _llamaVariants.FirstOrDefault(x => x.Name == name);
		if (v != null && !string.IsNullOrWhiteSpace(v.Dir))
		{
			InputLlamaDir.Text = v.Dir;
		}
		RefreshLlamaVariantCombo();
		return true;
	}

	private void SetLlamaUpdBtn(bool busy, string busyText = "⏳ 处理中...")
	{
		if (BtnCheckLlamaUpdate == null)
		{
			return;
		}
		BtnCheckLlamaUpdate.IsEnabled = !busy;
		BtnCheckLlamaUpdate.Content = busy ? busyText : "🔄 检查更新";
	}

	private void SetDshUpdBtn(bool busy, string busyText = "⏳ 处理中...")
	{
		if (BtnCheckDshUpdate == null)
		{
			return;
		}
		BtnCheckDshUpdate.IsEnabled = !busy;
		BtnCheckDshUpdate.Content = busy ? busyText : "🔄 检查更新";
	}

	/// <summary>目标目录是否位于 git checkout 内（向上最多看 3 层找 .git）。
	/// fork checkout 的 exe 常经 bin→build\bin 命中，预编译包覆盖会把官方二进制写进构建树。</summary>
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

	/// <summary>
	/// llama.cpp 检查/更新（「🔄 检查更新」按钮专用；启动后台自动检查已于 2026-12-01 整体移除）。
	/// </summary>
	private async Task CheckLlamaUpdateAsync()
	{
		try
		{
			// 引擎闸门（按钮与 Agent 链同口径）：arcint 无 llama.cpp release 更新链（口径与管理窗 BtnCheckUpdate 置灰一致）。
			string engineKind = ActiveEngineKind();
			if (engineKind != "llama")
			{
				ShowNotice($"「{_activeVariant}」的引擎是 {engineKind}，不走 llama.cpp release 更新链；工件自行放置后用「🔍 自动检索」或管理窗「扫描本机」识别。", isError: false);
				Log($"[更新] 当前引擎为 {engineKind}，跳过 llama.cpp release 更新链。");
				return;
			}
			if (IsLlamaRunning())
			{
				ShowNotice("Llama 服务正在运行，请先停止再更新。", isError: true);
				return;
			}
			string dir = EffectiveLlamaDir();
			if (UpdateService.FindLlamaServerExe(dir) == null)
			{
				ShowNotice("未找到 llama-server.exe，请先填好 Llama 程序目录。", isError: true);
				return;
			}
			// 12-04 更新目标闸: 更新器中间目录(_llama_update/_quarantine)与外部工具托管目录(.lmstudio 等)
			// 不作为更新目标——启动器只更新自己/用户登记管理的安装
			if (Services.LlamaScanService.IsInternalOrForeignDir(Toolchain.NormalizeDir(dir)))
			{
				ShowNotice("该目录是启动器更新/隔离的内部目录或外部工具托管的安装（如 LM Studio 后端），不作为更新目标。\n请在下拉切回你自己管理的变体（如「标准 llama.cpp」）。", isError: true);
				Log("[更新] 已拒绝: 目标目录为内部/外部托管目录 " + dir);
				return;
			}
			if (_llamaUpdBusy)
			{
				SetLlamaUpdBtn(false);
				return;
			}
			_llamaUpdBusy = true;
			SetLlamaUpdBtn(true, "⏳ 检查中...");
			int? local = await Task.Run(() => UpdateService.GetLocalLlamaBuild(dir));
			string repo = CurrentLlamaRepo();
			// 2026-12-06 回移 Linux 的 strict 后端闸门（2026-12-05 真机事故）：目标目录里已经装了某后端
			// （DetectBackend 探得到 ggml-hip/cuda/vulkan/sycl 的库）时，取包后端就是它且禁止一切跨后端回退；
			// 探不到（CPU 构建/空目录）才回落到方案手选/显卡自动的 ResolveBackend（允许回退）。
			// 事故形态：装了 ROCm 的目录 + 方案后端为空 + AMD 自动后端 vulkan → 「检查更新」按 vulkan 挑包，
			// 一点更新就用 Vulkan 包整目录覆盖 ROCm 安装。检查与更新两处必须同源（本方法一路带到 apply）。
			string detectedBackend = await Task.Run(() => UpdateService.DetectedUpdateBackend(dir));
			bool strictBackend = detectedBackend.Length > 0;
			string backendUpd = strictBackend ? detectedBackend : ResolveBackend();
			// 血缘（2026-11-29 prism 事故层1/4）：按变体记录的 TagPrefix 过滤候选 tag——fork 目录
			// 点更新拿到官方 bNNNNN 就是混装事故的形态。TagPrefix 未记录（旧配置）时按 Repo 推导:
			// 非 ggml-org 仓库按「非官方形态」放行（候选来自该仓库自身, PrefixOk 仍挡官方 tag）
			Models.LlamaVariant? curVar = _llamaVariants.FirstOrDefault(x => x.Name == _activeVariant);
			string expectedPrefix = ExpectedPrefixFor(curVar, repo);
			// 层4½（2026-12-01 另一台机实测放行）：名字声明 fork 家族而登记说官方 = 登记矛盾（旧登记
			// 无血缘字段），直接拒绝——官方包覆盖 fork 目录就是混装事故形态，不提供「是/否」选项
			string? family = LlamaLineage.ForkFamilyPrefixFromName(_activeVariant);
			if (family != null && LlamaLineage.IsOfficialRepo(repo))
			{
				SetLlamaUpdBtn(false);
				_llamaUpdBusy = false;
				ShowNotice("变体「" + _activeVariant + "」名字带 fork 家族前缀「" + family.TrimEnd('-') + "」，登记仓库却是官方——登记矛盾，已拒绝预编译覆盖更新。\n请到「管理引擎版本」移除后重登记选对来源仓库；若它其实想跟官方更新，请改名去掉该前缀。", isError: true);
				Log("[更新] 已拒绝: 变体名声明 fork 家族 " + family.TrimEnd('-') + " 但登记仓库为官方 (" + _activeVariant + ")");
				return;
			}
			// 检查阶段只提示不拦（Linux main.py:1620 同口径）；真正的拒绝在下载前的共用目录闸
			List<string> sharedAtCheck = UpdateService.VariantsSharingDir(_llamaVariants, curVar, dir);
			Log($"[更新] 检查变体「{_activeVariant}」: 目录 {dir}，仓库 {repo}，后端 {backendUpd}（{(strictBackend ? "按目录里已装的" : "按显卡/手选")}）" + (expectedPrefix.Length > 0 ? $"，tag 前缀 {expectedPrefix.TrimEnd('-')}" : "")
				+ (sharedAtCheck.Count > 0 ? "；⚠ 该目录另被变体共用: " + string.Join("、", sharedAtCheck) : ""));
			bool strictMiss = false;
			Services.UpdateService.LlamaReleaseInfo? latest = await Task.Run(delegate
			{
				bool miss;
				Services.UpdateService.LlamaReleaseInfo? r = UpdateService.FetchLatestLlamaRelease(repo, backendUpd, local, expectedPrefix, strictBackend, out miss);
				strictMiss = miss;
				return r;
			});
			SetLlamaUpdBtn(false);
			if (latest == null)
			{
				if (strictMiss)
				{
					// 严格闸门命中：上游有 release，但没有目录里那个后端的包——不是网络问题
					string strictMsg = UpdateService.StrictBackendMissMessage(repo, backendUpd, dir);
					Log("[更新] 变体「" + _activeVariant + "」: " + strictMsg.Replace("\n", " "));
					ShowNotice(strictMsg, isError: true);
					return;
				}
				// 分叉：仓库确实没有 Releases（源码 fork 常态）≠ 网络问题——引导 git 更新而不是当报错吓人
				bool noRel = await Task.Run(() => UpdateService.RepoHasNoReleases(repo));
				if (noRel)
				{
					Log("[更新] 仓库 " + repo + " 没有 GitHub Releases（源码 fork）——预编译检查不适用");
					ShowNotice("仓库 " + repo + " 没有 GitHub Releases（源码 fork）——更新请 git pull 自行重建。");
				}
				else
				{
					ShowNotice("无法获取 llama.cpp 最新版本（网络不通或 GitHub 限流）。", isError: true);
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
				SetVariantBuild(_activeVariant, local.Value);
				BackfillVariantLineage(_activeVariant, dir);
				ShowNotice("llama.cpp 已是最新版本。\n当前: build " + local.Value + "\n上游: " + upstream + mismatch);
				return;
			}
			if (InsideGitCheckout(dir))
			{
				// fork/自建的 git checkout：预编译包覆盖会把官方二进制混进源码/构建树
				//（exe 还常经 bin→build\bin 链接命中，覆盖等于写进构建产物），且本地 build 号
				// 与上游 release 不可比——这不是"有新版"，是检查对象错配。直接阻止并给出正确路径。
				ShowNotice("变体「" + _activeVariant + "」的目录在 git checkout 里，不能用预编译包覆盖——fork 请 git pull 自行重建。\n  " + dir, isError: true);

				Log("[更新] 已阻止: 目标目录在 git checkout 里，不能用预编译包覆盖 (" + dir + ")");
				return;
			}
			string current = local.HasValue ? "build " + local.Value : "未知";
			string latestDesc = string.IsNullOrEmpty(latest.StableVersion)
				? latest.Tag + "（滚动构建, build " + latest.Build + "）"
				: latest.Tag + "（" + latest.StableVersion + " 稳定版, build " + latest.Build + "）";
			string lineageNote = latest.ForkPrefix.Length > 0
				? "\n  来源形态: " + latest.ForkPrefix.TrimEnd('-') + " fork 构建"
				: "";
			string msg = "发现 llama.cpp 新版本:\n\n"
				+ "  当前: " + current + "\n"
				+ "  上游: " + latestDesc + lineageNote + "\n"
				+ "  预编译包: " + latest.AssetName + "\n\n"
				+ "更新到: " + dir + "\n（仅替换程序文件，不碰模型）";
			if (System.Windows.MessageBox.Show(msg, "更新 llama.cpp", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
			{
				Log("[更新] 用户取消 llama.cpp 更新");
				return;
			}
			// 确认框期间服务可能已被启动: 复检, 不带锁覆盖运行中的 exe
			if (IsLlamaRunning())
			{
				SetLlamaUpdBtn(false);
				ShowNotice("Llama 运行中，更新已取消。", isError: true);
				return;
			}
			// 共用目录闸（2026-12-06 回移 Linux main.py:1566-1585/1683-1685）：同一目录被多个变体登记时，
			// 「更新这个变体」实际把其它变体的程序也一并换了。不替用户猜哪个才是要更新的，点名拒绝。
			List<string> sharedWith = UpdateService.VariantsSharingDir(_llamaVariants, curVar, dir);
			if (sharedWith.Count > 0)
			{
				SetLlamaUpdBtn(false);
				string sharedMsg = "变体「" + _activeVariant + "」的目录同时被 " + string.Join("、", sharedWith) + " 登记:\n  " + dir
					+ "\n更新它会一并改掉这些变体的程序。请先在「🗂 管理引擎版本」里移除多余的登记（保留一个），再更新。";
				Log("[更新] 已拒绝: 目录 " + dir + " 被变体 " + string.Join("、", sharedWith) + " 与「" + _activeVariant + "」共用");
				ShowNotice(sharedMsg, isError: true);
				return;
			}
			SetLlamaUpdBtn(true, "⏳ 下载更新中...");
			// 进度写按钮文本(不刷日志), 阶段行(源切换/完成用时)进运行日志
			UpdateService.LlamaUpdateHooks hooks = new UpdateService.LlamaUpdateHooks
			{
				Log = delegate (string m2) { Log("[更新] " + m2); },
				Progress = delegate (long bytes, long? total, double bps, string source)
				{
					string pct = total > 0 ? (bytes * 100.0 / total.Value).ToString("F0") + "%" : (bytes / 1048576.0).ToString("F0") + "MB";
					string txt = "⬇ " + pct + " " + (bytes / 1048576.0).ToString("F0") + "MB · " + (bps / 1048576.0).ToString("F1") + "MB/s · " + source;
					Dispatcher.BeginInvoke((Action)delegate { SetLlamaUpdBtn(true, txt); });
				},
			};
			(bool ok, string m) = await UpdateService.ApplyLlamaUpdateAsync(dir, latest, hooks);
			SetLlamaUpdBtn(false);
			UpdateService.CleanupLauncherTemp();
			Log("[更新] " + m);
			if (ok)
			{
				// 更新落地的 build 号已由 ApplyLlamaUpdateAsync 的装后校验对过, 回填进下拉展示;
				// TagPrefix/Commit 一并回写（下次检查更新的血缘过滤依据）
				SetVariantBuild(_activeVariant, latest.Build);
				BackfillVariantLineage(_activeVariant, dir, latest.ForkPrefix);
				// 2026-12-06 回写实际装上的后端（Linux main.py:1714-1715 v["Backend"]=detect_backend(dir) 同语义）：
				// 变体表登记的后端列以「目录里现在装的是什么」为准，省得下次要靠 --version/重探。
				// 说明: CS 的 LlamaVariant 没有 Linux 那个 Backend 字段，能存后端的只有 EngineBackend
				//（文档语义是 arcint 的厂商后端 nvidia/amd/intel，llama 变体此前恒 null、各消费点按 llama 忽略），
				// 这里借用它留痕；BackendKind 对不认识的值仍归一到 nvidia，所以不影响 arcint 判定。
				if (curVar != null)
				{
					string installedBackend = UpdateService.DetectedUpdateBackend(dir);
					if (installedBackend.Length > 0)
					{
						curVar.EngineBackend = installedBackend;
					}
				}
				ShowNotice(m + "\n\n可点“⟳ 重载参数配置”加载新版本参数。");
			}
			else
			{
				ShowNotice("更新失败:\n" + m, isError: true);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "llama.cpp 更新");
			SetLlamaUpdBtn(false);
		}
		finally
		{
			_llamaUpdBusy = false;
		}
	}

	/// <summary>
	/// deepseek-harness 检查/更新。仅“编译版”模式支持 git 更新；
	/// 落后上游时 git pull --ff-only + 复用既有全量重建（clean + build:lib + build:web）。
	/// </summary>
	private async Task CheckDshUpdateAsync()
	{
		try
		{
			if (ComboDshMode.SelectedIndex != 0)
			{
				ShowNotice("当前为 npx 一键部署模式，无法 git 更新。请切换到“编译版”模式。", isError: true);
				return;
			}
			if (IsDshRunning())
			{
				// 一键路径(曾只弹一行通知条, 用户体感"点了没反应"): 弹窗询问先停 DSH 再继续
				System.Windows.MessageBoxResult mbStop = System.Windows.MessageBox.Show(
					"更新 DSH 需先停止（未提交改动会自动 stash 并恢复）。现在停止并继续？",
					"更新 deepseek-harness", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
				if (mbStop != System.Windows.MessageBoxResult.Yes)
				{
					Log("[更新] 用户取消停止 DSH，更新中止");
					return;
				}
				Log("[更新] 按用户选择停止 DSH 以继续更新 ...");
				try
				{
					StopDsh();
				}
				catch (Exception exStop)
				{
					LogError(exStop, "停止 DSH");
				}
				for (int wait = 0; wait < 16 && IsDshRunning(); wait++)
				{
					await Task.Delay(500); // 杀树是异步的, 最多等 8s
				}
				if (IsDshRunning())
				{
					ShowNotice("DSH 未能停止（进程仍在），请手动停止后再点“检查更新”。", isError: true);
					return;
				}
				Log("[更新] DSH 已停止，继续更新流程");
			}
			string dir = EffectiveDshDir();
			if (string.IsNullOrEmpty(dir))
			{
				ShowNotice("未找到 deepseek-harness 目录，请检索或手动填写。", isError: true);
				return;
			}
			if (!Directory.Exists(Path.Combine(dir, ".git")))
			{
				ShowNotice("DSH 目录不是 git 仓库: " + dir + "\n请先在“DSH 项目目录”填写实际仓库路径。", isError: true);
				return;
			}
			SetDshUpdBtn(true, "⏳ 检查中...");
			Services.UpdateService.DshUpdateInfo? info = null;
			string checkError = "";
			await Task.Run(delegate
			{
				info = UpdateService.CheckDshUpdate(dir, out checkError);
			});
			SetDshUpdBtn(false);
			if (info == null)
			{
				Log("[更新] DSH 上游检查失败: " + checkError);
				ShowNotice("无法检查 DSH 上游：\n" + checkError
					+ "\n\n启动器已自动尝试直连与 gh-proxy 镜像；若仍失败，请检查网络/代理，或先手动 git fetch 验证。", isError: true);
				return;
			}
			if (!string.Equals(info.Mirror, "origin", StringComparison.OrdinalIgnoreCase))
			{
				Log("[更新] 直连 GitHub 失败，已通过镜像获取上游: " + info.Mirror);
			}
			if (info.Ahead > 0)
			{
				ShowNotice("本地领先上游 " + info.Ahead + " 个提交（存在本地改动），为避免冲突不会自动更新。\n请自行处理本地提交后重试。", isError: true);
				return;
			}
			if (info.Behind <= 0)
			{
				Log("[更新] DSH 已是最新: " + info.LocalHead.Substring(0, 7) + "（分支 " + info.Branch + "）");
				ShowNotice("deepseek-harness 已是最新。\n当前: " + info.LocalHead.Substring(0, 7) + " (" + info.Branch + ")");
				return;
			}
			string msg = "发现 deepseek-harness 上游更新（落后 " + info.Behind + " 个提交）:\n\n"
				+ "  当前: " + info.LocalHead.Substring(0, 7) + "\n"
				+ "  上游: " + info.RemoteHead.Substring(0, 7) + " (" + info.Branch + ")\n\n"
				+ "将 git pull 并全量重建（本地补丁自动保留，失败即中止），完成后启动 DSH。\n\n继续？";
			if (System.Windows.MessageBox.Show(msg, "更新 deepseek-harness", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
			{
				Log("[更新] 用户取消 DSH 更新");
				return;
			}
			// 阶段0：拉取前只记录基线——"更新前就已缺失"正是阶段2要修的情形，拦住它反而无法自愈。
			LocalPatchGuard.PatchResult baseline = await Task.Run(delegate
			{
				return LocalPatchGuard.Verify(dir, buildStage: false);
			});
			Log(baseline.Ok
				? "[更新] 阶段0：本地内核补丁基线完整"
				: "[更新] 阶段0：更新前补丁基线未通过（拉取后会重放）:\n" + baseline.Verdict);
			SetDshUpdBtn(true, "⏳ 拉取中...");
			(bool ok, string m) = await Task.Run(() => UpdateService.PullDsh(dir, delegate (string msg) { Log(msg); }));
			if (!ok)
			{
				SetDshUpdBtn(false);
				Log("[更新] DSH git pull 失败: " + m);
				ShowNotice("git pull 失败:\n" + m + "\n\n（可能有本地未提交改动，或上游历史已改写。请手动处理。）", isError: true);
				return;
			}
			SetDshUpdBtn(false);
			string newHead = m;
			// 阶段2：pull 之后工作区已换到新版本（stash/pop 也可能冲突），先把只存在于本机的
			// 两处内核补丁重放回来并断言；不成立就中止——不重建、不启动。
			SetDshUpdBtn(true, "⏳ 校验本地补丁...");
			LocalPatchGuard.PatchResult patched = await Task.Run(delegate
			{
				return LocalPatchGuard.EnsureAfterUpdate(dir);
			});
			if (!patched.Ok)
			{
				SetDshUpdBtn(false);
				Log("[更新] 阶段2 失败：本地内核补丁未能就位:\n" + patched);
				ShowNotice("DSH 已拉取到 " + newHead.Substring(0, 7) + "，但本地内核补丁未能就位，已按失败语义中止更新:\n\n"
					+ patched.ToString()
					+ "\n\n没有重建、也没有启动 DSH（源码已在新版本，产物仍是更新前那套）。\n"
					+ "若刚才的 stash pop 有冲突，改动仍在 stash 里（git stash list / git stash pop 手动处理）。\n"
					+ "修好补丁后可重试更新，或点「🔨 重建 DSH」。", isError: true);
				return;
			}
			SetDshUpdBtn(false);
			Log("[更新] 阶段2：" + patched.Detail);
			Log("[更新] DSH 已拉取到 " + newHead.Substring(0, 7) + "，开始全量重建...");
			StartDshRebuild(dir, newHead, delegate
			{
				UpdateService.CleanupLauncherTemp();
				Log("[更新] DSH 更新完成，临时文件已清理");
			});
		}
		catch (Exception ex)
		{
			LogError(ex, "DSH 更新");
			SetDshUpdBtn(false);
		}
	}

	// ==================== DSH 兼容性检查/修复 ====================

	private void CheckDshCompat_Click(object s, RoutedEventArgs e)
	{
		_ = CheckDshCompatAsync(fromButton: true);
	}

	private void SetDshCompatBtn(bool busy, string busyText = "⏳ 处理中...")
	{
		if (BtnDshCompat == null)
		{
			return;
		}
		BtnDshCompat.IsEnabled = !busy;
		BtnDshCompat.Content = busy ? busyText : "🩺 兼容性检查/修复";
	}

	private void LogCompatReport(DshCompatReport report)
	{
		Log("--- [兼容] 错误 " + report.ErrorCount + " · 警告 " + report.WarningCount + " · 可修复 " + report.RepairableCount + " ---");
		foreach (DshCompatItem item in report.Items)
		{
			if (item.Level == DshCompatLevel.Info)
			{
				continue;
			}
			Log("    " + item);
		}
	}

	private string BuildCompatSummary(DshCompatReport report)
	{
		StringBuilder sb = new StringBuilder();
		sb.AppendLine("DSH " + report.DshVersion + " · profile " + report.Profile);
		sb.AppendLine("错误 " + report.ErrorCount + " · 警告 " + report.WarningCount + " · 可自动修复 " + report.RepairableCount);
		sb.AppendLine();
		int shown = 0;
		foreach (DshCompatItem item in report.Items)
		{
			if (item.Level == DshCompatLevel.Info && !item.Repairable)
			{
				continue;
			}
			if (shown++ >= 28)
			{
				sb.AppendLine("… 其余见启动器日志");
				break;
			}
			sb.AppendLine(item.ToString());
		}
		if (report.LinkIssues.Count > 0)
		{
			int relink = 0;
			foreach (DshLinkIssue l in report.LinkIssues)
			{
				if (l.Action == "relink")
				{
					relink++;
				}
			}
			sb.AppendLine("· 失效链接 " + report.LinkIssues.Count + " 条（可重连 " + relink + " / 可清理 " + (report.LinkIssues.Count - relink) + "）");
		}
		return sb.ToString().TrimEnd();
	}

	/// <summary>手动入口：完整检查 + 一键修复（需先停止 DSH）。</summary>
	private async Task CheckDshCompatAsync(bool fromButton)
	{
		if (_dshCompatRunning)
		{
			return;
		}
		try
		{
			bool dshRunning = IsDshRunning();
			if (dshRunning)
			{
				Log("[兼容] 检测到 DSH 正在运行：本次仅执行只读检查；如需自动修复请先停止 DSH。");
			}
			string dir = EffectiveDshDir();
			string profile = DshCompatService.DefaultProfile;
			_dshCompatRunning = true;
			SetDshCompatBtn(true, "⏳ 检查中...");
			Log("--- [兼容] 开始 DSH 兼容性检查 (" + profile + ") ---");
			DshCompatReport report = await Task.Run(delegate
			{
				return DshCompatService.Audit(dir, profile, delegate (string m)
				{
					Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
				});
			});
			LogCompatReport(report);
			SetDshCompatBtn(false);
			if (!report.HasRepairable)
			{
				// 好消息不该标红: 干净结果走 Success(绿色描边), 不再整块红底"惊悚"
				ShowNotice(BuildCompatSummary(report) + "\n\n未发现可自动修复的问题。", NoticeKind.Success);
				return;
			}
			if (System.Windows.MessageBox.Show(BuildCompatSummary(report) + "\n\n是否立即修复？（自动备份，可回溯）", "DSH 兼容性修复", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
			{
				Log("[兼容] 用户取消自动修复");
				return;
			}
			await RunDshCompatRepairAsync(dir, profile, report);
		}
		catch (Exception ex)
		{
			LogError(ex, "DSH 兼容性检查/修复");
			SetDshCompatBtn(false);
		}
		finally
		{
			_dshCompatRunning = false;
		}
	}

	private async Task RunDshCompatRepairAsync(string dir, string profile, DshCompatReport report)
	{
		if (IsDshRunning())
		{
			ShowNotice("DSH 运行中，请先停止再修复。", isError: true);
			Log("[兼容] DSH 正在运行，已取消自动修复。");
			return;
		}
		SetDshCompatBtn(true, "⏳ 修复中...");
		Log("--- [兼容] 开始自动修复 ---");
		DshCompatRepairResult res = await Task.Run(delegate
		{
			return DshCompatService.Repair(dir, profile, report, delegate (string m)
			{
				Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
			});
		});
		foreach (string m in res.Messages)
		{
			Log("    " + m);
		}
		LogCompatReport(res.Report);
		SetDshCompatBtn(false);
		string verdict = res.Completed
			? "兼容性修复完成。"
			: "修复已执行，仍有错误 " + res.RemainingErrors + " · 可修复 " + res.RemainingRepairable + "。";
		ShowNotice(verdict + "\n\n" + string.Join("\n", res.Messages) + "\n\n" + BuildCompatSummary(res.Report),
			res.Completed ? NoticeKind.Success : NoticeKind.Warn);
		// 修复后仍不兼容的插件：放行与否由用户逐次决定（工具不代替用户接受风险）
		List<DshPluginInfo> stillBad = DshCompatService.ExemptCandidates(res.Report);
		if (stillBad.Count > 0 && !string.IsNullOrEmpty(res.Report.DshVersion))
		{
			string list = string.Join("\n", stillBad.Select((DshPluginInfo p) => "  · " + p.Name + "@" + p.Version));
			MessageBoxResult decide = System.Windows.MessageBox.Show(
				"以下插件修复后仍与 DSH " + res.Report.DshVersion + " 不兼容：\n" + list
				+ "\n\n放行（跳过版本校验，仍可能崩溃）？",
				"修复后放行确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
			if (decide == MessageBoxResult.Yes)
			{
				foreach (DshPluginInfo p in stillBad)
				{
					string ex = DshCompatService.ExemptPlugin(profile, p.Name, p.Version, res.Report.DshVersion);
					Log("    [放行] " + ex);
				}
				ShowNotice("已放行 " + stillBad.Count + " 个插件（写入 compatibility.json）。\n下次兼容性检查将不再报其版本不兼容。");
			}
			else
			{
				Log("    [放行] 用户选择不放行（保持现状）");
			}
		}
	}

	// ==================== DSH 插件环境备份 / 恢复（跨机复刻，离线恢复） ====================

	private void BackupDshPlugins_Click(object s, RoutedEventArgs e)
	{
		if (_dshBackupRunning)
		{
			return;
		}
		string dir = EffectiveDshDir();
		if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
		{
			ShowNotice("未定位到 DSH 目录，请先在上方填好/检索 DSH 项目目录。", isError: true);
			return;
		}
		string profile = DshCompatService.DefaultProfile;
		var dlg = new Microsoft.Win32.SaveFileDialog
		{
			Title = "备份 DSH 插件环境",
			Filter = "DSH 插件备份 (*.zip)|*.zip",
			FileName = "DSH-plugin-backup-" + profile + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip",
			InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Personal),
		};
		if (dlg.ShowDialog(this) != true)
		{
			return;
		}
		_dshBackupRunning = true;
		SetDshBackupBtn(true);
		Log("--- [插件备份] 开始备份 DSH 插件环境 (" + profile + ") ---");
		Task.Run(delegate
		{
			try
			{
				string msg = Services.DshBackupService.Backup(dir, profile, dlg.FileName, delegate (string m)
				{
					Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
				});
				Dispatcher.BeginInvoke((Action)delegate
				{
					SetDshBackupBtn(false);
					ShowNotice(msg + "\n\n把它带到其它电脑，用「📥 恢复插件环境」即可复刻同样的插件环境（含 Linux 的 DSH）。");
				});
			}
			catch (Exception ex)
			{
				LogError(ex, "DSH 插件环境备份");
				Dispatcher.BeginInvoke((Action)delegate
				{
					SetDshBackupBtn(false);
					ShowNotice("插件环境备份失败: " + ex.Message, isError: true);
				});
			}
			finally
			{
				_dshBackupRunning = false;
			}
		});
	}

	private void RestoreDshPlugins_Click(object s, RoutedEventArgs e)
	{
		if (_dshBackupRunning)
		{
			return;
		}
		string dir = EffectiveDshDir();
		if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
		{
			ShowNotice("未定位到 DSH 目录，请先在上方填好/检索 DSH 项目目录。", isError: true);
			return;
		}
		var dlg = new Microsoft.Win32.OpenFileDialog
		{
			Title = "选择 DSH 插件环境备份包",
			Filter = "DSH 插件备份 (*.zip)|*.zip|全部文件 (*.*)|*.*",
			InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Personal),
		};
		if (dlg.ShowDialog(this) != true)
		{
			return;
		}
		if (IsDshRunning())
		{
			ShowNotice("DSH 运行中，请先停止再恢复。", isError: true);
			Log("[插件恢复] DSH 正在运行，已取消。");
			return;
		}
		string profile = DshCompatService.DefaultProfile;
		MessageBoxResult go = System.Windows.MessageBox.Show(
			"恢复备份到 DSH「" + profile + "」profile：同名覆盖、本机独有保留，覆盖前自动留底，完成后自动兼容校验。\n\n继续？（"
			+ Path.GetFileName(dlg.FileName) + "）",
			"恢复 DSH 插件环境", MessageBoxButton.YesNo, MessageBoxImage.Question);
		if (go != MessageBoxResult.Yes)
		{
			Log("[插件恢复] 用户取消");
			return;
		}
		_dshBackupRunning = true;
		SetDshBackupBtn(true, "⏳ 恢复中...");
		Log("--- [插件恢复] 开始恢复 DSH 插件环境 (" + profile + ") ---");
		Task.Run(delegate
		{
			try
			{
				string msg = Services.DshBackupService.Restore(dir, profile, dlg.FileName, delegate (string m)
				{
					Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
				});
				Dispatcher.BeginInvoke((Action)delegate
				{
					SetDshBackupBtn(false);
					ShowNotice(msg);
				});
			}
			catch (Exception ex)
			{
				LogError(ex, "DSH 插件环境恢复");
				Dispatcher.BeginInvoke((Action)delegate
				{
					SetDshBackupBtn(false);
					ShowNotice("插件环境恢复失败: " + ex.Message, isError: true);
				});
			}
			finally
			{
				_dshBackupRunning = false;
			}
		});
	}

	private void SetDshBackupBtn(bool busy, string busyText = "⏳ 备份中...")
	{
		if (BtnDshBackupCfg == null)
		{
			return;
		}
		BtnDshBackupCfg.IsEnabled = !busy;
		BtnDshRestoreCfg.IsEnabled = !busy;
		BtnDshBackupCfg.Content = busy ? busyText : "📦 备份插件环境";
	}

	// ==================== 插件智能检测 / 修复 ====================

	private void CheckDshPlugins_Click(object s, RoutedEventArgs e)
	{
		_ = CheckDshPluginsAsync();
	}

	private void SetDshPluginsBtn(bool busy, string busyText = "⏳ 处理中...")
	{
		if (BtnDshPlugins == null)
		{
			return;
		}
		BtnDshPlugins.IsEnabled = !busy;
		BtnDshPlugins.Content = busy ? busyText : "🧩 插件智能检测/修复";
	}

	/// <summary>把插件状态整理成人类可读的清单文本。</summary>
	private string BuildPluginSummary(DshCompatReport report)
	{
		StringBuilder sb = new StringBuilder();
		List<DshPluginInfo> plugins = report.Plugins ?? new List<DshPluginInfo>();
		int abnormal = 0;
		foreach (DshPluginInfo p in plugins)
		{
			if (p.Installed && p.StateLabel != "已启用")
			{
				abnormal++;
			}
		}
		sb.AppendLine("DSH " + report.DshVersion + " · profile " + report.Profile + " · 插件 " + plugins.Count + " 个");
		sb.AppendLine("异常 " + abnormal + " 个 · 市场停用 " + report.MarketDisabled.Count + " 条 · 失效补丁目标 " + report.PatchIssues.Count + " 个 · 失效链接 " + report.LinkIssues.Count + " 条");
		sb.AppendLine();
		foreach (DshPluginInfo p in plugins)
		{
			string mark = !p.Installed ? "○" : (p.StateLabel == "已启用" ? "✔" : "✖");
			string extra = "";
			if (p.MissingSpecs.Count > 0)
			{
				extra += "  缺依赖: " + string.Join(", ", p.MissingSpecs);
			}
			if (p.Compatible == false)
			{
				extra += "  peer 不兼容: " + string.Join(", ", p.PeerIssues.Select(delegate (KeyValuePair<string, string> kv) { return kv.Key + "@" + kv.Value; }));
			}
			if (p.DisabledByPatch)
			{
				extra += "  补丁停用";
			}
			if (p.DisabledByMarket)
			{
				extra += "  市场停用";
			}
			sb.AppendLine(mark + " " + p.Name + "  [" + p.StateLabel + "]" + (p.Version.Length > 0 ? "  v" + p.Version : "") + extra);
		}
		if (report.PatchIssues.Count > 0)
		{
			sb.AppendLine();
			sb.AppendLine("补丁目标异常 " + report.PatchIssues.Count + " 个（示例）:");
			int shown = 0;
			foreach (DshPatchIssue issue in report.PatchIssues)
			{
				if (shown++ >= 8)
				{
					sb.AppendLine("  ... 其余见启动器日志");
					break;
				}
				sb.AppendLine("  - " + issue.Id + " (" + issue.Kind + ")" + (issue.Detail.Length > 0 ? "  " + issue.Detail : ""));
			}
		}
		return sb.ToString().TrimEnd();
	}

	/// <summary>智能检测插件状态。检测为只读，DSH 运行中也可执行；修复前需停止 DSH。</summary>
	private async Task CheckDshPluginsAsync()
	{
		if (_dshPluginsRunning)
		{
			return;
		}
		try
		{
			_dshPluginsRunning = true;
			SetDshPluginsBtn(true, "⏳ 检测中...");
			string dir = EffectiveDshDir();
			string profile = DshCompatService.DefaultProfile;
			Log("--- [插件] 开始智能检测插件状态 (" + profile + ") ---");
			DshCompatReport report = await Task.Run(delegate
			{
				return DshCompatService.Audit(dir, profile, delegate (string m)
				{
					Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
				});
			});
			foreach (DshPluginInfo p in report.Plugins)
			{
				Log("    " + p.Name + " [" + p.StateLabel + "]" + (p.Installed ? "" : " (未安装)"));
			}
			SetDshPluginsBtn(false);
			bool repairable = report.HasRepairable;
			string tail = repairable
				? "\n\n检测到可自动修复的问题，立即修复？（自动备份，需先停止 DSH）"
				: "\n\n未发现可自动修复的问题。";
			MessageBoxResult r = System.Windows.MessageBox.Show(BuildPluginSummary(report) + tail, "DSH 插件智能检测", repairable ? MessageBoxButton.YesNo : MessageBoxButton.OK, report.ErrorCount > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
			if (repairable && r == MessageBoxResult.Yes)
			{
				await RunDshCompatRepairAsync(dir, profile, report);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "插件智能检测/修复");
			SetDshPluginsBtn(false);
		}
		finally
		{
			_dshPluginsRunning = false;
		}
	}

	/// <summary>重建完成后自动做一次兼容性检查；发现可修复问题时询问是否修复，然后继续原回调。</summary>
	private async Task CompleteRebuildWithCompatAsync(Action? done)
	{
		try
		{
			string dir = string.IsNullOrEmpty(_dshRebuildDir) ? EffectiveDshDir() : _dshRebuildDir;
			string profile = DshCompatService.DefaultProfile;
			Log("--- [兼容] 重建完成，开始 DSH 升级后兼容性检查 ---");
			DshCompatReport report = await Task.Run(delegate
			{
				return DshCompatService.Audit(dir, profile, delegate (string m)
				{
					Dispatcher.BeginInvoke((Action)delegate { Log(m); }, Array.Empty<object>());
				});
			});
			LogCompatReport(report);
			if (report.HasRepairable && System.Windows.MessageBox.Show(BuildCompatSummary(report) + "\n\n是否立即自动修复？", "DSH 升级后兼容性修复", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
			{
				await RunDshCompatRepairAsync(dir, profile, report);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "重建后兼容性检查");
		}
		finally
		{
			done?.Invoke();
		}
	}

	// 启动后延迟自动检查更新（原 StartBackgroundUpdateCheck，6 秒后跑 llama.cpp/DSH 两路）
	// 已于 2026-12-01 按用户要求整体移除：启动后突然弹更新确认框打断操作，还差点被顺手
	// 点掉一个会往 fork 目录覆盖官方包的「是」。更新检查一律走「🔄 检查更新」手动按钮 / Agent 接口。

	private void DshModeChanged(object s, SelectionChangedEventArgs e)
	{
		if (InputDshDir != null && BtnSearchDsh != null)
		{
			bool isEnabled = ComboDshMode.SelectedIndex == 0;
			InputDshDir.IsEnabled = isEnabled;
			BtnSearchDsh.IsEnabled = isEnabled;
		}
	}

	private void WireLiveRefresh()
	{
		InputModelPath.TextChanged += delegate
		{
			// AutoFill(目录扫描)与 RefreshCmd(建命令含磁盘探测)统一延后合并执行
			_pendingAutoFillPath = InputModelPath.Text;
			RefreshCmd();
		};
		InputMtpPath.TextChanged += delegate
		{
			RefreshCmd();
		};
		InputMmprojPath.TextChanged += delegate
		{
			RefreshCmd();
		};
		InputMmprojUrl.TextChanged += delegate
		{
			RefreshCmd();
		};
		ChkNoMmprojOffload.Checked += delegate
		{
			RefreshCmd();
		};
		ChkNoMmprojOffload.Unchecked += delegate
		{
			RefreshCmd();
		};
		InputLlamaDir.TextChanged += delegate
		{
			RefreshCmd();
		};
		InputDshDir.TextChanged += delegate
		{
			RefreshCmd();
		};
	}

	private void AutoFill(string mp)
	{
		if (_pw.TryGetValue("alias", out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) value))
		{
			string text = (string.IsNullOrWhiteSpace(mp) ? "" : Path.GetFileNameWithoutExtension(mp.Trim().Trim('"')));
			if (value.Item2 is System.Windows.Controls.TextBox textBox)
			{
				string cur = textBox.Text ?? "";
				// 仅当 alias 为空或仍是上一次自动填充的值时才覆盖;
				// 用户手改过的 alias 不再被模型路径变化静默冲掉。
				if (cur != text && (string.IsNullOrWhiteSpace(cur) || cur == _lastAutoFilledAlias))
				{
					textBox.Text = text;
					_lastAutoFilledAlias = text;
				}
				else if (cur == text)
				{
					_lastAutoFilledAlias = text;
				}
			}
		}
		try
		{
			string p2 = mp.Trim().Trim('"');
			bool mfOk = false;
			List<string> hints = new List<string>();
			if (!string.IsNullOrEmpty(p2) && Directory.Exists(p2))
			{
				string[] fs = Directory.GetFiles(p2, "*-00001-of-*.gguf");
				string[] ggs0 = Directory.GetFiles(p2, "*.gguf");
				string[] sts0 = Directory.GetFiles(p2, "*.safetensors");
				if (fs.Length > 0)
				{
					Array.Sort(fs, StringComparer.OrdinalIgnoreCase);
					hints.Add("[提示] 目录模式: 使用分片第一片 " + Path.GetFileName(fs[0]) + "(llama.cpp 自动加载其余分片)");
					p2 = fs[0];
					mfOk = true;
				}
				else if (ggs0.Length == 1)
				{
					hints.Add("[提示] 目录模式: 使用 " + Path.GetFileName(ggs0[0]));
					p2 = ggs0[0];
					mfOk = true;
				}
				else if (ggs0.Length > 1)
				{
					hints.Add("[提示] 目录中存在多个 GGUF(" + ggs0.Length + " 个)，请直接选择主模型文件");
				}
				else if (sts0.Length > 0)
				{
					hints.Add("[提示] 目录中是 safetensors 分片(" + sts0.Length + " 个文件)，llama.cpp 不能直接加载。请先转换 GGUF：python convert_hf_to_gguf.py \"" + p2 + "\" --outfile model.gguf");
				}
				else
				{
					hints.Add("[提示] 目录中未找到模型文件");
				}
			}
			else if (!string.IsNullOrEmpty(p2) && File.Exists(p2))
			{
				mfOk = true;
				if (p2.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
				{
					hints.Add("[提示] llama.cpp 不能直接加载 .safetensors，请先转换为 GGUF：python convert_hf_to_gguf.py \"" + (Path.GetDirectoryName(p2) ?? ".") + "\" --outfile model.gguf");
				}
			}
			if (mfOk)
			{
				string dir = Path.GetDirectoryName(p2) ?? "";
				Match shm = Regex.Match(Path.GetFileName(p2), "-(\\d{5})-of-(\\d{5})\\.gguf$", RegexOptions.IgnoreCase);
				if (shm.Success)
				{
					hints.Add("[提示] 检测到分片 GGUF (" + shm.Groups[2].Value + " 片)：llama.cpp 会自动加载同目录其余分片，请勿移动/改名");
				}
				if (string.IsNullOrWhiteSpace(InputMmprojPath.Text))
				{
					string[] mms = Directory.GetFiles(dir, "mmproj*.gguf");
					if (mms.Length == 1)
					{
						InputMmprojPath.Text = mms[0];
						hints.Add("[提示] 已自动关联同目录多模态投影仪: " + Path.GetFileName(mms[0]));
					}
					else if (mms.Length > 1)
					{
						hints.Add("[提示] 同目录发现 " + mms.Length + " 个 mmproj 文件，请手动选择(浏览...)");
					}
				}
			}
			// 只在一组提示发生变化时写日志，避免每次击键都重复刷屏
			string joinedHints = string.Join("\n", hints);
			if (joinedHints != _lastAutoFillHints)
			{
				_lastAutoFillHints = joinedHints;
				foreach (string h in hints)
				{
					Log(h);
				}
			}
		}
		catch
		{
		}
	}

	// 模型路径解析：支持 ①单 gguf 文件 ②分片第一片 ③模型目录(MoE 大模型的分片场景)。
	private static bool stringComparerOl(string a, string b)
	{
		return string.Compare(a, b, StringComparison.OrdinalIgnoreCase) < 0;
	}

	// 目录解析顺序：分片第一片(*-00001-of-*.gguf) → 目录中唯一 gguf → safetensors 报错提示转换。
	// throwOnError=true 供 BuildCmd 使用(错误显示在命令预览/日志)；false 供显存估算静默失败。
	private string? ResolveModelPath(bool throwOnError)
	{
		string raw = InputModelPath.Text.Trim().Trim('"');
		if (string.IsNullOrEmpty(raw))
		{
			return null;
		}
		if (Directory.Exists(raw))
		{
			string[] firstShards = Directory.GetFiles(raw, "*-00001-of-*.gguf");
			if (firstShards.Length > 0)
			{
				// 同目录多套分片时字典序第一片可能属于另一套模型:
				// 按"同前缀分片数量最多"选家族, 平手再按文件名
				string best = firstShards[0];
				int bestCount = -1;
				foreach (string f in firstShards)
				{
					string famDir = Path.GetDirectoryName(f) ?? "";
					string stem = Path.GetFileNameWithoutExtension(f);
					int cut = stem.LastIndexOf("-00001-of-", StringComparison.Ordinal);
					if (cut <= 0)
					{
						continue;
					}
					int cnt = Directory.GetFiles(famDir, stem.Substring(0, cut) + "-*-of-*.gguf").Length;
					if (cnt > bestCount || (cnt == bestCount && stringComparerOl(f, best)))
					{
						bestCount = cnt;
						best = f;
					}
				}
				return best;
			}
			string[] ggu = Directory.GetFiles(raw, "*.gguf");
			if (ggu.Length == 1)
			{
				return ggu[0];
			}
			if (ggu.Length > 1)
			{
				string msg = "目录中存在多个 GGUF(" + ggu.Length + " 个)，请直接选择主模型文件: " + raw;
				if (throwOnError) throw new FileNotFoundException(msg);
				Log("[提示] " + msg);
				return null;
			}
			string[] st = Directory.GetFiles(raw, "*.safetensors");
			if (st.Length > 0)
			{
				string msg2 = "目录中是 safetensors 分片(" + st.Length + " 个文件)，llama.cpp 不能直接加载。请先转换为 GGUF：python convert_hf_to_gguf.py \"" + raw + "\" --outfile model.gguf";
				if (throwOnError) throw new NotSupportedException(msg2);
				Log("[提示] " + msg2);
				return null;
			}
			string msg3 = "目录中未找到 GGUF 模型文件: " + raw;
			if (throwOnError) throw new FileNotFoundException(msg3);
			return null;
		}
		if (File.Exists(raw))
		{
			if (raw.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
			{
				string msg4 = "llama.cpp 不能直接加载 .safetensors 文件。请先转换为 GGUF：python convert_hf_to_gguf.py \"" + (Path.GetDirectoryName(raw) ?? ".") + "\" --outfile model.gguf";
				if (throwOnError) throw new NotSupportedException(msg4);
				Log("[提示] " + msg4);
				return null;
			}
			return raw;
		}
		return raw;
	}

	private List<string> BuildCmd(bool includeCustomArgs = true)
	{
		// 双引擎分流：Engine=arcint 的变体走 arcint-serve 旗标组装，
		// 不进 llama 专属链（--model-draft/mmproj/GGUF 显存估算都不适用）
		if (ActiveEngineKind() != "llama")
		{
			// arcint: libllama 系, 模型走 -m 旗标, 旗标复用 llama schema
			return BuildArcintCmd(includeCustomArgs);
		}
		string text = EffectiveLlamaDir();
		if (string.IsNullOrEmpty(text))
		{
			return new List<string>();
		}
		DirectoryInfo directoryInfo = new DirectoryInfo(text);
		FileInfo fileInfo = (directoryInfo.Exists ? new FileInfo(Path.Combine(directoryInfo.FullName, "llama-server.exe")) : ((!string.IsNullOrEmpty(Path.GetExtension(text))) ? new FileInfo(text) : new FileInfo(text + ".exe")));
		if (!fileInfo.Exists)
		{
			throw new FileNotFoundException($"llama-server.exe not found:{fileInfo}");
		}
		List<string> list = new List<string> { fileInfo.FullName };
		string text2 = ResolveModelPath(throwOnError: true) ?? "";
		if (!string.IsNullOrEmpty(text2))
		{
			list.AddRange(new string[2] { "--model", text2 });
		}
		string text3 = Cl(InputMtpPath.Text);
		if (!string.IsNullOrEmpty(text3) && IsSpecDecodingActive())
		{
			list.AddRange(new string[2] { "--model-draft", text3 });
		}
		string mmprojFile = Cl(InputMmprojPath.Text);
		string mmprojUrl = Cl(InputMmprojUrl.Text);
		if (!string.IsNullOrEmpty(mmprojFile))
		{
			list.AddRange(new string[2] { "--mmproj", mmprojFile });
		}
		else if (!string.IsNullOrEmpty(mmprojUrl))
		{
			list.AddRange(new string[2] { "--mmproj-url", mmprojUrl });
		}
		if ((ChkNoMmprojOffload.IsChecked == true) && (!string.IsNullOrEmpty(mmprojFile) || !string.IsNullOrEmpty(mmprojUrl)))
		{
			list.Add("--no-mmproj-offload");
		}
		// 参数依赖引擎：纯逻辑在 ParamRules（可单测）。前置未满足的参数连 off 语义都不发射，
		// 避免"前置已取消勾选、后置仍被注入启动行"（如 spec-type=none 时仍发 offFlag）。
		ParamBuildResult paramBuild = ParamRules.Build(_paramDefs, this);
		_lastParamBuild = paramBuild;
		list.AddRange(paramBuild.Args);
		_lastViolations = paramBuild.Violations;
		if (includeCustomArgs && _customArgs.Count > 0)
		{
			list.AddRange(_customArgs);
		}
		return list;
		static string Cl(string s)
		{
			s = s.Trim();
			int num2;
			if (s.Length >= 2)
			{
				char num = s[0];
				string text5 = s;
				num2 = ((num == text5[text5.Length - 1]) ? 1 : 0);
			}
			else
			{
				num2 = 0;
			}
			bool flag2 = (byte)num2 != 0;
			if (flag2)
			{
				char c = s[0];
				bool flag3 = ((c == '"' || c == '\'') ? true : false);
				flag2 = flag3;
			}
			if (flag2)
			{
				string text6 = s;
				return text6.Substring(1, text6.Length - 1 - 1);
			}
			return s;
		}
	}

	private static string NormTok(string v)
	{
		return ParamRules.NormTok(v);
	}

	private bool TryGetParamValue(string flag, out string value)
	{
		value = "";
		if (_pw.TryGetValue(flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) pair) && pair.Item1.IsChecked == true)
		{
			value = (pair.Item2 is System.Windows.Controls.ComboBox cb) ? cb.Text.Trim() : ((System.Windows.Controls.TextBox)pair.Item2).Text.Trim();
			return true;
		}
		return false;
	}

	private static double CacheBytesPerElem(string cacheType)
	{
		// 每元素字节数按 ggml.h 各 block 结构定义换算:
		// Q4_0=20B/32, Q4_1=24B/32, Q5_0=28B/32, Q5_1=32B/32, Q8_0=34B/32,
		// IQ4_NL=20B/32, Q6_K=210B/256(0.8203), F16/BF16=2B, F32=4B
		switch (cacheType.Trim().ToLowerInvariant())
		{
		case "f32":
			return 4.0;
		case "f16":
		case "bf16":
			return 2.0;
		case "q8_0":
			return 1.0625;
		case "f8_e4m3":
			return 1.0;
		case "q4_0":
		case "iq4_nl":
			return 0.625;
		case "q4_1":
			return 0.75;
		case "q5_0":
			return 0.875;
		case "q5_1":
			return 1.0;
		case "q6_0":
			return 0.8203125;
		default:
			return 2.0;
		}
	}

	private sealed class GgufArchInfo
	{
		public bool Ok;
		public int Layers;
		public int KvHeads;
		public int HeadDim;
		public long ContextLen;
		public string Architecture = "";
		/// <summary>隐藏层维度，用于估算计算图缓冲大小。</summary>
		public long Embed;
		/// <summary>注意力头数，key_length 缺失时用来反推 head_dim。</summary>
		public int HeadCount;
		/// <summary>滑动窗口长度，0 表示没有 SWA。</summary>
		public int SlidingWindow;
		/// <summary>每隔多少层出现一个全注意力层（混合架构模型才有），0 表示全是全注意力。</summary>
		public int FullAttentionInterval;
		/// <summary>内置 MTP 头层数，大于 0 表示模型自带多 token 预测。</summary>
		public int NextNPredictLayers;
		/// <summary>每层专家数（MoE），用于按 --n-cpu-moe 折算显存里的专家权重。</summary>
		public int Experts;
		/// <summary>词表大小（tokenizer.ggml.tokens 数组长度），用于估算输出 logits 缓冲。</summary>
		public long VocabSize;
		/// <summary>线性注意力（SSM/Gated Delta Net）参数：state 不随 ctx 线性增长。</summary>
		public int SsmInnerSize;
		public int SsmStateSize;
		public int SsmConvKernel;
	}

	private static GgufArchInfo ReadGgufArch(string modelPath)
	{
		GgufArchInfo r = new GgufArchInfo();
		try
		{
			using FileStream fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using BinaryReader br = new BinaryReader(fs);
			if (br.ReadUInt32() != 0x46554747u)
			{
				return r;
			}
			_ = br.ReadUInt32();
			_ = br.ReadUInt64();
			ulong kvCount = br.ReadUInt64();
			int embed = 0;
			int heads = 0;
			for (ulong i = 0; i < kvCount; i++)
			{
				string key = ReadGgufString(br);
				uint vt = br.ReadUInt32();
				switch (vt)
				{
				case 4:
				case 5:
				{
					uint v = br.ReadUInt32();
					if (key.EndsWith(".block_count", StringComparison.Ordinal))
					{
						r.Layers = (int)v;
					}
					else if (key.EndsWith(".attention.head_count_kv", StringComparison.Ordinal))
					{
						r.KvHeads = (int)v;
					}
					else if (key.EndsWith(".attention.head_count", StringComparison.Ordinal))
					{
						heads = (int)v;
						r.HeadCount = (int)v;
					}
					else if (key.EndsWith(".attention.key_length", StringComparison.Ordinal))
					{
						r.HeadDim = (int)v;
					}
					else if (key.EndsWith(".attention.value_length", StringComparison.Ordinal) && r.HeadDim == 0)
					{
						r.HeadDim = (int)v;
					}
					else if (key.EndsWith(".embedding_length", StringComparison.Ordinal))
					{
						embed = (int)v;
						r.Embed = v;
					}
					else if (key.EndsWith(".context_length", StringComparison.Ordinal))
					{
						r.ContextLen = v;
					}
					else if (key.EndsWith(".sliding_window", StringComparison.Ordinal))
					{
						r.SlidingWindow = (int)v;
					}
					else if (key.EndsWith(".full_attention_interval", StringComparison.Ordinal))
					{
						r.FullAttentionInterval = (int)v;
					}
					else if (key.EndsWith(".nextn_predict_layers", StringComparison.Ordinal))
					{
						r.NextNPredictLayers = (int)v;
					}
					else if (key.EndsWith(".expert_count", StringComparison.Ordinal))
					{
						r.Experts = (int)v;
					}
					else if (key.EndsWith(".ssm.inner_size", StringComparison.Ordinal))
					{
						r.SsmInnerSize = (int)v;
					}
					else if (key.EndsWith(".ssm.state_size", StringComparison.Ordinal))
					{
						r.SsmStateSize = (int)v;
					}
					else if (key.EndsWith(".ssm.conv_kernel", StringComparison.Ordinal))
					{
						r.SsmConvKernel = (int)v;
					}
					break;
				}
				case 10:
				case 11:
				{
					ulong v = br.ReadUInt64();
					if (key.EndsWith(".context_length", StringComparison.Ordinal))
					{
						r.ContextLen = (long)v;
					}
					break;
				}
				case 8:
				{
					string v = ReadGgufString(br);
					if (key == "general.architecture")
					{
						r.Architecture = v;
					}
					break;
				}
				case 9:
				{
					// 数组: tokenizer.ggml.tokens 的长度即词表大小, 输出 logits 缓冲估算需要;
					// 字符串元素只读长度后 seek, 免去十几万次 UTF-8 解码
					uint elemType = br.ReadUInt32();
					ulong count = br.ReadUInt64();
					if (key == "tokenizer.ggml.tokens")
					{
						r.VocabSize = (long)count;
					}
					for (ulong j = 0; j < count; j++)
					{
						if (elemType == 8)
						{
							ulong len = br.ReadUInt64();
							br.BaseStream.Position += (long)len;
						}
						else
						{
							SkipGgufValue(br, elemType);
						}
					}
					break;
				}
				default:
					SkipGgufValue(br, vt);
					break;
				}
			}
			if (r.HeadDim == 0 && heads > 0 && embed > 0)
			{
				r.HeadDim = (int)Math.Round((double)embed / heads);
			}
			if (r.Layers > 0 && r.KvHeads > 0 && r.HeadDim > 0)
			{
				r.Ok = true;
			}
		}
		catch
		{
			r.Ok = false;
		}
		return r;
	}

	private static string ReadGgufString(BinaryReader br)
	{
		ulong len = br.ReadUInt64();
		if (len > 4194304UL)
		{
			throw new InvalidDataException("bad gguf string length");
		}
		return System.Text.Encoding.UTF8.GetString(br.ReadBytes((int)len));
	}

	private static void SkipGgufValue(BinaryReader br, uint type)
	{
		switch (type)
		{
		case 0:
		case 1:
		case 7:
			br.BaseStream.Position += 1;
			break;
		case 2:
		case 3:
			br.BaseStream.Position += 2;
			break;
		case 4:
		case 5:
		case 6:
			br.BaseStream.Position += 4;
			break;
		case 8:
			_ = ReadGgufString(br);
			break;
		case 9:
		{
			uint elemType = br.ReadUInt32();
			ulong count = br.ReadUInt64();
			for (ulong j = 0; j < count; j++)
			{
				SkipGgufValue(br, elemType);
			}
			break;
		}
		case 10:
		case 11:
		case 12:
			br.BaseStream.Position += 8;
			break;
		default:
			throw new InvalidDataException("unknown gguf value type: " + type);
		}
	}

	/// <summary>
	/// GGUF 分片权重求和: --model 传第一片是 llama 的分片加载约定,
	/// 只取单片会漏掉其余 N-1 片的权重(27B 五分片会被低估到 1/5)。
	/// </summary>
	private static double GgufShardBytes(string firstShardPath)
	{
		return GgufShardPaths(firstShardPath).Sum((string p) => new FileInfo(p).Length);
	}

	/// <summary>枚举 GGUF 分片路径（--model 只传第一片，其余分片按命名约定补全）。</summary>
	private static List<string> GgufShardPaths(string firstShardPath)
	{
		List<string> paths = new List<string> { firstShardPath };
		Match m = Regex.Match(Path.GetFileName(firstShardPath), @"-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase);
		if (!m.Success)
		{
			return paths;
		}
		string dir = Path.GetDirectoryName(firstShardPath) ?? ".";
		string stem = Path.GetFileName(firstShardPath).Substring(0, m.Index);
		if (!int.TryParse(m.Groups[2].Value, out int total))
		{
			return paths;
		}
		for (int i = 2; i <= total; i++)
		{
			string p = Path.Combine(dir, string.Format("{0}-{1:D5}-of-{2:D5}.gguf", stem, i, total));
			if (File.Exists(p))
			{
				paths.Add(p);
			}
		}
		return paths;
	}

	/// <summary>GGUF 张量构成的精确统计（按层拆分专家/非专家字节）。</summary>
	private sealed class GgufTensorStats
	{
		public bool Ok;
		/// <summary>部分分片解析成功、部分失败: 统计不完整, 预估偏乐观, 必须向用户明示。</summary>
		public bool Partial;
		public int LayerCount;
		/// <summary>token_embd / output 等非层张量（ngl>0 时在 GPU）。</summary>
		public double EmbedOutputBytes;
		/// <summary>每层的非专家权重（attention + 共享路由等）。</summary>
		public double[] DensePerLayer = Array.Empty<double>();
		/// <summary>每层的专家 FFN 权重（--n-cpu-moe 按层移 CPU 的就是它们）。</summary>
		public double[] ExpertPerLayer = Array.Empty<double>();
		public double ExpertTotalBytes;
	}

	/// <summary>GGML 量化类型的每元素字节数（来源 ggml.h 各 block 结构定义；未知类型按 1.0 保守）。</summary>
	private static double GgmlBpe(uint type)
	{
		return type switch
		{
			0 => 4.0,                                   // F32
			1 => 2.0,                                   // F16
			2 => 20.0 / 32,                             // Q4_0
			3 => 24.0 / 32,                             // Q4_1
			4 or 5 => 24.0 / 32,                        // Q4_2/Q4_3(遗留)
			6 => 24.0 / 32,                             // Q5_0
			7 => 28.0 / 32,                             // Q5_1
			8 => 34.0 / 32,                             // Q8_0
			9 => 36.0 / 32,                             // Q8_1
			10 => 84.0 / 256,                           // Q2_K
			11 => 110.0 / 256,                          // Q3_K
			12 => 144.0 / 256,                          // Q4_K
			13 => 176.0 / 256,                          // Q5_K
			14 => 210.0 / 256,                          // Q6_K
			15 => 200.0 / 256,                          // Q8_K
			16 => 66.0 / 256,                           // IQ2_XXS
			17 => 74.0 / 256,                           // IQ2_XS
			18 => 98.0 / 256,                           // IQ3_XXS
			19 => 50.0 / 256,                           // IQ1_S
			20 => 20.0 / 32,                            // IQ4_NL
			21 => 110.0 / 256,                          // IQ3_S
			22 => 98.0 / 256,                           // IQ2_S
			23 => 136.0 / 256,                          // IQ4_XS
			24 => 1.0,                                  // I8
			25 => 2.0,                                  // I16
			26 => 4.0,                                  // I32
			27 => 8.0,                                  // I64
			28 => 8.0,                                  // F64
			29 => 56.0 / 256,                           // IQ1_M
			30 => 2.0,                                  // BF16
			31 or 32 or 33 => 20.0 / 32,                // Q4_0 交错遗留
			34 => 18.0 / 64,                            // TQ1_0
			35 => 84.0 / 256,                           // TQ2_0
			36 => 17.0 / 32,                            // MXFP4
			_ => 1.0,
		};
	}

	/// <summary>
	/// 解析 GGUF 张量表（官方规范: KV 之后 alignment, 再 tensor_count 条
	/// name/n_dims/shape/type/offset），按张量名的层号与是否专家精确拆分字节。
	/// 分片模型的张量表在各分片头部各自列出，逐片累加。
	/// </summary>
	private static GgufTensorStats ReadGgufTensorStats(string modelPath, int layerCount)
	{
		GgufTensorStats r = new GgufTensorStats();
		if (layerCount > 0)
		{
			r.LayerCount = layerCount;
			r.DensePerLayer = new double[layerCount];
			r.ExpertPerLayer = new double[layerCount];
		}
		int shardsTotal = 0;
		int shardsOk = 0;
		foreach (string shard in GgufShardPaths(modelPath))
		{
			shardsTotal++;
			bool parsed = false;
			try
			{
				using FileStream fs = new FileStream(shard, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				using BinaryReader br = new BinaryReader(fs);
				if (br.ReadUInt32() != 0x46554747u)
				{
					continue;
				}
				uint version = br.ReadUInt32();
				ulong tensorCount = br.ReadUInt64();
				ulong kvCount = br.ReadUInt64();
				for (ulong k = 0; k < kvCount; k++)
				{
					_ = ReadGgufString(br);
					uint vt = br.ReadUInt32();
					SkipGgufValue(br, vt);
				}
				// KV 之后直接是 tensor infos（对齐由 general.alignment KV 键声明, 默认 32,
				// 只影响数据区起点; llama.cpp 写出的 tensor infos 紧跟 KV, 无填充）
				for (ulong t = 0; t < tensorCount; t++)
				{
					string name = ReadGgufString(br);
					uint nDims = br.ReadUInt32();
					ulong elems = 1;
					for (uint d = 0; d < nDims; d++)
					{
						elems *= br.ReadUInt64();
					}
					uint type = br.ReadUInt32();
					_ = br.ReadUInt64();
					double bytes = elems * GgmlBpe(type);
					bool expert = name.Contains("ffn_", StringComparison.Ordinal)
						&& (name.Contains("exps", StringComparison.Ordinal) || name.Contains("shexp", StringComparison.Ordinal));
					Match lm = Regex.Match(name, @"(?:^|\.)blk\.(\d+)\.");
					if (lm.Success)
					{
						int l = int.Parse(lm.Groups[1].Value);
						if (expert)
						{
							r.ExpertTotalBytes += bytes;
							if (l < r.LayerCount)
							{
								r.ExpertPerLayer[l] += bytes;
							}
						}
						else if (l < r.LayerCount)
						{
							r.DensePerLayer[l] += bytes;
						}
					}
					else
					{
						r.EmbedOutputBytes += bytes;
					}
				}
				parsed = true;
			}
			catch
			{
				// 单分片解析失败继续其余分片; 部分成功会标记 Partial, 不再冒充 Ok
			}
			if (parsed)
			{
				shardsOk++;
			}
		}
		// Ok 仅在所有声明分片全部解析成功后置位: 部分成功若被当成功,
		// 显存预估偏乐观 → 启动后 OOM 且用户无从知道估算基于残缺数据。
		r.Ok = shardsOk > 0 && shardsOk == shardsTotal;
		if (shardsOk > 0 && shardsOk < shardsTotal)
		{
			r.Partial = true;
		}
		return r;
	}

	private (double estBytes, double modelBytes, double kvBytes, double availBytes, string detail)? EstimateVramNeeded()
	{
		try
		{
			string modelPath = ResolveModelPath(throwOnError: false) ?? "";
			if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
			{
				return null;
			}
			// 权重: 按 GGUF 分片求和(官方分片加载约定下 --model 只给第一片)
			double fileBytes = GgufShardBytes(modelPath);
			if (fileBytes <= 0.0)
			{
				return null;
			}
			double mmprojBytes = 0.0;
			string mmpp = InputMmprojPath.Text.Trim().Trim('"');
			if (ChkNoMmprojOffload.IsChecked != true && !string.IsNullOrEmpty(mmpp) && File.Exists(mmpp))
			{
				mmprojBytes = new FileInfo(mmpp).Length;
			}
			GgufArchInfo gi = ReadGgufArch(modelPath);
			int layers = gi.Layers;
			int headDim = gi.HeadDim > 0 ? gi.HeadDim : (gi.Embed > 0 && gi.HeadCount > 0 ? (int)(gi.Embed / gi.HeadCount) : 128);
			int fullLayers = layers;
			if (layers > 0 && gi.FullAttentionInterval > 0)
			{
				fullLayers = Math.Max(1, (int)Math.Ceiling(layers / (double)gi.FullAttentionInterval));
			}
			// 元数据体检：专家数解析异常会让 MoE 折算严重跑偏，先把解析结果摆出来。
			Log("[显存] 元数据: layers=" + layers + " experts=" + gi.Experts + " kvHeads=" + gi.KvHeads
				+ " headDim=" + headDim + " interval=" + gi.FullAttentionInterval + " ctx=" + (RoleText("ctx_size", out string ctxDbg) ? NormTok(ctxDbg) : "?"));
			// 权重：解析 GGUF 张量表按层精确拆分专家/非专家（替代"层数比例×文件大小"近似），
			// --n-cpu-moe / --cpu-moe / --ngl / --moe-cache-mib 任意组合下都能算准每层归属
			string metaWarn = "";
			GgufTensorStats ts = ReadGgufTensorStats(modelPath, layers);
			if (ts.Partial)
			{
				metaWarn += "⚠ 张量表仅解析到部分分片, 显存预估可能偏乐观; ";
				Log("[显存] 警告: 分片张量表解析不完整, 估算基于部分数据");
			}
			double ncmV = 0.0;
			bool hasNcm = RoleText("n_cpu_moe", out string ncmStr) && double.TryParse(ncmStr, out ncmV) && ncmV > 0.0;
			// 上 GPU 的层数: ngl=-1/auto 视为全层(fit 会下调, 预算偏保守), "all" 同
			int gpuLayers = layers;
			double gpuFrac = 1.0;
			if (RoleText("ngl", out string nglStr))
			{
				string ns = nglStr.Trim();
				if (double.TryParse(ns, out double nglV) && nglV >= 0.0)
				{
					gpuLayers = (int)Math.Min(nglV, layers);
					if (layers > 0)
					{
						gpuFrac = Math.Clamp(nglV / layers, 0.0, 1.0);
					}
				}
			}
			// 移 CPU 的专家层数: --cpu-moe=全部; --n-cpu-moe N=前 N 层专家(层号 0..N-1)
			int moeCpuLayers = 0;
			if (RoleBool("cpu_moe"))
			{
				moeCpuLayers = layers;
			}
			else if (hasNcm)
			{
				moeCpuLayers = (int)Math.Clamp(Math.Round(ncmV), 0, layers);
			}
			double gpuWeights;
			double expertGpuBytes = 0.0;
			double expertCpuBytes = 0.0;
			string moeDetail = "";
			if (ts.Ok)
			{
				// 非 blk 张量(token_embd/output 等)在 ngl>0 时上 GPU
				double embedOut = gpuLayers > 0 ? ts.EmbedOutputBytes : 0.0;
				double denseOnGpu = 0.0;
				for (int l = 0; l < Math.Min(gpuLayers, ts.LayerCount); l++)
				{
					denseOnGpu += ts.DensePerLayer[l];
					if (l >= moeCpuLayers)
					{
						expertGpuBytes += ts.ExpertPerLayer[l];
					}
				}
				// moe-cache-mib: 专家权重显存缓存上限(MiB), 设了它超出部分驻留 CPU
				if (TryGetParamValue("moe-cache-mib", out string mcmStr) && double.TryParse(mcmStr, out double mcmV) && mcmV > 0.0 && expertGpuBytes > mcmV * 1048576.0)
				{
					expertGpuBytes = mcmV * 1048576.0;
					moeDetail = "（受 --moe-cache-mib 限制）";
				}
				expertCpuBytes = ts.ExpertTotalBytes - expertGpuBytes;
				gpuWeights = embedOut + denseOnGpu + expertGpuBytes;
				if (ts.ExpertTotalBytes > 0.0)
				{
					moeDetail = "（专家 " + (ts.ExpertTotalBytes / 1073741824.0).ToString("F2") + " GiB，其中 CPU 保留 "
						+ (expertCpuBytes / 1073741824.0).ToString("F2") + " GiB" + (moeDetail.Length > 0 ? " " + moeDetail : "") + "）";
				}
				else
				{
					moeDetail = "（dense 模型，无专家张量）";
				}
			}
			else
			{
				// 张量表解析失败回退: 旧的层数比例近似
				double weights = fileBytes;
				if (layers > 0 && hasNcm)
				{
					weights *= Math.Clamp(1.0 - ncmV / layers, 0.02, 1.0);
				}
				else if (RoleBool("cpu_moe"))
				{
					weights *= 0.12;
				}
				gpuWeights = weights * gpuFrac;
				moeDetail = "（张量表解析失败，按层比例近似）";
			}
			// KV：只有全注意力层随上下文线性增长；V 量化依赖 flash attention，
			// 显式关闭 FA 时 llama 会把 V 回退到 f16（llama.cpp cache 类型回退规则）
			string ck = RoleText("cache_type_k", out string ckv) && !string.IsNullOrEmpty(ckv) ? ckv : "f16";
			string cv = RoleText("cache_type_v", out string cvv) && !string.IsNullOrEmpty(cvv) ? cvv : "f16";
			if (TryGetParamValue("flash-attn", out string faStr) && faStr.Trim() == "off" && cv != "f16")
			{
				cv = "f16";
			}
			long ctx = 0L;
			if (RoleText("ctx_size", out string ctxStr))
			{
				long.TryParse(NormTok(ctxStr), out ctx);
			}
			double kvPerTok = fullLayers * gi.KvHeads * headDim * (CacheBytesPerElem(ck) + CacheBytesPerElem(cv));
			double kvBytes = kvPerTok * ctx * gpuFrac;
			// SWA/混合注意力层：三类情况——滑动窗口（KV=min(ctx,窗口)，--swa-full 时全 ctx）、
			// 线性注意力（SSM/Gated Delta Net，state 不随 ctx 线性但随槽数增长）、未知（警告）
			int swaLayers = Math.Max(0, layers - fullLayers);
			double swaKvBytes = 0.0;
			double recStateBytes = 0.0;
			string swaNote = "";
			bool swaFull = _pbw.TryGetValue("swa-full", out System.Windows.Controls.CheckBox? sfb) && sfb.IsChecked == true;
			if (swaLayers > 0)
			{
				if (gi.SlidingWindow > 0 && gi.KvHeads > 0 && headDim > 0 && ctx > 0)
				{
					// --swa-full 时 SWA 层也保留全 ctx 的 KV（官方语义: use full-size SWA cache）
					long swaCtx = swaFull ? ctx : Math.Min(ctx, gi.SlidingWindow);
					swaKvBytes = swaLayers * gi.KvHeads * headDim * (CacheBytesPerElem(ck) + CacheBytesPerElem(cv)) * swaCtx * gpuFrac;
					swaNote = "（含 SWA " + swaLayers + " 层 × " + (swaFull ? "全 ctx" : "窗口 " + gi.SlidingWindow) + ": " + (swaKvBytes / 1048576.0).ToString("F0") + " MiB）";
				}
				else if (gi.SsmInnerSize > 0 && gi.SsmStateSize > 0)
				{
					// conv 状态 + recurrent 状态（f32），常数级/层，不随 ctx 线性但随槽数增长
					recStateBytes = swaLayers * ((double)gi.SsmInnerSize * gi.SsmConvKernel + (double)gi.SsmInnerSize * gi.SsmStateSize) * 4.0 * gpuFrac;
					swaNote = "（含线性注意力 " + swaLayers + " 层，state 不随 ctx 增长: " + (recStateBytes / 1048576.0).ToString("F0") + " MiB）";
				}
				else
				{
					metaWarn += "⚠ " + swaLayers + " 个混合注意力层（窗口/状态未知）KV 未计入预算（如遇 OOM 请实测）\n";
				}
			}
			// 线性注意力 state 按槽数线性增长（实测: 149.62 MiB = 1 seq；--parallel N → N 份）
			if (recStateBytes > 0.0 && TryGetParamValue("parallel", out string parStr) && int.TryParse(parStr.Trim(), out int parN))
			{
				if (parN > 1)
				{
					recStateBytes *= parN;
					swaNote = swaNote.Replace("MiB）", "MiB × " + parN + " 槽）");
				}
				else if (parN < 0)
				{
					metaWarn += "⚠ --parallel -1（auto）：槽数由 ctx 自动推导，线性注意力 state 会成倍增长（预算按 1 槽计）\n";
				}
			}
			kvBytes += swaKvBytes + recStateBytes;
			// 计算图：n_ubatch × n_embd × 173B——系数按实测 breakdown 校准
			// (qwen35/ubatch512 实测 432 MiB = 512×5120×173B；不同架构 ±50%)
			double ubatch = 512.0;
			if (RoleText("ubatch_size", out string ubStr) && double.TryParse(ubStr, out double ubVal) && ubVal > 0.0)
			{
				ubatch = ubVal;
			}
			double embed = gi.Embed > 0 ? gi.Embed : 4096.0;
			double computeBytes = ubatch * embed * 173.0;
			// 输出 logits 缓冲不占显卡 VRAM：0.7.0 把 output buffer 放在 host 侧
			// 且按实际 n_outputs 动态分配（实测 decode 单 token 仅 0.95 MiB），不计入预算
			// 草稿模型（推测解码激活时）整体进显存，按文件大小计入；
			// --spec-draft-ngl 0 时草稿全部驻留 CPU，不计入
			double draftBytes = 0.0;
			if (IsSpecDecodingActive())
			{
				string dp = InputMtpPath.Text.Trim().Trim('"');
				if (TryGetParamValue("spec-draft-model", out string sdm) && !string.IsNullOrEmpty(sdm))
				{
					dp = sdm;
				}
				bool draftOnCpu = TryGetParamValue("spec-draft-ngl", out string dngl) && dngl.Trim() == "0";
				if (!draftOnCpu && !string.IsNullOrEmpty(dp) && File.Exists(dp))
				{
					draftBytes = GgufShardBytes(dp);
				}
			}
			// 运行时基线（后端 context/队列等）：按 Vulkan 实测口径 ~300 MiB；
			// 旧的 1 GiB 基线 + 7.6% 权重副本是高估来源，官方 breakdown 无此项
			double runtimeBytes = 300.0 * 1048576.0;
			// 权重显存 = 张量字节 × 0.95：部分张量会被 CPU 回退（如 Vulkan 上 iq2_s 的
			// token_embd 走 CPU_REPACK）且存在对齐损耗，实测 breakdown 为张量字节的 ~95%
			double total = gpuWeights * 0.95 + kvBytes + computeBytes + runtimeBytes + mmprojBytes + draftBytes;
			double totalVram = 0.0;
			double usedVram = 0.0;
			Dictionary<string, string> g = _gpuMonitor.QueryGpu();
			if (g.TryGetValue("vram_total", out string gts) && double.TryParse(gts, NumberStyles.Float, CultureInfo.InvariantCulture, out totalVram) && totalVram > 0.0
				&& g.TryGetValue("vram_used", out string us))
			{
				double.TryParse(us, NumberStyles.Float, CultureInfo.InvariantCulture, out usedVram);
			}
			double avail = Math.Max(0.0, totalVram - usedVram);
			// 元数据缺失时 KV 会算成 0，必须标出来，否则"预算很小"会被误当成结论。
			// （混合注意力层的窗口/状态警告在 SWA 三分支内处理，此处不重复）
			if (layers <= 0 || gi.KvHeads <= 0 || ctx <= 0)
			{
				metaWarn = "⚠ KV 元数据不完整（层数=" + layers + " KV头=" + gi.KvHeads + " ctx=" + ctx + "），KV 可能算成 0，预算仅供参考\n";
			}
			if (TryGetParamValue("flash-attn", out string faAuto) && faAuto.Trim() == "auto" && cv != "f16")
			{
				metaWarn += "⚠ FA=auto：若后端不支持 FA，V 缓存会回退 f16，实际占用更高\n";
			}
			if (RoleText("lora", out string loraStr) && !string.IsNullOrEmpty(loraStr))
			{
				metaWarn += "⚠ LoRA 适配器占用未计入（按文件大小预留）\n";
			}
			string detail = metaWarn + "显存预算（公式，对齐 llama breakdown）\n"
				+ "权重(GPU): " + (gpuWeights * 0.95 / 1073741824.0).ToString("F2") + " GiB" + moeDetail + "\n"
				+ "KV(" + ck + "/" + cv + ", " + fullLayers + " 层全注意力): " + (kvBytes / 1073741824.0).ToString("F2") + " GiB"
				+ (swaKvBytes > 0.0 ? swaNote : "") + "\n"
				+ "计算图(ubatch " + ubatch.ToString("F0") + "): " + (computeBytes / 1048576.0).ToString("F0") + " MiB\n"
				+ (draftBytes > 0.0 ? "草稿模型: " + (draftBytes / 1073741824.0).ToString("F2") + " GiB\n" : "")
				+ "运行时基线: " + (runtimeBytes / 1048576.0).ToString("F0") + " MiB\n"
				+ (mmprojBytes > 0 ? "视觉编码器: " + (mmprojBytes / 1048576.0).ToString("F0") + " MiB\n" : "")
				+ "预计总占用: " + (total / 1073741824.0).ToString("F2") + " GiB\n"
				+ "可用显存: " + (avail / 1073741824.0).ToString("F2") + " GiB";
			return (total, fileBytes, kvBytes, avail, detail);
		}
		catch
		{
			return null;
		}
	}

	/// <summary>启动前的显存判断：装得下直接走，装不下才问。</summary>
	private bool ConfirmVramFit()
	{
		(double, double, double, double, string)? est = EstimateVramNeeded();
		if (!est.HasValue)
		{
			return true;
		}
		(double estBytes, double modelBytes, double kvBytes, double availBytes, string detail) = est.Value;
		bool fits = availBytes <= 0.0 || estBytes <= availBytes;
		string verdict = availBytes <= 0.0
			? "判断: 未取到显卡显存信息，无法判断"
			: (fits
				? "判断: 在可用范围内（预计 " + (estBytes / 1073741824.0).ToString("F2") + " GiB / 可用 " + (availBytes / 1073741824.0).ToString("F2") + " GiB）"
				: "判断: 超出可用范围（预计 " + (estBytes / 1073741824.0).ToString("F2") + " GiB / 可用 " + (availBytes / 1073741824.0).ToString("F2") + " GiB）");
		if (_agentConfirmMode != "")
		{
			// agent 路径：这里曾经无条件弹窗（连"装得下"也问一句），HTTP 调用方没人点按钮只能等超时。
			// 按本方法自己的口径来——装得下根本不是确认项，直接放行；只有超出可用范围才需要 confirm。
			if (fits)
			{
				Log("[Agent] 显存预算: " + verdict + "，无需确认直接放行");
				return true;
			}
			if (_agentConfirmMode == "auto")
			{
				Log("[Agent] 显存预算: " + verdict + "，已经 confirm 自动确认，仍然启动", "WARN");
				return true;
			}
			AgentSetNeedConfirm("vram", detail + "\n" + verdict + "\n重发请求带 confirm:{\"done\":true} 即超出预算仍然启动");
			Log("[Agent] 显存预算需要确认（请求未带 confirm），本次放弃启动: " + verdict, "WARN");
			return false;
		}
		System.Windows.MessageBoxResult r = System.Windows.MessageBox.Show(
			detail + "\n" + verdict + "\n\n" + (fits ? "继续启动吗？" : "仍然启动吗？"),
			fits ? "显存预算" : "显存不足",
			System.Windows.MessageBoxButton.YesNo,
			fits ? System.Windows.MessageBoxImage.Information : System.Windows.MessageBoxImage.Warning);
		return r == System.Windows.MessageBoxResult.Yes;
	}

	// qwen35（Gated Delta Net 线性注意力）部分卸载风险提示：
	// 混合 CPU/GPU 层会禁用 fused op，compute/KV 缓冲可能整段驻留显存 → OOM/崩溃。
	// 返回警告文案；非 qwen35 或全量卸载时返回 null。
	private string? Qwen35PartialOffloadWarning()
	{
		try
		{
			string? modelPath = ResolveModelPath(throwOnError: false) ?? "";
			if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
			{
				return null;
			}
			GgufArchInfo gi = ReadGgufArch(modelPath);
			if (!gi.Ok || gi.Layers <= 0 || !string.Equals(gi.Architecture, "qwen35", StringComparison.OrdinalIgnoreCase))
			{
				return null;
			}
			if (RoleText("ngl", out string ngl) && double.TryParse(ngl, out double nglV) && nglV >= 0.0 && nglV < (double)gi.Layers)
			{
				return "模型架构 " + gi.Architecture + "（Gated Delta Net 线性注意力）检测到部分卸载（--gpu-layers " + nglV.ToString("F0") + " < " + gi.Layers + " 层）。部分卸载会禁用 fused op，compute/KV 缓冲可能整段驻留显存，极易 OOM 崩溃。建议 --gpu-layers 设为 " + gi.Layers + "（全量卸载）。";
			}
			// MoE 专家卸载到 CPU（cpu_moe / n_cpu_moe）同样会破坏 fused op 的全量卸载前提
			if (RoleBool("cpu_moe"))
			{
				return "模型 " + gi.Architecture + " 需全量 GPU 卸载，--cpu-moe 会导致显存驻留/OOM，请关闭。";
			}
			if (RoleText("n_cpu_moe", out string ncm) && double.TryParse(ncm, out double ncmV) && ncmV > 0.0)
			{
				return "模型 " + gi.Architecture + " 需全量 GPU 卸载，--n-cpu-moe " + ncmV.ToString("F0") + " 会导致显存驻留/OOM，建议设为 0。";
			}
		}
		catch
		{
		}
		return null;
	}

	private string FmtCmd(List<string> cl)
	{
		if (cl.Count == 0)
		{
			return "";
		}
		// 旗标是否取值: schema 已知时以 schema 为准(值本身以 -- 开头时纯启发式必然错位)
		bool TakesValue(string flag)
		{
			string f = flag.TrimStart('-');
			ParamDefinition? d = _paramDefs?.FirstOrDefault((ParamDefinition x) => x.Flag == f
				|| x.OffFlag == f
				|| (x.Aliases != null && x.Aliases.Contains(f)));
			return d != null && d.Type != ParamType.Bool;
		}
		List<string> list = new List<string> { QA(cl[0]) };
		int num = 1;
		while (num < cl.Count)
		{
			string text = cl[num];
			string text2 = QA(text);
			bool paired = text.StartsWith("--") && num + 1 < cl.Count
				&& (TakesValue(text) || !cl[num + 1].StartsWith("--"));
			if (paired)
			{
				list.Add("    " + text2 + " " + QA(cl[num + 1]));
				num += 2;
			}
			else
			{
				list.Add("    " + text2);
				num++;
			}
		}
		return string.Join(Environment.NewLine, list);
	}

	private static string QA(string a)
	{
		// MSVCRT/CommandLineToArgvW 引号规则: 值含空白/引号时加引号;
		// 引号前的连续反斜杠翻倍并追加转义引号; 结尾引号前的反斜杠翻倍。
		// 旧实现只把 " 换成 \" —— 路径以 \ 结尾时 "D:\dir\" 的闭引号被吃掉。
		if (string.IsNullOrEmpty(a))
		{
			return "\"\"";
		}
		bool needQuote = a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
		var sb = new System.Text.StringBuilder();
		if (needQuote)
		{
			sb.Append('"');
		}
		int backslashes = 0;
		foreach (char c in a)
		{
			if (c == '\\')
			{
				backslashes++;
				sb.Append('\\');
				continue;
			}
			if (c == '"')
			{
				sb.Append('\\', backslashes * 2 + 1);
				sb.Append('"');
				backslashes = 0;
				continue;
			}
			backslashes = 0;
			sb.Append(c);
		}
		if (needQuote)
		{
			sb.Append('\\', backslashes * 2);
			sb.Append('"');
		}
		return sb.ToString();
	}

	private System.Windows.Threading.DispatcherTimer? _cmdDebounceTimer;

	private string? _pendingAutoFillPath;

	/// <summary>去抖入口: 原先每次击键都在 UI 线程做目录枚举 + GGUF 头解析(ResolveModelPath/ReadGgufArch),
	/// 网络盘/移动介质上会逐键卡顿假死。250ms 内只生效最后一次; AutoFill 的 3 次 GetFiles 一并延后。</summary>
	private void RefreshCmd()
	{
		if (_cmdDebounceTimer == null)
		{
			_cmdDebounceTimer = new System.Windows.Threading.DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(250)
			};
			_cmdDebounceTimer.Tick += delegate
			{
				_cmdDebounceTimer!.Stop();
				string? p = _pendingAutoFillPath;
				_pendingAutoFillPath = null;
				if (p != null)
				{
					AutoFill(p);
				}
				RefreshCmdNow();
			};
		}
		_cmdDebounceTimer.Stop();
		_cmdDebounceTimer.Start();
	}

	private void RefreshCmdNow()
	{
		// EvaluateDepUI 内部会改勾选状态并触发 Checked/Unchecked；此时不要递归重建命令。
		if (_inDepEval)
		{
			return;
		}
		if (_cmdEditing)
		{
			// 编辑期间不要用配置区状态覆盖用户正在改的文本；保存/取消时再刷新。
			return;
		}
		EvaluateDepUI();
		try
		{
			// baseList 严格来自配置区；自定义参数只追加在末尾，绝不参与配置参数的增删改。
			List<string> baseList = BuildCmd(includeCustomArgs: false);
			List<string> allArgs = new List<string>(baseList);
			allArgs.AddRange(_customArgs);
			_lastCmd = string.Join(" ", allArgs.Select(QA));
			CmdPreview.Text = FmtCmd(baseList);
			if (_customArgs.Count > 0)
			{
				CmdCustomPreview.Text = "# 自定义参数（橙色，追加到命令末尾）:" + Environment.NewLine
					+ "  " + string.Join(" ", _customArgs.Select(QA));
				CmdCustomPreview.Visibility = Visibility.Visible;
			}
			else
			{
				CmdCustomPreview.Text = "";
				CmdCustomPreview.Visibility = Visibility.Collapsed;
			}
			// qwen35 部分卸载风险：只显示在命令预览，不刷日志（避免每次击键刷屏）
			string? qw = Qwen35PartialOffloadWarning();
			if (qw != null)
			{
				CmdPreview.Text += Environment.NewLine + "⚠ " + qw;
			}
			UpdateParamArgLabels(_lastParamBuild);
		}
		catch (Exception ex)
		{
			_lastCmd = "";
			CmdPreview.Text = "Error:" + ex.Message;
			CmdCustomPreview.Text = "";
			CmdCustomPreview.Visibility = Visibility.Collapsed;
			UpdateParamArgLabels(null);
			LogError(ex, "命令构建失败");
		}
	}

	/// <summary>逐参数回显真实启动参数：绿色=已发射进命令行，灰色=未发射（显示的是"若启用会是什么"）。</summary>
	private void UpdateParamArgLabels(ParamBuildResult? res)
	{
		if (_paramDefs == null)
		{
			return;
		}
		foreach (KeyValuePair<string, System.Windows.Controls.TextBlock> kv in _argLabels)
		{
			ParamDefinition? d = _paramDefs.FirstOrDefault((ParamDefinition p) => p.Flag == kv.Key);
			if (d == null)
			{
				continue;
			}
			bool emitted = res != null && res.FlagArgs.ContainsKey(kv.Key);
			string args = emitted && res != null
				? string.Join(" ", res.FlagArgs[kv.Key])
				: (d.Type == ParamType.Bool
					? "--" + kv.Key
					: ("--" + kv.Key + " " + (((IParamState)this).EffectiveValue(d) ?? "").Trim()).TrimEnd());
			kv.Value.Text = args;
			kv.Value.Foreground = new SolidColorBrush(emitted
				? System.Windows.Media.Color.FromRgb(63, 185, 80)
				: System.Windows.Media.Color.FromRgb(139, 154, 169));
		}
	}

	private void RefreshCmd_Click(object s, RoutedEventArgs e)
	{
		RefreshCmdNow();
	}

	/// <summary>进入/退出命令预览编辑态。编辑只允许在基础命令后追加自定义参数。</summary>
	private void EditCmd_Click(object s, RoutedEventArgs e)
	{
		if (_cmdEditing)
		{
			ApplyCmdEdit();
			return;
		}
		try
		{
			_cmdEditBase = BuildCmd(includeCustomArgs: false);
			_cmdEditing = true;
			CmdPreview.IsReadOnly = false;
			CmdPreview.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 237, 243));
			CmdPreview.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 34));
			List<string> allArgs = new List<string>(_cmdEditBase);
			allArgs.AddRange(_customArgs);
			CmdPreview.Text = string.Join(" ", allArgs.Select(QA));
			CmdPreview.CaretIndex = CmdPreview.Text.Length;
			CmdPreview.Focus();
			CmdCustomPreview.Visibility = Visibility.Collapsed;
			BtnEditCmd.Content = "✅ 保存自定义参数";
			BtnCancelCmd.Visibility = Visibility.Visible;
		}
		catch (Exception ex)
		{
			_cmdEditing = false;
			LogError(ex, "进入命令编辑");
			ShowNotice("无法进入命令编辑: " + ex.Message, isError: true);
		}
	}

	private void CancelCmd_Click(object s, RoutedEventArgs e)
	{
		_cmdEditing = false;
		CmdPreview.IsReadOnly = true;
		CmdPreview.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(126, 231, 135));
		CmdPreview.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(13, 17, 23));
		BtnEditCmd.Content = "✏ 编辑命令（仅追加自定义参数）";
		BtnCancelCmd.Visibility = Visibility.Collapsed;
		RefreshCmdNow();
	}

	private void ApplyCmdEdit()
	{
		List<string> tokens;
		try
		{
			tokens = SplitCommandLine(CmdPreview.Text);
		}
		catch (Exception ex)
		{
			ShowNotice("命令解析失败: " + ex.Message, isError: true);
			return;
		}
		if (!TokensStartWith(tokens, _cmdEditBase))
		{
			ShowNotice(
				"不能修改或删除上方已配置的参数。\n\n" +
				"这里只允许在基础命令末尾追加自定义参数：请保留前面的配置参数不变，把新增内容写在最后。\n" +
				"配置参数请回到上方“参数配置”区勾选/修改。", isError: true);
			return;
		}
		List<string> custom = tokens.Skip(_cmdEditBase.Count).ToList();
		string? invalid = ValidateCustomArgs(custom);
		if (invalid != null)
		{
			ShowNotice(invalid, isError: true);
			return;
		}
		_customArgs = custom;
		_cmdEditing = false;
		CmdPreview.IsReadOnly = true;
		CmdPreview.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(126, 231, 135));
		CmdPreview.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(13, 17, 23));
		BtnEditCmd.Content = "✏ 编辑命令（仅追加自定义参数）";
		BtnCancelCmd.Visibility = Visibility.Collapsed;
		RefreshCmdNow();
	}

	/// <summary>自定义参数不能使用配置区已管理的旗标（含旧别名/否定旗标），防止从这里覆盖配置。</summary>
	private string? ValidateCustomArgs(List<string> args)
	{
		foreach (string token in args)
		{
			if (!token.StartsWith("--", StringComparison.Ordinal))
			{
				continue;
			}
			string name = token.Substring(2);
			int eq = name.IndexOf('=');
			if (eq >= 0)
			{
				name = name.Substring(0, eq);
			}
			foreach (ParamDefinition d in _paramDefs)
			{
				bool managed = string.Equals(d.Flag, name, StringComparison.OrdinalIgnoreCase)
					|| (d.Aliases != null && d.Aliases.Any((string a) => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)))
					|| string.Equals(d.OffFlag, name, StringComparison.OrdinalIgnoreCase);
				if (managed)
				{
					return "自定义参数不能包含 --" + name + "：该参数由上方配置区管理，请在那里勾选/修改，避免重复或冲突。";
				}
			}
		}
		return null;
	}

	private static bool TokensStartWith(List<string> tokens, List<string> prefix)
	{
		if (tokens.Count < prefix.Count)
		{
			return false;
		}
		for (int i = 0; i < prefix.Count; i++)
		{
			if (!string.Equals(tokens[i], prefix[i], StringComparison.Ordinal))
			{
				return false;
			}
		}
		return true;
	}

	/// <summary>
	/// 按 CommandLineToArgvW 规则拆分（与 QA 严格互逆）：反斜杠成对时取一半、
	/// 反斜杠+引号按奇偶决定字面引号或引号切换；引号在片段中段切换而非必须包裹整段。
	/// </summary>
	private static List<string> SplitCommandLine(string text)
	{
		List<string> result = new List<string>();
		int i = 0;
		while (i < text.Length)
		{
			while (i < text.Length && char.IsWhiteSpace(text[i]))
			{
				i++;
			}
			if (i >= text.Length)
			{
				break;
			}
			StringBuilder current = new StringBuilder();
			bool quoted = text[i] == '"';
			if (quoted)
			{
				i++;
			}
			while (i < text.Length)
			{
				char c = text[i];
				if (c == '\\')
				{
					int n = 0;
					while (i < text.Length && text[i] == '\\')
					{
						n++;
						i++;
					}
					if (i < text.Length && text[i] == '"')
					{
						// N 个反斜杠 + 引号: 偶数 → N/2 个反斜杠, 引号生效; 奇数 → N/2 个反斜杠 + 字面引号
						current.Append('\\', n / 2);
						if (n % 2 == 1)
						{
							current.Append('"');
							i++;
						}
						else
						{
							quoted = !quoted;
							i++;
						}
						continue;
					}
					current.Append('\\', n);
					continue;
				}
				if (c == '"')
				{
					quoted = !quoted;
					i++;
					continue;
				}
				if (!quoted && char.IsWhiteSpace(c))
				{
					break;
				}
				current.Append(c);
				i++;
			}
			result.Add(current.ToString());
		}
		return result;
	}

	// 重载参数配置（llama_params.yml / override 修改后即时生效，无需重启启动器）
	private void ReloadSchema_Click(object s, RoutedEventArgs e)
	{
		try
		{
			ProfileConfig snap = BuildConfig();
			ParamSchemaLoadResult r = ParamSchemaService.Load();
			_paramSchema = r;
			_paramDefs = r.Defs;
			_paramGroups = r.Groups;
			_pw.Clear();
			_pbw.Clear();
			BuildParamGroups();
			ApplyConfig(snap);
			Log("[参数] 配置已重载，来源: " + r.Source + "，参数 " + r.Defs.Count + " 项 / 组 " + r.Groups.Count + " 个");
			if (r.Errors.Count > 0 || r.Warnings.Count > 0)
			{
				ShowNotice(string.Join("\n", r.Errors.Concat(r.Warnings)), isError: true);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "重载参数配置失败");
			ShowNotice("重载失败: " + ex.Message, isError: true);
		}
	}

	private void CopyCmd_Click(object s, RoutedEventArgs e)
	{
		string text = string.IsNullOrEmpty(_lastCmd) ? CmdPreview.Text : _lastCmd;
		if (!string.IsNullOrEmpty(text))
		{
			System.Windows.Clipboard.SetText(text);
			Log("Copied");
		}
	}

	private void StartLlama_Click(object s, RoutedEventArgs e)
	{
		// 人点的按钮 = 弹窗交互模式（agent 的 confirm 模式只属于 agent 那一次调用及其转换链）
		_agentConfirmMode = "";
		_agentNeedConfirm = null;
		StartLlama();
	}

	private void StopLlama_Click(object s, RoutedEventArgs e)
	{
		if (!IsLlamaRunning())
		{
			return;
		}
		if (System.Windows.MessageBox.Show("确定要停止 Llama 服务吗？\n\n正在生成的内容会中断，模型加载/推理进度将丢失。",
			"停止 Llama", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
		{
			return;
		}
		StopLlama();
	}

	// 检测当前模型选择是否为未转换的 safetensors（目录含分片，或直接选了 .safetensors 文件）
	private string? DetectSafetensorsDir()
	{
		try
		{
			string raw = InputModelPath.Text.Trim().Trim('"');
			if (string.IsNullOrEmpty(raw))
			{
				return null;
			}
			if (Directory.Exists(raw))
			{
				return ((Directory.GetFiles(raw, "*.safetensors").Length > 0) ? raw : null);
			}
			if (File.Exists(raw) && raw.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
			{
				return Path.GetDirectoryName(raw);
			}
		}
		catch
		{
		}
		return null;
	}

	// 解压内置转换工具包(嵌入式资源 conversion_kit.zip：入口脚本+sitecustomize 垫片+conversion 包)
	private void ExtractConversionKit()
	{
		try
		{
			string? resName = null;
			foreach (string n in typeof(MainWindow).Assembly.GetManifestResourceNames())
			{
				if (n.EndsWith("conversion_kit.zip"))
				{
					resName = n;
					break;
				}
			}
			if (resName == null)
			{
				Log("[转换] 内置转换工具包缺失(打包问题)");
				return;
			}
			Directory.CreateDirectory(ToolsDir);
			string zipPath = Path.Combine(Path.GetTempPath(), "conversion_kit.zip");
			using (System.IO.Stream src = typeof(MainWindow).Assembly.GetManifestResourceStream(resName)!)
			using (FileStream dst = File.Create(zipPath))
			{
				src.CopyTo(dst);
			}
			using (System.IO.Compression.ZipArchive za = System.IO.Compression.ZipFile.OpenRead(zipPath))
			{
				int count = 0;
				foreach (System.IO.Compression.ZipArchiveEntry e in za.Entries)
				{
					if (string.IsNullOrEmpty(e.Name))
					{
						continue;
					}
					string dest = Path.Combine(ToolsDir, e.FullName.Replace('/', Path.DirectorySeparatorChar));
					Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? ".");
					using (System.IO.Stream es = e.Open())
					using (FileStream fs = File.Create(dest))
					{
						es.CopyTo(fs);
					}
					count++;
				}
				Log("[转换] 内置转换工具包已解压(" + count + " 个文件)");
			}
			try
			{
				File.Delete(zipPath);
			}
			catch
			{
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "解压内置转换工具包");
		}
	}

	private void ConvertSafetensors(string dir, string outtype, string pyExe, string pyPre, Action<string?> onDone)
	{
		string? outFile = null;
		try
		{
			string? script = FindConvertScript();
			if (script == null)
			{
				Log("[转换] 未找到 convert_hf_to_gguf.py(内置工具包解压失败)。");
				onDone(null);
				return;
			}
			double srcBytes = 0.0;
			string[] srcFiles = Directory.GetFiles(dir, "*.safetensors");
			foreach (string f in srcFiles)
			{
				srcBytes += new FileInfo(f).Length;
			}
			string dirName = dir.TrimEnd('\\', '/');
			outFile = Path.Combine(dir, Path.GetFileName(dirName) + "-" + outtype + ".gguf");
			// 已有产物需完整性校验：GGUF 魔数 + 文件大小达到源的合理比例(上次中断会留下截断文件)
			if (File.Exists(outFile))
			{
				long existLen = new FileInfo(outFile).Length;
				bool headerOk = false;
				if (existLen > 24)
				{
					try
					{
						using (FileStream fs0 = File.OpenRead(outFile))
						using (BinaryReader br0 = new BinaryReader(fs0))
						{
							headerOk = (br0.ReadInt32() == 0x46554747);
						}
					}
					catch
					{
					}
				}
				double expectFactor = ((outtype == "f16") ? 0.9 : 0.45);
				if (headerOk && existLen >= (double)srcBytes * expectFactor)
				{
					Log("[转换] 已存在有效的转换产物(" + (existLen / 1073741824.0).ToString("F1") + " GiB)，跳过转换: " + outFile);
					onDone(outFile);
					return;
				}
				Log("[转换] 检测到不完整的转换产物(" + (existLen / 1073741824.0).ToString("F1") + " GiB，疑似上次中断)，删除后重新转换");
				try
				{
					File.Delete(outFile);
				}
				catch
				{
				}
			}
			double needBytes = srcBytes * ((outtype == "f16") ? 1.05 : 0.62);
			DriveInfo di = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outFile)) ?? "C:\\");
			Log("[转换] 源 safetensors 共 " + (srcBytes / 1073741824.0).ToString("F1") + " GiB，预计需要磁盘 " + (needBytes / 1073741824.0).ToString("F1") + " GiB，" + di.Name + " 剩余 " + (di.AvailableFreeSpace / 1073741824.0).ToString("F1") + " GiB");
			if (di.AvailableFreeSpace < needBytes)
			{
				Log("[转换] 磁盘空间不足，已取消。请清理磁盘或把输出放到空间足够的分区。");
				onDone(null);
				return;
			}
			StartDetachedConversion(dir, outtype, pyExe, pyPre, script, outFile, srcBytes, onDone);
		}
		catch (Exception ex)
		{
			LogError(ex, "safetensors 自动转换");
			onDone(null);
		}
	}

	// 启动器工具目录：存放自动下载的 convert_hf_to_gguf.py 等(避免写入 Program Files 无权限)
	public string ToolsDir { get; } = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh_launcher_tools");

	private string? FindConvertScript()
	{
		string inTools = Path.Combine(ToolsDir, "convert_hf_to_gguf.py");
		if (File.Exists(inTools))
		{
			return inTools;
		}
		string llamaDir = InputLlamaDir.Text.Trim().Trim('"');
		string inLlama = Path.Combine(llamaDir, "convert_hf_to_gguf.py");
		if (File.Exists(inLlama))
		{
			return inLlama;
		}
		return null;
	}

	// 检测 python：返回 (exe, 参数前缀)。python 失败则尝试 py -3
	internal (string exe, string pre)? DetectPython()
	{
		string[][] cands = new string[2][]
		{
			new string[2] { "python", "" },
			new string[2] { "py", "-3" }
		};
		foreach (string[] cand in cands)
		{
			try
			{
				ProcessStartInfo psi = new ProcessStartInfo
				{
					FileName = cand[0],
					Arguments = ((cand[1].Length > 0) ? (cand[1] + " ") : "") + "--version",
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true,
					StandardOutputEncoding = System.Text.Encoding.UTF8,
					StandardErrorEncoding = System.Text.Encoding.UTF8
				};
				Process? p = Process.Start(psi);
				if (p == null)
				{
					continue;
				}
				string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
				p.WaitForExit(20000);
				if (p.ExitCode == 0)
				{
					Log("[环境] python 就绪: " + o.Trim());
					return (cand[0], cand[1]);
				}
			}
			catch
			{
			}
		}
		return null;
	}

	// 启动进程并实时把输出泵进日志，返回退出码。
	// 默认 30 分钟超时：python/pip 卡死时（网络异常能挂十几分钟）没有 deadline 会让整条
	// async void 链永久挂起 —— 启动按钮长灰、无取消入口，退出启动器后进程还在后台跑。
	private System.Threading.Tasks.Task<int> RunProcessWithLog(string exe, string args, string cwd, string tag, int timeoutMs = 1800000, CancellationToken ct = default)
	{
		System.Threading.Tasks.TaskCompletionSource<int> tcs = new System.Threading.Tasks.TaskCompletionSource<int>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
		try
		{
			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName = exe,
				Arguments = args,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				StandardOutputEncoding = System.Text.Encoding.UTF8,
				StandardErrorEncoding = System.Text.Encoding.UTF8
			};
			if (cwd != null)
			{
				psi.WorkingDirectory = cwd;
			}
			Process? proc = Process.Start(psi);
			if (proc == null)
			{
				tcs.TrySetResult(-1);
				return tcs.Task;
			}
			Process? p = proc;
			CancellationTokenRegistration reg = default(CancellationTokenRegistration);
			bool hasReg = false;
			if (ct.CanBeCanceled)
			{
				reg = ct.Register(delegate
				{
					try
					{
						if (IsAlive(p))
						{
							p.Kill(true);
							Log("[" + tag + "] 收到取消指令，已结束进程");
						}
					}
					catch (Exception ex)
					{
						LogError(ex, tag + " 取消时结束进程失败");
					}
				});
				hasReg = true;
			}
			System.Threading.Timer? timer = null;
			if (timeoutMs > 0)
			{
				timer = new System.Threading.Timer(delegate
				{
					try
					{
						if (IsAlive(p))
						{
							p.Kill(true);
							Log("[" + tag + "] 超过 " + (timeoutMs / 60000) + " 分钟未完成，已强制结束");
						}
					}
					catch (Exception ex)
					{
						LogError(ex, tag + " 超时强制结束失败");
					}
				}, null, timeoutMs, Timeout.Infinite);
			}
			PumpProcessStreams(p, tag + " ", delegate
			{
				int code = 0;
				try
				{
					code = p.ExitCode;
				}
				catch
				{
				}
				DisposeProc(ref p);
				timer?.Dispose();
				if (hasReg)
				{
					reg.Dispose();
				}
				tcs.TrySetResult(code);
			});
		}
		catch (Exception ex)
		{
			LogError(ex, tag + " 进程启动失败");
			tcs.TrySetResult(-1);
		}
		return tcs.Task;
	}

	// 环境自动化总入口：python 检测 → 下载转换脚本 → 安装 pip 依赖 → 转换 → 继续启动
	private async void EnsureConvertAndLaunchAsync(string dir, string outtype)
	{
		// 退出时取消整条链: pip 挂起会让启动按钮永久灰, 而进程会在启动器退出后继续跑
		_envChainCts?.Dispose();
		_envChainCts = new CancellationTokenSource();
		CancellationToken envCt = _envChainCts.Token;
		try
		{
			string? py = null;
			string pyPre = "";
			(string exe, string pre)? detected = await Task.Run(() => DetectPython());
			if (detected.HasValue)
			{
				py = detected.Value.exe;
				pyPre = detected.Value.pre;
			}
			if (py == null)
			{
				Log("[环境] 未检测到 python。请安装 Python 3.10+ 后重试: https://www.python.org/downloads/");
				try
				{
					Process.Start(new ProcessStartInfo("https://www.python.org/downloads/") { UseShellExecute = true });
				}
				catch
				{
				}
				BtnLlamaStart.IsEnabled = true;
				return;
			}
			ExtractConversionKit();
			Log("[环境] 检查/安装 python 依赖: gguf torch transformers sentencepiece (首次可能需下载数 GB，请耐心等待)");
			string mirror = " -i https://pypi.tuna.tsinghua.edu.cn/simple";
			string pipArgs = ((pyPre.Length > 0) ? (pyPre + " ") : "") + "-m pip install --disable-pip-version-check --progress-bar off gguf torch transformers sentencepiece";
			int rc = await RunProcessWithLog(py, pipArgs + mirror, null, "[pip]", 1800000, envCt);
			if (rc != 0)
			{
				Log("[环境] 清华镜像安装失败，改用官方 PyPI 重试 ...");
				rc = await RunProcessWithLog(py, pipArgs, null, "[pip]", 1800000, envCt);
			}
			if (rc != 0)
			{
				Log("[环境] python 依赖安装失败，已取消启动。请检查网络后重试。");
				BtnLlamaStart.IsEnabled = true;
				return;
			}
			Log("[环境] 依赖就绪，开始转换 safetensors → GGUF (" + outtype + ")");
			ConvertSafetensors(dir, outtype, py, pyPre, delegate (string? outFile)
			{
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
				{
					BtnLlamaStart.IsEnabled = true;
					if (string.IsNullOrEmpty(outFile))
					{
						Log("--- 转换失败，启动已取消。修复问题后重新点击启动 ---");
						return;
					}
					InputModelPath.Text = outFile;
					Log("--- 转换完成，继续启动 llama ---");
					StartLlama();
				}, Array.Empty<object>());
			});
		}
		catch (Exception ex)
		{
			LogError(ex, "自动准备转换环境");
			BtnLlamaStart.IsEnabled = true;
		}
	}

    private static readonly string Q = ((char)34).ToString();

    private System.Windows.Threading.DispatcherTimer? _convertPollTimer;

    private string? _convertLogPath;

    private long _convertLogPos;

    private string? _convertOutFile;

    private double _convertSrcBytes;

    private DateTime _convertDeadline;

    // WMI 分离启动转换：进程由 WmiPrvSE 托管、输出走文件——
    // 断开远程/关闭启动器均不中断(修复二次远程场景下转换意外退出)
    private void StartDetachedConversion(string dir, string outtype, string pyExe, string pyPre, string script, string outFile, double srcBytes, Action<string?> onDone)
    {
        if (outtype != "f16" && outtype != "f32" && outtype != "q8_0")
        {
            Log("[转换] 非法 outtype: " + outtype + "(仅支持 f16/f32/q8_0)");
            onDone(null);
            return;
        }
        string logPath = Path.Combine(dir, "llamadsh_convert.log");
        // GUID 目录内 GUID 名: 固定名在写入与 cmd 执行之间可被同用户进程改写;
        // 单独子目录避免 CleanupLauncherTemp 按通配误删正在逐行解析中的 .cmd。
        string cmdDir = Path.Combine(Path.GetTempPath(), "LlamaDSH_Launcher", "convert");
        try
        {
            Directory.CreateDirectory(cmdDir);
        }
        catch
        {
            cmdDir = Path.GetTempPath();
        }
        string cmdPath = Path.Combine(cmdDir, "convert_" + Guid.NewGuid().ToString("N") + ".cmd");
        try
        {
            File.WriteAllText(logPath, "");
        string pyCmd = Q + pyExe + Q + " " + ((pyPre.Length > 0) ? (pyPre + " ") : "") + Q + script + Q + " " + Q + dir + Q + " --outfile " + Q + outFile + Q + " --outtype " + outtype;
        // chcp 65001 + UTF-8(无 BOM): 原先 UTF-8 无 BOM 被 cmd 按 OEM(GBK) 解析, 中文路径必失效;
        // PYTHONIOENCODING/PYTHONUTF8 固定 python 输出为 UTF-8, 与轮询解码及字节记账一致。
        string cmdText = "@echo off" + Environment.NewLine
            + "chcp 65001 >nul" + Environment.NewLine
            + "set \"PYTHONIOENCODING=utf-8\"" + Environment.NewLine
            + "set \"PYTHONUTF8=1\"" + Environment.NewLine
            + "cd /d " + Q + dir + Q + Environment.NewLine
            + pyCmd + " >> " + Q + logPath + Q + " 2>&1" + Environment.NewLine
            + "echo EXITCODE:%errorlevel% >> " + Q + logPath + Q;
        File.WriteAllText(cmdPath, cmdText, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            LogError(ex, "生成转换引导脚本");
            onDone(null);
            return;
        }
        try
        {
            using (System.Management.ManagementClass mc = new System.Management.ManagementClass("Win32_Process"))
            {
                System.Management.ManagementBaseObject inParams = mc.GetMethodParameters("Create");
                inParams["CommandLine"] = "cmd.exe /c " + Q + cmdPath + Q;
                inParams["CurrentDirectory"] = dir;
                using (System.Management.ManagementClass suClass = new System.Management.ManagementClass("Win32_ProcessStartup"))
                {
                    System.Management.ManagementBaseObject su = suClass.CreateInstance();
                    su["ShowWindow"] = 0;
                    inParams["ProcessStartupInformation"] = su;
                }
                System.Management.ManagementBaseObject outParams = mc.InvokeMethod("Create", inParams, null);
                int rc = Convert.ToInt32(outParams["ReturnValue"]);
                if (rc != 0)
                {
                    Log("[转换] 分离启动失败(WMI rc=" + rc + ")");
                    onDone(null);
                    return;
                }
                // 降低转换进程优先级：转换吃 CPU/内存/IO 较重，BelowNormal 让位给
                // 机器上的其他实例(DSH/llama 等)，避免资源争抢导致其他进程异常
                try
                {
                    int childPid = Convert.ToInt32(outParams["ProcessId"]);
                    using (System.Diagnostics.Process cp = System.Diagnostics.Process.GetProcessById(childPid))
                    {
                        cp.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
                    }
                    Log("[转换] 转换进程优先级已设为 BelowNormal(减少对其他实例的影响)");
                }
                catch (Exception prioEx)
                {
                    Log("[转换] 优先级设置失败(不影响转换): " + prioEx.Message);
                }
            }
        }
        catch (Exception ex)
        {
            LogError(ex, "转换分离启动");
            onDone(null);
            return;
        }
        _convertLogPath = logPath;
        _convertLogPos = 0;
        _convertOutFile = outFile;
        _convertSrcBytes = srcBytes;
        _convertDeadline = DateTime.Now.AddHours(3);
        Log("[转换] 已分离到后台运行——断开远程/关闭启动器都不会中断转换");
        Log("[转换] 转换日志: " + logPath);
        _convertPollTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _convertPollTimer.Tick += delegate
        {
            PollDetachedConversion(srcBytes, outtype, onDone);
        };
        _convertPollTimer.Start();
    }

    private void PollDetachedConversion(double srcBytes, string outtype, Action<string?> onDone)
    {
        try
        {
            if (_convertLogPath != null && File.Exists(_convertLogPath))
            {
                using (FileStream fs = File.OpenRead(_convertLogPath))
                {
                    if (fs.Length < _convertLogPos)
                    {
                        _convertLogPos = 0;
                    }
                    if (fs.Length > _convertLogPos)
                    {
                        fs.Seek(_convertLogPos, SeekOrigin.Begin);
                        // 按真实字节记账: 原先解码后反推 UTF-8 字节数, 遇到 GBK 混入(替换符)即发散,
                        // 后续轮询错位导致日志重复/丢失。现在直接切字节到最后一个换行符。
                        using (MemoryStream ms = new MemoryStream())
                        {
                            fs.CopyTo(ms);
                            byte[] raw = ms.ToArray();
                            int lastNl = Array.LastIndexOf(raw, (byte)10);
                            if (lastNl >= 0)
                            {
                                _convertLogPos += lastNl + 1;
                                string done = Encoding.UTF8.GetString(raw, 0, lastNl + 1);
                                string[] parts = done.Split((char)10);
                                foreach (string value in parts)
                                {
                                    string v = value.TrimEnd((char)13);
                                    if (v.Length > 0)
                                    {
                                        Log("[转换] " + v);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
        }
        string? exitCodeStr = null;
        try
        {
            if (_convertLogPath != null && File.Exists(_convertLogPath))
            {
                foreach (string line in File.ReadAllLines(_convertLogPath))
                {
                    if (line.StartsWith("EXITCODE:"))
                    {
                        exitCodeStr = line.Substring("EXITCODE:".Length).Trim();
                    }
                }
            }
        }
        catch
        {
        }
        if (exitCodeStr == null && DateTime.Now < _convertDeadline)
        {
            return;
        }
        StopConvertPoll();
        if (exitCodeStr == null)
        {
            Log("[转换] 超时(3 小时)未完成，停止跟踪。转换可能仍在后台继续。");
            onDone(null);
            return;
        }
        int exitCode = -1;
        int.TryParse(exitCodeStr, out exitCode);
        bool valid = false;
        if (exitCode == 0 && _convertOutFile != null && File.Exists(_convertOutFile))
        {
            try
            {
                double expectFactor = ((outtype == "f16") ? 0.9 : 0.45);
                using (FileStream fs0 = File.OpenRead(_convertOutFile))
                using (BinaryReader br0 = new BinaryReader(fs0))
                {
                    if (br0.ReadInt32() == 0x46554747 && fs0.Length >= _convertSrcBytes * expectFactor)
                    {
                        valid = true;
                    }
                }
            }
            catch
            {
            }
        }
        if (valid)
        {
            Log("[转换] 完成: " + _convertOutFile);
            onDone(_convertOutFile);
            return;
        }
        Log("[转换] 转换失败(退出码 " + exitCode + ")");
        onDone(null);
    }

    private void StopConvertPoll()
    {
        if (_convertPollTimer != null)
        {
            _convertPollTimer.Stop();
            _convertPollTimer = null;
        }
    }

	private void StartLlama()
	{
		//IL_0224: Unknown result type (might be due to invalid IL or missing references)
		//IL_0229: Unknown result type (might be due to invalid IL or missing references)
		//IL_0242: Expected O, but got Unknown
		_llamaStartOutcome = "start_failed"; // 悲观默认: 下面每条提前 return 都是没拉起(契约 §1.2)
		// 活体接管的启动竞态窗：本方法到 _llamaProc 赋值之间若 HealthCheck 恰好 tick，
		// 别把自己正在拉起的进程当成"外部实例"接走（短抑制，失败后过期不影响后续接管）
		_llamaTakeoverSuppressUntil = Environment.TickCount64 + 15000;
		if (IsAlive(_llamaProc))
		{
			ShowNotice("Already running");
			return;
		}
		// 预检 1: 端口被占(上次会话遗留的孤儿 llama-server) → 直接启动必然 bind 失败
		int prePort;
		try { prePort = GetLlamaPort(); } catch { prePort = 1234; }
		if (ProcessHelper.FindProcessByPort(prePort).HasValue)
		{
			ShowNotice($"端口 {prePort} 已被占用（可能是遗留的或外部启动的 llama-server）。\n启动器会在几秒内自动接管它；也可手动结束后再启动。", isError: true);
			Log("[启动] 端口 " + prePort + " 已被占用, 放弃启动（等待活体接管）");
			return;
		}
		// 预检 2: 本地模型路径不存在时提前失败, 而不是等 llama 运行期报错
		try
		{
			string? preModel = ResolveModelPath(throwOnError: false);
			if (!string.IsNullOrEmpty(preModel) && !preModel.StartsWith("http", StringComparison.OrdinalIgnoreCase)
				&& !File.Exists(preModel) && !Directory.Exists(preModel))
			{
				ShowNotice("模型路径不存在: " + preModel, isError: true);
				return;
			}
		}
		catch
		{
		}
		_vramBreakerTriggered = false;
		LblVramBreaker.Text = "";
		_llamaApi?.ResetLogMachine();
		string? stDir = (ActiveEngineKind() == "llama") ? DetectSafetensorsDir() : null;
		if (stDir != null)
		{
			System.Windows.MessageBoxResult mbResult;
			if (_agentConfirmMode == "auto")
			{
				// 精度由 confirm.outtype 决定（缺省 f16），不再弹窗
				mbResult = (_agentSafetensorsOuttype == "f16") ? System.Windows.MessageBoxResult.Yes : System.Windows.MessageBoxResult.No;
				Log("[Agent] safetensors→GGUF 已经 confirm 自动确认，输出 " + _agentSafetensorsOuttype + "，继续转换链");
			}
			else if (_agentConfirmMode == "ask")
			{
				AgentSetNeedConfirm("safetensors", "检测到 safetensors 分片，需先转 GGUF。重发请求带 confirm:{\"done\":true,\"outtype\":\"f16|q8_0\"}（outtype 可省，默认 f16）; 目录: " + stDir);
				Log("[Agent] safetensors 转换需要确认（请求未带 confirm），本次放弃启动: " + stDir);
				return;
			}
			else
			{
				mbResult = System.Windows.MessageBox.Show("检测到 safetensors 分片，需转 GGUF。\n是 = F16（精度优先）  否 = Q8_0（省一半磁盘）  取消 = 放弃启动", "自动转换 safetensors → GGUF", System.Windows.MessageBoxButton.YesNoCancel, System.Windows.MessageBoxImage.Question);
			}
			if (mbResult != System.Windows.MessageBoxResult.Yes && mbResult != System.Windows.MessageBoxResult.No)
			{
				Log("--- 已取消：模型为 safetensors，未转换 ---");
				return;
			}
			string outtype = ((mbResult == System.Windows.MessageBoxResult.Yes) ? "f16" : "q8_0");
			BtnLlamaStart.IsEnabled = false;
			Log("--- 检测到 safetensors，将自动准备环境(下载脚本/安装依赖)并转换，目录: " + stDir + " ---");
			EnsureConvertAndLaunchAsync(stDir, outtype);
			_llamaStartOutcome = "converting"; // 转换在后台排上了; 真正的启动要等转换完成
			return;
		}
		List<string> list;
		try
		{
			list = BuildCmd();
			// 非 llama 引擎且配置了启动模板(WSL2/Docker/远程)时, 此处展开为最终 argv
			// （arcint Linux-only 必走模板）
			if (ActiveEngineKind() != "llama")
			{
				list = ExpandLaunchTemplate(list);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "命令构建失败");
			ShowNotice("Build failed:" + ex.Message, isError: true);
			return;
		}
		if (list.Count == 0)
		{
			ShowNotice("Empty");
			return;
		}
		// 参数依赖/校验弹窗确认（用户选择：不满足时列出并确认，而非静默剔除）
		if (_lastViolations.Count > 0)
		{
			string msg = "以下参数未通过依赖/校验检查，将被剔除：\n\n" + string.Join("\n", _lastViolations.Select((string v) => " • " + v)) + "\n\n是 = 剔除这些参数并继续启动\n否 = 取消启动";
			if (_agentConfirmMode == "auto")
			{
				Log("[Agent] 参数依赖检查已经 confirm 自动确认，剔除 " + _lastViolations.Count + " 项后继续启动", "WARN");
			}
			else if (_agentConfirmMode == "ask")
			{
				AgentSetNeedConfirm("violations", msg.Replace("\n\n是 = 剔除这些参数并继续启动\n否 = 取消启动", "\n重发请求带 confirm:{\"done\":true} 即剔除这些参数并继续启动"));
				Log("--- 启动已取消（agent 未带 confirm）：参数依赖检查未通过（" + _lastViolations.Count + " 项）---");
				return;
			}
			else if (System.Windows.MessageBox.Show(msg, "参数依赖检查", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
			{
				Log("--- 启动已取消：参数依赖检查未通过（" + _lastViolations.Count + " 项）---");
				return;
			}
			foreach (string v2 in _lastViolations)
			{
				Log("[参数] 剔除 " + v2);
			}
		}
		LogParamHints();
		if (ActiveEngineKind() == "llama" && !ConfirmVramFit())
		{
			Log("--- 启动已取消 ---");
			return;
		}
		// qwen35(Gated Delta Net) 部分卸载风险：启动前强制确认，避免 fused op 禁用导致 OOM/崩溃
		string? qw = (ActiveEngineKind() == "llama") ? Qwen35PartialOffloadWarning() : null;
		if (qw != null)
		{
			string msg = "⚠ " + qw + "\n\n是 = 仍然按当前设置启动（风险自负）\n否 = 取消启动，并把 --gpu-layers 改为全量卸载";
			if (_agentConfirmMode == "auto")
			{
				Log("[Agent] 线性注意力部分卸载风险: " + qw + " —— 已经 confirm 自动确认，按当前设置启动", "WARN");
			}
			else if (_agentConfirmMode == "ask")
			{
				AgentSetNeedConfirm("qwen35", qw + "\n重发请求带 confirm:{\"done\":true} 即按当前设置（部分卸载）仍然启动");
				Log("--- 启动已取消（agent 未带 confirm）：qwen35 部分卸载风险 ---");
				return;
			}
			else if (System.Windows.MessageBox.Show(msg, "线性注意力模型部分卸载风险", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
			{
				Log("--- 启动已取消：qwen35 部分卸载风险 ---");
				return;
			}
		}
		try
		{
			ProcessStartInfo processStartInfo = new ProcessStartInfo
			{
				FileName = list[0],
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				RedirectStandardInput = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				StandardOutputEncoding = System.Text.Encoding.UTF8,
				StandardErrorEncoding = System.Text.Encoding.UTF8
			};
			for (int num = 1; num < list.Count; num++)
			{
				processStartInfo.ArgumentList.Add(list[num]);
			}
			processStartInfo.Environment["GGML_CUDA_GRAPH_OPT"] = "1";
			_llamaProc = Process.Start(processStartInfo);
			if (_llamaProc == null)
			{
				throw new Exception("● 启动失败");
			}
			SaveState();
			_llamaStartOutcome = "started"; // 进程已拉起(是否在跑由 VerifyLlama/cli monitor 判)
		}
		catch (Exception ex2)
		{
			LogError(ex2, "Llama 启动失败");
			return;
		}
		PumpProcessStreams(_llamaProc, "[llama] ", delegate
		{
			OnLlamaDone();
		});
		BtnLlamaStart.IsEnabled = false;
		BtnLlamaStop.IsEnabled = true;
		// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
		BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
		SetLlamaStatus("● 启动中...", StatusOrange);
		Log("--- 正在启动 Llama ---\n" + string.Join(" ", list.Select(QA)));
		DispatcherTimer vt = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(3.0)
		};
		vt.Tick += delegate
		{
			vt.Stop();
			VerifyLlama();
		};
		vt.Start();
	}

	private void VerifyLlama()
	{
		if (_llamaProc != null)
		{
			if (!IsAlive(_llamaProc))
			{
				Log("Llama failed");
				DisposeProc(ref _llamaProc);
				BtnLlamaStart.IsEnabled = true;
				BtnLlamaStop.IsEnabled = false;
				// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
				BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
				SetLlamaStatus("● 启动失败", StatusRed);
				ClearStateFor("llama");
			}
			else
			{
				SetLlamaStatus("● 运行中", StatusGreen);
			}
		}
	}

	/// <summary>
	/// 退出处理的外壳：这里再抛异常会把 HealthCheck 定时器、显存熔断、退出回调全部打成
	/// 未处理异常反复刷屏(实测 InvalidOperationException 每 3 秒一次)，而且清理字段的代码
	/// 正好在抛点之后 → 引用长期指向已释放对象，状态永久中毒。兜底必须自己把引用清掉。
	/// </summary>
	private void OnLlamaDone()
	{
		try
		{
			OnLlamaDoneCore();
		}
		catch (Exception ex)
		{
			LogError(ex, "Llama 退出处理失败");
			DisposeProc(ref _llamaProc);
		}
	}

	private void OnLlamaDoneCore()
	{
		if (_llamaProc != null && !IsAlive(_llamaProc))
		{
			int exitCode = 0;
			// deadPid 安全捕获: 进程句柄已失效时 .Id 抛 InvalidOperationException("No process
			// is associated")——12-04 事故: 异常逃出退出处理 → 按钮不复位 → "停止亮着点不动"
			int deadPid = 0;
			try
			{
				deadPid = _llamaProc.Id;
			}
			catch
			{
			}
			try
			{
				exitCode = _llamaProc.ExitCode;
			}
			catch
			{
			}
			DisposeProc(ref _llamaProc);
			// 活体重接：进程死了但端口上站着"另一个"llama-server（外部工具拉起的新实例/用户
			// 手动重启）→ 不进收尾，直接把新实例接进来，面板与日志都不断档
			int? owner = ProcessHelper.FindProcessByPort(SafeLlamaPort());
			if (LiveTakeover.LlamaShouldRetakeAfterExit(deadPid, owner, owner.HasValue && LlamaPidIsServer(owner.Value)))
			{
				Log($"--- Llama 进程 {deadPid} 已退出(码 {exitCode})，端口上有新实例，活体接管 ---");
				AdoptLlamaLive(owner.Value, freshInstance: true);
				return;
			}
			StopLlamaLogTailer();
			_llamaApi?.ResetLogMachine(); // 进程退出即清采集状态, 防止"假在线"冻结数据继续进图表
			BtnLlamaStart.IsEnabled = true;
			BtnLlamaStop.IsEnabled = false;
			// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
			BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
			if (exitCode != 0)
			{
				SetLlamaStatus("● 启动失败/崩溃", StatusRed);
				// 把原因说到脸上: 光有退出码用户只能猜。日志里出现过显存分配失败就直接点名,
				// 并且附上最近一次采样的显存占用数字(非 N 卡上没有 CUDA 那种显眼报错,
				// 只有"显存只剩 XX MB"这种数字才看得出是被别的进程占满了)。
				string vramNow = "";
				List<GpuDevInfo>? gnow = _lastPerfGpus;
				if (gnow != null && gnow.Count > 0 && gnow[0].MemTotalMb > 0)
				{
					vramNow = string.Format("；最近一次采样的显存占用 {0}/{1} MB({2:F0}%)",
						(long)gnow[0].MemUsedMb, (long)gnow[0].MemTotalMb, 100.0 * gnow[0].MemUsedMb / gnow[0].MemTotalMb);
				}
				string why = "可能是显存已被别的进程占满（见监控页显存占用），或参数错误" + vramNow;
				Log("--- Llama 异常退出 (退出码 " + exitCode + ") --- " + why + " ---");
			}
			else
			{
				SetLlamaStatus("● 已停止", StatusGray);
				Log("--- Llama 已退出 ---");
			}
			ClearStateFor("llama");
		}
	}

	/// <summary>加载一次当前配置的模型，读到显存实测值就自动停止。</summary>

	private void StopLlama()
	{
		// 测试启动临时打开的 verbose 在这里统一还原，正常启动不受影响
		if (_vramTestVerboseRestore)
		{
			_vramTestVerboseRestore = false;
			if (_pbw.TryGetValue("verbose", out System.Windows.Controls.CheckBox? cbV) && cbV.IsChecked == true)
			{
				cbV.IsChecked = false;
				Log("测试结束，已关闭 --log-verbose。");
			}
		}

		if (_llamaProc == null && !IsLlamaRunning())
		{
			return;
		}
		// 抑制窗口：收尾期间端口还没释放，活体接管分支不能把"正在退出的实例"当新实例接回来
		_llamaTakeoverSuppressUntil = Environment.TickCount64 + 30000;
		StopLlamaLogTailer();
		int? pid = _llamaProc?.Id ?? ProcessHelper.FindProcessByPort(GetLlamaPort());
		Log("--- 正在停止 Llama ---");
		// 进程彻底退出前不允许再点启动，避免端口/显存还没释放就重复拉起。
		BtnLlamaStart.IsEnabled = false;
		BtnLlamaStop.IsEnabled = false;
		// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
		BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
		SetLlamaStatus("● 停止中...", StatusOrange);
		if (pid.HasValue)
		{
			// WMI 杀树可达数秒, 移出 UI 线程(后续收尾由 FinishStop 轮询驱动)
			int killPid = pid.Value;
			Task.Run(() => ProcessHelper.KillProcessTree(killPid));
		}
		DetachProc(ref _llamaProc);
		ClearStateFor("llama");
		_ = FinishStopLlamaAsync(pid);
	}

	/// <summary>等待 llama 进程和端口都真正释放后再恢复启动按钮。</summary>
	private async Task FinishStopLlamaAsync(int? pid)
	{
		try
		{
			for (int i = 0; i < 100; i++)
			{
				bool processAlive = false;
				if (pid.HasValue)
				{
					try
					{
						using Process p = Process.GetProcessById(pid.Value);
						processAlive = IsAlive(p);
					}
					catch
					{
					}
				}
				if (!processAlive && !IsLlamaRunning())
				{
					break;
				}
				await Task.Delay(200);
			}
			if (!IsLlamaRunning())
			{
				BtnLlamaStart.IsEnabled = true;
				BtnLlamaStop.IsEnabled = false;
				// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
				BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
				SetLlamaStatus("● 已停止", StatusGray);
				Log("--- Llama 已彻底停止 ---");
			}
			else
			{
				BtnLlamaStart.IsEnabled = false;
				BtnLlamaStop.IsEnabled = true;
				// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
				BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
				SetLlamaStatus("● 停止失败/仍在运行", StatusRed);
				Log("--- Llama 进程未在 20 秒内退出，启动按钮保持禁用；可再次点停止或手动结束进程 ---");
			}
			// 把权威"停了没"回填给等待中的 agent 调用(HTTP worker 线程); 手动停止路径无等待者。
			SettleStopWaiters(_llamaStopSettled, !IsLlamaRunning());
		}
		catch (Exception ex)
		{
			LogError(ex, "等待 Llama 退出");
			SettleStopWaiters(_llamaStopSettled, false);
		}
	}

	private void StartDsh_Click(object s, RoutedEventArgs e)
	{
		// 目录含引号会破坏 cmd 命令行拼接(且可被构造成注入), 提前拒绝
		string dshDirGuard = EffectiveDshDir();
		if (dshDirGuard != null && dshDirGuard.Contains('"'))
		{
			ShowNotice("DSH 目录含引号字符，无法用于命令行。", isError: true);
			return;
		}
		// 每次手动点击启动都允许重新尝试一次"链接自愈"
		_dshModuleHealTried = false;
		// 也允许就绪后重新自动开一次界面（Web 方式弹浏览器）
		_dshFrontAutoOpened = false;
		if (ShellFront)
		{
			// 桌面壳方式：本面板不启动 3080 host——壳自带 host(3090) 与崩溃监管。
			// 端口上残留的外部 DSH host 由壳的 TAKEOVER 清点同一状态根的旧持有者，面板不越权处理。
			if (ProcessHelper.FindProcessByPort(3080).HasValue)
			{
				Log("[桌面壳] 端口 3080 上有进程：壳启动后按其 TAKEOVER 语义处理同一状态根的旧 host。");
			}
			StartDshShell();
			return;
		}
		int? existing = ProcessHelper.FindProcessByPort(3080);
		if (existing.HasValue)
		{
			// 端口上有进程 ≠ 那是 DSH：无身份校验就接管，用户自己跑在 3080 的进程会被标成
			// "接管运行中"，点"停止"即被 KillProcessTree 杀掉整棵树。
			// 判定带 HTTP 指纹兜底(最多 1.2 秒)：提权运行的 DSH 读不到命令行，只按命令行匹配
			// 会把真 DSH 当成外来进程拒绝接管。
			DshIdentity.Verdict id = ProcessHelper.DshIdentityProbe(existing.Value, EffectiveDshDir());
			if (!id.Ok)
			{
				string hint = id.CommandLineReadable
					? "不会接管、也不会停止它：请自行结束该进程，或改用其它 DSH 端口。"
					: "读不到命令行通常说明 DSH 是以管理员权限启动的：请以管理员身份重新运行启动器再接管；"
					  + "如果那确实是个无关进程，请自行结束它或改用其它 DSH 端口。";
				ShowNotice($"端口 3080 已被 PID {existing.Value} 占用，但未确认它是 DSH（{id.Reason}）。\n{hint}", isError: true);
				return;
			}
			_dshRetriesLeft = 0;
			_dshProc = null;
			_dshTracker = null;
			AttachDsh(existing.Value, "检测到端口 3080 已有 DSH 在运行，直接接管", saveState: true, id);
			return;
		}
		_dshRetriesLeft = 2;
		PrepareDshThenStart();
	}

	/// <summary>独立全量重建入口（升级时跳过重建/旧产物状态的恢复手段）：若 DSH 在运行则先停止 → clean + build:lib + build:web → 兼容性检查 → 自动启动。</summary>
	private async void RebuildDsh_Click(object s, RoutedEventArgs e)
	{
		if (ComboDshMode.SelectedIndex != 0)
		{
			ShowNotice("仅本地目录模式支持重建。");
			return;
		}
		string dshDir = EffectiveDshDir();
		if (!Directory.Exists(Path.Combine(dshDir, "apps", "cli")))
		{
			ShowNotice("DSH 目录无效: " + dshDir);
			return;
		}
		string? head = null;
		try
		{
			head = DshMaintenance.GetGitHead(dshDir);
		}
		catch (Exception ex)
		{
			LogError(ex, "读取 git HEAD");
		}
		if (head == null)
		{
			ShowNotice("无法读取仓库 git HEAD，请确认是 deepseek-harness 的 git checkout。", isError: true);
			return;
		}
		string msg = "将全量重建 DSH 编译产物（clean + build:lib + build:web）\n"
				+ ((HasDsh() || ShellUp()) ? "\nDSH 正在运行（Web host / 桌面壳），会先停止。" : "")
				+ "\n重建完成后自动做兼容性检查并按所选界面方式启动。\n继续？";
		if (System.Windows.MessageBox.Show(msg, "重建 DSH", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
		{
			return;
		}
		BtnRebuildDsh.IsEnabled = false;
		try
		{
			LblDshStatus.Text = "准备重建...";
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 136, 62));
			if (HasDsh() || ShellUp())
			{
				// 桌面壳也要停：pnpm clean 会删掉壳 host 正在加载的编译产物（StopDsh 已含壳收尾）
				StopDsh();
				bool stillRunning = await Task.Run(() =>
				{
					DateTime stopDeadline = DateTime.Now.AddSeconds(20.0);
					while ((HasDsh() || ProcessHelper.FindProcessByPort(3080).HasValue || ProcessHelper.FindProcessByPort(3090).HasValue) && DateTime.Now < stopDeadline)
					{
						System.Threading.Thread.Sleep(500);
					}
					return HasDsh() || ProcessHelper.FindProcessByPort(3080).HasValue || ProcessHelper.FindProcessByPort(3090).HasValue;
				});
				if (stillRunning)
				{
					BtnRebuildDsh.IsEnabled = true;
					LblDshStatus.Text = "已停止";
					ShowNotice("DSH 未完全退出，请手动结束后再重建。", isError: true);
					return;
				}
			}
			StartDshRebuild(dshDir, head, PrepareDshThenStart);
		}
		catch (Exception ex)
		{
			// async void 未接住的异常会掀进程; 即便被全局兜底拦下, 按钮已在上面禁用且永不恢复——
			// 重建入口从此点不动直到重启启动器
			LogError(ex, "重建 DSH");
			ShowNotice("重建启动失败: " + ex.Message, isError: true);
			BtnRebuildDsh.IsEnabled = true;
		}
	}

	/// <summary>
	/// DSH 启动前的维护步骤（依据 DSH_启动操作记录_20260830.md 遗留建议）:
	/// 1) 无 host 运行时自动清理 task-board 残留锁; 2) git HEAD 变化时提示自动重建编译产物。
	/// </summary>
	private async void PrepareDshThenStart()
	{
		if (ShellFront)
		{
			// 壳方式（含「重建后自动启动」的收尾回调）：Web 预备链（残留锁/HEAD 重建检查）不适用——
			// 壳自己清点任务板并监管 host；重建过 harness 产物后同样只负责把壳拉起来。
			StartDshShell();
			return;
		}
		if (_dshPrepareBusy)
		{
			Log("[DSH] 启动前检查已在进行，忽略重复点击");
			return;
		}
		_dshPrepareBusy = true;
		bool started = false;
		// Web 方式与桌面壳互斥：壳的 3090 host 会与新起的 3080 host 顶同一张任务板，
		// 而壳的监管会把被顶掉的 host 再拉回来，形成顶班循环——先请壳退场（连带 host）。
		if (ShellUp())
		{
			Log("[桌面壳] Web 方式启动前先停止桌面壳（连带其 3090 host）");
			_dshShellStopping = true;
			_ = StopDshShell();
			_ = FinishStopShellAsync(true, webPart: true, EffectiveDshDir());
		}
		try
		{
			string dshDir = EffectiveDshDir();
			bool localMode = ComboDshMode.SelectedIndex == 0;
			bool staleLock = false;
			string? head = null;
			string? builtHead = null;
			string? builtAt = null;
			// 残留锁判定要扫端口/进程(WMI), 升级检测要跑 git: 合起来最坏好几秒,
			// 留在 UI 线程上就是"点启动整窗冻住"的直接原因。
			await Task.Run(delegate
			{
				// 壳的 kill-on-close 作业对象收尾需要一点时间：等 3090 让位，别带着旧 host 去抢任务板
				for (int w = 0; w < 30 && ProcessHelper.FindProcessByPort(3090).HasValue; w++)
				{
					System.Threading.Thread.Sleep(200);
				}
				try
				{
					staleLock = DshMaintenance.IsStaleLockPresent(3080);
				}
				catch (Exception lockEx)
				{
					Log("[DSH] 检测残留锁失败(不影响启动): " + lockEx.Message);
				}
				if (!localMode)
				{
					return;
				}
				try
				{
					head = DshMaintenance.GetGitHead(dshDir);
					(string? bh, string? ba) = DshMaintenance.LoadBuildState();
					builtHead = bh;
					builtAt = ba;
				}
				catch (Exception upEx)
				{
					Log("[DSH] 升级检测失败(不影响启动): " + upEx.Message);
				}
			});
			// 1) 残留锁: 锁存在 + 端口无监听 + 无 DSH node 进程 → 判定为未干净关闭的残留
			if (staleLock)
			{
				try
				{
					File.Delete(DshMaintenance.LockPath);
					Log("[DSH] 已自动清理残留锁: " + DshMaintenance.LockPath);
				}
				catch (Exception lockEx2)
				{
					Log("[DSH] 清理残留锁失败(不影响启动): " + lockEx2.Message);
				}
			}
			// 2) 升级检测: 仅本地目录模式(npx 安装模式无仓库可检测)
			if (localMode && head != null && builtHead != null && builtHead != head)
			{
				string msg = "检测到 DSH 仓库已升级 (基线 " + builtHead.Substring(0, 7) + " → 当前 " + head.Substring(0, 7) + ")。\n\n"
					+ "旧编译产物会导致启动失败(大面积 MISSING_EXPORT)，需要全量重建:\n"
					+ "  1/3 pnpm clean\n  2/3 pnpm build:lib\n  3/3 build:web (vite)\n\n"
					+ "是 = 现在自动重建 (后台运行，约几分钟，断开远程不中断)\n"
					+ "否 = 跳过重建直接启动 (大概率报旧产物错误)";
				if (System.Windows.MessageBox.Show(msg, "DSH 升级重建", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
				{
					StartDshRebuild(dshDir, head, PrepareDshThenStart);
					return;
				}
				Log("[DSH] 跳过重建直接启动 (上次重建基线 " + builtAt + ")，旧产物可能报错");
			}
			else if (localMode && head != null && builtHead == null)
			{
				DshMaintenance.SaveBuildState(head);
				Log("[DSH] 已记录 DSH 构建基线 HEAD " + head.Substring(0, 7) + " (之后仓库升级将提示自动重建)");
			}
			// 启动链尾: 把改名审计丢到后台(不阻塞启动; 异常在 work 内兜住, 不会抛到 UI 线程)。
			// 与 Linux _prepare_then_start 同位: 重建询问走"是"时本方法会被重建完成回调再次进入, 审计自然跟着再跑。
			AuditRenamesAsync(dshDir);
			StartDsh();
			started = true;
		}
		catch (Exception ex)
		{
			// async void 里没接住的异常会直接掀掉进程; 兜底: 检查阶段失败仍按原流程启动一次
			LogError(ex, "DSH 启动前检查异常(继续按原流程启动)");
			if (!started)
			{
				try
				{
					StartDsh();
				}
				catch (Exception ex2)
				{
					LogError(ex2, "DSH 启动兜底也失败");
				}
			}
		}
		finally
		{
			_dshPrepareBusy = false;
		}
	}

	/// <summary>把 pnpm 脚本按 &amp;&amp; 拆段并剔除启动器产物链用不到的段。
	/// 只剔除精确匹配的已知段；脚本为空/形态变化/无段可剔时返回 null，调用方整体回退原样脚本。</summary>
	private static List<string>? TrimRebuildSegments(string? script, bool trimDesktopBundle)
	{
		if (string.IsNullOrWhiteSpace(script))
		{
			return null;
		}
		List<string> keep = new();
		foreach (string raw in script.Split("&&"))
		{
			string seg = raw.Trim();
			if (seg.Length == 0)
			{
				return null;
			}
			// 只裁 Electron 桌面包打包: 启动器只运行 apps/cli 的 bin.js host + Web 前端 + Tauri 壳,
			// Electron 客户端产物无人消费。其余段一律保留——尤其 tsc -b tsconfig.client.json,
			// 它产出 lib/types/*.js|.d.ts, 而 tsdown 的运行时入口就是 lib/types(见调用处说明)。
			if (trimDesktopBundle && Regex.IsMatch(seg, @"^pnpm\s+--filter\s+@deepseek-ai/dsh-desktop\s+run\s+bundle$"))
			{
				continue;
			}
			keep.Add(seg);
		}
		return keep.Count > 0 ? keep : null;
	}

	/// <summary>
	/// DSH 编译产物全量重建: WMI 分离运行 cmd 脚本(clean → build:lib → node24 vite build)，
	/// 输出重定向到日志文件由轮询器尾随显示。断开远程/关闭启动器都不会中断重建。
	/// </summary>
	private void StartDshRebuild(string dshDir, string head, Action onDone)
	{
		try
		{
			// 重建前置闸(2026-12-09 事件汇报): 工作区有未解决合并冲突(UU/AA/DD 等)时
			// pnpm/tsc 必然踩冲突标记(package.json JSON 解析失败 → 重建 EXITCODE=1)。
			// 更新链的 pop 冲突已在 PullDsh 层拦截, 这里覆盖其余可能带冲突进重建的路径
			// (手动「🔨 重建 DSH」、Agent API、外部 git 操作留下的现场)。六个调用点都汇到这里。
			if (UpdateService.HasUnmergedFiles(dshDir, out string unmergedList))
			{
				ShowNotice("无法重建：DSH 工作区存在未解决的合并冲突：\n" + unmergedList
					+ "\n\n请先处理冲突（解决后 git add，或 git checkout HEAD -- <文件> 放弃本地版本），再重建。", isError: true);
				BtnRebuildDsh.IsEnabled = true;
				return;
			}
			string? nodeExe = Toolchain.ResolveNode24Exe();
			if (nodeExe == null)
			{
				string anyNode = Toolchain.ResolveNodeExe(require24: false) ?? "(未找到)";
				ShowNotice("未找到 node v24+（当前: " + anyNode + "）\n"
					+ "DSH 重建必须使用 node24。请安装 node24，或把它的目录加入 PATH。\n\n无法自动重建，将直接启动。");
				BtnRebuildDsh.IsEnabled = true;
				StartDsh();
				return;
			}
			string? pnpmExe = Toolchain.ResolvePnpmExe();
			if (pnpmExe == null)
			{
				ShowNotice("未找到 pnpm，请先安装（或 corepack enable）。");
				BtnRebuildDsh.IsEnabled = true;
				return;
			}
			// 每次重建用带 PID+时间的独立日志/引导文件名: 上一次重建的 cmd 还持着固定名字的
			// 文件句柄时, File.WriteAllText 会抛 IOException 让整次重建被跳过(error.log 里
			// "DSH 重建启动失败: IOException …LlamaDSH_dsh_rebuild.log" 就是这个), 结果仓库
			// 升级了却没重建。旧文件由 UpdateService.CleanupOldTemp 按通配清理。
			string stamp = Environment.ProcessId + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
			string logPath = Path.Combine(Path.GetTempPath(), "LlamaDSH_dsh_rebuild_" + stamp + ".log");
			string cmdPath = Path.Combine(Path.GetTempPath(), "LlamaDSH_dsh_rebuild_" + stamp + ".cmd");
			string nodeDir = Path.GetDirectoryName(nodeExe) ?? "";
			string pnpmDir = Path.GetDirectoryName(pnpmExe) ?? "";
			// 直接执行 build:lib 的脚本段时需要 node_modules/.bin 里的 tsx/tsdown 垫片
			string binsDir = Path.Combine(dshDir, "node_modules", ".bin");
			string pathPrefix = string.Join(";", new[] { nodeDir, pnpmDir, binsDir }.Where(delegate (string x) { return !string.IsNullOrEmpty(x); }));
			string q = "\"";
			string redirect = " >> " + q + logPath + q + " 2>&1";
			// 2/3 步按 package.json 的 build:lib:host/client 原脚本分段执行，只裁一段开销：
			//   Electron 桌面包打包 (--filter @deepseek-ai/dsh-desktop run bundle)：
			//   启动器只运行 apps/cli 的 bin.js host + Web 前端 + Tauri 壳，Electron 客户端产物无人消费。
			// build:lib:client 的第一段 tsc -b tsconfig.client.json **绝不可裁**：它不是 noEmit 类型检查，
			// 而是产出 lib/types/*.js|.d.ts，且 tsdown 的运行时入口就是 lib/types（各包 tsdown.config.ts
			// 的 entry 均为 lib/types/*.js）。裁掉后本机靠历史残留的 lib/types 看不出问题，新装机器
			// （无残留）在 tsdown 阶段直接 UNRESOLVED_ENTRY "Cannot resolve entry module
			// lib/types/index.js"（2026-11-21 用户另一台机器 0.2.2 装机重建实锤）；更隐蔽的是有残留的
			// 机器在 git 更新后会拿**旧的 lib/types** 打运行时——静默跑旧代码。tsc -b 是增量构建，
			// 日常重建秒级，只有 git 更新后才有一次全量（实测约 2 分钟，这笔钱不能省）。
			// 脚本解析失败或形态对不上就整体回退为原样 pnpm build:lib，绝不猜。
			List<string> libSegments = new();
			bool trimmedLib = false;
			try
			{
				using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dshDir, "package.json"))))
				{
					string? hostScript = doc.RootElement.TryGetProperty("scripts", out JsonElement scriptsEl)
						&& scriptsEl.TryGetProperty("build:lib:host", out JsonElement h) ? h.GetString() : null;
					string? clientScript = doc.RootElement.TryGetProperty("scripts", out JsonElement scriptsEl2)
						&& scriptsEl2.TryGetProperty("build:lib:client", out JsonElement c) ? c.GetString() : null;
					List<string>? hostSegs = TrimRebuildSegments(hostScript, trimDesktopBundle: true);
					List<string>? clientSegs = TrimRebuildSegments(clientScript, trimDesktopBundle: false);
					if (hostSegs != null && clientSegs != null)
					{
						libSegments.AddRange(hostSegs);
						libSegments.AddRange(clientSegs);
						trimmedLib = true;
					}
				}
			}
			catch (Exception scriptEx)
			{
				Log("[DSH重建] 读取 build:lib 脚本失败，按原样执行 pnpm build:lib: " + scriptEx.Message);
			}
			if (trimmedLib)
			{
				Log("[DSH重建] build:lib 精简链: 只跳过 Electron 桌面包打包；tsc -b 保留——它生成 tsdown 运行时所需的 lib/types 入口");
			}
			var cmdLines = new List<string>
			{
				"@echo off",
				// 统一重建日志为 UTF-8: cmd echo 的重定向按当前控制台码页写文件(中文 Windows=GBK),
				// 而子进程 node/vite 输出 UTF-8——两种编码混一个文件, 读取端无论按哪种解都会乱一半。
				// 脚本全文 ASCII(GBK 封包脚本教训), chcp 切换不影响解析, 只统一输出编码。
				"chcp 65001 >nul",
				"set \"PATH=" + pathPrefix + ";%PATH%\"",
				"cd /d " + q + dshDir + q,
				"echo [REBUILD] %time% 1/3 pnpm clean" + redirect,
				"call pnpm clean" + redirect,
				"if errorlevel 1 goto :fail"
			};
			if (trimmedLib)
			{
				// cmd.exe 按 cp936 解析批处理文件，而本文件是 UTF-8 无 BOM——echo 内容一律 ASCII，
				// 否则中文变乱码且 CJK 尾字节可能吞掉后续 ASCII 字节破坏 >> 重定向（见 GBK 封包脚本教训）
				cmdLines.Add("echo [REBUILD] %time% 2/3 build:lib (trimmed: skip electron bundle + client typecheck)" + redirect);
				foreach (string seg in libSegments)
				{
					cmdLines.Add("call " + seg + redirect);
					cmdLines.Add("if errorlevel 1 goto :fail");
				}
			}
			else
			{
				cmdLines.Add("echo [REBUILD] %time% 2/3 pnpm build:lib" + redirect);
				cmdLines.Add("call pnpm build:lib" + redirect);
				cmdLines.Add("if errorlevel 1 goto :fail");
			}
			cmdLines.Add("echo [REBUILD] %time% 3/3 build:web (node24 vite)" + redirect);
			cmdLines.Add("cd /d " + q + dshDir + "\\apps\\web" + q);
			cmdLines.Add(q + nodeExe + q + " node_modules\\vite\\bin\\vite.js build" + redirect);
			cmdLines.Add("if errorlevel 1 goto :fail");
			cmdLines.Add("echo [REBUILD] %time% done" + redirect);
			cmdLines.Add("echo EXITCODE:0" + redirect);
			cmdLines.Add("exit /b 0");
			cmdLines.Add(":fail");
			cmdLines.Add("echo EXITCODE:1" + redirect);
			cmdLines.Add("exit /b 1");
			string cmdText = string.Join(Environment.NewLine, cmdLines);
			File.WriteAllText(cmdPath, cmdText);
			File.WriteAllText(logPath, "");
			bool spawned = false;
			using (System.Management.ManagementClass mc = new System.Management.ManagementClass("Win32_Process"))
			{
				System.Management.ManagementBaseObject inParams = mc.GetMethodParameters("Create");
				inParams["CommandLine"] = "cmd.exe /c " + q + cmdPath + q;
				inParams["CurrentDirectory"] = dshDir;
				using (System.Management.ManagementClass suClass = new System.Management.ManagementClass("Win32_ProcessStartup"))
				{
					System.Management.ManagementBaseObject su = suClass.CreateInstance();
					su["ShowWindow"] = 0;
					try
					{
						System.Collections.IDictionary envVars = Environment.GetEnvironmentVariables();
						string[] envArray = new string[envVars.Count];
						int envIndex = 0;
						foreach (System.Collections.DictionaryEntry entry in envVars)
						{
							if (entry.Key == null || entry.Value == null) continue;
							if (string.Equals((string)entry.Key, "__COMPAT_LAYER", StringComparison.OrdinalIgnoreCase)) continue;
							envArray[envIndex++] = entry.Key + "=" + entry.Value;
						}
						Array.Resize(ref envArray, envIndex);
						su["EnvironmentVariables"] = envArray;
					}
					catch
					{
					}
					inParams["ProcessStartupInformation"] = su;
				}
				System.Management.ManagementBaseObject outParams = mc.InvokeMethod("Create", inParams, null);
				int rc = Convert.ToInt32(outParams["ReturnValue"]);
				if (rc != 0)
				{
					Log("[DSH重建] 分离启动失败(WMI rc=" + rc + ")，放弃重建直接启动");
					BtnRebuildDsh.IsEnabled = true;
					StartDsh();
					return;
				}
				spawned = true;
				try
				{
					int childPid = Convert.ToInt32(outParams["ProcessId"]);
					using (System.Diagnostics.Process cp = System.Diagnostics.Process.GetProcessById(childPid))
					{
						cp.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
					}
					Log("[DSH重建] 重建进程优先级 BelowNormal(减少对其他实例的影响)");
				}
				catch
				{
				}
			}
			if (!spawned)
			{
				StartDsh();
				return;
			}
			_dshRebuildLogPath = logPath;
			_dshRebuildLogPos = 0;
			_dshRebuildHead = head;
			_dshRebuildDone = onDone;
			_dshRebuildDeadline = DateTime.Now.AddMinutes(30.0);
			_dshRebuildDir = dshDir;
			BtnDshStart.IsEnabled = false;
			BtnDshStop.IsEnabled = false;
			BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
			LblDshStatus.Text = "Rebuilding...";
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 136, 62));
			Log("--- 检测到 DSH 仓库升级，开始后台重建 (clean + build:lib + build:web) ---");
			Log("[DSH重建] 日志: " + logPath);
			_dshRebuildTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromSeconds(2.0)
			};
			_dshRebuildTimer.Tick += delegate
			{
				PollDshRebuild();
			};
			_dshRebuildTimer.Start();
		}
		catch (Exception ex)
		{
			LogError(ex, "DSH 重建启动失败");
			BtnRebuildDsh.IsEnabled = true;
			StartDsh();
		}
	}

	private void StopDshRebuildTimer()
	{
		_dshRebuildTimer?.Stop();
		_dshRebuildTimer = null;
	}

	private void PollDshRebuild()
	{
		try
		{
			string? exitCode = null;
			if (File.Exists(_dshRebuildLogPath))
			{
				using (FileStream fs = new FileStream(_dshRebuildLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				{
					if (fs.Length < _dshRebuildLogPos)
					{
						_dshRebuildLogPos = 0;
					}
					if (fs.Length > _dshRebuildLogPos)
					{
						fs.Seek(_dshRebuildLogPos, SeekOrigin.Begin);
						using (StreamReader sr = new StreamReader(fs))
						{
							string chunk = sr.ReadToEnd();
							_dshRebuildLogPos = fs.Length;
							string[] lines = chunk.Replace("\r\n", "\n").Split('\n');
							string[] array = lines;
							foreach (string line in array)
							{
								string t = line.TrimEnd();
								if (t.Length <= 0)
								{
									continue;
								}
								if (t.StartsWith("EXITCODE:", StringComparison.Ordinal))
								{
									// 结束标记在增量块里顺手取走: 以前每 2 秒还要把整份构建日志
									// 重读一遍找它, 几 MB 的 vite 输出足以把 UI 线程卡住
									exitCode = t.Substring(9).Trim();
									continue;
								}
								Log("[DSH重建] " + ((t.Length > 300) ? (t.Substring(0, 300) + "…") : t));
							}
						}
					}
				}
				if (exitCode != null)
				{
					StopDshRebuildTimer();
					BtnDshStart.IsEnabled = true;
					BtnRebuildDsh.IsEnabled = true;
					BtnDshStop.IsEnabled = false;
					BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
					if (exitCode == "0")
					{
						// 阶段4：产物必须真的带着那两处防线，否则不记基线、也不启动 DSH。
						Action? done = _dshRebuildDone;
						_dshRebuildDone = null;
						string rebuildDir = _dshRebuildDir;
						string rebuildHead = _dshRebuildHead;
						Log("--- [DSH重建] ✅ 重建完成，校验产物中的本地内核补丁 ...");
						_ = FinishRebuildAfterPatchCheckAsync(rebuildDir, rebuildHead, done);
					}
					else
					{
						Log("--- [DSH重建] ❌ 重建失败 (EXITCODE=1)，请查看上方日志 ---");
						LblDshStatus.Text = "Rebuild failed";
						LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 81, 73));
						ShowNotice("DSH 重建失败，详见日志。", isError: true);
					}
					return;
				}
			}
			if (DateTime.Now > _dshRebuildDeadline)
			{
				StopDshRebuildTimer();
				BtnDshStart.IsEnabled = true;
				BtnRebuildDsh.IsEnabled = true;
				Log("[DSH重建] ⚠ 等待超时(30分钟)，停止监视。重建进程仍在后台运行，完成后可直接再点启动。");
			}
		}
		catch (Exception ex2)
		{
			LogError(ex2, "DSH 重建轮询");
		}
	}

	/// <summary>
	/// 重建完成后先断言产物确实带着本地内核补丁，再记基线并进入兼容性检查。
	/// 断言失败即不启动 DSH：缺防线的构建会静默退化（模型把工具调用写成正文而无人拦截），比停机更难查。
	/// </summary>
	private async Task FinishRebuildAfterPatchCheckAsync(string dir, string head, Action? done)
	{
		try
		{
			LocalPatchGuard.PatchResult patched = await Task.Run(delegate
			{
				return LocalPatchGuard.Verify(dir, buildStage: true);
			});
			if (!patched.Ok)
			{
				LblDshStatus.Text = "Patch check failed";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 81, 73));
				Log("--- [DSH重建] ❌ 产物缺少本地内核补丁（阶段4）:\n" + patched);
				ShowNotice("重建产物缺少本地内核补丁，未启动 DSH。修好补丁后重新重建；详情见日志。", isError: true);
				return;
			}
			DshMaintenance.SaveBuildState(head);
			Log("--- [DSH重建] ✅ 产物已带本地内核补丁，基线更新为 " + head.Substring(0, 7) + "，继续启动 DSH ---");
			LblDshStatus.Text = "Stopped";
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(63, 185, 80));
			await CompleteRebuildWithCompatAsync(done);
		}
		catch (Exception ex)
		{
			LogError(ex, "重建后补丁校验");
			// 收尾异常也要把界面从"重建中"解锁：重建监视计时器最长要 30 分钟才兜底放行
			try
			{
				StopDshRebuildTimer();
				BtnDshStart.IsEnabled = true;
				BtnRebuildDsh.IsEnabled = true;
				LblDshStatus.Text = "● 重建收尾异常";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
				Log("[DSH重建] 收尾异常已中止，按钮已恢复；可重新点「🔨 重建 DSH」或直接「▶ 启动 DSH」。");
			}
			catch (Exception ex2)
			{
				LogError(ex2, "重建后补丁校验(恢复 UI)");
			}
		}
	}

	private void StopDsh_Click(object s, RoutedEventArgs e)
	{
		// 停止按钮不按界面方式挑对象：Web host 与桌面壳，在场的一律停掉
		bool webUp = HasDsh() || ProcessHelper.FindProcessByPort(3080).HasValue;
		bool shellUp = ShellUp();
		if (!webUp && !shellUp)
		{
			return;
		}
		string what = (webUp && shellUp) ? "DSH（Web host 与桌面壳都在运行）"
			: (shellUp ? "桌面壳（连同它的 3090 host）" : "DSH Web");
		if (System.Windows.MessageBox.Show($"确定要停止 {what} 吗？\n\n正在运行的任务/会话会中断。",
			"停止 DSH", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
		{
			return;
		}
		StopDsh();
	}

	private volatile bool _llamaRestartBusy;
	private volatile bool _dshRestartBusy;

	/// <summary>「⟳ 重启 Llama」：运行中先走完整停止链路（杀树 + FinishStopLlamaAsync 确认彻底退出，
	/// 经停止等待者 TCS 拿权威下场），确认停止后再按当前参数启动；未运行时等同于启动。
	/// 重启期间三个按钮全禁用，防止连点/并发启动。</summary>
	private async void RestartLlama_Click(object s, RoutedEventArgs e)
	{
		if (_llamaRestartBusy)
		{
			return;
		}
		_agentConfirmMode = ""; // 手动重启 = 弹窗交互模式
		_agentNeedConfirm = null;
		_llamaRestartBusy = true;
		BtnLlamaStart.IsEnabled = false;
		BtnLlamaStop.IsEnabled = false;
		BtnLlamaRestart.IsEnabled = false;
		SetLlamaStatus("● 重启中…", StatusOrange);
		try
		{
			if (IsLlamaRunning())
			{
				Log("--- [重启] 停止 Llama（等待彻底退出）…");
				var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				_llamaStopSettled.Enqueue(tcs);
				StopLlama();
				// 超时兜底: StopLlama 存在「进程恰在检查与停止之间自行退出」的早退分支
				// (5468: _llamaProc==null && !IsLlamaRunning → return 不结算等待者)——无界等待
				// 会让重启永久卡死。超时后重探真实状态: 已消失=重启目标已达成, 继续启动。
				bool stopped;
				try
				{
					stopped = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(25));
				}
				catch (TimeoutException)
				{
					stopped = !IsLlamaRunning();
				}
				if (!stopped)
				{
					// FinishStopLlamaAsync 已把按钮恢复成"仍在运行"态，这里只留痕
					Log("--- [重启] Llama 未能在 20 秒内退出，已取消重启（可再次点停止后重启）---");
					SetLlamaStatus("● 停止失败/仍在运行", StatusRed);
					return;
				}
			}
			Log("--- [重启] 启动 Llama …");
			StartLlama();
		}
		catch (Exception ex)
		{
			LogError(ex, "重启 Llama");
		}
		finally
		{
			_llamaRestartBusy = false;
		}
	}

	/// <summary>「⟳ 重启 DSH」：Web host 与桌面壳在场的一律停掉（等待确认彻底退出）后按当前
	/// 界面方式（🖥 桌面壳 / 🌐 Web）重新拉起；未运行时等同于启动。重建进行中拒绝（按钮镜像互斥）。</summary>
	private async void RestartDsh_Click(object s, RoutedEventArgs e)
	{
		if (_dshRestartBusy)
		{
			return;
		}
		_dshRestartBusy = true;
		BtnDshStart.IsEnabled = false;
		BtnDshStop.IsEnabled = false;
		BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
		BtnDshRestart.IsEnabled = false;
		LblDshStatus.Text = "● 重启中…";
		LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 136, 62));
		try
		{
			bool webUp = HasDsh() || ProcessHelper.FindProcessByPort(3080).HasValue;
			bool shellUp = ShellUp();
			if (webUp || shellUp)
			{
				string what = (webUp && shellUp) ? "DSH（Web host 与桌面壳）" : (shellUp ? "桌面壳（连同 3090 host）" : "DSH Web");
				Log("--- [重启] 停止 " + what + "（等待彻底退出）…");
				var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				_dshStopSettled.Enqueue(tcs);
				StopDsh();
				// 超时兜底: handler 检查在场与 StopDsh 内部重探之间存在竞态——两样都恰好消失时
				// StopDsh 直接 return 不结算等待者(无界等待=重启永久卡死)。超时后重探: 都不在了
				// =重启目标已达成, 继续启动; 仍有残留才取消。
				bool stopped;
				try
				{
					stopped = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(40));
				}
				catch (TimeoutException)
				{
					stopped = !(HasDsh() || ProcessHelper.FindProcessByPort(3080).HasValue || ShellUp());
				}
				if (!stopped)
				{
					Log("--- [重启] DSH 未能在 30 秒内退出，已取消重启（可再次点停止后重启）---");
					LblDshStatus.Text = "● 停止失败/仍在运行";
					return;
				}
			}
			Log("--- [重启] 启动 DSH …");
			StartDsh();
		}
		catch (Exception ex)
		{
			LogError(ex, "重启 DSH");
		}
		finally
		{
			_dshRestartBusy = false;
		}
	}

	// ==================== 🌐 局域网共享（llama.cpp --host 0.0.0.0 + --api-key 的快捷层） ====================
	// 语义全部落在既有参数管道上（host/port/api-key 三个参数随方案持久化、BuildCmd/预览自动跟随），
	// 这里只是运行环境页的一键快捷方式：host=0.0.0.0（llama.cpp 官方局域网共享做法，默认 127.0.0.1 仅本机）
	// + 可选 API 密钥（--api-key，官方文档对暴露场景的推荐保护）。

	private bool _syncingLanKey;

	/// <summary>host 参数当前是否已共享：已勾选且值为 0.0.0.0。</summary>
	private bool LanSharedNow()
	{
		ParamDefinition? d = RoleDef("host");
		if (d == null || !_pw.TryGetValue(d.Flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) p))
		{
			return false;
		}
		return p.Item1.IsChecked == true && p.Item2 is System.Windows.Controls.TextBox t && t.Text.Trim() == "0.0.0.0";
	}

	private void LanShareToggle_Click(object s, RoutedEventArgs e)
	{
		ParamDefinition? d = RoleDef("host");
		if (d == null || !_pw.TryGetValue(d.Flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) p)
			|| p.Item2 is not System.Windows.Controls.TextBox tb)
		{
			ShowNotice("参数面板缺 host 参数（llama_params.yml 版本过旧），无法切换。", isError: true);
			return;
		}
		bool turnOn = !LanSharedNow();
		// 勾选/文本赋值会触发参数控件自身的 TextChanged/Checked → RefreshCmd，命令预览自动跟随
		if (turnOn)
		{
			p.Item1.IsChecked = true;
			tb.Text = "0.0.0.0";
			Log("--- [局域网] 已共享 llama API（--host 0.0.0.0）。同网段设备用 http://<本机IP>:" + GetLlamaPort() + " 访问（OpenAI 兼容 /v1）；建议设置 API 密钥 ---");
			if (IsLlamaRunning())
			{
				ShowNotice("已共享，重启 Llama 生效。务必设置 API 密钥。");
			}
		}
		else
		{
			p.Item1.IsChecked = true;
			tb.Text = "127.0.0.1";
			Log("--- [局域网] 已恢复仅本机访问（127.0.0.1）---");
			if (IsLlamaRunning())
			{
				ShowNotice("已恢复仅本机访问，重启 Llama 后生效。");
			}
		}
		SyncLanPanel();
	}

	private void LanApiKey_TextChanged(object s, System.Windows.Controls.TextChangedEventArgs e)
	{
		if (_syncingLanKey)
		{
			return;
		}
		ParamDefinition? d = _paramDefs.FirstOrDefault((ParamDefinition x) => x.Flag == "api-key");
		if (d == null || !_pw.TryGetValue(d.Flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) p))
		{
			return;
		}
		_syncingLanKey = true;
		try
		{
			// 空值 = 取消勾选（不再发射 --api-key）；有值 = 勾选并镜像进参数控件
			p.Item1.IsChecked = InputLanApiKey.Text.Length > 0;
			if (p.Item2 is System.Windows.Controls.TextBox t && t.Text != InputLanApiKey.Text)
			{
				t.Text = InputLanApiKey.Text;
			}
		}
		finally
		{
			_syncingLanKey = false;
		}
	}

	/// <summary>按钮/密钥镜像/提示行与参数现状对齐。UI 线程调用；切到运行环境页、切换方案、
	/// 点共享按钮时触发。</summary>
	private void SyncLanPanel()
	{
		bool shared = LanSharedNow();
		BtnLanShare.Content = shared ? "⏹ 停止共享" : "🌐 共享到局域网";
		BtnLanShare.Background = new SolidColorBrush(shared ? Color.FromRgb(0xda, 0x36, 0x33) : Color.FromRgb(0x1f, 0x6f, 0xeb));
		string key = "";
		ParamDefinition? kd = _paramDefs.FirstOrDefault((ParamDefinition x) => x.Flag == "api-key");
		if (kd != null && _pw.TryGetValue(kd.Flag, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) kp)
			&& kp.Item2 is System.Windows.Controls.TextBox kt && kp.Item1.IsChecked == true)
		{
			key = kt.Text;
		}
		_syncingLanKey = true;
		try
		{
			if (InputLanApiKey.Text != key)
			{
				InputLanApiKey.Text = key;
			}
		}
		finally
		{
			_syncingLanKey = false;
		}
		int port = GetLlamaPort();
		string ip = LanIPv4() ?? "127.0.0.1";
		if (shared)
		{
			LblLanHint.Text = "✅ 已共享（重启 Llama 后生效）：局域网设备用 http://" + ip + ":" + port
				+ "/v1 （OpenAI 兼容）访问"
				+ (key.Length == 0
					? "；⚠ 未设 API 密钥——同网段任何设备无需认证即可调用，建议上方填写"
					: "；已启用 API 密钥认证");
			LblLanHint.Foreground = new SolidColorBrush(key.Length == 0 ? Color.FromRgb(0xf0, 0xa0, 0x4e) : Color.FromRgb(0x4a, 0xde, 0x80));
		}
		else
		{
			LblLanHint.Text = "当前仅本机可访问（http://127.0.0.1:" + port + "）。点右上「共享到局域网」= llama.cpp --host 0.0.0.0（重启 Llama 后生效）";
			LblLanHint.Foreground = new SolidColorBrush(Color.FromRgb(0x9a, 0xa7, 0xb3));
		}
	}

	/// <summary>本机主用 IPv4（非环回）；取不到返回 null（提示行回退 127.0.0.1 字样）。</summary>
	private static string? LanIPv4()
	{
		try
		{
			foreach (System.Net.IPAddress addr in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()))
			{
				if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
					&& !System.Net.IPAddress.Loopback.Equals(addr))
				{
					return addr.ToString();
				}
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>llama.cpp 报告 "failed to fit params" 时提示用户：当前参数实际已超出可用显存。</summary>
	// llama-server 0.7 显存汇总行的实测值（对齐 ollama 的日志解析方式）：
	// 启动后展示 llama 实际计算的 breakdown，与启动前预估形成对照
	private double _obsModelMiB = -1.0;
	private double _obsKvMiB = -1.0;
	private double _obsRsMiB = -1.0;
	private double _obsComputeMiB = -1.0;
	private bool _obsLogged;

	private void NoteLlamaMemoryLine(string text)
	{
		// llama 自己说"适配不下"时，说明当前参数已超出可用显存，静态占用再好看也没用。
		if (text.Contains("failed to fit params", StringComparison.OrdinalIgnoreCase))
		{
			Log("[显存] llama 报告无法把参数适配进可用显存（failed to fit params）：实际上已经超了，建议调小 ubatch 或把更多专家放到 CPU");
		}
		// buffer 汇总行解析（ollama 同款思路：从日志读取 llama 实际计算结果）
		double mib = -1.0;
		bool model = text.Contains(" model buffer size = ", StringComparison.Ordinal);
		bool kv = text.Contains(" KV buffer size = ", StringComparison.Ordinal);
		bool rs = text.Contains(" RS buffer size = ", StringComparison.Ordinal);
		bool compute = text.Contains(" compute buffer size = ", StringComparison.Ordinal);
		if (model || kv || rs || compute)
		{
			int eq = text.LastIndexOf("= ", StringComparison.Ordinal);
			if (eq >= 0 && double.TryParse(text.Substring(eq + 2).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out mib) && mib >= 0.0)
			{
				// 排除 CPU/host 侧缓冲（CPU_*/..._Host/CPU_REPACK/BLAS），只统计设备显存
				bool hostSide = text.Contains("_Host ", StringComparison.Ordinal)
					|| text.Contains("CPU_", StringComparison.Ordinal)
					|| text.Contains("CPU model", StringComparison.Ordinal)
					|| text.Contains("BLAS", StringComparison.Ordinal);
				if (!hostSide)
				{
					if (model) _obsModelMiB = mib;
					else if (kv) _obsKvMiB = mib;
					else if (rs) _obsRsMiB = mib;
					else if (compute) _obsComputeMiB = mib;
				}
			}
			return;
		}
		// 四段齐了（compute 通常最后 reserve）→ 输出实测对照
		if (!_obsLogged && _obsModelMiB >= 0.0 && _obsComputeMiB >= 0.0)
		{
			_obsLogged = true;
			double sum = Math.Max(0.0, _obsModelMiB) + Math.Max(0.0, _obsKvMiB) + Math.Max(0.0, _obsRsMiB) + Math.Max(0.0, _obsComputeMiB);
			Log(string.Format("[显存实测] llama 实际分配: 权重 {0:F0} + KV {1:F0} + RS {2:F0} + 计算图 {3:F0} = {4:F2} GiB（可与启动前预估对照）",
				_obsModelMiB, _obsKvMiB, _obsRsMiB, _obsComputeMiB, sum / 1024.0));
		}
	}

	/// <summary>启动日志里是否出现模块缺失（pnpm workspace 链接悬空的典型症状）。</summary>
	private bool DshBootLogHasModuleMissing()
	{
		try
		{
			if (_dshBootLogPath == null || !File.Exists(_dshBootLogPath))
			{
				return false;
			}
			return File.ReadAllText(_dshBootLogPath).Contains("ERR_MODULE_NOT_FOUND", StringComparison.Ordinal);
		}
		catch
		{
			return false;
		}
	}

	private void StartDsh()
	{
		_dshStartOutcome = "start_failed"; // 悲观默认: 下面每条提前 return / catch 都是没拉起(契约 §1.2)
		if (HasDsh())
		{
			ShowNotice("Already running");
			return;
		}
		try
		{
			string text2;
			string text3;
			string dshDir = "";
			if (ComboDshMode.SelectedIndex == 0)
			{
				dshDir = EffectiveDshDir();
				if (string.IsNullOrEmpty(dshDir))
				{
					ShowNotice("未找到 DSH 安装目录。\n\n请点“🔍 自动检索”或手动选择 deepseek-harness 目录。", isError: true);
					return;
				}
				text3 = ((File.Exists(Path.Combine(dshDir, "apps", "cli", "lib", "bin.js")) && _dshRetriesLeft > 0) ? "compiled-js" : "compiled-tsx");
			}
			else
			{
				text3 = "npx";
			}
			if (ComboDshMode.SelectedIndex == 0)
			{
				if (Toolchain.ResolveNode24Exe() == null)
				{
					string anyNode = Toolchain.ResolveNodeExe(require24: false) ?? "(未找到)";
					ShowNotice("未找到 node v24+（当前: " + anyNode + "）。\n\n"
						+ "DSH 必须使用 node24。请安装 node24 或把它的目录加入 PATH；也可点“🔍 自动检索”确认目录。", isError: true);
					return;
				}
				if (text3 == "compiled-tsx" && Toolchain.ResolvePnpmExe() == null)
				{
					ShowNotice("编译产物不存在，需要 pnpm 以 compiled-tsx 方式启动，但未找到 pnpm。\n\n"
						+ "请安装 pnpm（或 corepack enable）后重试。", isError: true);
					return;
				}
			}
			BtnDshStart.IsEnabled = false;
			BtnDshStop.IsEnabled = true;
			BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
			LblDshStatus.Text = "Starting...";
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 136, 62));
				// 优先：WMI 分离启动。进程由 WmiPrvSE.exe 服务拉起，与启动器无进程亲缘，
				// 可绕过杀软对"启动器直接派生 node"的行为拦截
				//（症状：终端/脚本里启动一切正常，启动器里 100% 报 ERR_MODULE_NOT_FOUND）
			// 管理员提权启动（runas 静默提权）：子进程拿到 admin 令牌 + 高完整性，可读游戏内存。
			// WMI 分离路径不能用于提权（Win32_Process.Create 继承调用者非提权上下文），故走 ShellExecute runas；
			// 提权失败不静默回退普通启动——那会让管理员模式名存实亡。
			string? nodeExe = Toolchain.ResolveNode24Exe();
			string? pnpmExe = Toolchain.ResolvePnpmExe();
			string nodeCmd = string.IsNullOrEmpty(nodeExe) ? "node" : "\"" + nodeExe + "\"";
			string pnpmCmd = string.IsNullOrEmpty(pnpmExe) ? "pnpm" : "\"" + pnpmExe + "\"";
			if (ChkDshAdmin.IsChecked == true)
			{
				// --no-open：不再由 DSH 自动弹系统浏览器；默认界面入口改为桌面壳（就绪后自动拉起）
				string innerCmd = ((ComboDshMode.SelectedIndex == 0) ? (((text3 == "compiled-js") ? nodeCmd + " apps/cli/lib/bin.js web --no-open" : pnpmCmd + " dsh web --no-open")) : "npx --yes @deepseek-ai/dsh web --no-open");
				if (TryStartDshElevated(dshDir, innerCmd))
				{
					_dshProc = null;
					_dshTracker = null;
					_dshVerifyDeadline = DateTime.Now.AddSeconds(30.0);
					Log("--- 正在启动 DSH (" + text3 + " · 管理员提权" + (InstallScope.IsUserScoped ? "，用户级安装" : "")
						+ "；本机 UAC: " + InstallScope.UacFact + "；程序目录可写: " + InstallScope.WritabilityLabel + ") ---");
					_dshStartOutcome = "started";
					StartDshVerifyLoop();
					return;
				}
				BtnDshStart.IsEnabled = true;
				BtnDshStop.IsEnabled = false;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = "● 启动失败";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
				ClearStateFor("dsh");
				return;
			}
			_dshAdminMode = false; // 非管理员路径（WMI 分离 / 直接启动）
			if (ComboDshMode.SelectedIndex == 0 && TryStartDshDetached(dshDir, text3))
			{
				_dshProc = null;
				_dshTracker = null;
				_dshVerifyDeadline = DateTime.Now.AddSeconds(30.0);
				Log("--- 正在启动 DSH (" + text3 + " · 分离模式) ---");
				_dshStartOutcome = "started";
				StartDshVerifyLoop();
				return;
			}
			StopDshLogTailer();
			if (ComboDshMode.SelectedIndex == 0)
			{
				if (text3 == "compiled-js")
				{
					text2 = "cd /d \"" + dshDir + "\" && " + nodeCmd + " apps/cli/lib/bin.js web --no-open";
				}
				else
				{
					if (File.Exists(Path.Combine(dshDir, "apps", "cli", "lib", "bin.js")))
					{
						Log("--- 编译版连续启动失败，本次回退到 pnpm dsh web ---");
					}
					text2 = "cd /d \"" + dshDir + "\" && " + pnpmCmd + " dsh web --no-open";
				}
			}
			else
			{
				text2 = "npx --yes @deepseek-ai/dsh web --no-open";
			}
			// 普通启动路径也把 DSH 的 stdout 重定向到 boot log(与 WMI/提权路径、Linux _spawn 同口径):
			// `dsh web: …?token=…` 横幅是令牌唯一落盘处, DshWebUrl 从这里取令牌(见 DshBootLog)。
			// 管道保留不动: cmd 退出 → 泵 EOF → OnDshDone 的退出检测不变; 界面日志改由文件尾随供给
			// (与另两条启动路径同款)。截断失败不拦启动: 解析取"最后一条"横幅, 残留旧横幅不会被误取。
			string normalBootLog = Path.Combine(Path.GetTempPath(), "LlamaDSH_dsh_boot.log");
			try
			{
				File.WriteAllText(normalBootLog, "");
			}
			catch
			{
			}
			_dshBootLogPath = normalBootLog;
			text2 += " >> \"" + normalBootLog + "\" 2>&1";
			ProcessStartInfo startInfo = new ProcessStartInfo
			{
				FileName = "cmd.exe",
				Arguments = "/c " + text2,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				RedirectStandardInput = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				StandardOutputEncoding = System.Text.Encoding.UTF8,
				StandardErrorEncoding = System.Text.Encoding.UTF8
			};
			Toolchain.AugmentPath(startInfo);
			_dshProc = Process.Start(startInfo);
			if (_dshProc == null)
			{
				throw new Exception("● 启动失败");
			}
			_dshBootLogOwned = true;   // 这个 DSH 的横幅会写进 boot log → 令牌可取(见 DshWebUrl)
			StartDshLogTailer(normalBootLog);
			SaveState();
			PumpProcessStreams(_dshProc, "[dsh] ", delegate
			{
				OnDshDone();
			});
			Log("--- 正在启动 DSH (" + text3 + ") ---");
			_dshStartOutcome = "started";
			DispatcherTimer dispatcherTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromSeconds(3.0)
			};
			dispatcherTimer.Tick += delegate
			{
				dispatcherTimer.Stop();
				VerifyDsh();
			};
			dispatcherTimer.Start();
		}
		catch (Exception ex)
		{
			LogError(ex, "DSH 启动失败");
			BtnDshStart.IsEnabled = true;
			BtnDshStop.IsEnabled = false;
			BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
		}
	}

		// 通过 WMI Win32_Process.Create 分离启动 DSH：父进程是 WmiPrvSE.exe（WMI 服务宿主），
	// 与启动器完全无亲缘；node 输出重定向到日志文件，由启动器尾随显示
	private bool TryStartDshDetached(string dshDir, string modeLabel)
	{
		try
		{
			string? detNode = Toolchain.ResolveNode24Exe();
			string? detPnpm = Toolchain.ResolvePnpmExe();
			string detNodeCmd = string.IsNullOrEmpty(detNode) ? "node" : "\"" + detNode + "\"";
			string detPnpmCmd = string.IsNullOrEmpty(detPnpm) ? "pnpm" : "\"" + detPnpm + "\"";
			string text = ((modeLabel == "compiled-js") ? detNodeCmd + " apps/cli/lib/bin.js web --no-open" : detPnpmCmd + " dsh web --no-open");
			string text2 = Path.Combine(Path.GetTempPath(), "LlamaDSH_dsh_boot.log");
			try
			{
				File.WriteAllText(text2, "");
			}
			catch
			{
			}
		_dshBootLogPath = text2;
		bool elevated = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
		// 12-03 日志瘦身：当年的 WMI 环境排障诊断(CHILD-ENV/整个 set 转储/where node)已稳固，
		// 默认不再倒进启动日志（LLAMADSH_BOOT_DIAG=1 可临时恢复排障口径）
		bool bootDiag = BootDiag;
		if (bootDiag)
		{
			File.AppendAllText(text2, "[diag] launcher elevated=" + elevated + " temp=" + Path.GetTempPath() + "\r\n");
		}
		string detPrefix = Toolchain.PathPrefix;
		string detSetPath = string.IsNullOrEmpty(detPrefix) ? "" : ("set \"PATH=" + detPrefix + ";%PATH%\" & ");
		string text3 = bootDiag
			? "cmd.exe /c " + detSetPath + "cd /d \"" + dshDir + "\" & echo ===CHILD-ENV=== >> \"" + text2 + "\" 2>&1 & set >> \"" + text2 + "\" 2>&1 & where node >> \"" + text2 + "\" 2>&1 & " + detNodeCmd + " -v >> \"" + text2 + "\" 2>&1 & echo ===BOOT=== >> \"" + text2 + "\" 2>&1 & " + text + " >> \"" + text2 + "\" 2>&1"
			: "cmd.exe /c " + detSetPath + "cd /d \"" + dshDir + "\" & " + text + " >> \"" + text2 + "\" 2>&1";
			using (System.Management.ManagementClass managementClass = new System.Management.ManagementClass("Win32_Process"))
			{
				System.Management.ManagementBaseObject methodParameters = managementClass.GetMethodParameters("Create");
				methodParameters["CommandLine"] = text3;
				methodParameters["CurrentDirectory"] = dshDir;
				// 显式传递环境变量：不依赖 WmiPrvSE 宿主按调用者上下文派生的环境，
				// 保证子进程拿到与用户 PowerShell 一致的环境（矩阵测试验证过该环境下启动必成功）
				try
				{
					System.Collections.IDictionary envVars = Environment.GetEnvironmentVariables();
					string[] envArray = new string[envVars.Count];
					int envIndex = 0;
					foreach (System.Collections.DictionaryEntry entry in envVars)
					{
						if (entry.Key == null || entry.Value == null) continue;
						// strip installer compat layer marker (would force-elevate every child)
						if (string.Equals((string)entry.Key, "__COMPAT_LAYER", StringComparison.OrdinalIgnoreCase)) continue;
						envArray[envIndex++] = entry.Key + "=" + entry.Value;
					}
					Array.Resize(ref envArray, envIndex);
					using (System.Management.ManagementClass startupClass = new System.Management.ManagementClass("Win32_ProcessStartup"))
					{
						System.Management.ManagementBaseObject startup = startupClass.CreateInstance();
						startup["ShowWindow"] = 0;
						// SW_HIDE: WMI Create shows a visible console window by default - force hide
						if (envArray != null) startup["EnvironmentVariables"] = envArray;
						methodParameters["ProcessStartupInformation"] = startup;
					}
					if (bootDiag)
					{
						File.AppendAllText(text2, "[diag] explicit env entries=" + envIndex + "\r\n");
					}
				}
				catch (Exception envEx)
				{
					File.AppendAllText(text2, "[diag] explicit env failed: " + envEx.Message + "\r\n");
				}
				System.Management.ManagementBaseObject managementBaseObject = managementClass.InvokeMethod("Create", methodParameters, null);
				if (Convert.ToInt32(managementBaseObject["ReturnValue"]) != 0)
				{
					Log("--- 分离模式创建失败 (WMI rc=" + managementBaseObject["ReturnValue"] + ")，改用直接启动 ---");
					return false;
				}
			}
			StartDshLogTailer(text2);
			_dshBootLogOwned = true;   // 这个 DSH 的横幅会写进 boot log → 令牌可取(见 DshWebUrl)
			return true;
		}
		catch (Exception ex)
		{
			LogError(ex, "DSH 分离启动失败，改用直接启动");
			return false;
		}
	}

	// 探针脚本以嵌入资源随 exe 发布（单文件发布下 AppContext.BaseDirectory 指向 bundle 自解压临时目录，旁边的落盘文件不可依赖），
	// 每次提权启动前写到 %TEMP%，交给提权子进程调用；任何失败都返回 null（跳过探针，不影响 DSH 启动）。
	private static string? ExtractGameAccessProbe()
	{
		try
		{
			// GUID 名: 固定名在写入与提权子进程读取之间可被改写(powershell 语义);
			// 探针由分离子进程异步消费不能就地删, 残留由 UpdateService.CleanupLauncherTemp 按龄清扫。
			string text = Path.Combine(Path.GetTempPath(), "LlamaDSH_GameAccessProbe_" + Guid.NewGuid().ToString("N") + ".ps1");
			using (Stream manifestResourceStream = typeof(MainWindow).Assembly.GetManifestResourceStream("LlamaDSH_Launcher.Resources.GameAccessProbe.ps1")!)
			{
				if (manifestResourceStream == null)
				{
					return null;
				}
				using (FileStream fileStream = File.Create(text))
				{
					manifestResourceStream.CopyTo(fileStream);
				}
			}
			return text;
		}
		catch
		{
			return null;
		}
	}

	// 「以管理员身份启动」两种安装方式都能勾，但安全前提不同，提示必须跟着安装方式走：
	// 机器级安装(默认 D:\Program Files)下 exe 被 ACL 保护，提权可信；用户级安装(用户目录\Programs)
	// 下 exe 当前用户随时能替换，这条路径提权一定要过 UAC 确认，这时还沿用 XAML 里"静默提权、无 UAC
	// 弹窗"的说法就是在骗人。顺带把这份安装是怎么判出来的写进日志，事后排查不用猜。
	private void ApplyAdminModeScopeHint()
	{
		Log("[安装] " + InstallScope.Summary);
		if (!string.IsNullOrEmpty(InstallScope.OtherScopeRoot))
		{
			Log("[安装] 提示: 本机还有一份「" + InstallScope.OtherScopeLabel + "」装在 " + InstallScope.OtherScopeRoot
				+ " ; 两种方式互不覆盖，卸载列表里会各有一条。", "WARN");
		}
		ChkDshAdmin.ToolTip = "以管理员身份启动 DSH（子进程为高完整性，可读取游戏进程内存，如 Elite Dangerous）。需先停止再启动才生效；取消勾选恢复普通方式启动。"
			+ "\n\n" + InstallScope.ElevationNote
			+ (InstallScope.IsUserScoped ? "\n需要静默提权的话：重新运行安装包并选择「为所有用户安装」。" : "");
		// 最该警告的组合：exe 所在目录当前用户可写 + 本机提权静默通过 = 任何能改这个目录的人
		// 都能静默拿到管理员令牌。这条只在实测成立时打，不再按"安装方式"猜。
		if (InstallScope.InstallDirWritable == true && InstallScope.UacLikelySilent)
		{
			Log("[安装] 安全提示: 程序目录可被当前用户改写，且本机 UAC 策略下提权静默通过("
				+ InstallScope.UacFact + ")。这条组合下「以管理员身份启动」可被任何能改该目录的人利用。", "WARN");
		}
	}

	// 管理员提权启动：ShellExecute runas 把子进程提升到 admin（是否弹 UAC 由系统 UAC 设置决定：
	// 本机实测 ConsentPromptBehaviorAdmin=0 → 静默提权无弹窗，别的机器上会弹确认框）；
	// 子进程为高完整性，可 OpenProcess 游戏进程内存（中完整性进程会被 UIPI 拦截）。
	// 注意：WMI 分离路径无法提权（Win32_Process.Create 继承调用者非提权上下文），故提权必须走 ShellExecute runas。
	// innerCmd 由调用方按启动模式拼好（node lib/bin.js web 或 pnpm dsh web 或 npx ...）。
	private bool TryStartDshElevated(string dshDir, string innerCmd)
	{
		try
		{
			string text = Path.Combine(Path.GetTempPath(), "LlamaDSH_dsh_boot.log");
			try
			{
				File.WriteAllText(text, "");
			}
			catch
			{
			}
			_dshBootLogPath = text;
			bool elevated = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
			// 启动前先用探针确认高完整性进程能否打开游戏进程句柄（探针文件缺失则跳过，不影响启动）
			string text2 = ExtractGameAccessProbe();
			string elevPrefix = Toolchain.PathPrefix;
			string elevSetPath = string.IsNullOrEmpty(elevPrefix) ? "" : ("set \"PATH=" + elevPrefix + ";%PATH%\" & ");
			string text3 = elevSetPath + (string.IsNullOrEmpty(dshDir) ? "" : ("cd /d \"" + dshDir + "\" & "));
			// 游戏句柄探针的 stdout 纯属诊断, 默认不再进启动日志（BootDiag=1 才保留）
			string text4 = ((text2 != null && BootDiag) ? ("powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"" + text2 + "\" >> \"" + text + "\" 2>&1 & ") : "");
			if (BootDiag)
			{
				File.AppendAllText(text, "[diag] launcher elevated=" + elevated + " admin-mode=True temp=" + Path.GetTempPath() + "\r\n");
			}
			ProcessStartInfo processStartInfo = new ProcessStartInfo
			{
				UseShellExecute = true,
				Verb = "runas",
				FileName = "cmd.exe",
				// WindowStyle 在 ShellExecute 下被传给 ShellExecuteEx 的 nShow，用于避免留下常驻黑色控制台窗口
				WindowStyle = ProcessWindowStyle.Hidden,
				Arguments = "/c " + text3 + text4 + innerCmd + " >> \"" + text + "\" 2>&1"
			};
			Process.Start(processStartInfo);
			_dshAdminMode = true;
			StartDshLogTailer(text);
			_dshBootLogOwned = true;   // 这个 DSH 的横幅会写进 boot log → 令牌可取(见 DshWebUrl)
			return true;
		}
		catch (Exception ex)
		{
			LogError(ex, "DSH 管理员提权启动失败（提权被拒绝或 UAC 取消）");
			return false;
		}
	}

	private void StartDshLogTailer(string path, bool startAtEnd = false)
	{
		StopDshLogTailer();
		_dshTailCts = StartFileTailCore(path, "[dsh] ", startAtEnd);
	}

	/// <summary>接管实例的日志续接：从当前文件尾开始只读增量（整文件回放是启动路径的语义，
	/// 接管续接要的是"不重放历史、不断流"）。</summary>
	private void StartLlamaLogTailer(string path)
	{
		StopLlamaLogTailer();
		_llamaTailCts = StartFileTailCore(path, "[llama] ", startAtEnd: true);
	}

	private void StopLlamaLogTailer()
	{
		try
		{
			_llamaTailCts?.Cancel();
		}
		catch
		{
		}
		_llamaTailCts = null;
	}

	/// <summary>共享的文件尾随核：400ms 轮询增量、按最后完整行出队（不完整行等下一轮）。
	/// startAtEnd=true 时首次打开定位到文件尾——续接语义；文件被轮替变短则回到 0（日志轮转兜底）。</summary>
	private CancellationTokenSource StartFileTailCore(string path, string tag, bool startAtEnd)
	{
		CancellationTokenSource cts = new CancellationTokenSource();
		CancellationToken token = cts.Token;
		long pos = 0L;
		bool seeded = false;
		Task.Run(async delegate
		{
			while (!token.IsCancellationRequested)
			{
				try
				{
					if (File.Exists(path))
					{
						using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
						{
							if (!seeded)
							{
								pos = startAtEnd ? stream.Length : 0L;
								seeded = true;
							}
							if (stream.Length < pos)
							{
								pos = 0L;
							}
							if (stream.Length > pos)
							{
								stream.Seek(pos, SeekOrigin.Begin);
								using (StreamReader streamReader = new StreamReader(stream))
								{
									string text = streamReader.ReadToEnd();
									int num = text.LastIndexOf('\n');
									if (num >= 0)
									{
										string text2 = text.Substring(0, num + 1);
										pos += Encoding.UTF8.GetByteCount(text2);
										string[] array = text2.Split(new string[2] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
										foreach (string value in array)
										{
											_logPending.Enqueue((tag + value, "INFO"));
										}
									}
								}
							}
						}
					}
				}
				catch
				{
				}
				try
				{
					await Task.Delay(400, token);
				}
				catch
				{
					break;
				}
			}
		}, token);
		return cts;
	}

	private void StopDshLogTailer()
	{
		try
		{
			_dshTailCts?.Cancel();
		}
		catch
		{
		}
		_dshTailCts = null;
	}

		// 分离模式下的启动验证：每2秒查一次端口3080；启动日志出现致命错误则快速失败
	private void StartDshVerifyLoop()
	{
		StopDshVerifyLoop();
		_dshVerifyTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(2.0)
		};
		_dshVerifyTimer.Tick += delegate
		{
			int? num = ProcessHelper.FindProcessByPort(3080);
			bool flag = false;
			if (!num.HasValue && _dshBootLogPath != null)
			{
				try
				{
					if (File.Exists(_dshBootLogPath))
					{
						string text = File.ReadAllText(_dshBootLogPath);
						if (text.Contains("ERR_MODULE_NOT_FOUND") || text.Contains("Command failed with exit code"))
						{
							flag = true;
						}
					}
				}
				catch
				{
				}
			}
			if (num.HasValue)
			{
				StopDshVerifyLoop();
				_dshTracker = new ProcessTracker(num.Value);
				LblDshStatus.Text = (_dshAdminMode ? "● 运行中(管理员)" : "● 运行中");
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(63, 185, 80));
				SaveState();
				Log("DSH real PID:" + num.Value);
				TryAutoOpenWeb();
			}
			else if (flag || DateTime.Now >= _dshVerifyDeadline)
			{
				StopDshVerifyLoop();
				Log(flag ? "DSH failed (启动日志报错)" : "DSH failed (启动超时)");
				StopDshLogTailer();
				_dshTracker = null;

				// 模块缺失自愈：pnpm 的 workspace 链接存的是绝对路径，DSH 目录搬家/复制后全部悬空，
				// 表现为 "Cannot find package '@deepseek-ai/xxx'"。这里只重连链接并重试一次，
				// 比直接回落 compiled-tsx（会触发 pnpm install 直到超时）快得多，也不会改动源码。
				if (!_dshModuleHealTried && DshBootLogHasModuleMissing())
				{
					_dshModuleHealTried = true;
					LblDshStatus.Text = "● 修复 node_modules 链接…";
					LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(210, 168, 83));
					Log("--- 启动日志出现 ERR_MODULE_NOT_FOUND：尝试重连 node_modules 失效链接 ---");
					string healDir = EffectiveDshDir();
					string healProfile = _currentProfile;
					Task.Run(() => DshCompatService.RepairBrokenLinksOnly(healDir, healProfile)).ContinueWith(t =>
					{
						Dispatcher.BeginInvoke((Action)(() =>
						{
							if (t.IsFaulted)
							{
								Log("[自愈] 重连链接失败: " + t.Exception?.GetBaseException().Message);
							}
							else
							{
								(int Detected, int Relinked, int Removed, int Failed) r = t.Result;
								Log("[自愈] 失效链接 " + r.Detected + " 条 → 重连 " + r.Relinked + " / 清理 " + r.Removed + " / 失败 " + r.Failed);
							}
							_dshRetriesLeft = 2;
							Log("--- 修复后重新启动 DSH ---");
							StartDsh();
						}));
					});
					return;
				}

				if (_dshRetriesLeft > 0)
				{
					_dshRetriesLeft--;
					Log("--- DSH 启动失败，自动重试（剩余 " + _dshRetriesLeft + " 次）---");
					StartDsh();
				}
				else
				{
					BtnDshStart.IsEnabled = true;
					BtnDshStop.IsEnabled = false;
					BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
					LblDshStatus.Text = "● 启动失败";
					LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
					ClearStateFor("dsh");
				}
			}
		};
		_dshVerifyTimer.Start();
	}

	private void StopDshVerifyLoop()
	{
		if (_dshVerifyTimer != null)
		{
			_dshVerifyTimer.Stop();
			_dshVerifyTimer = null;
		}
	}

	private void VerifyDsh()
	{
		if (_dshProc == null)
		{
			return;
		}
		int id = _dshProc.Id;
		string text = EffectiveDshDir();
		int? num = ResolveDshPid(id, text);
		if (num.HasValue)
		{
			if (num.Value != id)
			{
				_dshTracker = new ProcessTracker(num.Value);
				SaveState();
				Log($"DSH real PID:{num.Value}");
			}
			else
			{
				_dshTracker = new ProcessTracker(id);
			}
			LblDshStatus.Text = (_dshAdminMode ? "● 运行中(管理员)" : "● 运行中");
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(63, 185, 80));
			TryAutoOpenWeb();
		}
		else
		{
			Log("DSH failed");
			bool dshExited = _dshProc != null && !IsAlive(_dshProc);
			DisposeProc(ref _dshProc);
			_dshTracker = null;
			if (dshExited && _dshRetriesLeft > 0)
			{
				_dshRetriesLeft--;
				Log("--- DSH 异常退出，自动重试（剩余 " + _dshRetriesLeft + " 次）---");
				StartDsh();
				return;
			}
			BtnDshStart.IsEnabled = true;
			BtnDshStop.IsEnabled = false;
			BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
			LblDshStatus.Text = "● 启动失败";
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
			ClearStateFor("dsh");
		}
	}

	private void OnDshDone()
	{
		try
		{
			OnDshDoneCore();
		}
		catch (Exception ex)
		{
			// 同 OnLlamaDone: 退出处理里抛异常会污染后续所有轮询, 兜底要清引用
			LogError(ex, "DSH 退出处理失败");
			DisposeProc(ref _dshProc);
			_dshTracker = null;
		}
	}

	private void OnDshDoneCore()
	{
		// 收尾守卫方向不能反：这里被调用的前提正是"进程已退出"。原先写成 if (HasDsh())，
		// 而 HasDsh() 在进程死后返回 false，于是 DSH 崩溃/被外部结束时的整段收尾
		// （状态标签、按钮复位、状态文件）全被跳过 —— 界面永远停在"● 运行中"、
		// 启动按钮永久禁用，只能重启启动器（托盘 tooltip 却写"DSH:已停止"，自相矛盾）。
		if (_dshProc == null && _dshTracker == null)
		{
			return;
		}
		bool stillAlive = IsAlive(_dshProc) || (_dshTracker != null && !_dshTracker.Poll().HasValue);
		if (stillAlive)
		{
			// 输出流提前结束（子孙继承了管道句柄）但进程还在：不改状态，HealthCheck 会继续对账
			return;
		}
		int exitCode = 0;
		try
		{
			if (_dshProc != null && !IsAlive(_dshProc))
			{
				exitCode = _dshProc.ExitCode;
			}
		}
		catch (Exception ex)
		{
			Log("[DSH] 读取退出码失败: " + ex.Message);
		}
		int num = _dshProc?.Id ?? _dshTracker?.Pid ?? 0;
		string dd = EffectiveDshDir();
		int? num2 = ResolveDshPid(num, dd);
		if (num2.HasValue && num2.Value != num && !ProcessHelper.LooksLikeDshProcess(num2.Value, dd))
		{
			// 端口上找到的"新 pid"其实不是 DSH：不能把它当接管对象记账
			Log($"[DSH] 端口 3080 上的 PID {num2.Value} 不像 DSH，不作为接管目标");
			num2 = null;
		}
		if (num2.HasValue && num2.Value != num)
		{
			_dshTracker = new ProcessTracker(num2.Value);
			DisposeProc(ref _dshProc);
			SaveState();
			Log($"DSH wrapper {num}->{num2.Value}");
			// 接缝行：agent 客户端(BootId 未变)与面板都能看到"进程换人了，账没断"
			_logPending.Enqueue(("── DSH 进程已更替 " + num + "→" + num2.Value + "(wrapper 让位，控制续接) ──", "INFO"));
		}
		else
		{
			StopDshLogTailer();
			DisposeProc(ref _dshProc);
			_dshTracker = null;
			BtnDshStart.IsEnabled = true;
			BtnDshStop.IsEnabled = false;
			BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
			if (exitCode != 0)
			{
				// 崩溃与主动停止必须可区分：否则用户只看到"已停止"，排障只能翻日志猜
				LblDshStatus.Text = "● 异常退出(码 " + exitCode + ")";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
				LogError(new Exception("DSH 退出码 " + exitCode), "--- DSH 异常退出 (pid=" + num + ") ---");
			}
			else
			{
				LblDshStatus.Text = "● 已停止";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194));
				Log("--- DSH 已退出 ---");
			}
			ClearStateFor("dsh");
		}
	}

	private void StopDsh()
	{
		// 抑制窗口：停止收尾期间 3080/3090 未必马上让位，活体接管不能把"正在死的实例"接回来
		_dshTakeoverSuppressUntil = Environment.TickCount64 + 45000;
		_dshBootLogOwned = false;   // 进程要没了: 别再拿这条横幅的令牌去开浏览器(见 DshWebUrl)
		// 桌面壳与 Web host 都要清（在场才动手）：停止就是停止，不按界面方式挑对象。
		// 壳的收尾在 FinishStopShellAsync 后台核对（3090 让位才报"已停止"，残留如实报停止失败）。
		bool shellWasUp = ShellUp();
		int? portOwner = ProcessHelper.FindProcessByPort(3080);
		if (portOwner.HasValue && !ProcessHelper.LooksLikeDshProcess(portOwner.Value, EffectiveDshDir()))
		{
			// 3080 上的进程不是 DSH：既不该被停止，也不该成为提权 taskkill 的目标
			portOwner = null;
		}
		bool webPart = HasDsh() || portOwner.HasValue;
		if (shellWasUp)
		{
			_dshShellStopping = true;
			bool acted = StopDshShell();
			_ = FinishStopShellAsync(acted, webPart, EffectiveDshDir());
		}
		if (!webPart)
		{
			if (shellWasUp)
			{
				// 只有壳在跑：杀段已同步下发（含提权兜底），核对与 UI 回填在 FinishStopShellAsync；
				// 停止结果不谎报——干净才翻回"已停止"。
				StopDshVerifyLoop();
				StopDshLogTailer();
				BtnDshStart.IsEnabled = false;
				BtnDshStop.IsEnabled = true;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = "● 停止中...";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 136, 62));
				Log("--- 正在停止桌面壳（含其 3090 host）---");
			}
			return;
		}
		StopDshVerifyLoop();
		StopDshLogTailer();
		BtnDshStart.IsEnabled = false;
		BtnDshStop.IsEnabled = false;
		BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
		LblDshStatus.Text = "● 停止中...";
		LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 136, 62));
		// 提权模式下 _dshProc 恒为 null，被托管的 pid 在 _dshTracker 里；先记下来供 UIPI 回退使用
		int? adminKillPid = (_dshTracker?.Pid ?? _dshProc?.Id ?? portOwner); // 接管来的提权/外部进程同样需要 UIPI 回退
		// 记下进程启动时刻: PID 会被复用, 没有身份校验的 /F /T 提权 taskkill 可能杀掉无关进程树
		DateTime? adminKillStart = null;
		if (adminKillPid.HasValue)
		{
			try
			{
				using Process probe = Process.GetProcessById(adminKillPid.Value);
				adminKillStart = probe.StartTime;
			}
			catch (Exception ex)
			{
				Log("[DSH] 停止前探测进程身份失败: " + ex.Message);
				adminKillPid = null;
			}
		}
		Task? killTask = null;
		if (_dshProc != null)
		{
			Log("--- 正在停止 DSH ---");
			int killPid1 = _dshProc.Id;
			killTask = Task.Run(() => ProcessHelper.KillProcessTree(killPid1));
		}
		if (_dshTracker != null)
		{
			int killPid2 = _dshTracker.Pid;
			killTask = Task.Run(() =>
			{
				try
				{
					ProcessHelper.KillProcessTree(killPid2);
				}
				catch (Exception ex)
				{
					Console.WriteLine(ex.Message); // 后台线程无处 Log, 降级
				}
			});
		}
		if (adminKillPid.HasValue)
		{
			// 杀树只是排队: 同一毫秒查 stillAlive 几乎必然为 true, 于是每次停止都白弹一次 UAC,
			// 而授权落地时原 PID 常已释放。先等杀树落定(最多 1.5s)再决定要不要提权补杀。
			try
			{
				killTask?.Wait(1500);
			}
			catch (AggregateException aex)
			{
				LogError(aex, "DSH 杀树任务异常(继续判断是否需要提权补杀)");
			}
			// UIPI：中完整性的启动器无法 TerminateProcess 高完整性（提权）子进程，普通停止会失败；
			// 此时用同样的 runas 静默提权起一个 taskkill 收尾。
			bool stillAlive = false;
			try
			{
				using (Process process = Process.GetProcessById(adminKillPid.Value))
				{
					// 同一个 PID 但启动时刻不同 = 已被复用, 绝不能对它 /T
					stillAlive = IsAlive(process) && (!adminKillStart.HasValue || process.StartTime == adminKillStart.Value);
				}
			}
			catch
			{
			}
			if (stillAlive)
			{
				try
				{
					Process.Start(new ProcessStartInfo
					{
						UseShellExecute = true,
						Verb = "runas",
						FileName = "taskkill.exe",
						WindowStyle = ProcessWindowStyle.Hidden,
						Arguments = "/F /T /PID " + adminKillPid.Value
					});
					Log("--- 提权 DSH 进程普通停止无效（UIPI），已下发提权 taskkill（本机 UAC: " + InstallScope.UacFact
						+ "；程序目录可写: " + InstallScope.WritabilityLabel + "）---");
				}
				catch (Exception ex2)
				{
					LogError(ex2, "下发提权 taskkill 失败，请手动结束该 DSH 进程");
				}
			}
		}
		_dshAdminMode = false;
		DetachProc(ref _dshProc); // 不提前 Dispose: 让读线程把管道尾巴塞完
		_dshTracker = null;
		Log("--- 已下发停止 DSH 指令，等待进程彻底退出 ---");
		ClearStateFor("dsh");
		_ = FinishStopDshAsync(adminKillPid);
	}

	/// <summary>等待 3080 端口/DSH 进程真正退出后再恢复启动按钮；提权 taskkill 是异步的。</summary>
	private static bool IsProcessAlive(int? pid)
	{
		if (!pid.HasValue)
		{
			return false;
		}
		try
		{
			using Process p = Process.GetProcessById(pid.Value);
			return IsAlive(p);
		}
		catch
		{
			return false;
		}
	}

	private async Task FinishStopDshAsync(int? pid)
	{
		try
		{
			for (int i = 0; i < 150; i++)
			{
				if (!ProcessHelper.FindProcessByPort(3080).HasValue && !HasDsh() && !IsProcessAlive(pid))
				{
					break;
				}
				await Task.Delay(200);
			}
			bool stillAlive = ProcessHelper.FindProcessByPort(3080).HasValue || HasDsh() || IsProcessAlive(pid) || ShellUp();
			if (!stillAlive)
			{
				// 重建期间 StartDshRebuild 已锁住启动按钮，停止收尾任务不能把它重新打开。
				BtnDshStart.IsEnabled = _dshRebuildTimer == null;
				BtnDshStop.IsEnabled = false;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = "● 已停止";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194));
				Log("--- DSH 已彻底停止 ---");
			}
			else
			{
				BtnDshStart.IsEnabled = false;
				BtnDshStop.IsEnabled = true;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = "● 停止失败/仍在运行";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
				Log("--- DSH 进程未在 30 秒内退出，启动按钮保持禁用；可再次点停止或手动结束进程 ---");
			}
			// 把权威"停了没"回填给等待中的 agent 调用(HTTP worker 线程); 手动停止路径无等待者。
			SettleStopWaiters(_dshStopSettled, !stillAlive);
		}
		catch (Exception ex)
		{
			LogError(ex, "等待 DSH 退出");
			SettleStopWaiters(_dshStopSettled, false);
		}
	}

	private static void DisposeProc(ref Process? p)
	{
		if (p != null)
		{
			try
			{
				p.Dispose();
			}
			catch
			{
			}
			p = null;
		}
	}

	// ── 界面方式：桌面壳 ⇄ Web（互斥, 由 ComboDshFront 决定）──────────────────────
	// 「启动 DSH」按所选方式启动对应后台（壳=StartDshShell；Web=现链 3080 host），
	// 「停止 DSH」两个后台都清（在场才动手）。任意时刻至多一个存活 host（任务板单持有者+壳 TAKEOVER）。
	private bool ShellFront => ComboDshFront.SelectedIndex != 1;

	/// <summary>「桌面壳运行中」的标签文本单源：StartDshShell 写它，HealthCheck 的壳状态收敛
	/// 按它与当前标签**精确相等**判定"面板正处于壳运行态"——显示即状态（任何 Web 流程覆写标签
	/// 后收敛自动失活），不存在需要各写入点配合维护的影子字段。</summary>
	private const string ShellStatusRunningText = "● 运行中(桌面壳)";

	private void DshFrontChanged(object s, SelectionChangedEventArgs e)
	{
		ApplyDshFrontUiState();
	}

	/// <summary>回显与真实行为同源：管理员提权、启动模式(编译版/npx)与「打开 Web」只作用于
	/// Web 方式的 3080 host，壳的内核选择与提权由壳自己决定，壳方式下灰掉以免误导。</summary>
	private void ApplyDshFrontUiState()
	{
		if (ChkDshAdmin != null && ComboDshMode != null)
		{
			bool web = !ShellFront;
			ChkDshAdmin.IsEnabled = web;
			ComboDshMode.IsEnabled = web;
		}
		if (BtnOpenDsh != null)
		{
			// 「打开 Web」只属于 Web 方式（可用性跟方式走，不跟运行态走：未运行时点开
			// 浏览器得到连接失败页，也是有效的状态反馈）。
			BtnOpenDsh.IsEnabled = !ShellFront;
		}
		if (InputDshDir != null && BtnSearchDsh != null)
		{
			// 壳方式同样需要 DSH 目录（定位壳 exe + 注入 DSH_REPO_ROOT），不因 npx 选项而锁死
			bool isEnabled = ShellFront || ComboDshMode.SelectedIndex == 0;
			InputDshDir.IsEnabled = isEnabled;
			BtnSearchDsh.IsEnabled = isEnabled;
		}
	}

	/// <summary>(Url, HadToken): 交给系统浏览器打开的 DSH web 地址(移植 Linux dsh_web_url)。
	/// 本会话由启动器拉起、且 boot log 里取到了带令牌的横幅 → 返回带 `?token=` 的 URL
	/// (dsh 原生 `GET /?token=…` → 303+cookie, 越过"连接到此 Host"登录墙); 否则回退裸 URL。
	/// 令牌**只**经此返回值流向 Process.Start 打开的 URL, 绝不进 Log/ShowNotice/agent 响应/
	/// 任何 UI 文本 —— 那几处都会把令牌摊给用户可粘贴、可被历史/缓存留存的地方, 等于泄凭据
	/// (日志侧另有 AppLog.Redact 兜底 DSH 自己打出的横幅行)。</summary>
	private (string Url, bool HadToken) DshWebUrl()
	{
		string bare = "http://127.0.0.1:3080";
		if (!_dshBootLogOwned)
		{
			return (bare, false);
		}
		string? u = DshBootLog.ParseLastWebUrl(_dshBootLogPath);
		return u != null ? (u, true) : (bare, false);
	}

	/// <summary>启动链尾的轻量改名审计(异步, Linux core._audit_renames_async 同语义):
	/// 上游升级把包改名后, 受影响 preset 的每次新建会话都被拒(never started → agent-preset/invalid),
	/// 直到有人点修复 —— 这里把它变成"启动即发现、阻断级自动重放"。只读扫描 + 守恒闸保护的写盘,
	/// 与手动「检查/修复」共用同一份规则与修复代码(DshCompatService)。</summary>
	private void AuditRenamesAsync(string? dshDir)
	{
		if (string.IsNullOrWhiteSpace(dshDir) || !Directory.Exists(dshDir))
		{
			return; // 空/无效 DSH 目录: 不值得起线程
		}
		if (_dshRenameAuditPending)
		{
			return; // 单飞去重: 重试/连点启动不重复扫插件目录
		}
		_dshRenameAuditPending = true;
		Task.Run(delegate
		{
			try
			{
				var audit = DshCompatService.AuditAndRepairPresetRenamesForStartup(
					dshDir, DshCompatService.DefaultProfile, delegate (string m) { Log(m); });
				if (audit.Blocking > 0)
				{
					Log("[兼容] 启动改名检查: " + audit.Blocking + " 处阻断级旧名引用, 已重放修复 " + audit.FilesWritten + " 个文件"
						+ "(守恒校验不过的文件不会写盘, 详见上方日志)");
				}
			}
			catch (Exception ex)
			{
				Log("[兼容] ⚠ 启动改名检查失败(" + ex.GetType().Name + ": " + ex.Message + ")");
			}
			finally
			{
				_dshRenameAuditPending = false;
			}
		});
	}

	/// <summary>「🌐 打开 Web」：打开 Web 方式的 host 界面（3080）。host 未运行时浏览器
	/// 显示连接失败页——如实反馈，不做拦截。本会话由启动器拉起且 boot log 有令牌横幅时
	/// 用带 `?token=` 的 URL 打开(越过登录墙); 否则回退裸 URL(见 DshWebUrl)。</summary>
	private void OpenDsh_Click(object s, RoutedEventArgs e)
	{
		var target = DshWebUrl();
		// 日志只写裸 URL +「(已附启动令牌)」字样: 令牌值绝不进日志/UI(见 DshWebUrl)
		Log("Open:http://127.0.0.1:3080" + (target.HadToken ? "(已附启动令牌)" : ""));
		try
		{
			Process.Start(new ProcessStartInfo(target.Url)
			{
				UseShellExecute = true
			});
		}
		catch (Exception ex)
		{
			LogError(ex, "打开 Web 失败");
			ShowNotice("打开 Web 失败: " + ex.Message, isError: true);
		}
	}

	// ── Tauri 桌面壳（dsh-desktop-tauri）────────────────────────────────────────
	// 壳自带独立 DSH host(固定端口 3090)并负责崩溃监管；面板只负责定位、拉起、停止壳进程——
	// 壳方式下面板不启动自己的 3080 host；Web 方式启动前会先清掉在场的壳（防两 host 顶班循环）。
	private string? FindDshShellExe()
	{
		// 产物名两种都要认：安装包按 productName(Tauri 改名)可能落 DSH.exe，
		// 而按 Cargo bin 名的包与本地开发构建落 dsh-desktop-tauri.exe——本机实装即后者。
		string[] names = { "DSH.exe", "dsh-desktop-tauri.exe" };
		try
		{
			string? dd = EffectiveDshDir();
			if (!string.IsNullOrEmpty(dd))
			{
				// 安装器固定落点：NSIS hook 把 $INSTDIR 指到 <harness>\apps\desktop-tauri
				foreach (string n in names)
				{
					string installed = Path.Combine(dd!, "apps", "desktop-tauri", n);
					if (File.Exists(installed))
					{
						return installed;
					}
				}
			}
			// 壳安装器写入的权威位置(HKCU HarnessRoot)：DshDir 尚未配置/指向别处时，
			// 壳一定在这里——启动器安装包静默装壳后首次点启动就能命中，不必等目录检索
			foreach (string root in Toolchain.DshHarnessRoots())
			{
				foreach (string n in names)
				{
					string viaRegistry = Path.Combine(root, "apps", "desktop-tauri", n);
					if (File.Exists(viaRegistry))
					{
						return viaRegistry;
					}
				}
			}
			// 开发构建：从启动器自身目录逐级向上找仓内 dsh-desktop-tauri 的 release 产物
			for (string? dir = AppContext.BaseDirectory, up = null; dir != null && up != dir; up = dir, dir = Path.GetDirectoryName(dir))
			{
				foreach (string n in names)
				{
					string dev = Path.Combine(dir, "dsh-desktop-tauri", "src-tauri", "target", "release", n);
					if (File.Exists(dev))
					{
						return dev;
					}
				}
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "定位桌面壳失败");
		}
		return null;
	}

	/// <summary>桌面壳方式下的「启动 DSH」：拉起壳进程并进入运行态。存活判定交给
	/// HealthCheck 的壳状态收敛（壳进程 + 3090 端口互证——单实例转发/外部入口启动都不影响判定）。</summary>
	private void StartDshShell()
	{
		string? exe = FindDshShellExe();
		if (exe == null)
		{
			// 壳缺席：自愈全流程(内嵌安装包解出静默挂载 / bin.js 缺失自动重建 / 开发构建
			// 直拷 / feed 下载)——每个分支自己向用户交代结果, 全部失败才会落到提示。
			exe = TryProvisionShell();
			if (exe == null)
			{
				return;
			}
		}
		try
		{
			// UseShellExecute=false 只为注入 DSH_REPO_ROOT（壳的运行期检出第一来源；安装壳本可从注册表找到
			// harness，开发构建则完全依赖它），与面板的 DSH 目录保持一致，避免壳的梯级找不到内核
			ProcessStartInfo psi = new ProcessStartInfo(exe)
			{
				UseShellExecute = false
			};
			string? dd = EffectiveDshDir();
			if (!string.IsNullOrEmpty(dd))
			{
				psi.EnvironmentVariables["DSH_REPO_ROOT"] = dd!;
			}
			_dshShellProc = Process.Start(psi);
			BtnDshStart.IsEnabled = false;
			BtnDshStop.IsEnabled = true;
			BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
			LblDshStatus.Text = ShellStatusRunningText;
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(63, 185, 80));
			Log("--- 桌面壳启动: " + exe + "（host 由壳自管, 端口 3090；崩溃重启/托盘监管都在壳内）---");
		}
		catch (Exception ex)
		{
			LogError(ex, "启动桌面壳");
			ShowNotice("启动桌面壳失败: " + ex.Message, isError: true);
			BtnDshStart.IsEnabled = true;
			BtnDshStop.IsEnabled = false;
			BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
			LblDshStatus.Text = "● 启动失败";
			LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
		}
	}

	/// <summary>壳缺席时的自愈（壳装机融合的运行时半边）：面板直接把壳装进已定位的 harness。
	/// 来源优先级: ①启动器安装包自带的整套壳安装包(NSIS) 静默 /S 挂载——壳安装器自带 harness
	/// 五级检测/缺 harness 全自动部署/Node 安装/WebView2 引导，面板预写注册表 HarnessRoot 让它落到面板同一份 harness；
	/// ②仓内开发构建的壳 exe 直拷进 &lt;harness&gt;\apps\desktop-tauri\（同为 NSIS 挂载的等价动作:
	/// 单文件 exe + 写 HarnessRoot；缺 WebView2 Runtime 的老机器由壳自行提示安装）。
	/// 返回装好的壳 exe 路径；无来源/用户取消/失败返回 null。需要 harness 已定位——
	/// harness 都没有时布壳无意义（壳会去部署一份启动器不认识的 harness）。</summary>
	private string? TryProvisionShell()
	{
		string? harness = EffectiveDshDir();
		if (string.IsNullOrEmpty(harness) || !Directory.Exists(harness))
		{
			Log("[桌面壳] 尚未定位到 DSH Harness，跳过自动布置（先配置/检索 DSH 目录，或切 Web 方式）");
			return null;
		}
		string targetDir = Path.Combine(harness, "apps", "desktop-tauri");
		string targetExe = Path.Combine(targetDir, "dsh-desktop-tauri.exe");
		// 预写壳安装器的"记忆位置": detect-harness 检测梯的第一优先级=注册表 HarnessRoot，
		// 保证壳被装到面板同一份 harness（而不是它自己扫描到的另一份）
		bool regOk = Toolchain.SetDshHarnessRoot(harness);
		Log("[桌面壳] 自动布置: harness=" + harness + (regOk ? "（已写注册表 HarnessRoot）" : "（注册表写入失败, 壳安装器将走自己的检测梯）"));
		Log("[桌面壳] harness 编译产物: " + (File.Exists(Path.Combine(harness, "apps", "cli", "lib", "bin.js")) ? "bin.js 在场" : "apps\\cli\\lib\\bin.js 缺失(未构建/构建失败)——壳的 host 将无法启动, 建议先「重建 DSH」"));
		if (!File.Exists(Path.Combine(harness, "apps", "cli", "lib", "bin.js")))
		{
			// harness 在但编译产物缺失: 壳的 host 与 detect 都过不去——先自动重建,
			// 重建完成回调里挂壳并拉起, 一路按钮到底(用户第三轮实测的断点就在这)
			if (System.Windows.MessageBox.Show(
				"DSH 缺编译产物（未构建或上次构建失败），壳与 Web 都需要。现在自动重建吗？（约几分钟，完成后自动拉起）",
				"重建 DSH", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes)
			{
				Log("[桌面壳] 用户取消重建——自动布置中止");
				return null;
			}
			string? rebuildHead = null;
			try { rebuildHead = Services.DshMaintenance.GetGitHead(harness); }
			catch (Exception ex) { LogError(ex, "读取 git HEAD(自动重建)"); }
			Log("[桌面壳] 启动自动重建，完成后自动部署桌面壳并拉起…");
			StartDshRebuild(harness, rebuildHead ?? "", delegate
			{
				string? setup = ShellProvisioner.ExtractEmbeddedSetup(m => Log("[桌面壳] " + m));
				if (setup == null)
				{
					ShowNotice("内嵌壳安装包缺失（打包问题），无法自动部署桌面壳。", isError: true);
					return;
				}
				try
				{
					using Process? p = Process.Start(new ProcessStartInfo(setup)
					{
						UseShellExecute = true,
						Arguments = "/S"
					});
					p?.WaitForExit(600000);
				}
				catch (Exception ex)
				{
					LogError(ex, "静默运行壳整套安装包(重建后)");
				}
				StartDshShell();
			});
			return null;
		}
		// 来源 1: 主程序**内嵌**的壳整套安装包(NSIS, 封包 [9/8] 写入 shell_payload 并内嵌)
		// → 解出到 %TEMP% 后静默 /S 挂载。壳安装器自带 harness 五级检测/缺 harness 全自动
		// 部署/Node 安装/WebView2 引导/IfSilent 兜底——面板预写注册表 HarnessRoot 让它的
		// 检测梯落到面板同一份 harness。单文件主程序因此自带壳安装程序, 不依赖附带文件。
		string? bundled = ShellProvisioner.ExtractEmbeddedSetup(m => Log("[桌面壳] " + m));
		if (bundled != null && System.Windows.MessageBox.Show(
			"本机尚未安装 DSH 桌面壳。\n\n启动器自带壳的整套安装程序，现在静默安装并挂载到：\n  " + harness + "\n\n（有 Harness 时挂载约几秒；harness 缺失会全自动部署，耗时数分钟）",
			"安装桌面壳", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes)
		{
			Log("[桌面壳] 静默安装整套壳安装包: " + bundled + " /S → " + targetDir);
			try
			{
				using Process? p = Process.Start(new ProcessStartInfo(bundled)
				{
					UseShellExecute = true,
					Arguments = "/S"
				});
				p?.WaitForExit(600000);
			}
			catch (Exception ex)
			{
				LogError(ex, "静默运行壳整套安装包");
			}
			string? done = FindDshShellExe();
			if (done != null)
			{
				Log("[桌面壳] 挂载完成: " + done);
				return done;
			}
			// 静默失败对用户不可见: 回读壳安装器的失败记录(NSIS 钩子写入)——
			// dsh-install-error.txt=安装失败原因; dsh-deploy.log=部署(harness/Node)过程
			Log("[桌面壳] 安装程序退出但未检出壳 exe——回读失败记录:");
			string errFile = Path.Combine(Path.GetTempPath(), "dsh-install-error.txt");
			if (File.Exists(errFile))
			{
				Log("[桌面壳] " + errFile + ": " + File.ReadAllText(errFile).Trim());
			}
			string deployLog = Path.Combine(Path.GetTempPath(), "dsh-deploy.log");
			if (File.Exists(deployLog))
			{
				string[] deployLines = File.ReadAllLines(deployLog);
				Log("[桌面壳] " + deployLog + " 尾部: " + string.Join(" | ", deployLines[^Math.Min(5, deployLines.Length)..]));
			}
			return null;
		}
		// 来源 2: 仓内开发构建直拷（NSIS 等价动作: 单文件 exe + HarnessRoot）
		string? dev = FindDevShellBuild();
		if (dev != null && System.Windows.MessageBox.Show(
			"本机尚未安装 DSH 桌面壳，但检测到启动器仓库的开发构建。\n\n现在把它部署到：\n  " + targetDir + "\n\n（等价于壳安装器的挂载动作；完成后直接拉起壳）",
			"部署桌面壳（开发构建）", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes)
		{
			try
			{
				Directory.CreateDirectory(targetDir);
				File.Copy(dev, targetExe, overwrite: true);
				Log("[桌面壳] 已部署开发构建: " + dev + " → " + targetExe + "（若壳启动报缺 WebView2，装一次 WebView2 Runtime；Win11 自带）");
				return targetExe;
			}
			catch (Exception ex)
			{
				LogError(ex, "部署桌面壳(开发构建)");
			}
		}
		// 来源 3: 更新 feed 网络下载（minisign 强校验, 篡改即拒）。feed 信息优先读内嵌资源
		//（封包随壳安装包一并内嵌）。排在开发构建之后: 有本地来源就不走网络。
		if (System.Windows.MessageBox.Show(
			"本机尚未安装 DSH 桌面壳，且没有本地安装来源。\n\n可以从壳的更新 feed 下载安装包（下载后做 minisign 签名强校验，校验不过拒绝安装），现在开始吗？",
			"从 feed 安装桌面壳", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes)
		{
			string? dl = ShellProvisioner.DownloadVerifiedSetup(null, m => Log("[桌面壳] " + m));
			if (dl == null)
			{
				return null;
			}
			try
			{
				using Process? p = Process.Start(new ProcessStartInfo(dl)
				{
					UseShellExecute = true,
					Arguments = "/S"
				});
				p?.WaitForExit(300000);
			}
			catch (Exception ex)
			{
				LogError(ex, "静默运行下载的壳安装包");
			}
			string? done = FindDshShellExe();
			if (done != null)
			{
				Log("[桌面壳] 挂载完成: " + done);
				return done;
			}
			Log("[桌面壳] 安装程序退出但未检出壳 exe——细节见 %TEMP%\\dsh-tauri.log / dsh-deploy.log");
			return null;
		}
		return null;
	}

	/// <summary>仓内开发构建的壳 exe：从启动器目录逐级向上找 dsh-desktop-tauri 的 release 产物。</summary>
	private static string? FindDevShellBuild()
	{
		for (string? dir = AppContext.BaseDirectory, up = null; dir != null && up != dir; up = dir, dir = Path.GetDirectoryName(dir))
		{
			string dev = Path.Combine(dir, "dsh-desktop-tauri", "src-tauri", "target", "release", "dsh-desktop-tauri.exe");
			if (File.Exists(dev))
			{
				return dev;
			}
		}
		return null;
	}

	/// <summary>桌面壳是否存活：三个证据互证——本面板拉起的壳进程；按名扫到的合法落点壳
	/// （单实例转发时面板那个壳进程会即时退出；开机自启/手动双击启动的壳也算）；3090 端口有监听。</summary>
	private bool ShellUp()
	{
		if (_dshShellProc != null && IsAlive(_dshShellProc))
		{
			return true;
		}
		return FindOurShellProcessId().HasValue || ProcessHelper.FindProcessByPort(3090).HasValue;
	}

	/// <summary>按名扫描运行中的桌面壳（dsh-desktop-tauri / DSH），只认合法落点路径，返回其 PID。
	/// 安装落点按本机 EffectiveDshDir 精确对目录，避免误伤其它 harness 安装里的同名壳。</summary>
	private int? FindOurShellProcessId()
	{
		string? dshDir = EffectiveDshDir();
		foreach (string name in new[] { "dsh-desktop-tauri", "DSH" })
		{
			foreach (Process p in Process.GetProcessesByName(name))
			{
				try
				{
					string? path = null;
					try
					{
						path = p.MainModule?.FileName;
					}
					catch
					{
						// 提权跑的壳读不到 MainModule：退到受限信息查询，否则管理员启动的壳找不到
						path = ProcessHelper.GetImagePath(p.Id);
					}
					if (!string.IsNullOrEmpty(path) && IsOurShellPath(path, dshDir))
					{
						return p.Id;
					}
				}
				finally
				{
					p.Dispose();
				}
			}
		}
		return null;
	}

	private static bool IsOurShellPath(string path, string? dshDir)
	{
		// 只认两处合法落点：安装器落点 <本机DSH目录>\apps\desktop-tauri\（精确对目录, 不认其它
		// harness 安装里的同名壳）与仓内开发构建 <repo>\dsh-desktop-tauri\src-tauri\target\{release,debug}\
		// ——同名进程但不在此列的一律不动。
		string d = (Path.GetDirectoryName(path) ?? string.Empty).TrimEnd('\\').ToLowerInvariant();
		if (!string.IsNullOrEmpty(dshDir))
		{
			string installed = Path.Combine(dshDir, "apps", "desktop-tauri").TrimEnd('\\').ToLowerInvariant();
			if (string.Equals(d, installed, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return d.EndsWith(@"\dsh-desktop-tauri\src-tauri\target\release")
			|| d.EndsWith(@"\dsh-desktop-tauri\src-tauri\target\debug");
	}

	/// <summary>按名收集桌面壳候选进程：MainModule 读不到时用 WMI 命令行兜底再验一次路径
	/// （提权启动的进程两者都可能读不到，此时 verified=false，交给调用方结合 3090 指纹判断）。</summary>
	private List<(int pid, string name, bool verified)> CollectShellCandidates(string? dshDir)
	{
		var found = new List<(int, string, bool)>();
		foreach (string name in new[] { "dsh-desktop-tauri", "DSH" })
		{
			foreach (Process p in Process.GetProcessesByName(name))
			{
				try
				{
					string? path = null;
					try
					{
						path = p.MainModule?.FileName;
					}
					catch
					{
						// 跨完整性级别读不到: 落到 WMI 命令行兜底
					}
					if (path == null)
					{
						path = ImagePathFromCommandLine(ProcessHelper.GetCommandLine(p.Id));
					}
					bool verified = path != null && IsOurShellPath(path, dshDir);
					found.Add((p.Id, name, verified));
				}
				catch
				{
				}
				finally
				{
					p.Dispose();
				}
			}
		}
		return found;
	}

	/// <summary>从命令行提取镜像路径（引号包裹取引号内，否则截到 .exe）；解析不出返回 null。</summary>
	private static string? ImagePathFromCommandLine(string? cmd)
	{
		if (string.IsNullOrWhiteSpace(cmd))
		{
			return null;
		}
		string s = cmd.Trim();
		if (s.StartsWith("\""))
		{
			int q = s.IndexOf('"', 1);
			return q > 1 ? s.Substring(1, q - 1) : null;
		}
		int ex = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
		if (ex >= 0)
		{
			return s.Substring(0, ex + 4);
		}
		int sp2 = s.IndexOf(' ');
		return sp2 > 0 ? s.Substring(0, sp2) : s;
	}

	/// <summary>UIPI 兜底：runas 静默提权 taskkill /F /T /PID。带启动时刻守卫（防 PID 复用），
	/// 下发后短暂核对是否真的退出；用户拒绝 UAC 或核对失败返回 false。</summary>
	private bool ElevatedTaskkill(int pid, string what)
	{
		DateTime? start = null;
		try
		{
			using Process p = Process.GetProcessById(pid);
			start = p.StartTime;
		}
		catch
		{
			return true; // 已退出，无需处理
		}
		try
		{
			Process.Start(new ProcessStartInfo
			{
				UseShellExecute = true,
				Verb = "runas",
				FileName = "taskkill.exe",
				WindowStyle = ProcessWindowStyle.Hidden,
				Arguments = "/F /T /PID " + pid
			});
			Log("--- " + what + " 进程普通停止无效（UIPI），已下发提权 taskkill pid=" + pid + " ---");
		}
		catch (Exception ex)
		{
			LogError(ex, what + " 提权 taskkill 下发失败（用户拒绝 UAC 或其他）");
			return false;
		}
		for (int i = 0; i < 10; i++)
		{
			try
			{
				using Process p2 = Process.GetProcessById(pid);
				if (!IsAlive(p2) || (start.HasValue && p2.StartTime != start.Value))
				{
					return true;
				}
			}
			catch
			{
				return true;
			}
			System.Threading.Thread.Sleep(200);
		}
		return false;
	}

	/// <summary>停止桌面壳（若在运行）的同步杀段：面板句柄 + 按名候选（路径可验证者）直接杀树；
	/// 杀不动（提权壳对非提权启动器 AccessDenied）或读不到路径但 3090 有 DSH host 指纹的同名
	/// 进程 → 下发提权 taskkill（UIPI）。host 挂在壳的 kill-on-close 作业对象上，壳死则连带退出；
	/// 3090 是否真让位由 FinishStopShellAsync 后台核对。返回是否有动作。</summary>
	private bool StopDshShell()
	{
		bool acted = false;
		Process? sp = _dshShellProc;
		if (sp != null && IsAlive(sp))
		{
			acted = true;
			int pid = sp.Id;
			if (ProcessHelper.KillProcessTree(pid))
			{
				Log("[桌面壳] 已结束壳进程树 pid=" + pid + "（其 3090 host 随作业对象一并退出）");
			}
			else
			{
				// KillProcessTree 曾经吞掉 AccessDenied: 不转提权就会谎报成功、壳和 3090 host 全泄漏
				Log("[桌面壳] 壳进程树 pid=" + pid + " 常规杀树失败（疑似权限不足），转提权 taskkill", "WARN");
				ElevatedTaskkill(pid, "桌面壳");
			}
		}
		DisposeProc(ref _dshShellProc);
		string? dshDir = EffectiveDshDir();
		foreach ((int pid, string name, bool verified) in CollectShellCandidates(dshDir))
		{
			acted = true;
			if (verified)
			{
				if (ProcessHelper.KillProcessTree(pid))
				{
					Log("[桌面壳] 已结束外部壳进程树 pid=" + pid);
				}
				else
				{
					Log("[桌面壳] 外部壳 pid=" + pid + " 常规杀树失败（疑似权限不足），转提权 taskkill", "WARN");
					ElevatedTaskkill(pid, "桌面壳");
				}
				continue;
			}
			// 同名但读不到路径（疑似提权启动的壳）：3090 有 DSH host 指纹才认定是我们的
			bool hostFingerprint = DshIdentity.HttpFingerprint(3090) == true;
			if (hostFingerprint)
			{
				Log("[桌面壳] 同名壳 pid=" + pid + " 读不到路径（疑似管理员权限启动），3090 有 DSH host——下发提权 taskkill", "WARN");
				ElevatedTaskkill(pid, "桌面壳");
			}
			else
			{
				Log("[桌面壳] 同名进程 pid=" + pid + " 无法验证身份且 3090 无 DSH host，未动", "WARN");
			}
		}
		return acted;
	}

	/// <summary>壳停止的后台收尾：等按名候选清空 + 3090 让位（壳死则 host 随 kill-on-close 退出）；
	/// 3090 残留且身份核验是 DSH host 的补杀（先常规后提权一次）。最终把结果回填 UI 并结算
	/// agent 停止等待者；webPart=true 时 UI/等待者归 FinishStopDshAsync 管，这里只核对与补杀。
	/// 杀不掉就不谎报——如实报「停止失败/仍在运行」。</summary>
	private async Task FinishStopShellAsync(bool acted, bool webPart, string? dshDir)
	{
		bool clean = false;
		try
		{
			bool escalatedOnce = false;
			for (int i = 0; i < 50; i++) // ~15s
			{
				List<(int pid, string name, bool verified)> cands = CollectShellCandidates(dshDir);
				int? owner3090 = ProcessHelper.FindProcessByPort(3090);
				bool hostFingerprint = DshIdentity.HttpFingerprint(3090) == true;
				// 残留只算"我们的东西"：可验证的壳候选；读不到路径但 3090 有 DSH 指纹的候选；
				// 3090 上身份核验通过的 DSH host。无关同名进程/无关端口占用者不算，也不误报停止失败。
				bool relevant = cands.Any(c => c.verified)
					|| (hostFingerprint && cands.Any(c => !c.verified))
					|| (owner3090.HasValue && ProcessHelper.LooksLikeDshProcess(owner3090.Value, dshDir, 3090));
				if (!relevant)
				{
					clean = true;
					break;
				}
				// 壳候选已清但 3090 仍被 DSH host 监听：作业对象没抓到的漏网，补杀
				if (cands.Count == 0 && owner3090.HasValue
					&& ProcessHelper.LooksLikeDshProcess(owner3090.Value, dshDir, 3090))
				{
					Log("[桌面壳] 壳已退出但 3090 host 仍在（pid=" + owner3090.Value + "），身份核验通过，补杀", "WARN");
					if (!ProcessHelper.KillProcessTree(owner3090.Value) && !escalatedOnce)
					{
						escalatedOnce = true;
						ElevatedTaskkill(owner3090.Value, "3090 DSH host");
					}
				}
				await Task.Delay(300);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "桌面壳停止收尾");
		}
		_ = Dispatcher.BeginInvoke((Action)(() =>
		{
			_dshShellStopping = false;
			if (webPart || _dshProc != null || _dshTracker != null)
			{
				return; // Web 链路的 UI/等待者归 FinishStopDshAsync；用户已改启 Web 时不抢标签
			}
			if (clean)
			{
				BtnDshStart.IsEnabled = _dshRebuildTimer == null;
				BtnDshStop.IsEnabled = false;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = "● 已停止";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194));
				Log("--- 桌面壳已停止 ---");
			}
			else
			{
				BtnDshStart.IsEnabled = false;
				BtnDshStop.IsEnabled = true;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = "● 停止失败/仍在运行";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(218, 54, 51));
				Log("--- 桌面壳未在时限内干净退出（仍有壳进程或 3090 host），可再次点停止或手动结束 ---");
			}
			SettleStopWaiters(_dshStopSettled, clean);
		}));
	}

	/// <summary>启动日志诊断口：默认安静（12-03 用户反馈"全是废话"），设 LLAMADSH_BOOT_DIAG=1
	/// 才恢复当年的 WMI 环境排障口径（env 转储/探针输出/diag 行）。</summary>
	private static bool BootDiag => Environment.GetEnvironmentVariable("LLAMADSH_BOOT_DIAG") == "1";

	/// <summary>Web 方式就绪后自动弹一次系统浏览器（启动命令带 --no-open，由面板掌握这一次打开）。
	/// 每次手动「启动 DSH」只开一次；接管/恢复场景走不到这里，不会自动弹。
	/// 12-03 起加就绪门控：3080 有监听 ≠ 页面可用（node 早早 bind，页面要再过几秒才就绪），
	/// 先后台轮询真就绪探测，拿到 HTTP 响应才打开；20s 仍不就绪则不打开并如实写日志。
	/// 令牌门控（与「打开 Web」按钮同口径，见 DshWebUrl）：就绪后 boot log 里有带令牌的横幅
	/// 才带 `?token=` 打开（越过登录墙）；横幅比端口就绪晚几秒时多等几轮，等不到回退裸 URL。</summary>
	private void TryAutoOpenWeb()
	{
		if (_dshFrontAutoOpened || _webReadyWaitInFlight)
		{
			return;
		}
		_webReadyWaitInFlight = true;
		Task.Run(delegate
		{
			try
			{
				bool ready = false;   // 本轮探测里 host 是否就绪过
				string url = "http://127.0.0.1:3080";
				bool hadToken = false;
				for (int i = 0; i < 40; i++) // 最多 20s
				{
					Thread.Sleep(500);
					if (!WebReadyProbe())
					{
						continue;
					}
					ready = true;
					var parsed = DshWebUrl();
					url = parsed.Url;
					hadToken = parsed.HadToken;
					if (hadToken)
					{
						break; // 令牌已在手: 立刻开(越过登录墙)
					}
					// host 就绪但令牌横幅还没落盘: 再等几轮(横幅与端口就绪几乎同时落盘, Linux 同语义
					// 实现也复用了探针计数等横幅); 实在等到 20s 封顶仍取不到就回退裸 URL 打开(与修前
					// 行为相同, 不是倒退)。
				}
				if (!ready)
				{
					Dispatcher.BeginInvoke((Delegate)(Action)delegate
					{
						_webReadyWaitInFlight = false;
						Log("[Web] 启动后 20s 内页面未就绪，本次不自动打开（可随时点「🌐 打开 Web」手动开）", "WARN");
					}, Array.Empty<object>());
					return;
				}
				Dispatcher.BeginInvoke((Delegate)(Action)delegate
				{
					_webReadyWaitInFlight = false;
					if (_dshFrontAutoOpened)
					{
						return;
					}
					_dshFrontAutoOpened = true;
					// 日志只写裸 URL + 标记: 令牌值绝不进日志/UI(见 DshWebUrl)
					Log("Open:http://127.0.0.1:3080（就绪探测通过，自动打开）" + (hadToken ? "，已附启动令牌，免登录墙" : ""));
					try
					{
						Process.Start(new ProcessStartInfo(url)
						{
							UseShellExecute = true
						});
					}
					catch (Exception ex)
					{
						LogError(ex, "自动打开 Web 失败");
					}
				}, Array.Empty<object>());
			}
			catch (Exception ex)
			{
				Dispatcher.BeginInvoke((Delegate)(Action)delegate
				{
					_webReadyWaitInFlight = false;
					LogError(ex, "Web 就绪探测失败");
				}, Array.Empty<object>());
			}
		});
	}

	/// <summary>Web 真就绪探测：对 3080 发一次 HTTP 请求，拿到**任何**状态码（含 401 认证挑战）
	/// 都算服务在真实应答；连接被拒/超时算未就绪。后台线程调用，2s 超时。</summary>
	private static bool WebReadyProbe()
	{
		try
		{
			using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler
			{
				AllowAutoRedirect = false
			});
			http.Timeout = TimeSpan.FromSeconds(2);
			using var resp = http.GetAsync("http://127.0.0.1:3080").GetAwaiter().GetResult();
			return true;
		}
		catch
		{
			return false;
		}
	}

	private bool HasDsh()
	{
		if (!IsAlive(_dshProc))
		{
			if (_dshTracker != null)
			{
				return !_dshTracker.Poll().HasValue;
			}
			return false;
		}
		return true;
	}

	private bool HasRunning()
	{
		if (!IsAlive(_llamaProc))
		{
			return HasDsh();
		}
		return true;
	}

	private int? ResolveDshPid(int wp, string? dd)
	{
		int? result = ProcessHelper.FindProcessByPort(3080);
		if (result.HasValue)
		{
			return result;
		}
		foreach (int item in ProcessHelper.FindChildPids(wp))
		{
			try
			{
				using Process process = Process.GetProcessById(item);
				bool flag;
				switch (process.ProcessName.ToLowerInvariant())
				{
				case "node":
				case "node.exe":
				case "electron":
				case "electron.exe":
					flag = true;
					break;
				default:
					flag = false;
					break;
				}
				if (flag)
				{
					return item;
				}
			}
			catch
			{
			}
		}
		using (List<int>.Enumerator enumerator = ProcessHelper.FindOrphanedDshProcesses(dd).GetEnumerator())
		{
			if (enumerator.MoveNext())
			{
				return enumerator.Current;
			}
		}
		return null;
	}

	private void PumpProcessStreams(Process proc, string tag, Action onExited)
	{
		Action<StreamReader> pump = delegate(StreamReader r)
		{
			try
			{
				string text;
				while ((text = r.ReadLine()) != null)
				{
					_logPending.Enqueue((tag + text, "INFO"));
				}
			}
			catch
			{
			}
		};
		Task task = Task.Run(delegate
		{
			pump(proc.StandardOutput);
		});
		Task task2 = Task.Run(delegate
		{
			pump(proc.StandardError);
		});
		Task.WhenAll(task, task2).ContinueWith(delegate (Task _)
		{
			// 释放权归泵本身: Stop 里提前 Dispose(Process) 会连带 Dispose 它的 StandardOutput/
			// StandardError 读取器, 读线程随即抛 ObjectDisposedException 被吞掉, 尾部日志永久丢失,
			// onExited 也会在进程还没退出时就触发。管道 EOF 之后再释放才不丢东西。
			try
			{
				proc.Dispose();
			}
			catch (Exception ex)
			{
				LogError(ex, "释放子进程对象失败(" + tag + ")");
			}
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)onExited, Array.Empty<object>());
		});
	}

	/// <summary>只摘走 Process 引用而不 Dispose：对象由 PumpProcessStreams 在管道 EOF 后释放。</summary>
	private static Process? DetachProc(ref Process? p)
	{
		Process? old = p;
		p = null;
		return old;
	}

	private void FlushLogs()
	{
		StringBuilder stringBuilder = new StringBuilder();
		if (!_logPending.IsEmpty)
		{
			int num = 0;
			while (num < 400 && _logPending.TryDequeue(out (string Text, string Level) item))
			{
				num++;
				string text = item.Text.TrimEnd();
				if (text.StartsWith("[dsh] ", StringComparison.Ordinal))
				{
					string content = text.Substring("[dsh] ".Length);
					if (IsDshNoise(content))
					{
						_dshHiddenCount++;
						continue;
					}
					FlushDshHiddenSummary(stringBuilder);
					if (text.Length > 600)
					{
						text = text.Substring(0, 600) + " ……[已截断]";
					}
				}
				if (text.StartsWith("[llama] ", StringComparison.Ordinal))
				{
					NoteLlamaMemoryLine(text);
				}
				if (!string.IsNullOrWhiteSpace(text) && (!(text == _lastLogLine) || text.StartsWith("[Perf] Error")))
				{
					_lastLogLine = text;
					// 界面显示也过脱敏(与 Linux LogHub.log 先 redact 再进环/界面同口径): DSH 自己的
					// 启动横幅 `dsh web: …?token=…` 会经尾随/泵流到这里, 不脱敏令牌就会明文摊在面板上。
					// run.log/环/agent 响应在 AppendRunLog 里各自已脱敏, 这里补的是 UI 这一路。
					stringBuilder.AppendLine(AppLog.Redact(text));
					AppendRunLog(text, item.Level);
					ParseTimings(text);
				}
			}
			if (_logPending.IsEmpty)
			{
				FlushDshHiddenSummary(stringBuilder);
			}
		}
		else
		{
			FlushDshHiddenSummary(stringBuilder);
		}
		if (stringBuilder.Length != 0)
		{
			bool follow = ShouldAutoScroll();
			double keepOffset = LogArea.VerticalOffset;
			LogArea.AppendText(stringBuilder.ToString());
			TruncateLogIfNeeded();
			if (follow)
			{
				LogArea.ScrollToEnd();
			}
			else
			{
				// 用户正在向上翻看：保持原滚动位置，不让新日志把视口拉回底部。
				LogArea.ScrollToVerticalOffset(keepOffset);
			}
		}
	}

	/// <summary>日志跟随开关：勾选自动滚动且用户当前没有向上翻看时才滚到底部。</summary>
	private bool ShouldAutoScroll()
	{
		return ChkAutoScroll.IsChecked == true && _logAutoFollow;
	}

	/// <summary>用户向上滚动后暂停自动跟随；滚回底部（或内容不足一屏）时恢复。</summary>
	private void LogArea_ScrollChanged(object sender, ScrollChangedEventArgs e)
	{
		if (e.ExtentHeight <= e.ViewportHeight)
		{
			_logAutoFollow = true;
			return;
		}
		bool atBottom = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 4.0;
		if (atBottom)
		{
			_logAutoFollow = true;
		}
		else if (e.VerticalChange < 0.0)
		{
			_logAutoFollow = false;
		}
	}

	private void FlushDshHiddenSummary(StringBuilder stringBuilder)
	{
		if (_dshHiddenCount <= 0)
		{
			return;
		}
		// 折叠只留计数会把原文彻底丢掉, 所以指一条能查到全文的路(DSH 的 boot log 是全量输出)
		string hint = string.IsNullOrEmpty(_dshBootLogPath) ? "" : (", 全文见 " + _dshBootLogPath);
		string summary = "[dsh] ……(已隐藏 " + _dshHiddenCount + " 行非日志内容" + hint + ")";
		_dshHiddenCount = 0;
		_lastLogLine = summary;
		stringBuilder.AppendLine(summary);
		AppendRunLog(summary);
	}

	private static bool IsDshNoise(string content)
	{
		if (string.IsNullOrWhiteSpace(content))
		{
			return false;
		}
		string trimmed = content.Trim();
		if (trimmed.Length == 0)
		{
			return false;
		}
		// 错误/诊断相关行一律保留（堆栈、模块解析错误等），避免隐藏排查信息
		string lowerTrimmed = trimmed.ToLowerInvariant();
		if (trimmed.StartsWith("at ", StringComparison.Ordinal) ||
			trimmed.StartsWith("^", StringComparison.Ordinal) ||
			lowerTrimmed.Contains("node:internal") ||
			lowerTrimmed.Contains("file:///") ||
			lowerTrimmed.Contains("imported from") ||
			lowerTrimmed.Contains("cannot find") ||
			lowerTrimmed.Contains("module") ||
			lowerTrimmed.Contains("require") ||
			lowerTrimmed.Contains("resolve") ||
			lowerTrimmed.Contains("throw"))
		{
			return false;
		}
		// 白名单收敛为强特征: 旧表含 started/ready/server/web/plugin 等宽子串,
		// node 启动横幅几乎全部命中, 隐藏功能形同虚设(2000 行上限很快滚掉关键报错)
		string lower = content.ToLowerInvariant();
		if (lower.Contains("dsh web") ||
			lower.Contains("listening on") ||
			lower.Contains("eaddrinuse") ||
			lower.Contains("127.0.0.1") ||
			lower.Contains("localhost") ||
			trimmed.StartsWith("ready in", StringComparison.Ordinal) ||
			lower.Contains("http://") ||
			lower.Contains("https://"))
		{
			return false;
		}
		return true;
	}

	private void TruncateLogIfNeeded()
	{
		if (LogArea.LineCount <= 2000)
		{
			return;
		}
		try
		{
			int characterIndexFromLineIndex = LogArea.GetCharacterIndexFromLineIndex(300);
			if (characterIndexFromLineIndex > 0)
			{
				LogArea.Text = LogArea.Text.Remove(0, characterIndexFromLineIndex);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "日志截断失败");
			string[] source = LogArea.Text.Split('\n');
			LogArea.Text = string.Join('\n', source.TakeLast(1700));
		}
	}

	/// <summary>
	/// 进运行日志环形缓冲并按时增量落盘。级别只给 ERROR/WARN 打标签(INFO 省略, 保持可读),
	/// agent 的 `logs?level=` 按这里存的级别过滤。文本一律先脱敏, 免得 DSH 启动横幅里的
	/// `?token=…` 被写进 run.log 与 logs 响应。
	/// </summary>
	private void AppendRunLog(string text, string level = "INFO")
	{
		lock (_runLogLock)
		{
			_runLogSeq++;
			_runRing.Enqueue((_runLogSeq, DateTimeOffset.Now, level, AppLog.Redact(text ?? "")));
			while (_runRing.Count > RunLogMaxLines)
			{
				_runRing.Dequeue();
			}
			// 增量落盘: 以前只在退出时整段写, 崩溃/被 taskkill 就把本次会话一行都不留
			// (实测被杀的那次 run.log 里一行都没有)。环形缓冲留 2000 行远大于 200 的
			// 触发阈值, 所以未落盘的行不会先被挤出缓冲。
			long now = Environment.TickCount64;
			if (_runLogSeq - _runLogFlushedSeq >= RunLogFlushLines || now - _runLogLastFlushTick >= RunLogFlushMs)
			{
				FlushRunLogLocked();
			}
		}
	}

	/// <summary>把缓冲里未落盘的行逐行写进 run.log（每行带自己的时间戳）。</summary>
	private void FlushRunLogLocked()
	{
		try
		{
			List<(string level, string text)> pending = new List<(string, string)>();
			foreach ((long seq, DateTimeOffset ts, string level, string text) in _runRing)
			{
				if (seq > _runLogFlushedSeq)
				{
					pending.Add((level, text));
				}
			}
			if (pending.Count > 0)
			{
				AppLog.WriteRunLines(pending);
			}
			_runLogFlushedSeq = _runLogSeq;
			_runLogLastFlushTick = Environment.TickCount64;
		}
		catch (Exception ex)
		{
			AppLog.WriteError("运行日志落盘失败: " + ex.Message);
		}
	}

	private void LogError(Exception ex, string context)
	{
		if (ex == null)
		{
			return;
		}
		string msg = $"{context}: {ex.GetType().Name}: {ex.Message}";
		string text = (string.IsNullOrWhiteSpace(ex.StackTrace) ? "" : ("    " + string.Join("    ", from x in ex.StackTrace.Split('\n').Take(3)
			select x.TrimEnd())));
		string text2 = msg + ((text.Length == 0) ? "" : ("\n" + text));
		AppLog.WriteError(text2);
		AppendRunLog(text2, "ERROR");
		try
		{
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
			{
				Log("[ERROR] " + msg);
			}, Array.Empty<object>());
		}
		catch
		{
		}
	}

	private void FlushRunLog()
	{
		lock (_runLogLock)
		{
			FlushRunLogLocked();
		}
	}

	/// <summary>
	/// 把"当前 Node 日志 + 最近错误/崩溃日志尾部 + 环境信息"一次性复制到剪贴板。
	/// 剪贴板可能被其它进程短暂占用，这里重试 3 次而不是直接失败。
	/// </summary>
	private void CopyDiagInfo_Click(object sender, RoutedEventArgs e)
	{
		// Node 专属日志窗已并入运行日志：诊断改为默认构成（环境信息 + 最近错误/崩溃日志尾部），
		// Node 安装细节可在「运行日志」里直接查看/全选复制。
		string text = AppLog.BuildDiagnostics();
		Exception? last = null;
		for (int attempt = 0; attempt < 3; attempt++)
		{
			try
			{
				System.Windows.Clipboard.SetText(text);
				NodeLogLine("📋 诊断信息已复制到剪贴板（" + text.Length + " 字符），可直接粘贴给维护者。");
				return;
			}
			catch (Exception ex)
			{
				last = ex;
				System.Threading.Thread.Sleep(120);
			}
		}
		NodeLogLine("复制到剪贴板失败：" + (last == null ? "未知错误" : last.Message) + "。可点【日志】按钮打开日志目录手动复制。");
	}

	/// <summary>非模态提示条：不阻塞调用流（finally 能立刻执行），到期自动隐藏。</summary>
	/// <summary>提示条级别：决定图标/边框/底色/停留时长。Error 才用暗红（低饱和），结果正常
	/// 的提示绝不再整块红底——「未发现可修复问题」以前也是红的，乍一看像出了大事。</summary>
	internal enum NoticeKind { Info, Success, Warn, Error }

	internal void ShowNotice(string message, bool isError = false)
	{
		ShowNotice(message, isError ? NoticeKind.Error : NoticeKind.Info);
	}

	internal void ShowNotice(string message, NoticeKind kind)
	{
		if (!Dispatcher.CheckAccess())
		{
			Dispatcher.BeginInvoke((Action)(() => ShowNotice(message, kind)));
			return;
		}
		// 调色板对齐 GitHub Dark：全部低饱和暗底, 靠图标与描边区分级别, 不再整块红底惊悚
		(System.Windows.Media.Color icon, string iconGlyph, System.Windows.Media.Color border,
		 System.Windows.Media.Color bg, int seconds) spec = kind switch
		{
			NoticeKind.Success => (FromRgb(0x3f, 0xb9, 0x50), "✓", FromRgb(0x23, 0x86, 0x36), FromRgb(0x10, 0x2a, 0x1e), 10),
			NoticeKind.Warn => (FromRgb(0xd2, 0x99, 0x22), "⚠", FromRgb(0x9e, 0x6a, 0x03), FromRgb(0x27, 0x21, 0x14), 18),
			NoticeKind.Error => (FromRgb(0xf8, 0x51, 0x49), "✕", FromRgb(0x8b, 0x2d, 0x2d), FromRgb(0x2d, 0x15, 0x18), 25),
			_ => (FromRgb(0x58, 0xa6, 0xff), "ℹ", FromRgb(0x3d, 0x44, 0x4d), FromRgb(0x1f, 0x29, 0x37), 10),
		};
		NoticeIcon.Text = spec.iconGlyph;
		NoticeIcon.Foreground = new SolidColorBrush(spec.icon);
		NoticeText.Text = message;
		NoticeBar.Background = new SolidColorBrush(spec.bg);
		NoticeBar.BorderBrush = new SolidColorBrush(spec.border);
		NoticeBar.Visibility = Visibility.Visible;
		if (_noticeTimer == null)
		{
			_noticeTimer = new System.Windows.Threading.DispatcherTimer();
			_noticeTimer.Tick += (_, _) =>
			{
				_noticeTimer?.Stop();
				NoticeBar.Visibility = Visibility.Collapsed;
			};
		}
		_noticeTimer.Stop();
		// 停留时长: 旧版 8s/12s 被反馈"停留短暂"——分级放宽, Error 最长 25s 且随时可 ✕
		_noticeTimer.Interval = TimeSpan.FromSeconds(spec.seconds);
		_noticeTimer.Start();
	}

	private static System.Windows.Media.Color FromRgb(byte r, byte g, byte b)
	{
		return System.Windows.Media.Color.FromRgb(r, g, b);
	}

	private void CloseNotice_Click(object s, RoutedEventArgs e)
	{
		_noticeTimer?.Stop();
		NoticeBar.Visibility = Visibility.Collapsed;
	}

	private void OpenLogDir_Click(object s, RoutedEventArgs e)
	{
		try
		{
			Directory.CreateDirectory(AppLog.LogDir);
			Process.Start(new ProcessStartInfo("explorer.exe", AppLog.LogDir)
			{
				UseShellExecute = true
			});
			Log("打开日志目录:" + AppLog.LogDir);
		}
		catch (Exception ex)
		{
			LogError(ex, "打开日志目录失败");
		}
	}

	private void Log(string text, string level = "INFO")
	{
		// 统一走 _logPending 批量通道(_logTimer 100ms → FlushLogs 合并 400 行/tick 一次
		// AppendText, 附带去重/DSH 噪音折叠)。以前这里自己 BeginInvoke+AppendText 每行刷
		// 一次 UI, DSH host 输出洪峰时每秒上百次布局/渲染——「日志过长卡顿」的主源。
		// run.log 留存与 /api/logs?level= 级别过滤由 FlushLogs 里的 AppendRunLog 完成,
		// 与轻量化模式无关(轻量化只降监测采样频率, 不碰日志与 API)。
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}
		if (text.Length > 2000)
		{
			// 单行超长(整段 JSON dump 之类)会把 TextBox 单行布局拖死
			text = text.Substring(0, 2000) + " …(截断, 原 " + text.Length.ToString() + " 字符)";
		}
		_logPending.Enqueue((text, level));
	}

	private void ClearLog_Click(object s, RoutedEventArgs e)
	{
		LogArea.Clear();
	}

	private void ParseTimings(string text)
	{
		// 日志状态机接管全部日志解析(相位/速度/进度/任务汇总/启动块)
		_llamaApi?.FeedLogLine(text);
	}

	private static string FT(double t)
	{
		t = Math.Max(0.0, t);
		if (!(t >= 10.0))
		{
			return (Math.Round(t * 10.0) / 10.0).ToString("F1");
		}
		return Math.Round(t).ToString();
	}

	private void StartPerfMonitor()
	{
		if (_perfCts != null)
		{
			return;
		}
		_perfCts = new CancellationTokenSource();
		_perfThread = new Thread((ThreadStart)delegate
		{
			try
			{
				_cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
				_cpuCounter.NextValue();
			}
			catch (Exception ex)
			{
				LogError(ex, "CPU 性能计数器初始化失败");
			}
			try
			{
				_diskReadCounter = new PerformanceCounter("LogicalDisk", "Disk Read Bytes/sec", "_Total");
				_diskReadCounter.NextValue();
				_diskWriteCounter = new PerformanceCounter("LogicalDisk", "Disk Write Bytes/sec", "_Total");
				_diskWriteCounter.NextValue();
			}
			catch (Exception ex2b)
			{
				LogError(ex2b, "磁盘计数器初始化失败");
			}
			try
			{
				using (System.Management.ManagementObjectSearcher mos = new System.Management.ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor"))
				{
					foreach (System.Management.ManagementObject o in mos.Get())
					{
						using (o)
						{
							string nm = (o["Name"]?.ToString() ?? "").Trim();
							if (!string.IsNullOrEmpty(nm))
							{
								_cpuName = $"{nm} · {o["NumberOfCores"]} 核 {o["NumberOfLogicalProcessors"]} 线程";
							}
							break;
						}
					}
				}
			}
			catch (Exception exCpu)
			{
				LogError(exCpu, "CPU 型号采集失败");
			}
			try
			{
				_ramAvailCounter = new PerformanceCounter("Memory", "Available MBytes");
				_ramAvailCounter.NextValue();
				using (System.Management.ManagementObjectSearcher mos = new System.Management.ManagementObjectSearcher("SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem"))
				{
					foreach (System.Management.ManagementObject o in mos.Get())
					{
						using (o)
						{
							_ramTotalBytes = Convert.ToDouble(o["TotalVisibleMemorySize"]) * 1024.0;
							break;
						}
					}
				}
			}
			catch (Exception ex2c)
			{
				LogError(ex2c, "物理内存统计初始化失败");
			}
			try
			{
				var cat = new PerformanceCounterCategory("Processor");
				var inst = cat.GetInstanceNames().Where(x => x != "_Total").OrderBy(x => int.TryParse(x, out var n) ? n : int.MaxValue).ToArray();
				_coreCounters = inst.Select(x => new PerformanceCounter("Processor", "% Processor Time", x)).ToArray();
				foreach (var c in _coreCounters)
				{
					c.NextValue();
				}
			}
			catch (Exception exCore)
			{
				LogError(exCore, "每核 CPU 计数器初始化失败");
			}
			try
			{
				var catNet = new PerformanceCounterCategory("Network Interface");
				_netCounters = catNet.GetInstanceNames()
					.Select(name => (name, rx: new PerformanceCounter("Network Interface", "Bytes Received/sec", name), tx: new PerformanceCounter("Network Interface", "Bytes Sent/sec", name)))
					.ToList();
				foreach (var (_, rx, tx) in _netCounters)
				{
					rx.NextValue();
					tx.NextValue();
				}
			}
			catch (Exception exNet)
			{
				LogError(exNet, "网卡计数器初始化失败");
			}
			_llamaApi = new LlamaApiMonitor(() =>
			{
				try
				{
					return GetLlamaPort();
				}
				catch
				{
					return 0;
				}
			});
			// 捕获局部引用: StopPerf 的 Join(3s) 超时后把 _perfCts 置 null, 而本线程
			// 可能还在 Sleep(监测页隐藏时最长 30s) —— 循环条件重读共享字段会 NRE 崩进程
			var perfCts = _perfCts;
			// 重采样的到期时刻(Environment.TickCount64, 无回绕): 0 = 立即可拍(首拍/被打断/档位切换)
			long heavyDueAt = 0;
			// 3s 熔断探针可用性: NVML 进程内取空 → 停用(nvidia-smi 绝不在轻量下 3s 一轮),
			// 熔断退回重拍节奏; 60s 后重试, NVML 晚装好也能恢复
			bool probeOk = true;
			long probeRetryAt = 0;
			bool prevIdle = false;
			while (perfCts != null && !perfCts.IsCancellationRequested)
			{
				// 档位计算(对齐 Linux 侧 core.Monitor._cadence/_watched):
				//   llama 存活判定 = 进程对象 或 API 在线(外部/接管实例, 与熔断轮询一致)
				//   轻量化(_trayMode 自动 或 托盘菜单手动)且无人看监测页 → 低频档; 否则正常档
				bool llamaNow = IsAlive(_llamaProc) || (_llamaApi != null && _llamaApi.Online);
				bool busyNow = llamaNow || DshAliveForPerf();
				bool watchedNow = !_trayMode && _monitorTabVisible;
				bool lightNow = _lightOn && !watchedNow;
				bool lightIdle = lightNow && !busyNow;
				// 全空闲轻量化驻留: 进入时把重拍推到 60s 后, 期间零采样(后台几乎零占用,
				// Linux light 分支同款语义); 一旦有服务出现, 退出时立即补拍
				if (lightIdle != prevIdle)
				{
					heavyDueAt = lightIdle ? Environment.TickCount64 + 60000 : 0;
					prevIdle = lightIdle;
				}
				if (!lightIdle && Environment.TickCount64 >= heavyDueAt)
				{
					try
					{
						HeavySample(llamaNow);
					}
					catch (Exception ex5)
					{
						LogError(ex5, "性能监控异常");
					}
					// 重拍节奏(对齐 Linux 侧 core.Monitor._cadence):
					//   轻量化 30s 一拍; 正常: 服务存活或监测页可见 3s, 否则 30s(Strata #4066)
					//   熔断不依赖重拍: 下面另有 3s 探针, 轻量下响应速度不降级
					int heavyGap;
					double cacheTtl;
					if (lightNow)
					{
						heavyGap = 30000;
						cacheTtl = 28.0;
					}
					else if (busyNow || watchedNow)
					{
						heavyGap = 3000;
						cacheTtl = 2.5;
					}
					else
					{
						heavyGap = 30000;
						cacheTtl = 24.0;
					}
					_gpuMonitor.CacheTtlSeconds = cacheTtl;
					heavyDueAt = Environment.TickCount64 + heavyGap;
				}
				else if (lightNow && llamaNow && _brkEnabledCache && (probeOk || Environment.TickCount64 >= probeRetryAt))
				{
					// 轻量化下的 3s 熔断轻探针: 只 NVML 进程内读显存(毫秒级、零子进程、零分配压力),
					// 其余采样保持低频。阈值走 UI 同步缓存; 命中只是门控, 最终判定由 UI 线程
					// CheckVramBreaker 读真实控件复核(配置刚改也不会误杀)
					try
					{
						List<GpuDevInfo> probe = NvmlMonitor.SamplePerDevice();
						if (probe.Count == 0)
						{
							probeOk = false;
							probeRetryAt = Environment.TickCount64 + 60000;
						}
						else
						{
							probeOk = true;
							if (!_vramBreakerTriggered)
							{
								double usedMb = 0.0;
								double totalMb = 0.0;
								foreach (GpuDevInfo g in probe)
								{
									usedMb += g.MemUsedMb;
									totalMb += g.MemTotalMb;
								}
								double thr = BitConverter.Int64BitsToDouble(_brkThrBits);
								bool hit = _brkTypeGbCache
									? usedMb / 1024.0 >= thr
									: totalMb > 0.0 && usedMb / totalMb * 100.0 >= thr;
								if (hit)
								{
									List<GpuDevInfo> probeSnap = probe;
									((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
									{
										CheckVramBreaker(probeSnap);
									}, Array.Empty<object>());
								}
							}
						}
					}
					catch (Exception exBrk)
					{
						LogError(exBrk, "熔断探针异常");
					}
				}
				if (lightNow)
				{
					SyncBreakerProbeCache();
				}
				// 打盹: 轻量档 3s(熔断探针节奏), 正常档 ≤5s(Linux _sleep_until_next 同理);
				// 且不睡过重拍到期时刻
				int nap = (int)Math.Min(Math.Max(heavyDueAt - Environment.TickCount64, 1), lightNow ? 3000 : 5000);
				if (SleepChunked(nap, lightNow))
				{
					_perfPulse = false;
					heavyDueAt = 0; // 提前醒(档位变了/有人开页/要求补拍): 立刻重算并重采一拍
				}
			}
		})
		{
			IsBackground = true
		};
		_perfThread.Start();
	}

	/// <summary>完整采样一拍(perf 线程): CPU/磁盘/内存/分核/网卡/GPU + llama API + BeginInvoke OnPerf。
	/// 轻量化模式只每 30s 走一次; 显存熔断不依赖这拍(perf 循环里有独立 3s 探针)。</summary>
	private void HeavySample(bool llamaNow)
	{
		Dictionary<string, string> d = new Dictionary<string, string>();
		try
		{
			if (_cpuCounter != null)
			{
				d["cpu"] = _cpuCounter.NextValue().ToString("F1");
			}
		}
		catch (Exception ex3)
		{
			d["cpu_err"] = ex3.Message;
		}
		try
		{
			if (_diskReadCounter != null)
			{
				d["disk_read"] = _diskReadCounter.NextValue().ToString("F0", CultureInfo.InvariantCulture);
			}
			if (_diskWriteCounter != null)
			{
				d["disk_write"] = _diskWriteCounter.NextValue().ToString("F0", CultureInfo.InvariantCulture);
			}
		}
		catch (Exception ex4b)
		{
			d["disk_err"] = ex4b.Message;
		}
		try
		{
			if (_ramAvailCounter != null && _ramTotalBytes > 0.0)
			{
				double availBytes = _ramAvailCounter.NextValue() * 1048576.0;
				d["ram_used"] = Math.Max(0.0, _ramTotalBytes - availBytes).ToString("F0", CultureInfo.InvariantCulture);
				d["ram_total"] = _ramTotalBytes.ToString("F0", CultureInfo.InvariantCulture);
			}
		}
		catch (Exception ex4c)
		{
			d["ram_err"] = ex4c.Message;
		}
		// llama-server /slots + /props + /metrics 采集: 存活即轮询(API 在线兜底接管实例)
		try
		{
			if (llamaNow)
			{
				_llamaApi?.PollFast();
				_llamaApi?.PollSlowIfNeeded();
				_llamaApi?.PollMetrics();
			}
		}
		catch (Exception exLp)
		{
			LogError(exLp, "llama /slots 采集异常");
		}
		try
		{
			if (_coreCounters != null && _coreCounters.Length > 0)
			{
				_corePcts = _coreCounters.Select(c => Math.Max(0.0, Math.Min(100.0, c.NextValue()))).ToArray();
			}
		}
		catch
		{
		}
		try
		{
			var rows = new List<(string, double, double)>();
			double rxSum = 0;
			foreach (var (name, rx, tx) in _netCounters)
			{
				double r = Math.Max(0.0, rx.NextValue()) / 1048576.0;
				double t = Math.Max(0.0, tx.NextValue()) / 1048576.0;
				rows.Add((name, r, t));
				rxSum += r;
			}
			_netSamples = rows;
			_netRxMbs = rxSum;
		}
		catch
		{
		}
		// 每重拍查询(NVML 为进程内直采, 开销极低): 2 倍频会让温度/功率卡在半数拍上显示无数据
		foreach (KeyValuePair<string, string> item in _gpuMonitor.QueryGpu())
		{
			d[item.Key] = item.Value;
		}
		// NVML/回退采样含进程外调用, 留在 perf 线程; UI 线程只做渲染
		var gpusNow = NvmlMonitor.SamplePerDevice();
		if (gpusNow.Count == 0)
		{
			gpusNow = NvmlMonitor.SampleViaNvidiaSmi();
		}
		List<GpuDevInfo> gpusSnapshot = gpusNow;
		Dictionary<string, string> dSnap = d;
		_lastPerfDict = dSnap;
		_lastPerfGpus = gpusSnapshot;
		_perfSampledAtUtc = DateTime.UtcNow;
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
		{
			OnPerf(dSnap, gpusSnapshot);
		}, Array.Empty<object>());
	}

	private void StopPerf()
	{
		_perfCts?.Cancel();
		_perfThread?.Join(3000);
		_perfCts = null;
		_perfThread = null;
		_gpuMonitor.StopGpuTempLoop();
		DisposePerfCounters();
		try
		{
			_llamaApi?.Dispose();
		}
		catch (Exception ex)
		{
			LogError(ex, "释放 llama API 监视器失败");
		}
		_llamaApi = null;
	}

	/// <summary>PDH 计数器是非托管句柄(每块网卡还是一对), 之前只释放了 CPU 那一个。
	/// perf 线程一旦支持重启(托盘轻量档), 泄漏就会按轮次累积。</summary>
	private void DisposePerfCounters()
	{
		try { _cpuCounter?.Dispose(); } catch (Exception ex) { LogError(ex, "释放 CPU 计数器失败"); }
		_cpuCounter = null;
		try { _diskReadCounter?.Dispose(); } catch (Exception ex) { LogError(ex, "释放磁盘读计数器失败"); }
		_diskReadCounter = null;
		try { _diskWriteCounter?.Dispose(); } catch (Exception ex) { LogError(ex, "释放磁盘写计数器失败"); }
		_diskWriteCounter = null;
		try { _ramAvailCounter?.Dispose(); } catch (Exception ex) { LogError(ex, "释放可用内存计数器失败"); }
		_ramAvailCounter = null;
		if (_coreCounters != null)
		{
			foreach (PerformanceCounter pc in _coreCounters)
			{
				try { pc.Dispose(); } catch (Exception ex) { LogError(ex, "释放核心计数器失败"); }
			}
			_coreCounters = null;
		}
		if (_netCounters != null)
		{
			foreach ((string _, PerformanceCounter rx, PerformanceCounter tx) in _netCounters)
			{
				try { rx.Dispose(); } catch (Exception ex) { LogError(ex, "释放网卡接收计数器失败"); }
				try { tx.Dispose(); } catch (Exception ex) { LogError(ex, "释放网卡发送计数器失败"); }
			}
			_netCounters = new List<(string name, PerformanceCounter rx, PerformanceCounter tx)>();
		}
	}

	/// <summary>
	/// 分块休眠(Linux 侧 core.Monitor._sleep_until_next 的等价实现): 每 ≤5s 醒一次复查——
	/// 窗口恢复/手动关轻量化/打开监测页/要求补拍, 都不必等完当前 30~60s 的长休眠。
	/// 返回 true = 提前醒(调用方应立即重算档位并补拍); 3s 档下等价于一次 Thread.Sleep。
	/// </summary>
	private bool SleepChunked(int sleepMs, bool light)
	{
		int slept = 0;
		while (slept < sleepMs)
		{
			int chunk = Math.Min(sleepMs - slept, 5000);
			Thread.Sleep(chunk);
			slept += chunk;
			if (_perfPulse)
			{
				return true;
			}
			if (_perfCts != null && _perfCts.IsCancellationRequested)
			{
				return true;
			}
			if (light && !_lightOn)
			{
				return true;
			}
			if (!_trayMode && _monitorTabVisible)
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>同步熔断探针配置缓存: UI 线程直读控件; perf 线程调用时 BeginInvoke 异步直读。</summary>
	private void SyncBreakerProbeCache()
	{
		if (!((DispatcherObject)this).Dispatcher.CheckAccess())
		{
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)new Action(SyncBreakerProbeCache), Array.Empty<object>());
			return;
		}
		_brkEnabledCache = ChkVramBreaker?.IsChecked == true;
		_brkTypeGbCache = ComboVramBreakerType?.SelectedIndex == 1;
		double thr;
		if (!double.TryParse(TxtVramBreakerVal?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out thr))
		{
			thr = double.MaxValue;
		}
		_brkThrBits = BitConverter.DoubleToInt64Bits(thr);
	}

	/// <summary>perf 线程安全读取 DSH 存活(对齐 Linux busy 判定里的 dsh.running)。
	/// _dshProc/_dshTracker 由 UI 线程改写, 这里捕获局部引用 + try/catch, 不碰控件。</summary>
	private bool DshAliveForPerf()
	{
		try
		{
			Process dp = _dshProc;
			if (dp != null && IsAlive(dp))
			{
				return true;
			}
			ProcessTracker tr = _dshTracker;
			return tr != null && tr.Poll() == null;
		}
		catch
		{
			return false;
		}
	}

	// 配置端口缓存: 采集线程读, 只在 UI 线程写(GetLlamaPort 直接读控件会跨线程异常,
	// 被 _portGetter 吞掉后配置端口永远到不了采集器——模型信息/生成速度全灭的根因)
	private volatile int _cachedLlamaPort;

	private int GetLlamaPort()
	{
		// UI 线程调用时刷新缓存; 采集线程只读缓存值
		if (Dispatcher.CheckAccess())
		{
			CacheLlamaPort();
		}
		// 1) 参数面板缓存的配置端口
		if (_cachedLlamaPort > 0)
		{
			return _cachedLlamaPort;
		}
		// 2) 命令行预览(含自定义参数): --port N 与 --port=N
		Match match = Regex.Match(_lastCmd ?? "", "--port[= ](\\d+)");
		if (match.Success)
		{
			return int.Parse(match.Groups[1].Value);
		}
		// 3) 采集端自动发现命中的端口
		if (_llamaApi != null && _llamaApi.ActivePort > 0)
		{
			return _llamaApi.ActivePort;
		}
		// 4) 未知 → 0, 由采集端自动发现兜底
		return 0;
	}

	/// <summary>读参数面板 port 控件值缓存下来。仅 UI 线程调用。</summary>
	private void CacheLlamaPort()
	{
		try
		{
			if (_pw.TryGetValue("port", out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) portPair)
				&& portPair.Item1.IsChecked == true)
			{
				// 勾选启用时控件值才可信(禁用时 BuildCmd 不发射 --port, 默认值 1234 是幌子)
				string ctlText = portPair.Item2 is System.Windows.Controls.ComboBox pcb ? pcb.Text
					: portPair.Item2 is System.Windows.Controls.TextBox ptb ? ptb.Text : "";
				if (int.TryParse((ctlText ?? "").Trim(), out int cfgPort) && cfgPort > 0 && cfgPort < 65536)
				{
					_cachedLlamaPort = cfgPort;
					return;
				}
			}
			_cachedLlamaPort = 0;
		}
		catch
		{
		}
	}

	// ── 监测标签页(Strata Monitor 复刻): 60 秒历史 + 图表/状态卡/Gauge/请求表 ──
	// 监测页是否可见(Strata #4066: 可见 3s / 不可见 30s 采样)
	private volatile bool _monitorTabVisible = true;

	// 托盘轻量模式: 最小化到托盘时置位(最小化到任务栏同样生效), 恢复窗口清除。
	// perf 线程读(volatile): OnPerf 走轻量路径(只推历史与熔断)
	private volatile bool _trayMode;

	// 轻量化开关(对齐 Linux 侧 core.Monitor.lightweight): 隐藏/最小化窗口自动开,
	// 托盘菜单"轻量化模式(后台低频保活)"可手动开/关; perf 线程读(volatile)。
	// 开且无人看监测页: 有服务存活 30s 一拍(历史/熔断仍生效), 全空闲 60s 纯休眠零采样。
	// ⚠ 轻量化只降监测采样频率——以下保证与之无关、任何模式下都成立（2026-11-28 审计钉死）:
	//   ① Agent API 全端点可用（_agentApi 随进程启动、只在退出时停止, 不受本开关影响）;
	//   ② 日志照常入环形缓冲并按阈值/时间落盘 run.log（AppendRunLog 无轻量化分支）;
	//   ③ IsLlamaRunning/IsDshRunning 是新鲜探测(进程句柄+实时端口扫描), 不依赖监测线程缓存。
	private volatile bool _lightOn;

	// 手动切换/恢复窗口/打开监测页时置位: perf 线程最长 60s 的休眠被立即打断补拍
	// (Linux 侧 core.Monitor._sleep_until_next ≤5s 复查唤醒的等价实现)
	private volatile bool _perfPulse;

	// 熔断配置缓存(UI 线程写, perf 线程 3s 探针读): 轻量化下探针不碰控件;
	// 最终判定仍由 UI 线程 CheckVramBreaker 读真实控件, 缓存只做探针门控
	private volatile bool _brkEnabledCache;
	private volatile bool _brkTypeGbCache;
	private long _brkThrBits = BitConverter.DoubleToInt64Bits(double.MaxValue);

	// 托盘菜单里的"轻量化模式"复选项(自动置位与手动勾选同步显示)
	private System.Windows.Forms.ToolStripMenuItem? _trayLightItem;

	private void MainTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
	{
		_monitorTabVisible = MainTabs?.SelectedIndex == 0;
		// 切回监测页立即用最近一拍数据重绘, 不等下一个采样周期(不可见时节奏最长达 30s)
		if (_monitorTabVisible && _lastPerfDict != null)
		{
			OnPerf(_lastPerfDict, _lastPerfGpus ?? new List<GpuDevInfo>());
		}
		// 同时打断 perf 线程的长休眠(空闲/轻量档最长 30~60s), 立刻采一拍新数据
		if (_monitorTabVisible)
		{
			_perfPulse = true;
		}
	}

	// 指标历史(时间窗: 丢超龄点而非超数点)。
	// 旧实现按 60 个"拍数"封顶 —— 采集拍随负载在 3s/30s/60s 间切换, 同样 60 拍的实际时间跨度
	// 从 3 分钟漂到 30 分钟: 活跃样本被旧空闲点挤到右缘只占曲线末梢(症状"曲线显示不完整/断点"),
	// 时间比例映射还会把大间隔当相邻直连。改成"超过窗口龄就淘汰"(上限兜底防内存), 曲线始终
	// 覆盖真实时间窗, 密度随拍频自适应。
	private sealed class Hist
	{
		private readonly TimeSpan _span;
		private readonly int _cap;

		public readonly List<double?> Values = new();
		public readonly List<DateTime> Ticks = new();

		public Hist()
		{
			_span = TimeSpan.FromSeconds(HistSpanSeconds);
			_cap = (int)(HistSpanSeconds / 2) + 40; // 最密 2s 一拍也放得下
		}

		public void Push(double? v)
		{
			DateTime t = DateTime.UtcNow;
			Values.Add(v);
			Ticks.Add(t);
			Trim(t);
		}

		private void Trim(DateTime t)
		{
			while (Ticks.Count > 0 && t - Ticks[0] > _span)
			{
				Values.RemoveAt(0);
				Ticks.RemoveAt(0);
			}
			while (Values.Count > _cap)
			{
				Values.RemoveAt(0);
				Ticks.RemoveAt(0);
			}
		}

		public double?[] Arr()
		{
			return Values.ToArray();
		}

		public DateTime[] Stamps()
		{
			return Ticks.ToArray();
		}

		public double Last()
		{
			for (int i = Values.Count - 1; i >= 0; i--)
			{
				if (Values[i].HasValue)
				{
					return Values[i]!.Value;
				}
			}
			return double.NaN;
		}

		public void Clear()
		{
			Values.Clear();
			Ticks.Clear();
		}
	}

	/// <summary>指标历史窗口跨度(秒)。XAML「历史趋势」标题同步引用。</summary>
	private const int HistSpanSeconds = 180;

	private readonly Hist _hCpu = new();
	private readonly Hist _hRam = new();
	private readonly Hist _hTemp = new();
	private readonly Hist _hPower = new();
	private readonly Hist _hTps = new();
	private readonly Hist _hPf = new();
	private readonly Hist _hCtx = new();
	private readonly Hist _hMtp = new();
	private readonly Hist _hGpuUtil = new();
	private readonly Hist _hGpuMem = new();
	private readonly Hist _hNet = new();
	private readonly Hist _hNetTx = new();

	// 每核 CPU 与网卡采样(perf 线程写, UI 读)
	private PerformanceCounter[]? _coreCounters;
	private double[] _corePcts = Array.Empty<double>();
	private List<(string name, double rx, double tx)> _netSamples = new();
	private double _netRxMbs;

	// Strata dark tokens: accent/info/warn/danger
	private static readonly System.Windows.Media.Color ToneAccent = System.Windows.Media.Color.FromRgb(0x34, 0xd3, 0x99);
	private static readonly System.Windows.Media.Color ToneAccent2 = System.Windows.Media.Color.FromRgb(0x24, 0x94, 0x6b);
	private static readonly System.Windows.Media.Color ToneInfo = System.Windows.Media.Color.FromRgb(0x3a, 0xa9, 0xff);
	private static readonly System.Windows.Media.Color ToneWarn = System.Windows.Media.Color.FromRgb(0xf5, 0xb5, 0x3d);

	// 副行信息: GPU 数量/名称, CPU 型号拓扑(性能线程初始化时采集)
	private string _cpuName = "处理器";

	// llama-server HTTP 采集: /slots 差分 + /props 模型信息 + 事件流
	private LlamaApiMonitor? _llamaApi;

	// 扩展采集: 磁盘读写/物理内存/能耗积分(GPU 功率 × 采样间隔)
	private PerformanceCounter? _diskReadCounter;
	private PerformanceCounter? _diskWriteCounter;
	private PerformanceCounter? _ramAvailCounter;
	private double _ramTotalBytes;
	private List<(string name, PerformanceCounter rx, PerformanceCounter tx)> _netCounters = new();

	// 追加采样点并重绘 spark(与 SparkChart 同规格)
	private void PushChart(SparkChart c, Hist h, double? v, double max, string unit, System.Windows.Media.Color tone)
	{
		h.Push(v);
		c.SetSeries(h.Arr(), null, max, unit, h.Stamps(), tone, ToneAccent2, "", "");
	}

	// 数据来源徽标: 有效="实测", 失效="无数据"; src 非空时显示来源
	private static void SetBadge(System.Windows.Controls.TextBlock b, bool ok, string src = "实测")
	{
		b.Text = ok ? src : "无数据";
		b.Background = new SolidColorBrush(ok ? System.Windows.Media.Color.FromArgb(0x1f, 0x34, 0xd3, 0x99) : System.Windows.Media.Color.FromArgb(0x22, 0x8b, 0x94, 0x9e));
		b.Foreground = new SolidColorBrush(ok ? System.Windows.Media.Color.FromRgb(0x4a, 0xde, 0x80) : System.Windows.Media.Color.FromRgb(0x9a, 0xa7, 0xb3));
	}

	// Llama 状态卡(全字段)
	private void UpdatePhaseCard()
	{
		var api = _llamaApi;
		bool llamaUp = IsAlive(_llamaProc);
		bool online = api != null && api.Online && llamaUp;
		string phase = api?.Phase ?? "idle";
		var slots = api?.SlotsSnapshot() ?? new List<LlamaApiMonitor.SlotInfo>();
		var act = slots.FirstOrDefault(x => x.Processing);

		// ctx 合并(slots API 优先, release/启动块兜底)
		long ctxUsed = api != null && api.CtxUsed >= 0 ? api.CtxUsed : api?.LogCtxUsed ?? -1;
		long ctxTotal = api?.CtxTotal ?? 0;
		if (ctxTotal <= 0)
		{
			long bt = api?.Boot?.NCtxSlot ?? 0;
			if (bt > 0)
			{
				ctxTotal = bt;
			}
		}
		string ctxText = ctxUsed >= 0 && ctxTotal > 0 ? $"{FmtTok(ctxUsed)} / {FmtTok(ctxTotal)}" : "—";
		string ctxPct = ctxUsed >= 0 && ctxTotal > 0 ? $" ({ctxUsed * 100.0 / ctxTotal:F0}%)" : "";

		// 相位文案与配色(decoding=cyan, prompt=green, 离线=danger)
		string phaseText;
		System.Windows.Media.Color pillBg;
		System.Windows.Media.Color pillFg;
		if (!llamaUp)
		{
			phaseText = ActiveEngineKind() + " 离线"; // arcint 变体不写死 llama
			pillBg = System.Windows.Media.Color.FromArgb(0x2e, 0xff, 0x5a, 0x6e);
			pillFg = System.Windows.Media.Color.FromRgb(0xff, 0x8a, 0x98);
		}
		else if (!online)
		{
			phaseText = "未知（API）";
			pillBg = System.Windows.Media.Color.FromArgb(0x2e, 0xf5, 0xb5, 0x3d);
			pillFg = System.Windows.Media.Color.FromRgb(0xf8, 0xc9, 0x6a);
		}
		else if (phase == "decoding")
		{
			phaseText = "生成中";
			pillBg = System.Windows.Media.Color.FromArgb(0x2e, 0x7c, 0xd7, 0xf7);
			pillFg = System.Windows.Media.Color.FromRgb(0x7c, 0xd0, 0xff);
		}
		else if (phase == "prompt_processing")
		{
			phaseText = "Prompt 处理中";
			pillBg = System.Windows.Media.Color.FromArgb(0x2e, 0x34, 0xd3, 0x99);
			pillFg = System.Windows.Media.Color.FromRgb(0x4a, 0xde, 0x80);
		}
		else
		{
			phaseText = "空闲";
			pillBg = System.Windows.Media.Color.FromArgb(0x1a, 0x8e, 0x97, 0x9f);
			pillFg = System.Windows.Media.Color.FromRgb(0x8b, 0x9a, 0xa9);
		}
		if (_vramBreakerTriggered)
		{
			phaseText = "已熔断";
			pillBg = System.Windows.Media.Color.FromArgb(0x2e, 0xff, 0x5a, 0x6e);
			pillFg = System.Windows.Media.Color.FromRgb(0xff, 0x8a, 0x98);
		}
		MonPhaseText.Text = phaseText;
		MonPhaseText.Foreground = new SolidColorBrush(pillFg);
		MonPhasePill.Background = new SolidColorBrush(pillBg);
		MonPhasePill.BorderBrush = new SolidColorBrush(pillBg);

		// 模型名: /props 别名/文件名 > 启动行 loading model > 未加载
		string modelName = api?.Model?.Name;
		if (string.IsNullOrEmpty(modelName) && api != null && !string.IsNullOrEmpty(api.Boot?.Model))
		{
			modelName = api.Boot.Model[(api.Boot.Model.LastIndexOf('/') + 1)..].Replace('\\', '/');
		}
		MonModelName.Text = string.IsNullOrEmpty(modelName) ? (llamaUp ? "已连接 · 模型未报告" : "未加载模型") : modelName;

		// KV 缓存命中: 活动槽 cached/prompt
		string cacheHitText = "";
		if (act != null && act.NPromptTokens > 0 && act.NPromptCache > 0)
		{
			cacheHitText = $" · 缓存命中 {Math.Min(100.0, act.NPromptCache * 100.0 / act.NPromptTokens):F1}%";
		}

		// 任务已运行(started_at 起算)
		string elapsedText = "";
		if (online && phase != "idle" && api?.TaskStartedAt is DateTime t0)
		{
			double el = (DateTime.Now - t0).TotalSeconds;
			if (el >= 0)
			{
				elapsedText = $"已运行 {FmtEta(el)}";
			}
		}

		// n_remain>0 表示设了上限; -1/0 = 不限
		bool hasLimit = act != null && act.NRemain > 0;
		string remainText = hasLimit ? FmtTok(act.NRemain) : "不限";
		double barPct = -1.0;
		string leftText;
		string rightText;
		if (online && phase == "prompt_processing")
		{
			// 预填充: 进度/速度/耗时 + ETA。
			// b12774+ 不再逐拍打印 "prompt processing, progress=..." 行 —— 进度/速度以 /slots 为准, 日志行(旧 build)优先
			double prog = api?.PromptProgress ?? 0.0;
			long total = api?.PromptTotalTokens ?? 0;
			double spd = api?.LogPromptSpeed ?? 0.0;
			double processed = act != null && act.NPromptProcessed > 0 ? act.NPromptProcessed : total * prog;
			if (act != null && act.NPromptTokens > 0)
			{
				total = act.NPromptTokens;
				processed = act.NPromptProcessed;
				prog = total > 0 ? Math.Min(1.0, processed / (double)total) : 0.0;
				if (spd <= 0)
				{
					spd = api.PromptTps;
				}
			}
			Stat1Label.Text = "已处理 Prompt";
			Stat1Val.Text = processed > 0 ? FmtTok(processed) : "—";
			Stat1Unit.Text = "tokens";
			Stat2Label.Text = "Prompt 速度";
			Stat2Val.Text = spd > 0 ? FT(spd) : "—";
			Stat3Label.Text = "已耗时";
			double elapsed = api?.PromptElapsedS ?? 0.0;
			if (elapsed <= 0 && act?.TaskId != null)
			{
				// 新 build 无逐拍耗时行: 从任务出现时刻起算
				elapsed = api?.SlotTaskElapsedS ?? 0.0;
			}
			Stat3Val.Text = elapsed > 0 ? elapsed.ToString("F1") : "—";
			Stat3Unit.Text = "s";
			leftText = api?.LogTaskId is long pt ? $"Prompt 处理中 · 任务 #{pt}" : "Prompt 处理中";
			double eta = spd > 0 && total > 0 ? Math.Max(0.0, (1.0 - prog) * total / spd) : -1.0;
			rightText = $"prompt {FmtTok(total)} tokens · 上下文 {ctxText}{ctxPct}" + (eta > 0 ? $" · 预计剩余 {FmtEta(eta)}" : "") + cacheHitText;
			// 真进度(slots 已处理/总数)优先; 拿不到时摆上下文占用(预填充期 ctx 快速上升, 真实信号)而非脉冲
			if (prog > 0)
			{
				SetMonBar("Prompt 预填充进度", ToneInfo, prog * 100.0);
			}
			else if (ctxUsed >= 0 && ctxTotal > 0)
			{
				SetMonBar("上下文占用", ToneAccent, Math.Min(100.0, ctxUsed * 100.0 / ctxTotal));
			}
			else
			{
				SetMonBar("", ToneInfo, null);
			}
		}
		else if (online && phase == "decoding")
		{
			// 生成: 已解码/实时速度/任务均速 + 进度与 ETA(仅设了 n_remain 上限时)。
			// tg_3s 逐拍行 b12774+ 已移除: 实时速度走 /slots 差分, 均速走任务汇总(eval time 行仍保留)
			long decodedNow = act != null && act.NDecoded > 0 ? act.NDecoded : api.LogNDecoded;
			double live = api.Tg3sTps ?? (act?.GenSpeed ?? 0.0);
			double avg = api.TgTps ?? api.GenTps;
			Stat1Label.Text = "已解码";
			Stat1Val.Text = FmtTok(decodedNow);
			Stat1Unit.Text = "tokens";
			Stat2Label.Text = "实时速度";
			Stat2Val.Text = live > 0 ? FT(live) : "—";
			Stat3Label.Text = "任务均速";
			Stat3Val.Text = avg > 0 ? FT(avg) : "—";
			Stat3Unit.Text = "t/s";
			if (hasLimit && decodedNow > 0)
			{
				barPct = Math.Min(100.0, decodedNow * 100.0 / (decodedNow + act.NRemain));
			}
			long? taskNo = api?.LogTaskId ?? act?.TaskId;
			leftText = taskNo is long dt ? $"生成中 · 任务 #{dt}" + (api.IsChild == true ? " · 子任务" : "") : "生成中";
			double eta = hasLimit && live > 0 ? act.NRemain / live : -1.0;
			rightText = $"剩余 {remainText} tokens · 上下文 {ctxText}{ctxPct}" + (eta > 0 ? $" · 预计完成 {FmtEta(eta)}" : "") + cacheHitText;
			// 条只摆真实量: 设了生成上限 = 配额进度; 没设上限(最常见) = 上下文占用(随生成真实上升);
			// 两者都不可得才空条 —— 绝不来回荡的假进度
			if (barPct >= 0)
			{
				SetMonBar("生成配额进度", ToneInfo, barPct);
			}
			else if (ctxUsed >= 0 && ctxTotal > 0)
			{
				SetMonBar("上下文占用", ToneAccent, Math.Min(100.0, ctxUsed * 100.0 / ctxTotal));
			}
			else
			{
				SetMonBar("", ToneInfo, null);
			}
		}
		else
		{
			// 空闲/离线/熔断: idle-note + 上次任务
			var lt = api?.LastTask;
			Stat1Label.Text = "上次输出";
			Stat1Val.Text = (lt?.TotalTokens ?? lt?.DecodedTokens) is long tok && tok > 0 ? FmtTok(tok) : "—";
			Stat1Unit.Text = "tokens";
			Stat2Label.Text = "任务均速";
			Stat2Val.Text = (lt?.GenSpeed ?? lt?.AvgTps) is double gs && gs > 0 ? FT(gs) : "—";
			Stat3Label.Text = "上下文占用";
			Stat3Val.Text = ctxText;
			Stat3Unit.Text = ctxPct;
			// 空闲: 条退隐为上次任务的上下文占用(有数才摆), 与上方 Stat3 同源
			if (ctxUsed >= 0 && ctxTotal > 0)
			{
				SetMonBar("上下文占用", ToneAccent2, Math.Min(100.0, ctxUsed * 100.0 / ctxTotal));
			}
			else
			{
				SetMonBar("", ToneAccent2, null);
			}
			leftText = _vramBreakerTriggered ? "显存熔断已触发，llama 已停止" : (llamaUp ? "空闲 · 等待新任务" : "llama 未启动");
			rightText = "";
			if (lt != null)
			{
				var parts = new List<string>();
				if ((lt.TotalTokens ?? lt.DecodedTokens) is long ltk && ltk > 0)
				{
					parts.Add($"{FmtTok(ltk)} tokens");
				}
				if (lt.Duration > 0)
				{
					parts.Add($"{lt.Duration:F1}s");
				}
				if ((lt.GenSpeed ?? lt.AvgTps) is double la && la > 0)
				{
					parts.Add($"均速 {FT(la)} t/s");
				}
				if (lt.PromptSpeed is double lps && lps > 0)
				{
					parts.Add($"预填充 {FT(lps)} t/s");
				}
				if (lt.Truncated)
				{
					parts.Add("已截断");
				}
				if (parts.Count > 0)
				{
					rightText = $"上次 #{lt.TaskId}: " + string.Join(" · ", parts);
				}
			}
			if (ctxUsed >= 0 && ctxTotal > 0)
			{
				rightText += (rightText.Length > 0 ? " · " : "") + $"上下文 {ctxText}{ctxPct}";
			}
		}
		if (elapsedText.Length > 0)
		{
			rightText += (rightText.Length > 0 ? " · " : "") + elapsedText;
		}
		MonPhaseLabel.Text = leftText;
		MonPhaseLabel.ToolTip = null;
		MonPhaseDetail.Text = rightText;

		UpdateModelInfoCard(api);
		UpdateEventFeed(api);
	}

	private bool _synthGpuLogged;
	// llama 更新/变体安装互斥: 按钮检查、变体窗口两个入口共用(启动后台检查已移除)
	private bool _llamaUpdBusy;
	// 真退出标志: Shutdown 会再次触发 Window_Closing, 没有它托盘分支会重新 Hide 窗口造成僵尸进程
	private bool _exiting;

	// llama.cpp 变体(分支): 名称/仓库/目录, 随方案配置持久化
	private List<Models.LlamaVariant> _llamaVariants = new();

	// 「🔍 扫描本机」已登记的安装: 序列化进 LlamaDSH_Launcher_config.json 顶层的
	// LlamaScanHits 字段(与方案表 Profiles 同级, 全局层、不属于任何方案)。
	// LoadLlamaVariants 把其中本方案缺失的条目自动合并进变体表——切换方案不再需要重新扫描。
	private List<Models.LlamaScanRecord> _llamaScanHits = new();
	private string _activeVariant = "";

	private bool _variantGuard;

	// WMI 显卡友好名(一次性缓存): "AMD Radeon RX 7900 XTX"
	private string? _gpuFriendlyName;

	private string GpuFriendlyName()
	{
		if (_gpuFriendlyName != null)
		{
			return _gpuFriendlyName;
		}
		try
		{
			// iGPU/独显混装时 WMI 顺序不保证: 优先取独显特征名(Arc/GeForce/Radeon), 否则退回第一个
			string first = "";
			using var mos = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
			foreach (System.Management.ManagementObject o in mos.Get())
			{
				using (o)
				{
					var nm = o["Name"]?.ToString()?.Trim();
					if (string.IsNullOrWhiteSpace(nm))
					{
						continue;
					}
					if (first.Length == 0)
					{
						first = nm;
					}
					if (nm.Contains("Arc", StringComparison.OrdinalIgnoreCase) || nm.Contains("GeForce", StringComparison.OrdinalIgnoreCase) || nm.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
					{
						_gpuFriendlyName = nm;
						break;
					}
				}
			}
			_gpuFriendlyName ??= first.Length > 0 ? first : null;
		}
		catch
		{
		}
		_gpuFriendlyName ??= "GPU(系统聚合)";
		return _gpuFriendlyName;
	}

	// 按显卡厂商挑 llama.cpp 预编译后端: NVIDIA=CUDA, Intel=SYCL(原生低比特内核), AMD/未知=Vulkan
	private string LlamaBackendPreference()
	{
		string g = GpuFriendlyName();
		if (g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || g.Contains("GeForce", StringComparison.OrdinalIgnoreCase) || g.Contains("RTX", StringComparison.OrdinalIgnoreCase) || g.Contains("GTX", StringComparison.OrdinalIgnoreCase))
		{
			return "cuda";
		}
		if (g.Contains("Intel", StringComparison.OrdinalIgnoreCase) || g.Contains("Arc", StringComparison.OrdinalIgnoreCase) || g.Contains("Iris", StringComparison.OrdinalIgnoreCase))
		{
			return "sycl";
		}
		return "vulkan";
	}

	// 方案里显式选的后端(""=自动); 生效后端 = 显式优先, 否则按厂商探测
	private bool _backendGuard;

	/// <summary>读下拉框里的显式选择。必须在 UI 线程调用(读 WPF 控件)。</summary>
	private string ComboBackendChoice()
	{
		if (ComboLlamaBackend?.SelectedItem is not System.Windows.Controls.ComboBoxItem item)
		{
			return "";
		}
		return BackendChoice.Normalize(item.Tag as string);
	}

	/// <summary>按方案值选下拉项; 不认识的值(或旧配置里没这个字段)落回「自动」。</summary>
	private void SetComboBackendChoice(string choice)
	{
		string want = BackendChoice.Normalize(choice);
		_backendGuard = true;
		int idx = 0;
		if (ComboLlamaBackend != null)
		{
			for (int i = 0; i < ComboLlamaBackend.Items.Count; i++)
			{
				if (ComboLlamaBackend.Items[i] is System.Windows.Controls.ComboBoxItem it
					&& BackendChoice.Normalize(it.Tag as string) == want)
				{
					idx = i;
					break;
				}
			}
			ComboLlamaBackend.SelectedIndex = idx;
		}
		_backendGuard = false;
		RefreshBackendHint();
	}

	/// <summary>把「生效后端」写进旁边的说明, 免得用户选完不知道实际取哪个包。</summary>
	private void RefreshBackendHint()
	{
		if (LblBackendHint == null)
		{
			return;
		}
		string kind = ActiveEngineKind();
		if (kind != "llama")
		{
			LblBackendHint.Text = $"后端选择只作用于 llama.cpp 预编译包下载/装变体（对 {kind} 变体无效）";
			return;
		}
		LblBackendHint.Text = BackendChoice.Hint(ComboBackendChoice(), LlamaBackendPreference());
	}

	private void LlamaBackend_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
	{
		if (_backendGuard)
		{
			return;
		}
		string c = ComboBackendChoice();
		RefreshBackendHint();
		string label = (c.Length > 0) ? c : ("自动(" + LlamaBackendPreference() + ")");
		string note = IsLlamaRunning() ? "；正在跑的 Llama 仍用当前目录里的二进制，下次检查更新/安装变体时才按新后端取包" : "";
		Log("[后端] llama.cpp 预编译后端已设为 " + label + note);
		try
		{
			_profiles[_currentProfile] = BuildConfig();
			SaveConfigFile();
		}
		catch (Exception ex)
		{
			LogError(ex, "保存 Llama 后端选择");
		}
	}

	/// <summary>当前生效的后端(供下载/检查更新用)。必须在 UI 线程调用; 后台线程请用 BackendChoice.Resolve(读到的 choice, 探测值)。</summary>
	private string ResolveBackend()
	{
		return BackendChoice.Resolve(ComboBackendChoice(), LlamaBackendPreference());
	}

	// 真进度条: pct 有值=决定填充, 无值=不定态滑块
	/// <summary>推理状态条（2026-12-03 重设计，参照 Strata monitor：进度不可知就摆真实量，绝不做
	/// 来回荡的脉冲动画——假进度被用户点名批评）。caption 声明条的语义（预填充进度/生成配额进度/
	/// 上下文占用），pct=null 表示本相态没有真实量可摆 → 空条+空标签，绝不自欺。</summary>
	private void SetMonBar(string caption, System.Windows.Media.Color tone, double? pct)
	{
		MonBarCaption.Text = pct.HasValue ? caption : "";
		MonBarFill.Background = new SolidColorBrush(tone);
		double w = MonBar.ActualWidth;
		// 兜底停掉历史遗留的脉冲动画(本版已不再发起)
		MonBarFill.BeginAnimation(System.Windows.FrameworkElement.WidthProperty, null);
		if (!pct.HasValue || w <= 0)
		{
			MonBarFill.Width = 0.0;
			return;
		}
		MonBarFill.Width = Math.Max(0.0, Math.Min(1.0, pct.Value / 100.0)) * w;
	}


	// 时长: 42s / 3m12s / 1h02m
	private static string FmtEta(double sec)
	{
		if (sec <= 0)
		{
			return "—";
		}
		if (sec < 60)
		{
			return $"{sec:F0}s";
		}
		if (sec < 3600)
		{
			return $"{(int)(sec / 60)}m{(int)sec % 60:D2}s";
		}
		return $"{(int)(sec / 3600)}h{(int)(sec / 60) % 60:D2}m";
	}

	// Slot 表
	private static string FmtTok(double n)
	{
		if (n >= 1000000.0)
		{
			return (n / 1000000.0).ToString("0.#") + "M";
		}
		if (n >= 1000.0)
		{
			return (n / 1000.0).ToString("0.#") + "K";
		}
		return ((long)n).ToString();
	}

	// 模型信息卡
	private void UpdateModelInfoCard(LlamaApiMonitor? api)
	{
		var m = api?.Model;
		if (m == null || (string.IsNullOrEmpty(m.Path) && string.IsNullOrEmpty(m.Name)))
		{
			return;
		}
		MiName.Text = string.IsNullOrEmpty(m.Name) ? "—" : m.Name;
		MiPath.Text = "路径 " + (string.IsNullOrEmpty(m.Path) ? "—" : m.Path);
		MiFtype.Text = m.Ftype;
		MiParams.Text = m.NParams.HasValue ? FmtTok(m.NParams.Value) : "—";
		MiSize.Text = m.FileSize.HasValue ? m.FileSize.Value >= 1073741824L ? $"{m.FileSize.Value / 1073741824.0:F2} GB" : $"{m.FileSize.Value / 1048576.0:F0} MB" : "—";
		MiEmbd.Text = m.NEmbd?.ToString() ?? "—";
		MiVocab.Text = m.NVocab?.ToString() ?? "—";
		long? nctx = m.NCtx ?? api?.Boot?.NCtxSlot;
		if (nctx == null)
		{
			var sl = api?.SlotsSnapshot();
			var c = sl?.FirstOrDefault(x => x.NCtx > 0);
			nctx = c?.NCtx;
		}
		MiCtx.Text = nctx?.ToString() ?? "—";
		MiCtxTrain.Text = m.NCtxTrain?.ToString() ?? (nctx != null ? "≥ " + nctx : "—");
		MiVocabType.Text = string.IsNullOrEmpty(m.VocabType) ? "—" : m.VocabType;
		var mods = new List<string>();
		if (m.Vision)
		{
			mods.Add("vision");
		}
		if (m.Video)
		{
			mods.Add("video");
		}
		if (m.Audio)
		{
			mods.Add("audio");
		}
		MiModal.Text = mods.Count > 0 ? string.Join(" · ", mods) : "—";
	}

	// 事件流
	private void UpdateEventFeed(LlamaApiMonitor? api)
	{
		if (api == null)
		{
			return;
		}
		var evs = api.EventsSnapshot();
		if (api.TotalEvents == _eventFeedCount)
		{
			return;
		}
		_eventFeedCount = api.TotalEvents;
		MonEventCount.Text = $"{evs.Count} / 200";
		var list = new List<object>(evs.Count);
		for (int i = evs.Count - 1; i >= 0; i--)
		{
			var e = evs[i];
			var color = e.Level == "error" ? Color.FromRgb(0xff, 0x8a, 0x98)
				: e.Level == "warn" ? Color.FromRgb(0xf8, 0xc9, 0x6a)
				: e.Level == "ok" ? Color.FromRgb(0x4a, 0xde, 0x80)
				: Color.FromRgb(0x8b, 0x9a, 0xa9);
			list.Add(new
			{
				Line = $"{e.Ts:HH:mm:ss}  {e.Msg}",
				LevelColor = new SolidColorBrush(color),
			});
		}
		MonEventFeed.ItemsSource = list;
	}

	private long _eventFeedCount;

	private static Grid CreateBar(double pct, Color color, double height)
	{
	var g = new Grid { Height = height, Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x21, 0x2b)) };
	g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0, Math.Min(100.0, pct)), GridUnitType.Star) });
	g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0, 100 - Math.Min(100.0, pct)), GridUnitType.Star) });
	g.Children.Add(new Border { Background = new SolidColorBrush(color), CornerRadius = new CornerRadius(2) });
	return g;
	}
	// 保存监测页快照(Strata Save Monitor screenshot): 渲染面板为 PNG
	private void Snapshot_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)MonitorRoot.ActualWidth, (int)MonitorRoot.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
			rtb.Render(MonitorRoot);
			var dlg = new Microsoft.Win32.SaveFileDialog
			{
				Filter = "PNG 图片|*.png",
				FileName = $"monitor-{DateTime.Now:yyyyMMdd-HHmmss}.png"
			};
			if (dlg.ShowDialog() != true)
			{
				return;
			}
			var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
			enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
			using FileStream fs = File.Open(dlg.FileName, FileMode.Create);
			enc.Save(fs);
			Log("已保存监测快照: " + dlg.FileName);
		}
		catch (Exception ex)
		{
			LogError(ex, "保存监测快照失败");
		}
	}

	private Dictionary<string, string>? _lastPerfDict;
	private List<GpuDevInfo>? _lastPerfGpus;

	// 最近一拍重采样的 UTC 时刻(Agent /api/monitor 用来自报数据年龄)
	private DateTime _perfSampledAtUtc;

	/// <summary>
	/// 托盘轻量模式性能路径(重拍, 30s 一次): 只做历史序列入库与显存熔断复核, 不碰任何视觉元素。
	/// 熔断响应不靠这拍 —— perf 循环在轻量下有独立 3s 显存探针(NVML 进程内直读), 降频不降级。
	/// 全空闲时重拍退到 60s 且零采样。
	/// </summary>
	private void TrayLightPerf(Dictionary<string, string> d, List<GpuDevInfo> gpusPre)
	{
		var api = _llamaApi;
		if (api != null)
		{
			var (gSpd, pSpd, _) = api.Speeds();
			_hTps.Push(gSpd > 0.0 ? gSpd : null);
			_hPf.Push(pSpd > 0.0 ? pSpd : null);
			long ctxUsed = api.CtxUsed >= 0 ? api.CtxUsed : (api.LogCtxUsed ?? -1);
			_hCtx.Push(ctxUsed >= 0 ? ctxUsed : null);
			_hMtp.Push(api.MtpAcceptance is double acc ? acc * 100.0 : null);
		}
		else
		{
			_hTps.Push(null);
			_hPf.Push(null);
			_hCtx.Push(null);
			_hMtp.Push(null);
		}
		if (gpusPre.Count > 0)
		{
			var temps = gpusPre.Where(x => x.Temp > 0).ToArray();
			double pw = gpusPre.Sum(x => x.Power);
			_hGpuUtil.Push(gpusPre.Average(x => x.Util));
			_hGpuMem.Push(gpusPre.Sum(x => x.MemUsedMb) / 1024.0);
			_hTemp.Push(temps.Length > 0 ? temps.Max(x => x.Temp) : null);
			_hPower.Push(pw > 0 ? pw : null);
		}
		else
		{
			_hGpuUtil.Push(null);
			_hGpuMem.Push(null);
			_hTemp.Push(null);
			_hPower.Push(null);
		}
		if (d.TryGetValue("ram_used", out string vRu) && d.TryGetValue("ram_total", out string vRt)
			&& double.TryParse(vRu, NumberStyles.Float, CultureInfo.InvariantCulture, out var vRu2)
			&& double.TryParse(vRt, NumberStyles.Float, CultureInfo.InvariantCulture, out var vRt2)
			&& vRt2 > 0.0)
		{
			_hRam.Push(vRu2 / 1073741824.0);
		}
		else
		{
			_hRam.Push(null);
		}
		if (d.TryGetValue("cpu", out string vCpuL) && double.TryParse(vCpuL, NumberStyles.Float, CultureInfo.InvariantCulture, out var cpuPctL))
		{
			_hCpu.Push(cpuPctL);
		}
		else
		{
			_hCpu.Push(null);
		}
		CheckVramBreaker(gpusPre);
	}

	/// <summary>
	/// 显存熔断: llama 运行中显存越过阈值立即停止服务(整机 OOM 保护, 无防抖、绝不容许突破)。
	/// 百分比模式=各卡已用/总量; GB 模式=各卡已用合计。
	/// </summary>
	// 驱动器快照缓存: GetDrives/IsReady 对失效映射网络盘、空读卡器会阻塞数秒,
	// 原先每 3s 在 UI 线程执行导致监测页周期性整体冻结。后台 30s 刷新, UI 只读缓存。
	private static List<(string Name, double TotalGb, double FreeGb)> _driveSnapshot = new();

	private static DateTime _driveSnapAt = DateTime.MinValue;

	private static int _driveSnapBusy;

	private static List<(string Name, double TotalGb, double FreeGb)> DrivesCached()
	{
		if ((DateTime.Now - _driveSnapAt).TotalSeconds > 30.0
			&& Interlocked.CompareExchange(ref _driveSnapBusy, 1, 0) == 0)
		{
			Task.Run(delegate
			{
				try
				{
					var list = new List<(string, double, double)>();
					foreach (var drv in System.IO.DriveInfo.GetDrives())
					{
						try
						{
							if (!drv.IsReady || drv.DriveType != System.IO.DriveType.Fixed)
							{
								continue;
							}
							list.Add((drv.Name, drv.TotalSize / 1073741824.0, drv.AvailableFreeSpace / 1073741824.0));
						}
						catch
						{
						}
					}
					_driveSnapshot = list;
				}
				catch
				{
				}
				finally
				{
					_driveSnapAt = DateTime.Now;
					Interlocked.Exchange(ref _driveSnapBusy, 0);
				}
			});
		}
		return _driveSnapshot;
	}

	private void CheckVramBreaker(List<GpuDevInfo> gpus)
	{
		if (_vramBreakerTriggered || ChkVramBreaker?.IsChecked != true || gpus.Count == 0)
		{
			return;
		}
		if (!IsAlive(_llamaProc))
		{
			return;
		}
		double usedMb = gpus.Sum(x => x.MemUsedMb);
		bool hit = false;
		string desc = "";
		if (double.TryParse(TxtVramBreakerVal.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double thr))
		{
			if (ComboVramBreakerType.SelectedIndex == 1)
			{
				double usedGb = usedMb / 1024.0;
				hit = usedGb >= thr;
				desc = $"{usedGb:F1}GB ≥ 阈值 {thr:F1}GB";
			}
			else
			{
				double totalMb = gpus.Sum(x => x.MemTotalMb);
				if (totalMb > 0)
				{
					double pct = usedMb / totalMb * 100.0;
					hit = pct >= thr;
					desc = $"{pct:F0}% ≥ 阈值 {thr:F0}%";
				}
			}
		}
		if (!hit)
		{
			return;
		}
		_vramBreakerTriggered = true;
		Log($"[熔断] 显存越过阈值({desc}), 自动停止 Llama 服务");
		LblVramBreaker.Text = "已触发";
		LblVramBreaker.Foreground = new SolidColorBrush(Color.FromRgb(0xff, 0x8a, 0x98));
		ShowNotice("⚠ 显存熔断已触发（" + desc + "），Llama 服务已自动停止。", isError: true);
		StopLlama();
	}

	private void OnPerf(Dictionary<string, string> d, List<GpuDevInfo> gpusPre)
	{
		// 托盘轻量模式: 只推历史 + 熔断判定, 全部视觉树重建跳过(恢复窗口时用
		// _lastPerfDict 立即全量刷新, 曲线无缺口)
		if (_trayMode)
		{
			TrayLightPerf(d, gpusPre);
			return;
		}
		// 速度历史: 日志 tg_3s / prompt 行 > /slots 差分。
		// 每拍必推(空闲推 null, api 不在也推): 以前只在速度>0 时推, 这 60 个槽的时间窗
		// 就漂移成"攒满 60 个活跃样本的时长"(可能跨几小时), 时间映射的曲线把长间隔当成
		// 相邻点直连、底部窗口标签乱跳 —— 监测页曲线紊乱的直接来源(Linux 端一直是每拍
		// null 填充, 所以同一份数据在那边是平的)。
		var api = _llamaApi;
		if (api != null)
		{
			var (gSpd, pSpd, _) = api.Speeds();
			_hTps.Push(gSpd > 0.0 ? gSpd : null);
			_hPf.Push(pSpd > 0.0 ? pSpd : null);
		}
		else
		{
			_hTps.Push(null);
			_hPf.Push(null);
		}
		bool decoding = api != null && api.Online && api.Phase == "decoding";
		bool prompting = api != null && api.Online && api.Phase == "prompt_processing";
		double decNow = _hTps.Last();
		double pfNow = _hPf.Last();
		var slotsNow = api?.SlotsSnapshot() ?? new List<LlamaApiMonitor.SlotInfo>();
		var actSlot = slotsNow.FirstOrDefault(x => x.Processing);

		// ctx 合并(slots API 优先, release/启动块兜底)
		long ctxUsed = api != null && api.CtxUsed >= 0 ? api.CtxUsed : api?.LogCtxUsed ?? -1;
		long ctxTotal = api?.CtxTotal ?? 0;
		if (ctxTotal <= 0)
		{
			long bt = api?.Boot?.NCtxSlot ?? 0;
			if (bt > 0)
			{
				ctxTotal = bt;
			}
		}
		_hCtx.Push(ctxUsed >= 0 ? ctxUsed : null);
		// MtpAcceptance 是 0-1 小数(圆环显示时 ×100); 历史序列按百分数入库, 供迷你曲线/趋势图共用
		_hMtp.Push(api?.MtpAcceptance is double accPct ? accPct * 100.0 : null);

		// ── 摘要条 ──
		StripGpuVal.Text = "—";
		StripMemVal.Text = "—";
		StripTempVal.Text = "—";
		StripPowerVal.Text = "—";

		// ── BarCard 生成速度 ──
		GenVal.Text = decoding && api.Tg3sTps is double gt3 ? FT(gt3)
			: api?.LastTask?.GenSpeed is double lg ? FT(lg)
			: !double.IsNaN(decNow) ? FT(decNow) : "—";
		GenSub.Text = decoding ? "decoding" : "";
		if (decoding && actSlot != null && actSlot.NRemain > 0 && GenBar.ActualWidth > 0)
		{
			double gp = Math.Min(100.0, actSlot.NDecoded * 100.0 / (actSlot.NDecoded + actSlot.NRemain));
			GenBarFill.Width = gp / 100.0 * GenBar.ActualWidth;
			GenBarMax.Text = FmtTok(actSlot.NDecoded + actSlot.NRemain);
		}
		else
		{
			GenBarFill.Width = 0;
			GenBarMax.Text = "";
		}
		GenFoot.Text = api != null && (api.TgTps.HasValue || api.Tg3sTps.HasValue)
			? $"tg {api.TgTps:0.##} · tg3 {api.Tg3sTps:0.##} tok/s"
			: api != null && api.Online ? "来源 /slots 差分" : "";
		GenSpark.SetSeries(_hTps.Arr(), null, double.NaN, "t/s", _hTps.Stamps(), ToneInfo, ToneAccent2, "", "");

		// ── BarCard 预填充速度 ──
		PfVal.Text = prompting && api.LogPromptSpeed is double lps ? FT(lps)
			: api?.LastPrefillSpeed is double lpf ? FT(lpf)
			: !double.IsNaN(pfNow) ? FT(pfNow) : "—";
		PfSub.Text = prompting ? "prefilling" : "";
		if (prompting && api.PromptProgress is double pp && PfBar.ActualWidth > 0)
		{
			PfBarFill.Width = Math.Min(100.0, pp * 100.0) / 100.0 * PfBar.ActualWidth;
			PfBarMax.Text = api.PromptTotalTokens is long pt ? FmtTok(pt) : "";
		}
		else
		{
			PfBarFill.Width = 0;
			PfBarMax.Text = "";
		}
		PfFoot.Text = prompting ? $"已耗时 {api.PromptElapsedS:F1}s · 总量 {(api.PromptTotalTokens.HasValue ? FmtTok(api.PromptTotalTokens.Value) : "—")} tok"
			: api?.LastPrefillSpeed is double lpf2 ? $"上次预填充 {FT(lpf2)} tok/s" : "";
		PfSpark.SetSeries(_hPf.Arr(), null, double.NaN, "t/s", _hPf.Stamps(), ToneAccent, ToneAccent2, "", "");

		// ── BarCard 上下文占用 ──
		if (ctxUsed >= 0 && ctxTotal > 0)
		{
			double pct = Math.Min(100.0, ctxUsed * 100.0 / ctxTotal);
			CtxVal.Text = FmtTok(ctxUsed);
			CtxVal.Foreground = new SolidColorBrush(pct >= 90 ? Color.FromRgb(0xff, 0x8a, 0x98) : pct >= 70 ? Color.FromRgb(0xf8, 0xc9, 0x6a) : Color.FromRgb(0xf2, 0xf6, 0xfa));
			CtxMax.Text = FmtTok(ctxTotal);
			CtxBadge.Visibility = pct >= 90 ? Visibility.Visible : Visibility.Collapsed;
			if (CtxBar.ActualWidth > 0)
			{
				CtxBarFill.Width = pct / 100.0 * CtxBar.ActualWidth;
			}
			CtxBarFill.Background = new SolidColorBrush(pct >= 90 ? System.Windows.Media.Color.FromRgb(0xff, 0x5a, 0x6e) : pct >= 70 ? System.Windows.Media.Color.FromRgb(0xf5, 0xb5, 0x3d) : ToneAccent);
			bool ctxIdle = api != null && api.Online && !api.SlotsBusy && ctxUsed == 0;
			CtxSub.Text = (ctxIdle ? "空闲 · " : "") + $"{pct:F1}% · 剩余 {FmtTok(Math.Max(0, ctxTotal - ctxUsed))} tokens";
		}
		else
		{
			CtxVal.Text = "—";
			CtxMax.Text = "—";
			CtxBadge.Visibility = Visibility.Collapsed;
			CtxBarFill.Width = 0;
			CtxSub.Text = "无请求记录";
		}
		CtxSpark.SetSeries(_hCtx.Arr(), null, ctxTotal > 0 ? ctxTotal : double.NaN, "tok", _hCtx.Stamps(), ToneWarn, ToneAccent2, "", "");

		// ── 草稿接受率 Gauge(MTP/dspark/eagle3/ngram 等全部投机类型) ──
		if (api?.MtpAcceptance is double acc)
		{
			MtpRing.StrokeDashArray = new System.Windows.Media.DoubleCollection { Math.Max(0.02, 24.74 * acc), 100.0 };
			MtpRing.Opacity = 1.0;
			MtpRing.Stroke = new SolidColorBrush(acc < 0.65 ? Color.FromRgb(0xff, 0x5a, 0x6e) : acc < 0.8 ? Color.FromRgb(0xf5, 0xb5, 0x3d) : Color.FromRgb(0x7c, 0xd0, 0xff));
			MtpVal.Text = $"{acc * 100.0:F1}%";
			MtpVal.Foreground = new SolidColorBrush(acc < 0.65 ? Color.FromRgb(0xff, 0x8a, 0x98) : acc < 0.8 ? Color.FromRgb(0xf8, 0xc9, 0x6a) : Color.FromRgb(0xf2, 0xf6, 0xfa));
			string src = api.SpecDrafted > 0 ? "metrics" : "log";
			MtpSub.Text = $"{api.MtpAccepted} / {api.MtpGenerated} · mean {api.MtpMeanLen:0.##}" + (api.GraphsReused is long gr ? $" · graphs {gr}" : "") + $" ({src})";
		}
		else if (api != null && api.Online && api.SpecSlotFlag)
		{
			// 槽报告投机可用但还没有任何草稿计数 —— 明示"已启用待统计", 不再永远挂"启用投机解码后显示"
			MtpRing.Opacity = 0.0;
			MtpVal.Text = "—";
			MtpSub.Text = api.MetricsOnline ? "投机已启用 · 等待任务统计" : "投机已启用 · 开 --metrics 看统计";
		}
		else
		{
			MtpRing.Opacity = 0.0;
			MtpVal.Text = "—";
			MtpSub.Text = "启用投机解码后显示";
		}
		MtpSpark.SetSeries(_hMtp.Arr(), null, 100.0, "%", _hMtp.Stamps(), ToneInfo, ToneAccent2, "", "");

		// ── GPU 每卡 + 聚合(NVML → nvidia-smi → 既有聚合键合成单卡) ──
		// gpus 由 perf 线程采样后传入(UI 线程不再做进程外调用)
		var gpus = gpusPre;
		if (gpus.Count == 0 && d.TryGetValue("gpu_util", out string sGu0))
		{
			if (!_synthGpuLogged)
			{
				_synthGpuLogged = true;
				Log("[GPU] NVML 与 nvidia-smi 均不可用, GPU 面板使用系统聚合数据(非 NVIDIA 或驱动未装)");
			}
			// 非 NVIDIA/无驱动: 用既有聚合键合成一张卡, 保底不让 GPU 区空白
			double Num1(string k) => d.TryGetValue(k, out string v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var vv) ? vv : 0;
				gpus.Add(new GpuDevInfo
			{
				Index = 0,
				Name = d.TryGetValue("gpu_name", out string gn) ? gn : GpuFriendlyName(),
				Util = Num1("gpu_util"),
				// vram_* 键是字节(GpuMonitor 口径) → MB
				MemUsedMb = Num1("vram_used") / 1048576.0,
				MemTotalMb = Num1("vram_total") / 1048576.0,
				Temp = Num1("gpu_temp"),
				Power = Num1("power_w"),
				Limit = Num1("power_limit_w"),
				Fan = Num1("fan_pct"),
				Clock = Num1("clock_mhz"),
			});
		}
		if (gpus.Count > 0)
		{
			StripGpuVal.Text = gpus.Average(x => x.Util).ToString("F0");
			StripMemVal.Text = (gpus.Sum(x => x.MemUsedMb) / 1024.0).ToString("F1");
			StripMemUnit.Text = "GB";
			var temps = gpus.Where(x => x.Temp > 0).ToArray();
			StripTempVal.Text = temps.Length > 0 ? temps.Max(x => x.Temp).ToString("F0") : "—";
			double pw = gpus.Sum(x => x.Power);
			StripPowerVal.Text = pw > 0 ? pw.ToString("F0") : "—";
			_hGpuUtil.Push(gpus.Average(x => x.Util));
			_hGpuMem.Push(gpus.Sum(x => x.MemUsedMb) / 1024.0);
			_hTemp.Push(temps.Length > 0 ? temps.Max(x => x.Temp) : null);
			_hPower.Push(pw > 0 ? pw : null);
		}
		else
		{
			_hGpuUtil.Push(null);
			_hGpuMem.Push(null);
			_hTemp.Push(null);
			_hPower.Push(null);
		}
		CheckVramBreaker(gpus); // 熔断判定任何可见性下都必须生效
		if (_monitorTabVisible)
		{
			BuildGpuPanels(gpus);
		}

		// ── 系统资源 ──
		if (d.TryGetValue("cpu", out string vCpu) && double.TryParse(vCpu, out var cpuPct))
		{
			_hCpu.Push(cpuPct);
		}
		else
		{
			_hCpu.Push(null);
		}
		double ramUsedGb = double.NaN, ramTotalGb = double.NaN;
		if (d.TryGetValue("ram_used", out string vRu) && d.TryGetValue("ram_total", out string vRt) && double.TryParse(vRu, NumberStyles.Float, CultureInfo.InvariantCulture, out var vRu2) && double.TryParse(vRt, NumberStyles.Float, CultureInfo.InvariantCulture, out var vRt2) && vRt2 > 0.0)
		{
			ramUsedGb = vRu2 / 1073741824.0;
			ramTotalGb = vRt2 / 1073741824.0;
			_hRam.Push(ramUsedGb);
		}
		else
		{
			_hRam.Push(null);
		}
		double txSum = 0;
		foreach (var (_, _, t) in _netSamples)
		{
			txSum += t;
		}
		_hNet.Push(_netRxMbs > 0 ? _netRxMbs : null);
		_hNetTx.Push(txSum > 0 ? txSum : null);
		if (_monitorTabVisible)
		{
			BuildSysPanels(d, ramUsedGb, ramTotalGb);
		}

		// ── 模型与 Slot ──
		if (_monitorTabVisible)
		{
			BuildSlotCards(slotsNow, llamaUp: IsAlive(_llamaProc));
		}

		// ── 历史趋势 ──
		if (_monitorTabVisible)
		{
			UpdateTrends();
		}
		UpdatePhaseCard();

	// ============ 构建器: GPU 每卡面板 ============
		void BuildGpuPanels(List<GpuDevInfo> gpus)
		{
			GpuPanelsHost.Children.Clear();
			if (gpus.Count == 0)
			{
				GpuPanelsHost.Children.Add(new TextBlock { Text = "▣ 数据不可用（需要 NVIDIA 驱动 NVML）", Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x9a, 0xa9)), FontSize = 13, Margin = new Thickness(4, 2, 0, 2) });
				return;
			}
			foreach (var g in gpus)
			{
				var card = new Border
				{
					Background = new SolidColorBrush(Color.FromRgb(0x16, 0x1a, 0x1d)),
					BorderBrush = new SolidColorBrush(Color.FromRgb(0x2a, 0x30, 0x36)),
					BorderThickness = new Thickness(1),
					CornerRadius = new CornerRadius(10),
					Padding = new Thickness(14, 10, 14, 12),
					Margin = new Thickness(0, 0, 0, 8),
				};
				var root = new StackPanel();
				root.Children.Add(new TextBlock
				{
					Text = $"GPU{g.Index} · {(string.IsNullOrEmpty(g.Name) ? "NVIDIA GPU" : g.Name)}",
					Foreground = new SolidColorBrush(Color.FromRgb(0xf2, 0xf6, 0xfa)),
					FontSize = 14,
					FontWeight = FontWeights.Bold,
				});
				var body = new Grid { Margin = new Thickness(0, 8, 0, 0) };
				body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
				body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				// 环形利用率
				var ringWrap = new Grid { Width = 104, Height = 104, VerticalAlignment = VerticalAlignment.Center };
				const double utilArc = 30.04; // 270° of r=42 圈(=104 边长 stroke8), WPF dash 单位=×8
				ringWrap.Children.Add(new System.Windows.Shapes.Ellipse { Stroke = new SolidColorBrush(Color.FromRgb(0x1a, 0x21, 0x2b)), StrokeThickness = 8, StrokeDashCap = PenLineCap.Round, StrokeDashArray = new DoubleCollection { utilArc, 100.0 }, RenderTransformOrigin = new Point(0.5, 0.5) });
				double frac = Math.Max(0.0, Math.Min(1.0, g.Util / 100.0));
				var utilColor = g.Util >= 90 ? Color.FromRgb(0xff, 0x5a, 0x6e) : g.Util >= 70 ? Color.FromRgb(0xf5, 0xb5, 0x3d) : Color.FromRgb(0x34, 0xd3, 0x99);
				ringWrap.Children.Add(new System.Windows.Shapes.Ellipse { Stroke = new SolidColorBrush(utilColor), StrokeThickness = 8, StrokeDashCap = PenLineCap.Round, StrokeDashArray = new DoubleCollection { Math.Max(0.02, utilArc * frac), 100.0 }, RenderTransformOrigin = new Point(0.5, 0.5) });
				var ringLabel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
				ringLabel.Children.Add(new TextBlock { Text = $"{g.Util:F0}", FontSize = 20, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0xf2, 0xf6, 0xfa)), HorizontalAlignment = HorizontalAlignment.Center });
				ringLabel.Children.Add(new TextBlock { Text = "利用率", FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x9a, 0xa9)), HorizontalAlignment = HorizontalAlignment.Center });
				ringWrap.Children.Add(ringLabel);
				Grid.SetColumn(ringWrap, 0);
				body.Children.Add(ringWrap);
				// 右列: 显存条 + kv
				var right = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
				double memPct = g.MemTotalMb > 0 ? g.MemUsedMb / g.MemTotalMb * 100.0 : 0;
				right.Children.Add(new TextBlock
				{
					Text = g.MemTotalMb > 0
						? $"显存 {g.MemUsedMb / 1024.0:F1} / {g.MemTotalMb / 1024.0:F1} GB ({memPct:F0}%)"
						: $"显存 {g.MemUsedMb / 1024.0:F1} GB",
					FontSize = 12,
					FontFamily = new FontFamily("Consolas"),
					Foreground = new SolidColorBrush(memPct >= 90 ? Color.FromRgb(0xff, 0x8a, 0x98) : Color.FromRgb(0x8b, 0x9a, 0xa9)),
				});
				var memBar = CreateBar(memPct, memPct >= 90 ? Color.FromRgb(0xff, 0x5a, 0x6e) : memPct >= 70 ? Color.FromRgb(0xf5, 0xb5, 0x3d) : Color.FromRgb(0x34, 0xd3, 0x99), 5);
				memBar.Margin = new Thickness(0, 3, 0, 8);
				right.Children.Add(memBar);
				var grid3 = new UniformGrid { Columns = 3 };
				void Kv(string k, string v, System.Windows.Media.Color? c = null, string tip = null)
				{
					var sp = new StackPanel { Margin = new Thickness(0, 3, 10, 3) };
					sp.Children.Add(new TextBlock { Text = k, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x9a, 0xa9)) });
					sp.Children.Add(new TextBlock { Text = v, FontSize = 13, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(c ?? Color.FromRgb(0xc5, 0xcf, 0xda)) });
					if (tip != null)
					{
						sp.ToolTip = tip;
					}
					grid3.Children.Add(sp);
				}
				Kv("温度", g.Temp > 0 ? $"{g.Temp:F0}°C" : "—", g.Temp >= 85 ? Color.FromRgb(0xff, 0x8a, 0x98) : null);
				Kv("功耗", g.Power > 0 ? $"{g.Power:F0} / {g.Limit:F0} W" : "—");
				Kv("风扇", $"{g.Fan:F0}%");
				Kv("频率", $"{g.Clock:F0} MHz");
				// PCIe 链路/P-State 只有 NVML(NVIDIA)与 rocm-smi/amd-smi(AMD Linux 工具)提供;
				// AMD Windows 驱动没有公开查询口(LHM 无此传感器, ADL/ADLX 无 C 可调接口)——
				// 显示"不适配"并在提示里写明来源, 不再裸"—"让人以为坏了。
				Kv("PCIe", g.Gen.HasValue ? $"gen{g.Gen} x{g.Width ?? 0}" : "不适配", null,
					g.Gen.HasValue ? $"链路 gen{g.Gen} × 宽度 {g.Width}" : "当前显卡驱动未提供 PCIe 链路查询(NVIDIA 走 NVML; AMD 需 rocm-smi/amd-smi, Windows 版驱动不随附)");
				Kv("P-State", string.IsNullOrEmpty(g.Pstate) ? "不适配" : g.Pstate, null,
					string.IsNullOrEmpty(g.Pstate) ? "当前显卡驱动未提供性能态查询(NVIDIA 走 NVML; AMD Windows 版驱动不随附 rocm-smi)" : $"性能态 {g.Pstate}");
				Kv("驱动", string.IsNullOrEmpty(g.Driver) ? "—" : g.Driver);
				Kv("显存利用率", $"{memPct:F0}%");
				Kv("卡序", $"{g.Index + 1}/{gpus.Count}");
				right.Children.Add(grid3);
				Grid.SetColumn(right, 1);
				body.Children.Add(right);
				root.Children.Add(body);
				card.Child = root;
				GpuPanelsHost.Children.Add(card);
			}
		}

		// ============ 系统面板(CPU 每核/内存/磁盘/网络) ============
		void BuildSysPanels(Dictionary<string, string> d, double ramUsedGb, double ramTotalGb)
		{
			// CPU
			if (d.TryGetValue("cpu", out string vCpu) && double.TryParse(vCpu, out var cpuPct))
			{
				CpuBigVal.Text = cpuPct.ToString("F0");
				CpuBigVal.Foreground = new SolidColorBrush(cpuPct >= 90 ? Color.FromRgb(0xff, 0x8a, 0x98) : cpuPct >= 70 ? Color.FromRgb(0xf8, 0xc9, 0x6a) : Color.FromRgb(0xf2, 0xf6, 0xfa));
			}
			CpuHeadSub.Text = _cpuName;
			CpuCoresHost.Children.Clear();
			if (_corePcts.Length > 0)
			{
				bool dense = _corePcts.Length > 16;
				for (int i = 0; i < _corePcts.Length; i++)
				{
					double v = _corePcts[i];
					var col = v >= 90 ? Color.FromRgb(0xff, 0x5a, 0x6e) : v >= 70 ? Color.FromRgb(0xf5, 0xb5, 0x3d) : Color.FromRgb(0x34, 0xd3, 0x99);
					var coreWrap = new StackPanel { Margin = new Thickness(1, 0, 1, 0), VerticalAlignment = VerticalAlignment.Bottom };
					var barGrid = new Grid { Height = 46, VerticalAlignment = VerticalAlignment.Bottom, Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x21, 0x2b)) };
					barGrid.Children.Add(new Border { VerticalAlignment = VerticalAlignment.Bottom, Height = Math.Max(1, v / 100.0 * 46), Background = new SolidColorBrush(col) });
					coreWrap.Children.Add(barGrid);
					if (!dense)
					{
						coreWrap.Children.Add(new TextBlock { Text = i.ToString(), FontSize = 8, Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x9a, 0xa9)), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) });
					}
					CpuCoresHost.Children.Add(coreWrap);
				}
			}
			// 内存
			if (!double.IsNaN(ramTotalGb) && ramTotalGb > 0)
			{
				double pct = Math.Min(100.0, ramUsedGb / ramTotalGb * 100.0);
				MemBigVal.Text = pct.ToString("F0");
				MemHeadSub.Text = $"{ramTotalGb:F1} GB 总量";
				MemUsedSub.Text = $"{ramUsedGb:F1} / {ramTotalGb:F0} GB";
				if (MemStackUsed.Parent is Grid pg && pg.ColumnDefinitions.Count == 0)
				{
					pg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(pct, GridUnitType.Star) });
					pg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - pct, GridUnitType.Star) });
				}
				else if (MemStackUsed.Parent is Grid pg2 && pg2.ColumnDefinitions.Count == 2)
				{
					pg2.ColumnDefinitions[0].Width = new GridLength(pct, GridUnitType.Star);
					pg2.ColumnDefinitions[1].Width = new GridLength(100 - pct, GridUnitType.Star);
				}
				MemStackUsed.Background = new SolidColorBrush(pct >= 90 ? Color.FromRgb(0xff, 0x5a, 0x6e) : pct >= 70 ? Color.FromRgb(0xf5, 0xb5, 0x3d) : Color.FromRgb(0x34, 0xd3, 0x99));
				MemLegendUsed.Text = $" 已用 {ramUsedGb:F1} GB";
				MemLegendAvail.Text = $" 可用 {Math.Max(0.0, ramTotalGb - ramUsedGb):F1} GB";
			}
			// 磁盘
			double rd = d.TryGetValue("disk_read", out string vDr2) && double.TryParse(vDr2, NumberStyles.Float, CultureInfo.InvariantCulture, out var vDr3) ? vDr3 / 1048576.0 : 0;
			double wr = d.TryGetValue("disk_write", out string vDw1) && double.TryParse(vDw1, NumberStyles.Float, CultureInfo.InvariantCulture, out var vDw2) ? vDw2 / 1048576.0 : 0;
			DiskHeadSub.Text = $"读 {rd:F1} MB/s · 写 {wr:F1} MB/s";
			DiskRowsHost.Children.Clear();
			foreach (var dr in DrivesCached())
			{
				try
				{
					double total = dr.TotalGb;
					double free = dr.FreeGb;
					double used = total - free;
					double pct = total > 0 ? used / total * 100.0 : 0;
					var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
					row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
					row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
					row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
					DiskRowsHost.Children.Add(row);
					var name = new TextBlock { Text = dr.Name, FontSize = 12, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0xc5, 0xcf, 0xda)), VerticalAlignment = VerticalAlignment.Center };
					Grid.SetColumn(name, 0);
					row.Children.Add(name);
					var barWrap = CreateBar(pct, pct >= 90 ? Color.FromRgb(0xff, 0x5a, 0x6e) : pct >= 70 ? Color.FromRgb(0xf5, 0xb5, 0x3d) : Color.FromRgb(0x34, 0xd3, 0x99), 6);
					barWrap.VerticalAlignment = VerticalAlignment.Center;
					barWrap.Margin = new Thickness(0, 0, 10, 0);
					Grid.SetColumn(barWrap, 1);
					row.Children.Add(barWrap);
					var txt = new TextBlock { Text = $"{used:F0}G / {total:F0}G ({pct:F0}%)", FontSize = 12, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x9a, 0xa9)), VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
					Grid.SetColumn(txt, 2);
					row.Children.Add(txt);
				}
				catch
				{
				}
			}
			// 网络
			NetHeadSub.Text = $"{_netSamples.Count} 个网卡";
			NetRowsHost.Children.Clear();
			foreach (var (name, rx, tx) in _netSamples.Take(6))
			{
				var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
				NetRowsHost.Children.Add(row);
				var n = new TextBlock { Text = name, FontSize = 12, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0xc5, 0xcf, 0xda)), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
				Grid.SetColumn(n, 0);
				row.Children.Add(n);
				var r = new TextBlock { Text = $"↓ {rx:F2} MB/s", FontSize = 12, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0x7c, 0xd0, 0xff)), VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
				Grid.SetColumn(r, 1);
				row.Children.Add(r);
				var t = new TextBlock { Text = $"↑ {tx:F2} MB/s", FontSize = 12, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0x4a, 0xde, 0x80)), VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
				Grid.SetColumn(t, 2);
				row.Children.Add(t);
			}
		}

		// ============ Slot 卡片(卡片式) ============
		void BuildSlotCards(List<LlamaApiMonitor.SlotInfo> slots, bool llamaUp)
		{
			SlotCardsHost.Children.Clear();
			if (!llamaUp || slots.Count == 0)
			{
				SlotCardsHost.Children.Add(new TextBlock { Text = llamaUp ? "无活动槽位" : "llama 未启动", Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x9a, 0xa9)), FontSize = 13, Margin = new Thickness(0, 2, 0, 2) });
				MonSlotSummary.Text = "";
				return;
			}
			int proc = 0;
			foreach (var x in slots)
			{
				if (x.Processing)
				{
					proc++;
				}
				var card = new Border
				{
					Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x21, 0x2b)),
					BorderBrush = new SolidColorBrush(Color.FromRgb(0x2a, 0x30, 0x36)),
					BorderThickness = new Thickness(1),
					CornerRadius = new CornerRadius(8),
					Padding = new Thickness(12, 8, 12, 10),
					Margin = new Thickness(0, 0, 0, 8),
				};
				var root = new StackPanel();
				var head = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 6) };
				var badge = new Border
				{
					Background = new SolidColorBrush(x.Processing ? Color.FromArgb(0x2e, 0x34, 0xd3, 0x99) : Color.FromRgb(0x1a, 0x1a, 0x1a)),
					CornerRadius = new CornerRadius(999),
					Padding = new Thickness(10, 2, 10, 2),
					VerticalAlignment = VerticalAlignment.Center,
				};
					badge.Child = new TextBlock { Text = x.Processing ? "处理中" : "空闲", FontSize = 12, Foreground = new SolidColorBrush(x.Processing ? Color.FromRgb(0x4a, 0xde, 0x80) : Color.FromRgb(0x8b, 0x9a, 0xa9)) };
				DockPanel.SetDock(badge, Dock.Right);
				head.Children.Add(badge);
				head.Children.Add(new TextBlock { Text = $"Slot {x.Id}", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xf2, 0xf6, 0xfa)) });
				root.Children.Add(head);
				var grid = new UniformGrid { Columns = 2 };
				void Kv(string k, string v, System.Windows.Media.Color? c = null)
				{
					var sp = new StackPanel { Margin = new Thickness(0, 2, 10, 2) };
					sp.Children.Add(new TextBlock { Text = k, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x8b, 0x9a, 0xa9)) });
					sp.Children.Add(new TextBlock { Text = v, FontSize = 13, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(c ?? Color.FromRgb(0xc5, 0xcf, 0xda)) });
					grid.Children.Add(sp);
				}
				Kv("任务", x.TaskId.HasValue ? "#" + x.TaskId : "—");
				Kv("n_ctx", FmtTok(x.NCtx));
				Kv("Prompt", FmtTok(x.NPromptTokens));
				Kv("已处理 / 缓存", $"{FmtTok(x.NPromptProcessed)} / {FmtTok(x.NPromptCache)}");
				Kv("已解码", FmtTok(x.NDecoded));
				Kv("剩余", FmtTok(x.NRemain));
				double pct = x.CtxPct ?? 0;
				// 空闲槽的 CtxUsed 是上一任务残留(/slots 常驻), 明示"空闲"不误导
				Kv("上下文占用", !x.Processing ? "空闲" : x.NCtx > 0 ? $"{FmtTok(x.CtxUsed)} / {FmtTok(x.NCtx)} ({pct:F0}%)" : "—", pct >= 90 ? Color.FromRgb(0xff, 0x8a, 0x98) : pct >= 70 ? Color.FromRgb(0xf8, 0xc9, 0x6a) : null);
				Kv("投机解码", x.Speculative ? "启用" : "—");
				root.Children.Add(grid);
				root.Children.Add(new TextBlock
				{
					Text = $"gen {x.GenSpeed:0.#} t/s · prompt {x.PromptSpeed:0.#} t/s",
					FontSize = 12,
					FontFamily = new FontFamily("Consolas"),
					Foreground = new SolidColorBrush(Color.FromRgb(0xc5, 0xcf, 0xda)),
					Margin = new Thickness(0, 4, 0, 0),
				});
				card.Child = root;
				SlotCardsHost.Children.Add(card);
			}
			MonSlotSummary.Text = $"{slots.Count} 槽 · {proc} 处理中";
		}

		// ============ 历史趋势(实时 60s 窗口) ============
		void UpdateTrends()
		{
			TrendGen.StampsRef = _hTps.Stamps();
			TrendPf.StampsRef = _hPf.Stamps();
			TrendCtx.StampsRef = _hCtx.Stamps();
			TrendMtp.StampsRef = _hMtp.Stamps();
			TrendGpuUtil.StampsRef = _hGpuUtil.Stamps();
			TrendGpuMem.StampsRef = _hGpuMem.Stamps();
			TrendGpuTemp.StampsRef = _hTemp.Stamps();
			TrendGpuPower.StampsRef = _hPower.Stamps();
			TrendCpu.StampsRef = _hCpu.Stamps();
			TrendMem.StampsRef = _hRam.Stamps();
			TrendNet.StampsRef = _hNet.Stamps();
			TrendGen.SetSeries("tok/s", new List<(string, Color, double?[])> { ("生成", Color.FromRgb(0x7c, 0xd0, 0xff), _hTps.Arr()) }, double.NaN, double.NaN);
			TrendPf.SetSeries("tok/s", new List<(string, Color, double?[])> { ("预填充", Color.FromRgb(0x4a, 0xde, 0x80), _hPf.Arr()) }, double.NaN, double.NaN);
			TrendCtx.SetSeries("tokens", new List<(string, Color, double?[])> { ("上下文", Color.FromRgb(0xf5, 0xb5, 0x3d), _hCtx.Arr()) }, 0, ctxTotal > 0 ? ctxTotal : double.NaN);
			TrendMtp.SetSeries("%", new List<(string, Color, double?[])> { ("接受率", Color.FromRgb(0x7c, 0xd0, 0xff), _hMtp.Arr()) }, 0, 100);
			TrendGpuUtil.SetSeries("%", new List<(string, Color, double?[])> { ("利用率", Color.FromRgb(0xf0, 0xa0, 0x4e), _hGpuUtil.Arr()) }, 0, 100);
			TrendGpuMem.SetSeries("GB", new List<(string, Color, double?[])> { ("显存", Color.FromRgb(0xf0, 0xa0, 0x4e), _hGpuMem.Arr()) }, 0, double.NaN);
			TrendGpuTemp.SetSeries("°C", new List<(string, Color, double?[])> { ("温度", Color.FromRgb(0xf5, 0xb5, 0x3d), _hTemp.Arr()) }, 0, 110);
			TrendGpuPower.SetSeries("W", new List<(string, Color, double?[])> { ("功耗", Color.FromRgb(0xd2, 0x99, 0x22), _hPower.Arr()) }, 0, double.NaN);
			TrendCpu.SetSeries("%", new List<(string, Color, double?[])> { ("CPU", Color.FromRgb(0x58, 0xa6, 0xff), _hCpu.Arr()) }, 0, 100);
			TrendMem.SetSeries("GB", new List<(string, Color, double?[])> { ("内存", Color.FromRgb(0x58, 0xa6, 0xff), _hRam.Arr()) }, 0, double.NaN);
			TrendNet.SetSeries("MB/s", new List<(string, Color, double?[])> { ("下行", Color.FromRgb(0x7c, 0xd0, 0xff), _hNet.Arr()), ("上行", Color.FromRgb(0x4a, 0xde, 0x80), _hNetTx.Arr()) }, 0, double.NaN);
		}

		if (d.TryGetValue("cpu_err", out string vCe))
		{
			Log("[Perf] CPU error: " + vCe);
		}
	}

	private void HealthCheck(object? s, EventArgs e)
	{
		if (!IsAlive(_llamaProc) && _llamaProc != null)
		{
			OnLlamaDone();
		}
		if (_dshProc != null && !IsAlive(_dshProc))
		{
			int id = _dshProc.Id;
			string dd = EffectiveDshDir();
			int? num = ResolveDshPid(id, dd);
			if (num.HasValue && num.Value != id)
			{
				_dshTracker = new ProcessTracker(num.Value);
				DisposeProc(ref _dshProc);
				SaveState();
				Log($"DSH wrapper {id}->{num.Value}");
			}
			else if (!num.HasValue)
			{
				OnDshDone();
			}
		}
		else if (_dshTracker != null && _dshTracker.Poll().HasValue)
		{
			OnDshDone();
		}
		// ===== 活体接管(12-03)：跟踪对象活着但 3080 属主已换人 = DSH 内自主重启/自更新 =====
		// 停止按钮对着旧 pid 就是"丢失进程控制"；这里后台核实身份后把新 pid 接进来
		if (_dshTracker != null && !_dshTracker.Poll().HasValue)
		{
			LiveRetakeDshIfNeeded(_dshTracker.Pid);
		}
		// ===== 活体接管：面板没账但端口上有 DSH/llama(外部拉起的新实例) =====
		if (_dshProc == null && _dshTracker == null && !_dshShellStopping)
		{
			LiveAdoptExternalDshIfNeeded();
		}
		if (_llamaProc == null)
		{
			LiveAdoptLlamaIfNeeded();
		}
		// 桌面壳状态收敛（仅当面板没有自己的 Web host 在场时）：壳进程与 3090 端口互证。
		// 开机自启/手动双击等外部入口启动的壳也被接管显示；壳单独退出时恢复启动按钮。
		if (_dshProc == null && _dshTracker == null && !_dshShellStopping)
		{
			bool shellUp = ShellUp();
			// 精确相等(而非 Contains)：标签文本被任何 Web 流程覆写后这里自动失活, 不会误判
			bool labelShell = string.Equals(LblDshStatus.Text, ShellStatusRunningText, StringComparison.Ordinal);
			if (shellUp && !labelShell)
			{
				BtnDshStart.IsEnabled = false;
				BtnDshStop.IsEnabled = true;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = ShellStatusRunningText;
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(63, 185, 80));
				Log("[桌面壳] 检测到桌面壳在运行（非本面板启动），已接管显示；「停止 DSH」可停它");
			}
			else if (!shellUp && labelShell)
			{
				DisposeProc(ref _dshShellProc);
				BtnDshStart.IsEnabled = _dshRebuildTimer == null;
				BtnDshStop.IsEnabled = false;
				BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
				LblDshStatus.Text = "● 已停止";
				LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194));
				Log("--- 桌面壳已退出 ---");
			}
		}
		UpdateTray();
	}

	private static bool IsAlive(Process? p)
	{
		// 判定不了(对象已与进程脱钩/被读线程释放)一律按已退出处理, 见 ProcLiveness
		return ProcLiveness.Alive(p);
	}

	private void SaveState()
	{
		StateFile stateFile = new StateFile();
		if (IsAlive(_llamaProc))
		{
			stateFile.LlamaPid = _llamaProc.Id;
		}
		if (IsAlive(_dshProc))
		{
			stateFile.DshPid = _dshProc.Id;
			stateFile.DshDir = InputDshDir.Text.Trim().Trim('"');
		}
		if (_dshTracker != null && !_dshTracker.Poll().HasValue)
		{
			stateFile.DshPid = _dshTracker.Pid;
			stateFile.DshDir = InputDshDir.Text.Trim().Trim('"');
		}
		if (stateFile.LlamaPid.HasValue || stateFile.DshPid.HasValue)
		{
			try
			{
				WriteTextAtomic(_stateFile, JsonSerializer.Serialize(stateFile, new JsonSerializerOptions
				{
					WriteIndented = true
				}));
				return;
			}
			catch (Exception ex)
			{
				LogError(ex, "状态保存失败");
				// 状态文件写不进去 = 下次启动接管不到正在运行的 llama/DSH，必须让用户看见
				ShowNotice("接管状态保存失败（下次启动可能无法接管正在运行的服务）：" + ex.Message, isError: true);
				return;
			}
		}
		ClearStateFile();
	}

	private void LoadState()
	{
		StateFile stateFile = null;
		if (File.Exists(_stateFile))
		{
			try
			{
				stateFile = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_stateFile));
			}
			catch (Exception ex)
			{
				LogError(ex, "读取状态文件失败");
			}
		}
		if (stateFile != null && stateFile.LlamaPid.HasValue)
		{
			try
			{
				Process pidProc = Process.GetProcessById(stateFile.LlamaPid.Value);
				// PID 复用防护: 只有 llama-server 本尊才接管, 否则"停止"会误杀无关进程
				if (!IsAlive(pidProc) || !pidProc.ProcessName.StartsWith("llama-server", StringComparison.OrdinalIgnoreCase))
				{
					Log($"状态文件中的 Llama PID {stateFile.LlamaPid.Value} 已失效(进程退出或 PID 被复用), 跳过接管");
					ProcLiveness.SafeDispose(pidProc);
					ClearStateFile();
				}
				else
				{
					_llamaProc = pidProc;
					BtnLlamaStart.IsEnabled = false;
					BtnLlamaStop.IsEnabled = true;
					// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
					BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
					SetLlamaStatus("● 接管运行中", StatusGreen);
					Log($"Resumed Llama:{stateFile.LlamaPid.Value}");
				}
			}
			catch (ArgumentException)
			{
				// PID 已不存在是陈旧状态里最常见的一种失效, 不是故障: 给一行说明并清状态,
				// 不该往 error.log 写一整段栈(以前每次启动都留一段, 把真错误埋了)
				Log($"状态文件中的 Llama PID {stateFile.LlamaPid.Value} 已不存在, 跳过接管");
				ClearStateFile();
			}
			catch (Exception ex2)
			{
				LogError(ex2, "接管 Llama 进程失败");
				// PID 已不存在(GetProcessById 抛异常)是最常见失效场景:
				// 不清状态文件会让每次启动都报一遍接管失败
				ClearStateFile();
			}
		}
		string dd = stateFile?.DshDir ?? EffectiveDshDir();
		if (string.IsNullOrEmpty(dd))
		{
			dd = EffectiveDshDir();
		}
		StateFile stRef = stateFile;
		Task.Run(delegate
		{
			try
			{
				int? pp = ProcessHelper.FindProcessByPort(3080);
				if (pp.HasValue)
				{
					// 身份判定含 HTTP 指纹兜底(最多 1.2 秒)，在这条后台线程上做完再把结论送回 UI
					DshIdentity.Verdict id = ProcessHelper.DshIdentityProbe(pp.Value, dd);
					((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
					{
						AttachDsh(pp.Value, "Resumed DSH", saveState: true, id);
					}, Array.Empty<object>());
				}
				else
				{
					StateFile stateFile2 = stRef;
					if (stateFile2 != null && stateFile2.DshPid.HasValue)
					{
						int dp = stRef.DshPid.Value;
						try
						{
							using (Process.GetProcessById(dp))
							{
								int? rp = ResolveDshPid(dp, dd);
								int tp = rp.GetValueOrDefault(dp);
								((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
								{
									AttachDsh(tp, "Resumed DSH", saveState: false);
									if (rp.HasValue && rp.Value != dp)
									{
										SaveState();
									}
								}, Array.Empty<object>());
								return;
							}
						}
						catch (ArgumentException)
						{
							// 陈旧状态里的 PID 已不存在: 不是故障, 下面还有端口/孤儿扫描两条兜底
							Log($"状态文件中的 DSH PID {dp} 已不存在, 改按端口/孤儿扫描接管");
						}
						catch (Exception ex3)
						{
							LogError(ex3, "接管 DSH 进程失败");
						}
					}
					List<int> or = ProcessHelper.FindOrphanedDshProcesses(dd);
					if (or.Count > 0)
					{
						((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
						{
							AttachDsh(or[0], "Orphan DSH", saveState: false);
						}, Array.Empty<object>());
					}
					else
					{
						((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
						{
							if (_llamaProc == null && _dshProc == null && _dshTracker == null)
							{
								ClearStateFile();
							}
						}, Array.Empty<object>());
					}
				}
			}
			catch (Exception ex4)
			{
				LogError(ex4, "DSH 接管后台任务异常");
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
				{
					if (_llamaProc == null && _dshProc == null && _dshTracker == null)
					{
						ClearStateFile();
					}
				}, Array.Empty<object>());
			}
		});
	}

	private void AttachDsh(int pid, string logPrefix, bool saveState, DshIdentity.Verdict? verdict = null)
	{
		// 接管前先证明"那是 DSH"：端口探测只说明 3080 有人占着，不构成身份证据。
		// 无校验接管后点"停止"会对它执行 KillProcessTree，用户的无关进程树直接被杀。
		// 判定分三层(进程名/命令行/DSH 的 HTTP 指纹)，因为提权运行的 DSH 的命令行对未提权
		// 的启动器不可读——只按命令行会把真 DSH 拒绝在门外。
		DshIdentity.Verdict v = verdict ?? ProcessHelper.DshIdentityProbe(pid, EffectiveDshDir());
		if (!v.Ok)
		{
			Log($"[DSH] 拒绝接管 PID {pid}: {v.Reason}", "WARN");
			if (!v.CommandLineReadable)
			{
				Log("[DSH] 提示: DSH 若以管理员权限运行，未提权的启动器读不到它的命令行——以管理员身份重新运行启动器即可正常接管。", "WARN");
			}
			return;
		}
		_dshTracker = new ProcessTracker(pid);
		_dshBootLogOwned = false;   // 接管的不是启动器 spawn 的进程: 它的横幅不会写进 boot log, 文件里残留的是上一次会话的旧令牌(见 DshWebUrl)
		BtnDshStart.IsEnabled = false;
		BtnDshStop.IsEnabled = true;
		BtnDshRestart.IsEnabled = BtnDshStop.IsEnabled;
		LblDshStatus.Text = "● 接管运行中";
		LblDshStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(63, 185, 80));
		Log($"{logPrefix}:{pid}" + (v.CommandLineReadable ? "" : " (按 " + v.Reason + ")"));
		if (saveState)
		{
			SaveState();
		}
		// 接管路径的日志续接：本面板启动过的日志文件还在且尾随已停（启动器重启后的接管）→ 从文件尾挂回，
		// 不重放历史（startAtEnd），面板里只出现增量；接管边界写一行分隔，客户端日志游标(BootId 不变)自然续接
		_logPending.Enqueue(("── DSH 接管 pid=" + pid + "（" + logPrefix + "）：控制续接 ──", "INFO"));
		if (_dshTailCts == null && _dshBootLogPath != null && File.Exists(_dshBootLogPath))
		{
			StartDshLogTailer(_dshBootLogPath, startAtEnd: true);
		}
	}

	// ===== 活体接管（12-03 事故：DSH 内自主重启 → 面板丢失进程控制） =====

	/// <summary>跟踪中的 DSH 换了人：3080 属主已不是跟踪 pid。身份核实（含提权场景的 HTTP
	/// 指纹兜底）放后台单飞做——绝不在 5s 定时器里同步做最多 1.2s 的探针。</summary>
	private void LiveRetakeDshIfNeeded(int trackedPid)
	{
		if (Environment.TickCount64 < _dshTakeoverSuppressUntil)
		{
			return; // 抑制窗口内不探针不接：收尾期的重接决策全都作废，省掉整窗的空转探针
		}
		int? owner = ProcessHelper.FindProcessByPort(DshIdentity.DshPort);
		if (!owner.HasValue || owner.Value == trackedPid || owner.Value == _lastRetakeWarnPid || _dshLiveAdoptInFlight)
		{
			return; // 已被身份判定拒绝过的 pid 不再反复探针（每个新 pid 只判一次）
		}
		int newPid = owner.Value;
		ProbeDshInBackground(newPid, delegate (int pid2, DshIdentity.Verdict v)
		{
			bool trackerAlive = _dshTracker != null && !_dshTracker.Poll().HasValue;
			if (LiveTakeover.DshShouldRetake(trackerAlive, trackedPid, pid2, v.Ok,
					suppressed: Environment.TickCount64 < _dshTakeoverSuppressUntil))
			{
				FinishDshRetake(trackedPid, pid2);
			}
			else if (!v.Ok && trackerAlive && _lastRetakeWarnPid != pid2)
			{
				_lastRetakeWarnPid = pid2;
				Log($"[接管] 3080 新进程 {pid2} 身份未确认，未接管（{v.Reason}）", "WARN");
			}
		});
	}

	/// <summary>面板没账时的外部 DSH 收编（外部入口拉起的新实例；壳在跑时不收——壳自己管 host）。</summary>
	private void LiveAdoptExternalDshIfNeeded()
	{
		if (Environment.TickCount64 < _dshTakeoverSuppressUntil || _dshLiveAdoptInFlight)
		{
			return;
		}
		int? owner = ProcessHelper.FindProcessByPort(DshIdentity.DshPort);
		if (!owner.HasValue || owner.Value == _lastExternal3080Pid)
		{
			return; // 同一个 pid 只判一次; 探针结论已按当时身份处理过
		}
		_lastExternal3080Pid = owner.Value;
		int newPid = owner.Value;
		ProbeDshInBackground(newPid, delegate (int pid2, DshIdentity.Verdict v)
		{
			bool nothingTracked = _dshProc == null && _dshTracker == null;
			bool suppressed = Environment.TickCount64 < _dshTakeoverSuppressUntil;
			if (LiveTakeover.DshShouldAdoptExternal(nothingTracked, ShellUp(), suppressed, pid2, v.Ok))
			{
				AttachDsh(pid2, "[接管] 检测到外部启动的 DSH", saveState: true, v);
			}
		});
	}

	/// <summary>后台单飞身份探针（进程名→命令行→HTTP 指纹），结论回 UI 线程由调用方决策。</summary>
	private void ProbeDshInBackground(int newPid, Action<int, DshIdentity.Verdict> onUi)
	{
		if (_dshLiveAdoptInFlight)
		{
			return;
		}
		_dshLiveAdoptInFlight = true;
		string dd = EffectiveDshDir();
		Task.Run(delegate
		{
			DshIdentity.Verdict v;
			try
			{
				v = ProcessHelper.DshIdentityProbe(newPid, dd);
			}
			catch (Exception ex)
			{
				_dshLiveAdoptInFlight = false;
				LogError(ex, "DSH 活体接管身份探针失败");
				return;
			}
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)delegate
			{
				_dshLiveAdoptInFlight = false;
				try
				{
					onUi(newPid, v);
				}
				catch (Exception ex)
				{
					LogError(ex, "DSH 活体接管回填失败");
				}
			}, Array.Empty<object>());
		});
	}

	/// <summary>DSH 自主重启的重接落账：换 tracker、存状态、日志写一行接缝（BootId 不变，
	/// agent 客户端的日志游标自然续接；若新旧进程共用同一份重定向日志文件，尾随也自然续接）。</summary>
	private void FinishDshRetake(int oldPid, int newPid)
	{
		if (_dshTracker == null || _dshTracker.Pid != oldPid)
		{
			return; // 状态已变（停止/又换人），本次结论作废
		}
		_dshTracker = new ProcessTracker(newPid);
		SaveState();
		Log($"[接管] DSH 已自主重启 {oldPid}→{newPid}，进程控制续接");
		_logPending.Enqueue(("── DSH 进程已更替 " + oldPid + "→" + newPid + "(活体接管) ──", "INFO"));
		// 与 AttachDsh 同款兜底：尾随若已停而本面板日志文件还在 → 从文件尾挂回（不重放历史）
		if (_dshTailCts == null && _dshBootLogPath != null && File.Exists(_dshBootLogPath))
		{
			StartDshLogTailer(_dshBootLogPath, startAtEnd: true);
		}
	}

	/// <summary>采集线程/UI 定时器里的端口读取：GetLlamaPort 直读控件可能抛（配置未就绪等），
	/// 调用点按既有惯例兜 1234（自动发现口径）。</summary>
	private int SafeLlamaPort()
	{
		try
		{
			return GetLlamaPort();
		}
		catch
		{
			return 1234;
		}
	}

	/// <summary>llama 活体接管：面板没账/进程已死，但 llama 端口属主是 llama-server 本尊
	///（进程名核实，与启动时状态文件接管的 PID 复用防护同口径）。</summary>
	private void LiveAdoptLlamaIfNeeded()
	{
		if (Environment.TickCount64 < _llamaTakeoverSuppressUntil)
		{
			return;
		}
		int? owner = ProcessHelper.FindProcessByPort(SafeLlamaPort());
		if (!owner.HasValue || !LlamaPidIsServer(owner.Value))
		{
			return;
		}
		if (LiveTakeover.LlamaShouldAdopt(nothingTracked: _llamaProc == null, suppressed: false,
				portOwnerPid: owner, portOwnerIsLlama: true))
		{
			AdoptLlamaLive(owner.Value, freshInstance: true);
		}
	}

	private static bool LlamaPidIsServer(int pid)
	{
		try
		{
			using Process p = Process.GetProcessById(pid);
			return p.ProcessName.StartsWith("llama-server", StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false; // pid 已不存在/读不到：不是可接管对象
		}
	}

	/// <summary>把端口上核实过的 llama-server 接管进面板：按钮/状态切换、采集基线归零、
	/// 日志按 --log-file 续接（stdout 管道对外部进程不可得，如实告知）。</summary>
	private void AdoptLlamaLive(int pid, bool freshInstance)
	{
		Process p;
		try
		{
			p = Process.GetProcessById(pid);
		}
		catch (Exception ex)
		{
			Log("[接管] llama 进程 " + pid + " 已不存在，放弃接管: " + ex.Message);
			return;
		}
		_llamaProc = p;
		// 新实例的计数/时序基线归零：旧采集机器状态续用会把"假在线"的旧数据冻进图表
		_llamaApi?.ResetLogMachine();
		BtnLlamaStart.IsEnabled = false;
		BtnLlamaStop.IsEnabled = true;
		// 重启按钮与停止同态(仅运行中可重启; 状态镜像由本行维护)
		BtnLlamaRestart.IsEnabled = BtnLlamaStop.IsEnabled;
		SetLlamaStatus("● 接管运行中", StatusGreen);
		Log($"[接管] 检测到 llama-server(pid={pid}) 在端口 {SafeLlamaPort()} 运行（非本面板启动），已接管；「停止 Llama」可停它");
		_logPending.Enqueue(("── llama 接管 pid=" + pid + "：API 监测继续"
			+ (freshInstance ? "，新实例采集基线已归零" : "") + " ──", "INFO"));
		// 日志续接：方案里配了 --log-file 就从文件尾挂尾随（外部重启的 llama 只要仍写同一文件即无缝）
		if (TryGetParamValue("log-file", out string lf) && !string.IsNullOrWhiteSpace(lf))
		{
			string logPath = lf.Trim().Trim('"');
			StartLlamaLogTailer(logPath);
			Log("[接管] 已挂 llama 日志尾随（从当前文件尾续）: " + logPath);
		}
		else
		{
			Log("[接管] 未配 --log-file，无过程日志（配 --log-file 可续接）", "WARN");
		}
		SaveState();
	}

	private void ClearStateFor(string svc)
	{
		if (!File.Exists(_stateFile))
		{
			return;
		}
		try
		{
			StateFile stateFile = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_stateFile));
			if (stateFile != null)
			{
				if (svc == "llama")
				{
					stateFile.LlamaPid = null;
				}
				else if (svc == "dsh")
				{
					stateFile.DshPid = null;
				}
				if (stateFile.LlamaPid.HasValue || stateFile.DshPid.HasValue)
				{
					WriteTextAtomic(_stateFile, JsonSerializer.Serialize(stateFile, new JsonSerializerOptions
					{
						WriteIndented = true
					}));
				}
				else
				{
					ClearStateFile();
				}
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "清理状态失败");
		}
	}

	private void ClearStateFile()
	{
		try
		{
			if (File.Exists(_stateFile))
			{
				File.Delete(_stateFile);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "删除状态文件失败");
		}
	}

	// 原子文本写: tmp + File.Replace, 与 SaveConfigFile 同语义。
	// 状态文件半写入(杀进程/断电)会导致重启后无法接管 llama/DSH, 代价高。
	private static void WriteTextAtomic(string path, string text)
	{
		// 临时名必须唯一：状态文件/配置文件有多个写者（UI 保存、agent config/save、OOM 落盘、
		// LoadState 收尾），共用固定 .tmp 时后一个写者的 File.Replace 会因为 tmp 已被前一个
		// 写者换走而抛 FileNotFoundException，那一次保存就无声丢失。
		string tmpPath = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
		File.WriteAllText(tmpPath, text);
		try
		{
			if (File.Exists(path))
			{
				File.Replace(tmpPath, path, path + ".bak"); // 顺手留一份上一版，半写入历史可回滚
			}
			else
			{
				File.Move(tmpPath, path);
			}
		}
		catch (Exception)
		{
			try
			{
				File.Delete(tmpPath);
			}
			catch
			{
				// 清理失败只留一个 .tmp 残file，不影响主异常上抛
			}
			throw;
		}
	}

	private void LoadConfigDirFromFile()
	{
		try
		{
			if (File.Exists(_cfgPathFile))
			{
				ConfigPathFile configPathFile = JsonSerializer.Deserialize<ConfigPathFile>(File.ReadAllText(_cfgPathFile));
				if (!string.IsNullOrEmpty(configPathFile?.Dir) && Directory.Exists(configPathFile.Dir))
				{
					_configDir = configPathFile.Dir;
				}
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "读取配置路径文件失败");
		}
	}

	private void SaveConfigDirToFile()
	{
		try
		{
			File.WriteAllText(_cfgPathFile, JsonSerializer.Serialize(new ConfigPathFile
			{
				Dir = _configDir
			}, new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
		catch (Exception ex)
		{
			LogError(ex, "保存配置路径文件失败");
		}
	}

	private void ChangeConfigPath_Click(object s, RoutedEventArgs e)
	{
		string? dir = PickFolder("选择配置文件存放目录", _configDir);
		if (dir != null)
		{
			_configDir = dir;
			SaveConfigDirToFile();
			Log("Config dir:" + _configDir);
		}
	}

	private ProfileConfig BuildConfig()
	{
		ProfileConfig profileConfig = new ProfileConfig
		{
			ModelPath = InputModelPath.Text,
			MtpPath = InputMtpPath.Text,
			MmprojPath = InputMmprojPath.Text,
			MmprojUrl = InputMmprojUrl.Text,
			NoMmprojOffload = (ChkNoMmprojOffload.IsChecked == true),
			LlamaDir = InputLlamaDir.Text,
			LlamaBackend = ComboBackendChoice(),
			LlamaVariants = _llamaVariants,
			ActiveLlamaVariant = _activeVariant,
			DshDir = InputDshDir.Text,
			DshFront = ComboDshFront.SelectedIndex,
			DshMode = ComboDshMode.SelectedIndex,
			DshAdminMode = (ChkDshAdmin.IsChecked == true),
			MinimizeToTray = (ChkMinimizeToTray.IsChecked == true)
		};
		foreach (KeyValuePair<string, System.Windows.Controls.CheckBox> item3 in _pbw)
		{
			profileConfig.BoolParams[item3.Key] = item3.Value.IsChecked == true;
		}
		foreach (KeyValuePair<string, (System.Windows.Controls.CheckBox, System.Windows.Controls.Control)> item4 in _pw)
		{
			(System.Windows.Controls.CheckBox, System.Windows.Controls.Control) value = item4.Value;
			System.Windows.Controls.CheckBox item = value.Item1;
			System.Windows.Controls.Control item2 = value.Item2;
			string value2 = ((item2 is System.Windows.Controls.ComboBox comboBox) ? comboBox.Text : ((System.Windows.Controls.TextBox)item2).Text);
			profileConfig.ValueParams[item4.Key] = new ValueParamData
			{
				Enabled = (item.IsChecked == true),
				Value = value2
			};
		}
		profileConfig.CmdPreview = (string.IsNullOrEmpty(_lastCmd) ? CmdPreview.Text : _lastCmd);
		profileConfig.CustomArgs = new List<string>(_customArgs);
		profileConfig.VramBreakerEnabled = ChkVramBreaker?.IsChecked == true;
		profileConfig.VramBreakerType = ComboVramBreakerType?.SelectedIndex ?? 0;
		double vramBreakerValue;
		// 全链路 InvariantCulture(与 CheckVramBreaker 的解析一致):
		// 逗号小数 locale 下 CurrentCulture 读写会让熔断阈值"90,5"解析失败而静默失效。
		if (!double.TryParse(TxtVramBreakerVal?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
		{
			NoScrollComboBox comboVramBreakerType = ComboVramBreakerType;
			vramBreakerValue = ((comboVramBreakerType != null && comboVramBreakerType.SelectedIndex == 0) ? 90 : 20);
		}
		else
		{
			vramBreakerValue = result;
		}
		profileConfig.VramBreakerValue = vramBreakerValue;
		return profileConfig;
	}

	private void ApplyConfig(ProfileConfig c)
	{
		// 切换方案时退出命令编辑态，并恢复该方案自己的自定义参数。
		_cmdEditing = false;
		CmdPreview.IsReadOnly = true;
		CmdPreview.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(126, 231, 135));
		CmdPreview.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(13, 17, 23));
		BtnEditCmd.Content = "✏ 编辑命令（仅追加自定义参数）";
		BtnCancelCmd.Visibility = Visibility.Collapsed;
		_customArgs = c.CustomArgs != null ? new List<string>(c.CustomArgs) : new List<string>();
		// llama.cpp 参数改名后，旧 profile 里旧 flag 键的值自动迁移到新 flag
		ParamSchemaService.MigrateProfileFlags(c, _paramDefs);
		// 先按 schema 默认值全量复位控件：下面只会覆盖 profile 里出现的键，
		// 不复位的话上一个方案的勾选/文本会残留进来，再点保存就把 A 的值静默写进 B。
		foreach (ParamDefinition d in _paramDefs)
		{
			if (d.Type == ParamType.Bool)
			{
				if (_pbw.TryGetValue(d.Flag, out System.Windows.Controls.CheckBox boolBox))
				{
					boolBox.IsChecked = string.Equals(d.DefaultValue, "true", StringComparison.OrdinalIgnoreCase);
				}
				continue;
			}
			if (_pw.TryGetValue(d.Flag, out (System.Windows.Controls.CheckBox Cb, System.Windows.Controls.Control Ed) row))
			{
				row.Cb.IsChecked = d.Enabled;
				if (row.Ed is System.Windows.Controls.ComboBox combo)
				{
					combo.Text = d.DefaultValue ?? "";
				}
				else if (row.Ed is System.Windows.Controls.TextBox box)
				{
					box.Text = d.DefaultValue ?? "";
				}
			}
		}
		foreach (KeyValuePair<string, ValueParamData> kv in c.ValueParams)
		{
			if (!_pw.ContainsKey(kv.Key))
			{
				// 参数改名/删除后 profile 里的孤儿键：静默丢弃会让人以为设置还在
				Log("[方案] " + _currentProfile + " 里的参数 \"" + kv.Key + "\" 在当前参数表里不存在，已忽略");
			}
		}
		InputModelPath.Text = c.ModelPath;
		InputMtpPath.Text = c.MtpPath;
		InputMmprojPath.Text = c.MmprojPath;
		InputMmprojUrl.Text = c.MmprojUrl;
		ChkNoMmprojOffload.IsChecked = c.NoMmprojOffload;
		// 先锁变体回写再灌目录：此刻 _llamaVariants/_activeVariant 还是上一个方案的，
		// 不锁的话 TextChanged 会把新方案目录写进旧方案的激活变体，多次跨方案切换后
		// 各变体 Dir 互相串写（曾把「标准 llama.cpp」的 Dir 污染成另一方案的 fork 目录，
		// 表现为"切换版本后程序目录不变"——两个变体已被写成同一目录）。
		// LoadLlamaVariants 内部按激活变体做权威同步并自行复位守卫。
		_variantGuard = true;
		try
		{
			InputLlamaDir.Text = c.LlamaDir;
			LoadLlamaVariants(c);
		}
		finally
		{
			_variantGuard = false;
		}
		SetComboBackendChoice(c.LlamaBackend);
		InputDshDir.Text = c.DshDir;
		ComboDshFront.SelectedIndex = c.DshFront;
		ComboDshMode.SelectedIndex = c.DshMode;
		ChkDshAdmin.IsChecked = c.DshAdminMode;
		ApplyDshFrontUiState();
		ChkMinimizeToTray.IsChecked = c.MinimizeToTray;
		if (ChkVramBreaker != null)
		{
			ChkVramBreaker.IsChecked = c.VramBreakerEnabled;
		}
		if (ComboVramBreakerType != null)
		{
			ComboVramBreakerType.SelectedIndex = c.VramBreakerType;
		}
		if (TxtVramBreakerVal != null)
		{
			TxtVramBreakerVal.Text = c.VramBreakerValue.ToString(CultureInfo.InvariantCulture);
		}
		foreach (KeyValuePair<string, bool> boolParam in c.BoolParams)
		{
			if (_pbw.TryGetValue(boolParam.Key, out System.Windows.Controls.CheckBox value))
			{
				value.IsChecked = boolParam.Value;
			}
		}
		foreach (KeyValuePair<string, ValueParamData> valueParam in c.ValueParams)
		{
			if (_pw.TryGetValue(valueParam.Key, out (System.Windows.Controls.CheckBox, System.Windows.Controls.Control) value2))
			{
				value2.Item1.IsChecked = valueParam.Value.Enabled;
				if (value2.Item2 is System.Windows.Controls.ComboBox comboBox)
				{
					comboBox.Text = valueParam.Value.Value;
				}
				else
				{
					((System.Windows.Controls.TextBox)value2.Item2).Text = valueParam.Value.Value;
				}
			}
		}
		RefreshCmdNow();
		SyncLanPanel();
	}

	private void SaveConfigFile()
	{
		string path = Path.Combine(_configDir, _configFilename);
		try
		{
			if (!Directory.Exists(_configDir))
			{
				Directory.CreateDirectory(_configDir);
			}
			// 原子写: 半写入(进程被杀/断电)不再产生截断的配置文件(临时名唯一, 见 WriteTextAtomic)
			WriteTextAtomic(path, JsonSerializer.Serialize(new ConfigFile
			{
				Profiles = _profiles,
				LlamaScanHits = _llamaScanHits,
				CurrentProfile = _currentProfile,
				WindowWidth = base.ActualWidth,
				WindowHeight = base.ActualHeight
			}, new JsonSerializerOptions
			{
				WriteIndented = true,
				Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
			}));
		}
		catch (Exception ex)
		{
			LogError(ex, "保存配置失败");
			ShowNotice("Save failed:" + ex.Message, isError: true);
		}
	}

	private void RestoreWindowSize()
	{
		try
		{
			if (File.Exists(_windowStateFile))
			{
				ConfigFile configFile = JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(_windowStateFile));
				if (configFile != null && configFile.WindowWidth > 100.0 && configFile.WindowHeight > 100.0)
				{
					base.Width = Math.Min(configFile.WindowWidth, SystemParameters.PrimaryScreenWidth);
					base.Height = Math.Min(configFile.WindowHeight, SystemParameters.PrimaryScreenHeight);
				}
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "恢复窗口尺寸失败");
		}
	}

	private void SaveWindowSize()
	{
		try
		{
			if (base.WindowState != WindowState.Minimized)
			{
				WriteTextAtomic(_windowStateFile, JsonSerializer.Serialize(new ConfigFile
				{
					WindowWidth = base.ActualWidth,
					WindowHeight = base.ActualHeight
				}, new JsonSerializerOptions
				{
					WriteIndented = true
				}));
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "保存窗口尺寸失败");
		}
	}

	private (Dictionary<string, ProfileConfig>, string)? LoadConfigFile()
	{
		string path = Path.Combine(_configDir, _configFilename);
		if (!File.Exists(path))
		{
			return null;
		}
		try
		{
			string json = File.ReadAllText(path);
			ConfigFile configFile = JsonSerializer.Deserialize<ConfigFile>(json);
			if (configFile == null)
			{
				return null;
			}
			// LlamaDSH_Launcher_config.json 顶层 LlamaScanHits(全局扫描结果); 旧格式回退分支视为空表
			_llamaScanHits = configFile.LlamaScanHits ?? new List<Models.LlamaScanRecord>();
			if (configFile.Profiles == null || configFile.Profiles.Count == 0)
			{
				try
				{
					ProfileConfig profileConfig = JsonSerializer.Deserialize<ProfileConfig>(json);
					if (profileConfig != null)
					{
						return (new Dictionary<string, ProfileConfig> { { "Default", profileConfig } }, "Default");
					}
				}
				catch (Exception ex)
				{
					LogError(ex, "旧格式配置解析失败");
				}
			}
			return (configFile.Profiles ?? new Dictionary<string, ProfileConfig>(), configFile.CurrentProfile ?? "Default");
		}
		catch (Exception ex2)
		{
			LogError(ex2, "读取配置文件失败");
			// 损坏文件留底: 否则下一次保存用默认状态覆盖, 多方案数据永久丢失且无感知
			try
			{
				string bak = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + ".bak";
				File.Copy(path, bak, true);
				Log("[配置] 已把损坏的配置文件备份为: " + bak);
				ShowNotice("配置文件损坏无法读取，已备份为 " + Path.GetFileName(bak) + "，本次使用默认配置。", isError: true);
			}
			catch
			{
			}
			return null;
		}
	}

	private void AutoLoadConfig()
	{
		(Dictionary<string, ProfileConfig>, string)? tuple = LoadConfigFile();
		if (!tuple.HasValue)
		{
			RefreshProfileCombo();
			return;
		}
		(Dictionary<string, ProfileConfig>, string) value = tuple.Value;
		Dictionary<string, ProfileConfig> item = value.Item1;
		string item2 = value.Item2;
		_profiles = item;
		_currentProfile = item2;
		RefreshProfileCombo();
		if (item.TryGetValue(item2, out var value2))
		{
			ApplyConfig(value2);
			Log("Loaded:" + item2);
		}
		RestoreWindowSize();
	}

	private void QuickSave_Click(object s, RoutedEventArgs e)
	{
		_profiles[_currentProfile] = BuildConfig();
		SaveConfigFile();
		Log("Saved:" + _currentProfile);
	}

	private void SaveAs_Click(object s, RoutedEventArgs e)
	{
		_profiles[_currentProfile] = BuildConfig();
		Microsoft.Win32.SaveFileDialog saveFileDialog = new Microsoft.Win32.SaveFileDialog
		{
			FileName = _configFilename,
			InitialDirectory = _configDir,
			Filter = "JSON|*.json"
		};
		if (saveFileDialog.ShowDialog() == true)
		{
			try
			{
				File.WriteAllText(saveFileDialog.FileName, JsonSerializer.Serialize(new ConfigFile
				{
					Profiles = _profiles,
					CurrentProfile = _currentProfile,
					WindowWidth = base.ActualWidth,
					WindowHeight = base.ActualHeight
				}, new JsonSerializerOptions
				{
					WriteIndented = true,
					Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
				}));
				Log("Exported:" + saveFileDialog.FileName);
			}
			catch (Exception ex)
			{
				LogError(ex, "导出配置失败");
				ShowNotice("Export failed:" + ex.Message, isError: true);
			}
		}
	}

	private void LoadConfig_Click(object s, RoutedEventArgs e)
	{
		Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
		{
			InitialDirectory = _configDir,
			Filter = "JSON|*.json"
		};
		if (openFileDialog.ShowDialog() != true)
		{
			return;
		}
		try
		{
			string json = File.ReadAllText(openFileDialog.FileName);
			Dictionary<string, ProfileConfig> dictionary;
			string text;
			try
			{
				ConfigFile? configFile = JsonSerializer.Deserialize<ConfigFile>(json);
				dictionary = configFile?.Profiles ?? new Dictionary<string, ProfileConfig>();
				text = configFile?.CurrentProfile ?? dictionary.Keys.FirstOrDefault() ?? "Default";
			}
			catch (Exception ex)
			{
				LogError(ex, "旧格式配置解析失败");
				ProfileConfig value = JsonSerializer.Deserialize<ProfileConfig>(json);
				dictionary = new Dictionary<string, ProfileConfig> { 
				{
					Path.GetFileNameWithoutExtension(openFileDialog.FileName),
					value
				} };
				text = dictionary.Keys.First();
			}
			foreach (KeyValuePair<string, ProfileConfig> item in dictionary)
			{
				_profiles[item.Key] = item.Value;
			}
			_currentProfile = text;
			RefreshProfileCombo();
			if (_profiles.TryGetValue(text, out ProfileConfig value2))
			{
				ApplyConfig(value2);
			}
			Log("Loaded:" + openFileDialog.FileName);
		}
		catch (Exception ex2)
		{
			LogError(ex2, "加载配置失败");
			ShowNotice("Load failed:" + ex2.Message, isError: true);
		}
	}

	private void RefreshProfileCombo()
	{
		ComboProfile.SelectionChanged -= ProfileChanged;
		ComboProfile.Items.Clear();
		foreach (string key in _profiles.Keys)
		{
			ComboProfile.Items.Add(key);
		}
		if (_profiles.ContainsKey(_currentProfile))
		{
			ComboProfile.SelectedItem = _currentProfile;
		}
		else if (ComboProfile.Items.Count > 0)
		{
			_currentProfile = ComboProfile.SelectedItem?.ToString() ?? "";
		}
		ComboProfile.SelectionChanged += ProfileChanged;
	}

	private void ProfileChanged(object s, SelectionChangedEventArgs e)
	{
		string text = ComboProfile.SelectedItem?.ToString();
		if (!string.IsNullOrEmpty(text) && _profiles.ContainsKey(text))
		{
			// 切换前把当前面板状态写回原方案, 避免未点保存的修改静默丢失
			if (_profiles.ContainsKey(_currentProfile))
			{
				try
				{
					_profiles[_currentProfile] = BuildConfig();
				}
				catch (Exception ex)
				{
					LogError(ex, "切换方案前保存当前配置失败, 保留原方案内容");
				}
			}
			_currentProfile = text;
			ApplyConfig(_profiles[text]);
			Log("Switched:" + text);
		}
	}

	private void SaveProfile_Click(object s, RoutedEventArgs e)
	{
		_profiles[_currentProfile] = BuildConfig();
		SaveConfigFile();
		Log("Saved:" + _currentProfile);
	}

	private void NewProfile_Click(object s, RoutedEventArgs e)
	{
		Window dlg = new Window
		{
			Title = "新建方案",
			Width = 350.0,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 34)),
			ResizeMode = ResizeMode.NoResize
		};
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(16.0)
		};
		stackPanel.Children.Add(new TextBlock
		{
			Text = "方案名称:",
			Foreground = System.Windows.Media.Brushes.White
		});
		System.Windows.Controls.TextBox textBox = new System.Windows.Controls.TextBox
		{
			Margin = new Thickness(0.0, 8.0, 0.0, 16.0)
		};
		stackPanel.Children.Add(textBox);
		StackPanel stackPanel2 = new StackPanel
		{
			Orientation = System.Windows.Controls.Orientation.Horizontal,
			HorizontalAlignment = System.Windows.HorizontalAlignment.Right
		};
		System.Windows.Controls.Button button = new System.Windows.Controls.Button
		{
			Content = "确定",
			Width = 80.0,
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		};
		System.Windows.Controls.Button button2 = new System.Windows.Controls.Button
		{
			Content = "取消",
			Width = 80.0
		};
		button.Click += delegate
		{
			dlg.DialogResult = true;
			dlg.Close();
		};
		button2.Click += delegate
		{
			dlg.DialogResult = false;
			dlg.Close();
		};
		stackPanel2.Children.Add(button);
		stackPanel2.Children.Add(button2);
		stackPanel.Children.Add(stackPanel2);
		dlg.Content = stackPanel;
		if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(textBox.Text))
		{
			string text = textBox.Text.Trim();
			if (_profiles.ContainsKey(text))
			{
				ShowNotice("已存在同名方案");
				return;
			}
			_profiles[text] = BuildConfig();
			_currentProfile = text;
			RefreshProfileCombo();
			SaveConfigFile();
			Log("新建方案:" + text);
		}
	}

	private void RenameProfile_Click(object s, RoutedEventArgs e)
	{
		string currentProfile = _currentProfile;
		Window dlg = new Window
		{
			Title = "重命名方案",
			Width = 350.0,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 34)),
			ResizeMode = ResizeMode.NoResize
		};
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(16.0)
		};
		stackPanel.Children.Add(new TextBlock
		{
			Text = "将 \"" + currentProfile + "\" 重命名为:",
			Foreground = System.Windows.Media.Brushes.White
		});
		System.Windows.Controls.TextBox textBox = new System.Windows.Controls.TextBox
		{
			Margin = new Thickness(0.0, 8.0, 0.0, 16.0),
			Text = currentProfile
		};
		stackPanel.Children.Add(textBox);
		StackPanel stackPanel2 = new StackPanel
		{
			Orientation = System.Windows.Controls.Orientation.Horizontal,
			HorizontalAlignment = System.Windows.HorizontalAlignment.Right
		};
		System.Windows.Controls.Button button = new System.Windows.Controls.Button
		{
			Content = "确定",
			Width = 80.0,
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		};
		System.Windows.Controls.Button button2 = new System.Windows.Controls.Button
		{
			Content = "取消",
			Width = 80.0
		};
		button.Click += delegate
		{
			dlg.DialogResult = true;
			dlg.Close();
		};
		button2.Click += delegate
		{
			dlg.DialogResult = false;
			dlg.Close();
		};
		stackPanel2.Children.Add(button);
		stackPanel2.Children.Add(button2);
		stackPanel.Children.Add(stackPanel2);
		dlg.Content = stackPanel;
		if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(textBox.Text))
		{
			return;
		}
		string text = textBox.Text.Trim();
		if (!(text == currentProfile))
		{
			if (_profiles.ContainsKey(text))
			{
				ShowNotice("已存在同名方案");
				return;
			}
			_profiles[text] = _profiles[currentProfile];
			_profiles.Remove(currentProfile);
			_currentProfile = text;
			RefreshProfileCombo();
			SaveConfigFile();
			Log("重命名方案: " + currentProfile + " → " + text);
		}
	}

	private void DeleteProfile_Click(object s, RoutedEventArgs e)
	{
		if (_profiles.Count <= 1)
		{
			ShowNotice("至少需要保留一个方案");
		}
		else if (System.Windows.MessageBox.Show("确定删除方案 \"" + _currentProfile + "\"？", "确认删除", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
		{
			string currentProfile = _currentProfile;
			_profiles.Remove(_currentProfile);
			_currentProfile = _profiles.Keys.First();
			RefreshProfileCombo();
			if (_profiles.TryGetValue(_currentProfile, out ProfileConfig value))
			{
				ApplyConfig(value);
			}
			SaveConfigFile();
			Log("已删除方案: " + currentProfile + ", 当前: " + _currentProfile);
		}
	}

	// ── 浏览器式选项卡：路径配置 / 参数配置 / 命令预览 ───────────────

	private void SwitchSection_Click(object sender, RoutedEventArgs e)
	{
		ShowSection((sender as System.Windows.Controls.Button)?.Tag as string ?? "path");
	}

	private void ShowSection(string which)
	{
		SecPath.Visibility = which == "path" ? Visibility.Visible : Visibility.Collapsed;
		SecParam.Visibility = which == "param" ? Visibility.Visible : Visibility.Collapsed;
		SecCmd.Visibility = which == "cmd" ? Visibility.Visible : Visibility.Collapsed;
		StyleTabButton(TabBtnPath, which == "path");
		StyleTabButton(TabBtnParam, which == "param");
		StyleTabButton(TabBtnCmd, which == "cmd");
		if (which == "path")
		{
			// 切到运行环境页时把局域网共享面板对齐参数现状(方案切换/参数页改动后的回归)
			SyncLanPanel();
		}
	}

	private static void StyleTabButton(System.Windows.Controls.Button b, bool active)
	{
		b.Background = active ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 34)) : System.Windows.Media.Brushes.Transparent;
		b.Foreground = active ? System.Windows.Media.Brushes.White : new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 179, 194));
	}

	// ── Node 环境：傻瓜式安装/更新/配置（一键部署，供 DSH 启动/重建使用）───────────────

	private bool _nodeEnvBusy;

	private void SetNodeEnvBusy(bool busy)
	{
		_nodeEnvBusy = busy;
		BtnInstallNodeEnv.IsEnabled = !busy;
		BtnRefreshNodeEnv.IsEnabled = !busy;
	}

	private void NodeLogLine(string line)
	{
		// Node 环境的专属日志窗已移除：统一并入右侧「运行日志」，带 [Node] 前缀便于过滤；
		// Log 自带 UI 线程转发，与原先的 BeginInvoke 等价。pnpm install 上千行输出由
		// LogArea/AppendRunLog 的既有截断逻辑兜住，这里不再自设 500 行上限。
		Log("[Node] " + line);
	}

	private async void RefreshNodeEnv_Click(object sender, RoutedEventArgs e)
	{
		if (_nodeEnvBusy) return;
		SetNodeEnvBusy(true);
		try { await DoRefreshNodeStatus(); }
		catch (Exception ex)
		{
			// async void 漏掉 catch 会逃逸成 Dispatcher 未处理异常（弹崩溃框），这里必须兜住
			AppLog.WriteError("刷新 Node 状态失败: " + ex);
			NodeLogLine("状态刷新失败：" + ex.Message);
		}
		finally { SetNodeEnvBusy(false); }
	}

	private async Task RefreshNodeStatusAsync()
	{
		if (_nodeEnvBusy) return;
		SetNodeEnvBusy(true);
		try { await DoRefreshNodeStatus(); }
		catch (Exception ex) { LblNodeStatus.Text = "检测失败: " + ex.Message; }
		finally { SetNodeEnvBusy(false); }
	}

	private async Task DoRefreshNodeStatus()
	{
		var status = await Task.Run(() => NodeSetup.Detect());
		string latest = await NodeSetup.GetLatestV24Async();
		UpdateNodeLabels(status, latest);
	}

	private void UpdateNodeLabels(NodeSetup.NodeStatus st, string latest)
	{
		if (st.MeetsRequirement)
		{
			string extra = (latest != "" && st.Node24Version != latest) ? "  ·  ⬆ 可更新" : "";
			LblNodeStatus.Text = "✅ Node " + st.Node24Version + extra + " — " + st.Node24Exe;
		}
		else if (st.AnyNodeExe != null)
		{
			LblNodeStatus.Text = "⚠️ 当前 node " + st.AnyNodeVersion + " 不满足要求（DSH 需要 v24+）— " + st.AnyNodeExe;
		}
		else
		{
			LblNodeStatus.Text = "❌ 未找到 Node（DSH 启动/重建必需）";
		}
		if (st.PnpmExe != null)
		{
			LblPnpmStatus.Text = "✅ pnpm " + st.PnpmVersion + " — " + st.PnpmExe;
		}
		else
		{
			LblPnpmStatus.Text = "❌ 未找到 pnpm（插件安装/升级必需，可用下方按钮一并安装）";
		}
		if (latest != "")
		{
			bool upToDate = st.MeetsRequirement && st.Node24Version == latest;
			LblLatestStatus.Text = "最新 v24.x: " + latest + (upToDate ? "  ·  当前已是最新" : "");
		}
		else
		{
			LblLatestStatus.Text = "未能查询最新 v24.x 版本号（网络不可用或镜像不可达）";
		}
	}

	private async void InstallNodeEnv_Click(object sender, RoutedEventArgs e)
	{
		if (_nodeEnvBusy) return;
		SetNodeEnvBusy(true);
		// 必须在 UI 线程取（EffectiveDshDir 会读控件），后台线程只消费字符串
		string dshDirForLinks = EffectiveDshDir();
		try
		{
			await Task.Run(async () =>
			{
				Action<string> log = s => NodeLogLine(s);
				log("── 开始安装/更新 Node 环境 ──");
				string latest = await NodeSetup.GetLatestV24Async();
				if (latest == "") throw new Exception("无法查询最新 v24.x 版本号：网络不可用或镜像不可达，请检查网络后重试。");

				var st = NodeSetup.Detect();
				// 版本探测失败(node.exe 存在但 node -v 无输出, 常见于安全软件拦截):
				// 视作"已安装未知版本"跳过重装, 避免每次点击都白跑一遍 30MB MSI
				bool versionUnknown = st.Node24Exe != null && string.IsNullOrEmpty(st.Node24Version);
				bool needNode = !st.MeetsRequirement || (st.Node24Version != latest && !versionUnknown);
				bool needPnpm = st.PnpmExe == null;
				if (versionUnknown)
				{
					log("⚠ Node " + st.Node24Exe + " 存在但版本探测失败（node -v 无输出）。跳过重装——若确需更新请先手动确认 node 可运行。");
				}

				if (!needNode && !needPnpm)
				{
					log("当前环境已是最新（node " + latest + " + pnpm），无需操作。");
					return;
				}

				string tempDir = Path.Combine(Path.GetTempPath(), "dsh_node_install");
				Directory.CreateDirectory(tempDir);

				if (needNode)
				{
					string currentDesc = st.Node24Exe != null ? st.Node24Version : (st.AnyNodeExe != null ? st.AnyNodeVersion + "（不满足要求）" : "未安装");
					log("目标版本: " + latest + "  当前: " + currentDesc);
					string? msi = await NodeSetup.DownloadMsiAsync(latest, tempDir, log);
					if (msi == null) throw new Exception("MSI 下载失败：所有源均不可达。也可手动到 https://nodejs.org 下载安装。");
					try
					{
						if (!NodeSetup.InstallMsi(msi, log, out bool needReboot)) throw new Exception("安装器未成功完成（见上方退出码）。");
						if (needReboot)
						{
							// 3010/1641：安装已成功但重启前 node 尚未生效，继续 Detect→InstallPnpm 只会必然失败，这里直接收尾（不是失败）。
							log("Node 已安装完成，但需要重启 Windows 后才能生效；请重启后再次点击【安装/更新 Node 环境】完成 pnpm 安装。");
							return;
						}
					}
					finally
					{
						// 安装结束后（成功/失败/超时）都清掉临时包，避免残留占空间
						try { File.Delete(msi); } catch { /* ignore */ }
					}
				}

				var st2 = NodeSetup.Detect();
				if (st2.PnpmExe == null)
				{
					if (!NodeSetup.InstallPnpm(log)) throw new Exception("pnpm 安装失败。也可在 node 目录手动运行 npm install -g pnpm。");
				}

				var st3 = NodeSetup.Detect();
				if (st3.MeetsRequirement && st3.PnpmExe != null)
				{
					log("✅ 完成: node " + st3.Node24Version + " + pnpm " + st3.PnpmVersion);
					log("PATH 已由安装器自动配置，新开的终端立即生效。");

					// Node 换版本/换机器后，DSH 的 node_modules 里 pnpm workspace 链接可能悬空
					// （绝对路径残留），顺手重连一次，避免用户点"启动 DSH"才发现 Cannot find package。
					if (!string.IsNullOrEmpty(dshDirForLinks))
					{
						try
						{
							log("检查 DSH 的 node_modules 链接…");
							(int Detected, int Relinked, int Removed, int Failed) link =
								DshCompatService.RepairBrokenLinksOnly(dshDirForLinks, _currentProfile);
							if (link.Detected == 0)
							{
								log("DSH node_modules 链接正常。");
							}
							else
							{
								log("失效链接 " + link.Detected + " 条 → 重连 " + link.Relinked + " / 清理 " + link.Removed
									+ (link.Failed > 0 ? " / 失败 " + link.Failed : ""));
							}
						}
						catch (Exception linkEx)
						{
							log("链接自检跳过：" + linkEx.Message);
						}
					}
				}
				else
				{
					throw new Exception("安装完成但校验未通过，请点“刷新状态”查看详情。");
				}
			});

			await DoRefreshNodeStatus();
		}
		catch (Exception ex)
		{
			NodeLogLine("❌ " + ex.Message);
			AppLog.WriteError("InstallNodeEnv_Click: " + ex);
			NodeLogLine("💡 可点【📋 复制诊断】把本次错误与环境信息复制出来。");
			ShowNotice("Node 环境安装失败：" + ex.Message, isError: true);
		}
		finally
		{
			SetNodeEnvBusy(false);
		}
	}

	private void Window_Loaded(object sender, RoutedEventArgs e)
	{
		AutoLoadConfig();
		// 目录探测可能涉及 WMI/磁盘扫描：先让窗口画出来，再在 UI 空闲时执行。
		Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)EnsureDirsDetected);
		ClampToWorkArea();
		string text = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app.ico");
		if (File.Exists(text))
		{
			try
			{
				base.Icon = new BitmapImage(new Uri(text));
			}
			catch (Exception ex)
			{
				LogError(ex, "加载窗口图标失败");
			}
		}
		// 启动后台自动检查更新已移除（2026-12-01）——检查一律走「🔄 检查更新」手动按钮 / Agent 接口
		// Node 环境状态：后台异步刷新，不阻塞启动。
		_ = RefreshNodeStatusAsync();
	}

	private void ClampToWorkArea()
	{
		try
		{
			// SystemParameters.WorkArea 已是 DIP(WPF 逻辑单位)，直接使用；
			// 旧实现误除以 DPI 缩放系数，导致缩放≠100% 的屏幕上工作区被算错、窗体超出屏幕
			Rect workArea = SystemParameters.WorkArea;
			if (base.Width > workArea.Width)
			{
				base.Width = workArea.Width;
			}
			if (base.Height > workArea.Height)
			{
				base.Height = workArea.Height;
			}
			if (base.Left < workArea.Left)
			{
				base.Left = workArea.Left;
			}
			if (base.Top < workArea.Top)
			{
				base.Top = workArea.Top;
			}
			if (base.Left + base.Width > workArea.Right)
			{
				base.Left = workArea.Right - base.Width;
			}
			if (base.Top + base.Height > workArea.Bottom)
			{
				base.Top = workArea.Bottom - base.Height;
			}
		}
		catch (Exception ex)
		{
			AppLog.WriteError("窗口钳制到工作区失败: " + ex.Message);
		}
	}

	private void Window_Closing(object sender, CancelEventArgs e)
	{
		if (_exiting)
		{
			return; // QuitApp/Shutdown 重入, 放行关闭
		}
		if (ChkMinimizeToTray.IsChecked == true && _trayIcon != null)
		{
			EnterTrayLightMode();
			Hide();
			_trayIcon.ShowBalloonTip(2000, "Llama 启动器", "程序已最小化到系统托盘", ToolTipIcon.Info);
			e.Cancel = true;
			return;
		}
		bool flag = IsAlive(_llamaProc);
		// 桌面壳在跑也算"有服务在运行"：ExitCore→StopDsh 已含壳的收尾
		bool flag2 = HasDsh() || ShellUp();
		bool flag3 = true;
		if (flag | flag2)
		{
			string text = "检测到以下服务正在运行：\n\n";
			if (flag)
			{
				text += "  • Llama Server\n";
			}
			if (HasDsh())
			{
				text += "  • DSH Web\n";
			}
			if (ShellUp())
			{
				text += "  • DSH 桌面壳\n";
			}
			text += "\n请选择操作：\n\n  是(Y) — 停止所有服务并退出\n  否(N) — 不停止服务直接退出\n  取消 — 返回程序";
			MessageBoxResult messageBoxResult = System.Windows.MessageBox.Show(text, "确认退出", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
			if (messageBoxResult == MessageBoxResult.Cancel)
			{
				e.Cancel = true;
				return;
			}
			flag3 = messageBoxResult == MessageBoxResult.Yes;
		}
		_exiting = true; // Shutdown 会再次触发 Closing, 入口守卫放行(此处先置位防重入二次弹窗)
		ExitCore(flag3);
		System.Windows.Application.Current.Shutdown();
	}

	// ═════════════════ Agent 调试/调用接口(127.0.0.1 + token; 内核见 Services/AgentApi.cs) ═════════════════
	// 端点命名对齐 Linux 侧 main.py ROUTES。所有涉 UI/控件的操作统一 marshal 回 UI 线程,
	// 带超时保护, 永不把异常抛回 HTTP 线程池。stdout/HTTP 输出均为可解析 JSON。

	private AgentApi? _agentApi;

	private void TryStartAgentApi()
	{
		try
		{
			AgentApi api = new AgentApi();
			api.RegisterGet("ping", delegate
			{
				return "{\"ok\":true,\"app\":\"llamadsh-launcher\",\"cli\":\"LlamaDSH_Launcher.exe cli help\"}";
			});
			api.RegisterGet("status", delegate { return AgentStatusJson(); });
			api.RegisterGet("monitor", delegate { return AgentMonitorJson(); });
			api.RegisterGet("logs", AgentLogsTail);
			// Linux 侧 logs 是 POST(游标式)，Windows 原本只有 GET：两种方法都受理
			api.RegisterPost("logs", AgentLogsTail);
			api.RegisterGet("profiles", delegate { return AgentProfilesJson(); });
			api.RegisterGet("breaker", delegate { return AgentBreakerGet(); });
			api.RegisterGet("llama/raw", AgentLlamaRaw);
			api.RegisterPost("llama/start", delegate (string body) { return AgentLlamaStart(body); });
			api.RegisterPost("llama/stop", delegate (string body) { return AgentLlamaStop(body); });
			api.RegisterPost("dsh/start", delegate (string body) { return AgentDshStart(body); });
			api.RegisterPost("dsh/stop", delegate (string body) { return AgentDshStop(body); });
			api.RegisterPost("lightweight", AgentLightweight);
			api.RegisterPost("window", AgentWindowOp);
			api.RegisterPost("profiles/use", AgentProfileUse);
			api.RegisterPost("breaker", AgentBreakerSet);
			api.RegisterPost("logs/clear", delegate
			{
				lock (_runLogLock)
				{
					// 先落盘再清缓冲: 否则被清掉的行永远进不了 run.log(清空只该影响 agent 侧视图)
					FlushRunLogLocked();
					_runRing.Clear();
				}
				return AgentOk("运行日志缓冲已清空(LogArea 界面内容不动; run.log 不删, seq 不回卷)");
			});
			api.RegisterPost("config/save", delegate (string body)
			{
				// Linux 侧 config/save 接收完整 config 对象并落盘；Windows 侧写的是界面当前状态。
				// 带 config 字段时必须明确拒绝，否则会"报告成功但一个字都没写"。
				if (AgentBodyHasProp(body, "config"))
				{
					return AgentErr("Windows 侧 config/save 只把界面当前状态写回配置文件，不接受请求体里的 config 对象。改配置请用 profiles/use + 界面，或 /api/breaker 等专用端点");
				}
				return AgentOp(delegate
				{
					_profiles[_currentProfile] = BuildConfig();
					SaveConfigFile();
					return AgentOk("当前界面配置已写回配置文件");
				});
			});
			api.RegisterPost("quit", AgentQuitOp);
			// 分钟级操作一律走任务模型（对齐 Linux 侧 run_job/api_job）：立即返回 {"job":"<id>"}，
			// 由调用方轮询 GET /api/job?id=。同步返回会撞 AgentOp 的 30s 上限——客户端先放弃、
			// 这边还在跑，同一操作被重复执行（webui 已修过同一族问题）。
			api.RegisterGet("job", delegate (string q) { return AgentJobJson(AgentQueryStr(q, "id")); });
			api.RegisterPost("job", delegate (string body) { return AgentJobJson(AgentBodyStr(body, "id")); });
			api.RegisterPost("update/check", AgentUpdateCheckOp);
			api.RegisterPost("update/do", AgentUpdateDoOp);
			api.RegisterPost("dsh/compat", AgentCompatOp);
			api.RegisterPost("dsh/compat/repair", AgentCompatRepairOp);
			api.RegisterPost("dsh/backup", AgentDshBackupOp);
			api.RegisterPost("dsh/restore", AgentDshRestoreOp);
			api.RegisterGet("dsh/status", delegate { return AgentDshStatus(); });
			api.RegisterPost("dsh/status", delegate { return AgentDshStatus(); });
			api.RegisterPost("dsh/rebuild", AgentDshRebuildOp);
			api.RegisterGet("llama/variants", delegate { return AgentLlamaVariants(); });
			api.RegisterPost("llama/variants", delegate { return AgentLlamaVariants(); });
			api.RegisterPost("llama/variants/switch", AgentLlamaVariantSwitch);
			api.RegisterPost("llama/variants/remove", AgentLlamaVariantRemove);
			api.RegisterPost("llama/variants/add_installed", AgentLlamaVariantAddInstalled);
			api.RegisterPost("llama/variants/scan", AgentLlamaVariantsScan);
			api.RegisterPost("dsh/plugins/set_active", AgentDshPluginSetActive);
			api.RegisterPost("dsh/plugins/exempt", AgentDshPluginExempt);
			api.RegisterPost("dsh/plugins/upgrade", AgentDshPluginUpgrade);
			api.RegisterPost("dsh/plugins/uninstall", AgentDshPluginUninstall);
			api.RegisterGet("preview", delegate { return AgentPreviewJson(); });
			api.RegisterPost("preview", delegate { return AgentPreviewJson(); });
			api.RegisterGet("node/status", delegate { return AgentNodeStatusJson(); });
			api.RegisterPost("node/status", delegate { return AgentNodeStatusJson(); });
			string? fail;
			if (api.Start(out fail))
			{
				_agentApi = api;
				Log("[Agent] 调试接口就绪: http://127.0.0.1:" + api.Port + "/api/status  (token 见 " + api.ConfigFile + ")");
			}
			else
			{
				Log("[Agent] 接口未启用: " + fail);
			}
		}
		catch (Exception ex)
		{
			LogError(ex, "Agent 接口启动失败");
		}
	}

	// ---------- Agent 异步任务模型（与 Linux 侧 main.py run_job / api_job 同一契约） ----------
	// Linux 有 JOBS + GET/POST /api/job，Windows 此前只有同步 marshal：任何分钟级操作
	// （更新、兼容修复、pnpm）在 HTTP 上必然撞 AgentOp 的 30s 上限，客户端先放弃而这边还在跑。
	private sealed class AgentJob
	{
		public string Name = "";

		public string Status = "running";

		public readonly List<string> Log = new List<string>();

		public string Result = "";

		public DateTime StartedUtc;
	}

	private readonly Dictionary<string, AgentJob> _agentJobs = new Dictionary<string, AgentJob>();

	private readonly object _agentJobsLock = new object();

	private int _agentJobSeq;

	/// <summary>把长操作放到后台线程并登记：立即返回 {"ok":true,"job":"&lt;id&gt;"}，调用方轮询 /api/job。</summary>
	private string AgentRunJob(string name, Func<Action<string>, string> work)
	{
		string jid;
		AgentJob job;
		lock (_agentJobsLock)
		{
			_agentJobSeq += 1;
			jid = _agentJobSeq.ToString(CultureInfo.InvariantCulture);
			job = new AgentJob { Name = name, StartedUtc = DateTime.UtcNow };
			_agentJobs[jid] = job;
			// 长驻进程防护: 已结束的任务只保留最近 20 个
			List<KeyValuePair<string, AgentJob>> finished = new List<KeyValuePair<string, AgentJob>>();
			foreach (KeyValuePair<string, AgentJob> kv in _agentJobs)
			{
				if (kv.Value.Status != "running")
				{
					finished.Add(kv);
				}
			}
			if (finished.Count > 20)
			{
				finished.Sort(delegate (KeyValuePair<string, AgentJob> a, KeyValuePair<string, AgentJob> b)
				{
					return a.Value.StartedUtc.CompareTo(b.Value.StartedUtc);
				});
				for (int i = 0; i < finished.Count - 20; i++)
				{
					_agentJobs.Remove(finished[i].Key);
				}
			}
		}
		Task.Run(delegate
		{
			try
			{
				string res = work(delegate (string line)
				{
					lock (job.Log)
					{
						if (job.Log.Count < 5000)
						{
							job.Log.Add(line ?? "");
						}
					}
					Log(line ?? "");
				});
				job.Result = res;
				job.Status = "done";
			}
			catch (Exception ex)
			{
				job.Result = ex.Message;
				job.Status = "error";
				LogError(ex, "Agent 后台任务 " + name);
			}
		});
		return JsonSerializer.Serialize(new Dictionary<string, object>
		{
			["ok"] = true,
			["job"] = jid
		}, AgentApi.JsonOpts);
	}

	private string AgentJobJson(string? id)
	{
		AgentJob? job;
		lock (_agentJobsLock)
		{
			_agentJobs.TryGetValue(id ?? "", out job);
		}
		if (job == null)
		{
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = false,
				["status"] = "unknown",
				["error"] = "未知任务 id: " + (id ?? "") + "; 长操作先 POST 对应端点取 job id"
			}, AgentApi.JsonOpts);
		}
		List<string> tail;
		lock (job.Log)
		{
			int from = (job.Log.Count > 200) ? (job.Log.Count - 200) : 0;
			tail = job.Log.GetRange(from, job.Log.Count - from);
		}
		return JsonSerializer.Serialize(new Dictionary<string, object>
		{
			["ok"] = job.Status != "error",
			["id"] = id,
			["name"] = job.Name,
			["status"] = job.Status,
			["started_at_utc"] = job.StartedUtc.ToString("o"),
			["log"] = tail,
			["result"] = job.Result
		}, AgentApi.JsonOpts);
	}

	/// <summary>从 GET query 里取一个参数（AgentBodyStr 的 GET 对应物）。</summary>
	private string AgentQueryStr(string query, string prop)
	{
		string[] parts = (query ?? "").Split('&');
		foreach (string part in parts)
		{
			int eq = part.IndexOf('=');
			if (eq <= 0 || !string.Equals(part.Substring(0, eq), prop, StringComparison.Ordinal))
			{
				continue;
			}
			string v = part.Substring(eq + 1);
			try
			{
				return Uri.UnescapeDataString(v);
			}
			catch (Exception ex)
			{
				LogError(ex, "Agent query 参数解码失败: " + v);
				return v;
			}
		}
		return "";
	}

	/// <summary>POST /api/update/check {"target":"llama"|"dsh","dir"?} → {"job":id}。</summary>
	private string AgentUpdateCheckOp(string body)
	{
		string target = AgentBodyStr(body, "target") ?? "llama";
		string dirArg = AgentBodyStr(body, "dir") ?? "";
		string llamaDir = "";
		string dshDir = "";
		string backend = "vulkan";
		AgentUi<int>(delegate
		{
			llamaDir = Toolchain.NormalizeDir(InputLlamaDir.Text);
			dshDir = EffectiveDshDir();
			backend = ResolveBackend();
			return 0;
		}, 5000);
		string dir = (!string.IsNullOrWhiteSpace(dirArg)) ? Toolchain.NormalizeDir(dirArg) : ((target == "llama") ? llamaDir : dshDir);
		if (string.IsNullOrWhiteSpace(dir))
		{
			return AgentErr("未确定目录: 传 {\"dir\":\"...\"}，或先在界面上填好 " + target + " 目录");
		}
		// 血缘（2026-11-29 prism 事故）：agent 无头路径此前硬编码官方仓库——目录是 fork 构建
		// 时会拿到上游 release 覆盖出混装。现在按目录反查变体的 Repo/TagPrefix。
		Models.LlamaVariant? dirVar = default;
		string expectedPrefix = "";
		string updateRepo = "ggml-org/llama.cpp";
		AgentUi<int>(delegate
		{
			dirVar = _llamaVariants.FirstOrDefault(v => Toolchain.NormalizeDir(v.Dir) == dir);
			if (dirVar != null)
			{
				updateRepo = string.IsNullOrWhiteSpace(dirVar.Repo) ? updateRepo : dirVar.Repo;
				expectedPrefix = ExpectedPrefixFor(dirVar, updateRepo);
			}
			return 0;
		}, 5000);
		// 层4½（2026-12-01 实测放行）：名字声明 fork 家族而登记说官方 = 登记矛盾，拒绝探测/更新——
		// 否则 agent 无头链会把官方 release 喂给 fork 目录
		if (target == "llama" && dirVar != null)
		{
			string? fam = LlamaLineage.ForkFamilyPrefixFromName(dirVar.Name);
			if (fam != null && LlamaLineage.IsOfficialRepo(updateRepo))
			{
				return AgentErr("变体「" + dirVar.Name + "」名字带 fork 家族前缀 " + fam.TrimEnd('-') + " 而登记仓库为官方——登记矛盾，已阻止。请在界面「管理引擎版本」移除后重登记选对来源仓库");
			}
		}
		return AgentRunJob("update/check " + target, delegate (Action<string> jl)
		{
			if (target == "llama")
			{
				int? local = UpdateService.GetLocalLlamaBuild(dir);
				// 2026-12-06 回移 Linux strict 后端闸门：与界面链同口径——目录里已装的后端探得到就按它取包
				// 并禁止跨后端回退（agent 无头链此前只按 ResolveBackend，同样会覆盖 ROCm 安装）
				string detectedAgent = UpdateService.DetectedUpdateBackend(dir);
				bool strictAgent = detectedAgent.Length > 0;
				string backendAgent = strictAgent ? detectedAgent : backend;
				bool missAgent = false;
				UpdateService.LlamaReleaseInfo? latest = UpdateService.FetchLatestLlamaRelease(updateRepo, backendAgent, null, expectedPrefix, strictAgent, out missAgent);
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = latest != null,
					["target"] = "llama",
					["dir"] = dir,
					["backend"] = backendAgent,
					["backend_source"] = strictAgent ? "detected" : "resolved",
					["local"] = local,
					["latest"] = latest?.Build ?? 0,
					["tag"] = latest?.Tag ?? "",
					["up_to_date"] = local.HasValue && latest != null && local.Value >= latest.Build,
					["error"] = (latest == null)
						? (missAgent ? UpdateService.StrictBackendMissMessage(updateRepo, backendAgent, dir) : "上游版本探测失败（GitHub 直连与镜像链都不可用）")
						: ""
				}, AgentApi.JsonOpts);
			}
			string err = "";
			UpdateService.DshUpdateInfo? info = UpdateService.CheckDshUpdate(dir, out err);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = info != null,
				["target"] = "dsh",
				["dir"] = dir,
				["branch"] = info?.Branch ?? "",
				["local_head"] = info?.LocalHead ?? "",
				["remote_head"] = info?.RemoteHead ?? "",
				["ahead"] = info?.Ahead ?? 0,
				["behind"] = info?.Behind ?? 0,
				["compared_via"] = info?.Mirror ?? "origin",
				["up_to_date"] = info != null && info.Behind == 0,
				["error"] = err
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/update/do {"target":"llama"|"dsh","dir"?} → {"job":id}。运行中直接拒绝，避免占用文件失败半更新。</summary>
	private string AgentUpdateDoOp(string body)
	{
		string target = AgentBodyStr(body, "target") ?? "dsh";
		string dirArg = AgentBodyStr(body, "dir") ?? "";
		string llamaDir = "";
		string dshDir = "";
		string backend = "vulkan";
		bool llamaRunning = false;
		bool dshRunning = false;
		AgentUi<int>(delegate
		{
			llamaDir = Toolchain.NormalizeDir(InputLlamaDir.Text);
			dshDir = EffectiveDshDir();
			backend = ResolveBackend();
			llamaRunning = IsAlive(_llamaProc);
			dshRunning = HasDsh();
			return 0;
		}, 5000);
		string dir = (!string.IsNullOrWhiteSpace(dirArg)) ? Toolchain.NormalizeDir(dirArg) : ((target == "llama") ? llamaDir : dshDir);
		if (string.IsNullOrWhiteSpace(dir))
		{
			return AgentErr("未确定目录: 传 {\"dir\":\"...\"}，或先在界面上填好 " + target + " 目录");
		}
		if (target == "llama")
		{
			if (llamaRunning)
			{
				return AgentErr("llama-server 正在运行: 先 POST /api/llama/stop 再更新（exe 被占用会导致半更新）");
			}
			// 血缘（2026-11-29 prism 事故）：与 update/check 同口径——按目录反查变体的 Repo/TagPrefix
			Models.LlamaVariant? dirVar2 = default;
			string updateRepo2 = "ggml-org/llama.cpp";
			string expectedPrefix2 = "";
			AgentUi<int>(delegate
			{
				dirVar2 = _llamaVariants.FirstOrDefault(v => Toolchain.NormalizeDir(v.Dir) == dir);
				if (dirVar2 != null)
				{
					updateRepo2 = string.IsNullOrWhiteSpace(dirVar2.Repo) ? updateRepo2 : dirVar2.Repo;
					expectedPrefix2 = ExpectedPrefixFor(dirVar2, updateRepo2);
				}
				return 0;
			}, 5000);
			// 层4½ 同 update/check：登记矛盾（fork 名 + 官方仓库）直接拒绝，不启动下载任务
			if (dirVar2 != null)
			{
				string? fam2 = LlamaLineage.ForkFamilyPrefixFromName(dirVar2.Name);
				if (fam2 != null && LlamaLineage.IsOfficialRepo(updateRepo2))
				{
					return AgentErr("变体「" + dirVar2.Name + "」名字带 fork 家族前缀 " + fam2.TrimEnd('-') + " 而登记仓库为官方——登记矛盾，已阻止。请在界面「管理引擎版本」移除后重登记选对来源仓库");
				}
			}
			// 共用目录闸（2026-12-06 回移 Linux main.py:1683-1685）：与界面链同口径
			// fail-closed（对齐 AgentDshUpGuard 口径，2026-12-06 OCR 审查 Medium）：AgentUi 超时/异常返回 default
			// （引用类型即 null），这里用 null 表示「问不到共用情况」→ 拒绝，不把「没问到」当成「没共用」放行写更新。
			// 成功路径返回实际表（空表=确认没共用，非 null），只有 null 才拒。
			List<string>? sharedAgent = AgentUi<List<string>>(delegate
			{
				return UpdateService.VariantsSharingDir(_llamaVariants, dirVar2, dir);
			}, 5000);
			if (sharedAgent == null)
			{
				return AgentErr("无法确认该目录是否被其它变体共用（UI 线程超时/异常）——已按安全口径拒绝，请稍后在界面重试或直接在「🗂 管理引擎版本」操作");
			}
			if (sharedAgent.Count > 0)
			{
				return AgentErr("变体「" + (dirVar2?.Name ?? "?") + "」的目录同时被 " + string.Join("、", sharedAgent)
					+ " 登记: " + dir + " —— 更新它会一并改掉这些变体的程序，请先移除多余的登记（保留一个）再更新");
			}
			return AgentRunJob("update/do llama", delegate (Action<string> jl)
			{
				// 后端与检查同源：目录里已装的后端探得到就按它取包并禁止跨后端回退
				string detectedDo = UpdateService.DetectedUpdateBackend(dir);
				bool strictDo = detectedDo.Length > 0;
				string backendDo = strictDo ? detectedDo : backend;
				bool missDo = false;
				UpdateService.LlamaReleaseInfo? latest = UpdateService.FetchLatestLlamaRelease(updateRepo2, backendDo, null, expectedPrefix2, strictDo, out missDo);
				if (latest == null)
				{
					return AgentErr(missDo ? UpdateService.StrictBackendMissMessage(updateRepo2, backendDo, dir) : "上游版本探测失败，未做任何改动");
				}
				(bool ok, string m) = UpdateService.ApplyLlamaUpdateAsync(dir, latest, null, dirVar2?.TagPrefix).GetAwaiter().GetResult();
				UpdateService.CleanupLauncherTemp();
				if (ok && dirVar2 != null)
				{
					Dispatcher.BeginInvoke((Action)delegate
					{
						SetVariantBuild(dirVar2.Name, latest.Build);
						BackfillVariantLineage(dirVar2.Name, dir, latest.ForkPrefix);
						// 与界面链同一处口径：更新成功后回写目录里实际装上的后端（Linux main.py:1714-1715）
						string installedBackend2 = UpdateService.DetectedUpdateBackend(dir);
						if (installedBackend2.Length > 0)
						{
							dirVar2.EngineBackend = installedBackend2;
						}
						_profiles[_currentProfile] = BuildConfig();
						SaveConfigFile();
						RefreshLlamaVariantCombo();
					});
				}
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = ok,
					["msg"] = m,
					["latest"] = latest.Build
				}, AgentApi.JsonOpts);
			});
		}
		if (dshRunning)
		{
			return AgentErr("DSH 正在运行: 先 POST /api/dsh/stop 再更新（工作区被占用会导致拉取失败）");
		}
		return AgentRunJob("update/do dsh", delegate (Action<string> jl)
		{
			(bool ok, string m) = UpdateService.PullDsh(dir, jl);
			UpdateService.CleanupLauncherTemp();
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = ok,
				["msg"] = m
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/dsh/compat {"dir"?} → {"job":id}；结果 JSON 里是审计结论摘要。</summary>
	private string AgentCompatOp(string body)
	{
		string dirArg = AgentBodyStr(body, "dir") ?? "";
		string dshDir = "";
		string profile = _currentProfile ?? "";
		AgentUi<int>(delegate
		{
			dshDir = EffectiveDshDir();
			return 0;
		}, 5000);
		string dir = (!string.IsNullOrWhiteSpace(dirArg)) ? Toolchain.NormalizeDir(dirArg) : dshDir;
		if (string.IsNullOrWhiteSpace(dir))
		{
			return AgentErr("未确定 DSH 目录: 传 {\"dir\":\"...\"} 或先在界面上填好");
		}
		return AgentRunJob("dsh/compat", delegate (Action<string> jl)
		{
			var r = DshCompatService.Audit(dir, profile, jl, true);
			List<Dictionary<string, object>> items = new List<Dictionary<string, object>>();
			foreach (DshCompatItem it in r.Items)
			{
				if (items.Count >= 120)
				{
					break;
				}
				items.Add(new Dictionary<string, object>
				{
					["category"] = it.Category,
					["level"] = it.Level.ToString(),
					["title"] = it.Title,
					["detail"] = it.Detail,
					["repairable"] = it.Repairable,
					["repair"] = it.Repair
				});
			}
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["dir"] = dir,
				["profile"] = profile,
				["dsh_version"] = r.DshVersion,
				["errors"] = r.ErrorCount,
				["warnings"] = r.WarningCount,
				["repairable"] = r.RepairableCount,
				["items"] = items
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/dsh/compat/repair {"dir"?} → {"job":id}。审计→修复→复检各步独立兜底。</summary>
	private string AgentCompatRepairOp(string body)
	{
		string dirArg = AgentBodyStr(body, "dir") ?? "";
		string dshDir = "";
		string profile = _currentProfile ?? "";
		AgentUi<int>(delegate
		{
			dshDir = EffectiveDshDir();
			return 0;
		}, 5000);
		string dir = (!string.IsNullOrWhiteSpace(dirArg)) ? Toolchain.NormalizeDir(dirArg) : dshDir;
		if (string.IsNullOrWhiteSpace(dir))
		{
			return AgentErr("未确定 DSH 目录: 传 {\"dir\":\"...\"} 或先在界面上填好");
		}
		return AgentRunJob("dsh/compat/repair", delegate (Action<string> jl)
		{
			// 与手动链路同一守卫：DSH 运行中绝不写修复（桌面壳方式的 host 几乎常驻，改 node_modules/
			// cordis.patch.yml 会打断运行中的 host）；同时查手动修复的进行中标记防两路交错。
			// 并发窗口由 DshCompatService.Repair 的服务级闸门兜底。
			bool dshUp = AgentDshUpGuard(delegate
			{
				return IsDshRunning() || _dshCompatRunning;
			});
			if (dshUp)
			{
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = false,
					["error"] = "dsh_running",
					["msg"] = "DSH 正在运行（或另一个兼容修复在进行），拒绝写入修复。请先停止 DSH / 等当前修复完成。"
				}, AgentApi.JsonOpts);
			}
			DshCompatReport report = DshCompatService.Audit(dir, profile, jl, false);
			DshCompatRepairResult res = DshCompatService.Repair(dir, profile, report, jl);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["dir"] = dir,
				["profile"] = profile,
				["messages"] = res.Messages,
				["remaining_errors"] = res.RemainingErrors,
				["remaining_repairable"] = res.RemainingRepairable
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/dsh/backup {"dir"?,"profile"?,"out"?} → {"job":id}。插件环境（node_modules
	/// 本体+配置层）备份为 zip；只读，允许 DSH 运行中执行。</summary>
	private string AgentDshBackupOp(string body)
	{
		string dirArg = AgentBodyStr(body, "dir") ?? "";
		string outArg = AgentBodyStr(body, "out") ?? "";
		string profileArg = AgentBodyStr(body, "profile") ?? "";
		string dshDir = "";
		AgentUi<int>(delegate
		{
			dshDir = EffectiveDshDir();
			return 0;
		}, 5000);
		string dir = (!string.IsNullOrWhiteSpace(dirArg)) ? Toolchain.NormalizeDir(dirArg) : dshDir;
		if (string.IsNullOrWhiteSpace(dir))
		{
			return AgentErr("未确定 DSH 目录: 传 {\"dir\":\"...\"} 或先在界面上填好");
		}
		string profile = string.IsNullOrWhiteSpace(profileArg) ? DshCompatService.DefaultProfile : profileArg.Trim();
		string outPath = (!string.IsNullOrWhiteSpace(outArg))
			? outArg.Trim()
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal),
				"DSH-plugin-backup-" + profile + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip");
		return AgentRunJob("dsh/backup", delegate (Action<string> jl)
		{
			string msg = Services.DshBackupService.Backup(dir, profile, outPath, jl);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["dir"] = dir,
				["profile"] = profile,
				["zip"] = outPath,
				["msg"] = msg
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/dsh/restore {"zip","dir"?,"profile"?} → {"job":id}。从备份包恢复插件环境；
	/// 写 node_modules，DSH 运行中拒绝；与兼容修复共用服务级闸门。</summary>
	private string AgentDshRestoreOp(string body)
	{
		string zipArg = AgentBodyStr(body, "zip") ?? "";
		string dirArg = AgentBodyStr(body, "dir") ?? "";
		string profileArg = AgentBodyStr(body, "profile") ?? "";
		if (string.IsNullOrWhiteSpace(zipArg))
		{
			return AgentErr400("缺 zip 参数: 传 {\"zip\":\"备份包路径\"}");
		}
		string dshDir = "";
		AgentUi<int>(delegate
		{
			dshDir = EffectiveDshDir();
			return 0;
		}, 5000);
		string dir = (!string.IsNullOrWhiteSpace(dirArg)) ? Toolchain.NormalizeDir(dirArg) : dshDir;
		if (string.IsNullOrWhiteSpace(dir))
		{
			return AgentErr("未确定 DSH 目录: 传 {\"dir\":\"...\"} 或先在界面上填好");
		}
		string profile = string.IsNullOrWhiteSpace(profileArg) ? DshCompatService.DefaultProfile : profileArg.Trim();
		return AgentRunJob("dsh/restore", delegate (Action<string> jl)
		{
			bool dshUp = AgentDshUpGuard(delegate
			{
				return IsDshRunning() || _dshCompatRunning || _dshBackupRunning;
			});
			if (dshUp)
			{
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = false,
					["error"] = "dsh_running",
					["msg"] = "DSH 正在运行（或修复/恢复在进行），拒绝恢复插件环境。请先停止 DSH / 等当前操作完成。"
				}, AgentApi.JsonOpts);
			}
			string msg = Services.DshBackupService.Restore(dir, profile, zipArg.Trim(), jl);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["dir"] = dir,
				["profile"] = profile,
				["msg"] = msg
			}, AgentApi.JsonOpts);
		});
	}

	// ==================== Agent API 扩展: DSH 状态/重建/插件操作 + llama 变体管理 ====================

	/// <summary>GET/POST /api/dsh/status：DSH 目录/版本/HEAD/编译产物/运行态（比 status.dsh 多机器细节）。</summary>
	private string AgentDshStatus()
	{
		return AgentOp(delegate
		{
			string dir = EffectiveDshDir();
			bool dirOk = !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir);
			string head = "";
			string version = "";
			bool binBuilt = false;
			if (dirOk)
			{
				try { head = Services.DshMaintenance.GetGitHead(dir) ?? ""; } catch { }
				try { version = DshCompatService.GetDshVersion(dir) ?? ""; } catch { }
				binBuilt = File.Exists(Path.Combine(dir, "apps", "cli", "lib", "bin.js"));
			}
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["running"] = IsDshRunning(),
				["dir"] = dir,
				["dir_exists"] = dirOk,
				["version"] = version,
				["head"] = head,
				["bin_built"] = binBuilt,
				["profile"] = DshCompatService.DefaultProfile,
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/dsh/rebuild：发起 DSH 全量重建（分离进程，约几分钟）。启动型端点（§1.2 三态）：
	/// ok/started 只代表重建已排上；进度用 GET /api/logs?grep=DSH重建 跟踪，完成后 apps\cli\lib\bin.js
	/// 置位（可用 /api/dsh/status 的 bin_built 判）。node24/pnpm 缺失直接拒绝——不落入「无法重建就直接
	/// 启动 DSH」的界面兜底（agent 场景不启动服务）。需 DSH 已停止。</summary>
	private string AgentDshRebuildOp(string body)
	{
		return AgentOp(delegate
		{
			string dir = EffectiveDshDir();
			if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
			{
				return AgentErr("未确定 DSH 目录: 先在界面上填好/检索");
			}
			if (IsDshRunning())
			{
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = false, ["error"] = "dsh_running",
					["msg"] = "DSH 正在运行，拒绝重建。请先停止。"
				}, AgentApi.JsonOpts);
			}
			if (_dshRebuildTimer != null)
			{
				// 重建进行中再发起一次会覆盖 _dshRebuild* 状态(日志路径/基线/回调), 两个重建
				// 进程同时写同一 checkout——界面按钮此时也是禁用的, agent 同口径拒绝
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = false, ["error"] = "rebuild_running",
					["msg"] = "一次 DSH 重建已在进行（界面按钮同款互斥）。用 GET /api/logs?grep=DSH重建 跟踪进度。"
				}, AgentApi.JsonOpts);
			}
			if (Toolchain.ResolveNode24Exe() == null || Toolchain.ResolvePnpmExe() == null)
			{
				return AgentErr("node24 或 pnpm 不可用（GET /api/node/status 可探测），无法重建");
			}
			string head = "";
			try { head = Services.DshMaintenance.GetGitHead(dir) ?? ""; } catch { }
			Log("[Agent] 发起 DSH 全量重建（clean + build:lib + build:web）…");
			StartDshRebuild(dir, head, delegate { Log("[Agent] DSH 重建完成回调（产物校验/基线已在界面链路内处理）"); });
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["started"] = true,
				["dir"] = dir,
				["head"] = head,
				["msg"] = "重建已启动（分离进程）。跟踪: GET /api/logs?after=<游标>&grep=DSH重建；完成判据: /api/dsh/status 的 bin_built=true 且 LogArea 出现「重建完成」"
			}, AgentApi.JsonOpts);
		}, 60000);
	}

	/// <summary>GET/POST /api/llama/variants：变体清单（对齐 Linux toolchains/variants 字段口径：
	/// name/repo/dir/installed + active + backend 三件套），Windows 另给 build（展示缓存）与
	/// engine/engine_backend（2026-11-30：引擎家族 llama/arcint；installed 按变体引擎找
	/// 对应 serve exe；arcint 为 Windows 端概念）。</summary>
	private string AgentLlamaVariants()
	{
		return AgentOp(delegate
		{
			var list = _llamaVariants.Select(delegate (Models.LlamaVariant v)
			{
				return new Dictionary<string, object>
				{
					["name"] = v.Name,
					["repo"] = v.Repo,
					["dir"] = v.Dir ?? "",
					["installed"] = !string.IsNullOrWhiteSpace(v.Dir)
						&& UpdateService.FindEngineServeExe(v.Dir, v.EngineKind) != null,
					["build"] = v.Build,
					["engine"] = v.EngineKind,
					["engine_backend"] = v.EngineKind != "llama" ? v.BackendKind : null,
					["launch_template"] = v.LaunchTemplate,
					["active"] = v.Name == _activeVariant,
				};
			}).ToList();
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["variants"] = list,
				["active"] = _activeVariant,
				["backend"] = ResolveBackend(),
				["backend_choice"] = ComboBackendChoice(),
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/llama/variants/switch {"name"}：切换激活变体（= 界面下拉切换的完整流程，
	/// 含 Llama 运行中拒绝）。切换后落盘配置。</summary>
	private string AgentLlamaVariantSwitch(string body)
	{
		string? name = AgentBodyStr(body, "name");
		if (string.IsNullOrEmpty(name))
		{
			return AgentErr400("缺 {\"name\":\"变体名\"}");
		}
		return AgentOp(delegate
		{
			int i = _llamaVariants.FindIndex(v => v.Name == name);
			if (i < 0)
			{
				return AgentErr("变体不存在: " + name + "; 可用: " + string.Join(", ", _llamaVariants.Select(v => v.Name)));
			}
			if (IsLlamaRunning())
			{
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = false, ["error"] = "llama_running",
					["msg"] = "Llama 服务运行中，请先停止再切换变体。"
				}, AgentApi.JsonOpts);
			}
			ComboLlamaVariant.SelectedIndex = i; // 触发 LlamaVariant_SelectionChanged 完整切换流程
			_profiles[_currentProfile] = BuildConfig();
			SaveConfigFile();
			var v = _llamaVariants[i];
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["active"] = _activeVariant,
				["dir"] = v.Dir ?? "",
				["msg"] = "已切换到变体: " + name
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/llama/variants/remove {"name"}：从列表移除变体（不删除目录文件；至少保留一个；
	/// 移除激活项时回落到第一个变体）。无确认弹窗（agent 语义），落盘配置。</summary>
	private string AgentLlamaVariantRemove(string body)
	{
		string? name = AgentBodyStr(body, "name");
		if (string.IsNullOrEmpty(name))
		{
			return AgentErr400("缺 {\"name\":\"变体名\"}");
		}
		return AgentOp(delegate
		{
			var v = _llamaVariants.FirstOrDefault(x => x.Name == name);
			if (v == null)
			{
				return AgentErr("变体不存在: " + name);
			}
			if (_llamaVariants.Count <= 1)
			{
				return AgentErr("至少要保留一个变体，无法移除");
			}
			if (IsLlamaRunning())
			{
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = false, ["error"] = "llama_running",
					["msg"] = "Llama 服务运行中，请先停止再移除变体。"
				}, AgentApi.JsonOpts);
			}
			_llamaVariants.Remove(v);
			LlamaScanHitsRemoveByDir(v.Dir ?? "");
			if (_activeVariant == name)
			{
				_activeVariant = _llamaVariants[0].Name;
				InputLlamaDir.Text = _llamaVariants[0].Dir ?? "";
			}
			RefreshLlamaVariantCombo();
			_profiles[_currentProfile] = BuildConfig();
			SaveConfigFile();
			Log("[Agent] 已移除变体: " + name + "（目录文件未删除）");
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["active"] = _activeVariant,
				["msg"] = "已移除变体: " + name + "（目录文件未删除）"
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/llama/variants/add_installed {"name","dir","repo"?,"engine"?,"engine_backend"?,
	/// "launch_template"?}：把磁盘上已有的引擎目录登记为变体。engine ∈ llama|arcint（新变体缺省
	/// llama，同管理窗「添加已安装」NormalizeEngineChoice），目录校验按引擎找
	/// 对应 serve exe（llama-server / arcint 族）；同名同目录=就地更新 repo/dir，
	/// engine/engine_backend/launch_template 均显式传才动、缺省保留原登记（重登记不会把 arcint 降级 llama）；
	/// Llama 运行中拒绝。落盘配置。</summary>
	private string AgentLlamaVariantAddInstalled(string body)
	{
		string? name = AgentBodyStr(body, "name");
		string? dirArg = AgentBodyStr(body, "dir");
		string? repoArg = AgentBodyStr(body, "repo");
		string? engineArg = AgentBodyStr(body, "engine");
		string? engineBackendArg = AgentBodyStr(body, "engine_backend");
		string? tmplArg = AgentBodyStr(body, "launch_template");
		if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(dirArg))
		{
			return AgentErr400("缺参数: {\"name\":\"变体名\",\"dir\":\"引擎目录\",\"repo\"?:\"owner/repo\",\"engine\"?:\"llama|arcint\",\"engine_backend\"?:\"nvidia|amd|intel\",\"launch_template\"?:\"wsl -d Ubuntu -- {exe} {args}\"}");
		}
		return AgentOp(delegate
		{
			string? err = UpsertVariantCore(name!, dirArg!, repoArg, engineArg, engineBackendArg, tmplArg, out string effEngine, out string? effBackend, out string effRepo);
			if (err == "llama_running")
			{
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = false, ["error"] = "llama_running",
					["msg"] = "Llama 服务运行中，请先停止再添加变体。"
				}, AgentApi.JsonOpts);
			}
			if (err != null)
			{
				return AgentErr(err);
			}
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["active"] = _activeVariant,
				["repo"] = effRepo,
				["dir"] = Toolchain.NormalizeDir(dirArg),
				["engine"] = effEngine,
				["engine_backend"] = effBackend,
				["msg"] = "已登记变体: " + name
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>变体登记落库核心（Agent add_installed 共用的落库段，避免第二份登记实现）：
	/// 同名覆盖/新建、engine/engine_backend/launch_template「显式传才动」（缺席字段沿用原登记，没有原登记才取
	/// 默认——重登记不带 engine 不会把 arcint 降级 llama，只带 engine 不会把 amd/intel 盖成 nvidia）、
	/// 目录按引擎校验、设活动、存盘、刷下拉。
	/// 返回 null=成功；"llama_running"=服务运行中拒绝（调用方映射各自措辞）；其它文本=可直接展示的错误。</summary>
	internal string? UpsertVariantCore(string name, string dirRaw, string? repoArg, string? engineArg, string? backendArg, string? tmplArg, out string effEngine, out string? effBackend, out string effRepo)
	{
		effEngine = "llama";
		effBackend = null;
		effRepo = "ggml-org/llama.cpp";
		string dir = Toolchain.NormalizeDir(dirRaw);
		var exist = _llamaVariants.FirstOrDefault(v => v.Name == name);
		if (exist != null && !string.Equals(Toolchain.NormalizeDir(exist.Dir), dir, StringComparison.OrdinalIgnoreCase))
		{
			return "名称「" + name + "」已被其它目录的变体占用，换一个名称";
		}
		(string engine, string engineBackend) = Models.LlamaVariant.NormalizeEngineChoice(
			engineArg ?? (exist != null ? exist.EngineKind : null),
			backendArg ?? (exist != null ? exist.EngineBackend : null));
		if (UpdateService.FindEngineServeExe(dir, engine) == null)
		{
			string exeWord = engine == "arcint" ? "arcint 族（arcint-serve/arcint-server/arcint）" : "llama-server.exe";
			return "目录下没有 " + exeWord + "（按引擎 " + engine + " 查，也找过 bin、build\\bin\\Release 等常见子目录）: " + dir;
		}
		if (IsLlamaRunning())
		{
			return "llama_running";
		}
		string repo = "ggml-org/llama.cpp";
		if (!string.IsNullOrWhiteSpace(repoArg) && !string.Equals(repoArg.Trim(), repo, StringComparison.OrdinalIgnoreCase))
		{
			var parsed = ParseRepoInput(repoArg.Trim());
			if (parsed == null)
			{
				return "仓库无法识别: 填 GitHub 仓库链接或 owner/repo";
			}
			repo = parsed.Value.repo;
		}
		string? tmpl = tmplArg == null ? null : (tmplArg.Trim().Length > 0 ? tmplArg.Trim() : null);
		if (exist != null)
		{
			exist.Repo = repo;
			exist.Dir = dir;
			if (engineArg != null || backendArg != null)
			{
				exist.Engine = engine;
				exist.EngineBackend = engine != "llama" ? engineBackend : null;
			}
			if (tmplArg != null)
			{
				exist.LaunchTemplate = tmpl; // 显式传了才动（空串=清掉模板）
			}
		}
		else
		{
			_llamaVariants.Add(new Models.LlamaVariant
			{
				Name = name,
				Repo = repo,
				Dir = dir,
				Engine = engine,
				EngineBackend = engine != "llama" ? engineBackend : null,
				LaunchTemplate = tmpl,
			});
			LlamaScanHitsAdd(name, dir, repo, null, false, engine);
		}
		// 回显与写后真实状态同源：两字段都缺席时落库的是原登记值，响应/日志直接读变体实际值，
		// 不能报解析默认的 nvidia（那并没有被写进去）。
		effEngine = exist != null ? exist.EngineKind : engine;
		effBackend = exist != null ? exist.EngineBackend : (engine != "llama" ? engineBackend : null);
		effRepo = repo;
		_activeVariant = name;
		RefreshLlamaVariantCombo();
		InputLlamaDir.Text = dir;
		_profiles[_currentProfile] = BuildConfig();
		SaveConfigFile();
		Log($"已登记已安装变体 {name}（引擎 {effEngine}{(effEngine != "llama" ? "/" + effBackend : "")}，仓库 {repo}）→ {dir}");
		return null;
	}

	/// <summary>POST /api/llama/variants/scan {"register"?:bool} → {"job":id}。全机扫描引擎安装
	/// （llama-server / arcint 族，hits 带 engine；build/git 探测约 1 分钟，走任务模型）；
	/// register=true 时把未登记的命中自动登记为变体（含引擎归类）
	/// （= 界面「🔍 扫描本机」+ 勾选全部新项）。</summary>
	private string AgentLlamaVariantsScan(string body)
	{
		bool register = false;
		if (!string.IsNullOrWhiteSpace(body))
		{
			try
			{
				using JsonDocument doc = JsonDocument.Parse(body);
				if (doc.RootElement.TryGetProperty("register", out JsonElement r))
				{
					if (r.ValueKind != JsonValueKind.True && r.ValueKind != JsonValueKind.False)
					{
						return AgentErr400("register 必须是真布尔（true/false）");
					}
					register = r.ValueKind == JsonValueKind.True;
				}
			}
			catch (JsonException)
			{
				return AgentErr400("请求体不是合法 JSON");
			}
		}
		var knownDirs = AgentUi<System.Collections.Generic.HashSet<string>>(delegate
		{
			return _llamaVariants
				.Where(v => !string.IsNullOrWhiteSpace(v.Dir))
				.Select(v => Toolchain.NormalizeDir(v.Dir))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
		}, 5000) ?? new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
		return AgentRunJob("llama/variants/scan", delegate (Action<string> jl)
		{
			var hits = Services.LlamaScanService.Scan(jl, knownDirs);
			int registered = 0;
			if (register)
			{
				AgentUi<int>(delegate
				{
					var taken = _llamaVariants.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
					_variantGuard = true;
					try
					{
						foreach (var h in hits.Where(h => !h.AlreadyRegistered))
						{
							string n = h.Name;
							int k = 2;
							while (taken.Contains(n))
							{
								n = $"{h.Name} ({k++})";
							}
							taken.Add(n);
							_llamaVariants.Add(new Models.LlamaVariant { Name = n, Repo = h.Repo, Dir = h.Dir, Build = h.Build, Engine = h.Engine });
							LlamaScanHitsAdd(h.Name, h.Dir, h.Repo, h.Build, h.IsGitCheckout, h.Engine);
							registered++;
						}
					}
					finally
					{
						_variantGuard = false;
					}
					RefreshLlamaVariantCombo();
					_profiles[_currentProfile] = BuildConfig();
					SaveConfigFile();
					return 0;
				}, 15000);
			}
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["found"] = hits.Count,
				["registered"] = registered,
				["hits"] = hits.Select(delegate (Services.LlamaScanService.LlamaScanHit h)
				{
					return new Dictionary<string, object>
					{
						["name"] = h.Name,
						["dir"] = h.Dir,
						["repo"] = h.Repo,
						["engine"] = h.Engine,
						["build"] = h.Build,
						["git_checkout"] = h.IsGitCheckout,
						["already_registered"] = h.AlreadyRegistered,
					};
				}).ToList(),
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/dsh/plugins/set_active {"name","active":bool}：激活/停用并锁定 bundle
	/// （写 profile package.json 的 dsh.profile.bundles，改前自动备份；DSH 重启后生效）。</summary>
	private string AgentDshPluginSetActive(string body)
	{
		string? name = AgentBodyStr(body, "name");
		bool? active = null;
		try
		{
			using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
			if (doc.RootElement.TryGetProperty("active", out JsonElement a))
			{
				if (a.ValueKind != JsonValueKind.True && a.ValueKind != JsonValueKind.False)
				{
					return AgentErr400("active 必须是真布尔（true/false）");
				}
				active = a.ValueKind == JsonValueKind.True;
			}
		}
		catch (JsonException)
		{
			return AgentErr400("请求体不是合法 JSON");
		}
		if (string.IsNullOrEmpty(name) || active == null)
		{
			return AgentErr400("缺参数: {\"name\":\"插件/bundle 名\",\"active\":true|false}");
		}
		string profile = DshCompatService.DefaultProfile;
		string msg = AgentOp(delegate { return DshCompatService.SetBundleActive(profile, name, active!.Value, m => Log(m)); }, 60000);
		// SetBundleActive 只回文本(如「profile package.json 不存在」)——与 upgrade/uninstall 同口径按措辞定 ok
		return JsonSerializer.Serialize(new Dictionary<string, object>
		{
			["ok"] = !AgentPluginMsgFailed(msg), ["msg"] = msg, ["name"] = name, ["active"] = active!.Value
		}, AgentApi.JsonOpts);
	}

	/// <summary>POST /api/dsh/plugins/exempt {"name","version"?}：写入精确版本豁免（版本缺省=当前已装版本）。</summary>
	private string AgentDshPluginExempt(string body)
	{
		string? name = AgentBodyStr(body, "name");
		string? version = AgentBodyStr(body, "version");
		if (string.IsNullOrEmpty(name))
		{
			return AgentErr400("缺 {\"name\":\"插件名\",\"version\"?:\"精确版本\"}");
		}
		return AgentOp(delegate
		{
			string dir = EffectiveDshDir();
			string dshVersion = dir.Length > 0 ? (DshCompatService.GetDshVersion(dir) ?? "") : "";
			if (string.IsNullOrEmpty(dshVersion))
			{
				return AgentErr("未取得 DSH 版本（目录未配置或 package.json 缺 version），无法写豁免");
			}
			if (string.IsNullOrWhiteSpace(version))
			{
				version = DshCompatService.Audit(dir, DshCompatService.DefaultProfile, null, false)
					.Plugins.FirstOrDefault(p => p.Name == name)?.Version ?? "";
			}
			if (string.IsNullOrWhiteSpace(version))
			{
				return AgentErr("未取得插件 " + name + " 的已装版本（未安装？），无法写豁免");
			}
			string msg = DshCompatService.ExemptPlugin(DshCompatService.DefaultProfile, name, version!, dshVersion);
			Log("[Agent] " + msg);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true, ["msg"] = msg, ["name"] = name, ["version"] = version, ["dsh_version"] = dshVersion
			}, AgentApi.JsonOpts);
		}, 60000);
	}

	/// <summary>POST /api/dsh/plugins/upgrade {"name"} → {"job":id}：升级插件到 registry 最新
	/// （pnpm add @latest，含门禁预检与 npmmirror 回退；分钟级走任务模型）。需 DSH 已停止。</summary>
	private string AgentDshPluginUpgrade(string body)
	{
		string? name = AgentBodyStr(body, "name");
		if (string.IsNullOrEmpty(name))
		{
			return AgentErr400("缺 {\"name\":\"插件名\"}");
		}
		bool dshUp = AgentDshUpGuard(delegate { return IsDshRunning() || _dshCompatRunning || _dshBackupRunning; });
		if (dshUp)
		{
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = false, ["error"] = "dsh_running",
				["msg"] = "DSH 正在运行（或修复/恢复在进行），拒绝插件升级。请先停止。"
			}, AgentApi.JsonOpts);
		}
		string profile = DshCompatService.DefaultProfile;
		return AgentRunJob("dsh/plugins/upgrade", delegate (Action<string> jl)
		{
			string msg = DshCompatService.UpgradePlugin(profile, name!, jl);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = !AgentPluginMsgFailed(msg), ["msg"] = msg, ["name"] = name
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>POST /api/dsh/plugins/uninstall {"name"} → {"job":id}：停用锁定 + pnpm remove 卸载
	/// （不删插件源目录之外的任何东西）。需 DSH 已停止。</summary>
	private string AgentDshPluginUninstall(string body)
	{
		string? name = AgentBodyStr(body, "name");
		if (string.IsNullOrEmpty(name))
		{
			return AgentErr400("缺 {\"name\":\"插件名\"}");
		}
		bool dshUp = AgentDshUpGuard(delegate { return IsDshRunning() || _dshCompatRunning || _dshBackupRunning; });
		if (dshUp)
		{
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = false, ["error"] = "dsh_running",
				["msg"] = "DSH 正在运行（或修复/恢复在进行），拒绝插件卸载。请先停止。"
			}, AgentApi.JsonOpts);
		}
		string profile = DshCompatService.DefaultProfile;
		return AgentRunJob("dsh/plugins/uninstall", delegate (Action<string> jl)
		{
			string msg = DshCompatService.UninstallPlugin(profile, name!, jl);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = !AgentPluginMsgFailed(msg), ["msg"] = msg, ["name"] = name
			}, AgentApi.JsonOpts);
		});
	}

	/// <summary>插件操作的返回消息没有结构化成败位——按已知失败措辞分类（升级/卸载内部只回文本）。
	/// 命中即 ok:false；没命中但实际失败的措辞以后补进这里。</summary>
	private static bool AgentPluginMsgFailed(string msg)
	{
		return msg.Contains("失败", StringComparison.Ordinal)
			|| msg.Contains("无法", StringComparison.Ordinal)
			|| msg.Contains("未找到", StringComparison.Ordinal)
			|| msg.Contains("未生效", StringComparison.Ordinal)
			|| msg.Contains("不存在", StringComparison.Ordinal);
	}

	/// <summary>GET/POST /api/preview：当前命令预览（UI 上那条 llama-server 命令行），不启动任何东西。</summary>
	private string AgentPreviewJson()
	{
		Dictionary<string, object>? d = AgentUi<Dictionary<string, object>>(delegate
		{
			return new Dictionary<string, object>
			{
				["ok"] = true,
				["cmd"] = _lastCmd ?? "",
				["llama_running"] = IsAlive(_llamaProc),
				["dsh_running"] = HasDsh()
			};
		}, 5000);
		return (d == null) ? AgentErr("UI 线程 5s 内未响应") : JsonSerializer.Serialize(d, AgentApi.JsonOpts);
	}

	/// <summary>GET/POST /api/node/status：node v24+/pnpm 探测结果（DSH 重建的前置条件）。</summary>
	private string AgentNodeStatusJson()
	{
		try
		{
			NodeSetup.NodeStatus st = NodeSetup.Detect(true);
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = st.MeetsRequirement,
				["node24_exe"] = st.Node24Exe ?? "",
				["node24_version"] = st.Node24Version,
				["any_node_exe"] = st.AnyNodeExe ?? "",
				["any_node_version"] = st.AnyNodeVersion,
				["pnpm_exe"] = st.PnpmExe ?? "",
				["pnpm_version"] = st.PnpmVersion
			}, AgentApi.JsonOpts);
		}
		catch (Exception ex)
		{
			LogError(ex, "Agent node/status 探测失败");
			return AgentErr("node 探测失败: " + ex.Message);
		}
	}

	private string AgentStatusJson()
	{
		Dictionary<string, object>? d = AgentUi(AgentBuildStatus, 10000);
		return d == null ? AgentErr("UI 线程 10s 内未响应(界面可能卡在弹窗)") : JsonSerializer.Serialize(d, AgentApi.JsonOpts);
	}

	private Dictionary<string, object> AgentBuildStatus()
	{
		bool llamaAlive = IsAlive(_llamaProc);
		int llamaPid = llamaAlive ? _llamaProc!.Id : (_llamaApi != null && _llamaApi.Online ? _llamaApi.ActivePort > 0 ? -_llamaApi.ActivePort : 0 : 0);
		int dshPid = _dshProc != null && IsAlive(_dshProc) ? _dshProc.Id : (_dshTracker != null && _dshTracker.Poll() == null ? _dshTracker.Pid : 0);
		ProfileConfig pc = _profiles.TryGetValue(_currentProfile, out ProfileConfig? pcv) && pcv != null ? pcv : new ProfileConfig();
		return new Dictionary<string, object>
		{
			["ok"] = true,
			["app"] = "LlamaDSH_Launcher",
			["version"] = (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?"),
			["pid"] = Environment.ProcessId,
			["uptime_s"] = Math.Round((DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds, 1),
			["ui"] = new Dictionary<string, object>
			{
				["window_visible"] = IsVisible,
				["minimized"] = WindowState == WindowState.Minimized,
				["tray_mode"] = _trayMode,
				["lightweight"] = _lightOn,
				["monitor_tab_visible"] = _monitorTabVisible,
				["exiting"] = _exiting
			},
			["llama"] = new Dictionary<string, object>
			{
				["running"] = llamaAlive || (_llamaApi != null && _llamaApi.Online),
				// Linux 侧 status 用字符串状态；两个口径并存，跨端脚本不必按平台分支
				["status"] = (llamaAlive || (_llamaApi != null && _llamaApi.Online)) ? "running" : "stopped",
				["pid"] = llamaPid,
				["api_online"] = _llamaApi != null && _llamaApi.Online,
				["api_port"] = _llamaApi?.ActivePort ?? 0,
				["cfg_port"] = GetLlamaPort(),
				["phase"] = _llamaApi?.Phase ?? "idle",
				["ctx_used"] = _llamaApi?.CtxUsed ?? -1,
				["ctx_total"] = _llamaApi?.CtxTotal ?? 0,
				["gen_tps"] = Math.Round(_llamaApi?.GenTps ?? 0.0, 2),
				["prompt_tps"] = Math.Round(_llamaApi?.PromptTps ?? 0.0, 2),
				["model"] = _llamaApi?.Model?.Name ?? "",
				["last_task"] = _llamaApi?.LastTask,
				["last_cmd"] = _lastCmd
			},
			["dsh"] = new Dictionary<string, object>
			{
				["running"] = HasDsh(),
				["status"] = HasDsh() ? "running" : "stopped",
				["pid"] = dshPid,
				["dir"] = (InputDshDir?.Text ?? "").Trim()
			},
			["vram_breaker"] = new Dictionary<string, object>
			{
				["enabled"] = ChkVramBreaker?.IsChecked == true,
				["type"] = ComboVramBreakerType?.SelectedIndex == 1 ? "gb" : "pct",
				["value"] = double.TryParse(TxtVramBreakerVal?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double thr) ? thr : 0.0,
				["triggered"] = _vramBreakerTriggered
			},
			["profile"] = new Dictionary<string, object>
			{
				["current"] = _currentProfile,
				["model_path"] = pc.ModelPath,
				["mtp_path"] = pc.MtpPath,
				["llama_dir"] = pc.LlamaDir,
				["dsh_dir"] = pc.DshDir,
				["active_variant"] = pc.ActiveLlamaVariant,
				["variants"] = pc.LlamaVariants,
				// 后端选择口径与 Linux 侧 toolchain/variants 的字段名一致: 生效值 / 自动探测值 / 方案里的显式选择(""=自动)
				["backend"] = BackendChoice.Resolve(pc.LlamaBackend, LlamaBackendPreference()),
				["backend_auto"] = LlamaBackendPreference(),
				["backend_choice"] = BackendChoice.Normalize(pc.LlamaBackend)
			},
			// Linux 侧 status 里 profile 只是一个名字字符串；两个口径并存
			["profile_name"] = _currentProfile,
			["gpus"] = _lastPerfGpus ?? new List<GpuDevInfo>(),
			["system"] = _lastPerfDict ?? new Dictionary<string, string>(),
			["sampled_at_utc"] = _perfSampledAtUtc == default ? "" : _perfSampledAtUtc.ToString("O"),
			// 同一时刻的 epoch 秒：Linux 侧 monitor/status 用的是 epoch float
			["sampled_at"] = (_perfSampledAtUtc == default) ? 0.0 : Math.Round(new DateTimeOffset(DateTime.SpecifyKind(_perfSampledAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / 1000.0, 1),
			["paths"] = new Dictionary<string, object>
			{
				["config_dir"] = _configDir,
				["log_dir"] = AppLog.LogDir,
				["state_file"] = _stateFile,
				["agent_config"] = _agentApi?.ConfigFile ?? ""
			},
			["agent_port"] = _agentApi?.Port ?? 0
		};
	}

	private string AgentMonitorJson()
	{
		Dictionary<string, object>? d = AgentUi(delegate
		{
			LlamaApiMonitor? api = _llamaApi;
			return new Dictionary<string, object>
			{
				["ok"] = true,
				["sampled_at_utc"] = _perfSampledAtUtc == default ? "" : _perfSampledAtUtc.ToString("O"),
				["age_s"] = _perfSampledAtUtc == default ? -1.0 : Math.Round((DateTime.UtcNow - _perfSampledAtUtc).TotalSeconds, 1),
				["lightweight"] = _lightOn,
				["system"] = _lastPerfDict ?? new Dictionary<string, string>(),
				["gpus"] = _lastPerfGpus ?? new List<GpuDevInfo>(),
				["llama"] = new Dictionary<string, object>
				{
					["online"] = api != null && api.Online,
					["port"] = api?.ActivePort ?? 0,
					["phase"] = api?.Phase ?? "idle",
					["ctx_used"] = api?.CtxUsed ?? -1,
					["ctx_total"] = api?.CtxTotal ?? 0,
					["gen_tps"] = api?.GenTps ?? 0.0,
					["prompt_tps"] = api?.PromptTps ?? 0.0,
					["mtp_acceptance"] = api?.MtpAcceptance,
					["boot"] = api?.Boot,
					["model"] = api?.Model,
					["slots"] = api?.SlotsSnapshot(),
					["total_events"] = api?.TotalEvents ?? 0
				},
				["hist"] = new Dictionary<string, object>
				{
					["tps"] = _hTps.Values,
					["pf"] = _hPf.Values,
					["ctx"] = _hCtx.Values,
					["mtp"] = _hMtp.Values,
					["gpu_util"] = _hGpuUtil.Values,
					["gpu_mem"] = _hGpuMem.Values,
					["temp"] = _hTemp.Values,
					["power"] = _hPower.Values,
					["cpu"] = _hCpu.Values,
					["ram"] = _hRam.Values,
					["net"] = _hNet.Values,
					["net_tx"] = _hNetTx.Values,
					// Linux 侧 monitor.hist 用的是 gpu_temp/gpu_power/net_rx；旧键保留兼容
					["gpu_temp"] = _hTemp.Values,
					["gpu_power"] = _hPower.Values,
					["net_rx"] = _hNet.Values
				},
				["hist_ticks"] = _hTps.Ticks
			};
		}, 10000);
		return d == null ? AgentErr("UI 线程 10s 内未响应") : JsonSerializer.Serialize(d, AgentApi.JsonOpts);
	}

	/// <summary>
	/// agent `logs`: 尾部若干行(after 省略)或游标增量(after=&lt;seq&gt;)。
	/// 过滤参数 level(error/warn/info, 大小写不敏感)与 grep(子串, 大小写不敏感)。
	/// boot/seq_first_available/gap 是给轮询客户端的: seq 每次进程启动都从 1 重来,
	/// 客户端手上的 after 是上一轮的大数时会永久返回空且不报错, 必须能发现"重启了"。
	/// </summary>
	private string AgentLogsTail(string input)
	{
		int n = 200;
		long after = -1L;
		string level = "";
		string grep = "";
		string q = input ?? "";
		if (q.TrimStart().StartsWith("{", StringComparison.Ordinal))
		{
			// POST 请求体是 JSON(Linux 侧 logs 的主用法): 正则找 "after=" 在 {"after":0} 里
			// 永远取不到值, 会静默退回"尾部 200 行"并把游标语义丢掉。
			try
			{
				using JsonDocument doc = JsonDocument.Parse(q);
				JsonElement root = doc.RootElement;
				if (root.TryGetProperty("n", out JsonElement ne))
				{
					if (ne.ValueKind == JsonValueKind.Number && ne.TryGetInt32(out int nn) && nn >= 1 && nn <= 2000)
					{
						n = nn;
					}
					else if (ne.ValueKind == JsonValueKind.String && int.TryParse(ne.GetString(), out int nstr) && nstr >= 1 && nstr <= 2000)
					{
						n = nstr;
					}
				}
				if (root.TryGetProperty("after", out JsonElement ae))
				{
					if (ae.ValueKind == JsonValueKind.Number && ae.TryGetInt64(out long aa))
					{
						after = aa;
					}
					else if (ae.ValueKind == JsonValueKind.String && long.TryParse(ae.GetString(), out long aestr))
					{
						after = aestr;
					}
				}
				if (root.TryGetProperty("level", out JsonElement le) && le.ValueKind == JsonValueKind.String)
				{
					level = le.GetString() ?? "";
				}
				if (root.TryGetProperty("grep", out JsonElement ge) && ge.ValueKind == JsonValueKind.String)
				{
					grep = ge.GetString() ?? "";
				}
			}
			catch (Exception ex)
			{
				return AgentErr("logs 请求体不是合法 JSON: " + ex.Message);
			}
		}
		else
		{
			Match m = Regex.Match(q, "n=(\\d+)");
			if (m.Success && int.TryParse(m.Groups[1].Value, out int mn) && mn >= 1 && mn <= 2000)
			{
				n = mn;
			}
			// after=<seq> 是 Linux 侧 logs 的游标语义: 只回比 seq 更新的行
			Match m2 = Regex.Match(q, "after=(\\d+)");
			if (m2.Success && long.TryParse(m2.Groups[1].Value, out long af))
			{
				after = af;
			}
			Match m3 = Regex.Match(q, "level=([A-Za-z]+)");
			if (m3.Success)
			{
				level = m3.Groups[1].Value;
			}
			Match m4 = Regex.Match(q, "grep=([^&]+)");
			if (m4.Success)
			{
				grep = Uri.UnescapeDataString(m4.Groups[1].Value);
			}
		}
		List<(long seq, DateTimeOffset ts, string level, string text)> snap = new List<(long, DateTimeOffset, string, string)>();
		long seqLast;
		lock (_runLogLock)
		{
			foreach ((long seq, DateTimeOffset ts, string lvl, string text) in _runRing)
			{
				snap.Add((seq, ts, lvl, text));
			}
			seqLast = _runLogSeq;
		}
		string wantLevel = (level ?? "").Trim().ToUpperInvariant();
		if (wantLevel == "WARNING")
		{
			wantLevel = "WARN";
		}
		List<(long seq, DateTimeOffset ts, string level, string text)> kept = new List<(long, DateTimeOffset, string, string)>();
		foreach ((long seq, DateTimeOffset ts, string lvl, string text) in snap)
		{
			if (wantLevel.Length > 0 && wantLevel != "ALL" && lvl.ToUpperInvariant() != wantLevel)
			{
				continue;
			}
			if (grep.Length > 0 && text.IndexOf(grep, StringComparison.OrdinalIgnoreCase) < 0)
			{
				continue;
			}
			kept.Add((seq, ts, lvl, text));
		}
		long firstAvail = (snap.Count > 0) ? snap[0].seq : (seqLast + 1);
		Dictionary<string, object> common = new Dictionary<string, object>
		{
			["ok"] = true,
			["boot"] = AppLog.BootId,
			["ring"] = RunLogMaxLines,
			["seq_first_available"] = firstAvail
		};
		if (after >= 0)
		{
			List<Dictionary<string, object>> picked = new List<Dictionary<string, object>>();
			foreach ((long seq, DateTimeOffset ts, string lvl, string text) in kept)
			{
				if (seq <= after)
				{
					continue;
				}
				picked.Add(new Dictionary<string, object>
				{
					["seq"] = seq,
					["ts"] = ts.ToString("yyyy-MM-dd HH:mm:ss"),
					["level"] = lvl,
					["text"] = text
				});
			}
			if (picked.Count > n)
			{
				picked = picked.GetRange(picked.Count - n, n);
			}
			// 游标落在已有缓冲之前 = 中间的行已被挤出(或进程重启过), 如实说出去
			common["count"] = picked.Count;
			common["after"] = ((picked.Count > 0) ? (long)picked[picked.Count - 1]["seq"] : after);
			common["gap"] = (after < firstAvail - 1) || (after > seqLast);
			common["lines"] = picked;
			return JsonSerializer.Serialize(common, AgentApi.JsonOpts);
		}
		List<string> tail = new List<string>();
		for (int i = Math.Max(0, kept.Count - n); i < kept.Count; i++)
		{
			tail.Add(kept[i].text);
		}
		common["count"] = tail.Count;
		common["lines"] = tail;
		common["seq_first"] = (kept.Count > 0) ? kept[0].seq : firstAvail;
		common["seq_last"] = seqLast;
		return JsonSerializer.Serialize(common, AgentApi.JsonOpts);
	}

	private string AgentProfilesJson()
	{
		Dictionary<string, object>? d = AgentUi(delegate
		{
			return new Dictionary<string, object>
			{
				["ok"] = true,
				["current"] = _currentProfile,
				["names"] = new List<string>(_profiles.Keys),
				["configs"] = _profiles
			};
		}, 10000);
		return d == null ? AgentErr("UI 线程 10s 内未响应") : JsonSerializer.Serialize(d, AgentApi.JsonOpts);
	}

	private string AgentBreakerGet()
	{
		Dictionary<string, object>? d = AgentUi(delegate
		{
			return new Dictionary<string, object>
			{
				["ok"] = true,
				["enabled"] = ChkVramBreaker?.IsChecked == true,
				["type"] = ComboVramBreakerType?.SelectedIndex == 1 ? "gb" : "pct",
				["value"] = double.TryParse(TxtVramBreakerVal?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double thr) ? thr : 0.0,
				["triggered"] = _vramBreakerTriggered
			};
		}, 10000);
		return d == null ? AgentErr("UI 线程 10s 内未响应") : JsonSerializer.Serialize(d, AgentApi.JsonOpts);
	}

	private string AgentBreakerSet(string body)
	{
		bool? enabled = null;
		string? type = null;
		double? value = null;
		try
		{
			using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
			if (doc.RootElement.TryGetProperty("enabled", out JsonElement e) && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False))
			{
				enabled = e.GetBoolean();
			}
			if (doc.RootElement.TryGetProperty("type", out JsonElement t) && t.ValueKind == JsonValueKind.String)
			{
				type = t.GetString();
			}
			if (doc.RootElement.TryGetProperty("value", out JsonElement v) && v.TryGetDouble(out double dv))
			{
				value = dv;
			}
		}
		catch (Exception ex)
		{
			return AgentErr400("请求体必须是合法 JSON 对象(契约 §1): " + ex.Message);
		}
		if (enabled == null && type == null && value == null)
		{
			return AgentErr("至少给一个字段: {\"enabled\":true|false,\"type\":\"pct|gb\",\"value\":90.0}");
		}
		return AgentOp(delegate
		{
			if (type != null)
			{
				if (type.ToLowerInvariant() is not ("pct" or "percent" or "gb"))
				{
					return AgentErr("type 仅支持 pct|gb");
				}
				ComboVramBreakerType.SelectedIndex = type.ToLowerInvariant() == "gb" ? 1 : 0;
			}
			if (value.HasValue)
			{
				if (value.Value <= 0.0)
				{
					return AgentErr("阈值需为正数");
				}
				TxtVramBreakerVal.Text = value.Value.ToString(CultureInfo.InvariantCulture);
			}
			if (enabled.HasValue)
			{
				ChkVramBreaker.IsChecked = enabled.Value;
			}
			SyncBreakerProbeCache();
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["enabled"] = ChkVramBreaker?.IsChecked == true,
				["type"] = ComboVramBreakerType?.SelectedIndex == 1 ? "gb" : "pct",
				["value"] = double.TryParse(TxtVramBreakerVal?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double thr) ? thr : 0.0,
				["note"] = "已即时生效(熔断判定用新值); 要长期保存请再调 config/save"
			}, AgentApi.JsonOpts);
		});
	}

	private string AgentLlamaRaw(string query)
	{
		Match m = Regex.Match(query ?? "", "path=(\\w+)");
		string sub = m.Success ? m.Groups[1].Value.ToLowerInvariant() : "slots";
		if (sub is not ("slots" or "props" or "health"))
		{
			return AgentErr("path 仅支持 slots|props|health");
		}
		int port = _llamaApi?.ActivePort ?? 0;
		if (port <= 0)
		{
			return AgentErr("llama API 当前不在线(无活动端口)");
		}
		try
		{
			using System.Net.Http.HttpClient hc = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
			string raw = hc.GetStringAsync("http://127.0.0.1:" + port + "/" + sub).GetAwaiter().GetResult();
			object data;
			try
			{
				using JsonDocument pd = JsonDocument.Parse(raw);
				data = pd.RootElement.Clone();
			}
			catch
			{
				data = raw;
			}
			return JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = true, ["port"] = port, ["path"] = "/" + sub, ["data"] = data }, AgentApi.JsonOpts);
		}
		catch (Exception ex)
		{
			return AgentErr("llama /" + sub + " 不可达: " + ex.Message);
		}
	}

	private string AgentLlamaStart(string body)
	{
		return AgentOp(delegate
		{
			// 与 Linux 侧一致: 请求体里带 profile 就先把方案切过去再启动
			string? sw = AgentApplyProfileArg(body);
			if (sw != null)
			{
				return sw;
			}
			if (IsAlive(_llamaProc))
			{
				return AgentErr("Llama 已在运行");
			}
			int prePort;
			try { prePort = GetLlamaPort(); } catch { prePort = 1234; }
			if (ProcessHelper.FindProcessByPort(prePort).HasValue)
			{
				return AgentErr("端口 " + prePort + " 已被占用(遗留 llama-server?), 先处理再启动");
			}
			string? preModel = ResolveModelPath(throwOnError: false);
			if (!string.IsNullOrEmpty(preModel) && !File.Exists(preModel) && !Directory.Exists(preModel)
				&& !preModel.StartsWith("http", StringComparison.OrdinalIgnoreCase))
			{
				return AgentErr("模型路径不存在: " + preModel);
			}
			// 确认语义(契约 §1.2, 与 Linux api_llama_start 同口径): confirm 决定四类启动前确认
			// (safetensors/violations/vram/qwen35)是自动放行还是回 need_confirm —— agent 场景不弹窗。
			(bool confirmDone, string stOuttype) = AgentConfirm.Parse(body);
			_agentSafetensorsOuttype = stOuttype;
			_agentConfirmMode = confirmDone ? "auto" : "ask";
			_agentNeedConfirm = null;
			string outcome;
			try
			{
				StartLlama();
				// §1.2 启动四态: started / converting / need_confirm / start_failed
				outcome = AgentStartOutcome(_llamaStartOutcome, "用 cli status/monitor 跟踪 phase 与端口; 失败原因见 cli logs", _agentNeedConfirm);
			}
			finally
			{
				// 本次调用结束就复位成"弹窗交互"模式；但转换已排上时不能复位——转换完成后的
				// 回调会重入 StartLlama，那时仍需按 agent 模式走（auto 放行确认项，绝不弹窗）。
				if (_llamaStartOutcome != "converting")
				{
					_agentConfirmMode = "";
					_agentNeedConfirm = null;
				}
			}
			return outcome;
		}, 60000);
	}

	// agent 停止调用的"权威收尾回执": FinishStop*Async 在 UI 线程上确认最终下场后,
	// 用它唤醒等待中的 HTTP worker 线程; 手动点停止按钮时它们为 null(无人等待)。
	// 队列而不是单槽: 两个停止请求并发时单槽会被后者覆盖, 前一个 caller 只能等满超时得到
	// 假的 stop_failed(其实已被后一次停掉)。
	private readonly System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<bool>> _llamaStopSettled = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<bool>>();
	private readonly System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<bool>> _dshStopSettled = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<bool>>();

	// agent 启动调用的下场回执(§1.2): StartLlama/StartDsh 各有十几条提前 return 的失败路径,
	// 与其把签名改成 bool 再逐条改返回值, 不如"进入即置 start_failed, 真正拉起的那一刻置 started"
	// —— 悲观默认不会把"没拉起"说成"拉起了"。手动点按钮时没人读它, 无副作用。
	// 失败的具体原因仍只进 run.log(agent 侧用 cli logs / logs 端点查)。
	private string _llamaStartOutcome = "";
	private string _dshStartOutcome = "";

	// agent 启动路径的弹窗策略（契约 §1.2 第四态 need_confirm）：
	//   ""     = 人点的按钮，正常弹确认框；
	//   "ask"  = agent 未带 confirm —— 绝不弹窗，确认项写进 _llamaStartOutcome=need_confirm + 明细后返回；
	//   "auto" = agent 已 confirm:{done/skip_checks:true} —— 每项确认记一条日志后放行。
	// agent 路径绝不能弹窗：AgentOp 把 StartLlama 投到 UI 线程再同步等 60 秒，MessageBox 挂在
	// UI 线程上没人点 → HTTP 调用方只拿到假的超时失败（显存预算框正是这条）。
	// 转换链稍后回调重入 StartLlama 时模式必须还生效，所以只在"非 converting"下场时复位。
	private string _agentConfirmMode = "";
	private string _agentSafetensorsOuttype = AgentConfirm.DefaultOuttype;
	private Dictionary<string, string>? _agentNeedConfirm;

	/// <summary>agent 路径把"需要用户确认"的项登记为 need_confirm（kind+detail 随响应回给调用方）。</summary>
	private void AgentSetNeedConfirm(string kind, string detail)
	{
		_llamaStartOutcome = "need_confirm";
		_agentNeedConfirm = new Dictionary<string, string> { ["kind"] = kind, ["detail"] = detail };
	}

	/// <summary>唤醒所有在等这次停止下场的 agent 调用(并发停止时队列里可能有多个)。</summary>
	private static void SettleStopWaiters(System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<bool>> q, bool stopped)
	{
		while (q.TryDequeue(out TaskCompletionSource<bool>? tcs))
		{
			try { tcs.TrySetResult(stopped); } catch { }
		}
	}

	private string AgentLlamaStop(string body)
	{
		// 停止是异步杀树: 真实下场由 FinishStopLlamaAsync 在 UI 线程上确认。用 TCS 把它透给
		// 本(HTTP worker)线程, 从而三态回报 stopped/stop_failed —— 绝不在 UI 线程等待, 否则
		// 会与驱动收尾的 UI 线程互锁(审计 P1: Windows 以前无论真假一律回"已停止")。
		TaskCompletionSource<bool>? tcs = null;
		string? early = AgentOp(delegate
		{
			bool was = IsAlive(_llamaProc) || (_llamaApi != null && _llamaApi.Online);
			if (!was)
			{
				// 停止是幂等操作(Linux 侧一致): 已经停了就报成功, 别让脚本把"重复停止"当失败
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = true,
					["was_running"] = false,
					["status"] = "stopped",
					["msg"] = "本来就未在运行"
				}, AgentApi.JsonOpts);
			}
			tcs = new TaskCompletionSource<bool>();
			_llamaStopSettled.Enqueue(tcs);
			StopLlama();
			return ""; // 空串 = 让 AgentOp 放行, 真实状态在本线程等 TCS
		}, 60000);
		if (!string.IsNullOrEmpty(early))
		{
			return early!;
		}
		if (tcs == null)
		{
			return AgentErr("停止未启动(内部状态异常)");
		}
		bool stopped = false;
		try
		{
			stopped = tcs.Task.Wait(25000) && tcs.Task.Result;
		}
		catch (AggregateException)
		{
			stopped = false;
		}
		return JsonSerializer.Serialize(new Dictionary<string, object>
		{
			["ok"] = true,
			["was_running"] = true,
			["status"] = stopped ? "stopped" : "stop_failed",
			["msg"] = stopped ? "已停止" : "停止命令已发出, 但进程未在时限内确认退出(可再次停止或手动结束)"
		}, AgentApi.JsonOpts);
	}

	private string AgentDshStart(string body)
	{
		return AgentOp(delegate
		{
			string? sw = AgentApplyProfileArg(body);
			if (sw != null)
			{
				return sw;
			}
			if (HasDsh())
			{
				return AgentErr("DSH 已在运行");
			}
			// 与 UI 路径同路由: 旧实现直调 StartDsh() 恒起 3080 host——壳方式该走壳启动(壳自带
			// 3090 host), Web 方式先请壳退场, 否则双 host 顶班循环
			if (ShellFront)
			{
				_dshStartOutcome = "start_failed";  // 悲观默认(契约 §1.2)
				StartDshShell();
				_dshStartOutcome = ShellUp() ? "started" : "start_failed";
				return AgentStartOutcome(_dshStartOutcome, "用 cli status 跟踪 pid");
			}
			if (ShellUp())
			{
				Log("[桌面壳] agent 启动前先停止桌面壳（连带其 3090 host）");
				_dshShellStopping = true;
				_ = StopDshShell();
				_ = FinishStopShellAsync(true, webPart: true, EffectiveDshDir());
			}
			StartDsh();
			// §1.2 启动三态: "下发了启动"不等于"拉起来了"。提权被拒/UAC 取消/目录没找到
			// 以前一律回 ok:true，agent 侧完全看不出差别(而用户级安装下提权会真弹确认框)。
			return AgentStartOutcome(_dshStartOutcome, "用 cli status 跟踪 pid");
		}, 60000);
	}

	private string AgentDshStop(string body)
	{
		// 同 AgentLlamaStop: DSH 停止也是异步(杀树 + UIPI 回退), 由 FinishStopDshAsync 确认下场。
		// 用 TCS 把 stopped/stop_failed 透给 HTTP worker 线程, 不在 UI 线程等待。
		TaskCompletionSource<bool>? tcs = null;
		string? early = AgentOp(delegate
		{
			// 桌面壳方式下"DSH 在运行"= 壳活着（含 3090 host）——与托盘/退出确认的口径一致
			bool was = HasDsh() || ShellUp();
			if (!was)
			{
				return JsonSerializer.Serialize(new Dictionary<string, object>
				{
					["ok"] = true,
					["was_running"] = false,
					["status"] = "stopped",
					["msg"] = "本来就未在运行"
				}, AgentApi.JsonOpts);
			}
			tcs = new TaskCompletionSource<bool>();
			_dshStopSettled.Enqueue(tcs);
			StopDsh();
			return ""; // 空串 = 让 AgentOp 放行, 真实状态在本线程等 TCS
		}, 60000);
		if (!string.IsNullOrEmpty(early))
		{
			return early!;
		}
		if (tcs == null)
		{
			return AgentErr("停止未启动(内部状态异常)");
		}
		bool stopped = false;
		try
		{
			stopped = tcs.Task.Wait(35000) && tcs.Task.Result;
		}
		catch (AggregateException)
		{
			stopped = false;
		}
		return JsonSerializer.Serialize(new Dictionary<string, object>
		{
			["ok"] = true,
			["was_running"] = true,
			["status"] = stopped ? "stopped" : "stop_failed",
			["msg"] = stopped ? "已停止" : "停止命令已发出, 但进程未在时限内确认退出(可再次停止或手动结束)"
		}, AgentApi.JsonOpts);
	}

	private string AgentLightweight(string body)
	{
		bool? on = null;
		bool toggle = false;
		try
		{
			using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
			if (doc.RootElement.TryGetProperty("on", out JsonElement v))
			{
				if (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
				{
					on = v.GetBoolean();
				}
				else if (v.ValueKind != JsonValueKind.Null)
				{
					// 非布尔的 on: 类型错误 → 400，与 Linux 侧 _body_shape_error 同口径(契约 §1)
					return AgentErr400("on 必须是布尔(当前是 " + v.ValueKind + ")");
				}
			}
			if (doc.RootElement.TryGetProperty("toggle", out JsonElement t))
			{
				if (t.ValueKind == JsonValueKind.True)
				{
					toggle = true;
				}
				else if (t.ValueKind != JsonValueKind.False && t.ValueKind != JsonValueKind.Null)
				{
					return AgentErr400("toggle 必须是布尔(当前是 " + t.ValueKind + ")");
				}
			}
		}
		catch (Exception ex)
		{
			return AgentErr400("请求体必须是合法 JSON 对象(契约 §1): " + ex.Message);
		}
		return AgentOp(delegate
		{
			// 两端统一语义(契约 §3.4): on(true/false)=显式设定; toggle(true)=翻转; 都不带→明确报错。
			// 旧版"不带字段即翻转"与 Linux"不带即关"相反, 现统一为报错, 避免跨端脚本踩坑。
			if (on.HasValue)
			{
				_lightOn = on.Value;
			}
			else if (toggle)
			{
				_lightOn = !_lightOn;
			}
			else
			{
				return AgentErr("需要 on(true/false) 或 toggle(true) 之一(见 API-CONTRACT §3.4)");
			}
			SyncTrayLightItem();
			_perfPulse = true;
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["lightweight"] = _lightOn,
				// 两端都回 on 与 lightweight 两个键(§3.4 已统一：都不带参数一律报错，不再"即翻转/即关")，
				// 跨端脚本读同一个字段名即可
				["on"] = _lightOn,
				["tray_mode"] = _trayMode,
				["llama_status"] = (IsAlive(_llamaProc) || (_llamaApi != null && _llamaApi.Online)) ? "running" : "stopped",
				["dsh_status"] = HasDsh() ? "running" : "stopped"
			}, AgentApi.JsonOpts);
		});
	}

	private string AgentWindowOp(string body)
	{
		string? action = AgentBodyStr(body, "action");
		return AgentOp(delegate
		{
			switch (action)
			{
				case "show":
					ShowFromTray();
					break;
				case "hide":
					if (_trayIcon == null)
					{
						return AgentErr("无托盘图标, 不能隐藏到托盘");
					}
					EnterTrayLightMode();
					Hide();
					break;
				case "minimize":
					WindowState = WindowState.Minimized;
					break;
				default:
					return AgentErr("action 仅支持 show|hide|minimize");
			}
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = true,
				["window_visible"] = IsVisible,
				["minimized"] = WindowState == WindowState.Minimized,
				["tray_mode"] = _trayMode
			}, AgentApi.JsonOpts);
		});
	}

	private string AgentProfileUse(string body)
	{
		string? name = AgentBodyStr(body, "name");
		if (string.IsNullOrEmpty(name))
		{
			return AgentErr("缺 {\"name\":\"方案名\"}");
		}
		return AgentOp(delegate
		{
			if (!_profiles.ContainsKey(name))
			{
				return AgentErr("方案不存在: " + name + "; 可用: " + string.Join(", ", _profiles.Keys));
			}
			// 走 ComboBox 通道 = ProfileChanged 完整流程(先写回旧方案面板, 再应用新方案)
			ComboProfile.SelectedItem = name;
			return AgentOk("已切换到方案: " + name);
		});
	}

	private string AgentQuitOp(string body)
	{
		bool stop = true;
		try
		{
			using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
			if (doc.RootElement.TryGetProperty("stop_services", out JsonElement v))
			{
				stop = v.ValueKind == JsonValueKind.True;
			}
		}
		catch
		{
		}
		// Background 优先级: 先让本次 HTTP 响应发出去, 再在 UI 线程收尾退出
		Dispatcher.BeginInvoke((Delegate)(Action)delegate
		{
			_exiting = true;
			ExitCore(stop);
			System.Windows.Application.Current?.Shutdown();
		}, System.Windows.Threading.DispatcherPriority.Background);
		return AgentOk("正在退出(stop_services=" + (stop ? "true" : "false") + ")");
	}

	/// <summary>操作 marshal 到 UI 线程执行(带超时/异常兜底): HTTP 线程永远拿到 JSON。</summary>
	private string AgentOp(Func<string> op, int timeoutMs = 30000)
	{
		try
		{
			System.Windows.Threading.DispatcherOperation<string> dop = Dispatcher.InvokeAsync<string>(op);
			if (!dop.Task.Wait(timeoutMs))
			{
				// 只回 HTTP 不留日志 = 事后无从判断"这次调用到底执行了没有"
				LogError(new TimeoutException("Agent UI 操作 " + timeoutMs + "ms 未返回"), "Agent 操作超时（操作可能仍在 UI 线程上继续）");
				return AgentErr("UI 操作 " + (timeoutMs / 1000) + "s 未返回(可能在等弹窗确认; 操作可能仍在进行)");
			}
			return dop.Result ?? AgentErr("操作返回空");
		}
		catch (AggregateException aex)
		{
			LogError(aex, "Agent 操作异常");
			return AgentErr(aex.GetBaseException().Message);
		}
		catch (Exception ex)
		{
			LogError(ex, "Agent 操作异常");
			return AgentErr(ex.Message);
		}
	}

	/// <summary>只读快照 marshal 到 UI 线程; 超时返回 default 而不是卡死调用方。</summary>
	private T? AgentUi<T>(Func<T> fn, int timeoutMs = 10000)
	{
		try
		{
			System.Windows.Threading.DispatcherOperation<T> dop = Dispatcher.InvokeAsync<T>(fn);
			if (!dop.Task.Wait(timeoutMs))
			{
				return default;
			}
			return dop.Result;
		}
		catch (Exception ex)
		{
			LogError(ex, "Agent UI 快照失败");
			return default;
		}
	}

	/// <summary>Agent 写操作守卫专用: UI 线程超时/异常必须 fail-closed（当"DSH 运行中"拒绝）——
	/// 走 AgentUi 的 default(false) 会把"没问到"当成"没在跑"放行写修复/恢复/升级/卸载。</summary>
	private bool AgentDshUpGuard(Func<bool> probe, int timeoutMs = 5000)
	{
		try
		{
			System.Windows.Threading.DispatcherOperation<bool> dop = Dispatcher.InvokeAsync<bool>(probe);
			if (!dop.Task.Wait(timeoutMs))
			{
				return true;  // UI 忙=未知 → 拒绝
			}
			return dop.Result;
		}
		catch (Exception ex)
		{
			LogError(ex, "Agent 守卫 UI 快照失败");
			return true;  // 未知 → 拒绝
		}
	}

	/// <summary>请求体里带 profile 就把界面方案先切过去（Linux 侧 llama/start 支持 profile 覆盖）。
	/// 必须在 UI 线程调用。返回 null 表示无需切换或已切换成功；否则返回可直接回给调用方的错误 JSON。</summary>
	private string? AgentApplyProfileArg(string body)
	{
		string? name = AgentBodyStr(body, "profile");
		if (string.IsNullOrWhiteSpace(name))
		{
			return null;
		}
		if (!_profiles.ContainsKey(name))
		{
			return AgentErr("未知方案: " + name);
		}
		if (!string.Equals(_currentProfile, name, StringComparison.Ordinal))
		{
			ComboProfile.SelectedItem = name; // 走 ComboBox = ProfileChanged 完整流程(先写回旧方案面板)
			if (!string.Equals(_currentProfile, name, StringComparison.Ordinal))
			{
				return AgentErr("方案切换失败: " + name);
			}
		}
		return null;
	}

	/// <summary>请求体(JSON 对象)里是否存在某个键。</summary>
	private static bool AgentBodyHasProp(string body, string prop)
	{
		try
		{
			using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
			return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(prop, out JsonElement _);
		}
		catch (Exception)
		{
			// 非法 JSON 由具体处理器自己的解析分支报错，这里只回答"没有这个键"
			return false;
		}
	}

	private static string? AgentBodyStr(string body, string prop)
	{
		try
		{
			using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
			if (doc.RootElement.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String)
			{
				return v.GetString();
			}
		}
		catch
		{
		}
		return null;
	}

	private static string AgentOk(string? msg = null)
	{
		Dictionary<string, object> d = new Dictionary<string, object> { ["ok"] = true };
		if (msg != null)
		{
			d["msg"] = msg;
		}
		return JsonSerializer.Serialize(d, AgentApi.JsonOpts);
	}

	private static string AgentErr(string msg)
	{
		return JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["error"] = msg }, AgentApi.JsonOpts);
	}

	/// <summary>
	/// 类型/形态错误专用：抛出后由 AgentApi 回 **400**（与 Linux 的 _body_shape_error 同口径）。
	/// 业务失败(本来就没在跑、没配目录、停止没停掉)仍用 AgentErr → 200 + ok:false。
	/// </summary>
	private static string AgentErr400(string msg)
	{
		throw new AgentBadRequestException(msg);
	}

	/// <summary>
	/// 启动端点的四态回报（契约 §1.2）：ok 只代表"这次调用被受理并真的拉起了进程"。
	///   started / converting = 进程已拉起或转换已排上(是否在跑由 cli status / monitor 判)；
	///   need_confirm = 启动前确认项(safetensors/violations/vram/qwen35)未获 confirm，进程未动；
	///     随 need:{kind,detail} 说明确认的是什么，重发同请求带 confirm:{"done":true} 即可放行；
	///   start_failed = 没拉起(UAC 被拒、DSH 目录没找到、参数检查没过、命令构建失败…具体原因进
	///   run.log，用 cli logs 查)。以前一律回 ok:true，agent 侧完全看不出提权被用户取消了。
	/// </summary>
	private static string AgentStartOutcome(string outcome, string hint, Dictionary<string, string>? need = null)
	{
		if (outcome == "need_confirm")
		{
			return JsonSerializer.Serialize(new Dictionary<string, object>
			{
				["ok"] = false,
				["started"] = false,
				["status"] = "need_confirm",
				["error"] = "need_confirm",
				["need"] = need ?? new Dictionary<string, string>(),
				["msg"] = "启动前有事项需要确认(agent 路径不弹窗, 进程未动): " + ((need != null && need.TryGetValue("kind", out string? k)) ? k : "") + "; 重发同一请求并在请求体带 confirm:{\"done\":true} 即自动确认"
			}, AgentApi.JsonOpts);
		}
		bool launched = outcome == "started" || outcome == "converting";
		Dictionary<string, object> d = new Dictionary<string, object>
		{
			["ok"] = launched,
			["started"] = launched,
			["converting"] = outcome == "converting",
			["status"] = string.IsNullOrEmpty(outcome) ? "start_failed" : outcome,
			["msg"] = launched ? ("已受理(" + outcome + "); " + hint) : ("未能拉起进程; 原因见 cli logs; " + hint)
		};
		if (!launched)
		{
			d["error"] = "start_failed";
		}
		return JsonSerializer.Serialize(d, AgentApi.JsonOpts);
	}

}
