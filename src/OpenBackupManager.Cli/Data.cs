using System.Diagnostics;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli;

// obm data remove: everything Open Backup Manager keeps on this device, with its secrets, once the engine has stopped.
// Uninstalling leaves it all, so installing again carries on where it left off
internal static class Data
{
    // Why the engine stopped, for its log
    private const string Removing = "obm data remove is removing everything";

    // What obm, obmd and the app make in a home, because a home is a folder someone chose and may hold more of theirs
    private static readonly string[] MadeInAHome =
    [
        "config.toml", "config.toml.bak", "config.toml.tmp", "secrets.json", "secrets.json.tmp", "last-version",
        "app.lock", "app.running", "engine.lock", "engine.running",
    ];

    // And in the folders they make there, which may hold theirs too
    private static readonly (string Folder, string[] Files)[] MadeInAHomesFolders =
    [
        ("logs", [.. AppPaths.LogFiles, "rclone-*.log"]), ("crashes", ["crash-*.txt", "crash-*.txt.tmp", "shown"]),
        ("run", ["engine.sock", "rc-*.sock"]), ("rclone", ["*.conf*"]), ("cache", []),
    ];

    // Only rclone writes in it
    private static readonly string RcloneCache = Path.Combine("cache", "rclone");

    public static async Task<int> RemoveAsync(AppPaths paths, string? home, EngineService? service, bool yes, Prompts prompts, CancellationToken cancellationToken)
    {
        // Stopping the engine would stop the container
        if (Update.InstalledBy(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) == "docker")
        {
            return Fail("in Docker, remove the container instead, then the folder or volume it uses as /config");
        }

        // Taken, so it can't start while the data goes. The app would start the engine again
        ProcessLock? appLock;
        try
        {
            appLock = OperatingSystem.IsWindows() ? ProcessLock.TryTake("app", paths) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail($"the app's lock in {paths.State} can't be taken: {e.Message}. Nothing was removed");
        }

        if (OperatingSystem.IsWindows() && appLock is null)
        {
            return Fail("the app is running. Quit it from its tray icon first");
        }

        using (appLock)
        {
            if (Obmd() is not { } obmd)
            {
                return Fail($"obmd isn't beside obm in {AppContext.BaseDirectory}, so the secrets can't be removed. Nothing was removed");
            }

            Console.WriteLine("This removes, from this device:");
            foreach (var line in home is null ? Folders(paths) : [$"What Open Backup Manager keeps in {home}"])
            {
                Console.WriteLine("  " + line);
            }

            Console.WriteLine("  Its secrets, wherever it kept them");
            if (!yes)
            {
                if (!prompts.CanAsk)
                {
                    return Fail("--yes is required when not running interactively");
                }

                if (!await prompts.ConfirmAsync("Remove them?", defaultAnswer: false, cancellationToken))
                {
                    Console.WriteLine("Nothing was removed");
                    return 1;
                }
            }

            try
            {
                await StopAsync(paths, service, cancellationToken);
            }
            catch (Exception e) when (e is ServiceException or EngineException)
            {
                return Fail(e.Message + ". Nothing was removed");
            }

            if (RemoveSecrets(obmd, home) != 0)
            {
                return Fail("the secrets couldn't be removed, so nothing else was either");
            }
        }

        try
        {
            if (home is null)
            {
                foreach (var folder in Folders(paths))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            else
            {
                RemoveFromHome(home);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail($"not everything could be removed: {e.Message}");
        }

        Console.WriteLine("Removed all of Open Backup Manager's data");
        return 0;
    }

    // The usual folders are named for it, so they go whole, but not one inside another, such as on Windows
    private static IEnumerable<string> Folders(AppPaths paths)
    {
        var folders = new[] { paths.Config, paths.State, paths.Logs, paths.Cache }.Select(Path.TrimEndingDirectorySeparator).Distinct().ToList();
        return folders.Where(f => Directory.Exists(f) && !folders.Any(other => other != f && f.StartsWith(other + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
    }

    // And each folder, and the home itself, if that leaves it empty
    private static void RemoveFromHome(string home)
    {
        foreach (var name in MadeInAHome)
        {
            if (File.Exists(Path.Combine(home, name)))
            {
                File.Delete(Path.Combine(home, name));
            }
        }

        if (Directory.Exists(Path.Combine(home, RcloneCache)))
        {
            Directory.Delete(Path.Combine(home, RcloneCache), recursive: true);
        }

        foreach (var (name, files) in MadeInAHomesFolders)
        {
            var folder = Path.Combine(home, name);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (var file in files.SelectMany(pattern => Directory.GetFiles(folder, pattern)))
            {
                File.Delete(file);
            }

            RemoveIfEmpty(folder);
        }

        // Only if the folder it's in allows it. It needn't, because everything in it is gone
        try
        {
            RemoveIfEmpty(home);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"{home} is empty but couldn't be removed: {e.Message.TrimEnd('.')}");
        }
    }

    private static void RemoveIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }

    // Its service is uninstalled, so it doesn't start it again, or one started another way is stopped
    private static async Task StopAsync(AppPaths paths, EngineService? service, CancellationToken cancellationToken)
    {
        if (service is { IsInstalled: true })
        {
            service.Uninstall();
            await Service.StopRunningAsync(paths, Removing, cancellationToken);
            Console.WriteLine("The engine has stopped, and no longer starts when you sign in");
            return;
        }

        if (await Service.StopRunningAsync(paths, Removing, cancellationToken))
        {
            Console.WriteLine("The engine has stopped");
        }
    }

    // obmd has the OS's stores, which obm doesn't. What it says it removed is passed on
    private static int RemoveSecrets(string obmd, string? home)
    {
        var start = new ProcessStartInfo(obmd, ["--remove-secrets", .. home is null ? Array.Empty<string>() : ["--home", home]])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var errors = stderr.ReadToEndAsync();
        Console.Write(stdout.ReadToEnd());
        process.WaitForExit();
        Console.Error.Write(errors.Result);
        return process.ExitCode;
    }

    // Beside obm, or on Windows, where the installed app keeps it: above the packaged obm, or for the copy of
    // obm on PATH, current beside it
    private static string? Obmd()
    {
        var name = OperatingSystem.IsWindows() ? "obmd.exe" : "obmd";
        string[] places = [AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, ".."), Path.Combine(AppContext.BaseDirectory, "..", "current")];
        return places.Select(place => Path.GetFullPath(Path.Combine(place, name))).FirstOrDefault(File.Exists);
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine("obm: " + message);
        return 1;
    }
}
