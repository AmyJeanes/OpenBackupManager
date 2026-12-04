using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;
using OpenBackupManager.Rclone;

namespace OpenBackupManager.Cli.Tests;

public class DaemonTests
{
    private const string Started = "started, process";
    private const string StartedRclone = "Started rclone for remote test";

    private readonly List<Tool> _running = [];
    private readonly List<string> _homes = [];

    [TearDown]
    public void TearDown()
    {
        try
        {
            foreach (var daemon in _running)
            {
                daemon.Dispose();
            }

            // An engine that couldn't start never made its home
            foreach (var home in _homes.Where(Directory.Exists))
            {
                Directory.Delete(home, recursive: true);
            }
        }
        finally
        {
            // NUnit uses one instance for every test in the class, so a failed clean-up mustn't be left to the next
            _running.Clear();
            _homes.Clear();
        }
    }

    [Test]
    public void Runs_AndLogsToItsOwnFiles()
    {
        var home = NewHome();
        Daemon(home).WaitFor(Started);

        // The console gets each line just before the file does
        Assert.That(() => Log(home), Does.Contain(Started).After(30_000, 100));
        Assert.That(Directory.GetFiles(Path.Combine(home, "logs"), "engine-*.log"), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Killed_ItsRcloneGoesToo()
    {
        var home = NewHome();
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.toml"), "[[remotes]]\nid = \"test\"\nname = \"test\"\nroot = \"\"\n");
        Directory.CreateDirectory(Path.Combine(home, "rclone"));
        File.WriteAllText(Path.Combine(home, "rclone", "test.conf"), "[test]\ntype = local\n");
        var daemon = Daemon(home);
        daemon.WaitFor(StartedRclone);
        using var client = new RcClient(Directory.GetFiles(Path.Combine(home, "run"), "rc-*.sock").Single());
        using var rclone = Process.GetProcessById((await client.PidAsync(CancellationToken.None)).Pid);

        daemon.Kill();
        // Nothing takes it with the engine there, so the next engine stops it
        Tool? next = null;
        if (OperatingSystem.IsMacOS())
        {
            next = Daemon(home);
            next.WaitFor(StartedRclone);
        }

        try
        {
            Assert.That(() => rclone.HasExited, Is.True.After(10_000, 100));
        }
        finally
        {
            // Asked to stop because TearDown's kill would leave its rclone running too
            if (OperatingSystem.IsMacOS() && next is not null)
            {
                next.Signal(PosixSignal.SIGTERM);
                next.WaitForExit();
            }
        }
    }

    [Test]
    public void ASecondOne_ForTheSameHome_Exits()
    {
        var home = NewHome();
        var first = Daemon(home);
        first.WaitFor(Started);

        var (exitCode, output) = Tool.Run("obmd", "--home", home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("already running"));
            Assert.That(first.HasExited, Is.False);
        }
    }

    [Test]
    public void WontStart_WhileConfigHasAMistake()
    {
        var home = NewHome();
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.toml"), "secret-store = \"vault\"\n");

