using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Models;

namespace DaemonSleeper.Core.Safety;

public readonly record struct ProfileValidationResult(
    bool IsValid,
    SuiteProfile? SanitizedProfile,
    string? Error,
    IReadOnlyList<string> BlockedDeniedServices,
    IReadOnlyList<string> BlockedDeniedProcesses);

public static class ProfileValidator
{
    public const int MinRespawnGraceSeconds = 5;
    public const int MaxRespawnGraceSeconds = 300;

    public static ProfileValidationResult ValidateAndSanitize(SuiteProfile? profile)
    {
        if (profile is null || !IpcRequestValidator.IsValidProfileId(profile.Id))
        {
            return Invalid("Profile is missing a valid id.");
        }

        if (string.IsNullOrWhiteSpace(profile.DisplayName))
        {
            return Invalid($"Profile '{profile.Id}' is missing a displayName.");
        }

        if (profile.RespawnGraceSeconds is int respawnGraceSeconds &&
            (respawnGraceSeconds < MinRespawnGraceSeconds || respawnGraceSeconds > MaxRespawnGraceSeconds))
        {
            return Invalid(
                $"Profile '{profile.Id}' respawnGraceSeconds ({respawnGraceSeconds}) must be between {MinRespawnGraceSeconds} and {MaxRespawnGraceSeconds}.");
        }

        IReadOnlyList<TriggerProcessSpec> triggers = profile.TriggerProcesses ?? [];
        IReadOnlyList<string> windowTriggers = profile.WindowTriggerProcesses ?? [];
        if (triggers.Count == 0 && windowTriggers.Count == 0)
        {
            return Invalid($"Profile '{profile.Id}' must declare at least one trigger process or window trigger process.");
        }

        if (profile.ManagedServices is null || profile.ManagedProcesses is null)
        {
            return Invalid($"Profile '{profile.Id}' must declare managedServices and managedProcesses lists.");
        }

        var triggerBasenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TriggerProcessSpec trigger in triggers)
        {
            if (trigger is null || string.IsNullOrWhiteSpace(trigger.ExecutableName))
            {
                return Invalid($"Profile '{profile.Id}' contains an empty trigger process entry.");
            }

            triggerBasenames.Add(ExtractBasename(trigger.ExecutableName));
        }

        foreach (string windowTrigger in windowTriggers)
        {
            if (!IpcRequestValidator.IsValidExecutableName(windowTrigger))
            {
                return Invalid($"Profile '{profile.Id}' contains an invalid windowTriggerProcesses entry.");
            }
        }

        List<string> overlaps = [];
        foreach (ManagedProcessSpec proc in profile.ManagedProcesses)
        {
            if (proc is null || string.IsNullOrWhiteSpace(proc.ExecutableName))
            {
                return Invalid($"Profile '{profile.Id}' contains an empty managed process entry.");
            }

            string basename = ExtractBasename(proc.ExecutableName);
            if (triggerBasenames.Contains(basename))
            {
                overlaps.Add(proc.ExecutableName);
            }
        }

        if (overlaps.Count > 0)
        {
            string joined = string.Join(", ", overlaps.Distinct(StringComparer.OrdinalIgnoreCase));
            return Invalid(
                $"Profile '{profile.Id}' violates disjointness invariant: [{joined}] appear in both triggerProcesses and managedProcesses.");
        }

        List<ManagedServiceSpec> safeServices = [];
        List<string> blockedServices = [];
        foreach (ManagedServiceSpec svc in profile.ManagedServices)
        {
            if (svc is null || string.IsNullOrWhiteSpace(svc.Name))
            {
                return Invalid($"Profile '{profile.Id}' contains an empty managed service entry.");
            }

            if (ImmutableDenyList.IsDenied(svc.Name))
            {
                blockedServices.Add(svc.Name);
                continue;
            }

            safeServices.Add(svc);
        }

        List<ManagedProcessSpec> safeProcesses = [];
        List<string> blockedProcesses = [];
        foreach (ManagedProcessSpec proc in profile.ManagedProcesses)
        {
            if (ImmutableDenyList.IsDenied(proc.ExecutableName))
            {
                blockedProcesses.Add(proc.ExecutableName);
                continue;
            }

            safeProcesses.Add(proc);
        }

        SuiteProfile sanitized = profile with
        {
            DetectServices = profile.DetectServices ?? [],
            DetectPaths = profile.DetectPaths ?? [],
            TriggerProcesses = triggers,
            WindowTriggerProcesses = windowTriggers,
            ManagedServices = safeServices,
            ManagedProcesses = safeProcesses
        };

        return new ProfileValidationResult(
            IsValid: true,
            SanitizedProfile: sanitized,
            Error: null,
            BlockedDeniedServices: blockedServices,
            BlockedDeniedProcesses: blockedProcesses);
    }

    private static string ExtractBasename(string nameOrPath)
    {
        ReadOnlySpan<char> span = nameOrPath.AsSpan().Trim();
        int lastSep = span.LastIndexOfAny('\\', '/');
        return lastSep >= 0 ? span[(lastSep + 1)..].ToString() : span.ToString();
    }

    private static ProfileValidationResult Invalid(string error) =>
        new(false, null, error, [], []);
}

public static class ProcessMatcher
{
    public static bool Matches(
        string expectedExecutableName,
        string? pathContains,
        string candidateExecutableName,
        Func<string?> resolveFullImagePath)
    {
        if (string.IsNullOrWhiteSpace(expectedExecutableName) ||
            string.IsNullOrWhiteSpace(candidateExecutableName))
        {
            return false;
        }

        if (!candidateExecutableName.Equals(expectedExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(pathContains))
        {
            return true;
        }

        ArgumentNullException.ThrowIfNull(resolveFullImagePath);
        string? fullPath = resolveFullImagePath();
        return MatchesPathContains(fullPath, pathContains);
    }

    public static bool MatchesPathContains(string? fullImagePath, string? pathContains)
    {
        if (string.IsNullOrWhiteSpace(pathContains))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(fullImagePath))
        {
            return false;
        }

        return fullImagePath.Contains(pathContains, StringComparison.OrdinalIgnoreCase);
    }
}
