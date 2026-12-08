using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;
using OpenBackupManager.Rclone;
using SetupChoice = OpenBackupManager.Core.Protocol.SetupChoice;
using SetupQuestion = OpenBackupManager.Core.Protocol.SetupQuestion;

namespace OpenBackupManager.Engine.Tests;

// Through the engine's RPC, with rclone's alias backend, which asks one question and needs no network
public class SetupsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private AppPaths _home = null!;
    private IHost? _engine;

    private string RcloneFolder => Path.Combine(_home.State, "rclone");

    private string Target => Path.Combine(_home.State, "files");

    [SetUp]
    public void SetUp()
    {
        _home = AppPaths.InHome(Path.Combine(Path.GetTempPath(), "obm-setups-" + Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(_home.Config);
        File.WriteAllText(_home.ConfigFile, "secret-store = \"file\"\n");
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_engine is not null)
        {
            await _engine.StopAsync();
            _engine.Dispose();
            _engine = null;
        }

        TestFolders.Delete(_home.State);
    }

    [Test]
    public async Task ANewRemote_IsSetUp_ThenAddedToConfig_AndStarted()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        var root = await client.AnswerSetupAsync("nas", Target, CancellationToken.None);
        var confirm = await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);
        var last = await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.Name, Is.EqualTo("remote"));
            Assert.That(root.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(confirm.Question?.Name, Is.EqualTo(SetupQuestion.RootConfirm));
            Assert.That(confirm.Question?.Folder, Is.EqualTo(new RootFolder("Backups/", RootFolderState.Missing, 0, 0)));
            Assert.That(last.Question, Is.Null);
            Assert.That(last.Remote, Is.EqualTo(new RemoteStatus("nas", "NAS", RemoteState.Running)));
            // Made by the check that it can hold files, which leaves nothing behind
            Assert.That(Directory.EnumerateFileSystemEntries(Path.Combine(Target, "Backups")), Is.Empty);
            Assert.That(
                await File.ReadAllTextAsync(_home.ConfigFile),
                Is.EqualTo("secret-store = \"file\"\n\n[[remotes]]\nid = \"nas\"\nname = \"NAS\"\nroot = \"Backups/\"\n"));
            Assert.That(RcloneConfigFile.IsEncrypted(Path.Combine(RcloneFolder, "nas.conf")), Is.True);
            Assert.That(Directory.GetFiles(RcloneFolder).Select(Path.GetFileName), Is.EqualTo(["nas.conf"]));
            Assert.That(await StateAsync(client, "nas", RemoteState.Running), Is.EqualTo(RemoteState.Running));
            Assert.That((await client.ListRemotesAsync(CancellationToken.None)).Remotes.Single().Name, Is.EqualTo("NAS"));
        }
    }

    // The backend's own code answers rclone's question, and the setup carries straight on
    [Test]
    public async Task AQuestionItsHookAnswers_IsntAsked()
    {
        await StartAsync(services => services.AddKeyedSingleton<IPresetHook>("alias", new FakeHook(asked => asked.Name == "remote" ? Hooked.Answered(asked, Target) : Hooked.Ask(asked))));
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);

        Assert.That(first.Question?.Name, Is.EqualTo(SetupQuestion.Root));
    }

    [Test]
    public async Task AQuestionItsHookChanges_IsAskedAsChanged()
    {
        await StartAsync(services => services.AddKeyedSingleton<IPresetHook>("alias", new FakeHook(asked => Hooked.Ask(asked with { Help = "Which folder?" }, "it couldn't tell"))));
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.Name, Is.EqualTo("remote"));
            Assert.That(first.Question?.Help, Is.EqualTo("Which folder?"));
        }
    }

    // Set up as advanced, its answer is only the default
    [Test]
    public async Task AQuestionItsHookAnswers_IsAskedWithItAsTheDefault_WhenAdvanced()
    {
        await StartAsync(services => services.AddKeyedSingleton<IPresetHook>("alias", new FakeHook(asked => asked.Name == "remote" ? Hooked.Answered(asked, Target) : Hooked.Ask(asked))));
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS", Advanced: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.Name, Is.EqualTo("remote"));
            Assert.That(first.Question?.Default, Is.EqualTo(Target));
        }
    }

    // As Enter does at rclone's own prompt. Here the default's the hook's, which rclone itself hasn't seen
    [Test]
    public async Task AnEmptyAnswer_GivesTheDefault()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work"));
        await StartAsync(services => services.AddKeyedSingleton<IPresetHook>("alias", new FakeHook(asked => asked.Name == "remote" ? Hooked.Answered(asked, Target) : Hooked.Ask(asked))));
        using var client = await ConnectAsync();
        var step = new SetupStep((await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS", Advanced: true), CancellationToken.None)).Question);
        for (var answered = 0; step.Question is { Name: not SetupQuestion.Root, Error: null } && answered < 5; answered++)
        {
            step = await client.AnswerSetupAsync("nas", "", CancellationToken.None);
        }

        var top = step.Question?.Name == SetupQuestion.Root ? await client.ListFoldersAsync("nas", "", CancellationToken.None) : null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(step.Question?.Name, Is.EqualTo(SetupQuestion.Root), step.Question?.Error);
            Assert.That(top?.Folders, Is.EqualTo<string[]>(["Work"]));
        }
    }

    [Test]
    public async Task OneDrive_HasItsHook()
    {
        await StartAsync();

        Assert.That(_engine!.Services.GetKeyedService<IPresetHook>("onedrive"), Is.TypeOf<OneDriveHook>());
    }

    // rclone's, such as alias's description, which are otherwise left as they are
    [Test]
    public async Task Advanced_AsksTheBackendsAdvancedOptions()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS", Advanced: true), CancellationToken.None);
        var next = await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        Assert.That(next.Question?.Name, Is.EqualTo("description"));
    }

    // Skipping those in config.toml and those still being set up
    [Test]
    public async Task WithoutAnId_ItsMadeFromItsType_NumberedWhenTaken()
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"alias\"\nname = \"alias\"\nroot = \"\"\n");
        await StartAsync();
        using var client = await ConnectAsync();
        using var another = await ConnectAsync();

        var second = await client.SetupRemoteAsync(new SetupRemoteParams("alias", Name: "NAS"), CancellationToken.None);
        var third = await another.SetupRemoteAsync(new SetupRemoteParams("alias", Name: "NAS"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Id, Is.EqualTo("alias-2"));
            Assert.That(third.Id, Is.EqualTo("alias-3"));
        }
    }

    // Nor one whose rclone config is still there, such as while config.toml can't be relied on to list every remote,
    // because finishing would replace it
    [Test]
    public async Task WithoutAnId_ItSkipsOneWithAnRcloneConfig()
    {
        await File.WriteAllTextAsync(_home.ConfigFile, "version = 2\n" + await File.ReadAllTextAsync(_home.ConfigFile));
        Directory.CreateDirectory(RcloneFolder);
        await File.WriteAllTextAsync(Path.Combine(RcloneFolder, "alias.conf"), "[alias]\ntype = local\n");
        await StartAsync();
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", Name: "NAS"), CancellationToken.None);

        Assert.That(first.Id, Is.EqualTo("alias-2"));
    }

    [TestCase("onedrive", "onedrive")]
    [TestCase("google cloud storage", "google-cloud-storage")]
    [TestCase("a-backend-whose-type-is-much-too-long", "a-backend-whose-type-is-much")]
    [TestCase("--", "remote")]
    [TestCase("con", "remote")]
    public void AnId_IsMadeFromAnyType(string type, string expected) =>
        Assert.That(Setups.IdStem(type), Is.EqualTo(expected));

    [Test]
    public void ATakenName_IsNumbered_WhateverItsCase() =>
        Assert.That(Setups.Numbered("OneDrive", ["onedrive", "OneDrive 2", "Work"]), Is.EqualTo("OneDrive 3"));

    // The preset's, rclone's description when it's a name, or else the type, such as for S3's list of providers
    [TestCase("onedrive", "OneDrive")]
    [TestCase("local", "Local or network folder")]
    [TestCase("dropbox", "Dropbox")]
    [TestCase("s3", "s3")]
    public async Task ANewRemote_IsAskedItsNameFirst_WithTheBackendsAsTheDefault(string type, string name)
    {
        await StartAsync();
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams(type), CancellationToken.None);
        var next = await client.AnswerSetupAsync(first.Id, "", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.Name, Is.EqualTo(SetupQuestion.RemoteName));
            Assert.That(first.Question?.Default, Is.EqualTo(name));
            // rclone's first question, or for local outside Windows, where rclone asks nothing, the folder
            Assert.That(next.Question?.Name, Is.Not.Null.And.Not.EqualTo(SetupQuestion.RemoteName));
        }
    }

    // An empty answer takes the default, which is numbered here, because there's already a remote with that name
    [TestCase("", "Alias for an existing remote 2")]
    [TestCase(" Home NAS ", "Home NAS")]
    public async Task TheNameGiven_IsTheOneAdded(string answer, string name)
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"old\"\nname = \"Alias for an existing remote\"\nroot = \"\"\n");
        await StartAsync();
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias"), CancellationToken.None);
        await client.AnswerSetupAsync(first.Id, answer, CancellationToken.None);
        await client.AnswerSetupAsync(first.Id, Target, CancellationToken.None);
        await client.AnswerSetupAsync(first.Id, "Backups", CancellationToken.None);
        await client.AnswerSetupAsync(first.Id, "yes", CancellationToken.None);

        Assert.That(await File.ReadAllTextAsync(_home.ConfigFile), Does.EndWith($"[[remotes]]\nid = \"alias\"\nname = \"{name}\"\nroot = \"Backups/\"\n"));
    }

    // As if it were typed, rather than refused only once it's all set up
    [Test]
    public async Task ABlankNameSent_IsAskedFor()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", Name: " "), CancellationToken.None);

        Assert.That(first.Question?.Name, Is.EqualTo(SetupQuestion.RemoteName));
    }

    [Test]
    public async Task ANameSent_IsTrimmed()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", Name: " Home NAS "), CancellationToken.None);
        await client.AnswerSetupAsync(first.Id, Target, CancellationToken.None);
        await client.AnswerSetupAsync(first.Id, "Backups", CancellationToken.None);
        await client.AnswerSetupAsync(first.Id, "yes", CancellationToken.None);

        Assert.That(await File.ReadAllTextAsync(_home.ConfigFile), Does.EndWith("[[remotes]]\nid = \"alias\"\nname = \"Home NAS\"\nroot = \"Backups/\"\n"));
    }

    // It keeps the name it has
    [Test]
    public async Task OneSetUpAgain_IsntAskedItsName()
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n");
        await StartAsync();
        using var client = await ConnectAsync();
        await StateAsync(client, "nas", RemoteState.NeedsSetup);

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas"), CancellationToken.None);

        Assert.That(first.Question?.Name, Is.EqualTo("remote"));
    }

    // With no config, or one only a password that's gone could read, which setting it up replaces
    [TestCase(null)]
    [TestCase("RCLONE_ENCRYPT_V0:\nunreadable\n")]
    public async Task OneThatNeedsSettingUp_IsSetUpWhereItIs(string? conf)
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n");
        if (conf is not null)
        {
            Directory.CreateDirectory(RcloneFolder);
            await File.WriteAllTextAsync(Path.Combine(RcloneFolder, "nas.conf"), conf);
        }

        await StartAsync();
        using var client = await ConnectAsync();
        await StateAsync(client, "nas", RemoteState.NeedsSetup);

        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "Ignored"), CancellationToken.None);
        var last = await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            // It keeps its root, so it's done once rclone's questions are
            Assert.That(last.Question, Is.Null);
            Assert.That(await StateAsync(client, "nas", RemoteState.Running), Is.EqualTo(RemoteState.Running));
            Assert.That(await File.ReadAllTextAsync(_home.ConfigFile), Is.EqualTo("secret-store = \"file\"\n\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n"));
        }
    }

    // One rclone can't read, or one only a password that's gone could, which bringing back its store would
    [TestCase("not a config")]
    [TestCase("RCLONE_ENCRYPT_V0:\nunreadable\n")]
    public async Task Cancelling_LeavesWhatWasThere(string conf)
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n");
        Directory.CreateDirectory(RcloneFolder);
        await File.WriteAllTextAsync(Path.Combine(RcloneFolder, "nas.conf"), conf);
        await StartAsync();
        using var client = await ConnectAsync();
        await StateAsync(client, "nas", RemoteState.NeedsSetup);

        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.CancelSetupAsync("nas", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(Path.Combine(RcloneFolder, "nas.conf")), Is.EqualTo(conf));
            Assert.That(Directory.GetFiles(RcloneFolder).Select(Path.GetFileName), Is.EqualTo(["nas.conf"]));
            // And it can be set up again
            Assert.That((await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None)).Question, Is.Not.Null);
        }
    }

    // Starting afresh loses what only the old password could read, so it's the person's choice
    [Test]
    public async Task WithoutTheConfigPassword_ItStartsAfresh_OnlyWhenAsked()
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"work\"\nname = \"work\"\nroot = \"\"\n");
        Directory.CreateDirectory(RcloneFolder);
        await File.WriteAllTextAsync(Path.Combine(RcloneFolder, "work.conf"), "RCLONE_ENCRYPT_V0:\nunreadable\n");
        await StartAsync();
        using var client = await ConnectAsync();

        Assert.That(
            () => client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Property(nameof(EngineException.Problem)).EqualTo(EngineProblem.NoConfigPassword)
                .And.Message.EndsWith("so work (work) can't connect"));
        var afresh = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS", StartAfresh: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afresh.Question, Is.Not.Null);
            Assert.That(File.Exists(Path.Combine(RcloneFolder, "work.conf")), Is.False);
        }
    }

    // Rather than that its password's missing, which putting it back can't help once its config's deleted
    [Test]
    public async Task StartingAfresh_SaysWhyTheOthersNeedSettingUpNow()
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"work\"\nname = \"work\"\nroot = \"\"\n");
        Directory.CreateDirectory(RcloneFolder);
        await File.WriteAllTextAsync(Path.Combine(RcloneFolder, "work.conf"), "RCLONE_ENCRYPT_V0:\nunreadable\n");
        await StartAsync();
        using var client = await ConnectAsync();
        var before = await ReasonAsync(client, "work", RemoteReason.NoPassword);

        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS", StartAfresh: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.EqualTo(RemoteReason.NoPassword));
            Assert.That(await ReasonAsync(client, "work", RemoteReason.NoConfig), Is.EqualTo(RemoteReason.NoConfig));
        }
    }

    // Such as one antivirus has open, which the next start can clear
    [Test]
    public async Task Starting_CarriesOn_PastWhatItCantClear()
    {
        Directory.CreateDirectory(RcloneFolder);
        var left = Path.Combine(RcloneFolder, "nas.conf.setup");
        await File.WriteAllTextAsync(left, "");
        // Windows won't delete an open file, and elsewhere one can't be deleted from a folder that can't be written
        using var held = OperatingSystem.IsWindows() ? new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(RcloneFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        try
        {
            await StartAsync();
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(RcloneFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Assert.That(File.Exists(left), Is.True);
    }

    // Such as another user's, which isn't refused
    [Test]
    public async Task Starting_CarriesOn_PastAnRcloneFolderItCantList()
    {
        Directory.CreateDirectory(RcloneFolder);
        SetListable(RcloneFolder, listable: false);
        try
        {
            Assert.That(() => StartAsync(), Throws.Nothing);
        }
        finally
        {
            SetListable(RcloneFolder, listable: true);
        }
    }

    // As another user's link could lead it to delete files elsewhere, or a socket there name a process of this user's
    // for it to stop
    [Test]
    [Platform(Exclude = "Win")]
    public async Task ARunFolderThatsALink_IsRefused_BeforeAnythingIsCleared()
    {
        var elsewhere = Path.Combine(_home.State, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "backends.sock"), "");
        Directory.CreateSymbolicLink(RunFolder.Path(_home), elsewhere);

        Assert.That(() => StartAsync(), Throws.TypeOf<EngineException>().With.Message.Contains("is a link"));
        Assert.That(File.Exists(Path.Combine(elsewhere, "backends.sock")), Is.True);
    }

    // As another user's link could lead it to delete files elsewhere
    [Test]
    [Platform(Exclude = "Win")]
    public async Task AnRcloneFolderThatsALink_IsRefused_BeforeAnythingIsCleared()
    {
        var elsewhere = Path.Combine(_home.State, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "notes.conf.bak"), "");
        Directory.CreateSymbolicLink(RcloneFolder, elsewhere);

        Assert.That(() => StartAsync(), Throws.TypeOf<EngineException>().With.Message.Contains("is a link"));
        Assert.That(File.Exists(Path.Combine(elsewhere, "notes.conf.bak")), Is.True);
    }

    // Left by an engine that ended in the middle of a setup, such as by crashing. On macOS, that leaves its rclone
    // running
    [Test]
    public async Task Starting_ClearsWhatASetupLeft()
    {
        // In config.toml, or its config would be cleared as one taken out
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n");
        Directory.CreateDirectory(RcloneFolder);
        foreach (var name in new[] { "nas.conf", "nas.conf.setup", "nas.conf.old", "nas.conf.setup123456" })
        {
            await File.WriteAllTextAsync(Path.Combine(RcloneFolder, name), "[remote]\ntype = local\n");
        }

        RunFolder.Create(_home);
        var config = Path.Combine(_home.State, "left.conf");
        await File.WriteAllTextAsync(config, "");
        await using var left = await Rcd.StartAsync(
            new RcdOptions(
                BundledRclone.FilePath,
                RunFolder.Socket(_home, "su-12345678.sock"),
                config,
                Path.Combine(_home.State, "left-cache"),
                Path.Combine(_home.State, "left.log"),
                "OpenBackupManager-Tests"),
            CancellationToken.None);

        await StartAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.GetFiles(RcloneFolder).Select(Path.GetFileName), Is.EqualTo(["nas.conf"]));
            Assert.That(() => left.Exited.WaitAsync(Timeout), Throws.Nothing);
        }
    }

    // Added all the same, because it's set up, and the last answer waits for it to start so it can say why it didn't
    [Test]
    public async Task ANewRemoteThatCantStart_IsAdded_SayingWhy()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);
        await client.AnswerSetupAsync("nas", "", CancellationToken.None);
        // Its config password is read from it as it starts
        await File.WriteAllTextAsync(Path.Combine(_home.State, "secrets.json"), "not JSON");

        var last = await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(last.Question, Is.Null);
            Assert.That(last.Remote?.State, Is.EqualTo(RemoteState.Retrying));
            Assert.That(last.Remote?.Reason, Is.EqualTo(RemoteReason.CouldntStart));
            Assert.That(await File.ReadAllTextAsync(_home.ConfigFile), Does.Contain("id = \"nas\""));
        }
    }

    [Test]
    public async Task WhenConfigTomlCantTakeIt_ItIsntSetUp()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);
        await client.AnswerSetupAsync("nas", "", CancellationToken.None);
        await File.WriteAllTextAsync(_home.ConfigFile, "secret-store = \"file\"\nversion = \"one\"\n");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () => client.AnswerSetupAsync("nas", "yes", CancellationToken.None),
                Throws.TypeOf<EngineException>().With.Message.Match(
                    "^nas wasn't set up because adding it to `config.toml` failed: `config.toml` can't be changed until it's fixed: .+[^.]\\. Once that's fixed, set it up again$"));
            Assert.That(Directory.GetFiles(RcloneFolder), Is.Empty);
        }
    }

    // Answered once its rclone has quit and its files are deleted. Its log stays, because a bug report may need it
    [Test]
    public async Task Removing_TakesItOutOfConfig_AndDeletesItsConnectionDetailsAndCache()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);
        await client.AnswerSetupAsync("nas", "", CancellationToken.None);
        await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);
        var cache = Path.Combine(_home.Cache, "rclone", "nas");
        Directory.CreateDirectory(cache);

        var result = await client.RemoveRemoteAsync("nas", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfigNotDeleted, Is.Null);
            Assert.That(await File.ReadAllTextAsync(_home.ConfigFile), Is.EqualTo("secret-store = \"file\"\n"));
            Assert.That(Directory.GetFiles(RcloneFolder), Is.Empty);
            Assert.That(cache, Does.Not.Exist);
            Assert.That(Path.Combine(_home.Logs, "rclone-nas.log"), Does.Exist);
            Assert.That((await client.ListRemotesAsync(CancellationToken.None)).Remotes, Is.Empty);
        }
    }

    // Finishing would add it back
    [Test]
    public async Task Removing_OneThatsBeingSetUpAgain_IsRefused()
    {
        var config = "secret-store = \"file\"\n\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n";
        await File.WriteAllTextAsync(_home.ConfigFile, config);
        await StartAsync();
        using var client = await ConnectAsync();
        await StateAsync(client, "nas", RemoteState.NeedsSetup);
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () => client.RemoveRemoteAsync("nas", CancellationToken.None),
                Throws.TypeOf<EngineException>().With.Message.EqualTo("nas is being set up. Finish or cancel that first"));
            Assert.That(await File.ReadAllTextAsync(_home.ConfigFile), Is.EqualTo(config));
        }
    }

    [Test]
    public async Task Removing_OneThatIsntThere_IsRefused()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        Assert.That(
            () => client.RemoveRemoteAsync("nas", CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo("There's no remote called nas"));
    }

    // Because the one leaving would delete the files this one makes
    [Test]
    public async Task SettingUpOneThatsLeaving_WaitsForItsRcloneToQuit()
    {
        await File.WriteAllTextAsync(_home.ConfigFile, "secret-store = \"file\"\n\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n");
        Directory.CreateDirectory(RcloneFolder);
        await File.WriteAllTextAsync(Path.Combine(RcloneFolder, "nas.conf"), "[remote]\ntype = local\n");
        await StartAsync();
        using var client = await ConnectAsync();
        await StateAsync(client, "nas", RemoteState.Running);
        using var rcd = new RcClient(_engine!.Services.GetRequiredService<Remotes>().Options("nas").Socket);
        using var rclone = Process.GetProcessById((await rcd.PidAsync(CancellationToken.None)).Pid);
        var gone = rclone.WaitForExitAsync().ContinueWith(_ => DateTime.Now, TaskScheduler.Default);
        await File.WriteAllTextAsync(_home.ConfigFile, "secret-store = \"file\"\n");
        await client.ReloadConfigAsync(CancellationToken.None);

        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        var asked = DateTime.Now;

        // Allowing for when this sees it go
        Assert.That(asked, Is.GreaterThan(await gone - TimeSpan.FromMilliseconds(100)));
    }

    [Test]
    public async Task TheRoot_TakesTheCaseOfTheFoldersThatExist_WhereTheRemoteIgnoresCase()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work", "Archive"));
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        await client.AnswerSetupAsync("nas", "work/archive/new", CancellationToken.None);
        await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);

        Assert.That(
            await File.ReadAllTextAsync(_home.ConfigFile),
            Does.EndWith(OperatingSystem.IsLinux() ? "root = \"work/archive/new/\"\n" : "root = \"Work/Archive/new/\"\n"));
    }

    // local's remote is the whole filesystem, so its root is a full path from a drive or /
    [Test]
    public async Task AFullPath_KeepsItsDriveOrSlash()
    {
        Directory.CreateDirectory(Target);
        var full = Target.Replace('\\', '/');
        using var client = await LocalAsync();

        await client.AnswerSetupAsync("nas", full, CancellationToken.None);
        await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);

        Assert.That(await File.ReadAllTextAsync(_home.ConfigFile), Does.EndWith($"root = \"{full}/\"\n"));
    }

    // Without the error from when it was asked again, as the answer that followed was taken
    [Test]
    public async Task GoingBackToAQuestionAskedAgain_DoesntSayItsErrorAgain()
    {
        Directory.CreateDirectory(Target);
        var full = Target.Replace('\\', '/');
        using var client = await LocalAsync();
        var again = await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);
        await client.AnswerSetupAsync("nas", full, CancellationToken.None);

        var back = await client.BackSetupAsync("nas", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Question?.Error, Is.Not.Null);
            Assert.That(back.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(back.Question?.Previous, Is.EqualTo(full));
            Assert.That(back.Question?.Error, Is.Null);
        }
    }

    // As anything else is from the folder the engine started in, not the same for a service, the app and a shell
    [TestCase("Backups")]
    [TestCase("")]
    public async Task ALocalRootThatIsntAFullPath_IsAskedAgain(string root) => await AskedAgainForAFullPathAsync(root);

    // From the drive, or the folder on the drive, the engine started in. A server with no share would be one there too
    [Platform("Win")]
    [TestCase(@"\Backups")]
    [TestCase("C:Backups")]
    [TestCase(@"\\nas")]
    [TestCase(@"\\nas\")]
    public async Task ALocalRootFromNoDrive_IsAskedAgain(string root) => await AskedAgainForAFullPathAsync(root);

    // A drive can't be made as a folder can, so it's said before the confirm rather than after it. A drive letter no
    // drive has, because a share that isn't there can take seconds to give up on
    [Platform("Win")]
    [TestCase("")]
    [TestCase(@"Backups\Laptop")]
    public async Task ALocalRootOnADriveThatIsntThere_IsAskedAgain(string under)
    {
        var drive = "ZYXWVUTSRQPONMLKJIHGFED".Select(letter => $"{letter}:\\").First(name => !Directory.Exists(name));
        using var client = await LocalAsync();

        var again = (await client.AnswerSetupAsync("nas", drive + under, CancellationToken.None)).Question;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(again?.Error, Is.EqualTo($"Couldn't find \"{drive}\". Check its name, and that this computer can reach it"));
        }
    }

    // As Windows writes them, from a drive or a share, kept as given apart from the case
    [Test]
    [Platform("Win")]
    public async Task AWindowsPath_IsTakenApartAtItsBackslashes([Values] bool share)
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work"));
        var full = share ? $@"\\localhost\{Target[0]}${Target[2..]}" : Target;
        using var client = await LocalAsync();

        var confirm = await client.AnswerSetupAsync("nas", full + @"\work", CancellationToken.None);

        Assert.That(confirm.Question?.Folder, Is.EqualTo(new RootFolder(full + @"\Work\", RootFolderState.Empty, 0, 0)));
    }

    // As rclone would take them as steps, not folders
    [TestCase("Work/./Backups")]
    [TestCase("Work/../Backups")]
    public async Task APathWithDots_IsAskedAgain(string path)
    {
        using var client = await SignedInAsync();

        var again = await client.AnswerSetupAsync("nas", path, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(again.Question?.Error, Is.EqualTo("Give the path without . or .."));
        }
    }

    [Test]
    public async Task ARootThatCantBeLookedAt_IsAskedAgain_WithWhy()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", "nowhere:files", CancellationToken.None);

        var again = await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(again.Question?.Error, Does.StartWith("rclone's operations/fsinfo failed:"));
        }
    }

    // As an S3 key kept to one bucket can't list the top: here an http server that refuses to
    [Test]
    public async Task ATopThatCantBeListed_IsPassedOver()
    {
        await using var server = FakeHttp.OnPort(path => path switch
        {
            "" => (403, ""),
            "Backups/" => (200, "<a href=\"notes.txt\">notes.txt</a>"),
            "Backups/notes.txt" => (200, ""),
            _ => (404, ""),
        });
        await StartAsync();
        using var client = await ConnectAsync();
        var step = new SetupStep((await client.SetupRemoteAsync(
            new SetupRemoteParams("http", "nas", "NAS", Parameters: new Dictionary<string, string> { ["url"] = server.Url! }),
            CancellationToken.None)).Question);
        while (step.Question is { Name: not SetupQuestion.Root } question)
        {
            step = await client.AnswerSetupAsync("nas", question.Default, CancellationToken.None);
        }

        var confirm = await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);

        Assert.That(confirm.Question?.Folder, Is.EqualTo(new RootFolder("Backups/", RootFolderState.HasFiles, 0, 1, AboveUnlisted: true)));
    }

    // As local lists a folder it can't open as empty
    [Test]
    public async Task AFolderAboveThatCantBeListed_IsPassedOver()
    {
        var locked = Path.Combine(Target, "Locked");
        Directory.CreateDirectory(Path.Combine(locked, "Backups"));
        await File.WriteAllTextAsync(Path.Combine(locked, "Backups", "notes.txt"), "");
        using var client = await SignedInAsync();
        SetListable(locked, false);
        SetupStep confirm;
        try
        {
            confirm = await client.AnswerSetupAsync("nas", "Locked/Backups", CancellationToken.None);
        }
        finally
        {
            SetListable(locked, true);
        }

        Assert.That(confirm.Question?.Folder, Is.EqualTo(new RootFolder("Locked/Backups/", RootFolderState.HasFiles, 0, 1, AboveUnlisted: true)));
    }

    [Test]
    public async Task Folders_AreListed_InTheRemotesOwnCase_WithoutAnsweringTheRoot()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work", "Backups"));
        Directory.CreateDirectory(Path.Combine(Target, "Work", "Archive"));
        await File.WriteAllTextAsync(Path.Combine(Target, "Work", "notes.txt"), "");
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        var top = await client.ListFoldersAsync("nas", "", CancellationToken.None);
        var work = await client.ListFoldersAsync("nas", "Work", CancellationToken.None);
        await client.AnswerSetupAsync("nas", "Work/Backups", CancellationToken.None);
        var last = await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(top.Path, Is.Empty);
            Assert.That(top.Folders, Is.EqualTo<string[]>(["Work"]));
            Assert.That((top.Files, top.Level), Is.EqualTo((0, FolderLevel.Folder)));
            Assert.That(work.Path, Is.EqualTo("Work/"));
            Assert.That(work.Folders, Is.EqualTo<string[]>(["Archive", "Backups"]));
            Assert.That((work.Files, work.Separator), Is.EqualTo((1, "/")));
            // As rclone's local backend says, which alias passes on
            Assert.That(work.IgnoresCase, Is.EqualTo(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()));
            Assert.That(last.Question, Is.Null);
        }
    }

    // Where there's nothing above to start from, because local only takes full paths
    [Test]
    public async Task LocalsTop_IsItsDrivesOnWindows_AndSlashElsewhere()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work"));
        using var client = await LocalAsync();

        var top = await client.ListFoldersAsync("nas", "", CancellationToken.None);
        var target = await client.ListFoldersAsync("nas", Target, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.That((top.Path, top.Level, top.Separator), Is.EqualTo(("", FolderLevel.Drives, "\\")));
                Assert.That(top.Folders, Does.Contain(Path.GetPathRoot(Target)));
                Assert.That(target.Separator, Is.EqualTo("\\"));
            }
            else
            {
                Assert.That((top.Path, top.Level, top.Separator), Is.EqualTo(("/", FolderLevel.Folder, "/")));
                // Not the temporary folder's first, which on macOS is var, a link rclone passes over
                Assert.That(top.Folders, Does.Contain("usr"));
            }

            Assert.That(target.Folders, Is.EqualTo<string[]>(["Work"]));
        }
    }

    // memory is a bucket remote, as S3 is, so its top holds only buckets
    [Test]
    public async Task ABucketRemotesTop_SaysItHoldsBuckets()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var step = new SetupStep((await client.SetupRemoteAsync(new SetupRemoteParams("memory", "nas", "NAS"), CancellationToken.None)).Question);
        while (step.Question is { Name: not SetupQuestion.Root } question)
        {
            step = await client.AnswerSetupAsync("nas", question.Default, CancellationToken.None);
        }

        var top = await client.ListFoldersAsync("nas", "", CancellationToken.None);

        Assert.That(top.Level, Is.EqualTo(FolderLevel.Buckets));
    }

    // Before anything's listed, as a client says it of the folder it tried to open
    [Test]
    public async Task APathWithDotsInIt_IsRefused_SayingWhy()
    {
        using var client = await SignedInAsync();

        Assert.That(
            () => client.ListFoldersAsync("nas", "Work/../Backups/", CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo("Couldn't open \"Work/../Backups\": Give the path without . or .."));
    }

    [Test]
    public async Task ListingAFolderThatIsntThere_SaysSo_AndTheSetupCarriesOn()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () => client.ListFoldersAsync("nas", "Nowhere", CancellationToken.None),
                Throws.TypeOf<EngineException>().With.Message.EqualTo("There's no folder Nowhere/ on nas"));
            Assert.That((await client.AnswerSetupAsync("nas", "", CancellationToken.None)).Question?.Name, Is.EqualTo(SetupQuestion.RootConfirm));
        }
    }

    [TestCase("Work", RootFolderState.HasFiles, 2, 1, "no")]
    [TestCase("Empty", RootFolderState.Empty, 0, 0, "yes")]
    [TestCase("New", RootFolderState.Missing, 0, 0, "yes")]
    public async Task TheConfirm_SaysWhatsThere(string root, RootFolderState state, int folders, int files, string answer)
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work", "Archive"));
        Directory.CreateDirectory(Path.Combine(Target, "Work", "Backups"));
        await File.WriteAllTextAsync(Path.Combine(Target, "Work", "notes.txt"), "");
        Directory.CreateDirectory(Path.Combine(Target, "Empty"));
        using var client = await SignedInAsync();

        var confirm = (await client.AnswerSetupAsync("nas", root, CancellationToken.None)).Question;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(confirm?.Folder, Is.EqualTo(new RootFolder(root + "/", state, folders, files)));
            Assert.That(confirm?.Default, Is.EqualTo(answer));
        }
    }

    [Test]
    public async Task AFolderThatIsntThere_PointsToOneItMayHaveMeant()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work", "Backups"));
        using var client = await SignedInAsync();

        var confirm = (await client.AnswerSetupAsync("nas", "Work/Bakups", CancellationToken.None)).Question;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(confirm?.Folder, Is.EqualTo(new RootFolder("Work/Bakups/", RootFolderState.Missing, 0, 0, "Work/Backups/")));
            // As it's likely a typo
            Assert.That(confirm?.Default, Is.EqualTo("no"));
        }
    }

    [Test]
    public async Task AFolderThatIsntThere_PointsToTheNearest()
    {
        Directory.CreateDirectory(Path.Combine(Target, "Phones"));
        Directory.CreateDirectory(Path.Combine(Target, "Photo"));
        using var client = await SignedInAsync();

        var confirm = (await client.AnswerSetupAsync("nas", "Photos", CancellationToken.None)).Question;

        Assert.That(confirm?.Folder?.NearMiss, Is.EqualTo("Photo/"));
    }

    [Test]
    public async Task AShortFolderThatIsntThere_PointsToNone()
    {
        Directory.CreateDirectory(Path.Combine(Target, "TV"));
        using var client = await SignedInAsync();

        var confirm = (await client.AnswerSetupAsync("nas", "PC", CancellationToken.None)).Question;

        Assert.That(confirm?.Folder?.NearMiss, Is.Null);
    }

    // Going on from it as though what came after was never answered
    [Test]
    public async Task Back_AsksTheQuestionBeforeAgain_WithWhatWasAnswered()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var other = Path.Combine(_home.State, "other");
        Directory.CreateDirectory(other);
        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        var root = await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        var back = await client.BackSetupAsync("nas", CancellationToken.None);
        await client.AnswerSetupAsync("nas", other, CancellationToken.None);
        await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);
        await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.CanGoBack, Is.False);
            Assert.That(root.Question?.CanGoBack, Is.True);
            Assert.That(back.Question?.Name, Is.EqualTo("remote"));
            Assert.That(back.Question?.Previous, Is.EqualTo(Target));
            Assert.That(back.Question?.Default, Is.Empty);
            Assert.That(back.Question?.CanGoBack, Is.False);
            Assert.That(Directory.Exists(Path.Combine(other, "Backups")), Is.True);
            Assert.That(Directory.Exists(Path.Combine(Target, "Backups")), Is.False);
        }
    }

    // Refused, but it carries on from where it was
    [Test]
    public async Task TheFirstQuestion_CantGoBack()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);

        Assert.That(
            async () => await client.BackSetupAsync("nas", CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo("There's no question before this one to go back to"));
        Assert.That((await client.AnswerSetupAsync("nas", Target, CancellationToken.None)).Question?.Name, Is.EqualTo(SetupQuestion.Root));
    }

    // Answering it starts rclone's questions again
    [Test]
    public async Task Back_ToTheName_AsksItAgain()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", "NAS", CancellationToken.None);

        var back = await client.BackSetupAsync("nas", CancellationToken.None);
        var again = await client.AnswerSetupAsync("nas", "Home", CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);
        await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);
        await client.AnswerSetupAsync("nas", "yes", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(back.Question?.Name, Is.EqualTo(SetupQuestion.RemoteName));
            Assert.That(back.Question?.Previous, Is.EqualTo("NAS"));
            Assert.That(back.Question?.Default, Is.EqualTo("Alias for an existing remote"));
            Assert.That(again.Question?.Name, Is.EqualTo("remote"));
            Assert.That((await client.ListRemotesAsync(CancellationToken.None)).Remotes.Single().Name, Is.EqualTo("Home"));
        }
    }

    [Test]
    public async Task Back_FromConfirmingTheRoot_AsksForItAgain_WithTheFolderGiven()
    {
        using var client = await SignedInAsync();
        await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);

        var back = await client.BackSetupAsync("nas", CancellationToken.None);
        var before = await client.BackSetupAsync("nas", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(back.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(back.Question?.Previous, Is.EqualTo("Backups"));
            Assert.That(before.Question?.Name, Is.EqualTo("remote"));
            Assert.That(before.Question?.Previous, Is.EqualTo(Target));
        }
    }

    // Such as the advanced options after going back to the question before them
    [Test]
    public async Task AnswersGoneBackOver_AreTheDefaults_WhenTheyreAskedAgain()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS", Advanced: true), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);
        await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);
        await client.BackSetupAsync("nas", CancellationToken.None);
        await client.BackSetupAsync("nas", CancellationToken.None);

        var description = await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(description.Question?.Name, Is.EqualTo("description"));
            Assert.That(description.Question?.Previous, Is.EqualTo("Backups"));
        }
    }

    // Rather than kept from before, because what it answered from may have changed
    [Test]
    public async Task AQuestionItsHookAnswers_IsAnsweredAgain_OnceItsGoneBackOver()
    {
        var hooked = 0;
        await StartAsync(services => services.AddKeyedSingleton<IPresetHook>("alias", new FakeHook(asked =>
        {
            hooked++;
            return asked.Name == "remote" ? Hooked.Answered(asked, Target) : Hooked.Ask(asked);
        })));
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas"), CancellationToken.None);
        var root = await client.AnswerSetupAsync("nas", "NAS", CancellationToken.None);

        var back = await client.BackSetupAsync("nas", CancellationToken.None);
        var again = await client.AnswerSetupAsync("nas", "NAS", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(back.Question?.Name, Is.EqualTo(SetupQuestion.RemoteName));
            Assert.That(again.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(hooked, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task No_AsksForTheRootAgain()
    {
        using var client = await SignedInAsync();
        await client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);

        var again = (await client.AnswerSetupAsync("nas", "no", CancellationToken.None)).Question;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(again?.Error, Is.Null);
            Assert.That(Directory.Exists(Path.Combine(Target, "Backups")), Is.False);
        }
    }

    [TestCase("Work", "\"Work\" is an existing Open Backup Manager backup")]
    [TestCase("Work/PC Backup", "\"Work/PC Backup\" is inside \"Work\", an existing Open Backup Manager backup")]
    // Not there yet, as a typed path can be, but still inside it
    [TestCase("Work/New/Deeper", "\"Work/New/Deeper\" is inside \"Work\", an existing Open Backup Manager backup")]
    public async Task ABackupsFolder_OrOneInsideIt_IsRefused(string root, string why)
    {
        Directory.CreateDirectory(Path.Combine(Target, "Work", ".obm"));
        Directory.CreateDirectory(Path.Combine(Target, "Work", "PC Backup"));
        using var client = await SignedInAsync();

        var again = (await client.AnswerSetupAsync("nas", root, CancellationToken.None)).Question;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(again?.Error, Is.EqualTo(why));
        }
    }

    [Test]
    public async Task AFolderThatCantHoldFiles_AsksForTheRootAgain_WithWhy()
    {
        // A file where its folder would be
        Directory.CreateDirectory(Target);
        await File.WriteAllTextAsync(Path.Combine(Target, "Blocked"), "");
        using var client = await SignedInAsync();
        await client.AnswerSetupAsync("nas", "Blocked/Inside", CancellationToken.None);

        var again = (await client.AnswerSetupAsync("nas", "yes", CancellationToken.None)).Question;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(again?.Error, Does.StartWith("Blocked/Inside/ can't hold files: rclone's operations/mkdir failed:"));
        }
    }

    [Test]
    public async Task OneSetUpAgain_WhoseRootCantHoldFiles_IsntSetUp()
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"Blocked/\"\n");
        Directory.CreateDirectory(Target);
        await File.WriteAllTextAsync(Path.Combine(Target, "Blocked"), "");
        await StartAsync();
        using var client = await ConnectAsync();
        await StateAsync(client, "nas", RemoteState.NeedsSetup);
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () => client.AnswerSetupAsync("nas", Target, CancellationToken.None),
                Throws.TypeOf<EngineException>().With.Message.StartsWith("nas couldn't be set up because Blocked/ can't hold files:"));
            Assert.That(File.Exists(Path.Combine(RcloneFolder, "nas.conf")), Is.False);
        }
    }

    [Test]
    public async Task Folders_ArentListed_BeforeItsSignedIn()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);

        Assert.That(
            () => client.ListFoldersAsync("nas", "", CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo("nas isn't signed in yet, so its folders can't be listed"));
    }

    [Test]
    public async Task AnsweringOneThatsEnded_SaysSo()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.CancelSetupAsync("nas", CancellationToken.None);

        Assert.That(
            () => client.AnswerSetupAsync("nas", Target, CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo(
                "There's no setup of nas waiting for an answer here. It may have finished or been cancelled, or another program may have started it"));
    }

    [Test]
    public async Task ClosingTheConnection_EndsIt()
    {
        await StartAsync();
        using (var client = await ConnectAsync())
        {
            await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        }

        using var another = await ConnectAsync();
        var again = await SetUpAgainAsync(another, "nas");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Question, Is.Not.Null);
            Assert.That(File.Exists(Path.Combine(RcloneFolder, "nas.conf")), Is.False);
        }
    }

    // Such as a sign-in waiting for a browser, here a server that never answers
    [Test]
    public async Task ClosingTheConnection_DuringALongCall_EndsIt()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        var client = await AtTheRootOfAsync(server);

        var answering = client.AnswerSetupAsync("nas", "Backups", CancellationToken.None);
        using var asked = await server.AcceptTcpClientAsync().WaitAsync(Timeout);
        client.Dispose();

        Assert.That(async () => await answering, Throws.TypeOf<EngineException>());
        using var another = await ConnectAsync();
        Assert.That((await SetUpAgainAsync(another, "nas")).Question, Is.Not.Null);
    }

    // Such as a folder check that's taking too long, which the engine stops too, rather than finishing it first
    [Test]
    public async Task CancellingALongCall_StopsItInTheEngine_AndEndsTheSetup()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        using var client = await AtTheRootOfAsync(server);
        using var cancel = new CancellationTokenSource();

        var answering = client.AnswerSetupAsync("nas", "Backups", cancel.Token);
        using var asked = await server.AcceptTcpClientAsync().WaitAsync(Timeout);
        await cancel.CancelAsync();

        Assert.That(async () => await answering, Throws.InstanceOf<OperationCanceledException>());
        Assert.That((await SetUpAgainAsync(client, "nas").WaitAsync(Timeout)).Question, Is.Not.Null);
    }

    // Rather than asking for the root again forever, because nothing can reach the remote
    [Test]
    public async Task OneWhoseRcloneHasStopped_Ends()
    {
        using var client = await SignedInAsync();
        using (var rc = new RcClient(_engine!.Services.GetRequiredService<Remotes>().Options("nas", setup: true).Socket))
        using (var rclone = Process.GetProcessById((await rc.PidAsync(CancellationToken.None)).Pid))
        {
            rclone.Kill();
            await rclone.WaitForExitAsync().WaitAsync(Timeout);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () => client.AnswerSetupAsync("nas", "Backups", CancellationToken.None),
                Throws.TypeOf<EngineException>().With.Message.StartsWith("nas couldn't be set up because rclone stopped with exit code "));
            Assert.That((await SetUpAgainAsync(client, "nas")).Question, Is.Not.Null);
        }
    }

    // Its preset answers the rest, such as our own app registration, and nothing reaches Microsoft before signing in
    [Test]
    public async Task OneDrive_AsksFirstToSignIn_InItsPresetsWords()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        var first = await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.Name, Is.EqualTo("config_is_local"));
            Assert.That(first.Question?.Help, Is.EqualTo("Sign in to Microsoft with a web browser on this computer?\n\nChoose No when this computer has no browser, such as over SSH"));
            Assert.That(
                first.Question?.Choices,
                Is.EqualTo((SetupChoice[])[new("true", "Yes, open the browser here"), new("false", "No, sign in on another device")]));
        }
    }

    // In our words, with the command as the bundled rclone gives it, so CI fails if rclone words it differently
    [Test]
    public async Task SigningInOnAnotherDevice_AsksForWhatRcloneAuthorizePrinted_WithItsCommand()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var first = await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None);

        var paste = await client.AnswerSetupAsync(first.Id, "false", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paste.Question?.Name, Is.EqualTo("config_token"));
            Assert.That(paste.Question?.Help, Does.Match(
                "^Paste what `rclone authorize` printed\n\nOn a device with a web browser, run this with rclone, from rclone\\.org/install:\n\n"
                + "    rclone authorize \"onedrive\" \"[A-Za-z0-9+/=_-]+\"\n\nIt signs in there, then prints a line to paste here, between ---> and <---$"));
        }
    }

    [Test]
    public void APasteQuestionWithoutItsCommand_KeepsRclonesWords()
    {
        var question = new SetupQuestion("config_token", "Then paste the result.", "", [], Required: false, IsPassword: false, Exclusive: false, "string");

        Assert.That(Setup.Pasted(question), Is.SameAs(question));
    }

    // Set up as advanced, so taking every default before signing in sets it up the same as without
    [Test]
    public async Task OneDrive_AsksWhatItsPresetAnswers_WithItsAnswersAsTheDefaults_WhenAdvanced()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var asked = new Dictionary<string, SetupQuestion>();

        var step = await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work", Advanced: true), CancellationToken.None);
        var question = step.Question;
        while (question is { Name: not "config_is_local" } && asked.TryAdd(question.Name, question))
        {
            question = (await client.AnswerSetupAsync("work", question.Default, CancellationToken.None)).Question;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(question?.Name, Is.EqualTo("config_is_local"));
            Assert.That(asked.Keys.First(), Is.EqualTo("client_id"));
            Assert.That(asked["client_id"].Default, Is.EqualTo(Preset.For("onedrive")!.Answers["client_id"]));
            // In its preset's words, rather than rclone's Leave blank normally
            Assert.That(asked["client_id"].Help, Does.StartWith("Client ID of the Microsoft app registration to sign in with\n\n"));
            Assert.That(asked["access_scopes"].Default, Is.EqualTo("Files.ReadWrite.All offline_access"));
            // One the preset doesn't answer keeps rclone's
            Assert.That(asked["chunk_size"].Default, Is.EqualTo("10Mi"));
        }
    }

    // Such as local's nounc. It suggests only true though it's false unless changed, so false can only be typed
    [Test]
    public void RclonesSuggestions_AlwaysHaveTheDefault_AndBothAnswersToAYesOrNo()
    {
        var nounc = Setup.Offered(Asked("bool", "false", new Rclone.SetupChoice("true", "Disables long file names.")));
        var anyBool = Setup.Offered(Asked("bool", "true"));
        var region = Setup.Offered(Asked("string", "eu-west-2", new Rclone.SetupChoice("us-east-1", "Virginia")));
        var typed = Setup.Offered(Asked("string", "Backups"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nounc.Choices, Is.EqualTo((SetupChoice[])[new("true", "Disables long file names."), new("false", "No")]));
            Assert.That(nounc.Exclusive, Is.True);
            Assert.That(anyBool.Choices, Is.EqualTo((SetupChoice[])[new("true", "Yes"), new("false", "No")]));
            Assert.That(region.Choices, Is.EqualTo((SetupChoice[])[new("eu-west-2", ""), new("us-east-1", "Virginia")]));
            Assert.That(region.Exclusive, Is.False);
            Assert.That(typed.Choices, Is.Empty);
        }

        static Rclone.SetupQuestion Asked(string type, string defaultAnswer, params Rclone.SetupChoice[] choices) =>
            new("question", "Question", defaultAnswer, choices, Required: false, IsPassword: false, Exclusive: false, type);
    }

    // The client opens the link because it's where the person is. Its waiting for the sign-in can be cancelled, which
    // leaves rclone waiting, to go back from. Cancelling the setup stops rclone, so its web server's port is free for
    // the next
    [Test]
    public async Task SigningInWithABrowser_IsAskedWithItsLink_AndCancellingTheSetupStopsIt()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None);

        var signIn = await client.AnswerSetupAsync("work", "true", CancellationToken.None).WaitAsync(Timeout);
        using var cancel = new CancellationTokenSource();
        var waiting = client.AnswerSetupAsync("work", "", cancel.Token);
        await cancel.CancelAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(signIn.Question?.Name, Is.EqualTo(SetupQuestion.SignIn));
            Assert.That(signIn.Question?.Link?.ToString(), Does.StartWith("http://127.0.0.1:53682/auth?state="));
            Assert.That(async () => await waiting, Throws.InstanceOf<OperationCanceledException>());
            // Still there, so another can't start
            Assert.That(
                async () => await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None),
                Throws.TypeOf<EngineException>().With.Message.EqualTo("work is already being set up"));
            await client.CancelSetupAsync("work", CancellationToken.None);
            await SetUpAgainAsync(client, "work", "onedrive");
            Assert.That(
                (await client.AnswerSetupAsync("work", "true", CancellationToken.None).WaitAsync(Timeout)).Question?.Name,
                Is.EqualTo(SetupQuestion.SignIn));
        }
    }

    // Ours, named for the type, with rclone's words for the provider's error. A refused sign-in has no code, so nothing
    // reaches Microsoft
    [Test]
    public async Task ARefusedSignIn_ShowsOurPage()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None);
        var link = (await client.AnswerSetupAsync("work", "true", CancellationToken.None).WaitAsync(Timeout)).Question!.Link!;
        var state = HttpUtility.ParseQueryString(link.Query)["state"];
        using var http = new HttpClient();

        using var refused = await http.GetAsync(new Uri(link, $"/?error=access_denied&state={state}"));
        var page = await refused.Content.ReadAsStringAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(page, Does.Contain("<title>Couldn't sign in to OneDrive</title>"));
            Assert.That(page, Does.Contain("<dd>No code returned by remote server: access_denied</dd>"));
            Assert.That(page, Does.Contain("new URLSearchParams(location.search)"));
        }
    }

    // As the client does once it's stopped waiting. rclone stops waiting too, so the next sign-in has its port
    [Test]
    public async Task Back_FromASignIn_StopsIt_AndAsksTheQuestionBefore()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var first = await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None);
        var signIn = await client.AnswerSetupAsync("work", "true", CancellationToken.None).WaitAsync(Timeout);
        using var cancel = new CancellationTokenSource();
        var waiting = client.AnswerSetupAsync("work", "", cancel.Token);
        await cancel.CancelAsync();
        Assert.That(async () => await waiting, Throws.InstanceOf<OperationCanceledException>());

        var back = await client.BackSetupAsync("work", CancellationToken.None).WaitAsync(Timeout);
        var again = await client.AnswerSetupAsync("work", "true", CancellationToken.None).WaitAsync(Timeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.CanGoBack, Is.False);
            Assert.That(signIn.Question?.CanGoBack, Is.True);
            Assert.That(back.Question?.Name, Is.EqualTo("config_is_local"));
            Assert.That(back.Question?.Previous, Is.EqualTo("true"));
            Assert.That(back.Question?.CanGoBack, Is.False);
            Assert.That(again.Question?.Name, Is.EqualTo(SetupQuestion.SignIn));
            Assert.That(again.Question?.Link, Is.Not.EqualTo(signIn.Question?.Link));
        }
    }

    // Once the browser's part is over, rclone's step is taken again from before its token, which signs in again
    [Test]
    public async Task Back_OverASignInThatsFinished_SignsInAgain()
    {
        using var tokens = new TcpListener(IPAddress.Loopback, 0);
        tokens.Start();
        var serving = ServeATokenAsync(tokens);
        await StartAsync();
        using var client = await ConnectAsync();
        // Dropbox, because it's done once it's signed in, with nothing to reach on the way
        var signIn = await client.SetupRemoteAsync(
            new SetupRemoteParams("dropbox", "box", Parameters: new Dictionary<string, string>
            {
                ["client_id"] = "id",
                ["client_secret"] = "secret",
                ["token_url"] = $"http://127.0.0.1:{((IPEndPoint)tokens.LocalEndpoint).Port}/token",
                ["config_is_local"] = "true",
            }),
            CancellationToken.None).WaitAsync(Timeout);
        var name = await client.AnswerSetupAsync("box", "Box", CancellationToken.None).WaitAsync(Timeout);
        var waiting = PastSignInAsync();
        using var browser = new HttpClient();
        using var signedIn = await browser.GetAsync($"http://127.0.0.1:53682/?state={name.Question!.Link!.Query.Split("state=")[1]}&code=code");
        var root = await waiting.WaitAsync(Timeout);
        await serving.WaitAsync(Timeout);

        var back = await client.BackSetupAsync("box", CancellationToken.None).WaitAsync(Timeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(signIn.Question?.Name, Is.EqualTo(SetupQuestion.RemoteName));
            Assert.That(root.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(root.Question?.CanGoBack, Is.True);
            Assert.That(back.Question?.Name, Is.EqualTo(SetupQuestion.SignIn));
            Assert.That(back.Question?.Link, Is.Not.EqualTo(name.Question.Link));
            Assert.That(back.Question?.CanGoBack, Is.True);
            Assert.That((await client.BackSetupAsync("box", CancellationToken.None)).Question?.Name, Is.EqualTo(SetupQuestion.RemoteName));
        }

        async Task<SetupStep> PastSignInAsync()
        {
            var step = await client.AnswerSetupAsync("box", "", CancellationToken.None);
            return step.Question?.Name == SetupQuestion.SignInDone ? await client.AnswerSetupAsync("box", "", CancellationToken.None) : step;
        }
    }

    // Such as Esc pressed as the browser's part ends, so the client stopped waiting for its answer, which it can't go
    // back from, so it carries on from there
    [Test]
    public async Task Back_FromASignInThatsFinishing_CarriesOn()
    {
        using var tokens = new TcpListener(IPAddress.Loopback, 0);
        tokens.Start();
        var answer = new TaskCompletionSource();
        var serving = ServeATokenAsync(tokens, answer.Task);
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(
            new SetupRemoteParams("dropbox", "box", Parameters: new Dictionary<string, string>
            {
                ["client_id"] = "id",
                ["client_secret"] = "secret",
                ["token_url"] = $"http://127.0.0.1:{((IPEndPoint)tokens.LocalEndpoint).Port}/token",
                ["config_is_local"] = "true",
            }),
            CancellationToken.None).WaitAsync(Timeout);
        var signIn = await client.AnswerSetupAsync("box", "Box", CancellationToken.None).WaitAsync(Timeout);
        var waiting = client.AnswerSetupAsync("box", "", CancellationToken.None);
        using var browser = new HttpClient();
        var signingIn = browser.GetAsync($"http://127.0.0.1:53682/?state={signIn.Question!.Link!.Query.Split("state=")[1]}&code=code");
        var done = await waiting.WaitAsync(Timeout);

        var back = await client.BackSetupAsync("box", CancellationToken.None).WaitAsync(Timeout);
        answer.SetResult();
        var root = await client.AnswerSetupAsync("box", "", CancellationToken.None).WaitAsync(Timeout);
        await serving.WaitAsync(Timeout);
        (await signingIn.WaitAsync(Timeout)).Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(done.Question?.Name, Is.EqualTo(SetupQuestion.SignInDone));
            Assert.That(back.Question?.Name, Is.EqualTo(SetupQuestion.SignInDone));
            Assert.That(root.Question?.Name, Is.EqualTo(SetupQuestion.Root));
        }
    }

    // As the sign-in page says to go back and try again, though the browser's part may be seen to be over first
    [Test]
    public async Task ASignInRefusedInTheBrowser_AsksTheQuestionBeforeAgain_SayingWhy()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None);
        var signIn = await client.AnswerSetupAsync("work", "true", CancellationToken.None).WaitAsync(Timeout);
        var waiting = PastSignInAsync();
        var state = signIn.Question!.Link!.Query.Split("state=")[1];
        using var browser = new HttpClient();

        // As Microsoft sends the browser back when access is refused
        using var refused = await browser.GetAsync($"http://127.0.0.1:53682/?state={state}&error=access_denied&error_description=refused");

        var again = await waiting.WaitAsync(Timeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Question?.Name, Is.EqualTo("config_is_local"));
            Assert.That(again.Question?.Error, Is.EqualTo("Couldn't sign in: access_denied: refused"));
            Assert.That(again.Question?.Previous, Is.EqualTo("true"));
            Assert.That(
                (await client.AnswerSetupAsync("work", "true", CancellationToken.None).WaitAsync(Timeout)).Question?.Name,
                Is.EqualTo(SetupQuestion.SignIn));
        }

        async Task<SetupStep> PastSignInAsync()
        {
            var step = await client.AnswerSetupAsync("work", "", CancellationToken.None);
            return step.Question?.Name == SetupQuestion.SignInDone ? await client.AnswerSetupAsync("work", "", CancellationToken.None) : step;
        }
    }

    // rclone would take it as nothing to change, and carry on without a sign-in
    [TestCase("")]
    [TestCase(" \n")]
    public async Task ABlankSignInFromAnotherDevice_IsAskedForAgain(string pasted)
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("onedrive", "work", "Work"), CancellationToken.None);
        var paste = await client.AnswerSetupAsync("work", "false", CancellationToken.None);

        var again = await client.AnswerSetupAsync("work", pasted, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paste.Question?.Help, Does.Contain("rclone authorize \"onedrive\""));
            Assert.That(again.Question?.Name, Is.EqualTo(paste.Question?.Name));
            Assert.That(again.Question?.Help, Is.EqualTo(paste.Question?.Help));
            Assert.That(again.Question?.Error, Is.EqualTo("Paste what `rclone authorize` printed"));
        }
    }

    // Such as part of it or a line around it. Back goes to the question before
    [TestCase("onedrive", "x8")]
    [TestCase("dropbox", "x8")]
    [TestCase("onedrive", "Paste the following into your remote machine --->")]
    public async Task ASignInPastedWrongly_IsAskedForAgain(string type, string pasted)
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var paste = await ToThePasteAsync(client, type);

        var again = await client.AnswerSetupAsync("work", pasted, CancellationToken.None);
        var back = await client.BackSetupAsync("work", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paste.Question?.Name, Is.EqualTo("config_token"));
            Assert.That(again.Question?.Name, Is.EqualTo("config_token"));
            Assert.That(again.Question?.Help, Is.EqualTo(paste.Question?.Help));
            Assert.That(again.Question?.Error, Is.EqualTo(Setup.NotPasted));
            Assert.That(back.Question?.Name, Is.EqualTo("config_is_local"));
        }
    }

    // Which rclone takes as signed in, with no token, as it's in the same form, so OneDrive's would end it at once
    [Test]
    public async Task TheCommandsOwnOptions_PastedBack_AreAskedForAgain()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var paste = await ToThePasteAsync(client, "onedrive");
        var options = paste.Question!.Help.Split('"')[^2];

        var again = await client.AnswerSetupAsync("work", options, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(options, Does.StartWith("ey"));
            Assert.That(again.Question?.Name, Is.EqualTo("config_token"));
            Assert.That(again.Question?.Error, Is.EqualTo(Setup.NotPasted));
        }
    }

    // In base64 with padding, which rclone's doesn't have and can't read, so it asks again in its own words
    [Test]
    public async Task ASignInRcloneCantRead_IsAskedForAgain_InOurWords()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var paste = await ToThePasteAsync(client, "onedrive");
        var padded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"token":"{\"access_token\":\"made-up-1\"}"}"""));

        var again = await client.AnswerSetupAsync("work", padded, CancellationToken.None);
        var back = await client.BackSetupAsync("work", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(padded, Does.EndWith("="));
            Assert.That(again.Question?.Name, Is.EqualTo("config_token"));
            Assert.That(again.Question?.Help, Is.EqualTo(paste.Question?.Help));
            Assert.That(again.Question?.Error, Is.EqualTo(Setup.NotPasted));
            Assert.That(back.Question?.Name, Is.EqualTo("config_is_local"));
        }
    }

    // As a token, which rclone takes in place of what rclone authorize prints, and Dropbox's doesn't use until later
    [Test]
    public async Task ASignInPasted_CarriesOn()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        await ToThePasteAsync(client, "dropbox");

        var next = await client.AnswerSetupAsync("work", "{\"access_token\":\"made-up\",\"token_type\":\"bearer\",\"expiry\":\"2099-01-01T00:00:00Z\"}", CancellationToken.None);

        Assert.That(next.Question?.Name, Is.Not.EqualTo("config_token"));
    }

    // Such as alias's remote, which rclone's API would leave out and carry on
    [Test]
    public async Task ABlankAnswerToOneThatsRequired_IsAskedForAgain()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var first = await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);

        var again = await client.AnswerSetupAsync("nas", "", CancellationToken.None);
        var answered = await client.AnswerSetupAsync("nas", Target, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Question?.Required, Is.True);
            Assert.That(again.Question?.Name, Is.EqualTo("remote"));
            Assert.That(again.Question?.Help, Is.EqualTo(first.Question?.Help));
            Assert.That(again.Question?.Error, Is.EqualTo("This value is required and it has no default"));
            Assert.That(answered.Question?.Name, Is.EqualTo(SetupQuestion.Root));
        }
    }

    [Test]
    public async Task OneBeingSetUp_IsRefused_ElsewhereToo()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        using var another = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);

        Assert.That(
            () => another.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo("nas is already being set up"));
    }

    [Test]
    public async Task OneAlreadySetUp_IsRefused()
    {
        await File.AppendAllTextAsync(_home.ConfigFile, "\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n");
        Directory.CreateDirectory(RcloneFolder);
        await File.WriteAllTextAsync(Path.Combine(RcloneFolder, "nas.conf"), "[remote]\ntype = local\n");
        await StartAsync();
        using var client = await ConnectAsync();
        await StateAsync(client, "nas", RemoteState.Running);

        Assert.That(
            () => client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo("nas is already set up. To set it up again, take it out of `config.toml` first"));
    }

    [TestCase("NAS")]
    [TestCase("../nas")]
    [TestCase("con")]
    public async Task AnIdThatCantNameItsFiles_IsRefused(string id)
    {
        await StartAsync();
        using var client = await ConnectAsync();

        Assert.That(
            () => client.SetupRemoteAsync(new SetupRemoteParams("alias", id, "NAS"), CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.StartsWith($"It can't be set up: the remote id \"{id}\" can only use"));
        Assert.That(Directory.Exists(RcloneFolder), Is.False);
    }

    // Before it's asked its name, rather than once it's answered
    [Test]
    public async Task ABackendRcloneDoesntHave_IsRefusedFirst()
    {
        await StartAsync();
        using var client = await ConnectAsync();

        Assert.That(
            () => client.SetupRemoteAsync(new SetupRemoteParams("no-such-backend"), CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.EqualTo("no-such-backend couldn't be set up because rclone has no backend called no-such-backend"));
        Assert.That((await TrySetupAsync(client, "no-such-backend")).Question, Is.Not.Null);
    }

    // Google Drive only opens its service account file to list the shared drives
    [Test]
    public async Task AStepThatFails_EndsIt()
    {
        await StartAsync();
        using var client = await ConnectAsync();
        var started = await client.SetupRemoteAsync(
            new SetupRemoteParams("drive", "work", "Work", Parameters: new Dictionary<string, string>
            {
                ["client_id"] = "",
                ["client_secret"] = "",
                ["scope"] = "drive",
                ["service_account_file"] = Path.Combine(_home.State, "no-such-file.json"),
            }),
            CancellationToken.None);
        Assert.That(started.Question?.Name, Is.EqualTo("config_change_team_drive"));

        Assert.That(
            () => client.AnswerSetupAsync("work", "true", CancellationToken.None),
            Throws.TypeOf<EngineException>().With.Message.StartsWith("work couldn't be set up: rclone's config/update failed"));
        Assert.That((await TrySetupAsync(client, "work")).Question, Is.Not.Null);
    }

    private async Task StartAsync(Action<IServiceCollection>? services = null)
    {
        _engine = EngineHost.Build(_home, platform: services);
        await _engine.StartAsync();
    }

    // At the root question, through alias to Target
    private async Task<EngineClient> SignedInAsync()
    {
        await StartAsync();
        var client = await ConnectAsync();
        await client.SetupRemoteAsync(new SetupRemoteParams("alias", "nas", "NAS"), CancellationToken.None);
        await client.AnswerSetupAsync("nas", Target, CancellationToken.None);
        return client;
    }

    private async Task AskedAgainForAFullPathAsync(string root)
    {
        using var client = await LocalAsync();

        var again = await client.AnswerSetupAsync("nas", root, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Question?.Name, Is.EqualTo(SetupQuestion.Root));
            Assert.That(again.Question?.Error, Does.StartWith("Give the full path, from "));
        }
    }

    // At the root question, through local, answering its own questions, such as whether to use UNC paths on Windows,
    // as they come
    private async Task<EngineClient> LocalAsync()
    {
        await StartAsync();
        var client = await ConnectAsync();
        var step = new SetupStep((await client.SetupRemoteAsync(new SetupRemoteParams("local", "nas", "NAS"), CancellationToken.None)).Question);
        while (step.Question is { Name: not SetupQuestion.Root } question)
        {
            step = await client.AnswerSetupAsync("nas", question.Default, CancellationToken.None);
        }

        return client;
    }

    // At the root question, through http to a server that never answers, so listing a folder waits
    private async Task<EngineClient> AtTheRootOfAsync(TcpListener server)
    {
        server.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
        await StartAsync();
        var client = await ConnectAsync();
        var step = new SetupStep((await client.SetupRemoteAsync(
            new SetupRemoteParams("http", "nas", "NAS", Parameters: new Dictionary<string, string> { ["url"] = url }),
            CancellationToken.None)).Question);
        while (step.Question is { Name: not SetupQuestion.Root } question)
        {
            step = await client.AnswerSetupAsync("nas", question.Default, CancellationToken.None);
        }

        return client;
    }

    // Through any rclone asks first, such as Dropbox's client ID, to signing in on another device
    private static async Task<SetupStep> ToThePasteAsync(EngineClient client, string type)
    {
        var step = new SetupStep((await client.SetupRemoteAsync(new SetupRemoteParams(type, "work", "Work"), CancellationToken.None)).Question);
        while (step.Question is { Name: not "config_is_local" } question)
        {
            step = await client.AnswerSetupAsync("work", question.Default, CancellationToken.None);
        }

        return await client.AnswerSetupAsync("work", "false", CancellationToken.None);
    }

    // As an OAuth server gives the token for a code, once, and once answer's done if it's given, such as to hold
    // rclone's step after the browser's part
    internal static async Task ServeATokenAsync(TcpListener server, Task? answer = null)
    {
        using var asked = await server.AcceptTcpClientAsync();
        using var stream = asked.GetStream();
        var read = new byte[64 * 1024];
        var request = "";
        while (!request.Contains("\r\n\r\n", StringComparison.Ordinal) || !HasBody(request))
        {
            var count = await stream.ReadAsync(read);
            if (count == 0)
            {
                break;
            }

            request += System.Text.Encoding.ASCII.GetString(read, 0, count);
        }

        if (answer is not null)
        {
            await answer;
        }

        var token = """{"access_token":"access","token_type":"bearer","refresh_token":"refresh","expires_in":3600}""";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {token.Length}\r\nConnection: close\r\n\r\n{token}"));

        static bool HasBody(string request)
        {
            var headers = request[..request.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
            var length = headers.Split("\r\n").FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            return length is null || request.Length - headers.Length - 4 >= int.Parse(length["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private async Task<EngineClient> ConnectAsync() =>
        await EngineClient.ConnectAsync(_home, Timeout, CancellationToken.None) ?? throw new AssertionException("The engine isn't running");

    // Refused while the last one is still ending
    private static async Task<SetupRemoteResult> TrySetupAsync(EngineClient client, string id, string type = "alias")
    {
        try
        {
            return await client.SetupRemoteAsync(new SetupRemoteParams(type, id, "NAS"), CancellationToken.None);
        }
        catch (EngineException)
        {
            return new SetupRemoteResult(id);
        }
    }

    // Listable or only to be passed through, into what's in it
    private static void SetListable(string folder, bool listable)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(folder);
            var acl = info.GetAccessControl();
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
            if (listable)
            {
                acl.RemoveAccessRule(rule);
            }
            else
            {
                acl.AddAccessRule(rule);
            }

            info.SetAccessControl(acl);
        }
        else
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserWrite | UnixFileMode.UserExecute | (listable ? UnixFileMode.UserRead : 0));
        }
    }

    // Once the engine has seen the last one end, or refused after the timeout
    private static async Task<SetupRemoteResult> SetUpAgainAsync(EngineClient client, string id, string type = "alias")
    {
        var timeout = DateTime.UtcNow + Timeout;
        var again = await TrySetupAsync(client, id, type);
        while (again.Question is null && DateTime.UtcNow < timeout)
        {
            await Task.Delay(100);
            again = await TrySetupAsync(client, id, type);
        }

        return again;
    }

    // Once it's in that state, or what it was in after the timeout
    private static async Task<RemoteState?> StateAsync(EngineClient client, string id, RemoteState state)
    {
        var timeout = DateTime.UtcNow + Timeout;
        RemoteState? now;
        do
        {
            now = (await client.ListRemotesAsync(CancellationToken.None)).Remotes.FirstOrDefault(remote => remote.Id == id)?.Status.State;
            if (now == state)
            {
                break;
            }

            await Task.Delay(100);
        }
        while (DateTime.UtcNow < timeout);

        return now;
    }

    private static async Task<RemoteReason?> ReasonAsync(EngineClient client, string id, RemoteReason reason)
    {
        var timeout = DateTime.UtcNow + Timeout;
        RemoteReason? now;
        do
        {
            now = (await client.ListRemotesAsync(CancellationToken.None)).Remotes.FirstOrDefault(remote => remote.Id == id)?.Status.Reason;
            if (now == reason)
            {
                break;
            }

            await Task.Delay(100);
        }
        while (DateTime.UtcNow < timeout);

        return now;
    }

    private sealed class FakeHook(Func<Rclone.SetupQuestion, Hooked> hooked) : IPresetHook
    {
        public Task<Hooked> AskingAsync(
            Rclone.SetupQuestion asked, Func<CancellationToken, Task<Dictionary<string, string>>> config, CancellationToken cancellationToken) =>
            Task.FromResult(hooked(asked));
    }
}