        var (exitCode, output) = Tool.Run("obmd", "--home", home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain($"obmd: {Path.Combine(home, "config.toml")} has an error on line 1: `secret-store` should be one of: ")
                .And.Contain("The engine won't start until it's fixed"));
        }
    }

    // Only the tray app and obm service install use it
    [TestCase("app")]
    [TestCase("service")]
    public void StartedBy_Runs_ButIsntListed(string startedBy)
    {
        Daemon(NewHome(), "--started-by", startedBy).WaitFor(Started);

        Assert.That(Tool.Run("obmd", "--help").Output, Does.Not.Contain("--started-by"));
    }

    [Test]
    public void AnotherHome_RunsAlongside()
    {
        Daemon(NewHome()).WaitFor(Started);

        Assert.That(() => Daemon(NewHome()).WaitFor(Started), Throws.Nothing);
    }

    [Test]
    public void OnceOneDies_AnotherCanStart()
    {
        var home = NewHome();
        var first = Daemon(home);
        first.WaitFor(Started);

        first.Kill();

        Assert.That(() => Daemon(home).WaitFor(Started), Throws.Nothing);
    }

    // As Ctrl+C and service managers ask it to. Windows can't signal another process, so there it's checked by hand
    [TestCase(PosixSignal.SIGINT, "Ctrl+C was pressed")]
    [TestCase(PosixSignal.SIGQUIT, "it was sent SIGQUIT")]
    [TestCase(PosixSignal.SIGTERM, "it was sent SIGTERM")]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void Stops_WhenAsked_SayingWhyFirst(PosixSignal signal, string why)
    {
        var daemon = Daemon(NewHome());
        daemon.WaitFor(Started);

        daemon.Signal(signal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(daemon.WaitForExit(), Is.Zero);
            Assert.That(daemon.Output, Does.Contain("Engine stopped"));
            Assert.That(daemon.Output.IndexOf("Stopping because " + why, StringComparison.Ordinal), Is.InRange(0, daemon.Output.IndexOf("Engine stopped", StringComparison.Ordinal)));
        }
    }

    // As a daemon does, where SIGHUP would otherwise end it
    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void ReadsConfigAgain_OnSIGHUP()
    {
        var home = NewHome();
        var daemon = Daemon(home);
        daemon.WaitFor(Started);

        daemon.Signal(PosixSignal.SIGHUP);

        daemon.WaitFor("SIGHUP received: reloading `config.toml`");
        Assert.That(Tool.Run("obm", "status", "--home", home).ExitCode, Is.Zero, daemon.Output);
    }

    [Test]
    public void AHomeThatsAFile_SaysWhy()
    {
        var home = Path.Combine(Path.GetTempPath(), "obm-tests-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(home, "");
        try
        {
            var (exitCode, output) = Tool.Run("obmd", "--home", home);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(1));
                Assert.That(output, Does.Contain("obmd: the engine can't keep its state in " + home));
            }
        }
        finally
        {
            File.Delete(home);
        }
    }

    // As in a container whose /config belongs to another user
    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void AHomeItCantWriteTo_SaysWhy()
    {
        Assume.That(Environment.UserName, Is.Not.EqualTo("root"), "root can write to it anyway");
        var home = NewHome();
        Directory.CreateDirectory(home);
        File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (exitCode, output) = Tool.Run("obmd", "--home", home);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(1));
                Assert.That(output, Does.Contain("obmd: the engine can't keep its state in " + home));
                Assert.That(output, Does.Not.Contain("Unhandled exception"));
            }
        }
        finally
        {
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // As on a read-only disk (no sign of another engine). A lock file linked to itself can't be opened either
    [Test]
    [Platform(Exclude = "Win")]
    public void ALockFileItCantOpen_IsntTakenForARunningEngine()
    {
        var home = NewHome();
        Directory.CreateDirectory(home);
        File.CreateSymbolicLink(Path.Combine(home, "engine.lock"), "engine.lock");

        var (exitCode, output) = Tool.Run("obmd", "--home", home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("obmd: the engine can't keep its state in " + home));
            Assert.That(output, Does.Not.Contain("already running"));
        }
    }

    [Test]
    [Platform(Exclude = "Win")]
    public void RemovingSecrets_WithALockFileItCantOpen_SaysWhy()
    {
        var home = NewHome();
        Directory.CreateDirectory(home);
        File.CreateSymbolicLink(Path.Combine(home, "engine.lock"), "engine.lock");

        var (exitCode, output) = Tool.Run("obmd", "--remove-secrets", "--home", home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain($"obmd: the engine's lock in {home} can't be taken, so its secrets can't be removed"));
        }
    }

    // As when the disk is full: the lock it made before still opens, but the running file can't be written
    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void AHomeMadeReadOnlyAfterItsLock_SaysWhy()
    {
        Assume.That(Environment.UserName, Is.Not.EqualTo("root"), "root can write to it anyway");
        var home = NewHome();
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "engine.lock"), "");
        File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (exitCode, output) = Tool.Run("obmd", "--home", home);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(1), output);
                Assert.That(output, Does.Contain("obmd: the engine can't keep its state in " + home));
                Assert.That(output, Does.Not.Contain("Unhandled exception"));
            }
        }
        finally
        {
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Its log can't write its last lines as it's closed
    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void Stops_WhenItsLogsDiskIsFull()
    {
        var home = NewHome();
        Directory.CreateDirectory(Path.Combine(home, "logs"));
        File.CreateSymbolicLink(Path.Combine(home, "logs", "engine-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log"), "/dev/full");
        var daemon = Daemon(home);
        daemon.WaitFor(Started);

        daemon.Signal(PosixSignal.SIGTERM);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(daemon.WaitForExit(), Is.Zero, daemon.Output);
            Assert.That(daemon.Output, Does.Contain("Engine stopped").And.Not.Contain("Unhandled exception"));
        }
    }

    [Test]
    public void AHomeTooLongForItsSockets_SaysWhy()
    {
        var home = NewHome(new string('x', 120));

        var (exitCode, output) = Tool.Run("obmd", "--home", home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("obmd: The engine's socket").And.Contain("--home"));
            Assert.That(output, Does.Not.Contain("BackgroundService").And.Not.Contain("[FTL]"), "Only the real reason");
        }
    }

    // As a .deb or .rpm does when it's upgraded. Nothing would start it again, so it carries on with the version before
    [Test]
    [Platform(Exclude = "Win")]
    public void AnUpdate_StartedByHand_IsReported()
    {
        var home = NewHome();
        var obmd = CopyOfObmd();
        var daemon = Tool.Start(obmd, "--home", home);
        _running.Add(daemon);
        daemon.WaitFor(Started);

        Tool.Update(obmd);

        daemon.WaitFor("is installed, but this engine runs the version before it until it's restarted");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Tool.Run("obm", "status", "--home", home).Output, Does.Contain($"Installed: {AppVersion.Current} (runs once you restart the engine)"));
            Assert.That(daemon.HasExited, Is.False);
        }
    }

    // Its service restarts it into the new version
    [Test]
    [Platform(Exclude = "Win")]
    public void AnUpdate_StartedByItsService_Exits()
    {
        var obmd = CopyOfObmd();
        var daemon = Tool.Start(obmd, "--home", NewHome(), "--started-by", "service");
        _running.Add(daemon);
        daemon.WaitFor(Started);

        Tool.Update(obmd);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(daemon.WaitForExit(), Is.EqualTo(75));
            Assert.That(daemon.Output, Does.Contain("is installed, so the engine is restarting to run it").And.Contain("Engine stopped"));
        }
    }

    // A new engine wouldn't start with the error, and its service would soon give up on it
    [Test]
    [Platform(Exclude = "Win")]
    public void AnUpdate_StartedByItsService_WaitsForAnErrorInConfigTomlToBeFixed()
    {
        var home = NewHome();
        var config = Path.Combine(home, "config.toml");
        var obmd = CopyOfObmd();
        var daemon = Tool.Start(obmd, "--home", home, "--started-by", "service");
        _running.Add(daemon);
        daemon.WaitFor(Started);
        File.WriteAllText(config, "version = 1\n[updates]\nprereleases = \"yes\"\n");
        daemon.WaitFor("The last good settings stay in use");

        Tool.Update(obmd);

        daemon.WaitFor("is installed, but `config.toml` has an error a new engine wouldn't start with. This one keeps running until it's fixed");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Tool.Run("obm", "status", "--home", home).Output, Does.Contain($"Installed: {AppVersion.Current} (runs once `config.toml`'s error is fixed)"));
            Assert.That(daemon.HasExited, Is.False);
        }

        File.WriteAllText(config, "version = 1\n");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(daemon.WaitForExit(), Is.EqualTo(75));
            Assert.That(daemon.Output, Does.Contain("is installed, so the engine is restarting to run it"));
        }
    }

    [Test]
    [Platform(Exclude = "Win")]
    public void RemovingObmd_StopsTheEngine()
    {
        var obmd = CopyOfObmd();
        var daemon = Tool.Start(obmd, "--home", NewHome(), "--started-by", "service");
        _running.Add(daemon);
        daemon.WaitFor(Started);

        File.Delete(obmd);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(daemon.WaitForExit(), Is.Zero);
            Assert.That(daemon.Output, Does.Contain($"{obmd} has been removed, so the engine is stopping"));
        }
    }

    // So the service manager doesn't fail to start it at each sign-in, once its package is removed
    [Test]
    [Platform(Exclude = "Win")]
    public void RemovingObmd_RemovesItsService()
    {
        var obmd = CopyOfObmd();
        var service = Path.Combine(Directory.CreateDirectory(NewHome()).FullName, "openbackupmanager-test.service");
        File.WriteAllText(service, "");
        var daemon = Tool.Start(obmd, "--home", NewHome(), "--started-by", "service", "--service-file", service);
        _running.Add(daemon);
        daemon.WaitFor(Started);

        File.Delete(obmd);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(daemon.WaitForExit(), Is.Zero);
            Assert.That(service, Does.Not.Exist);
        }
    }

