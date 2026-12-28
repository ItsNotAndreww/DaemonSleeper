using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Serialization;

namespace DaemonSleeper.Core.State;

public sealed class SettingsStore
{
    private readonly Lock _gate = new();
    private readonly bool _enforcePrivilegedSecurity;

    public SettingsStore(string? filePath = null, bool enforcePrivilegedSecurity = false)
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
            "settings.json");

    public string FilePath { get; }

    public bool Exists => File.Exists(FilePath);

    public DaemonSettings Load()
    {
        lock (_gate)
        {
            return LoadUnsafe();
        }
    }

    public bool IsProfileEnabled(string profileId, bool defaultEnabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);

        lock (_gate)
        {
            DaemonSettings settings = LoadUnsafe();
            return settings.ProfileEnabledOverrides.TryGetValue(profileId, out bool enabled)
                ? enabled
                : defaultEnabled;
        }
    }

    public void SetProfileEnabled(string profileId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);

        lock (_gate)
        {
            DaemonSettings settings = LoadForMutationUnsafe();
            settings.ProfileEnabledOverrides[profileId] = enabled;
            SaveAtomicUnsafe(settings);
        }
    }

    public void SetProfilesEnabled(IEnumerable<string> profileIds, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(profileIds);

        lock (_gate)
        {
            DaemonSettings settings = LoadForMutationUnsafe();
            bool any = false;
            foreach (string profileId in profileIds)
            {
                if (string.IsNullOrWhiteSpace(profileId))
                {
                    continue;
                }

                settings.ProfileEnabledOverrides[profileId] = enabled;
                any = true;
            }

            if (any)
            {
                SaveAtomicUnsafe(settings);
            }
        }
    }

    private DaemonSettings LoadForMutationUnsafe()
    {
        try
        {
            return LoadUnsafe();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            QuarantineOrRemoveBadFileUnsafe();
            return new DaemonSettings();
        }
    }

    private void QuarantineOrRemoveBadFileUnsafe()
    {
        if (!File.Exists(FilePath))
        {
            return;
        }

        try
        {
            var fileInfo = new FileInfo(FilePath);
            if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                File.Delete(FilePath);
                return;
            }

            if (_enforcePrivilegedSecurity)
            {
                FileSecurity sec = fileInfo.GetAccessControl(AccessControlSections.Owner);
                if (!StorageSecurity.IsPrivilegedOwnerSid(sec.GetOwner(typeof(SecurityIdentifier))))
                {
                    File.Delete(FilePath);
                    return;
                }
            }

            string corruptPath = $"{FilePath}.corrupt";
            File.Move(FilePath, corruptPath, overwrite: true);
        }
        catch
        {
            // Best-effort quarantine; SaveAtomicUnsafe will overwrite atomically.
        }
    }

    private DaemonSettings LoadUnsafe()
    {
        if (!File.Exists(FilePath))
        {
            return new DaemonSettings();
        }

        if (_enforcePrivilegedSecurity)
        {
            StorageSecurity.VerifyPrivilegedFile(FilePath);
        }

        byte[] utf8 = File.ReadAllBytes(FilePath);
        DaemonSettings? parsed = DaemonJsonContext.DeserializeUtf8(utf8, DaemonJsonContext.Default.DaemonSettings);
        if (parsed is null)
        {
            throw new InvalidDataException($"Settings store at '{FilePath}' could not be deserialized.");
        }

        var overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (parsed.ProfileEnabledOverrides is not null)
        {
            foreach (KeyValuePair<string, bool> kv in parsed.ProfileEnabledOverrides)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    overrides[kv.Key] = kv.Value;
                }
            }
        }

        return new DaemonSettings
        {
            SchemaVersion = parsed.SchemaVersion,
            ProfileEnabledOverrides = overrides
        };
    }

    private void SaveAtomicUnsafe(DaemonSettings settings)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(settings, DaemonJsonContext.Default.DaemonSettings);
        StorageSecurity.WriteAtomicUtf8(FilePath, utf8, _enforcePrivilegedSecurity);
    }
}
