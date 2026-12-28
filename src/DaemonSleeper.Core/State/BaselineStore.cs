using System.Text.Json;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Serialization;

namespace DaemonSleeper.Core.State;

public sealed class BaselineStore
{
    private readonly Lock _gate = new();
    private readonly bool _enforcePrivilegedSecurity;

    public BaselineStore(string? filePath = null, bool enforcePrivilegedSecurity = false)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? DefaultPath : filePath;
        _enforcePrivilegedSecurity = enforcePrivilegedSecurity;
    }

    public void EnsureSecureDirectory()
    {
        lock (_gate)
        {
            string? directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                StorageSecurity.EnsureDirectory(directory, _enforcePrivilegedSecurity);
            }
        }
    }

    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DaemonSleeper",
            "baseline.json");

    public string FilePath { get; }

    public bool Exists => File.Exists(FilePath);

    public BaselineSnapshot Load()
    {
        lock (_gate)
        {
            return LoadUnsafe();
        }
    }

    public bool RecordIfAbsent(
        string serviceName,
        ServiceStartMode originalStartType,
        bool originalDelayedAutostart,
        DateTimeOffset? capturedUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        lock (_gate)
        {
            BaselineSnapshot snapshot = LoadUnsafe();
            if (snapshot.Services.ContainsKey(serviceName))
            {
                return false;
            }

            snapshot.Services[serviceName] = new ServiceBaselineEntry
            {
                ServiceName = serviceName,
                OriginalStartType = originalStartType,
                OriginalDelayedAutostart = originalDelayedAutostart,
                CapturedUtc = capturedUtc ?? DateTimeOffset.UtcNow
            };

            SaveAtomicUnsafe(snapshot);
            return true;
        }
    }

    private BaselineSnapshot LoadUnsafe()
    {
        if (!File.Exists(FilePath))
        {
            return new BaselineSnapshot();
        }

        if (_enforcePrivilegedSecurity)
        {
            StorageSecurity.VerifyPrivilegedFile(FilePath);
        }

        byte[] utf8 = File.ReadAllBytes(FilePath);
        BaselineSnapshot? parsed = DaemonJsonContext.DeserializeUtf8(utf8, DaemonJsonContext.Default.BaselineSnapshot);
        if (parsed is null)
        {
            throw new InvalidDataException($"Baseline store at '{FilePath}' could not be deserialized.");
        }

        var services = new Dictionary<string, ServiceBaselineEntry>(StringComparer.OrdinalIgnoreCase);
        if (parsed.Services is not null)
        {
            foreach (KeyValuePair<string, ServiceBaselineEntry> kv in parsed.Services)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                {
                    services[kv.Key] = kv.Value;
                }
            }
        }

        return new BaselineSnapshot
        {
            SchemaVersion = parsed.SchemaVersion,
            CreatedUtc = parsed.CreatedUtc,
            Services = services
        };
    }

    private void SaveAtomicUnsafe(BaselineSnapshot snapshot)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(snapshot, DaemonJsonContext.Default.BaselineSnapshot);
        StorageSecurity.WriteAtomicUtf8(FilePath, utf8, _enforcePrivilegedSecurity);
    }
}
