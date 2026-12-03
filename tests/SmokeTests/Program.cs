using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using LlamaDSH_Launcher.Models;
using LlamaDSH_Launcher.Services;


namespace LauncherSmokeTests;

/// <summary>
/// 极简断言框架：不依赖 xUnit/NUnit，避免离线环境还原失败。
/// 输出每个用例的结果，退出码 = 失败数（0 表示全绿）。
/// </summary>
internal static class Program
{
    private static int _failed;
    private static int _passed;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine("  PASS  " + name);
        }
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name + (detail == null ? "" : "   [" + detail + "]"));
        }
    }

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        TestBasicRun();
        TestExitCode();
        TestStderrSeparation();
        TestSpacesInArguments();
        TestMissingExecutable();
        TestTimeout();
        TestLargeOutput();
        TestLogRotation();
        TestAuthenticode();
        TestDiagnostics();
        TestAgentCliParse();
        TestAgentApiHttp();
        TestDshIdentityJudge();
        TestDshBodyFingerprint();
        TestAgentConfirmParse();
        TestBackendChoice();
        TestEngineVariants();
        TestParamSchemaYml();
        TestForkFamilyNames();
        TestProcLiveness();
        TestDshPluginRename();
        TestLiveTakeover();

        Console.WriteLine();
        Console.WriteLine($"总计: {_passed + _failed}  通过: {_passed}  失败: {_failed}");
        return _failed;
    }

    private static void TestBasicRun()
    {
        Console.WriteLine("[ProcessRunner] 基本执行");
        ProcessResult r = ProcessRunner.Run("cmd.exe", new[] { "/c", "echo hello" }, 10000);
        Check("Started=true", r.Started);
        Check("ExitCode=0", r.ExitCode == 0, "ExitCode=" + r.ExitCode);
        Check("stdout 含 hello", r.StdOut.Contains("hello"), r.StdOut.Trim());
        Check("未超时", !r.TimedOut);
        Check("Success=true", r.Success);
    }

    private static void TestExitCode()
    {
        Console.WriteLine("[ProcessRunner] 非零退出码");
        ProcessResult r = ProcessRunner.Run("cmd.exe", new[] { "/c", "exit", "3" }, 10000);
        Check("ExitCode=3", r.ExitCode == 3, "ExitCode=" + r.ExitCode);
        Check("Success=false", !r.Success);
        Check("Started=true", r.Started);
    }

    private static void TestStderrSeparation()
    {
        Console.WriteLine("[ProcessRunner] stdout / stderr 分离");
        ProcessResult r = ProcessRunner.Run("cmd.exe", new[] { "/c", "echo out& echo err 1>&2" }, 10000);
        Check("stdout 有 out", r.StdOut.Contains("out"), r.StdOut.Trim());
        Check("stderr 有 err", r.StdErr.Contains("err"), r.StdErr.Trim());
        Check("Combined 两者都有", r.Combined.Contains("out") && r.Combined.Contains("err"));
    }

    private static void TestSpacesInArguments()
    {
        Console.WriteLine("[ProcessRunner] 含空格参数不被拆开");
        ProcessResult r = ProcessRunner.Run("cmd.exe", new[] { "/c", "echo", "a b" }, 10000);
        Check("stdout 含 \"a b\"", r.StdOut.Contains("a b"), r.StdOut.Trim());
    }

    private static void TestMissingExecutable()
    {
        Console.WriteLine("[ProcessRunner] 可执行文件不存在");
        ProcessResult r = ProcessRunner.Run("definitely-not-a-real-exe-xyz.exe", null, 5000);
        Check("Started=false", !r.Started);
        Check("不抛异常且 StdErr 有信息", !string.IsNullOrWhiteSpace(r.StdErr));
        Check("ExitCode=-1", r.ExitCode == -1, "ExitCode=" + r.ExitCode);
    }

    private static void TestTimeout()
    {
        Console.WriteLine("[ProcessRunner] 超时强杀");
        Stopwatch sw = Stopwatch.StartNew();
        ProcessResult r = ProcessRunner.Run("cmd.exe", new[] { "/c", "ping", "-n", "20", "127.0.0.1" }, 800);
        sw.Stop();
        Check("TimedOut=true", r.TimedOut);
        Check("ExitCode=-1", r.ExitCode == -1, "ExitCode=" + r.ExitCode);
        Check("在 15 秒内返回（未挂死）", sw.ElapsedMilliseconds < 15000, sw.ElapsedMilliseconds + "ms");
    }

    private static void TestLargeOutput()
    {
        Console.WriteLine("[ProcessRunner] 大输出不被截断（R5 回归）");
        // 3000 行、每行约 30 字节 ≈ 90KB，超过旧实现 3 秒宽限容易丢失的量级
        ProcessResult r = ProcessRunner.Run(
            "cmd.exe",
            new[] { "/c", "for /L %i in (1,1,3000) do @echo LINE-%i-XXXXXXXXXXXXXXXXXXXX" },
            60000);
        int lines = r.StdOut.Split('\n').Count(s => s.Contains("LINE-"));
        Check("抓到 3000 行", lines == 3000, "实际 " + lines + " 行");
        Check("最后一行也在", r.StdOut.Contains("LINE-3000-"), "尾部=" + Tail(r.StdOut, 60));
    }

    private static void TestLogRotation()
    {
        Console.WriteLine("[AppLog] 写入 / 轮转 / 脱敏 / 逐行时间戳");
        // 隔离到临时目录: 此前直接撑爆真实用户的 run.log(2MB 'x' 覆盖)且不可恢复。
        string realDir = LlamaDSH_Launcher.AppLog.LogDir;
        string dir = Path.Combine(Path.GetTempPath(), "LlamaDSH_smoketest_logs_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            LlamaDSH_Launcher.AppLog.SetLogDirForTests(dir);
            string file = Path.Combine(dir, "info.log");
            long before = File.Exists(file) ? new FileInfo(file).Length : -1;
            LlamaDSH_Launcher.AppLog.WriteInfo("smoke-test-marker");
            long after = File.Exists(file) ? new FileInfo(file).Length : -1;
            Check("日志可写且长度增加", after > before, $"{before} -> {after}");

            // 轮转：撑到 4 MB 以上再写一条，应生成 .1；连续撑 4 次只保留 .1/.2/.3
            string big = Path.Combine(dir, "run.log");
            for (int i = 0; i < 4; i++)
            {
                File.WriteAllText(big, new string('x', 4 * 1024 * 1024 + 1024));
                LlamaDSH_Launcher.AppLog.WriteRun("trigger-roll-" + i);
            }
            Check("超过 4MB 触发轮转为 .1", File.Exists(big + ".1"));
            Check("历史保留 3 份(.1/.2/.3)", File.Exists(big + ".2") && File.Exists(big + ".3"));
            Check("不无限累积历史", !File.Exists(big + ".4"));
            Check("轮转后原文件变小", new FileInfo(big).Length < 4 * 1024 * 1024);

            // run.log 逐行时间戳: 以前整段一次写, 只有首行带日期且那是落盘时刻,
            // run.log 里出现 "[2026-11-09 02:35:48] [02:34:34] …" 的错位双戳
            string run = File.ReadAllText(big);
            int stamps = System.Text.RegularExpressions.Regex.Matches(run, @"\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\]").Count;
            LlamaDSH_Launcher.AppLog.WriteRunLines(new[]
            {
                (Level: "INFO", Text: "普通一行"),
                (Level: "ERROR", Text: "炸了"),
                (Level: "WARN", Text: "小心")
            });
            run = File.ReadAllText(big);
            Check("一次写多行 = 每行一个时间戳", System.Text.RegularExpressions.Regex.Matches(run, @"\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\]").Count == stamps + 3,
                "stamps " + stamps + " -> " + System.Text.RegularExpressions.Regex.Matches(run, @"\[\d{4}-\d{2}-\d{2}").Count);
            Check("ERROR/WARN 带级别标签, INFO 不带",
                run.Contains("[ERROR] 炸了") && run.Contains("[WARN] 小心") && run.Contains("] 普通一行") && !run.Contains("[INFO] 普通一行"));

            // 脱敏: DSH 启动横幅的 ?token= 会原样进日志, 还会被 agent logs / 复制诊断带走
            Check("脱敏: URL 查询里的 token",
                LlamaDSH_Launcher.AppLog.Redact("dsh web: http://127.0.0.1:3080/?token=abcDEF123_GH&x=1").Contains("‹已隐藏›")
                && !LlamaDSH_Launcher.AppLog.Redact("http://127.0.0.1:3080/?token=abcDEF123_GH").Contains("abcDEF123_GH"));
            Check("脱敏: JSON 里的 token 字段",
                LlamaDSH_Launcher.AppLog.Redact("{\"token\":\"s3cr3tValue\"}").Contains("‹已隐藏›"));
            Check("脱敏: Authorization Bearer",
                LlamaDSH_Launcher.AppLog.Redact("Authorization: Bearer abcdefghijklmnop1234").Contains("‹已隐藏›"));
            Check("落盘也过脱敏(不能只挡界面)",
                !LlamaDSH_Launcher.AppLog.Tail("run.log", 4096).Contains("abcDEF123_GH")
                || !File.ReadAllText(big).Contains("token=abcDEF123_GH"));
            Check("Tail 只读末尾(不把整份日志读进内存)", LlamaDSH_Launcher.AppLog.Tail("run.log", 64).Length <= 64);

            // 历史日志里已落盘的凭据要被抹掉: 只挡"今后不写"不够, 复制诊断会把尾部原样带走
            string leak = Path.Combine(dir, "crash.log");
            File.WriteAllText(leak, "[2026-11-09 09:00:00] [dsh] dsh web: http://127.0.0.1:3080/?token=LEAKme123456\n");
            File.WriteAllText(leak + ".1", "[2026-11-08 09:00:00] Bearer LEAKold99999888\n");
            LlamaDSH_Launcher.AppLog.ScrubExisting();
            Check("启动时清掉历史日志里的凭据(含滚动出的 .1)",
                !File.ReadAllText(leak).Contains("LEAKme123456") && !File.ReadAllText(leak + ".1").Contains("LEAKold99999888")
                && File.ReadAllText(leak).Contains("‹已隐藏›"));
        }
        finally
        {
            LlamaDSH_Launcher.AppLog.SetLogDirForTests(realDir);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestDiagnostics()
    {
        Console.WriteLine("[AppLog] 诊断文本");
        string text = LlamaDSH_Launcher.AppLog.BuildDiagnostics("这是一条测试错误：node 未安装", 20);
        Check("含标题", text.Contains("诊断信息"));
        Check("含上下文", text.Contains("这是一条测试错误"));
        Check("含环境信息", text.Contains("系统:") && text.Contains("运行时:") && text.Contains("程序版本:"));
        Check("含日志目录", text.Contains("日志目录:"));
        Check("含本次启动标识(客户端据此发现进程重启)", text.Contains("本次启动:"));
        Check("长度合理", text.Length > 100, "len=" + text.Length);
    }

    private static void TestAuthenticode()
    {
        Console.WriteLine("[AuthenticodeVerifier] 真实验签");

        // 1) 带【嵌入】签名的程序：应判定有效，且主体含 Microsoft
        //    注意：System32 下很多文件是 catalog 签名（如 notepad.exe），本验签器只认嵌入签名，
        //    用它们做用例会得到“没有数字签名”，属预期行为，不是缺陷。
        string signed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "dotnet",
            "dotnet.exe");
        if (File.Exists(signed))
        {
            AuthenticodeVerifier.Result r = AuthenticodeVerifier.Verify(signed);
            Check("dotnet.exe 验签通过", r.IsValid, "HRESULT=0x" + r.HResult.ToString("X8") + " " + r.Message);
            Check("主体含 Microsoft", r.Subject.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0, r.Subject);
        }
        else
        {
            Console.WriteLine("  SKIP  dotnet.exe 不存在（跳过嵌入签名用例）");
        }

        // 1b) 与安装器白名单对齐：真实 OpenJS 签名产物必须能通过
        string nodeExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        if (File.Exists(nodeExe))
        {
            AuthenticodeVerifier.Result rn = AuthenticodeVerifier.Verify(nodeExe);
            Check("node.exe 验签通过", rn.IsValid, "HRESULT=0x" + rn.HResult.ToString("X8") + " " + rn.Message);
            Check("主体含 OpenJS Foundation（安装器白名单接受）",
                rn.Subject.IndexOf("OpenJS Foundation", StringComparison.OrdinalIgnoreCase) >= 0, rn.Subject);
        }
        else
        {
            Console.WriteLine("  SKIP  node.exe 不存在");
        }

        // 2) 未签名的伪造 exe：应拒绝，且失败原因为“没有数字签名”
        string fake = Path.Combine(Path.GetTempPath(), "smoke-unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllText(fake, "MZ not really a signed executable");
            AuthenticodeVerifier.Result r = AuthenticodeVerifier.Verify(fake);
            Check("未签名文件被拒绝", !r.IsValid);
            // 非 PE 文件可能返回 NOSIGNATURE(0x800B0100) 或 SUBJECT_FORM_UNKNOWN(0x800B0003)，两者都算“没有可用签名”
            bool noSig = r.HResult == unchecked((int)0x800B0100) || r.HResult == unchecked((int)0x800B0003);
            Check("原因指向未签名", noSig, "HRESULT=0x" + r.HResult.ToString("X8") + " " + r.Message);
        }
        finally
        {
            try { if (File.Exists(fake)) File.Delete(fake); } catch { }
        }

        // 3) 篡改已签名的文件：必须失败（只改中间一个字节）
        if (File.Exists(signed))
        {
            string tampered = Path.Combine(Path.GetTempPath(), "smoke-tampered-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                File.Copy(signed, tampered, true);
                byte[] bytes = File.ReadAllBytes(tampered);
                int offset = Math.Min(0x400, bytes.Length - 1);
                bytes[offset] ^= 0xFF;
                File.WriteAllBytes(tampered, bytes);
                AuthenticodeVerifier.Result r = AuthenticodeVerifier.Verify(tampered);
                Check("篡改后的文件被拒绝", !r.IsValid, "HRESULT=0x" + r.HResult.ToString("X8") + " " + r.Message);
            }
            finally
            {
                try { if (File.Exists(tampered)) File.Delete(tampered); } catch { }
            }
        }

        // 4) 不存在的文件：不得抛异常
        AuthenticodeVerifier.Result missing = AuthenticodeVerifier.Verify(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N") + ".msi"));
        Check("不存在的文件不抛异常且判失败", !missing.IsValid);
    }

    private static string Tail(string s, int n)
    {
        s = s.TrimEnd();
        return s.Length <= n ? s : s.Substring(s.Length - n);
    }

    // ── Agent 调试/调用接口: cli 命令映射 + 真 HTTP 往返 ──────────────────────────
    private static void TestAgentCliParse()
    {
        bool ok = AgentCli.TryParse(new[] { "cli", "status" }, out string m, out string p, out string b, out string e);
        Check("cli status → GET status", ok && m == "GET" && p == "status");
        ok = AgentCli.TryParse(new[] { "cli", "llama", "stop" }, out m, out p, out b, out e);
        Check("cli llama stop → POST llama/stop", ok && m == "POST" && p == "llama/stop");
        ok = AgentCli.TryParse(new[] { "cli", "breaker", "set", "gb", "20.5" }, out m, out p, out b, out e);
        Check("cli breaker set gb 20.5 → body 含 gb/20.5", ok && b.Contains("gb") && b.Contains("20.5"));
        ok = AgentCli.TryParse(new[] { "cli", "logs", "9999" }, out m, out p, out b, out e);
        Check("cli logs 越界应失败", !ok);
        ok = AgentCli.TryParse(new[] { "cli", "api", "POST", "/api/anything", "{\"a\":1}" }, out m, out p, out b, out e);
        Check("cli api 逃生舱透传", ok && m == "POST" && p == "anything" && b == "{\"a\":1}");
        ok = AgentCli.TryParse(new[] { "cli", "nope" }, out m, out p, out b, out e);
        Check("未知命令失败", !ok);
        ok = AgentCli.TryParse(new[] { "cli", "quit", "--no-stop" }, out m, out p, out b, out e);
        Check("cli quit --no-stop → stop_services=false", ok && b.Contains("false"));
    }

    /// <summary>
    /// 接管身份判定(DshIdentity.Judge 决策表)。端口被占不是身份证据(无校验接管后点「停止」
    /// 会 KillProcessTree 用户的无关进程)；而提权运行的 DSH 的命令行对未提权的启动器不可读，
    /// 只按命令行匹配就会把真 DSH 判成"不像 DSH"而拒绝接管 —— 本机实测丢接管就是这么来的。
    /// </summary>
    private static void TestDshIdentityJudge()
    {
        string nodeImg = @"C:\Program Files\nodejs\node.exe";
        string dshDir = @"D:\Program files\deepseek-harness";
        DshIdentity.Verdict a = DshIdentity.Judge("node", "\"C:\\Program Files\\nodejs\\node.exe\"  apps/cli/lib/bin.js web ", nodeImg, dshDir, null);
        Check("命令行含 apps/cli → 判定为 DSH", a.Ok && a.CommandLineReadable, a.Reason);
        DshIdentity.Verdict b = DshIdentity.Judge("node", "", "", dshDir, true);
        Check("命令行不可读 + HTTP 指纹确认 → 接管", b.Ok && !b.CommandLineReadable, b.Reason);
        DshIdentity.Verdict c = DshIdentity.Judge("node", "", "", dshDir, null);
        Check("命令行不可读 + 指纹未知 → 拒绝并提示权限", !c.Ok && c.Reason.Contains("管理员"), c.Reason);
        DshIdentity.Verdict d = DshIdentity.Judge("python3", "python3 -m http.server 3080", "/usr/bin/python3", dshDir, false);
        Check("非 node/electron 占端口 → 拒绝(不接管也不停止)", !d.Ok, d.Reason);
        DshIdentity.Verdict e = DshIdentity.Judge("node", "node server.js", nodeImg, dshDir, false);
        Check("node 但命令行与指纹都不是 DSH → 拒绝", !e.Ok, e.Reason);
        DshIdentity.Verdict f = DshIdentity.Judge("node", "node ./dist/whatever.js web", nodeImg, "", true);
        Check("命令行不含标志但端口是 DSH 指纹 → 接管", f.Ok, f.Reason);
        Check("命令行判定: 真 DSH 入口 apps/cli 命中", DshIdentity.CommandLineMatches("node apps/cli/lib/bin.js web", nodeImg, null));
        Check("命令行判定: 无关 node 服务不命中", !DshIdentity.CommandLineMatches("node server.js", nodeImg, null));
        Check("端口无人监听 → 指纹为未知而非否定", DshIdentity.HttpFingerprint(1) == null);
    }

    /// <summary>
    /// DSH HTTP 指纹正文判定（BodyIndicatesDsh）。实测事故：现行 DSH 未带 token 的 GET / 已改回
    /// "Connect to this Host" 登录页（HTML），不再发旧版那句纯文本 401，指纹只认旧文案 → 提权跑的
    /// DSH（命令行读不到、HTTP 是唯一兜底证据）永远接管不到。两代形态都要认，且不能宽到误伤无关服务。
    /// </summary>
    private static void TestDshBodyFingerprint()
    {
        // 旧版：未带 token 的 401 纯文本
        string legacy = "dsh web authentication required; reopen the url printed by dsh web.";
        Check("指纹: 旧版纯文本 401 命中", DshIdentity.BodyIndicatesDsh(legacy));
        // 新版：登录页内联样式的 CSS 变量前缀 --dsw-
        Check("指纹: 新版登录页 --dsw-font-family 命中", DshIdentity.BodyIndicatesDsh("<html><style>:root{--dsw-font-family: system-ui}</style>..."));
        // 新版：登录页 i18n 键 pairingScriptRequired（大小写不敏感比对后呈小写）
        Check("指纹: 新版登录页 pairingscriptrequired 命中", DshIdentity.BodyIndicatesDsh("{\"pairingscriptrequired\":\"javascript is required\"}"));
        // 负例：端口上是别的 HTTP 服务（正文提到 dsh/cordis 也不能误判，否则停止会 KillProcessTree）
        Check("指纹: 无关服务正文含裸 dsh 不误判", !DshIdentity.BodyIndicatesDsh("welcome to mydsh-dashboard, powered by cordis engine"));
        Check("指纹: 无关 404/空正文不误判", !DshIdentity.BodyIndicatesDsh("not found"));
        Check("指纹: 空正文不误判", !DshIdentity.BodyIndicatesDsh(""));
        Check("指纹: null 不误判", !DshIdentity.BodyIndicatesDsh(null));
    }

    /// <summary>
    /// confirm 字段解析（与 Linux api_llama_start 同口径）：缺省/false=未确认；true 或 {done}/{skip_checks}
    /// truthy=自动确认；outtype 仅认 f16/q8_0；任何形态错误一律当"未确认"，绝不抛（400 只归参数错误）。
    /// </summary>
    private static void TestAgentConfirmParse()
    {
        Check("confirm: 无请求体 → 未确认 f16", AgentConfirm.Parse(null) == (false, "f16"));
        Check("confirm: 空串 → 未确认", AgentConfirm.Parse("") == (false, "f16"));
        Check("confirm: 非法 JSON → 未确认(不抛)", AgentConfirm.Parse("{not json") == (false, "f16"));
        Check("confirm: 无 confirm 字段 → 未确认", AgentConfirm.Parse("{\"profile\":\"x\"}") == (false, "f16"));
        Check("confirm: true 快捷形态 → 已确认", AgentConfirm.Parse("{\"confirm\":true}") == (true, "f16"));
        Check("confirm: false → 未确认", AgentConfirm.Parse("{\"confirm\":false}") == (false, "f16"));
        Check("confirm: null → 未确认", AgentConfirm.Parse("{\"confirm\":null}") == (false, "f16"));
        Check("confirm: {done:true} → 已确认", AgentConfirm.Parse("{\"confirm\":{\"done\":true}}") == (true, "f16"));
        Check("confirm: {skip_checks:true} → 已确认", AgentConfirm.Parse("{\"confirm\":{\"skip_checks\":true}}") == (true, "f16"));
        Check("confirm: done 数字 truthy(1) → 已确认", AgentConfirm.Parse("{\"confirm\":{\"done\":1}}") == (true, "f16"));
        Check("confirm: done=0 → 未确认", AgentConfirm.Parse("{\"confirm\":{\"done\":0}}") == (false, "f16"));
        Check("confirm: done 非空串 → 已确认", AgentConfirm.Parse("{\"confirm\":{\"done\":\"yes\"}}") == (true, "f16"));
        Check("confirm: outtype=q8_0 → 已确认且取精度", AgentConfirm.Parse("{\"confirm\":{\"done\":true,\"outtype\":\"q8_0\"}}") == (true, "q8_0"));
        Check("confirm: outtype 非法值回落 f16", AgentConfirm.Parse("{\"confirm\":{\"done\":true,\"outtype\":\"fp32\"}}") == (true, "f16"));
        Check("confirm: outtype 大小写不敏感", AgentConfirm.Parse("{\"confirm\":{\"done\":true,\"outtype\":\"Q8_0\"}}") == (true, "q8_0"));
    }

    /// <summary>
    /// 进程对象与进程脱钩后的存活判定。实测事故: PumpProcessStreams 在管道 EOF 后
    /// Dispose(Process)，字段仍指着该对象，UI 侧裸 HasExited 轮询(HealthCheck 定时器、
    /// 显存熔断、退出回调)随即抛 InvalidOperationException，且最先抛的位置正好在
    /// "清理字段"之前 → 每 3 秒一次未处理异常刷屏，模型启动失败的真正原因反而看不到。
    /// </summary>
    /// <summary>
    /// llama.cpp 预编译后端选择口径(Windows/Linux 共用同一方案字段 LlamaBackend)。
    /// 资产名用真实 release(llama-b12212)的那一份: 资产改名过(-win-cpu-x64 取代 avx2-x64)、
    /// ROCm 名字带 ROCm 版本(-win-rocm-10.0-x64), token 一漂移就会静默装错后端。
    /// </summary>
    private static void TestBackendChoice()
    {
        Console.WriteLine("[BackendChoice] llama.cpp 后端选择与预编译包 token");
        Check("空选择走自动探测", LlamaDSH_Launcher.BackendChoice.Resolve("", "vulkan") == "vulkan");
        Check("显式选择压过自动探测", LlamaDSH_Launcher.BackendChoice.Resolve("rocm", "vulkan") == "rocm");
        Check("大小写/空白规范化", LlamaDSH_Launcher.BackendChoice.Normalize(" ROCm ") == "rocm");
        Check("不认识的值落回自动", LlamaDSH_Launcher.BackendChoice.Normalize("metal") == ""
            && LlamaDSH_Launcher.BackendChoice.Resolve("metal", "sycl") == "sycl");
        Check("自动探测也拿不到时兜底 vulkan", LlamaDSH_Launcher.BackendChoice.Resolve("", "") == "vulkan");

        string[] real = {
            "llama-b12212-bin-win-cpu-arm64.zip", "llama-b12212-bin-win-cpu-x64.zip",
            "llama-b12212-bin-win-cuda-12.4-x64.zip", "llama-b12212-bin-win-cuda-13.5-arm64.zip",
            "llama-b12212-bin-win-cuda-13.5-x64.zip", "llama-b12212-bin-win-opencl-adreno-arm64.zip",
            "llama-b12212-bin-win-openvino-2026.4.1-x64.zip", "llama-b12212-bin-win-rocm-10.0-x64.zip",
            "llama-b12212-bin-win-sycl-x64.zip", "llama-b12212-bin-win-vulkan-arm64.zip",
            "llama-b12212-bin-win-vulkan-x64.zip", "llama-b12212-xcframework.zip",
        };
        Func<string, string> pick = delegate(string backend)
        {
            string[] chain = LlamaDSH_Launcher.BackendChoice.FallbackTokens(backend);
            foreach (string token in chain)
            {
                foreach (string n in real)
                {
                    if (n.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return n;
                    }
                }
            }
            return "";
        };
        Check("ROCm 取到带 ROCm 版本号的资产", pick("rocm") == "llama-b12212-bin-win-rocm-10.0-x64.zip", pick("rocm"));
        Check("Vulkan 不抓成 vulkan-arm64", pick("vulkan") == "llama-b12212-bin-win-vulkan-x64.zip", pick("vulkan"));
        Check("SYCL 取 sycl-x64", pick("sycl") == "llama-b12212-bin-win-sycl-x64.zip", pick("sycl"));
        Check("CUDA 走 cuda- token 且抓 x64", pick("cuda") == "llama-b12212-bin-win-cuda-12.4-x64.zip", pick("cuda"));
        Check("ROCm 缺失时回退 Vulkan 而非 CPU",
            LlamaDSH_Launcher.BackendChoice.FallbackTokens("rocm")[1] == "vulkan-x64"
            && LlamaDSH_Launcher.BackendChoice.FallbackTokens("rocm")[2] == "cpu-x64");
        Check("自动/未知后端链里保留 rocm 兜底",
            Array.IndexOf(LlamaDSH_Launcher.BackendChoice.FallbackTokens(""), "rocm-") > 0);
        Check("说明文案区分手动与自动",
            LlamaDSH_Launcher.BackendChoice.Hint("rocm", "vulkan").Contains("手动")
            && LlamaDSH_Launcher.BackendChoice.Hint("", "cuda").Contains("自动检测"));
    }

    /// <summary>
    /// 引擎家族（llama/arcint）命名与选择归一——前端可见性的唯一真源：
    /// 下拉后缀〔…〕、状态行、管理窗引擎列、扫描弹窗标签共用 EngineDisplayName；
    /// NormalizeEngineChoice 是管理窗「添加已安装」与 Agent add_installed 共用归一。
    /// 2026-11-30 移除 ninfer 引擎（实测仅 NVIDIA 可用）：旧值一律兜底 llama。
    /// </summary>
    private static void TestEngineVariants()
    {
        Console.WriteLine("[LlamaVariant] 引擎命名与选择归一");
        Check("llama 展示名", LlamaVariant.EngineDisplayName("llama") == "llama");
        Check("arcint 展示名(单参签名, 无后端形参)", LlamaVariant.EngineDisplayName("arcint") == "arcint");
        Check("未知引擎展示名落回 llama", LlamaVariant.EngineDisplayName("vllm") == "llama");
        Check("已移除的 ninfer 展示名落回 llama", LlamaVariant.EngineDisplayName("ninfer") == "llama");

        Check("缺省 llama+nvidia",
            LlamaVariant.NormalizeEngineChoice(null, null) == ("llama", "nvidia"));
        Check("arcint+intel 原样保留",
            LlamaVariant.NormalizeEngineChoice("arcint", "intel") == ("arcint", "intel"));
        Check("非法引擎落回 llama(宽松归一不 400)",
            LlamaVariant.NormalizeEngineChoice("vllm", "cuda").Engine == "llama");
        Check("非法后端落回 nvidia",
            LlamaVariant.NormalizeEngineChoice("arcint", "cuda").Backend == "nvidia");
        Check("大小写/空白归一",
            LlamaVariant.NormalizeEngineChoice(" ArcInt ", " Intel ") == ("arcint", "intel"));
        Check("已移除的 ninfer 兜底 llama(旧配置/旧脚本兼容)",
            LlamaVariant.NormalizeEngineChoice("ninfer", "intel") == ("llama", "intel"));

        var v = new LlamaVariant();
        Check("旧配置无 Engine → EngineKind=llama", v.Engine == null && v.EngineKind == "llama");
        Check("旧配置无 EngineBackend → nvidia", v.BackendKind == "nvidia");
        v.Engine = " ArcInt ";
        v.EngineBackend = "INTEL";
        Check("实例归一: Engine/EngineBackend", v.EngineKind == "arcint" && v.BackendKind == "intel");
        v.Engine = " NInfer ";
        Check("旧配置 ninfer → EngineKind 兜底 llama", v.EngineKind == "llama");

        var rec = new LlamaScanRecord();
        Check("旧扫描记录无 Engine → null(按 llama 处理)", rec.Engine == null);
        Check("扫描记录可携带引擎归类",
            new LlamaScanRecord { Engine = "arcint" }.Engine == "arcint");
    }

    /// <summary>
    /// llama_params.yml 结构冒烟：不引 YamlDotNet（SmokeTests 只编纯 BCL 源），
    /// 用行级正则把 flag/组/引用关系扫一遍，挡住缩进错、引用悬空这类"启动即报错"的坏配置。
    /// </summary>
    private static void TestParamSchemaYml()
    {
        Console.WriteLine("[ParamSchemaYml] 参数表结构（flag 唯一/组/引用可解析）");
        string? dir = AppContext.BaseDirectory;
        string? ymlPath = null;
        for (int i = 0; i < 10 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            string cand = Path.Combine(dir!, "LlamaDSH_Launcher_CS", "Resources", "llama_params.yml");
            if (File.Exists(cand)) { ymlPath = cand; break; }
        }
        if (ymlPath == null) { Check("定位到 llama_params.yml", false); return; }
        Check("定位到 llama_params.yml", true);

        var flags = new List<string>();
        var groups = new List<string>();
        var aliases = new List<string>();
        var paramGroups = new Dictionary<string, string>();
        var references = new List<(string From, string To)>();
        int schema = 0;
        string? currentFlag = null;
        string? refSection = null;
        foreach (string raw in File.ReadAllLines(ymlPath))
        {
            string line = raw.TrimEnd();
            var mf = System.Text.RegularExpressions.Regex.Match(line, "^  - flag: (\\S+)");
            if (mf.Success)
            {
                currentFlag = mf.Groups[1].Value;
                flags.Add(currentFlag);
                refSection = null;
                continue;
            }
            var mg = System.Text.RegularExpressions.Regex.Match(line, "^  - \\{id: ([^,}]+),");
            if (mg.Success) { groups.Add(mg.Groups[1].Value.Trim()); continue; }
            // meta 段在首个 - flag: 之前, schema 解析必须放在 currentFlag 守卫之前
            var ms = System.Text.RegularExpressions.Regex.Match(line, "^  schema: (\\d+)");
            if (ms.Success) { schema = int.Parse(ms.Groups[1].Value); continue; }
            if (currentFlag == null) continue;
            var mgroup = System.Text.RegularExpressions.Regex.Match(line, "^    group: (\\S+)");
            if (mgroup.Success) { paramGroups[currentFlag] = mgroup.Groups[1].Value; continue; }
            var mal = System.Text.RegularExpressions.Regex.Match(line, "^    aliases: \\[(.*?)\\]");
            if (mal.Success) { aliases.AddRange(mal.Groups[1].Value.Split(',').Select(a => a.Trim()).Where(a => a.Length > 0)); continue; }
            var msec = System.Text.RegularExpressions.Regex.Match(line, "^    (requires|conflicts|implies|suggests):");
            if (msec.Success)
            {
                refSection = msec.Groups[1].Value;
                string inline = line.Substring(msec.Index + msec.Length).Trim();
                if (inline.StartsWith("[") && inline.EndsWith("]"))
                {
                    foreach (string item in inline.Trim('[', ']').Split(','))
                    {
                        string t = item.Trim();
                        if (t.Length > 0) references.Add((currentFlag, t));
                    }
                    refSection = null;
                }
                continue;
            }
            if (refSection != null)
            {
                var mref = System.Text.RegularExpressions.Regex.Match(line, "^      - (?:\\{flag: )?([^,},\\s]+)");
                if (mref.Success) references.Add((currentFlag, mref.Groups[1].Value));
                else if (line.Length > 0 && !line.StartsWith("      -")) refSection = null;
                continue;
            }
        }

        Check("meta.schema >= 13（对齐 b12774 轮）", schema >= 13, schema.ToString());
        Check("参数量 >= 248", flags.Count >= 248, flags.Count.ToString());
        var dup = flags.GroupBy(f => f).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Check("flag 无重复", dup.Count == 0, string.Join(",", dup));
        var knownNames = flags.Concat(aliases).ToHashSet();
        var badGroup = paramGroups.Where(kv => !groups.Contains(kv.Value)).Select(kv => kv.Key + "→" + kv.Value).ToList();
        Check("每个参数的 group 已定义", badGroup.Count == 0, string.Join(";", badGroup));
        var badRef = references.Where(r => !knownNames.Contains(r.To)).Select(r => r.From + "→" + r.To).ToList();
        Check("requires/conflicts/implies/suggests 引用可解析", badRef.Count == 0, string.Join(";", badRef));
    }

    /// <summary>
    /// 层4½ 血缘闸（2026-12-01 另一台机实测放行）：变体名声明已知 fork 家族（prism-bNNNN…）
    /// 而登记仓库为官方时必须被识别——此前纯按记录推导把官方包喂进了 fork 目录。
    /// 同时不得误伤描述性官方名（llama.cpp-vulkan-b12110 等）。
    /// </summary>
    private static void TestForkFamilyNames()
    {
        Console.WriteLine("[ForkFamily] 已知 fork 家族名推导（层4½）");
        Check("prism-b12232-sycl → prism-",
            LlamaLineage.ForkFamilyPrefixFromName("prism-b12232-sycl") == "prism-");
        Check("llama-prism-b12232 → prism-（目录回填同款形态）",
            LlamaLineage.ForkFamilyPrefixFromName("llama-prism-b12232") == "prism-");
        Check("Prism-B12232 大小写不敏感 → prism-",
            LlamaLineage.ForkFamilyPrefixFromName("Prism-B12232") == "prism-");
        Check("llama.cpp-vulkan-b12110 不误伤（描述性官方名）",
            LlamaLineage.ForkFamilyPrefixFromName("llama.cpp-vulkan-b12110") == null);
        Check("llama-b12774 不误伤（纯官方形态）",
            LlamaLineage.ForkFamilyPrefixFromName("llama-b12774") == null);
        Check("suprism-b12232 不误伤（家族词必须独立成段）",
            LlamaLineage.ForkFamilyPrefixFromName("suprism-b12232") == null);
        Check("prismml-b12232 不误伤（prism 后必须紧跟 -bNNNN）",
            LlamaLineage.ForkFamilyPrefixFromName("prismml-b12232") == null);
        Check("空/null → null",
            LlamaLineage.ForkFamilyPrefixFromName(null) == null
            && LlamaLineage.ForkFamilyPrefixFromName("") == null);

        Console.WriteLine("[LlamaLineage] 官方仓库判定（层4½ 闸门条件）");
        Check("null/空串/空白 → 官方(默认仓库语义)",
            LlamaLineage.IsOfficialRepo(null) && LlamaLineage.IsOfficialRepo("") && LlamaLineage.IsOfficialRepo("  "));
        Check("官方仓库大小写/空白不敏感",
            LlamaLineage.IsOfficialRepo("GGML-ORG/Llama.Cpp") && LlamaLineage.IsOfficialRepo(" ggml-org/llama.cpp "));
        Check("fork 仓库不判官方",
            !LlamaLineage.IsOfficialRepo("dgalli1/llama.cpp") && !LlamaLineage.IsOfficialRepo("PrismML/llama.cpp"));
        Check("KnownForkFamilies 只读视图可见 prism",
            LlamaLineage.KnownForkFamilies.Count == 1 && LlamaLineage.KnownForkFamilies[0] == "prism");
    }

    private static void TestProcLiveness()
    {
        Console.WriteLine("[ProcLiveness] 进程对象脱钩后的判定");
        int self = Environment.ProcessId;
        Check("自己的 PID 判活", LlamaDSH_Launcher.ProcLiveness.PidAlive(self));
        Check("不存在的 PID 判不活且不抛", !LlamaDSH_Launcher.ProcLiveness.PidAlive(int.MaxValue - 1));
        Check("PID 复用防护: 启动时刻对不上判不活",
            !LlamaDSH_Launcher.ProcLiveness.PidAlive(self, DateTime.Now.AddDays(-5)));

        Process? p = null;
        try
        {
            p = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 3")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine("  跳过(启动 cmd 失败): " + ex.Message);
            return;
        }
        if (p == null)
        {
            Console.WriteLine("  跳过(cmd 返回 null)");
            return;
        }
        bool exited = p.WaitForExit(5000);
        Check("进程退出后 Alive 为假", exited && !LlamaDSH_Launcher.ProcLiveness.Alive(p), "exited=" + exited);
        LlamaDSH_Launcher.ProcLiveness.SafeDispose(p);
        Check("Alive(null) 为假", !LlamaDSH_Launcher.ProcLiveness.Alive(null));
        Check("Dispose 之后 Alive 仍为假且不抛", !LlamaDSH_Launcher.ProcLiveness.Alive(p));
        LlamaDSH_Launcher.ProcLiveness.SafeDispose(p); // 重复释放不该抛
        Check("重复 SafeDispose 不抛", true);
    }

    /// <summary>
    /// 插件文本里“上游已改名的 DSH 包”引用的重放规则（兼容审计与一键修复共用同一份，
    /// 所以报告处数与实际改一处数不会分叉）。实测事故：DSH 0.2.3-alpha.3 把
    /// @deepseek-ai/dsh-tool-executor-ptc 改名 dsh-tool-registry-ptc（preset 行 id 同步改），
    /// 社区 preset 不跟改 → 那一行永不 start → 该 preset 的每次新建会话被拒（agent-preset/invalid）。
    /// </summary>
    private static void TestDshPluginRename()
    {
        Console.WriteLine("[DshPluginRename] 上游改名引用重放");
        const string Old = "tool-executor-ptc";
        const string New = "tool-registry-ptc";

        string yml = "rows:\r\n  - id: " + Old + "\r\n    package: \"@deepseek-ai/dsh-" + Old + "\"\r\n  - id: ptc-runtime\r\n";
        string r1 = DshPluginRename.Rename(yml, "agent.cordis.yml", Old, New, out int n1);
        Check("preset 行 id + 包名各改一处", n1 == 2, "n=" + n1);
        Check("行 id 已改名", r1.Contains("  - id: " + New), r1);
        Check("包名同步改名(dsh- 前缀由子串命中保留)", r1.Contains("@deepseek-ai/dsh-" + New), r1);
        Check("无关行不动(ptc-runtime)", r1.Contains("  - id: ptc-runtime"));
        Check("全文不再有旧名", !r1.Contains(Old), r1);
        Check("CRLF 与行尾原样保留", r1.Contains("\r\n") && r1.EndsWith("ptc-runtime\r\n", StringComparison.Ordinal),
            r1.Replace("\r", "<CR>").Replace("\n", "<LF>"));

        string r2 = DshPluginRename.Rename(r1, "agent.cordis.yml", Old, New, out int n2);
        Check("重放后再跑 0 命中(幂等)", n2 == 0, "n=" + n2);
        Check("0 命中返回原串实例(调用方据此不写盘)", ReferenceEquals(r2, r1));

        // 上游 preset 的说明注释里本来就写着旧行名：整行注释不算命中，否则修好的插件永远挂 Error
        string commented = "# 上游把 " + Old + " 改名\r\n  - id: " + Old + " # 原名 " + Old + "\r\n";
        string r3 = DshPluginRename.Rename(commented, "agent.cordis.yml", Old, New, out int n3);
        Check("yaml 整行注释不算命中且原样保留", r3.StartsWith("# 上游把 " + Old + " 改名\r\n"), r3);
        Check("真声明带尾注仍改(尾注里的旧名一并跟上)", n3 == 2 && r3.Contains("  - id: " + New + " # 原名 " + New), "n=" + n3);

        string js = "// the " + Old + " row is toggled here\nconst k = \"" + Old + "\";\n/* " + Old + " */\n * " + Old + "\n";
        string r4 = DshPluginRename.Rename(js, "tool-catalog.mjs", Old, New, out int n4);
        Check("js/ts 只有生效代码算命中", n4 == 1 && r4.Contains("const k = \"" + New + "\";"), "n=" + n4 + " | " + r4);
        Check("行注释/块注释/JSDoc 文字原样不动",
            r4.Contains("// the " + Old + " row is toggled here") && r4.Contains("/* " + Old + " */") && r4.Contains(" * " + Old), r4);

        // 头工补丁的说明行会引用旧名：跳过含标记的行，规则才幂等（该行不是注释开头，注释规则挡不住）
        string patched = "const k = 1; // [llamadsh-compat] 上游把 " + Old + " 改名为 " + New + "\n"
            + "if (row === \"" + Old + "\") return;\n";
        string r5 = DshPluginRename.Rename(patched, "index.js", Old, New, out int n5);
        Check("含补丁标记的行不动", r5.Contains("// [llamadsh-compat] 上游把 " + Old), r5);
        Check("同文件其余行仍重放", n5 == 1 && r5.Contains("if (row === \"" + New + "\")"), "n=" + n5);

        // 路径式用法是插件给“别人家的包”打补丁的入口路径，改名等于把补丁指向另一个包 → 刻意不动
        string pathish = "const t = require('@deepseek-ai/dsh-" + Old + "/lib/index.js');";
        string r6 = DshPluginRename.Rename(pathish, "core.js", Old, New, out int n6);
        Check("紧跟 / 的路径式用法不动", n6 == 0 && ReferenceEquals(r6, pathish), "n=" + n6);

        string twice = "a " + Old + " b " + Old + " c";
        string r7 = DshPluginRename.Rename(twice, "x.ts", Old, New, out int n7);
        Check("一行多处全改", n7 == 2 && !r7.Contains(Old), "n=" + n7);
        Check("无尾换行的文本不新增换行", !r7.EndsWith("\n", StringComparison.Ordinal), r7);

        Check("未知扩展名不认注释(宁多报不漏报)",
            DshPluginRename.Rename("# " + Old, "notes.txt", Old, New, out int n8) == "# " + New && n8 == 1, "n=" + n8);
        Check("空文本原样返回且不抛", DshPluginRename.Rename("", "a.yml", Old, New, out int n9) == "" && n9 == 0);
        Check("新旧同名不改写", ReferenceEquals(DshPluginRename.Rename(twice, "a.ts", Old, Old, out int n10), twice) && n10 == 0);

        // 名字边界：旧名只是更长标识符的一段时不是同一个名字，不能顺手改掉别家包
        string foreign = "const p = \"@acme/some-" + Old + "\";\nconst q = \"my" + Old + "\";\n";
        string r11 = DshPluginRename.Rename(foreign, "index.js", Old, New, out int n11);
        Check("第三方包名以旧名收尾不误改", n11 == 0 && ReferenceEquals(r11, foreign), "n=" + n11);

        string longer = "const v = \"" + Old + "-v2\";\nconst w = \"@scope/dsh-" + Old + "\";\nconst u = \"" + Old + "\";\n";
        string r12 = DshPluginRename.Rename(longer, "index.ts", Old, New, out int n12);
        Check("紧跟 - 的更长 id 不改(宁可少改)", r12.Contains("\"" + Old + "-v2\""), r12);
        Check("无作用域的 dsh- 包名仍改", r12.Contains("@scope/dsh-" + New) && r12.Contains("\"" + New + "\";"), r12);
        Check("边界规则只挡真正越界处", n12 == 2, "n=" + n12);

        string atStart = Old + " 出现在行首\n";
        string r13 = DshPluginRename.Rename(atStart, "a.yml", Old, New, out int n13);
        Check("行首的旧名改(左边界=行首也合法)", n13 == 1 && r13.StartsWith(New + " 出现在行首"), "n=" + n13);

        // 12-02/12-03 purge core.js 写坏事故回归：两行命中之间夹无命中的行时，旧实现把无命中行
        // 攒进共享 StringBuilder 且从不清空，下一个命中行把「文件前段副本 + 自己」整行写出
        // （305,903 B / 第 3145 行 112,155 字符垃圾 / 行数不变），插件直接 SyntaxError。
        string spaced = "line1 nohit\r\nline2 " + Old + " hit\r\nline3 nohit\r\nline4 " + Old + " hit\r\nline5 nohit\r\n";
        string r14 = DshPluginRename.Rename(spaced, "core.js", Old, New, out int n14);
        string[] a14 = spaced.Split('\n');
        string[] b14 = r14.Split('\n');
        Check("命中间夹无命中行: 行数守恒", b14.Length == a14.Length, a14.Length + "->" + b14.Length);
        Check("命中间夹无命中行: 命中数正确", n14 == 2, "n=" + n14);
        Check("命中间夹无命中行: 无命中行逐字节原样",
            b14[0] == a14[0] && b14[2] == a14[2] && b14[4] == a14[4] && r14.EndsWith("\r\n", StringComparison.Ordinal),
            r14.Replace("\r", "<CR>").Replace("\n", "<LF>"));
        Check("命中间夹无命中行: 命中行只差 token",
            b14[1] == "line2 " + New + " hit\r" && b14[3] == "line4 " + New + " hit\r",
            r14.Replace("\r", "<CR>").Replace("\n", "<LF>"));
        Check("命中间夹无命中行: 重放幂等(0 命中返回原串实例)",
            ReferenceEquals(DshPluginRename.Rename(r14, "core.js", Old, New, out int n15), r14) && n15 == 0, "n=" + n15);

        // 写前守恒校验（修复路径的最后一道闸）：输出只允许差在 token 替换上
        Check("守恒校验: 正常替换放行", DshPluginRename.VerifyReplacement(spaced, r14, Old, New));
        string corrupt = "line1 nohit\r\nline2 " + New + " hit\r\nline3 nohit\r\n"
            + "line1 nohit\rline4 " + New + " hit\r\nline5 nohit\r\n"; // 旧 bug 形态: 前段副本塞进命中行, 行内裸 CR
        Check("守恒校验: 前段副本式写坏被拒", !DshPluginRename.VerifyReplacement(spaced, corrupt, Old, New));
        Check("守恒校验: 行数变化被拒",
            !DshPluginRename.VerifyReplacement(spaced, spaced + "extra\r\n", Old, New));
        Check("守恒校验: 空入参被拒", !DshPluginRename.VerifyReplacement(null, r14, Old, New)
            && !DshPluginRename.VerifyReplacement(spaced, r14, "", New));
        Check("守恒校验: 被跳过的路径式出现两侧对称放行",
            DshPluginRename.VerifyReplacement(
                "require('@deepseek-ai/dsh-" + Old + "/lib')\r\nrow==" + Old + "\r\n",
                "require('@deepseek-ai/dsh-" + Old + "/lib')\r\nrow==" + New + "\r\n", Old, New));
    }

    /// <summary>
    /// 活体接管决策表（12-03：DSH 内自主重启 → 面板丢失进程控制）。决策口径的核心是
    /// 「身份没核实不接 + 停止抑制窗口不接 + 同一 pid 不动」——停止按钮连着 KillProcessTree，
    /// 决策错就是误杀。
    /// </summary>
    private static void TestLiveTakeover()
    {
        Console.WriteLine("[LiveTakeover] 活体接管决策");
        // DSH: 跟踪对象活着, 端口属主换人
        Check("DSH重接: 换人+已核实 → 接",
            LiveTakeover.DshShouldRetake(trackerAlive: true, trackedPid: 100, portOwnerPid: 200, portOwnerVerified: true, suppressed: false));
        Check("DSH重接: 同一 pid(没换人) → 不动",
            !LiveTakeover.DshShouldRetake(true, 100, 100, true, false));
        Check("DSH重接: 身份没核实(PID 复用防护) → 不接",
            !LiveTakeover.DshShouldRetake(true, 100, 200, false, false));
        Check("DSH重接: 停止抑制窗口内 → 不接(不与收尾抢跑)",
            !LiveTakeover.DshShouldRetake(true, 100, 200, true, suppressed: true));
        Check("DSH重接: 跟踪对象已死 → 这条不管(收尾流程另有处置)",
            !LiveTakeover.DshShouldRetake(trackerAlive: false, 100, 200, true, false));

        // DSH: 面板没账时的外部实例收编
        Check("DSH收编: 没账+无壳+已核实 → 接",
            LiveTakeover.DshShouldAdoptExternal(true, shellUp: false, false, 200, true));
        Check("DSH收编: 壳在跑 → 不收(host 归壳管)",
            !LiveTakeover.DshShouldAdoptExternal(true, true, false, 200, true));
        Check("DSH收编: 抑制窗口 → 不收",
            !LiveTakeover.DshShouldAdoptExternal(true, false, true, 200, true));
        Check("DSH收编: 已有账 → 不重复收",
            !LiveTakeover.DshShouldAdoptExternal(false, false, false, 200, true));
        Check("DSH收编: 未核实 → 不收",
            !LiveTakeover.DshShouldAdoptExternal(true, false, false, 200, false));

        // llama: 面板没账时的活体接管 / 进程死后的再接管
        Check("llama接管: 没账+端口属主是 llama-server → 接",
            LiveTakeover.LlamaShouldAdopt(true, false, 300, true));
        Check("llama接管: 抑制窗口(刚点过停止) → 不接",
            !LiveTakeover.LlamaShouldAdopt(true, true, 300, true));
        Check("llama接管: 端口属主不是 llama(PID 复用防护) → 不接",
            !LiveTakeover.LlamaShouldAdopt(true, false, 300, false));
        Check("llama重接: 死 pid≠端口属主且是 llama → 接",
            LiveTakeover.LlamaShouldRetakeAfterExit(400, 300, true));
        Check("llama重接: 死 pid 就是端口属主(陈旧探测) → 不接",
            !LiveTakeover.LlamaShouldRetakeAfterExit(300, 300, true));
        Check("llama重接: 端口空 → 不接",
            !LiveTakeover.LlamaShouldRetakeAfterExit(400, null, false));
    }

    private static void TestAgentApiHttp()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("  SKIP  AgentApi HTTP(非 Windows 跳过)");
            return;
        }
        string tmp = Path.Combine(Path.GetTempPath(), "dsh_agent_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        LlamaDSH_Launcher.AppLog.SetLogDirForTests(tmp);
        try
        {
            int port = 47000 + (DateTime.Now.Millisecond % 2000);
            Environment.SetEnvironmentVariable("LLAMADSH_AGENT_PORT", port.ToString());
            Environment.SetEnvironmentVariable("LLAMADSH_AGENT_TOKEN", "testtoken123");
            AgentApi api = new AgentApi();
            api.RegisterGet("ping", delegate { return "{\"ok\":true}"; });
            api.RegisterGet("whoami", delegate { return "{\"ok\":true,\"who\":\"test\"}"; });
            api.RegisterPost("echo", delegate (string body)
            {
                return System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = true, ["got"] = body });
            });
            bool started = api.Start(out string? fail);
            Check("AgentApi 监听启动", started, fail);
            if (!started)
            {
                return;
            }
            try
            {
                Check("agent.json 落盘(供 cli 读)", File.Exists(api.ConfigFile));
                using HttpClient hc = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                string r = hc.GetStringAsync("http://127.0.0.1:" + port + "/api/ping").GetAwaiter().GetResult();
                Check("ping 免 token", r.Contains("\"ok\":true"));
                HttpResponseMessage resp = hc.GetAsync("http://127.0.0.1:" + port + "/api/whoami").GetAwaiter().GetResult();
                Check("无 token → 401", (int)resp.StatusCode == 401);
                hc.DefaultRequestHeaders.TryAddWithoutValidation("X-Auth", "testtoken123");
                r = hc.GetStringAsync("http://127.0.0.1:" + port + "/api/whoami").GetAwaiter().GetResult();
                Check("带 token 取回数据", r.Contains("test"));
                HttpResponseMessage pr = hc.PostAsync("http://127.0.0.1:" + port + "/api/echo",
                    new StringContent("{\"x\":1}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                string prBody = pr.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                bool gotEcho = false;
                try
                {
                    using System.Text.Json.JsonDocument pd = System.Text.Json.JsonDocument.Parse(prBody);
                    gotEcho = pd.RootElement.TryGetProperty("got", out System.Text.Json.JsonElement g)
                        && g.GetString() == "{\"x\":1}";
                }
                catch { }
                Check("POST 体原样透传给处理器", gotEcho, prBody);
                HttpResponseMessage nf = hc.GetAsync("http://127.0.0.1:" + port + "/api/nope").GetAwaiter().GetResult();
                string nfBody = nf.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                Check("未知端点 404 带端点清单", (int)nf.StatusCode == 404 && nfBody.Contains("endpoints"));
                // 以前是"超过 262144 就截断后继续解析"：大 config 会被静默改成残缺内容
                HttpResponseMessage big = hc.PostAsync("http://127.0.0.1:" + port + "/api/echo",
                    new StringContent(new string('x', 300000), Encoding.UTF8, "text/plain")).GetAwaiter().GetResult();
                Check("超大请求体 → 413(不截断解析)", (int)big.StatusCode == 413, ((int)big.StatusCode).ToString());
                // DNS 重绑定防护: 连接进得来但 Host 不是环回 → 必须被拒(400)
                using (System.Net.Sockets.TcpClient tc = new System.Net.Sockets.TcpClient())
                {
                    tc.Connect("127.0.0.1", port);
                    using (Stream sk = tc.GetStream())
                    {
                        byte[] req = Encoding.ASCII.GetBytes("GET /api/ping HTTP/1.1\r\nHost: evil.example:" + port + "\r\nConnection: close\r\n\r\n");
                        sk.Write(req, 0, req.Length);
                        sk.Flush();
                        using StreamReader sr = new StreamReader(sk);
                        string? statusLine = sr.ReadLine();
                        Check("Host 非环回被拒", statusLine != null && statusLine.Contains("400"), statusLine ?? "(无响应)");
                    }
                }
            }
            finally
            {
                api.Stop();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLAMADSH_AGENT_PORT", null);
            Environment.SetEnvironmentVariable("LLAMADSH_AGENT_TOKEN", null);
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
