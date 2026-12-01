using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OpenBackupManager.Core.Protocol;
using OpenBackupManager.Rclone;

namespace OpenBackupManager.Engine;

// Folders on a remote, by paths as rclone takes them, found a folder at a time from the top, so where the remote
// ignores case each part takes its real name. What a full path starts with, such as / or a drive, is kept as given.
// FullPathsOnly is for local, where anything else would be from the folder the engine happened to start in
internal sealed partial class RemoteFolders(RcClient rclone, string remote, bool fullPathsOnly)
{
    private const string Backup = ".obm";

    private FsFeatures? _features;

    // As far as it exists, with what's in it when all of it does
    public async Task<FoundFolder> FindAsync(string path, CancellationToken cancellationToken)
    {
        _features ??= (await rclone.FsInfoAsync(remote, cancellationToken)).Features;
        var windows = _features.IsLocal && OperatingSystem.IsWindows();
        var (top, parts, separator) = Split(path, windows);
        // A \\server with no share is fully qualified to .NET, but rclone would take it from the engine's drive
        if (fullPathsOnly && (!Path.IsPathFullyQualified(path) || (windows && top.Length == 1)))
        {
            throw new ArgumentException(OperatingSystem.IsWindows()
                ? @"Give the full path, from a drive such as C:\ or a share such as \\server\share\"
                : "Give the full path, from /");
        }

        // The walk would take them as folders, where rclone takes them as steps
        if (parts.Any(part => part is "." or ".."))
        {
            throw new ArgumentException("Give the path without . or ..");
        }

        var found = new List<string>();
        string? backupAbove = null;
        string? nearMiss = null;
        var aboveUnlisted = false;
        var missing = false;
        // Not in the listing above, so only there if that listing hid it, or the remote ignores case after all
        var unseen = false;
        string? otherCase = null;
        IReadOnlyList<ListItem>? items = null;
        for (var level = 0; ; level++)
        {
            var root = level == parts.Length;
            if (missing)
            {
                items = null;
            }
            else
            {
                try
                {
                    items = await rclone.ListAsync(remote + top + string.Join(separator, found), "", dirsOnly: !root, cancellationToken);
                    // In a bucket a folder is only part of its files' names, so one that isn't there lists empty. Not a
                    // bucket itself, because it may be another account's and so not listed
                    if (unseen && _features.BucketBased && found.Count > 1)
                    {
                        items = null;
                    }

                    missing = items is null;

                    // A drive or a share can't be made, as a folder can, so one that isn't there is mistyped or out of
                    // reach, and saying so now beats failing to make it after its confirm
                    if (missing && level == 0 && fullPathsOnly && top.Length > 1)
                    {
                        throw new IOException($"Couldn't find {RootQuestion.Quoted(top)}. Check its name, and that this computer can reach it");
                    }

                    if (unseen && !missing)
                    {
                        nearMiss = null;
                        if (otherCase is not null)
                        {
                            found[^1] = otherCase;
                        }
                        else
                        {
                            // As local's does, listing a folder it can't open as empty
                            aboveUnlisted = true;
                        }
                    }
                }
                catch (RcloneException) when (!root)
                {
                    // Such as the top of an S3 key kept to one bucket, or an SFTP folder that can only be passed
                    // through. The root itself still has to list
                    items = null;
                    aboveUnlisted = true;
                }
            }

            if (root)
            {
                break;
            }

            var part = parts[level];
            var folders = items?.Where(item => item.IsDir).Select(item => item.Name).Order(StringComparer.Ordinal).ToList();
            if (folders?.Contains(Backup) == true)
            {
                backupAbove ??= Joined(top, found, separator);
            }

            // As given before another form of it, because a remote that minds case can hold both
            var name = folders?.FirstOrDefault(folder => folder == part)
                ?? folders?.FirstOrDefault(folder => Same(folder, part, ignoreCase: false))
                ?? (_features.CaseInsensitive ? folders?.FirstOrDefault(folder => Same(folder, part, ignoreCase: true)) : null);
            unseen = name is null && folders is not null;
            otherCase = name is null ? folders?.FirstOrDefault(folder => Same(folder, part, ignoreCase: true)) : null;
            if (name is null && folders is not null)
            {
                nearMiss = Nearest(folders, part) is { } near
                    ? Joined(top, [.. found, near, .. parts[(found.Count + 1)..]], separator)
                    : null;
            }

            found.Add(name ?? part);
        }

        return new FoundFolder(
            Joined(top, found, separator),
            items?.Where(item => item.IsDir).Select(item => item.Name).Order(StringComparer.Ordinal).ToList(),
            items?.Count(item => !item.IsDir) ?? 0,
            backupAbove,
            nearMiss,
            aboveUnlisted);
    }

    // A folder at a time, to choose the root from. local's top is its drives on Windows, and / elsewhere, because it
    // only takes full paths
    public async Task<ListFoldersResult> ListAsync(string path, CancellationToken cancellationToken)
    {
        if (fullPathsOnly && path.Length == 0)
        {
            if (OperatingSystem.IsWindows())
            {
                return Drives();
            }

            path = "/";
        }

        var found = await FindAsync(path, cancellationToken);
        if (found.Folders is null)
        {
            throw new MissingFolderException(found.Path);
        }

        return new ListFoldersResult(
            found.Path,
            found.Folders,
            found.Files,
            fullPathsOnly && OperatingSystem.IsWindows() ? "\\" : "/",
            _features!.BucketBased && found.Path.Length == 0 ? FolderLevel.Buckets : FolderLevel.Folder,
            _features.CaseInsensitive);
    }

