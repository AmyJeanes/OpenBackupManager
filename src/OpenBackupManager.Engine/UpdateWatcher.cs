using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Configuration;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Engine;

// Notices when an update, such as a .deb or .rpm, has replaced obmd under the running engine. Its service restarts it
// into the new one, once config.toml has no error the new one would refuse to start with, but an engine started another
// way only says so, because nothing would start it again. If obmd is removed, the engine removes its service, if it
// has one, and stops. Not on Windows, where Velopack ends whatever runs from its folder before updating it
public sealed partial class UpdateWatcher(
    EngineOptions options,
    ConfigWatcher config,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<UpdateWatcher> logger) : BackgroundService
{
    // EX_TEMPFAIL, which the service restarts without counting as a failure
    public const int RestartExitCode = 75;

    // Checked rather than watched: works on every file system, and a file still being written needs a timer anyway
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);

    // Read as it's made, before the engine starts. ExecuteAsync runs later on the thread pool, by when an update may
    // already have replaced it. One in the moment before this, as the process starts, is missed until a restart
    private readonly (DateTime, long)? _started = options.Obmd is { } obmd ? Identity(obmd) : null;

    public int ExitCode { get; private set; }

    // The version an update installed, while this engine still runs the one before it
    public string? Installed { get; private set; }

    // The obmd this process runs, to watch. Not when run through dotnet, such as in development
    public static string? Running()
    {
        if (OperatingSystem.IsWindows() || Environment.ProcessPath is not { } path || Path.GetFileName(path) != "obmd")
        {
            return null;
        }

        // Where it really is, when run through a link such as /usr/bin/obmd
        return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Obmd is not { } obmd)
        {
            return;
        }

        var running = _started;
        var last = running;
        using var timer = new PeriodicTimer(CheckEvery, time);
        // Disposed rather than cancelled: a cancelled wait throws, logged as a crash when the engine can't start
        using var stopping = stoppingToken.Register(timer.Dispose);
        while (await timer.WaitForNextTickAsync(CancellationToken.None))
        {
            (DateTime, long)? now;
            try
            {
                now = Identity(obmd);
            }
            // Can't tell, such as while its folder's permissions change, so the two checks in a row start again
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                last = running;
                continue;
            }

            // Only once it's the same at two checks in a row, so a file still being written isn't run
            if (now != last || now == running)
            {
                last = now;
            }
            else if (now is null)
            {
                LogRemoved(obmd);
                if (options.ServiceFile is { } service)
                {
                    RemoveService(service);
                }

                Stop(0);
                return;
            }
            else
            {
                running = now;
                if (Version(obmd) is { } version)
                {
                    Installed = version;
                    if (options.StartedBy != EngineStarter.Service)
                    {
                        LogNeedsRestart(version);
                    }
                    else if (config.Result.HasErrors)
                    {
                        LogWaitingForFix(version);
                    }
                }
            }

            // A new engine wouldn't start with an error in config.toml, and its service would soon give up on it
            if (options.StartedBy == EngineStarter.Service && Installed is { } installed && !config.Result.HasErrors)
            {
                LogRestarting(installed);
                Stop(RestartExitCode);
                return;
            }
        }
    }

    private void Stop(int exitCode)
    {
        ExitCode = exitCode;
        lifetime.StopApplication();
    }

    // Or the service manager would fail to start it at each sign-in, such as once its package is removed, and only the
    // engine knows it's there. It's not stopped through the service manager, which would stop this engine as it stops;
    // the engine exits with 0, which neither restarts. The file goes even if systemd can't be told, because without it
    // there's nothing to start
    private void RemoveService(string file)
    {
        var problem = OperatingSystem.IsLinux() ? Systemctl("disable", Path.GetFileName(file)) : null;
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogServiceNotRemoved(file, e.Message);
            return;
        }

        problem ??= OperatingSystem.IsLinux() ? Systemctl("daemon-reload") : null;
        if (problem is not null)
        {
            LogServiceNotRemoved(file, problem);
            return;
        }

        LogServiceRemoved(file);
    }

    // What went wrong, or null
    private static string? Systemctl(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(SystemPrograms.Find("systemctl"), ["--user", .. arguments])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start)!;
            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            var output = stdout.ReadToEndAsync();
            var errors = stderr.ReadToEndAsync();
            if (!process.WaitForExit(VersionTimeout))
            {
                process.Kill();
                return $"`systemctl --user {string.Join(' ', arguments)}` didn't finish";
            }

            return process.ExitCode == 0 ? null : $"`systemctl --user {string.Join(' ', arguments)}` failed: {(errors.Result + output.Result).Trim()}";
        }
        catch (Win32Exception e)
        {
            return e.Message;
        }
    }

    // An update brings a file built at another time, so it's told apart without reading all of it. Null once it's gone.
    // Throws when it can't be told: FileInfo.Exists is false for a file that can't be read as well as a missing one
    internal static (DateTime, long)? Identity(string path)
    {
        var file = new FileInfo(path);
        try
        {
            return (file.LastWriteTimeUtc, file.Length);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // From the new obmd itself. Null if it doesn't run, so the engine carries on with the one it has
    private string? Version(string path)
    {
        var start = new ProcessStartInfo(path, ["--version"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        try
        {
            using var process = Process.Start(start)!;
            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            var errors = stderr.ReadToEndAsync();
            var output = stdout.ReadToEndAsync();
            if (!process.WaitForExit(VersionTimeout))
            {
                process.Kill();
                LogDoesntRun(path, "it didn't finish");
                return null;
            }

            if (process.ExitCode != 0)
            {
                LogDoesntRun(path, errors.Result.Trim());
                return null;
            }

            return output.Result.Trim();
        }
        catch (Win32Exception e)
        {
            LogDoesntRun(path, e.Message);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "`obmd` {Version} is installed, so the engine is restarting to run it")]
    private partial void LogRestarting(string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "`obmd` {Version} is installed, but `config.toml` has an error a new engine wouldn't start with. This one keeps running until it's fixed")]
    private partial void LogWaitingForFix(string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "`obmd` {Version} is installed, but this engine runs the version before it until it's restarted")]
    private partial void LogNeedsRestart(string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Path} has been replaced, but the new one doesn't run: {Reason}. The engine carries on as it is")]
    private partial void LogDoesntRun(string path, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Path} has been removed, so the engine is stopping")]
    private partial void LogRemoved(string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the engine's service, {File}, so it isn't started again")]
    private partial void LogServiceRemoved(string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The engine's service, {File}, may not be removed completely: {Reason}. The service manager may try to start it at each sign-in")]
    private partial void LogServiceNotRemoved(string file, string reason);
}
