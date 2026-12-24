using System.Text.Json;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Serialization;

namespace DaemonSleeper.Core.State;

public sealed class BaselineStore
{
    private readonly Lock _gate = new();

    public BaselineStore(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? DefaultPath : filePath;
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

        byte[] utf8 = File.ReadAllBytes(FilePath);
        BaselineSnapshot? parsed = JsonSerializer.Deserialize(utf8, DaemonJsonContext.Default.BaselineSnapshot);
        if (parsed is null)
        {
            throw new InvalidDataException($"Baseline store at '{FilePath}' could not be deserialized.");
        }

        return new BaselineSnapshot
        {
            SchemaVersion = parsed.SchemaVersion,
            CreatedUtc = parsed.CreatedUtc,
            Services = new Dictionary<string, ServiceBaselineEntry>(
                parsed.Services,
                StringComparer.OrdinalIgnoreCase)
        };
    }

    private void SaveAtomicUnsafe(BaselineSnapshot snapshot)
    {
        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = FilePath + ".tmp";
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(snapshot, DaemonJsonContext.Default.BaselineSnapshot);

        using (var fs = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            options: FileOptions.WriteThrough))
        {
            fs.Write(utf8);
            fs.Flush(flushToDisk: true);
        }

        File.Move(tempPath, FilePath, overwrite: true);
    }
}
