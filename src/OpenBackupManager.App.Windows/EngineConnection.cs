using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;
using OpenBackupManager.ViewModels;

namespace OpenBackupManager.App.Windows;

// Keeps the app connected to the engine for its home, starting obmd from beside the app when none is running, and again
// whenever it goes. The engine keeps running if the app crashes, and the next copy connects to it
public sealed partial class EngineConnection(string home, AppPaths paths, StatusViewModel status, TimeProvider time, ILogger<EngineConnection> logger) : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(1);

    // Connected for this long counts as working again, so the next retry is quick
    private static readonly TimeSpan Steady = TimeSpan.FromMinutes(1);

    // Why the engine stopped, for its log
    private const string Updating = "the app is updating";

    private readonly string _home = home;
    private readonly AppPaths _paths = paths;
    private readonly StatusViewModel _status = status;
    private readonly TimeProvider _time = time;
    private readonly ILogger _logger = logger;
    private readonly SynchronizationContext _ui = SynchronizationContext.Current!;
    private readonly CancellationTokenSource _stopping = new();
    private Task? _running;
    private volatile EngineClient? _engine;

    // On the UI thread, each time it connects
    public event EventHandler? Connected;

    public void Start() => _running = Task.Run(() => KeepConnectedAsync(_stopping.Token));

    // Stops trying to connect, and stops the engine if the app started it, the same as Quit. Before an update
    // installs, it stops it however it was started, because installing would end it anyway
    public async Task QuitAsync(bool updating = false)
    {
        await StopConnectingAsync();
        if (_engine is not { } engine)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(StopTimeout);
            var status = await engine.StatusAsync(timeout.Token);
            if (status.StartedBy != EngineStarter.App && !updating)
            {
                LogLeftRunning();
                return;
            }

            await StopAsync(engine, status.ProcessId, updating ? Updating : "the app is quitting", timeout.Token);
            LogStopped();
        }
        catch (OperationCanceledException)
        {
            LogDidntStop(StopTimeout);
        }
        catch (Exception e) when (e is EngineException or ArgumentException)
        {
            LogCouldntStop(e);
        }
    }

    // Whether Quit would stop the engine: it does if the app started it. Null when none is reached
    public async Task<EngineStarter?> StartedByAsync()
    {
        if (_engine is not { } engine)
        {
            return null;
        }

        try
        {
            using var timeout = new CancellationTokenSource(StopTimeout);
            return (await engine.StatusAsync(timeout.Token)).StartedBy;
        }
        catch (Exception e) when (e is OperationCanceledException or EngineException)
        {
            return null;
        }
    }

    // For Velopack's hooks, because it ends whatever runs from the install folder after them. They have 15 seconds
    public static void StopFor(string home)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var engine = EngineClient.ConnectAsync(AppPaths.InHome(home), ConnectTimeout, timeout.Token).GetAwaiter().GetResult();
            if (engine is not null)
            {
                StopAsync(engine, engine.StatusAsync(timeout.Token).GetAwaiter().GetResult().ProcessId, Updating, timeout.Token).GetAwaiter().GetResult();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or EngineException or ArgumentException)
        {
            // Then Velopack ends it
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _engine?.Dispose();
        _stopping.Dispose();
    }

    // Until it exits it holds its lock, so a copy started straight after would find it still running
    private static async Task StopAsync(EngineClient engine, int processId, string reason, CancellationToken cancellationToken)
    {
        // It can have exited since it said which process it is
        if (!Process.TryGetProcessById(processId, out var found))
        {
            return;
        }

        using var process = found;
        await engine.StopAsync(reason, cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
    }

    private async Task StopConnectingAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await (_running ?? Task.CompletedTask);
        }
        catch (OperationCanceledException)
        {
        }
        // So Quit and restarting to update still finish
        catch (Exception e)
        {
            LogStoppedConnecting(e);
        }
    }

    private async Task KeepConnectedAsync(CancellationToken cancellationToken)
    {
        var retry = FirstRetry;
        while (true)
        {
            EngineClient? engine = null;
            EngineProblem? problem = null;
            try
            {
                engine = await ConnectOrStartAsync(cancellationToken);
            }
            catch (EngineException e)
            {
                LogCantReach(e);
                problem = e.Problem;
            }
            // Anything else, so it keeps trying rather than saying Starting for good
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogCantReach(e);
            }

            if (engine is not null)
            {
                var connected = _time.GetUtcNow();
                _engine = engine;
                Show(EngineState.Connected);
                LogConnected();
                _ui.Post(_ => Connected?.Invoke(this, EventArgs.Empty), null);

                // Left open on cancelling, for QuitAsync to use
                await engine.Closed.WaitAsync(cancellationToken);
                _engine = null;
                engine.Dispose();
                LogLost();
                if (_time.GetUtcNow() - connected >= Steady)
                {
                    retry = FirstRetry;
                }
            }

            Show(EngineState.Unreachable, problem);
            await Task.Delay(retry, _time, cancellationToken);
            retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, LongestRetry.Ticks));
        }
    }

    private async Task<EngineClient?> ConnectOrStartAsync(CancellationToken cancellationToken)
    {
        if (await EngineClient.ConnectAsync(_paths, ConnectTimeout, cancellationToken) is { } running)
        {
            return running;
        }

        Show(EngineState.Starting);
        using var started = StartEngine();
        var until = _time.GetUtcNow() + StartTimeout;
        while (_time.GetUtcNow() < until)
        {
            if (await EngineClient.ConnectAsync(_paths, ConnectTimeout, cancellationToken) is { } engine)
            {
                return engine;
            }

            // Exited during startup: another engine took the lock first (one more try finds it), or it can't run
            if (started.HasExited)
            {
                LogExited(started.ExitCode);
                return await EngineClient.ConnectAsync(_paths, ConnectTimeout, cancellationToken);
            }
        }

        LogDidntStart(StartTimeout);
        return null;
    }

    // With no console and none of the app's handles. Those would keep whatever started the app waiting for the engine
    private Process StartEngine()
    {
        var obmd = Path.Combine(AppContext.BaseDirectory, "obmd.exe");
        LogStarting(obmd);
        try
        {
            return Process.Start(new ProcessStartInfo(obmd)
            {
                ArgumentList = { "--home", _home, "--started-by", "app" },
                StartDetached = true,
                InheritedHandles = [],
            })!;
        }
        // Such as when antivirus has quarantined it
        catch (Win32Exception e)
        {
            throw new EngineException(EngineProblem.CantStart, $"Couldn't start the engine, {obmd}: {e.Message}", e);
        }
    }

    private void Show(EngineState state, EngineProblem? problem = null) => _ui.Post(
        _ =>
        {
            _status.Problem = problem;
            _status.Engine = state;
        },
        null);

    [LoggerMessage(Level = LogLevel.Information, Message = "Starting the engine, {Path}")]
    private partial void LogStarting(string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to the engine")]
    private partial void LogConnected();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the connection to the engine")]
    private partial void LogLost();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The engine exited with code {ExitCode} during startup")]
    private partial void LogExited(int exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The engine didn't start within {Timeout}")]
    private partial void LogDidntStart(TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Can't reach the engine")]
    private partial void LogCantReach(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Stopped connecting to the engine because of an error")]
    private partial void LogStoppedConnecting(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopped the engine")]
    private partial void LogStopped();

    [LoggerMessage(Level = LogLevel.Information, Message = "Left the engine running because the app didn't start it")]
    private partial void LogLeftRunning();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The engine didn't stop within {Timeout}")]
    private partial void LogDidntStop(TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't stop the engine")]
    private partial void LogCouldntStop(Exception exception);
}
