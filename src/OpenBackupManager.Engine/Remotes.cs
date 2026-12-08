using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Configuration;
using OpenBackupManager.Core.Platform;
using OpenBackupManager.Core.Protocol;
using OpenBackupManager.Rclone;

namespace OpenBackupManager.Engine;

// An rclone rcd for each remote in config.toml, because each account has its own sign-in, throttling and limits,
// and a crash only takes its own folders
internal sealed partial class Remotes(ConfigWatcher config, RcloneConfig rcloneConfig, AppPaths paths, TimeProvider time, ILogger<Remotes> logger)
    : IHostedService, IDisposable
{
    // How long a remote just set up is waited for, so a client isn't left hanging when its rcd is slow to start
    private static readonly TimeSpan LongestStart = TimeSpan.FromSeconds(30);

    // Doubling between tries, so one that keeps failing doesn't spin, and back to the first once one has stayed up
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(1);

    // Not doubling, so one starts soon after it's unlocked, and a check costs little
    private static readonly TimeSpan LockedCheck = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _lock = new();
    private List<Remote> _remotes = [];

    // Taken out of config.toml, until their rcd has quit
    private readonly List<Remote> _leaving = [];

    // The last time each was taken out, until it's put back. Ends once its files are deleted, with why its config
    // couldn't be, if it couldn't
    private readonly Dictionary<string, Task<string?>> _left = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ClearTakenOut();
        lock (_lock)
        {
            _remotes = [.. config.Config.Remotes.Select(Start)];
            config.Changed += Follow;
        }

        return Task.CompletedTask;
    }

    // All at once, because each takes 1.5 s to quit
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        config.Changed -= Follow;
        await _stopping.CancelAsync();
        await Running;
    }

    public void Dispose()
    {
        foreach (var remote in _remotes.Concat(_leaving))
        {
            remote.Stopping.Dispose();
        }

        _stopping.Dispose();
    }

    // Ends once every remote has stopped trying
    internal Task Running
    {
        get
        {
            lock (_lock)
            {
                return Task.WhenAll(_remotes.Concat(_leaving).Select(remote => remote.Running));
            }
        }
    }

    internal IReadOnlyList<RemoteStatus> Status()
    {
        lock (_lock)
        {
            // Renaming one doesn't wait for its next state
            return [.. _remotes.Select(remote => remote.Status with { Name = remote.Name })];
        }
    }

    // With their roots as config.toml now has them
    internal IReadOnlyList<RemoteInfo> List()
    {
        lock (_lock)
        {
            var roots = config.Config.Remotes.ToDictionary(remote => remote.Id, remote => remote.Root);
            return [.. _remotes.Select(remote => new RemoteInfo(
                remote.Id, remote.Name, roots.GetValueOrDefault(remote.Id, ""), remote.Status with { Name = remote.Name }, remote.Type))];
        }
    }

    // Once it's no longer starting, or still starting after LongestStart, such as once it's set up or retried. Null
    // when it isn't in config.toml
    internal async Task<RemoteStatus?> StartedAsync(string id, CancellationToken cancellationToken)
    {
        Remote? remote;
        Task started;
        lock (_lock)
        {
            remote = _remotes.Find(remote => remote.Id == id);
            if (remote is null)
            {
                return null;
            }

            started = remote.Started;
        }

        try
        {
            await started.WaitAsync(LongestStart, time, cancellationToken);
        }
        catch (TimeoutException)
        {
        }

        lock (_lock)
        {
            return remote.Status with { Name = remote.Name };
        }
    }

    // Starts one again that's stopped trying, such as once its password is back, or tries now one that's waiting to.
    // True when it was already running, so nothing was done
    internal bool Retry(string id)
    {
        lock (_lock)
        {
            var remote = _remotes.Find(remote => remote.Id == id) ?? throw new EngineException($"There's no remote called {id}");
            if (_stopping.IsCancellationRequested)
            {
                return false;
            }

            if (remote.Status.State is RemoteState.NeedsSetup or RemoteState.Stopped)
            {
                remote.Status = new RemoteStatus(id, remote.Name, RemoteState.Starting);
                remote.Running = Task.Run(() => RunAsync(remote), CancellationToken.None);
            }
            else if (remote.Status.State is RemoteState.Retrying or RemoteState.WaitingForSecrets)
            {
                // Starting now, so StartedAsync waits for this try rather than taking the last one's state
                remote.Status = new RemoteStatus(id, remote.Name, RemoteState.Starting);
                // Not Cancel, which would carry on its run on this thread, holding the lock
                _ = remote.TryNow?.CancelAsync();
            }

            return remote.Status.State == RemoteState.Running;
        }
    }

    // Starts those added to config.toml and stops those taken out. An edit with an error leaves Config as it was
    private void Follow(ConfigResult result)
    {
        lock (_lock)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            // Read once: a reload on another thread could change it between reads, dropping one that never leaves
            var applied = config.Applied;
            var wanted = applied.Config.Remotes;
            var ids = wanted.Select(remote => remote.Id).ToHashSet();
            foreach (var gone in _remotes.Where(remote => !ids.Contains(remote.Id)))
            {
                LogTakenOut(gone.Id);
                _leaving.Add(gone);
                // Not on this thread, which holds the lock
                _left[gone.Id] = Task.Run(() => LeaveAsync(gone, applied.RemotesKnown), CancellationToken.None);
            }

            _remotes = [.. wanted.Select(settings => Renamed(_remotes.Find(remote => remote.Id == settings.Id), settings) ?? Start(settings))];
        }
    }

    // One put back while it's leaving waits for that, so its files aren't deleted while it's using them
    private Remote Start(RemoteSettings settings)
    {
        var remote = new Remote(settings.Id, settings.Name, _stopping.Token);
        var leaving = _left.Remove(settings.Id, out var left) ? left : Task.FromResult<string?>(null);
        remote.Running = Task.Run(
            async () =>
            {
                await leaving;
                await RunAsync(remote);
            },
            CancellationToken.None);
        return remote;
    }

    // Renaming one goes on without a restart
    private static Remote? Renamed(Remote? remote, RemoteSettings settings)
    {
        remote?.Name = settings.Name;
        return remote;
    }

    // Once its rcd has quit, its config and cache are deleted, but not its log, which a bug report may need. Unless
    // it's been put back meanwhile, such as by undoing an edit, or config.toml can't be relied on to list every remote
    private async Task<string?> LeaveAsync(Remote remote, bool deleting)
    {
        await remote.Stopping.CancelAsync();
        await remote.Running;
        bool back;
        lock (_lock)
        {
            _leaving.Remove(remote);
            back = _remotes.Any(other => other.Id == remote.Id);
        }

        remote.Stopping.Dispose();
        if (!back && !deleting)
        {
            LogKept(remote.Id);
        }

        return back || !deleting ? null : DeleteFiles(remote.Id);
    }

    // Once one taken out of config.toml has quit and its files are deleted, with why its config couldn't be, if it
    // couldn't. At once when it isn't leaving
    internal Task<string?> LeftAsync(string id)
    {
        lock (_lock)
        {
            return _left.GetValueOrDefault(id) ?? Task.FromResult<string?>(null);
        }
    }

    // Null once its config is deleted, or why it couldn't be. Its cache is only logged, because it holds no secrets
    private string? DeleteFiles(string id)
    {
        var options = Options(id);
        try
        {
            if (Directory.Exists(options.CacheFolder))
            {
                Directory.Delete(options.CacheFolder, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(e, options.CacheFolder, id);
        }

        try
        {
            var existed = File.Exists(options.Config);
            File.Delete(options.Config);
            if (existed)
            {
                LogDeleted(id);
            }

            return null;
        }
        // Such as when it was never set up
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(e, options.Config, id);
            return e.Message.TrimEnd('.');
        }
    }

    // Those of remotes no longer in config.toml, left when deleting them failed or the engine stopped first. Not while
    // it can't be relied on to list every remote
    private void ClearTakenOut()
    {
        var applied = config.Applied;
        if (!applied.RemotesKnown)
        {
            return;
        }

        var ids = applied.Config.Remotes.Select(remote => remote.Id).ToHashSet();
        var cache = Path.Combine(paths.Cache, "rclone");
        List<string> left;
        try
        {
            // Only encrypted ones, because each it makes is, so not one that was there already, such as rclone's own
            var configs = RcloneConfig.ExistingFolder(paths) is { } folder
                ? Directory.EnumerateFiles(folder, "*.conf").Where(file => file.EndsWith(".conf", StringComparison.Ordinal) && RcloneConfigFile.IsEncrypted(file))
                : [];
            // Only those named as a remote's would be, so not the backend list's. Not through a link, such as to
            // a bigger drive, where what else is there isn't ours
            var caches = Directory.Exists(cache) && new DirectoryInfo(cache).LinkTarget is null
                ? Directory.EnumerateDirectories(cache).Where(folder => RemoteSettings.IsValidId(Path.GetFileName(folder)))
                : [];
            left = [.. configs.Concat(caches).Where(path => !ids.Contains(Path.GetFileNameWithoutExtension(path)))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EngineException)
        {
            LogNotCleared(e);
            return;
        }

        foreach (var path in left)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                else
                {
                    File.Delete(path);
                }

                LogCleared(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogNotDeleted(e, path, Path.GetFileNameWithoutExtension(path));
            }
        }
    }

    // Its files are named from its ID, which config.toml only allows to be letters, digits and hyphens. The socket's is
    // a hash, because the run folder limits how long its names can be. Setup's has its own socket and a copy of the
    // config, so the remote's own rcd can start beside it
    internal RcdOptions Options(string id, bool setup = false)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..8];
        return new RcdOptions(
            BundledRclone.FilePath,
            RunFolder.Socket(paths, $"{(setup ? "su" : "rc")}-{hash}.sock"),
            rcloneConfig.FileFor(id) + (setup ? ".setup" : ""),
            Path.Combine(paths.Cache, "rclone", id),
            Path.Combine(paths.Logs, $"rclone-{id}.log"),
            UserAgent);
    }

    internal static string UserAgent => $"ISV|AmyJeanes|OpenBackupManager/{AppVersion.Current}";

    // Until the engine stops, or it needs setting up
    private async Task RunAsync(Remote remote)
    {
        var stopping = remote.Stopping.Token;
        var retry = FirstRetry;
        var waiting = false;
        try
        {
            while (true)
            {
                var started = time.GetTimestamp();
                // Not between checks of a locked store, which status would only show for a moment
                if (!waiting)
                {
                    Set(remote, new RemoteStatus(remote.Id, remote.Name, RemoteState.Starting));
                }

                var (rcd, problem) = await StartAsync(remote, stopping);
                if (problem?.Reason == RemoteReason.SecretStoreLocked)
                {
                    var check = new RemoteStatus(remote.Id, remote.Name, RemoteState.WaitingForSecrets, problem.Reason, problem.Value, time.GetUtcNow() + LockedCheck);
                    if (!waiting)
                    {
                        Set(remote, check);
                        LogWaitingForSecrets(remote.Id, check.InEnglish!);
                        waiting = true;
                    }

                    await WaitToRetryAsync(remote, check, LockedCheck, stopping);
                    continue;
                }

                if (waiting)
                {
                    LogSecretsUnlocked(remote.Id);
                    waiting = false;
                }

                if (rcd is not null)
                {
                    await using (rcd)
                    {
                        Set(remote, new RemoteStatus(remote.Id, remote.Name, RemoteState.Running));
                        LogStarted(remote.Id);
                        await rcd.Exited.WaitAsync(stopping);
                        if (time.GetElapsedTime(started) >= LongestRetry)
                        {
                            retry = FirstRetry;
                        }

                        LogExited(remote.Id, rcd.ExitCode, retry.TotalSeconds);
                        problem = new Problem(RemoteReason.Exited, rcd.ExitCode.ToString(CultureInfo.InvariantCulture));
                    }
                }

                if (problem is null)
                {
                    return;
                }

                var status = new RemoteStatus(remote.Id, remote.Name, RemoteState.Retrying, problem.Reason, problem.Value, time.GetUtcNow() + retry);
                await WaitToRetryAsync(remote, status, retry, stopping);
                retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, LongestRetry.Ticks));
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        // A bug, logged now rather than thrown when the engine stops
        catch (Exception e)
        {
            Set(remote, new RemoteStatus(remote.Id, remote.Name, RemoteState.Stopped, RemoteReason.Bug, e.Message.TrimEnd('.')));
            LogStoppedRunning(e, remote.Id);
        }
    }

    // Until it's time, or it's asked to try now
    private async Task WaitToRetryAsync(Remote remote, RemoteStatus status, TimeSpan retry, CancellationToken stopping)
    {
        using var tryNow = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lock (_lock)
        {
            remote.Status = status;
            remote.TryNow = tryNow;
        }

        try
        {
            await Task.Delay(retry, time, tryNow.Token);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_lock)
            {
                remote.TryNow = null;
            }
        }
    }

    // With no rcd and no problem when it needs setting up (not tried again). Its file is left, because putting its
    // password back brings it back
    private async Task<(Rcd? Rcd, Problem? Problem)> StartAsync(Remote remote, CancellationToken stopping)
    {
        var options = Options(remote.Id);
        if (!File.Exists(options.Config))
        {
            NeedsSettingUp(remote, RemoteReason.NoConfig);
            return (null, null);
        }

        try
        {
            Secret? password = null;
            if (RcloneConfigFile.IsEncrypted(options.Config))
            {
                Secret? secret;
                try
                {
                    secret = await rcloneConfig.ReadPasswordAsync(stopping);
                }
                // Only a chosen store can be read, and so locked
                catch (SecretStoreLockedException)
                {
                    return (null, new Problem(RemoteReason.SecretStoreLocked, rcloneConfig.Store!));
                }
                // Such as Secret Service with no D-Bus session
                catch (InvalidOperationException e)
                {
                    LogCantStart(e, remote.Id);
                    return (null, new Problem(RemoteReason.CouldntStart, e.Message.TrimEnd('.')));
                }

                if (secret is null)
                {
                    NeedsSettingUp(remote, RemoteReason.NoPassword);
                    return (null, null);
                }

                password = secret;
            }

            RunFolder.Create(paths);
            PrivateFiles.CreateFolder(Path.GetDirectoryName(options.LogFile)!);

            var rcd = await Rcd.StartAsync(options, stopping);
            // rclone reads its config lazily, so a wrong password or a damaged file only shows here
            try
            {
                // Rather than in its environment, which anything it starts would get too
                if (password is not null)
                {
                    await rcd.Client.UnlockConfigAsync(password.Reveal(), stopping);
                }

                await rcd.Client.ListRemotesAsync(stopping);
                // Read each time, because setting it up again can change it
                var type = (await rcd.Client.GetConfigAsync(Setups.Section, stopping)).GetValueOrDefault("type");
                lock (_lock)
                {
                    remote.Type = type;
                }
            }
            // Not rclone's message, which can quote a line of the config
            catch (RcloneException)
            {
                await rcd.DisposeAsync();
                NeedsSettingUp(remote, password is null ? RemoteReason.ConfigUnreadable : RemoteReason.WrongPassword, options.LogFile);
                return (null, null);
            }
            catch
            {
                await rcd.DisposeAsync();
                throw;
            }

            return (rcd, null);
        }
        catch (Exception e) when (e is RcloneException or HttpRequestException or IOException or UnauthorizedAccessException
            or Win32Exception or EngineException or InvalidDataException)
        {
            LogCantStart(e, remote.Id);
            return (null, new Problem(RemoteReason.CouldntStart, e.Message.TrimEnd('.')));
        }
    }

    private void NeedsSettingUp(Remote remote, RemoteReason reason, string? value = null)
    {
        var status = new RemoteStatus(remote.Id, remote.Name, RemoteState.NeedsSetup, reason, value);
        Set(remote, status);
        LogNeedsSettingUp(remote.Id, status.InEnglish!);
    }

    // Before it's logged, so whatever waits for the log sees it
    private void Set(Remote remote, RemoteStatus status)
    {
        lock (_lock)
        {
            remote.Status = status;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Started rclone for remote {Id}")]
    private partial void LogStarted(string id);

    [LoggerMessage(Level = LogLevel.Error, Message = "Couldn't start rclone for remote {Id}")]
    private partial void LogCantStart(Exception e, string id);

    [LoggerMessage(Level = LogLevel.Error, Message = "Stopped running rclone for remote {Id}")]
    private partial void LogStoppedRunning(Exception e, string id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Remote {Id} needs setting up because {Reason}")]
    private partial void LogNeedsSettingUp(string id, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopping rclone for remote {Id} because it's been taken out of `config.toml`")]
    private partial void LogTakenOut(string id);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted the rclone config of remote {Id}")]
    private partial void LogDeleted(string id);

    [LoggerMessage(Level = LogLevel.Information, Message = "Kept the rclone config of remote {Id}, because `config.toml` can't be relied on to list every remote")]
    private partial void LogKept(string id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't delete {Path}, of remote {Id}")]
    private partial void LogNotDeleted(Exception e, string path, string id);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Path}, of a remote no longer in `config.toml`")]
    private partial void LogCleared(string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't look for the rclone configs and caches of remotes no longer in `config.toml`")]
    private partial void LogNotCleared(Exception e);

    [LoggerMessage(Level = LogLevel.Warning, Message = "rclone for remote {Id} stopped with exit code {ExitCode}, restarting in {Seconds} s")]
    private partial void LogExited(string id, int exitCode, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Remote {Id} is waiting because {Reason}. It carries on once the store is unlocked")]
    private partial void LogWaitingForSecrets(string id, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The secret store is unlocked, so remote {Id} carries on")]
    private partial void LogSecretsUnlocked(string id);

    // Why it's waiting to try again. An error's message is put in without its full stop, because it's said mid-sentence
    private sealed record Problem(RemoteReason Reason, string Value);

    private sealed class Remote(string id, string name, CancellationToken engineStopping)
    {
        public string Id { get; } = id;

        // Once the engine stops, or it's taken out of config.toml
        public CancellationTokenSource Stopping { get; } = CancellationTokenSource.CreateLinkedTokenSource(engineStopping);

        public string Name { get; set; } = name;

        // rclone's, once its rclone has started
        public string? Type { get; set; }

        public RemoteStatus Status
        {
            get;
            set
            {
                field = value;
                if (value.State != RemoteState.Starting)
                {
                    _started.TrySetResult();
                }
                else if (_started.Task.IsCompleted)
                {
                    _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        } = new(id, name, RemoteState.Starting);

        // Ends once it's no longer starting, starting over each time it starts again. Not on the thread that set it,
        // which holds the lock
        private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Running { get; set; } = Task.CompletedTask;

        // While it's waiting to try again
        public CancellationTokenSource? TryNow { get; set; }
    }
}
