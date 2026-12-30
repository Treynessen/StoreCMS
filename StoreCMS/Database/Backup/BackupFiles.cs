using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Treynessen.Database.Backup;

internal static class BackupFiles
{
    private const string Prefix = "storecms-v1-";
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static string Prepare(string contentRoot, bool validation = false)
    {
        string directory = PreparePrivateDirectory(contentRoot, validation ? "DatabaseBackupValidation" : "DatabaseBackups");
        if (validation) return directory;
        DateTime cutoff = DateTime.UtcNow.AddDays(-1);
        foreach (string file in Directory.EnumerateFiles(directory, Prefix + "*"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            string extension = Path.GetExtension(file);
            if (name.Length != Prefix.Length + 32 || !name.StartsWith(Prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _) ||
                extension is not (".partial" or ".json") ||
                File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                continue;
            if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
        }
        return directory;
    }

    internal static string PreparePrivateDirectory(string contentRoot, string name)
    {
        string privateRoot = Path.Combine(contentRoot, "App_Data");
        Directory.CreateDirectory(privateRoot);
        RejectLink(privateRoot);

        string directory = Path.Combine(privateRoot, name);
        if (OperatingSystem.IsWindows())
            PrepareWindows(directory);
        else
        {
            Directory.CreateDirectory(directory, PrivateDirectory);
            RejectLink(directory);
            if (File.GetUnixFileMode(directory) != PrivateDirectory)
                throw new UnauthorizedAccessException("Недостаточная изоляция каталога экспорта.");
        }

        return directory;
    }

    internal static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("Каталог экспорта не должен быть ссылкой.");
    }

    [SupportedOSPlatform("windows")]
    private static void PrepareWindows(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Не определена учётная запись экспорта.");
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.Create(security);
        }
        RejectLink(path);
        var actual = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var grants = actual.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>();
        if (!actual.AreAccessRulesProtected || !user.Equals(actual.GetOwner(typeof(SecurityIdentifier))) ||
            grants.Any(rule => rule.AccessControlType == AccessControlType.Allow && !user.Equals(rule.IdentityReference)))
            throw new UnauthorizedAccessException("Недостаточная изоляция каталога экспорта.");
    }

    internal static string NewPartialPath(string directory) => Path.Combine(directory, Prefix + Guid.NewGuid().ToString("N") + ".partial");

    internal static FileStream OpenWrite(string path, bool validation = false, bool durable = false)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = validation || durable ? FileAccess.ReadWrite : FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan |
                (validation ? FileOptions.DeleteOnClose : FileOptions.None) |
                (durable ? FileOptions.WriteThrough : FileOptions.None),
            BufferSize = 64 * 1024
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
        return new FileStream(path, options);
    }
}