#if DEBUG
    [Test]
    [Explicit("Crashes obmd, which the system records")]
    [Category("Sandbox")]
    public async Task ACrash_IsReported()
    {
        var home = NewHome();
        var daemon = Daemon(home);
        daemon.WaitFor(Started);

        await CrashAsync(home, CrashParams.OnAnotherThread);
        var exitCode = daemon.WaitForExit();

        using (Assert.EnterMultipleScope())
        {
            // On Windows, .NET's exception code, or the fail-fast code NativeAOT ends with. SIGABRT elsewhere
            var crashed = !OperatingSystem.IsWindows() ? 134 : Tool.Published is null ? unchecked((int)0xE0434352) : unchecked((int)0xC0000409);
            Assert.That(exitCode, Is.EqualTo(crashed));
            Assert.That(
                Report(home),
                Does.StartWith("obmd closed unexpectedly")
                    .And.Contain("System.InvalidOperationException: Test crash on another thread")
                    .And.Contain(Started));
            Assert.That(File.Exists(Path.Combine(home, "engine.running")), Is.False);
        }
    }

    // On Windows, from Windows' records. On macOS and Linux from the running file it left, with whatever the OS kept
    [Test]
    [Explicit("Crashes obmd, which the system records")]
    [Category("Sandbox")]
    public async Task ACrashNETNeverSaw_IsFoundAtTheNextStart()
    {
        var home = NewHome();
        var crashed = Daemon(home);
        crashed.WaitFor(Started);
        await CrashAsync(home, CrashParams.FailFast);
        crashed.WaitForExit();

        var next = Daemon(home);
        next.WaitFor(Started);

        if (OperatingSystem.IsWindows())
        {
            Assert.That(Report(home), Does.StartWith("obmd closed unexpectedly").And.Contain("Windows recorded this").And.Contain("Test crash that fails fast"));
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Report(home), Does.StartWith("obmd closed unexpectedly").And.Contain(Started));
                Assert.That(next.Output, Does.Contain("The last run closed unexpectedly. Its crash report is crash-"));
            }
        }
    }
