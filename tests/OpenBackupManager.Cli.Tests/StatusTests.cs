using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using OpenBackupManager.Core.Configuration;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli.Tests;

public class StatusTests
{
    private string _home = null!;

    [SetUp]
    public void SetUp() => _home = Path.Combine(Path.GetTempPath(), "obm-tests-" + Guid.NewGuid().ToString("N")[..8]);

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    [Test]
    public void ShowsTheRunningEngine()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");

        var (exitCode, output) = Tool.Run("obm", "status", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Does.Contain("The engine is running"));
            Assert.That(output, Does.Contain("Version: " + typeof(Status).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion));
            Assert.That(output, Does.Contain("Process: " + daemon.Id.ToString(CultureInfo.InvariantCulture)));
            Assert.That(output, Does.Contain("Started by: you or another program"));
            Assert.That(output, Does.Contain("Home: " + _home));
        }
    }

    [Test]
    public void Json_IsTheEnginesRecord()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");

        using var obm = Tool.Start("obm", "status", "--json", "--home", _home);
        Assert.That(obm.WaitForExit(), Is.Zero, obm.Output);
        using var status = JsonDocument.Parse(obm.Stdout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.RootElement.GetProperty("processId").GetInt32(), Is.EqualTo(daemon.Id));
            Assert.That(status.RootElement.GetProperty("config").GetString(), Is.EqualTo(_home));
        }
    }

    // A script checks the exit code, and only reads what's printed when there's a record
    [Test]
    public void Json_NoEngine_PrintsOnlyTheError()
    {
        using var obm = Tool.Start("obm", "status", "--json", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(obm.WaitForExit(), Is.EqualTo(1));
            Assert.That(obm.Stdout, Is.Empty);
            Assert.That(obm.Stderr, Does.Contain("the engine isn't running"));
        }
    }

    // .NET looks for a bare name in the current folder first, so a program of the same name there would run instead
    [Test]
    [Platform("Linux")]
    [SupportedOSPlatform("linux")]
    public void NoEngine_DoesntRunAProgramInTheCurrentFolder()
    {
        var folder = Path.Combine(_home, "here");
        Directory.CreateDirectory(folder);
        var planted = Path.Combine(folder, "systemctl");
        File.WriteAllText(planted, "#!/bin/sh\ntouch \"$0.ran\"\n");
        File.SetUnixFileMode(planted, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var (exitCode, output) = Tool.RunIn(folder, "obm", "status", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), output);
            Assert.That(output, Does.Contain("the engine isn't running"));
            Assert.That(planted + ".ran", Does.Not.Exist);
        }
    }

    [Test]
    public void SaysTheAppStartedIt()
    {
        using var daemon = Tool.Start("obmd", "--home", _home, "--started-by", "app");
        daemon.WaitFor("started, process");

        Assert.That(Tool.Run("obm", "status", "--home", _home).Output, Does.Contain("Started by: the app"));
    }

    [Test]
    public void NoEngine_ExitsWithAnError()
    {
        var (exitCode, output) = Tool.Run("obm", "status", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("the engine isn't running"));
        }
    }

    [Test]
    public void OnceTheEngineDies_ItsNotRunning()
    {
        using (var daemon = Tool.Start("obmd", "--home", _home))
        {
            daemon.WaitFor("started, process");
            daemon.Kill();
        }

        var (exitCode, output) = Tool.Run("obm", "status", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("the engine isn't running"));
        }
    }

    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void AHomeItCantOpen_SaysSo()
    {
        Assume.That(Environment.UserName, Is.Not.EqualTo("root"), "root can open it anyway");
        Directory.CreateDirectory(_home);
        File.SetUnixFileMode(_home, UnixFileMode.None);
        try
        {
            var (exitCode, output) = Tool.Run("obm", "status", "--home", _home);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(1));
                Assert.That(output, Does.Contain("Can't open " + Path.Combine(_home, "run", "engine.sock")));
                Assert.That(output, Does.Not.Contain("Unhandled exception"));
            }
        }
        finally
        {
            File.SetUnixFileMode(_home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    [Platform(Exclude = "Win")]
    public void AHomeThatsAFile_SaysSo()
    {
        File.WriteAllText(_home, "");
        try
        {
            var (exitCode, output) = Tool.Run("obm", "status", "--home", _home);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(1));
                Assert.That(output, Does.Contain("Can't open " + Path.Combine(_home, "run", "engine.sock")));
                Assert.That(output, Does.Not.Contain("Unhandled exception"));
            }
        }
        finally
        {
            File.Delete(_home);
        }
    }

    [Test]
    public void SaysWhereSecretsAreKept()
    {
        Directory.CreateDirectory(_home);
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");

        Assert.That(
            Tool.Run("obm", "status", "--home", _home).Output,
            Does.Contain($"Secrets: in {Path.Combine(_home, "secrets.json")}, protected only by its permissions"));
    }

    [Test]
    public void ShowsWhatsWrongWithConfig_WhileItsStillRunning()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        File.WriteAllText(Path.Combine(_home, "config.toml"), "colour = \"blue\"\n[updates]\nprereleases = \"yes\"\n");
        daemon.WaitFor("The last good settings stay in use");

        var (exitCode, output) = Tool.Run("obm", "status", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Does.Contain(string.Join(
                Environment.NewLine,
                "  config.toml has an error, so its latest changes aren't applied:",
                "    Error on line 3: updates.prereleases should be true or false",
                "    Warning on line 1: colour isn't a known setting")));
        }
    }

    [Test]
    public void ConfigWithNoProblems_ShowsNothing() =>
        Assert.That(Status.ConfigProblems([], CultureInfo.InvariantCulture), Is.Empty);

    [Test]
    public void ConfigWithOnlyWarnings_SaysItsStillUsed() =>
        Assert.That(
            Status.ConfigProblems([new ConfigProblem(2, ConfigProblemKind.UnknownSection, IsError: false, "colours")], CultureInfo.InvariantCulture),
            Is.EqualTo(["config.toml has a warning, but its settings are applied:", "  Warning on line 2: [colours] isn't a known section"]));

    [Test]
    public void ConfigWithSeveral_SaysSo()
    {
        var two = Status.ConfigProblems(
            [new ConfigProblem(1, ConfigProblemKind.VersionTooLow, IsError: true), new ConfigProblem(3, ConfigProblemKind.RemoteNeedsId, IsError: true)],
            CultureInfo.InvariantCulture);

        Assert.That(two.First(), Is.EqualTo("config.toml has errors, so its latest changes aren't applied:"));
    }

    [Test]
    public void SecretsFromTheEnvironment_AreNamed() =>
        Assert.That(
            Status.SecretNotes(StatusWith(new SecretsStatus("file", "/config/secrets.json", ["OBM_RCLONE_CONFIG_SECRET_FILE"]), remotes: 1), inDocker: true),
            Is.EqualTo(["Secrets from the environment: OBM_RCLONE_CONFIG_SECRET_FILE"]));

    // As a copy of /config, such as a NAS's appdata backup, would hold both
    [Test]
    public void InDocker_APasswordBesideItsConfig_SaysHowToKeepItElsewhere() =>
        Assert.That(
            Status.SecretNotes(StatusWith(new SecretsStatus("file", "/config/secrets.json"), remotes: 1), inDocker: true),
            Is.EqualTo([
                "Warning: a backup of /config can open your remotes, because the password protecting them is kept there too",
                "To keep it elsewhere: https://amyjeanes.github.io/OpenBackupManager/docker/#moving-the-password",
            ]));

    [Test]
    public void InDocker_WithNoRemotes_SaysNothingOfThePassword() =>
        Assert.That(Status.SecretNotes(StatusWith(new SecretsStatus("file", "/config/secrets.json"), remotes: 0), inDocker: true), Is.Empty);

    // Where the file store is the user's own choice
    [Test]
    public void OutsideDocker_SaysNothingOfThePassword() =>
        Assert.That(Status.SecretNotes(StatusWith(new SecretsStatus("file", "/home/me/.local/state/openbackupmanager/secrets.json"), remotes: 1), inDocker: false), Is.Empty);

    [Test]
    public void WithNoRemotes_ShowsNothing() =>
        Assert.That(Status.Remotes([], DateTimeOffset.UtcNow, CultureInfo.InvariantCulture), Is.Empty);

    [Test]
    public void Remotes_SayHowEachIsDoing()
    {
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        var lines = Status.Remotes(
            [
                new RemoteStatus("onedrive", "Work OneDrive", RemoteState.Running),
                new RemoteStatus("starting", "Starting", RemoteState.Starting),
                new RemoteStatus("nas", "NAS", RemoteState.Retrying, RemoteReason.Exited, "1", now.AddSeconds(3.5)),
                new RemoteStatus("work", "Work", RemoteState.NeedsSetup, RemoteReason.NoPassword),
                new RemoteStatus("old", "Old", RemoteState.Stopped, RemoteReason.Bug, "Something went wrong"),
                new RemoteStatus("locked", "Locked", RemoteState.WaitingForSecrets, RemoteReason.SecretStoreLocked, "secret-service", now.AddSeconds(10)),
            ],
            now,
            CultureInfo.InvariantCulture);

        Assert.That(lines, Is.EqualTo((string[])[
            "Remotes:",
            "  Work OneDrive (onedrive): running",
            "  Starting (starting): starting",
            "  NAS (nas): trying again in 4s because rclone stopped with exit code 1",
            "  Work (work): needs setting up because the password for its rclone config isn't in the secret store",
            "  Old (old): stopped because a bug stopped it: Something went wrong. The engine's log has more",
            "  Locked (locked): waiting because Secret Service is locked",
            "Try one again now with obm remote retry <id>",
            "Set one up again with obm remote add --id <id>",
        ]));
    }

    // Because only one that needs setting up can be
    [Test]
    public void RemotesNoneNeedingSetUp_SayNothingOfSettingUpAgain()
    {
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        Assert.That(
            Status.Remotes([new RemoteStatus("nas", "NAS", RemoteState.Retrying, RemoteReason.Exited, "1", now.AddSeconds(2))], now, CultureInfo.InvariantCulture),
            Is.EqualTo((string[])[
                "Remotes:",
                "  NAS (nas): trying again in 2s because rclone stopped with exit code 1",
                "Try one again now with obm remote retry <id>",
            ]));
    }

    [Test]
    public void RemotesAllRunning_SayNothingOfTryingAgain() =>
        Assert.That(
            Status.Remotes([new RemoteStatus("onedrive", "OneDrive", RemoteState.Running)], DateTimeOffset.UtcNow, CultureInfo.InvariantCulture),
            Is.EqualTo((string[])["Remotes:", "  OneDrive (onedrive): running"]));

    [TestCase("credential-manager", null, "in Credential Manager")]
    [TestCase("keychain", null, "in the login Keychain")]
    [TestCase(null, null, "no store chosen yet. Choose one with secret-store in config.toml: secret-service or file")]
    public void Secrets(string? store, string? file, string expected) =>
        Assert.That(Status.Secrets(new SecretsStatus(store, file), OSPlatform.Linux), Is.EqualTo(expected));

    [TestCase(0, "0s")]
    [TestCase(65, "1m 5s")]
    [TestCase(3600, "1h 0m 0s")]
    [TestCase(90061, "1d 1h 1m 1s")]
    public void Uptime(int seconds, string expected) =>
        Assert.That(Status.Uptime(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));

    private static StatusResult StatusWith(SecretsStatus secrets, int remotes) =>
        new(
            "1.2.3",
            4321,
            DateTimeOffset.UtcNow,
            "/config",
            "/config",
            EngineStarter.Other,
            secrets,
            [],
            [.. Enumerable.Range(1, remotes).Select(i => new RemoteStatus($"remote-{i}", $"Remote {i}", RemoteState.Running))]);
}
