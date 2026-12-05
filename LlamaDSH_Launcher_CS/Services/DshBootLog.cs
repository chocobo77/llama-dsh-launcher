using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// DSH web 启动令牌横幅的解析(移植 Linux core.parse_dsh_boot_web_url)。
/// 横幅形态 `dsh web: http://127.0.0.1:3080/?token=&lt;43 字符&gt;`: 令牌是 per-process 随机值、
/// 只存内存, 唯一落盘处就是 boot log(启动器拉起的 DSH 的 stdout 重定向目标)里的这行横幅。
/// dsh 原生支持 `GET /?token=…` → 303 + Set-Cookie, 把这行 URL 拿去开浏览器就能越过
/// "连接到此 Host" 登录墙(新浏览器/清 cookie 的会话尤其需要)。这是 dsh 自己的凭据投递方式,
/// 不是绕过它的信任栅栏; 令牌只用于本机回环打开, 且绝不写进 run.log/UI/agent 响应
/// (取用方见 MainWindow.DshWebUrl; 日志侧的脱敏见 AppLog.Redact)。
/// </summary>
public static class DshBootLog
{
        /// <summary>反向按块读: 每块字节数。boot log 是 DSH stdout 的重定向目标, 长跑会话可达几十 MB,
        /// 整份读进内存只为一条 ~100 字节的横幅不划算。</summary>
        private const int TailChunk = 65536;

        /// <summary>相邻块重叠字节(横幅行长远小于它, 拼接后跨块横幅不会被截断)。</summary>
        private const int TailOverlap = 4096;

        /// <summary>`dsh web: &lt;URL&gt;` 横幅。只认带 token= 的(裸横幅不算, 调用方据此回退裸 URL)。</summary>
        private static readonly Regex Banner = new Regex(@"dsh web:\s*(https?://\S+)", RegexOptions.Compiled);

        /// <summary>
        /// 从 boot log **尾部反向**取最后一条 `dsh web: &lt;带 token 的 URL&gt;`; 取不到(或横幅不带
        /// token)返回 null。取最后一条: DSH 自主重启(fd 被新进程继承时)会再写一条新令牌横幅,
        /// 末尾那条才属于当前进程。按块从尾往前扫、命中即停: 首个命中块里的最后一条 = 全文最新横幅。
        /// 文件读不到/为空一律 null(调用方回退裸 URL, 与修前行为相同)。
        /// </summary>
        public static string? ParseLastWebUrl(string? path)
        {
                if (string.IsNullOrWhiteSpace(path))
                {
                        return null;
                }
                string? url = null;
                try
                {
                        // FileShare.ReadWrite: 文件正被 DSH(经 cmd 重定向)追加写, 尾随线程也在读
                        using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        long pos = fs.Length;
                        byte[] front = Array.Empty<byte>();  // 紧邻当前块之后的前若干字节(跨块横幅靠它拼接)
                        while (pos > 0 && url == null)
                        {
                                int step = (int)Math.Min(TailChunk, pos);
                                pos -= step;
                                fs.Seek(pos, SeekOrigin.Begin);
                                byte[] buf = new byte[step];
                                int got = 0;
                                while (got < step)
                                {
                                        int n = fs.Read(buf, got, step - got);
                                        if (n <= 0)
                                        {
                                                break;
                                        }
                                        got += n;
                                }
                                if (got < step)
                                {
                                        Array.Resize(ref buf, got);
                                }
                                // 文件序拼接: 当前块在前、上一轮扫过的重叠字节在后(反向扫时先扫的块在文件序里靠后)
                                byte[] data = new byte[buf.Length + front.Length];
                                Buffer.BlockCopy(buf, 0, data, 0, buf.Length);
                                Buffer.BlockCopy(front, 0, data, buf.Length, front.Length);
                                string text = Encoding.UTF8.GetString(data);
                                foreach (Match m in Banner.Matches(text))
                                {
                                        url = m.Groups[1].Value;  // 从尾扫起: 首个命中块里的最后一条 = 全文最新横幅
                                }
                                int keep = Math.Min(TailOverlap, data.Length);
                                front = new byte[keep];
                                Buffer.BlockCopy(data, 0, front, 0, keep);
                        }
                }
                catch
                {
                        return null;
                }
                if (string.IsNullOrEmpty(url))
                {
                        return null;
                }
                return url.Contains("token=", StringComparison.Ordinal) ? url : null;
        }
}