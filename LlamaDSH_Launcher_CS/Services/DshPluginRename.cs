using System;
using System.IO;
using System.Text;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// 第三方插件文件里“DSH 上游包改名”的重放规则（纯文本层，零依赖，可离线单测）。
/// DshCompatService 的审计与修复共用同一份规则，因此“报告里几处”与“实际改几处”不会分叉。
/// 背景：上游把包改名（如 0.2.3-alpha.3 的 @deepseek-ai/dsh-tool-executor-ptc →
/// dsh-tool-registry-ptc，preset 行 id 同步改），社区 preset 不跟改时那一行永不分纤维，
/// DSH 的 preset 审计判 failed → 该 preset 的每次新建会话都被拒（never started）。
/// </summary>
public static class DshPluginRename
{
        /// <summary>本机补丁标记：说明行里会引用被改名的旧名，检测与改写都跳过含该标记的行，
        /// 规则因此幂等（已经打过头工补丁的插件不会永远复现同一条目）。</summary>
        public const string CompatPatchMarker = "llamadsh-compat";

        /// <summary>旧名只出现在注释/文档文字里（改了不影响运行，不改也不出问题）：
        /// yaml 认整行以 `#` 开头，js/ts 家族认 `//`、`/*`、`*`（含 JSDoc 续行）。
        /// 只认“整行以注释符开头”的形态——`- id: 旧名 # 说明` 这种真声明带尾注仍要改。
        /// 不做这一步的后果：上游 preset 的说明注释里本来就写着旧行名，审计会把它当成
        /// “preset 声明写旧名”报 Error（实测 liangshen 的 agent.cordis.yml:13/220 与
        /// tool-catalog.mjs:14/851 全是注释），本机已修好的插件被反复误报。</summary>
        private static bool IsProseLine(string file, string line)
        {
                int i = 0;
                while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
                {
                        i++;
                }
                if (i >= line.Length)
                {
                        return false;
                }
                string ext = string.IsNullOrEmpty(file) ? "" : Path.GetExtension(file);
                if (ext.Equals(".yml", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase))
                {
                        return line[i] == '#';
                }
                if (ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".cjs", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mjs", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mts", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".cts", StringComparison.OrdinalIgnoreCase))
                {
                        if (line[i] == '*')
                        {
                                return true;
                        }
                        return line[i] == '/' && i + 1 < line.Length && (line[i + 1] == '/' || line[i + 1] == '*');
                }
                return false; // 未知扩展名：宁可多报也不漏报
        }

        /// <summary>名字里的字符：旧名两侧是这些字符时说明它只是更长标识符的一段（不是同一个名字）。</summary>
        private static bool IsNameChar(char c)
        {
                return char.IsLetterOrDigit(c) || c == '_';
        }

        /// <summary>pos 处的 oldToken 是不是那个包/行 id 本身（而不是别人家标识符的尾巴）。
        /// 需要这一道：token 是纯子串替换，否则 `@foo/some-tool-executor-ptc` 之类同尾名的
        /// 第三方包会被顺手改掉。左边界例外 `dsh-`：包名形如 `@deepseek-ai/dsh-tool-executor-ptc`，
        /// 旧名前面正好是 `-`（子串替换正好保住 `dsh-` 前缀，所以这里是放行而不是拒绝）。</summary>
        private static bool IsOwnNameOccurrence(string line, int pos)
        {
                if (pos > 0)
                {
                        char prev = line[pos - 1];
                        if (IsNameChar(prev))
                        {
                                return false;
                        }
                        if (prev == '-' && (pos < 4
                                || !line.Substring(pos - 4, 4).Equals("dsh-", StringComparison.OrdinalIgnoreCase)))
                        {
                                return false;
                        }
                }
                return true;
        }

        /// <summary>把 line 里所有 oldToken 换成 newToken，追加进 sb 并返回替换数。
        /// 两处刻意不动：① 后面紧跟 `/` 的出现（如 `@deepseek-ai/dsh-tool-executor-ptc/lib/index.js`）——
        /// 那是插件给“别人家的包”打的补丁入口路径，改名等于把补丁指向另一个包，语义未必兼容；
        /// ② 名字边界不成立的出现（见 <see cref="IsOwnNameOccurrence"/>），以及后面紧跟 `-` 的
        /// （那是另一个更长的 id，如 `tool-executor-ptc-v2`，不确定是否同步改名，宁可少改）。</summary>
        private static int ReplaceInLine(StringBuilder sb, string line, string oldToken, string newToken)
        {
                int n = 0;
                int at = 0;
                while (true)
                {
                        int pos = line.IndexOf(oldToken, at, StringComparison.Ordinal);
                        if (pos < 0)
                        {
                                break;
                        }
                        int after = pos + oldToken.Length;
                        bool skip = (after < line.Length && (line[after] == '/' || line[after] == '-'))
                                || !IsOwnNameOccurrence(line, pos);
                        if (skip)
                        {
                                sb.Append(line, at, after - at);
                                at = after;
                                continue;
                        }
                        sb.Append(line, at, pos - at);
                        sb.Append(newToken);
                        n++;
                        at = after;
                }
                sb.Append(line, at, line.Length - at);
                return n;
        }

        /// <summary>逐行替换 oldToken → newToken（<paramref name="file"/> 只为判注释语法）：
        /// 跳过含补丁标记 <see cref="CompatPatchMarker"/> 的行与纯注释行（见 <see cref="IsProseLine"/>）、
        /// 跳过路径式用法与名字边界不成立的出现；按 '\n' 拆分再拼回，完整保留原有 CRLF/LF 与文件尾（不新增尾换行）。
        /// 无命中时返回原串实例，调用方据此判断“文件没动过”。</summary>
        public static string Rename(string text, string file, string oldToken, string newToken, out int count)
        {
                count = 0;
                if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(oldToken)
                        || string.IsNullOrEmpty(newToken) || oldToken == newToken)
                {
                        return text;
                }
                string[] parts = text.Split('\n');
                StringBuilder sb = new();
                for (int i = 0; i < parts.Length; i++)
                {
                        if (parts[i].Contains(CompatPatchMarker, StringComparison.Ordinal)
                                || IsProseLine(file, parts[i]))
                        {
                                continue; // 已重放过 / 只是文档文字：保证幂等且不惊改上游注释
                        }
                        int n = ReplaceInLine(sb, parts[i], oldToken, newToken);
                        if (n > 0)
                        {
                                parts[i] = sb.ToString();
                                sb.Clear();
                                count += n;
                        }
                }
                return count == 0 ? text : string.Join("\n", parts);
        }
}
