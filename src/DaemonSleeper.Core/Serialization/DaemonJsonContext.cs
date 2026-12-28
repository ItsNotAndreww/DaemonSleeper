using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Models;

namespace DaemonSleeper.Core.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(SuiteProfile))]
[JsonSerializable(typeof(BaselineSnapshot))]
[JsonSerializable(typeof(DaemonSettings))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(ServiceStatusSnapshot))]
[JsonSerializable(typeof(ProfileStatusDto))]
[JsonSerializable(typeof(RestoreAllResult))]
public partial class DaemonJsonContext : JsonSerializerContext
{
    public static DaemonJsonContext Compact { get; } = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    });

    public static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> utf8)
    {
        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        return utf8.StartsWith(bom) ? utf8[bom.Length..] : utf8;
    }

    public static T? DeserializeUtf8<T>(ReadOnlySpan<byte> utf8, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(StripUtf8Bom(utf8), typeInfo);
}
