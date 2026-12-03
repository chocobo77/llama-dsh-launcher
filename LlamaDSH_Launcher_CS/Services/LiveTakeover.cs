using System;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// 活体接管决策（纯逻辑，零依赖，SmokeTests 直测）。
/// 背景：DSH 在自己界面里重启 host（或自更新换进程）后，端口属主换成了新 pid，启动器
/// 还记着旧 pid——「停止」按钮对着尸体，监测对着新进程却没账。这里的决策口径：
/// 身份证据必须由调用方核实后才允许接管（PID 复用防护——停止按钮连着 KillProcessTree，
/// 认错对象就是误杀）；刚点过"停止"的收尾窗口一律不接，避免接管分支和停止流程抢跑。
/// </summary>
public static class LiveTakeover
{
	/// <summary>DSH：跟踪对象还活着但 3080 属主已换人（自主重启/自更新）。trackedPid 与
	/// portOwnerPid 相同=没换人，不动；portOwnerVerified=false=身份没核实（提权读不到命令行
	/// 时调用方应走后台 HTTP 指纹探针再回来），宁可漏一拍也不误认。</summary>
	public static bool DshShouldRetake(bool trackerAlive, int trackedPid, int? portOwnerPid, bool portOwnerVerified, bool suppressed)
	{
		return trackerAlive && !suppressed && portOwnerPid.HasValue
			&& portOwnerPid.Value != trackedPid && portOwnerVerified;
	}

	/// <summary>DSH：面板上没有任何跟踪对象时的外部实例收编（与启动时 LoadState 同口径）。
	/// 壳在跑时不收——壳自己管 host 生命周期，控制权在壳，收编反而把停止语义搞乱。</summary>
	public static bool DshShouldAdoptExternal(bool nothingTracked, bool shellUp, bool suppressed, int? portOwnerPid, bool portOwnerVerified)
	{
		return nothingTracked && !shellUp && !suppressed && portOwnerPid.HasValue && portOwnerVerified;
	}

	/// <summary>llama：面板上没有进程对象时，端口属主是 llama-server 本尊（进程名核实，
	/// 与启动时状态文件接管的 PID 复用防护同口径）就接回来。suppressed=刚点过停止/收尾在途。</summary>
	public static bool LlamaShouldAdopt(bool nothingTracked, bool suppressed, int? portOwnerPid, bool portOwnerIsLlama)
	{
		return nothingTracked && !suppressed && portOwnerPid.HasValue && portOwnerIsLlama;
	}

	/// <summary>llama：进程死亡收尾时的再接管——死掉的 pid 不算数（它自己已经退出），
	/// 端口上必须站着"另一个"核实过的 llama-server（外部工具拉起的新实例/用户手动重启）。</summary>
	public static bool LlamaShouldRetakeAfterExit(int deadPid, int? portOwnerPid, bool portOwnerIsLlama)
	{
		return portOwnerPid.HasValue && portOwnerPid.Value != deadPid && portOwnerIsLlama;
	}
}