    // Only those ready, because an empty card reader's would fail to list
    private static ListFoldersResult Drives()
    {
        var drives = DriveInfo.GetDrives().Where(drive => drive.IsReady).ToList();
        return new ListFoldersResult(
            "",
            [.. drives.Select(drive => drive.Name)],
            Separator: "\\",
            Level: FolderLevel.Drives,
            IgnoresCase: true,
            Labels: drives.Select(drive => (drive.Name, Label: Label(drive))).Where(named => named.Label.Length > 0).ToDictionary());

        // Such as a network drive's, which can refuse
        static string Label(DriveInfo drive)
        {
            try
            {
                return drive.VolumeLabel;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return "";
            }
        }
    }

    // That it can hold files, by writing one, checking its size and deleting it, making the folder if it isn't there
    public async Task WriteTestAsync(string path, CancellationToken cancellationToken)
    {
        var fs = remote + path;
        var name = ".obm-write-test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var content = "Open Backup Manager checks it can write here, then deletes this\n"u8.ToArray();
        await rclone.MkdirAsync(fs, "", cancellationToken);
        try
        {
            // A write that fails may still leave the file
            await rclone.UploadFileAsync(fs, "", name, content, cancellationToken);
            if ((await rclone.StatAsync(fs, name, cancellationToken))?.Size != content.Length)
            {
                throw new RcloneException("the test file written there was missing or cut short");
            }

            await rclone.DeleteFileAsync(fs, name, cancellationToken);
        }
        catch
        {
            await DeleteAfterAFailureAsync(fs, name);
            throw;
        }
    }

    // Even once what asked has gone, though not for long, because the setup's rclone stops once the check returns.
    // Quietly, such as when the file never got there, which would hide why
    private async Task DeleteAfterAFailureAsync(string fs, string name)
    {
        using var deleting = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await rclone.DeleteFileAsync(fs, name, deleting.Token);
        }
        catch (Exception e) when (e is RcloneException or HttpRequestException or IOException or OperationCanceledException)
        {
        }
    }

    private static string Joined(string top, List<string> parts, char separator) =>
        top + string.Join(separator, parts) + (parts.Count > 0 ? separator : "");

    // macOS and Windows can write the same accented name in two forms
    private static bool Same(string folder, string part, bool ignoreCase) =>
        string.Equals(folder.Normalize(NormalizationForm.FormC), part.Normalize(NormalizationForm.FormC), ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // The closest a slip of a letter or two away, or of case where the remote minds it. Fewer for a short name,
    // where that many would make it another name altogether
    private static string? Nearest(List<string> folders, string part)
    {
        var folded = Folded(part);
        var most = Math.Min(2, (folded.Length - 1) / 2);
        return folders.Select(folder => (Folder: folder, Distance: Distance(Folded(folder), folded)))
            .Where(near => near.Distance <= most)
            .OrderBy(near => near.Distance)
            .Select(near => near.Folder)
            .FirstOrDefault();
    }

    private static string Folded(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    // How many letters to add, take away or change to make one the other
    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }

        return row[b.Length];
    }

    // Only Windows' own paths take \ for /, because elsewhere it can be in a name. Joined as they were given
    private static (string Top, string[] Parts, char Separator) Split(string path, bool windows)
    {
        var top = (windows ? WindowsTop() : Top()).Match(path).Value;
        var separator = windows && path.FirstOrDefault(c => c is '/' or '\\') == '\\' ? '\\' : '/';
        var parts = path[top.Length..].Split(windows ? ['/', '\\'] : ['/'], StringSplitOptions.RemoveEmptyEntries);
        // rclone can hang on a share with nothing after it
        return (top.Length > 0 && top[^1] is not ('/' or '\\') ? top + separator : top, parts, separator);
    }

    // As SFTP and local take a full path
    [GeneratedRegex(@"\A(?:[A-Za-z]:/|/)")]
    private static partial Regex Top();

    // Also from a \\server\share
    [GeneratedRegex(@"\A(?:[\\/]{2}[^\\/]+[\\/][^\\/]+[\\/]?|[A-Za-z]:[\\/]|[\\/])")]
    private static partial Regex WindowsTop();
}

// Path is as far as it exists in the remote's own case, then as asked, ending in a separator unless it's the remote's
// top. Folders are those directly in it, or null if it isn't there. BackupAbove is the highest folder above it holding
// a backup's .obm, and NearMiss is a path that's there for one that isn't, that it may have been meant to be.
// AboveUnlisted is when a folder above couldn't be listed, so a backup or case there wasn't seen
internal sealed record FoundFolder(
    string Path,
    IReadOnlyList<string>? Folders,
    int Files,
    string? BackupAbove,
    string? NearMiss,
    bool AboveUnlisted)
{
    public bool HasBackup => Folders?.Contains(".obm") == true;
}

// Listing a folder that isn't there, at Path as far as it exists
internal sealed class MissingFolderException(string path) : Exception($"There's no folder {path}")
{
    public string Path => path;
}