#endif

    [Test]
    public async Task Stopping_LeavesNothingToReport()
    {
        var home = NewHome();
        var stopped = Daemon(home);
        stopped.WaitFor(Started);
        using (var engine = await ConnectAsync(home))
        {
            await engine.StopAsync("the test asked", CancellationToken.None);
        }

        stopped.WaitForExit();
        var next = Daemon(home);
        next.WaitFor(Started);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.Output, Does.Not.Contain("The last run"));
            Assert.That(Directory.Exists(Path.Combine(home, "crashes")), Is.False);
        }
    }

    private static async Task<EngineClient> ConnectAsync(string home) =>
        (await EngineClient.ConnectAsync(AppPaths.InHome(home), TimeSpan.FromSeconds(10), CancellationToken.None))!;

#if DEBUG
    private static async Task CrashAsync(string home, string how)
    {
        using var engine = await ConnectAsync(home);
        await engine.CrashAsync(how, CancellationToken.None);
    }
#endif

    private static string Report(string home) =>
        File.ReadAllText(Directory.GetFiles(Path.Combine(home, "crashes"), "crash-*-engine.txt").Single());

    private Tool Daemon(string home, params string[] options)
    {
        var daemon = Tool.Start("obmd", ["--home", home, .. options]);
        _running.Add(daemon);
        return daemon;
    }

    private string CopyOfObmd()
    {
        var folder = NewHome();
        Tool.CopyTo(folder);
        return Path.Combine(folder, "obmd");
    }

    // Read while the engine still has it open
    private static string Log(string home)
    {
        var logs = Directory.Exists(Path.Combine(home, "logs")) ? Directory.GetFiles(Path.Combine(home, "logs"), "engine-*.log") : [];
        if (logs.Length == 0)
        {
            return "";
        }

        using var log = new StreamReader(new FileStream(logs[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return log.ReadToEnd();
    }

    private string NewHome(string suffix = "")
    {
        var home = Path.Combine(Path.GetTempPath(), "obm-tests-" + Guid.NewGuid().ToString("N")[..8] + suffix);
        _homes.Add(home);
        return home;
    }
}
