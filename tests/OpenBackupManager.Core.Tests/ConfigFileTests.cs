using System.Runtime.Versioning;
using OpenBackupManager.Core.Configuration;
using OpenBackupManager.Core.Platform;

namespace OpenBackupManager.Core.Tests;

public class ConfigFileTests
{
    private const string IdRules =
        "can only use lowercase letters, digits and hyphens, up to 32 characters, and can't be con, prn, aux, nul, com0 to com9 or lpt0 to lpt9";

    private string _folder = "";

    private string FilePath => Path.Combine(_folder, "config.toml");

    [SetUp]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("obm-config-").FullName;

    [TearDown]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void Parse_LeavesOutSettingsAtTheirDefaults()
    {
        var result = ConfigFile.Parse("");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config, Is.EqualTo(new AppConfig()));
            Assert.That(result.Config!.Version, Is.EqualTo(AppConfig.CurrentVersion));
            Assert.That(result.Config.StartAtLogin, Is.Null);
            Assert.That(result.Config.Updates.Prereleases, Is.Null);
            Assert.That(result.Problems, Is.Empty);
        }
    }

    [Test]
    public void Parse_ReadsEverySetting()
    {
        var result = ConfigFile.Parse("""
            version = 1
            start-at-login = false
            ask-before-quitting = false
            secret-store = "file"

            [updates]
            prereleases = true

            [[remotes]]
            id = "onedrive-2"
            name = "OneDrive"
            root = "OpenBackupManager/"
            """);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Problems, Is.Empty);
            Assert.That(result.Config!.StartAtLogin, Is.False);
            Assert.That(result.Config.AskBeforeQuitting, Is.False);
            Assert.That(result.Config.SecretStore, Is.EqualTo("file"));
            Assert.That(result.Config.Updates.Prereleases, Is.True);
            Assert.That(result.Config.Remotes, Is.EquivalentTo([new RemoteSettings { Id = "onedrive-2", Name = "OneDrive", Root = "OpenBackupManager/" }]));
        }
    }

    [Test]
    public void Parse_AcceptsDottedKeys() =>
        Assert.That(ConfigFile.Parse("updates.prereleases = false").Config!.Updates.Prereleases, Is.False);

    [Test]
    public void Parse_SyntaxError_NamesTheLine()
    {
        var result = ConfigFile.Parse("version = 1\n[updates]\nprereleases = tru\n");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config, Is.Null);
            Assert.That(result.HasErrors, Is.True);
            Assert.That(result.Problems.First(p => p.IsError).Line, Is.EqualTo(3));
        }
    }

    [TestCase("[updates]\nprereleases = \"yes\"", 2, "`updates.prereleases` should be true or false")]
    [TestCase("version = \"1\"", 1, "`version` should be a whole number")]
    [TestCase("[[remotes]]\nid = 7", 2, "`remotes.id` should be text in quotes")]
    [TestCase("version = 0", 1, "`version` should be 1 or more")]
    [TestCase("[remotes]\nid = \"a\"", 1, "`remotes` should be `[[remotes]]`")]
    [TestCase("[[updates]]\nprereleases = true", 1, "`updates` should be `[updates]`")]
    [TestCase("version = 1\nupdates = { automatic = false }", 2, "`updates` should be `[updates]`")]
    [TestCase("remotes = { id = \"a\" }", 1, "`remotes` should be `[[remotes]]`")]
    [TestCase("[[remotes]]\nname = \"A\"", 1, "each `[[remotes]]` needs an `id`")]
    [TestCase("[[remotes]]\nid = \"One Drive\"", 2, "the remote id \"One Drive\" " + IdRules)]
    [TestCase("[[remotes]]\nid = \"../x\"", 2, "the remote id \"../x\" " + IdRules)]
    [TestCase("[[remotes]]\nid = \"abcdefghijklmnopqrstuvwxyz-1234567\"", 2, "the remote id \"abcdefghijklmnopqrstuvwxyz-1234567\" " + IdRules)]
    [TestCase("[[remotes]]\nid = \"nul\"", 2, "the remote id \"nul\" " + IdRules)]
    [TestCase("[[remotes]]\nid = \"com1\"", 2, "the remote id \"com1\" " + IdRules)]
    [TestCase("[[remotes]]\nid = \"a\"\nname = \"a\"\nroot = \"\"\n[[remotes]]\nid = \"a\"\nname = \"a\"\nroot = \"\"", 6, "the remote id \"a\" is used twice")]
    [TestCase("[[remotes]]\nid = \"a\"", 1, "the remote \"a\" needs a `root`, the folder on it to use, such as `root = \"OpenBackupManager/\"`")]
    [TestCase("[[remotes]]\nid = \"a\"\nroot = \"\"", 1, "the remote \"a\" needs a `name` to show, such as `name = \"Work OneDrive\"`")]
    [TestCase("[[remotes]]\nid = \"a\"\nname = \"\"\nroot = \"\"", 1, "the remote \"a\" needs a `name` to show, such as `name = \"Work OneDrive\"`")]
    public void Parse_Mistake_IsAnErrorNamingTheLine(string text, int line, string message)
    {
        var result = ConfigFile.Parse(text);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config, Is.Null);
            Assert.That(result.Problems.Where(p => p.IsError).Select(p => p.ToString()), Has.One.EqualTo($"line {line}: {message}"));
        }
    }

    // Only the device names themselves
    [TestCase("console")]
    [TestCase("com10")]
    [TestCase("nul-2")]
    public void Parse_ARemoteIdLikeADeviceName_IsFine(string id) =>
        Assert.That(ConfigFile.Parse($"[[remotes]]\nid = \"{id}\"\nname = \"{id}\"\nroot = \"\"").Problems, Is.Empty);

    // Each OS's own list is checked by the CI runner for that OS
    [TestCase("vault")]
    [TestCase(null)]
    public void Parse_AStoreThisOSDoesntHave_IsAMistake_NamingTheOnesItHas(string? store)
    {
        store ??= OperatingSystem.IsWindows() ? "keychain" : "credential-manager";

        Assert.That(
            ConfigFile.Parse($"secret-store = \"{store}\"").Problems.Select(p => (p.ToString(), p.IsError)),
            Is.EquivalentTo([($"line 1: `secret-store` should be one of: {ThisOSsStores}", true)]));
    }

    [Test]
    public void Parse_TomlynsOwnError_IsPassedOnAsItIs()
    {
        var problem = ConfigFile.Parse("[updates]\nprereleases = tru\n").Problems.Single(p => p.IsError);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(problem.Kind, Is.EqualTo(ConfigProblemKind.Toml));
            Assert.That(problem.ToString(), Is.EqualTo("line 2: Unexpected token `tru` for a value"));
        }
    }

    [Test]
    public void Parse_SectionOfTheWrongShape_IsAnErrorNamingTheLine()
    {
        var result = ConfigFile.Parse("version = 1\nremotes = 5\n");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config, Is.Null);
            Assert.That(result.Problems.Single(), Has.Property(nameof(ConfigProblem.Line)).EqualTo(2).And.Property(nameof(ConfigProblem.IsError)).True);
        }
    }

    [TestCase("[updates]\nprerelease = true", 2, "`updates.prerelease` isn't a known setting")]
    [TestCase("colour = \"blue\"", 1, "`colour` isn't a known setting")]
    [TestCase("[sync]\ntransfers = 4", 1, "`[sync]` isn't a known section")]
    public void Parse_UnknownKey_IsOnlyAWarning(string text, int line, string message)
    {
        var result = ConfigFile.Parse(text);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config, Is.Not.Null);
            Assert.That(result.Problems.Select(p => (p.ToString(), p.IsError)), Is.EquivalentTo([($"line {line}: {message}", false)]));
        }
    }

    [Test]
    public void Parse_NewerVersion_IsReadButMarked()
    {
        var result = ConfigFile.Parse("version = 2\n[updates]\nprereleases = true\n");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config!.Version, Is.EqualTo(2));
            Assert.That(result.Config.Updates.Prereleases, Is.True);
            Assert.That(result.Problems.Single().IsError, Is.False);
        }
    }

    [Test]
    public void DefaultText_HasNoProblems()
    {
        var result = ConfigFile.Parse(ConfigFile.DefaultText);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Problems, Is.Empty);
            Assert.That(result.Config, Is.EqualTo(new AppConfig()));
        }
    }

    [TestCase("start-at-login", "OBM_START_AT_LOGIN")]
    [TestCase("secret-store", "OBM_SECRET_STORE")]
    [TestCase("updates.automatic", "OBM_UPDATES_AUTOMATIC")]
    [TestCase("updates", null)]
    [TestCase("remotes.id", null)]
    public void EachSettingsEnvVar_IsNamedFromItsKey(string path, string? envVar) =>
        Assert.That(Settings.Find(path)!.EnvVar, Is.EqualTo(envVar));

    [Test]
    public void Parse_AnEnvVar_WinsOverTheFile()
    {
        var result = ConfigFile.Parse(
            "start-at-login = true\n[updates]\nautomatic = true\n",
            EnvVars(("OBM_START_AT_LOGIN", "false"), ("OBM_UPDATES_AUTOMATIC", "false")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Problems, Is.Empty);
            Assert.That(result.Config!.StartAtLogin, Is.False);
            Assert.That(result.Config.Updates.Automatic, Is.False);
        }
    }

    [Test]
    public void Parse_AnEnvVar_SetsWhatTheFileLeavesOut()
    {
        var result = ConfigFile.Parse("", EnvVars(("OBM_START_AT_LOGIN", "false"), ("OBM_UPDATES_PRERELEASES", "true")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config!.StartAtLogin, Is.False);
            Assert.That(result.Config.Updates.Prereleases, Is.True);
        }
    }

    [Test]
    public void Parse_AnEmptyEnvVar_IsLeftOut() =>
        Assert.That(ConfigFile.Parse("secret-store = \"file\"", EnvVars(("OBM_SECRET_STORE", ""))).Config!.SecretStore, Is.EqualTo("file"));

    // Hand-written files often end without a line break, because editors such as VS Code and Notepad leave it out
    [TestCase("version = 1")]
    [TestCase("version = 1 # mine")]
    public void Parse_AnEnvVar_AfterALastLineWithNoLineBreak(string text) =>
        Assert.That(ConfigFile.Parse(text, EnvVars(("OBM_SECRET_STORE", "file"))).Config!.SecretStore, Is.EqualTo("file"));

    [Test]
    public void Parse_AnEnvVar_InAnEmptySection() =>
        Assert.That(ConfigFile.Parse("version = 1\n[updates]\n", EnvVars(("OBM_UPDATES_AUTOMATIC", "false"))).Config!.Updates.Automatic, Is.False);

    [Test]
    public void Parse_AnEnvVar_BesideASectionsDottedKeys()
    {
        var result = ConfigFile.Parse("updates.automatic = false\n", EnvVars(("OBM_UPDATES_PRERELEASES", "true")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config!.Updates.Automatic, Is.False);
            Assert.That(result.Config.Updates.Prereleases, Is.True);
        }
    }

    [TestCase("OBM_UPDATES_AUTOMATIC", "maybe", "`updates.automatic` should be true or false")]
    [TestCase("OBM_SECRET_STORE", "vault", "`secret-store` should be one of: {stores}")]
    public void Parse_AnEnvVarWithAMistake_IsAnErrorNamingIt(string envVar, string value, string message)
    {
        var result = ConfigFile.Parse("", EnvVars((envVar, value)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config, Is.Null);
            Assert.That(result.Problems.Select(p => (p.ToString(), p.IsError)), Is.EquivalentTo([($"environment variable `{envVar}`: {message.Replace("{stores}", ThisOSsStores)}", true)]));
        }
    }

    [Test]
    public void Edit_ChangesAValue_KeepingCommentsAndLayout() =>
        Assert.That(
            ConfigFile.Edit("# Mine\nversion = 1\n\n[updates]\nprereleases   = false # trying it\n", "updates", "prereleases", true),
            Is.EqualTo("# Mine\nversion = 1\n\n[updates]\nprereleases   = true # trying it\n"));

    [Test]
    public void Edit_AddsToAnExistingSection() =>
        Assert.That(
            ConfigFile.Edit("[updates]\n# about updates\n\n[[remotes]]\nid = \"a\"\n", "updates", "prereleases", true),
            Is.EqualTo("[updates]\nprereleases = true\n# about updates\n\n[[remotes]]\nid = \"a\"\n"));

    [Test]
    public void Edit_AddsTheSection() =>
        Assert.That(ConfigFile.Edit("version = 1", "updates", "prereleases", false), Is.EqualTo("version = 1\n\n[updates]\nprereleases = false\n"));

    [Test]
    public void Edit_AddsATopLevelSettingBeforeTheSections() =>
        Assert.That(
            ConfigFile.Edit("version = 1\n\n[updates]\nprereleases = true\n", null, "start-at-login", false),
            Is.EqualTo("version = 1\nstart-at-login = false\n\n[updates]\nprereleases = true\n"));

    [TestCase("version = 1", "version = 1\nsecret-store = \"file\"\n")]
    [TestCase("version = 1 # mine", "version = 1 # mine\nsecret-store = \"file\"\n")]
    public void Edit_AddsAfterALastLineWithNoLineBreak(string text, string edited) =>
        Assert.That(ConfigFile.Edit(text, null, "secret-store", "file"), Is.EqualTo(edited));

    [Test]
    public void Edit_AddsToTheEndOfASectionWithNoLineBreak() =>
        Assert.That(ConfigFile.Edit("[updates]\nautomatic = false", "updates", "prereleases", true), Is.EqualTo("[updates]\nautomatic = false\nprereleases = true\n"));

    [TestCase("version = 1\n\n# about updates\n[updates]\n# none yet\n", "version = 1\n\n# about updates\n[updates]\nautomatic = false\n# none yet\n")]
    [TestCase("[updates]", "[updates]\nautomatic = false\n")]
    public void Edit_AddsToAnEmptySection(string text, string edited) =>
        Assert.That(ConfigFile.Edit(text, "updates", "automatic", false), Is.EqualTo(edited));

    [Test]
    public void Edit_AddsBesideASectionsDottedKeys() =>
        Assert.That(
            ConfigFile.Edit("version = 1\nupdates.automatic = false\n", "updates", "prereleases", true),
            Is.EqualTo("version = 1\nupdates.automatic = false\nupdates.prereleases = true\n"));

    [Test]
    public void Edit_ChangesADottedKey() =>
        Assert.That(ConfigFile.Edit("updates.automatic = false\n", "updates", "automatic", true), Is.EqualTo("updates.automatic = true\n"));

    [Test]
    public void Edit_RemovesASetting() =>
        Assert.That(
            ConfigFile.Edit("[updates]\nprereleases = true # trying it\n# kept\n", "updates", "prereleases", null),
            Is.EqualTo("[updates]\n# kept\n"));

    [Test]
    public void Edit_KeepsWindowsLineEndings() =>
        Assert.That(ConfigFile.Edit("version = 1\r\n", "updates", "prereleases", true), Is.EqualTo("version = 1\r\n\r\n[updates]\r\nprereleases = true\r\n"));

    [Test]
    public void Append_AddsAnEntryAtTheEnd_LeavingOutKeysWithNoValue() =>
        Assert.That(
            ConfigFile.Append("version = 1\n\n[updates]\nautomatic = false # mine\n", "remotes", [("id", "onedrive"), ("name", null), ("root", "OpenBackupManager/")]),
            Is.EqualTo("version = 1\n\n[updates]\nautomatic = false # mine\n\n[[remotes]]\nid = \"onedrive\"\nroot = \"OpenBackupManager/\"\n"));

    [TestCase("", "[[remotes]]\nid = \"nas\"\n")]
    [TestCase("version = 1", "version = 1\n\n[[remotes]]\nid = \"nas\"\n")]
    [TestCase("version = 1\r\n", "version = 1\r\n\r\n[[remotes]]\r\nid = \"nas\"\r\n")]
    public void Append_FitsTheFile(string text, string appended) =>
        Assert.That(ConfigFile.Append(text, "remotes", [("id", "nas")]), Is.EqualTo(appended));

    // A comment above it is kept, because it may be about what's before it
    [TestCase(
        "version = 1\n\n[[remotes]]\nid = \"onedrive\"\nroot = \"\"\n\n# Mine\n[[remotes]]\nid = \"nas\" # it\nroot = \"\"\n\n[[remotes]]\nid = \"photos\"\n",
        "version = 1\n\n[[remotes]]\nid = \"onedrive\"\nroot = \"\"\n\n# Mine\n\n[[remotes]]\nid = \"photos\"\n")]
    [TestCase("version = 1\n\n[[remotes]]\nid = \"nas\"\nroot = \"\"\n", "version = 1\n")]
    [TestCase("version = 1\r\n\r\n[[remotes]]\r\nid = \"nas\"\r\nroot = \"\"\r\n", "version = 1\r\n")]
    [TestCase("[[remotes]]\nid = \"nas\"\n", "")]
    [TestCase("[[remotes]]\nid = \"nas\"", "")]
    [TestCase("[[remotes]]\nid = \"onedrive\"\n", "[[remotes]]\nid = \"onedrive\"\n")]
    public void Cut_TakesOutTheEntry_AndTheBlankLineBeforeIt(string text, string cut) =>
        Assert.That(ConfigFile.Cut(text, "remotes", "id", "nas"), Is.EqualTo(cut));

    [Test]
    public void Remove_TakesOutTheRemote()
    {
        File.WriteAllText(FilePath, "version = 1\n\n[[remotes]]\nid = \"nas\"\nname = \"NAS\"\nroot = \"\"\n\n[[remotes]]\nid = \"photos\"\nname = \"Photos\"\nroot = \"\"\n");

        new ConfigFile(FilePath).Remove("remotes", "id", "nas");

        Assert.That(new ConfigFile(FilePath).Read().Config!.Remotes.Select(remote => remote.Id), Is.EqualTo(["photos"]));
    }

    // As two setups can finish at once in the engine, or one while its secrets are moved
    [Test]
    public void Changes_AtOnce_AreAllKept()
    {
        File.WriteAllText(FilePath, "version = 1\n");
        var ids = Enumerable.Range(0, 20).Select(i => $"remote-{i}").ToList();

        Parallel.ForEach(ids, id => new ConfigFile(FilePath).Add("remotes", [("id", id), ("name", id), ("root", "")]));

        Assert.That(new ConfigFile(FilePath).Read().Config!.Remotes.Select(remote => remote.Id), Is.EquivalentTo(ids));
    }

    // TOML takes a backslash in a quoted string as the start of an escape. A Windows root is full of them
    [TestCase(@"D:\Backups\new\")]
    [TestCase(@"\\nas\share\Back ups\")]
    [TestCase("Mine \"quoted\"\twith # in it/")]
    public void Add_KeepsARootAsGiven(string root)
    {
        File.WriteAllText(FilePath, "version = 1\n");

        new ConfigFile(FilePath).Add("remotes", [("id", "nas"), ("name", "NAS"), ("root", root)]);

        Assert.That(new ConfigFile(FilePath).Read().Config!.Remotes.Single().Root, Is.EqualTo(root));
    }

    [Test]
    public void Add_LeavesTheFileAlone_WhenItWouldBreakIt()
    {
        var text = "version = 1\n\n[[remotes]]\nid = \"nas\"\nname = \"nas\"\nroot = \"\"\n";
        File.WriteAllText(FilePath, text);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => new ConfigFile(FilePath).Add("remotes", [("id", "nas"), ("root", "")]),
                Throws.TypeOf<InvalidOperationException>().With.Message.StartsWith("Adding to `remotes` would break `config.toml`"));
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(text));
        }
    }

    [Test]
    public void Read_MissingFile_GivesTheDefaults()
    {
        var result = new ConfigFile(FilePath, EnvVars()).Read();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config, Is.EqualTo(new AppConfig()));
            Assert.That(result.Problems, Is.Empty);
        }
    }

    [Test]
    public void Read_MissingFile_StillHasTheEnvVars() =>
        Assert.That(new ConfigFile(FilePath, EnvVars(("OBM_SECRET_STORE", "file"))).Read().Config!.SecretStore, Is.EqualTo("file"));

    [Test]
    public void Read_WorksWhileAnotherProgramHasTheFileOpenToWrite()
    {
        File.WriteAllText(FilePath, "[updates]\nprereleases = true\n");
        using var editor = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        Assert.That(new ConfigFile(FilePath, EnvVars()).Read().Config!.Updates.Prereleases, Is.True);
    }

    [Test]
    public void AnEditorCanSave_WhileTheFileIsBeingRead()
    {
        File.WriteAllText(FilePath, "version = 1\n");
        using var reading = ConfigFile.OpenShared(FilePath);

        File.WriteAllText(FilePath, "version = 1 # mine\n");

        Assert.That(ConfigFile.ReadText(FilePath), Is.EqualTo("version = 1 # mine\n"));
    }

    [Test]
    public void Set_WaitsForAReadToFinish()
    {
        File.WriteAllText(FilePath, "version = 1\n");
        var reading = ConfigFile.OpenShared(FilePath);
        var readDone = Task.Delay(100).ContinueWith(_ => reading.Dispose(), TaskScheduler.Default);

        new ConfigFile(FilePath).Set("updates", "prereleases", true);
        readDone.Wait();

        Assert.That(new ConfigFile(FilePath, EnvVars()).Read().Config!.Updates.Prereleases, Is.True);
    }

    [Test]
    public void CreateIfMissing_WritesTheStartingFileOnce()
    {
        var file = new ConfigFile(FilePath);
        file.CreateIfMissing();
        var created = File.ReadAllText(FilePath);
        File.WriteAllText(FilePath, "version = 1 # mine\n");

        file.CreateIfMissing();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created, Is.EqualTo(ConfigFile.DefaultText.ReplaceLineEndings("\n")));
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo("version = 1 # mine\n"));
        }
    }

    [Test]
    public void Set_SwapsInTheNewFileAndKeepsTheOldOne()
    {
        File.WriteAllText(FilePath, "version = 1 # mine\n");

        new ConfigFile(FilePath).Set("updates", "prereleases", true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo("version = 1 # mine\n\n[updates]\nprereleases = true\n"));
            Assert.That(File.ReadAllText(FilePath + ".bak"), Is.EqualTo("version = 1 # mine\n"));
            Assert.That(File.Exists(FilePath + ".tmp"), Is.False);
        }
    }

    // Such as one a save cut short left, which would replace the copy worth going back to
    [TestCase(new byte[] { (byte)'\n' })]
    [TestCase(new byte[] { 0xEF, 0xBB, 0xBF }, Description = "Only the mark some editors start a UTF-8 file with")]
    public void Set_OnABlankFile_KeepsTheOldCopy(byte[] blank)
    {
        File.WriteAllText(FilePath + ".bak", "version = 1 # mine\n");
        File.WriteAllBytes(FilePath, blank);

        new ConfigFile(FilePath).Set("updates", "prereleases", true);

        Assert.That(File.ReadAllText(FilePath + ".bak"), Is.EqualTo("version = 1 # mine\n"));
    }

    // As a dotfiles manager makes it, so the copy it keeps is what's changed, rather than replaced by a file of its own
    [Test]
    public void Set_ThroughALink_ChangesTheFileItLinksTo()
    {
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, "dotfiles")).FullName, "config.toml");
        File.WriteAllText(target, "version = 1 # mine\n");
        LinkFile(FilePath, Path.Combine("dotfiles", "config.toml"));

        new ConfigFile(FilePath).Set("updates", "prereleases", true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new FileInfo(FilePath).LinkTarget, Is.EqualTo(Path.Combine("dotfiles", "config.toml")));
            Assert.That(File.ReadAllText(target), Is.EqualTo("version = 1 # mine\n\n[updates]\nprereleases = true\n"));
            Assert.That(File.ReadAllText(FilePath + ".bak"), Is.EqualTo("version = 1 # mine\n"));
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(target)!), Is.EqualTo((string[])[target]));
        }
    }

    // Or another user holding it would stop the engine reading it. With the folder, as the XDG spec asks
    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void Set_MakesTheFileAndItsFolderOnlyForThisUser()
    {
        var folder = Path.Combine(_folder, "openbackupmanager");
        var path = Path.Combine(folder, "config.toml");

        new ConfigFile(path).Set("updates", "prereleases", true);
        new ConfigFile(path).Set("updates", "prereleases", false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.GetUnixFileMode(folder), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            Assert.That(File.GetUnixFileMode(path), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
            Assert.That(File.GetUnixFileMode(path + ".bak"), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        }
    }

    // As who it's shared with may have been chosen
    [Test]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public void Set_KeepsWhoCanOpenTheFileItReplaces()
    {
        const UnixFileMode Shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        new ConfigFile(FilePath).Set("updates", "prereleases", true);
        File.SetUnixFileMode(FilePath, Shared);

        new ConfigFile(FilePath).Set("updates", "prereleases", false);

        Assert.That(File.GetUnixFileMode(FilePath), Is.EqualTo(Shared));
    }

    [Test]
    public void Set_StartsFromTheStartingFile()
    {
        new ConfigFile(FilePath).Set("updates", "prereleases", true);

        var result = new ConfigFile(FilePath, EnvVars()).Read();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Config!.Updates.Prereleases, Is.True);
            Assert.That(File.ReadAllText(FilePath), Does.StartWith("# Open Backup Manager's settings"));
        }
    }

    [Test]
    public void Set_NeverWritesAnEnvVarsValue()
    {
        File.WriteAllText(FilePath, "version = 1\n");
        var file = new ConfigFile(FilePath, EnvVars(("OBM_UPDATES_AUTOMATIC", "false")));

        file.Set("updates", "prereleases", true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo("version = 1\n\n[updates]\nprereleases = true\n"));
            Assert.That(file.Read().Config!.Updates.Automatic, Is.False);
        }
    }

    [TestCase("version = 1\nprereleases = tru\n", "can't be changed until it's fixed")]
    [TestCase("version = 2\n", "newer version")]
    [TestCase("updates = { automatic = false }\n", "`updates` should be `[updates]`")]
    public void Set_LeavesTheFileAlone_WhenItCantBeChanged(string text, string reason)
    {
        File.WriteAllText(FilePath, text);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => new ConfigFile(FilePath).Set("updates", "prereleases", true), Throws.TypeOf<ConfigException>().With.Message.Contains(reason));
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(text));
        }
    }

    private static string ThisOSsStores => string.Join(", ", SecretStoreKinds.NamesOn(CurrentOS.Platform).Select(name => $"`{name}`"));

    // Windows only lets an admin, or Developer Mode, make symbolic links. CI's runners run as admin
    private static void LinkFile(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"Can't make symbolic links here: {e.Message}");
        }
    }

    // Only these, rather than whatever's set where the tests run
    private static Func<string, string?> EnvVars(params (string Name, string Value)[] envVars) =>
        name => envVars.FirstOrDefault(v => v.Name == name).Value;
}
