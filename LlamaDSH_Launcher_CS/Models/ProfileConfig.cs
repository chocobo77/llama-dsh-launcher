using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlamaDSH_Launcher.Models;

public class ProfileConfig
{
	/// <summary>
	/// 未识别字段原样收下、保存时原样写回。Windows 保存 profile 是"反序列化 → 再序列化"，
	/// 没有这一段的话 Linux 侧写的字段（如 LlamaBackend）会在 Windows
	/// 点一次保存后被静默抹掉。
	/// </summary>
	[JsonExtensionData]
	public Dictionary<string, JsonElement> Extra { get; set; } = new Dictionary<string, JsonElement>();

	public string ModelPath { get; set; } = "";

	public string MtpPath { get; set; } = "";

	public string MmprojPath { get; set; } = "";

	public string MmprojUrl { get; set; } = "";

	public bool NoMmprojOffload { get; set; }

	public string LlamaDir { get; set; } = "";

	/// <summary>
	/// llama.cpp 预编译后端: ""=按显卡自动, 可显式 vulkan/rocm/cuda/sycl。
	/// 与 Linux 侧同一个字段同名同义(那边见 state.py 默认方案), 只影响下载哪个预编译包。
	/// </summary>
	public string LlamaBackend { get; set; } = "";

	public string DshDir { get; set; } = "";

	// DSH 界面方式: 0=桌面壳(Tauri, host 端口 3090) 1=Web(面板直启 host 端口 3080)。旧 profile 无此字段时默认桌面壳。
	public int DshFront { get; set; }

	public int DshMode { get; set; }

	// 以管理员身份启动 DSH（runas 静默提权，可读游戏内存）。旧 profile 无此字段时反序列化保留默认值 true。
	public bool DshAdminMode { get; set; } = true;

	public bool MinimizeToTray { get; set; }

	public Dictionary<string, bool> BoolParams { get; set; } = new Dictionary<string, bool>();

	// llama.cpp 变体(分支)列表与当前选中名; Dir 与 LlamaDir 冗余, 以选中项为准
	public List<LlamaVariant> LlamaVariants { get; set; } = new List<LlamaVariant>();

	public string ActiveLlamaVariant { get; set; } = "";

	public Dictionary<string, ValueParamData> ValueParams { get; set; } = new Dictionary<string, ValueParamData>();

	/// <summary>命令预览是派生数据（ApplyConfig 后由 RefreshCmd 重算），不写入配置；旧文件中的该字段读取时忽略。</summary>
	[JsonIgnore]
	public string CmdPreview { get; set; } = "";

	/// <summary>命令预览里手动追加的自定义参数（橙色显示，原样追加到 llama-server 命令行末尾）。</summary>
	public List<string> CustomArgs { get; set; } = new List<string>();

	/// <summary>
	/// 上次成功加载时 llama.cpp 自己报告的显存占用（MiB，只算设备侧）。
	/// 0 表示没测过，显存预估会退回公式粗算。换了模型就作废。
	/// </summary>
	public double VramMeasuredMiB { get; set; }

	/// <summary>上面那个实测值对应的模型路径。</summary>
	public string VramMeasuredModel { get; set; } = "";

	/// <summary>实测时的 K/V 缓存精度与上下文长度，例如 "q8_0/q8_0@65536"；变了实测值就作废。</summary>
	public string VramMeasuredFp { get; set; } = "";

	public bool VramBreakerEnabled { get; set; }

	public int VramBreakerType { get; set; }

	public double VramBreakerValue { get; set; }
}

public class LlamaVariant
{
	public string Name { get; set; } = "";

	/// <summary>引擎类型："llama"（llama-server, 默认/旧配置缺省）、"arcint"（Intel Arc,
	/// libllama+OpenCL——旗标同 llama.cpp 但二进制为 arcint，Linux-only 需 LaunchTemplate）。
	/// 决定参数 schema、BuildCmd 分支与更新/扫描链路是否适用。null/缺省按 "llama" 处理。
	/// 2026-11-30 移除 "ninfer" 引擎（实测仅 NVIDIA 可用）：旧配置里的 "ninfer" 归一化兜底按 llama。</summary>
	public string? Engine { get; set; }

