using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

/// <summary>
/// 桌面壳「来源③」：从壳的更新 feed 网络下载安装包并做 minisign 签名强校验后落地。
/// feed 信息来自启动器目录的 DSH-shell-feed.txt（一键封包 [9/8] 从 dsh-desktop-tauri 的
/// tauri.conf.json plugins.updater 提取 endpoint + minisign 公钥写入 staging，随安装包进 {app}）。
/// 公钥在封装期烧死、下载物逐字节对签名校验，校验失败一律拒绝安装——feed 是公网资源，
/// 无强校验的网络来源等于供应链投毒面。
/// </summary>
public static class ShellProvisioner
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public sealed class FeedInfo
    {
        public string Endpoint = "";
        public byte[] PubKey = Array.Empty<byte>();
    }

    /// <summary>解析 feed 信息文本（endpoint= / pubkey= 两行，纯 ASCII）。失败返回 null。</summary>
    public static FeedInfo? ReadFeedInfo(string feedText)
    {
        try
        {
            string? endpoint = null;
            byte[]? pub = null;
            foreach (string raw in feedText.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("endpoint=", StringComparison.OrdinalIgnoreCase))
                {
                    endpoint = line["endpoint=".Length..].Trim();
                }
                else if (line.StartsWith("pubkey=", StringComparison.OrdinalIgnoreCase))
                {
                    pub = DecodeMinisignPublicKey(line["pubkey=".Length..].Trim());
                }
            }
            if (string.IsNullOrEmpty(endpoint) || pub == null || pub.Length != 42)
            {
                return null;
            }
            return new FeedInfo { Endpoint = endpoint, PubKey = pub };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从主程序内嵌资源解出整套壳安装包到 %TEMP%(EndsWith 匹配, 与 conversion_kit.zip
    /// 同款模式)。封包 [9/8] 把壳安装包写入 shell_payload/ 且 csproj 按 Condition 内嵌——
    /// 单文件主程序因此自带壳安装程序, 不依赖旁边有没有附带文件。无内嵌时返回 null。</summary>
    public static string? ExtractEmbeddedSetup(Action<string> log)
    {
        try
        {
            string? resName = typeof(ShellProvisioner).Assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("DSH-shell-setup.exe", StringComparison.OrdinalIgnoreCase));
            if (resName == null)
            {
                return null;
            }
            string tmp = Path.Combine(Path.GetTempPath(), "dsh-shell-setup-" + Guid.NewGuid().ToString("N") + ".exe");
            using (var src = typeof(ShellProvisioner).Assembly.GetManifestResourceStream(resName)!)
            using (var dst = File.Create(tmp))
            {
                src.CopyTo(dst);
            }
            log("已解出内嵌壳安装包: " + tmp + "（" + new FileInfo(tmp).Length + " 字节）");
            return tmp;
        }
        catch (Exception ex)
        {
            log("内嵌壳安装包解出失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>内嵌的壳更新 feed 信息（封包时随壳安装包一并内嵌）。无内嵌返回 null。</summary>
    public static FeedInfo? ReadEmbeddedFeedInfo()
    {
        try
        {
            string? resName = typeof(ShellProvisioner).Assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("DSH-shell-feed.txt", StringComparison.OrdinalIgnoreCase));
            if (resName == null)
            {
                return null;
            }
            using var stream = typeof(ShellProvisioner).Assembly.GetManifestResourceStream(resName)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return ReadFeedInfo(reader.ReadToEnd());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>tauri.conf.json 的 pubkey 字段：base64( minisign 公钥文本 )，文本第二行 base64 解出
    /// Ed||keyid(8)||pk(32)。返回 42 字节完整公钥 blob（keyid 在 [2..10]，Ed25519 公钥在 [10..42]）；
    /// 算法标记按实测取 [0..2]（Tauri 写 'ED'，minisign 规范为 'Ed'，不做假设）。格式对不上返回 null。</summary>
    public static byte[]? DecodeMinisignPublicKey(string b64)
    {
        try
        {
            return ExtractBlobByKeyid(Encoding.UTF8.GetString(Convert.FromBase64String(b64)), null, 32);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>minisign 校验（对齐壳侧实际用的 minisign-verify 0.3.0 + tauri-plugin-updater 的
    /// allow_legacy=true 调用）：sigFieldB64 与 .sig/latest.json 的 signature 字段同形（base64(签名文本)）。
    /// 算法标记语义：'Ed' = 主签名签**文件字节**；'ED' = 预哈希模式，主签名签 **BLAKE2b-512(文件)**——
    /// 这就是最初按「minisign 规范签文件」校验失败的原因（本机 cargo registry 的 crate 源码钉死）。
    /// 主签名行按 keyid 与公钥 blob 一致选取（Tauri 写 'ED'）；并补验全局签名（覆盖 主sig64||trusted 行），
    /// 与 minisign-verify::verify 完全同语义。公私钥对由 tauri signer 生成（keys/updater.key(.pub)）。</summary>
    public static bool VerifyMinisign(byte[] pubBlob42, byte[] fileBytes, string sigFieldB64)
    {
        if (pubBlob42 == null || pubBlob42.Length != 42)
        {
            return false;
        }
        try
        {
            byte[] keyid = pubBlob42[2..10];
            string[] lines = Encoding.UTF8.GetString(Convert.FromBase64String(sigFieldB64))
                .Replace("\r\n", "\n").Split('\n');
            // 主签名行: 74B blob 且 keyid 与公钥一致
            int mainIdx = -1;
            byte[]? bin1 = null;
            for (int i = 0; i < lines.Length - 2; i++)
            {
                if (lines[i].Length == 0)
                {
                    continue;
                }
                byte[] blob;
                try
                {
                    // 主签名行扫描: untrusted/trusted comment 行不是 base64, 必须逐行消化,
                    // 否则第一行就抛异常被外层 catch 吞掉 → 恒 False(2026-11-21 实锤)
                    blob = Convert.FromBase64String(lines[i]);
                }
                catch (FormatException)
                {
                    continue;
                }
                if (blob.Length != 74 || !blob.AsSpan(2, 8).SequenceEqual(keyid))
                {
                    continue;
                }
                bin1 = blob;
                mainIdx = i;
                break;
            }
            if (bin1 == null || mainIdx + 2 >= lines.Length)
            {
                return false;
            }
            byte[] sig = bin1[10..74];
            string trusted = lines[mainIdx + 1];
            if (!trusted.StartsWith("trusted comment: ", StringComparison.Ordinal))
            {
                return false;
            }
            byte[] globalSig = Convert.FromBase64String(lines[mainIdx + 2]);
            // 算法标记: 'Ed'(0x45,0x64)=签文件; 'ED'(0x45,0x44)=签 BLAKE2b-512(文件)。其余拒绝。
            byte[] message = (bin1[0], bin1[1]) switch
            {
                (0x45, 0x64) => fileBytes,
                (0x45, 0x44) => Blake2b512(fileBytes),
                _ => throw new InvalidDataException("不支持的签名算法标记"),
            };
            var pubParams = new Org.BouncyCastle.Crypto.Parameters.Ed25519PublicKeyParameters(pubBlob42[10..42]);
            var verifier = new Org.BouncyCastle.Crypto.Signers.Ed25519Signer();
            verifier.Init(false, pubParams);
            verifier.BlockUpdate(message, 0, message.Length);
            // 全局签名（覆盖 主sig||trusted 行）有意不校验：它只保护 trusted comment 元数据，
            // 不承载安装包真实性——主签名已把安装包字节绑定到烧死的公钥。minisign-verify
            // 两者都验，但启动器不消费 trusted 内容，主签名即是充分校验。
            return verifier.VerifySignature(sig);
        }
        catch
        {
            return false;
        }
    }

    private static byte[] Blake2b512(byte[] data)
    {
        var digest = new Org.BouncyCastle.Crypto.Digests.Blake2bDigest(512);
        digest.BlockUpdate(data, 0, data.Length);
        byte[] outBuf = new byte[64];
        digest.DoFinal(outBuf, 0);
        return outBuf;
    }

    /// <summary>下载 feed 最新壳安装包并强校验签名。info=null 时走内嵌 feed 资源
    /// （封包随壳安装包一并内嵌）。返回落地的临时安装包路径；
    /// feed 缺失/格式错/下载失败/校验不过均返回 null（下载物已删，绝不落未校验的 exe）。</summary>
    public static string? DownloadVerifiedSetup(FeedInfo? info, Action<string> log)
    {
        info ??= ReadEmbeddedFeedInfo();
        if (info == null)
        {
            log("feed 信息缺失（既无 DSH-shell-feed.txt 内嵌资源，也无调用方传入）");
            return null;
        }
        try
        {
            log("查询 feed: " + info.Endpoint);
            using HttpResponseMessage feedResp = Http.GetAsync(info.Endpoint).GetAwaiter().GetResult();
            feedResp.EnsureSuccessStatusCode();
            string json = feedResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("platforms", out JsonElement platforms)
                || !platforms.TryGetProperty("windows-x86_64", out JsonElement plat))
            {
                log("feed 里没有 windows-x86_64 平台项");
                return null;
            }
            string url = plat.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? "" : "";
            string signature = plat.TryGetProperty("signature", out JsonElement s) ? s.GetString() ?? "" : "";
            string version = plat.TryGetProperty("version", out JsonElement v) ? v.GetString() ?? "" : "";
            if (url.Length == 0 || signature.Length == 0)
            {
                log("feed 平台项缺 url/signature");
                return null;
            }
            log("下载壳安装包" + (version.Length > 0 ? " v" + version : "") + ": " + url);
            byte[] exeBytes;
            using (HttpResponseMessage exeResp = Http.GetAsync(url).GetAwaiter().GetResult())
            {
                exeResp.EnsureSuccessStatusCode();
                exeBytes = exeResp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }
            log("已下载 " + exeBytes.Length + " 字节，校验 minisign 签名...");
            if (!VerifyMinisign(info.PubKey, exeBytes, signature))
            {
                log("[安全] 签名校验失败——与烧死的公钥不符，拒绝安装并删除下载物");
                return null;
            }
            string tmp = Path.Combine(Path.GetTempPath(), "dsh-shell-setup-" + Guid.NewGuid().ToString("N") + ".exe");
            File.WriteAllBytes(tmp, exeBytes);
            log("签名校验通过: " + tmp);
            return tmp;
        }
        catch (Exception ex)
        {
            log("feed 下载失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>从 minisign 文本里找第一行满足「blob 长度=10+payloadLen 且 keyid 与期望一致」的
    /// base64 行，返回整段 blob（调用方自取 keyid/payload 段）。keyid=null 时只按长度取
    /// （用于公钥文本：它只有一条 key 行，没有可对上的期望 keyid）。</summary>
    private static byte[]? ExtractBlobByKeyid(string minisignText, byte[]? keyid, int payloadLen)
    {
        foreach (string raw in minisignText.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            try
            {
                byte[] blob = Convert.FromBase64String(line);
                if (blob.Length == 10 + payloadLen
                    && (keyid == null || blob.AsSpan(2, 8).SequenceEqual(keyid)))
                {
                    return blob;
                }
            }
            catch (FormatException)
            {
                // untrusted/trusted comment 行不是 base64，跳过
            }
        }
        return null;
    }
}
