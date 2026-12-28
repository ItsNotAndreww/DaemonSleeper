using System.Security.AccessControl;
using System.Security.Principal;

namespace DaemonSleeper.Core.State;

internal static class StorageSecurity
{
    private static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier BuiltinAdminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier BuiltinUsersSid = new(WellKnownSidType.BuiltinUsersSid, null);

    internal static DirectorySecurity CreateAdminOnlyDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            LocalSystemSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            BuiltinAdminsSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            BuiltinUsersSid,
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    internal static bool IsPrivilegedOwnerSid(IdentityReference? owner) =>
        owner is SecurityIdentifier sid &&
        (sid.Equals(LocalSystemSid) || sid.Equals(BuiltinAdminsSid));

    internal static void EnsureDirectory(string directoryPath, bool hardenAcl)
    {
        if (string.IsNullOrEmpty(directoryPath))
        {
            return;
        }

        if (!hardenAcl)
        {
            Directory.CreateDirectory(directoryPath);
            return;
        }

        if (Directory.Exists(directoryPath))
        {
            var dirInfo = new DirectoryInfo(directoryPath);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to use reparse point directory '{directoryPath}'.");
            }

            DirectorySecurity security = CreateAdminOnlyDirectorySecurity();
            IdentityReference? currentOwner = dirInfo
                .GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier));
            if (!IsPrivilegedOwnerSid(currentOwner))
            {
                security.SetOwner(BuiltinAdminsSid);
            }

            dirInfo.SetAccessControl(security);

            IdentityReference? verifiedOwner = dirInfo
                .GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier));
            if (!IsPrivilegedOwnerSid(verifiedOwner))
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to use directory '{directoryPath}' owned by non-privileged SID '{verifiedOwner?.Value ?? "<unknown>"}'.");
            }

            return;
        }

        FileSystemAclExtensions.CreateDirectory(CreateAdminOnlyDirectorySecurity(), directoryPath);
    }

    internal static void VerifyPrivilegedFile(string filePath)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            var dirInfo = new DirectoryInfo(directory);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to read '{filePath}' from reparse point directory '{directory}'.");
            }

            IdentityReference? dirOwner = dirInfo
                .GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier));
            if (!IsPrivilegedOwnerSid(dirOwner))
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to trust '{filePath}' in directory '{directory}' owned by non-privileged SID '{dirOwner?.Value ?? "<unknown>"}'.");
            }
        }

        var fileInfo = new FileInfo(filePath);
        if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException(
                $"Refusing to read reparse point file '{filePath}'.");
        }

        FileSecurity security = fileInfo.GetAccessControl(AccessControlSections.Owner);
        IdentityReference? owner = security.GetOwner(typeof(SecurityIdentifier));
        if (!IsPrivilegedOwnerSid(owner))
        {
            throw new UnauthorizedAccessException(
                $"Refusing to trust '{filePath}' owned by non-privileged SID '{owner?.Value ?? "<unknown>"}'.");
        }
    }

    internal static void WriteAtomicUtf8(string filePath, byte[] utf8, bool hardenDirectoryAcl)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            EnsureDirectory(directory, hardenDirectoryAcl);
        }

        if (hardenDirectoryAcl && File.Exists(filePath))
        {
            var existing = new FileInfo(filePath);
            if ((existing.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to overwrite reparse point file '{filePath}'.");
            }
        }

        string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.WriteThrough))
            {
                fs.Write(utf8);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort cleanup of orphaned temp file.
            }

            throw;
        }
    }
}
