using System.Text.Json;
using System.Text.Json.Serialization;
using DaemonSleeper.Core.Models;

namespace DaemonSleeper.Core.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(SuiteProfile))]
[JsonSerializable(typeof(BaselineSnapshot))]
public partial class DaemonJsonContext : JsonSerializerContext;
