using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yaya.Core.Monitoring;

/// <summary>读取结果；上层据此决定是否提示升级或备份坏文件。</summary>
public enum RulesFileStatus { Success, InvalidJson, UnsupportedVersion }

/// <summary>只返回规则、版本及丢弃数，不包含原始文件内容或异常信息。</summary>
public sealed record RulesFileDecodeResult(RulesFileStatus Status, int? Version,
    IReadOnlyList<CategoryRule> Rules, int DroppedCount = 0);

/// <summary>v1 用户规则文件的纯文本编解码；磁盘操作与告警由 App 负责。</summary>
public static class RulesFileCodec
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    // 规则先保留为原始 JSON，避免读取高版本文件时套用旧规则结构。
    private sealed record Envelope(int Version = CurrentVersion, JsonElement Rules = default);
    private sealed record RuleFields(string? Id, JsonElement Target, JsonElement Match, string? Value,
        JsonElement Category, bool? BrowserOnly, bool? Enabled);

    /// <summary>先检查版本，再按文件顺序读取 v1 规则，交给既有清洗逻辑处理。</summary>
    public static RulesFileDecodeResult Decode(string json)
    {
        try
        {
            var file = JsonSerializer.Deserialize<Envelope>(json, Options);
            if (file is null) // 与旧读取器一致：JSON 字面量 null 表示空规则。
                return new(RulesFileStatus.Success, null, Array.Empty<CategoryRule>());
            if (file.Version > CurrentVersion)
                return new(RulesFileStatus.UnsupportedVersion, file.Version, Array.Empty<CategoryRule>());
            if (file.Rules.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return new(RulesFileStatus.Success, file.Version, Array.Empty<CategoryRule>());
            if (file.Rules.ValueKind != JsonValueKind.Array)
                return InvalidFile();

            var decoded = file.Rules.EnumerateArray().Select(ReadRule).OfType<CategoryRule>();
            var rules = AppRules.Sanitize(decoded);
            return new(RulesFileStatus.Success, file.Version, rules, file.Rules.GetArrayLength() - rules.Count);
        }
        catch (JsonException)
        {
            return InvalidFile();
        }
    }

    private static RulesFileDecodeResult InvalidFile() => new(RulesFileStatus.InvalidJson, null, Array.Empty<CategoryRule>());

    private static CategoryRule? ReadRule(JsonElement element)
    {
        var fields = element.Deserialize<RuleFields>(Options) ?? throw new JsonException();
        if (ReadEnum<RuleTarget>(fields.Target) is not { } target ||
            ReadEnum<RuleMatch>(fields.Match) is not { } match ||
            ReadEnum<RuleCategory>(fields.Category) is not { } category)
            return null;
        return new(fields.Id ?? string.Empty, target, match, fields.Value ?? string.Empty, category,
            fields.BrowserOnly ?? target == RuleTarget.Title, fields.Enabled ?? true);
    }

    private static T? ReadEnum<T>(JsonElement element) where T : struct, Enum
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return default(T); // 与 v1 的 DTO 一致：缺失的枚举字段取零值。
        }

        try
        {
            return element.Deserialize<T>(Options);
        }
        catch (JsonException)
        {
            return null; // 枚举字段无效只影响这条规则，不把整份文档当成坏文件。
        }
    }

    /// <summary>写入 v1 约定的七个规则字段（不导出派生属性），保持输入顺序。</summary>
    public static string Encode(IReadOnlyList<CategoryRule> rules) => JsonSerializer.Serialize(new
    {
        version = CurrentVersion,
        rules = rules.Select(r => new { r.Id, r.Target, r.Match, r.Value, r.Category, r.BrowserOnly, r.Enabled }),
    }, Options);
}