	/// <summary>GitHub 仓库(owner/repo), 检查更新按此进行。Engine=arcint 时无意义（arcint
	/// 无 release 更新链, 工件自行更新）。</summary>
	public string Repo { get; set; } = "ggml-org/llama.cpp";

	public string Dir { get; set; } = "";

	/// <summary>本机 llama-server.exe 的 build 号（--version 解析, 如 10605）。仅用于下拉展示
	/// 「（bNNNNN）」；null/旧配置缺省 = 未知, 不显示。真实判定永远以 --version 现跑为准
	/// （检查更新链路 GetLocalLlamaBuild）。Linux 侧忽略此字段, 不影响双端配置往返。</summary>
	public int? Build { get; set; }

	/// <summary>该构建 tag 的 fork 前缀（如 "prism-"；官方 bNNNNN 形态 = 空串）。2026-11-29 起
	/// 检查更新按它过滤候选 tag——形态允许任意前缀, 但来源必须与变体记录一致, 否则就是
	/// prism-混装事故的形态（fork 目录被上游覆盖出两套运行时）。null/缺省 = 旧配置未记录,
	/// 放行 + 装后从实际安装推导回填。</summary>
	public string? TagPrefix { get; set; }

	/// <summary>本机构建的 commit 短哈希（--version 解析, 如 "f702476"）。展示与血缘核对用。</summary>
	public string? Commit { get; set; }

	/// <summary>Engine=arcint 的启动模板（可选，arcint Linux-only 必走模板）：
	/// WSL2/Docker 形态填完整命令前缀，占位符 {exe}（引擎内 serve 路径）与 {args}（旗标串），
	/// 如 "wsl -d Ubuntu -- {exe} {args}" 或 "docker run --rm --gpus all -v F:/models:/models {exe} {args}"。
	/// null/空 = 原生 Windows exe 直启。</summary>
	public string? LaunchTemplate { get; set; }

	/// <summary>Engine 归一化：null/空/未知值 → "llama"；认得 "arcint"，其余（含 2026-11-30
	/// 移除的 "ninfer"）按 llama。</summary>
	public string EngineKind
	{
		get
		{
			string e = (Engine ?? "").Trim().ToLowerInvariant();
			return e == "arcint" ? e : "llama";
		}
	}

	/// <summary>Engine 的硬件厂商后端：nvidia/amd/intel。仅 arcint 消费（intel）；llama 引擎
	/// 忽略此字段（后端由 llama 的 Vulkan/ROCm/SYCL 包决定）。null/空 = nvidia。</summary>
	public string? EngineBackend { get; set; }

	/// <summary>EngineBackend 归一化：null/空 → "nvidia"。</summary>
	public string BackendKind
	{
		get
		{
			string b = (EngineBackend ?? "").Trim().ToLowerInvariant();
			return b == "amd" || b == "intel" ? b : "nvidia";
		}
	}

	/// <summary>引擎的界面展示名（下拉后缀〔…〕、状态行「· arcint」、管理窗引擎列共用，回显与真实
	/// 行为同源）：llama→"llama"；arcint→"arcint"（其本身就是 Intel 形态，后端不再重复标注）。
	/// 不收 backendKind——唯一需要后端后缀的 ninfer 已移除（2026-11-30），别再给签名加假参数。</summary>
	public static string EngineDisplayName(string? engineKind)
	{
		string e = (engineKind ?? "").Trim().ToLowerInvariant();
		return e switch
		{
			"arcint" => "arcint",
			_ => "llama",
		};
	}

	/// <summary>「添加已安装」/Agent add_installed 的引擎选择归一（唯一真源，管理窗与 API 共用）：
	/// 非法引擎→llama、非法后端→nvidia；2026-11-30 移除 "ninfer" 后，旧值/误传一律兜底 llama。</summary>
	public static (string Engine, string Backend) NormalizeEngineChoice(string? engine, string? backend)
	{
		string e = (engine ?? "").Trim().ToLowerInvariant();
		e = e == "arcint" ? e : "llama";
		string b = (backend ?? "").Trim().ToLowerInvariant();
		b = b == "amd" || b == "intel" ? b : "nvidia";
		return (e, b);
	}
}
