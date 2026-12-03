using System;
using System.Text.Json;

namespace LlamaDSH_Launcher.Services;

/// <summary>
/// llama/start 请求体里 confirm 字段的解析（契约 §1.2 need_confirm 语义，与 Linux 侧
/// api_llama_start 对齐）：
///   confirm 缺省/false        → 未确认：agent 路径遇到确认项不弹窗，回 need_confirm；
///   confirm:true              → 快捷形态，全量自动确认；
///   confirm:{done:true}       → 同上；{skip_checks:true} 与 done 等价（Linux 用 or 判定）；
///   confirm:{outtype:"q8_0"}  → safetensors→GGUF 转换的输出精度（默认 f16）。
/// 与 Linux 相同的宽松口径：字段值按 truthy 解读（非布尔不报 400），形态怪异只当"未确认"，
/// 绝不因解析失败拒绝整个请求——参数错误才归 400，确认语义宽容。
/// 独立成纯函数供 SmokeTests 钉住。
/// </summary>
public static class AgentConfirm
{
	public const string DefaultOuttype = "f16";

	/// <summary>解析请求体 JSON（可为 null/空串/非法 JSON——一律按"未确认"处理）。</summary>
	public static (bool Done, string Outtype) Parse(string? bodyJson)
	{
		if (string.IsNullOrWhiteSpace(bodyJson))
		{
			return (false, DefaultOuttype);
		}
		try
		{
			using JsonDocument doc = JsonDocument.Parse(bodyJson);
			if (doc.RootElement.ValueKind != JsonValueKind.Object
				|| !doc.RootElement.TryGetProperty("confirm", out JsonElement c)
				|| c.ValueKind == JsonValueKind.Null)
			{
				return (false, DefaultOuttype);
			}
			bool done = false;
			string outtype = DefaultOuttype;
			if (c.ValueKind == JsonValueKind.True)
			{
				done = true; // confirm:true 快捷形态
			}
			else if (c.ValueKind == JsonValueKind.Object)
			{
				done = Truthy(c, "done") || Truthy(c, "skip_checks");
				if (c.TryGetProperty("outtype", out JsonElement o) && o.ValueKind == JsonValueKind.String)
				{
					string v = (o.GetString() ?? "").Trim().ToLowerInvariant();
					if (v == "f16" || v == "q8_0")
					{
						outtype = v;
					}
				}
			}
			return (done, outtype);
		}
		catch (JsonException)
		{
			return (false, DefaultOuttype);
		}
		catch (Exception)
		{
			return (false, DefaultOuttype);
		}
	}

	/// <summary>JS/Python 式 truthy：true/非零/非空串为真；false/null/0/""为假。</summary>
	private static bool Truthy(JsonElement obj, string prop)
	{
		if (!obj.TryGetProperty(prop, out JsonElement v))
		{
			return false;
		}
		switch (v.ValueKind)
		{
		case JsonValueKind.True:
			return true;
		case JsonValueKind.False:
		case JsonValueKind.Null:
			return false;
		case JsonValueKind.Number:
			return v.TryGetDouble(out double d) && d != 0.0;
		case JsonValueKind.String:
			return !string.IsNullOrEmpty(v.GetString());
		default:
			return false;
		}
	}
}
