using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;

namespace DaemonSleeper.Core.State;

public static class ProfileInstallationDetector
{
    private const string LocalAppDataPrefix = "%LocalAppData%\\";
    private const string AppDataPrefix = "%AppData%\\";

    private static readonly HashSet<string> SkippedUserProfileDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "All Users",
        "Default",
        "Default User",
        "Public"
    };

    public static bool IsInstalled(
        SuiteProfile profile,
        IServiceControlManager scm,
        bool hasRunningTriggerProcess,
        Func<string, bool>? pathExists = null,
        Func<IEnumerable<string>>? enumerateUserProfileDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(scm);

        if (hasRunningTriggerProcess)
        {
            return true;
        }

        var checkedServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ManagedServiceSpec svc in profile.ManagedServices)
        {
            if (string.IsNullOrWhiteSpace(svc.Name) || !checkedServices.Add(svc.Name))
            {
                continue;
            }

            if (ServiceExistsInScm(scm, svc.Name))
            {
                return true;
            }
        }

        if (profile.DetectServices is not null)
        {
            foreach (string svcName in profile.DetectServices)
            {
                if (string.IsNullOrWhiteSpace(svcName) || !checkedServices.Add(svcName))
                {
                    continue;
                }

                if (ServiceExistsInScm(scm, svcName))
                {
                    return true;
                }
            }
        }

        if (profile.DetectPaths is not null && profile.DetectPaths.Count > 0)
        {
            Func<string, bool> existsCheck = pathExists ?? DefaultPathExists;
            Func<IEnumerable<string>> userDirsProvider = enumerateUserProfileDirectories ?? DefaultEnumerateUserProfiles;

            foreach (string rawPath in profile.DetectPaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                if (DetectPathExists(rawPath, existsCheck, userDirsProvider))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ServiceExistsInScm(IServiceControlManager scm, string serviceName)
    {
        ServiceConfigInfo cfg = scm.QueryServiceConfig(serviceName);
        return cfg.Status is ServiceOperationStatus.Success or ServiceOperationStatus.AccessDenied;
    }

    private static bool DetectPathExists(
        string rawPath,
        Func<string, bool> pathExists,
        Func<IEnumerable<string>> enumerateUserProfileDirectories)
    {
        string expanded = Environment.ExpandEnvironmentVariables(rawPath);
        if (!expanded.Contains('%') && pathExists(expanded))
        {
            return true;
        }

        // When DaemonSleeper runs as LocalSystem, %LocalAppData% and %AppData% expand to
        // systemprofile rather than desktop users' profiles; also probe per-user profile roots.
        string? relativeUserSubpath = null;
        if (rawPath.StartsWith(LocalAppDataPrefix, StringComparison.OrdinalIgnoreCase))
        {
            relativeUserSubpath = Path.Combine("AppData", "Local", rawPath[LocalAppDataPrefix.Length..]);
        }
        else if (rawPath.StartsWith(AppDataPrefix, StringComparison.OrdinalIgnoreCase))
        {
            relativeUserSubpath = Path.Combine("AppData", "Roaming", rawPath[AppDataPrefix.Length..]);
        }

        if (relativeUserSubpath is null)
        {
            return false;
        }

        foreach (string userDir in enumerateUserProfileDirectories())
        {
            string candidate = Path.Combine(userDir, relativeUserSubpath);
            if (pathExists(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DefaultPathExists(string path)
    {
        try
        {
            return Path.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<string> DefaultEnumerateUserProfiles()
    {
        string? systemDrive = Environment.GetEnvironmentVariable("SystemDrive");
        string usersRoot = string.IsNullOrWhiteSpace(systemDrive)
            ? @"C:\Users"
            : Path.Combine(systemDrive + Path.DirectorySeparatorChar, "Users");

        string[] dirs;
        try
        {
            if (!Directory.Exists(usersRoot))
            {
                return [];
            }

            dirs = Directory.GetDirectories(usersRoot);
        }
        catch
        {
            return [];
        }

        List<string> results = new(dirs.Length);
        foreach (string dir in dirs)
        {
            string folderName = Path.GetFileName(dir);
            if (!string.IsNullOrEmpty(folderName) && !SkippedUserProfileDirs.Contains(folderName))
            {
                results.Add(dir);
            }
        }

        return results;
    }
}
