using System.Text.Json.Serialization;

namespace DaemonSleeper.Core.Models;

public sealed record SuiteProfile
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<string> TriggerExecutables { get; init; }
    public required IReadOnlyList<ManagedServiceSpec> ManagedServices { get; init; }
    public required IReadOnlyList<ManagedProcessSpec> ManagedProcesses { get; init; }
    public int CooldownSeconds { get; init; } = 60;
}

public sealed record ManagedServiceSpec
{
    public required string Name { get; init; }
    public bool StartOnWake { get; init; }
}

public sealed record ManagedProcessSpec
{
    public required string ExecutableName { get; init; }
    public bool RequireIoIdle { get; init; }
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
