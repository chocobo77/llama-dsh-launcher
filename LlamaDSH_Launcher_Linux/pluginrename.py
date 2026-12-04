# -*- coding: utf-8 -*-
"""第三方插件文件里「DSH 上游包改名」的重放规则(纯文本层, 零依赖, selftest 直测)。

C# 端 Services/DshPluginRename.cs 的 Python 复刻, 两边共用同一套 selftest 用例。
背景: 上游把包改名(如 0.2.3-alpha.3 的 @deepseek-ai/dsh-tool-executor-ptc →
dsh-tool-registry-ptc, preset 行 id 同步改), 社区 preset 不跟改时那一行永不分纤维,
DSH 的 preset 审计判 failed → 该 preset 的每次新建会话都被拒(never started)。

audit(审计)与 repair(修复)必须共用同一份规则, 因此「报告里几处」与「实际改几处」
不会分叉 —— 这是 2026-12-03 事故定下的硬约束。

写盘前的守恒校验(verify_replacement)是最后一道闸: 输出与输入只允许差在
old → new 的 token 替换上。有这道闸, 改名重放最坏情况是拒绝写盘,
而不是把插件静默写死(12-02/12-03 purge core.js 被写成 305KB 垂直垃圾的事故)。
"""
import os

# 本机补丁标记: 说明行里会引用被改名的旧名, 检测与改写都跳过含该标记的行,
# 规则因此幂等(已经打过工补丁的插件不会永远复现同一条目)。
COMPAT_PATCH_MARKER = "llamadsh-compat"


def is_prose_line(file, line):
    """旧名只出现在注释/文档文字里(改了不影响运行, 不改也不出问题)。

    yaml 认整行以 ``#`` 开头, js/ts 家族认 ``//``、``/*``、``*``(含 JSDoc 续行)。
    只认「整行以注释符开头」的形态 —— ``- id: 旧名 # 说明`` 这种真声明带尾注仍要改。
    不做这一步的后果: 上游 preset 的说明注释里本来就写着旧行名, 审计会把它当成
    「preset 声明写旧名」报 Error(实测 liangshen 的 agent.cordis.yml:13/220 与
    tool-catalog.mjs:14/851 全是注释), 本机已修好的插件被反复误报。
    未知扩展名返回 False: 宁可多报也不漏报。
    """
    i = 0
    while i < len(line) and line[i] in (" ", "\t"):
        i += 1
    if i >= len(line):
        return False
    ext = os.path.splitext(file or "")[1].lower()
    if ext in (".yml", ".yaml"):
        return line[i] == "#"
    if ext in (".js", ".cjs", ".mjs", ".ts", ".mts", ".cts"):
        if line[i] == "*":
            return True
        return line[i] == "/" and i + 1 < len(line) and line[i + 1] in ("/", "*")
    return False


def _is_name_char(c):
    return c.isalnum() or c == "_"


def _is_own_name_occurrence(line, pos):
    """pos 处的 oldToken 是不是那个包/行 id 本身(而不是别人家标识符的尾巴)。

    需要这一道: token 是纯子串替换, 否则 ``@foo/some-tool-executor-ptc`` 之类同尾名的
    第三方包会被顺手改掉。左边界例外 ``dsh-``: 包名形如 ``@deepseek-ai/dsh-tool-executor-ptc``,
    旧名前面正好是 ``-``(子串替换正好保住 dsh- 前缀, 所以这里是放行而不是拒绝)。
    """
    if pos > 0:
        prev = line[pos - 1]
        if _is_name_char(prev):
            return False
        if prev == "-" and (pos < 4 or line[pos - 4:pos].lower() != "dsh-"):
            return False
    return True


def _replace_in_line(line, old_token, new_token):
    """把 line 里所有 oldToken 换成 newToken, 返回 (新行, 替换数)。

    两处刻意不动: ① 后面紧跟 ``/`` 的出现(如 ``@deepseek-ai/dsh-tool-executor-ptc/lib/index.js``)
    —— 那是插件给「别人家的包」打的补丁入口路径, 改名等于把补丁指向另一个包, 语义未必兼容;
    ② 名字边界不成立的出现(见 _is_own_name_occurrence), 以及后面紧跟 ``-`` 的
    (那是另一个更长的 id, 如 ``tool-executor-ptc-v2``, 不确定是否同步改名, 宁可少改)。
    """
    out = []
    n = 0
    at = 0
    lot = len(old_token)
    while True:
        pos = line.find(old_token, at)
        if pos < 0:
            break
        after = pos + lot
        skip = (after < len(line) and line[after] in ("/", "-")) \
            or not _is_own_name_occurrence(line, pos)
        if skip:
            out.append(line[at:after])
            at = after
            continue
        out.append(line[at:pos])
        out.append(new_token)
        n += 1
        at = after
    out.append(line[at:])
    return "".join(out), n


def rename(text, file, old_token, new_token):
    """逐行替换 oldToken → newToken, 返回 (文本, 命中数)。

    file 只为判注释语法。跳过含补丁标记的行与纯注释行(is_prose_line)、
    跳过路径式用法与名字边界不成立的出现; 按 '\\n' 拆分再拼回,
    完整保留原有 CRLF/LF 与文件尾(不新增尾换行)。
    无命中时返回原串对象, 调用方据此判断「文件没动过」(不写盘)。
    """
    count = 0
    if not text or not old_token or not new_token or old_token == new_token:
        return text, 0
    parts = text.split("\n")
    for idx, line in enumerate(parts):
        if COMPAT_PATCH_MARKER in line or is_prose_line(file, line):
            continue  # 已重放过 / 只是文档文字: 保证幂等且不惊改上游注释
        if old_token not in line:
            continue  # 本行无命中: 原样留在 parts 里
        new_line, n = _replace_in_line(line, old_token, new_token)
        parts[idx] = new_line
        count += n
    if count == 0:
        return text, 0
    return "\n".join(parts), count


def verify_replacement(original, replacement, old_token, new_token):
    """写盘前的守恒校验: 输出与输入只允许差在 oldToken → newToken 的替换上。

    判据: ①按 '\\n' 拆分行数相同; ②逐字符对齐走查 —— 字符相同则前进, 分歧处必须是
    「a 剩余以 oldToken 开头、b 剩余以 newToken 开头」的替换点。
    对改名规则刻意跳过的出现(路径式/名字边界)天然放行: 那些两侧逐字符相同。
    旧版「双侧抹 token 比残量」的判据在「同一文件既有真命中又有被跳过的路径式引用」时会误拒
    (输入侧把跳过的旧名也抹掉了)。
    替换点判定先于逐字符比较: 两个 token 有公共前缀(tool-)时, 等到字符分歧才判就晚了一步
    (指针已越过 token 开头, 「a 剩余以 oldToken 开头」不再成立)。
    """
    if original is None or replacement is None or not old_token or not new_token:
        return False
    if len(original.split("\n")) != len(replacement.split("\n")):
        return False
    i = j = 0
    lo, lr = len(original), len(replacement)
    lot, lnt = len(old_token), len(new_token)
    while i < lo:
        if j >= lr:
            return False
        if lo - i >= lot and lr - j >= lnt \
                and original.startswith(old_token, i) and replacement.startswith(new_token, j):
            i += lot
            j += lnt
            continue
        if original[i] == replacement[j]:
            i += 1
            j += 1
            continue
        return False
    return j == lr
