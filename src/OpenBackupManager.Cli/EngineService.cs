using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OpenBackupManager.Core;

namespace OpenBackupManager.Cli;

// What obm service install sets up with the OS's own service manager to keep the engine running, as the user. Each
// home has its own, so homes run side by side as they do by hand
internal abstract class EngineService(string? home, string obmd, string obm, Func<string, string?> environment)
{
    // Null for the OS's usual folders
    public string? Home { get; } = home is null ? null : Path.TrimEndingDirectorySeparator(home);

    public string Obmd { get; } = obmd;

    public string Obm { get; } = obm;

    // Where its definition is written
    public abstract string File { get; }

    public bool IsInstalled => System.IO.File.Exists(File);

    // A command that shows what the service manager knows of it, such as why the engine isn't running
    public abstract string HowToCheck { get; }

    // Whether the service manager has stopped starting an engine that keeps failing. launchd never does
    public virtual bool HasGivenUp => false;

    // Whether the user has switched it off in the OS's settings, at WhereToSwitchOn. Only macOS has this
    public virtual bool SwitchedOff => false;

    public virtual string? WhereToSwitchOn => null;

    protected Func<string, string?> Environment { get; } = environment;

    // Named from the home's path, so each home's is found again from the same --home, however it's written
    protected string? HomeKey => Home is null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(AppHome.Normalize(Home))))[..16];

    // With its own file, which the engine removes if obmd is removed
    protected IEnumerable<string> Arguments => [Obmd, "--started-by", "service", "--service-file", File, .. HomeArguments];

    protected IEnumerable<string> ReloadArguments => [Obm, "config", "reload", .. HomeArguments];

    private IEnumerable<string> HomeArguments => Home is null ? [] : ["--home", Home];

    // Null on Windows, where the tray app starts the engine at sign-in
    public static EngineService? ForThisOS(string? home)
    {
        var obmd = Path.Combine(AppContext.BaseDirectory, "obmd");
        var obm = Path.Combine(AppContext.BaseDirectory, "obm");
        return OperatingSystem.IsMacOS() ? new LaunchAgent(home, obmd, obm, System.Environment.GetEnvironmentVariable)
            : OperatingSystem.IsLinux() ? new SystemdService(home, obmd, obm, System.Environment.GetEnvironmentVariable, SystemdService.SystemdEnvironment())
            : null;
    }

    // Writes it, replacing one already there, and does everything else that can fail short of starting the engine, so
    // an engine started another way only has to stop once nothing else can
    public abstract void Install();

    // Starts the engine once it's installed, replacing one it started before
    public abstract void Start();

    // Stops the engine and removes it
    public abstract void Uninstall();

    // A service gets none of the shell's environment, so it's given the folders obm uses here, or the engine would keep
    // its files somewhere else. A home has everything in it
    protected IEnumerable<(string Name, string Value)> Variables(params string[] names) =>
        Home is not null ? [] : names.Where(name => !string.IsNullOrEmpty(Environment(name))).Select(name => (name, Environment(name)!));

    // A ServiceException that names the path, so obm says in one line what it couldn't change. Something run with sudo
    // can leave a folder belonging to root
    protected static void OnDisk(string path, Action change)
    {
        try
        {
            change();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ServiceException($"{path} can't be changed: {e.Message.TrimEnd('.')}. Check who owns it, and the folders it's in");
        }
    }

    protected static void Run(string program, params string[] arguments)
    {
        var (exitCode, output) = TryRun(program, arguments);
        if (exitCode != 0)
        {
            throw new ServiceException($"`{program} {string.Join(' ', arguments)}` failed: {output}");
        }
    }

    // Its exit code and everything it printed
    protected static (int ExitCode, string Output) TryRun(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(SystemPrograms.Find(program), arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        try
        {
            using var process = Process.Start(start)!;
            // Disposing the process leaves open the streams it handed out, so each run would keep two files open until
            // a GC. Waiting for an engine to stop runs launchctl ten times a second, and macOS allows 256 open files
            // (https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.cs#L844)
            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            var output = stdout.ReadToEndAsync();
            var errors = stderr.ReadToEndAsync();
            process.WaitForExit();
            return (process.ExitCode, string.Join(' ', new[] { output.Result, errors.Result }.Select(text => text.Trim()).Where(text => text.Length > 0)));
        }
        catch (Win32Exception e)
        {
            throw new ServiceException($"`{program}` isn't here, so the engine can't be installed as a service", e);
        }
    }
}

internal sealed class ServiceException : Exception
{
    public ServiceException(string message)
        : base(message)
    {
    }

    public ServiceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
