using System.Text.Json.Serialization;

namespace Mem;

/// <summary>
/// Source-generated JSON (item 25): every persisted/exported shape Mem
/// writes goes through this context instead of reflection, so trimming
/// or a renamed property cannot silently change the on-disk format.
/// Dictionary values are polymorphic, so every runtime type the
/// bridge/audit actually puts in them is registered below — an
/// unregistered type throws instead of silently changing shape
/// (verified against a scratch build before adopting this).
/// Request bodies from the bridge stay on JsonDocument (untrusted,
/// shape-checked field by field) — that is deliberate, not an omission.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(SettingsExport))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(List<Dictionary<string, object?>>))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<System.Text.Json.JsonElement>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
internal sealed partial class MemJsonContext : JsonSerializerContext
{
}

/// <summary>Settings export wrapper. Property names match the format
/// older Mem versions wrote, so old exports still import.</summary>
/// <summary>Compact twin for line-oriented output (audit JSONL and
/// bridge responses), where indentation would break the format.</summary>
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(List<Dictionary<string, object?>>))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<System.Text.Json.JsonElement>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
internal sealed partial class MemJsonCompactContext : JsonSerializerContext
{
}

internal sealed record SettingsExport(
    [property: JsonPropertyName("app")] string App,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("exportedAt")] string ExportedAt,
    [property: JsonPropertyName("settings")] AppSettings Settings,
    [property: JsonPropertyName("auditLog")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    List<string>? AuditLog);
