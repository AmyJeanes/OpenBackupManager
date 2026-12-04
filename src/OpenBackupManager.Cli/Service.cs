using System.Diagnostics;
using System.Globalization;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Configuration;
using OpenBackupManager.Core.Platform;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli;

// obm service install and uninstall: the engine from sign-in on macOS and Linux, through the OS's service manager
internal static class Service
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    public static async Task<int> InstallAsync(AppPaths paths, EngineService service, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(service.Obmd))
            {
                throw new ServiceException($"can't install the engine: `obmd` isn't beside `obm`, at {service.Obmd}");
            }

            CheckConfig(paths);
            service.Install();
            await TakeOverAsync(paths, cancellationToken);
            service.Start();
            var status = await StartedAsync(paths, service, cancellationToken)
                ?? throw new ServiceException($"the service didn't start the engine. {service.HowToCheck} might say why");
            var inSecretService = status.Secrets.Store == SecretStoreKind.SecretService.Name();

            if (service.SwitchedOff)
            {
                Console.WriteLine($"The engine is running, but won't start when you sign in because `obmd` is switched off in {service.WhereToSwitchOn}");
            }
            else if (service is SystemdService && SystemdService.Lingering)
            {
                Console.WriteLine("The engine is running, and starts whenever the computer does");
                if (inSecretService)
                {
                    Console.WriteLine(SystemdService.LockedWhileSignedOut);
                }
            }
            else
            {
                Console.WriteLine("The engine is running, and starts whenever you sign in");
                if (service is SystemdService)
                {
                    Console.WriteLine("It stops once you've signed out everywhere. To keep it running, such as on a server, run `loginctl enable-linger`");
                    if (inSecretService)
                    {
                        Console.WriteLine(SystemdService.LockedWhileSignedOut);
                    }
                }
            }

            return 0;
        }
        catch (Exception e) when (e is ServiceException or EngineException)
        {
            await Console.Error.WriteLineAsync("obm: " + e.Message, cancellationToken);
            return 1;
        }
    }

    public static async Task<int> UninstallAsync(AppPaths paths, EngineService service, CancellationToken cancellationToken)
    {
        if (!service.IsInstalled)
        {
            Console.WriteLine("The engine isn't installed as a service");
            return 0;
        }

        try
        {
            service.Uninstall();
            await StopRunningAsync(paths, "`obm service uninstall` removed the service", cancellationToken);
        }
        catch (Exception e) when (e is ServiceException or EngineException)
        {
            await Console.Error.WriteLineAsync("obm: " + e.Message, cancellationToken);
            return 1;
        }

        Console.WriteLine("The engine has stopped, and no longer starts when you sign in");
        return 0;
    }

    // An engine can still be running once its service has stopped, such as one started by hand. False if none was
    internal static async Task<bool> StopRunningAsync(AppPaths paths, string reason, CancellationToken cancellationToken)
    {
        using var engine = await EngineClient.ConnectAsync(paths, cancellationToken);
        if (engine is null)
        {
            return false;
        }

        await StopAsync(engine, (await engine.StatusAsync(cancellationToken)).ProcessId, reason, cancellationToken);
        return true;
    }

    // The service's engine wouldn't start, and its service manager would try again until it gave up. Without this
    // shell's variables, because the service doesn't have them
    private static void CheckConfig(AppPaths paths)
    {
        ConfigProblem? error;
        try
        {
            error = new ConfigFile(paths.ConfigFile, _ => null).Read().Problems.FirstOrDefault(p => p.IsError);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ServiceException($"{paths.ConfigFile} can't be read, so the engine wouldn't start: {e.Message.TrimEnd('.')}");
        }

        if (error is not null)
        {
            throw new ServiceException($"{paths.ConfigFile} has an error on line {error.Line}, so the engine wouldn't start: {error.Message(CultureInfo.InvariantCulture)}");
        }
    }

    // An engine started another way would keep the service's from starting, because only one runs for each home.
    // The service's own is left for installing again to restart
    private static async Task TakeOverAsync(AppPaths paths, CancellationToken cancellationToken)
    {
        using var engine = await EngineClient.ConnectAsync(paths, cancellationToken);
        if (engine is null)
        {
            return;
        }

        var status = await engine.StatusAsync(cancellationToken);
        if (status.StartedBy == EngineStarter.Service)
        {
            return;
        }

        Console.WriteLine("Stopping the running engine to let the service start it");
        await StopAsync(engine, status.ProcessId, "`obm service install` is handing over to the service", cancellationToken);
    }

    // It closes the connection as it stops, but holds its lock until it exits, so this waits for that
    internal static async Task StopAsync(EngineClient engine, int processId, string reason, CancellationToken cancellationToken)
    {
        // It can have gone since it said which process it is
        if (!Process.TryGetProcessById(processId, out var found))
        {
            return;
        }

        using var process = found;
        await engine.StopAsync(reason, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StartTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException(string.Create(CultureInfo.InvariantCulture, $"the engine that's running didn't stop within {StartTimeout.TotalSeconds} seconds"));
        }
    }

    // A few seconds at a time, so it can stop waiting once the service manager stops trying. Null if it didn't start it
    private static async Task<StatusResult?> StartedAsync(AppPaths paths, EngineService service, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + StartTimeout;
        while (DateTime.UtcNow < until && !service.HasGivenUp)
        {
            using var engine = await EngineClient.ConnectAsync(paths, cancellationToken);
            if (engine is not null)
            {
                var status = await engine.StatusAsync(cancellationToken);
                return status.StartedBy == EngineStarter.Service ? status : null;
            }

            // Connecting gives up at once on a socket path too long for the OS
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        return null;
    }
}
