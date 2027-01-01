using System.Text.Json;
using System.Text.Json.Serialization;

namespace DaemonSleeper.Core.Models;

public sealed record SuiteProfile
{
    private readonly IReadOnlyList<string> _windowTriggerProcesses = [];

    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public bool DefaultEnabled { get; init; } = true;
    public string? UiWarning { get; init; }
    public IReadOnlyList<string> DetectServices { get; init; } = [];
    public IReadOnlyList<string> DetectPaths { get; init; } = [];
    public required IReadOnlyList<TriggerProcessSpec> TriggerProcesses { get; init; }
    public IReadOnlyList<string> WindowTriggerProcesses
    {
        get => _windowTriggerProcesses;
        init => _windowTriggerProcesses = value ?? [];
    }
    public required IReadOnlyList<ManagedServiceSpec> ManagedServices { get; init; }
    public required IReadOnlyList<ManagedProcessSpec> ManagedProcesses { get; init; }
    public int CooldownSeconds { get; init; } = 60;
    public int? RespawnGraceSeconds { get; init; }
}

[JsonConverter(typeof(TriggerProcessSpecJsonConverter))]
public sealed record TriggerProcessSpec
{
    public required string ExecutableName { get; init; }
    public string? PathContains { get; init; }
}

public sealed record ManagedServiceSpec
{
    public required string Name { get; init; }
    public bool StartOnWake { get; init; }
}

[JsonConverter(typeof(ManagedProcessSpecJsonConverter))]
public sealed record ManagedProcessSpec
{
    public required string ExecutableName { get; init; }
    public bool RequireIoIdle { get; init; }
    public string? PathContains { get; init; }
}

public sealed class TriggerProcessSpecJsonConverter : JsonConverter<TriggerProcessSpec>
{
    public override TriggerProcessSpec Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? exe = reader.GetString();
            if (string.IsNullOrWhiteSpace(exe))
            {
                throw new JsonException("Trigger process executable name cannot be empty.");
            }

            return new TriggerProcessSpec { ExecutableName = exe };
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Expected string or object for {nameof(TriggerProcessSpec)}.");
        }

        string? executableName = null;
        string? pathContains = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (string.IsNullOrWhiteSpace(executableName))
                {
                    throw new JsonException($"Missing required 'executableName' on {nameof(TriggerProcessSpec)}.");
                }

                return new TriggerProcessSpec
                {
                    ExecutableName = executableName,
                    PathContains = string.IsNullOrWhiteSpace(pathContains) ? null : pathContains
                };
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException($"Unexpected token '{reader.TokenType}' in {nameof(TriggerProcessSpec)}.");
            }

            string? propName = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException($"Unexpected end of JSON in {nameof(TriggerProcessSpec)}.");
            }

            if (string.Equals(propName, "executableName", StringComparison.OrdinalIgnoreCase))
            {
                executableName = ManagedProcessSpecJsonConverter.ReadOptionalString(ref reader, "executableName");
            }
            else if (string.Equals(propName, "pathContains", StringComparison.OrdinalIgnoreCase))
            {
                pathContains = ManagedProcessSpecJsonConverter.ReadOptionalString(ref reader, "pathContains");
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException($"Unterminated object for {nameof(TriggerProcessSpec)}.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        TriggerProcessSpec value,
        JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (string.IsNullOrWhiteSpace(value.PathContains))
        {
            writer.WriteStringValue(value.ExecutableName);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("executableName", value.ExecutableName);
        writer.WriteString("pathContains", value.PathContains);
        writer.WriteEndObject();
    }
}

public sealed class ManagedProcessSpecJsonConverter : JsonConverter<ManagedProcessSpec>
{
    public override ManagedProcessSpec Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? exe = reader.GetString();
            if (string.IsNullOrWhiteSpace(exe))
            {
                throw new JsonException("Managed process executable name cannot be empty.");
            }

            return new ManagedProcessSpec { ExecutableName = exe, RequireIoIdle = false };
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Expected string or object for {nameof(ManagedProcessSpec)}.");
        }

        string? executableName = null;
        bool requireIoIdle = false;
        string? pathContains = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (string.IsNullOrWhiteSpace(executableName))
                {
                    throw new JsonException($"Missing required 'executableName' on {nameof(ManagedProcessSpec)}.");
                }

                return new ManagedProcessSpec
                {
                    ExecutableName = executableName,
                    RequireIoIdle = requireIoIdle,
                    PathContains = string.IsNullOrWhiteSpace(pathContains) ? null : pathContains
                };
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException($"Unexpected token '{reader.TokenType}' in {nameof(ManagedProcessSpec)}.");
            }

            string? propName = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException($"Unexpected end of JSON in {nameof(ManagedProcessSpec)}.");
            }

            if (string.Equals(propName, "executableName", StringComparison.OrdinalIgnoreCase))
            {
                executableName = ReadOptionalString(ref reader, "executableName");
            }
            else if (string.Equals(propName, "requireIoIdle", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    throw new JsonException("Property 'requireIoIdle' must be a boolean.");
                }

                requireIoIdle = reader.GetBoolean();
            }
            else if (string.Equals(propName, "pathContains", StringComparison.OrdinalIgnoreCase))
            {
                pathContains = ReadOptionalString(ref reader, "pathContains");
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException($"Unterminated object for {nameof(ManagedProcessSpec)}.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        ManagedProcessSpec value,
        JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(value);

        writer.WriteStartObject();
        writer.WriteString("executableName", value.ExecutableName);
        writer.WriteBoolean("requireIoIdle", value.RequireIoIdle);
        if (!string.IsNullOrWhiteSpace(value.PathContains))
        {
            writer.WriteString("pathContains", value.PathContains);
        }

        writer.WriteEndObject();
    }

    internal static string? ReadOptionalString(ref Utf8JsonReader reader, string propertyName)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Property '{propertyName}' must be a string.");
        }

        return reader.GetString();
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<ServiceStartMode>))]
public enum ServiceStartMode
{
    Unknown = 0,
    Automatic = 2,
    AutomaticDelayedStart = 102,
    Manual = 3,
    Disabled = 4
}

public sealed record ServiceBaselineEntry
{
    public required string ServiceName { get; init; }
    public required ServiceStartMode OriginalStartType { get; init; }
    public required bool OriginalDelayedAutostart { get; init; }
    public required DateTimeOffset CapturedUtc { get; init; }
}

public sealed record BaselineSnapshot
{
    public int SchemaVersion { get; init; } = 1;
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public Dictionary<string, ServiceBaselineEntry> Services { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record DaemonSettings
{
    public int SchemaVersion { get; init; } = 1;
    public Dictionary<string, bool> ProfileEnabledOverrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
