using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Configuration;

namespace OpenBackupManager.Engine;

// Does nothing yet but listen for the tray app and obm. It says it's started once they can connect
internal sealed partial class EngineService(Listener listener, ConfigWatcher config, AppPaths paths, ILogger<EngineService> logger)
    : IHostedService
{
    private PosixSignalRegistration? _hangUp;
    private PosixSignalRegistration[] _stopping = [];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Before anything can start a setup
        await LeftBehind.ClearAsync(paths, logger, cancellationToken);
        await listener.StartAsync();
        // A daemon reads its config again on SIGHUP, which would otherwise end it. Not on Windows, where it means the
        // console is closing
        if (!OperatingSystem.IsWindows())
        {
            _hangUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
            {
                context.Cancel = true;
                LogHangUp();
                config.TryReload();
            });
        }

        // The host stops on these itself, but says nothing until it has, which can take a moment
        _stopping = [.. StopSignals().Select(stop => PosixSignalRegistration.Create(stop.Signal, _ => LogStopping(stop.Reason)))];
        LogStarted(AppVersion.Current, Environment.ProcessId, paths.State);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _hangUp?.Dispose();
        foreach (var stopping in _stopping)
        {
            stopping.Dispose();
        }

        await listener.StopAsync();
        LogStopped();
    }

    // As the host has them on each. SIGINT is how Ctrl+C reaches it, and SIGTERM how service managers stop it
    private static (PosixSignal Signal, string Reason)[] StopSignals() => OperatingSystem.IsWindows()
        ? [(PosixSignal.SIGINT, "Ctrl+C was pressed"), (PosixSignal.SIGQUIT, "Ctrl+Break was pressed")]
        : [(PosixSignal.SIGINT, "Ctrl+C was pressed"), (PosixSignal.SIGQUIT, "it was sent SIGQUIT"), (PosixSignal.SIGTERM, "it was sent SIGTERM")];

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopping because {Reason}")]
    private partial void LogStopping(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "SIGHUP received: reloading `config.toml`")]
    private partial void LogHangUp();

    [LoggerMessage(Level = LogLevel.Information, Message = "Engine {Version} started, process {ProcessId}, keeping its state in {State}")]
    private partial void LogStarted(string version, int processId, string state);

    [LoggerMessage(Level = LogLevel.Information, Message = "Engine stopped")]
    private partial void LogStopped();
}
