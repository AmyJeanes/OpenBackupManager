using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Configuration;
using OpenBackupManager.Core.Platform;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Engine.Tests;

// Against this OS, so each OS's default is checked by the CI runner for that OS. Its own store is a fake
public class SecretsTests
{
    // The first is the OS's own store, then the file
    private static readonly SecretStoreKind OSStore = SecretStoreKinds.Parse(SecretStoreKinds.NamesOn(CurrentOS.Platform).First())!.Value;

    private string _home = "";
    private ConfigWatcher? _config;
    private FileStore _file = null!;
    private FakeStore _os = null!;

    [SetUp]
    public void CreateHome()
    {
        _home = Directory.CreateTempSubdirectory("obm-secrets-").FullName;
        _file = new FileStore(Path.Combine(_home, "secrets.json"));
        _os = new FakeStore();
    }

    [TearDown]
    public void DeleteHome()
    {
        _config?.Dispose();
        _file.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Test]
    public void NothingChosen_IsThisOSsOwnStore() =>
        Assert.That(SecretsWith("").Chosen, Is.EqualTo(SecretStoreKinds.DefaultOn(CurrentOS.Platform)));

    [Test]
    public void TheChosenStore_IsUsed() =>
        Assert.That(SecretsWith("secret-store = \"file\"").Chosen, Is.EqualTo(SecretStoreKind.File));

    // Keeping a different one, because that's the one that works and the variable is the mistake
    [Test]
    public async Task Read_WithItsVariable_UsesIt_RatherThanTheStore()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        await _file.SaveAsync("heartbeat", new Secret("stored"));
        using var given = new EnvironmentVariable("OBM_HEARTBEAT_SECRET", "given");

        var secret = await secrets.ReadAsync("heartbeat");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secret?.Reveal(), Is.EqualTo("given"));
            Assert.That((await _file.ReadAsync("heartbeat"))?.Reveal(), Is.EqualTo("stored"));
        }
    }

    // Such as one setup made before it was given. The point of giving it is that it's not kept there
    [Test]
    public async Task Read_WithItsVariable_RemovesTheSameOneFromTheStore()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        await _file.SaveAsync("heartbeat", new Secret("given"));
        using var given = new EnvironmentVariable("OBM_HEARTBEAT_SECRET", "given");

        var secret = await secrets.ReadAsync("heartbeat");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secret?.Reveal(), Is.EqualTo("given"));
            Assert.That(await _file.ReadAsync("heartbeat"), Is.Null);
        }
    }

    // Without the newlines an editor or echo leaves at its end, but with any spaces
    [TestCase("given\n", "given")]
    [TestCase("given\r\n", "given")]
    [TestCase("given\n\n", "given")]
    [TestCase(" given \n", " given ")]
    public async Task Read_WithItsFileVariable_UsesWhatsInIt(string text, string expected)
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        var file = Path.Combine(_home, "heartbeat.txt");
        await File.WriteAllTextAsync(file, text);
        using var given = new EnvironmentVariable("OBM_HEARTBEAT_SECRET_FILE", file);

        Assert.That((await secrets.ReadAsync("heartbeat"))?.Reveal(), Is.EqualTo(expected));
    }

    // Rather than one winning over the other unseen
    [Test]
    public void Read_WithBothVariables_IsRefused()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        using var given = new EnvironmentVariable("OBM_HEARTBEAT_SECRET", "given");
        using var file = new EnvironmentVariable("OBM_HEARTBEAT_SECRET_FILE", Path.Combine(_home, "heartbeat.txt"));

        Assert.That(
            () => secrets.ReadAsync("heartbeat"),
            Throws.TypeOf<EngineException>().With.Message.Contains("`OBM_HEARTBEAT_SECRET` and `OBM_HEARTBEAT_SECRET_FILE` are set"));
    }

    [Test]
    public void Read_WithAFileThatIsntThere_SaysWhich()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        var file = Path.Combine(_home, "not-here.txt");
        using var given = new EnvironmentVariable("OBM_HEARTBEAT_SECRET_FILE", file);

        Assert.That(() => secrets.ReadAsync("heartbeat"), Throws.TypeOf<EngineException>().With.Message.StartsWith($"`OBM_HEARTBEAT_SECRET_FILE` names {file}, but it can't be read"));
    }

    [Test]
    public async Task Read_WithAnEmptyFile_SaysSo()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        var file = Path.Combine(_home, "heartbeat.txt");
        await File.WriteAllTextAsync(file, "\n");
        using var given = new EnvironmentVariable("OBM_HEARTBEAT_SECRET_FILE", file);

        Assert.That(() => secrets.ReadAsync("heartbeat"), Throws.TypeOf<EngineException>().With.Message.EqualTo($"`OBM_HEARTBEAT_SECRET_FILE` names {file}, but it's empty"));
    }

    [Test]
    public void Status_NamesTheVariablesGivingSecrets()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        using var given = new EnvironmentVariable("OBM_HEARTBEAT_SECRET_FILE", "/run/secrets/heartbeat");
        using var empty = new EnvironmentVariable("OBM_WEBHOOK_SECRET", "");

        Assert.That(secrets.Status().FromEnvironment, Is.EqualTo(["OBM_HEARTBEAT_SECRET_FILE"]));
    }

    // Only Windows ignores case in their names, so only there is it used
    [Test]
    public void Status_NamesOneInLowerCase_OnlyOnWindows()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        using var given = new EnvironmentVariable("obm_heartbeat_secret", "given");

        Assert.That(secrets.Status().FromEnvironment, OperatingSystem.IsWindows() ? Is.EqualTo(["obm_heartbeat_secret"]) : Is.Null);
    }

    [Test]
    public void Status_WithNoVariables_LeavesThemOut() =>
        Assert.That(SecretsWith("secret-store = \"file\"").Status().FromEnvironment, Is.Null);

    [Test]
    public async Task Migrate_MovesEverySecret_ThenUsesTheNewStore()
    {
        var secrets = SecretsWith($"secret-store = \"{OSStore.Name()}\"");
        _os.Secrets["rclone-config"] = "one";
        _os.Secrets["heartbeat"] = "two";

        var result = await secrets.MigrateAsync("file", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new MigrateSecretsResult(2, [], _file.Path, OSStore.Name())).Using<MigrateSecretsResult>(Same));
            Assert.That(await InTheFile(), Is.EquivalentTo(new Dictionary<string, string> { ["rclone-config"] = "one", ["heartbeat"] = "two" }));
            Assert.That(_os.Secrets, Is.Empty);
            Assert.That(secrets.Chosen, Is.EqualTo(SecretStoreKind.File));
            Assert.That(File.ReadAllText(ConfigPath), Does.Contain("secret-store = \"file\""));
        }
    }

    [Test]
    public async Task Migrate_KeepsWhatTheNewStoreAlreadyHas_ButTakesTheOldOnesValues()
    {
        var secrets = SecretsWith($"secret-store = \"{OSStore.Name()}\"");
        _os.Secrets["rclone-config"] = "in use";
        await _file.SaveAsync("rclone-config", new Secret("left from before"));
        await _file.SaveAsync("heartbeat", new Secret("only here"));

        await secrets.MigrateAsync("file", CancellationToken.None);

        Assert.That(await InTheFile(), Is.EquivalentTo(new Dictionary<string, string> { ["rclone-config"] = "in use", ["heartbeat"] = "only here" }));
    }

    [Test]
    public async Task AFailedCopy_LeavesBothStoresAndTheSettingAsTheyWere()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        await _file.SaveAsync("a-first", new Secret("one"));
        await _file.SaveAsync("b-second", new Secret("two"));
        await _file.SaveAsync("c-third", new Secret("three"));
        _os.Secrets["b-second"] = "left from before";
        _os.FailSaving = "c-third";

        Assert.That(() => secrets.MigrateAsync(OSStore.Name(), CancellationToken.None),
            Throws.InstanceOf<EngineException>().With.Message.EqualTo($"Moving the secrets failed: couldn't save c-third. They're still in {_file.Path}"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_os.Secrets, Is.EquivalentTo(new Dictionary<string, string> { ["b-second"] = "left from before" }));
            Assert.That(await InTheFile(), Has.Count.EqualTo(3));
            Assert.That(secrets.Chosen, Is.EqualTo(SecretStoreKind.File));
        }
    }

    [Test]
    public void AStoreThatCantBeListed_LeavesEverythingAsItWas()
    {
        var secrets = SecretsWith($"secret-store = \"{OSStore.Name()}\"");
        _os.Secrets["rclone-config"] = "one";
        _os.FailListing = true;

        Assert.That(() => secrets.MigrateAsync("file", CancellationToken.None), Throws.InstanceOf<EngineException>().With.Message.EqualTo(
            $"Moving the secrets failed: couldn't list them. They're still in {OSStore.Title()}"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_os.Secrets, Has.Count.EqualTo(1));
            Assert.That(secrets.Chosen, Is.EqualTo(OSStore));
        }
    }

    // Such as Secret Service with no default keyring, which nothing would otherwise try until a secret is saved
    [Test]
    public void AStoreThatCantBeUsed_IsRefused_EvenWithNothingToMove()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        _os.FailListing = true;

        Assert.That(() => secrets.MigrateAsync(OSStore.Name(), CancellationToken.None),
            Throws.InstanceOf<EngineException>().With.Message.EqualTo("couldn't list them"));
        Assert.That(secrets.Chosen, Is.EqualTo(SecretStoreKind.File));
    }

    [Test]
    public void NothingChosen_AStoreThatCantBeUsed_IsntChosen()
    {
        Assume.That(SecretStoreKinds.DefaultOn(CurrentOS.Platform), Is.Null, "Only Linux has no store until one is chosen");
        var secrets = SecretsWith("");
        _os.FailListing = true;

        Assert.That(() => secrets.MigrateAsync(OSStore.Name(), CancellationToken.None),
            Throws.InstanceOf<EngineException>().With.Message.EqualTo("couldn't list them"));
        Assert.That(secrets.Chosen, Is.Null);
    }

    [Test]
    public async Task Check_SaysEachStoreCanBeUsed()
    {
        var secrets = SecretsWith("");

        Assert.That(
            await secrets.CheckAsync(CancellationToken.None),
            Is.EqualTo((SecretStoreCheck[])[new(OSStore.Name(), SecretStoreState.Usable), new("file", SecretStoreState.Usable)]));
    }

    // With only why, as the store's name is said beside it
    [Test]
    public async Task Check_ALockedStore_SaysSo()
    {
        var secrets = SecretsWith("");
        _os.ListingFails = new SecretStoreLockedException("Secret Service couldn't list the saved secrets: the keyring is locked", "the keyring is locked");

        Assert.That(
            (await secrets.CheckAsync(CancellationToken.None))[0],
            Is.EqualTo(new SecretStoreCheck(OSStore.Name(), SecretStoreState.Locked, "the keyring is locked")));
    }

    // Nothing could be kept in one that failed either, such as one that didn't answer
    [TestCase("unavailable")]
    [TestCase("failed")]
    public async Task Check_AStoreThatCantBeUsed_SaysWhy(string how)
    {
        var secrets = SecretsWith("");
        _os.ListingFails = how == "unavailable"
            ? new SecretStoreUnavailableException("Secret Service couldn't list the saved secrets: nothing provides it", "nothing provides it")
            : new SecretStoreFailedException("Secret Service couldn't list the saved secrets: nothing provides it", "nothing provides it");

        Assert.That(
            await secrets.CheckAsync(CancellationToken.None),
            Is.EqualTo((SecretStoreCheck[])[
                new(OSStore.Name(), SecretStoreState.Unavailable, "nothing provides it"),
                new("file", SecretStoreState.Usable)]));
    }

    [Test]
    public async Task Check_AnyOtherFailure_SaysItsMessage()
    {
        var secrets = SecretsWith("");
        _os.FailListing = true;

        Assert.That(
            (await secrets.CheckAsync(CancellationToken.None))[0],
            Is.EqualTo(new SecretStoreCheck(OSStore.Name(), SecretStoreState.Unavailable, "couldn't list them")));
    }

    // Not OBM_SECRET_STORE, which never reaches the engine a service starts
    [Test]
    public void NothingChosen_UsingSecrets_SaysToSetSecretStore()
    {
        Assume.That(SecretStoreKinds.DefaultOn(CurrentOS.Platform), Is.Null, "Only Linux has no store until one is chosen");
        var secrets = SecretsWith("");

        Assert.That(() => secrets.ReadAsync("rclone-config"),
            Throws.InstanceOf<EngineException>().With.Message.EqualTo("No store for secrets has been chosen. Set `secret-store` in `config.toml`"));
    }

    [Test]
    public async Task ACopyThatReadsBackDifferently_IsPutBack()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        await _file.SaveAsync("rclone-config", new Secret("one"));
        _os.GivesBackSomethingElse = true;

        Assert.That(() => secrets.MigrateAsync(OSStore.Name(), CancellationToken.None),
            Throws.InstanceOf<EngineException>().With.Message.EqualTo(
                $"Moving the secrets failed: {OSStore.Title()} gave back something different for rclone-config. They're still in {_file.Path}"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_os.Secrets, Is.Empty);
            Assert.That(secrets.Chosen, Is.EqualTo(SecretStoreKind.File));
        }
    }

    [Test]
    public async Task ACopyThatCantBePutBack_IsNamed()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        await _file.SaveAsync("a-first", new Secret("one"));
        await _file.SaveAsync("b-second", new Secret("two"));
        _os.FailSaving = "b-second";
        _os.FailRemoving = "a-first";

        Assert.That(() => secrets.MigrateAsync(OSStore.Name(), CancellationToken.None),
            Throws.InstanceOf<EngineException>().With.Message.EndsWith($". {OSStore.Title()} may still have copies of a-first"));
    }

    [Test]
    public async Task ASecretThatCantBeRemovedFromTheOldStore_IsNamed()
    {
        var secrets = SecretsWith($"secret-store = \"{OSStore.Name()}\"");
        _os.Secrets["rclone-config"] = "one";
        _os.Secrets["heartbeat"] = "two";
        _os.FailRemoving = "heartbeat";

        var result = await secrets.MigrateAsync("file", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Moved, Is.EqualTo(2));
            Assert.That(result.Left, Is.EqualTo((string[])["heartbeat"]));
            Assert.That(secrets.Chosen, Is.EqualTo(SecretStoreKind.File));
        }
    }

    // Such as one in a keyring that's since been locked. Removing them all would take it, losing the only copy
    [Test]
    public async Task ASecretListedButNotRead_StopsTheMove_AndNothingIsRemoved()
    {
        var secrets = SecretsWith($"secret-store = \"{OSStore.Name()}\"");
        _os.Secrets["a-first"] = "one";
        _os.Secrets["b-second"] = "two";
        _os.Unreadable = "b-second";

        Assert.That(() => secrets.MigrateAsync("file", CancellationToken.None), Throws.InstanceOf<EngineException>().With.Message.EqualTo(
            $"Moving the secrets failed: it listed b-second but gave nothing back for it. They're still in {OSStore.Title()}"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_os.Secrets, Has.Count.EqualTo(2));
            Assert.That(await InTheFile(), Is.Empty);
            Assert.That(secrets.Chosen, Is.EqualTo(OSStore));
        }
    }

    [Test]
    public async Task ToTheStoreInUse_DoesNothing()
    {
        var secrets = SecretsWith("secret-store = \"file\"");
        await _file.SaveAsync("rclone-config", new Secret("one"));

        var result = await secrets.MigrateAsync("file", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new MigrateSecretsResult(0, [], _file.Path, "file")).Using<MigrateSecretsResult>(Same));
            Assert.That(await InTheFile(), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task WhileTheEnvVarChoosesTheStore_ItsRefused_SayingWhatToDo()
    {
        var secrets = SecretsWith("", envVar: "file");
        await _file.SaveAsync("rclone-config", new Secret("one"));

        Assert.That(() => secrets.MigrateAsync(OSStore.Name(), CancellationToken.None), Throws.InstanceOf<EngineException>().With.Message.EqualTo(
            "`OBM_SECRET_STORE` is set where the engine runs, and overrides `secret-store` in `config.toml`. "
            + "Set `secret-store` in `config.toml` to `file`, remove `OBM_SECRET_STORE` and restart the engine, then run this again"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_os.Secrets, Is.Empty);
            Assert.That(File.ReadAllText(ConfigPath), Is.Empty);
        }
    }

    [Test]
    public void AStoreThisOSDoesntHave_IsRefused()
    {
        var elsewhere = Enum.GetValues<SecretStoreKind>().Select(kind => kind.Name()).First(name => !SecretStoreKinds.NamesOn(CurrentOS.Platform).Contains(name));

        Assert.That(() => SecretsWith("").MigrateAsync(elsewhere, CancellationToken.None),
            Throws.InstanceOf<EngineException>().With.Message.EqualTo($"This OS has no store called {elsewhere}. Choose {OSStore.Name()} or file"));
    }

    [Test]
    public async Task NothingChosen_OnlyChoosesTheStore()
    {
        Assume.That(SecretStoreKinds.DefaultOn(CurrentOS.Platform), Is.Null, "Only Linux has no store until one is chosen");
        var secrets = SecretsWith("");

        var result = await secrets.MigrateAsync("file", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.From, Is.Null);
            Assert.That(secrets.Chosen, Is.EqualTo(SecretStoreKind.File));
        }
    }

    [Test]
    public async Task ASaveWhileMoving_WaitsAndGoesToTheNewStore()
    {
        var secrets = SecretsWith($"secret-store = \"{OSStore.Name()}\"");
        _os.Secrets["rclone-config"] = "one";
        _os.Listing = new TaskCompletionSource();

        var migrating = secrets.MigrateAsync("file", CancellationToken.None);
        var saving = secrets.SaveAsync("heartbeat", new Secret("saved while moving"));
        _os.Listing.SetResult();
        await Task.WhenAll(migrating, saving);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await InTheFile(), Is.EquivalentTo(new Dictionary<string, string> { ["rclone-config"] = "one", ["heartbeat"] = "saved while moving" }));
            Assert.That(_os.Secrets, Is.Empty);
        }
    }

    [Test]
    public async Task ReadSaveAndRemove_UseTheChosenStore()
    {
        var secrets = SecretsWith($"secret-store = \"{OSStore.Name()}\"");

        await secrets.SaveAsync("rclone-config", new Secret("one"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_os.Secrets, Is.EquivalentTo(new Dictionary<string, string> { ["rclone-config"] = "one" }));
            Assert.That((await secrets.ReadAsync("rclone-config"))?.Reveal(), Is.EqualTo("one"));
            Assert.That(await secrets.RemoveAsync("rclone-config"), Is.True);
            Assert.That(_os.Secrets, Is.Empty);
        }
    }

    private string ConfigPath => Path.Combine(_home, "config.toml");

    private static bool Same(MigrateSecretsResult a, MigrateSecretsResult b) =>
        a.From == b.From && a.Moved == b.Moved && a.Left.SequenceEqual(b.Left) && a.File == b.File;

    private Secrets SecretsWith(string text, string? envVar = null)
    {
        File.WriteAllText(ConfigPath, text);
        _config = new ConfigWatcher(new ConfigFile(ConfigPath, name => name == "OBM_SECRET_STORE" ? envVar : null), NullLogger<ConfigWatcher>.Instance);
        var services = new ServiceCollection()
            .AddKeyedSingleton<ISecretStore>(OSStore, _os)
            .AddKeyedSingleton<ISecretStore>(SecretStoreKind.File, _file)
            .BuildServiceProvider();
        return new Secrets(services, _config, _file, NullLogger<Secrets>.Instance);
    }

    private async Task<Dictionary<string, string>> InTheFile()
    {
        var secrets = new Dictionary<string, string>();
        foreach (var name in await _file.ListAsync())
        {
            secrets[name] = (await _file.ReadAsync(name))!.Reveal();
        }

        return secrets;
    }

    // Fails or misbehaves as it's told, so each way a migrate can go wrong can be tried
    private sealed class FakeStore : ISecretStore
    {
        public Dictionary<string, string> Secrets { get; } = [];

        public string? FailSaving { get; set; }

        public string? FailRemoving { get; set; }

        public bool GivesBackSomethingElse { get; set; }

        public bool FailListing { get; set; }

        public Exception? ListingFails { get; set; }

        // Listed, but read as missing
        public string? Unreadable { get; set; }

        // Listing waits for it once it has the names, so something else can be tried part way through
        public TaskCompletionSource? Listing { get; set; }

        public Task<Secret?> ReadAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(name != Unreadable && Secrets.TryGetValue(name, out var value) ? new Secret(GivesBackSomethingElse ? value + " changed" : value) : null);

        public Task SaveAsync(string name, Secret secret, CancellationToken cancellationToken = default)
        {
            if (name == FailSaving)
            {
                throw new InvalidOperationException($"couldn't save {name}");
            }

            Secrets[name] = secret.Reveal();
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken cancellationToken = default) =>
            name == FailRemoving ? throw new InvalidOperationException($"couldn't remove {name}") : Task.FromResult(Secrets.Remove(name));

        public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
        {
            if (FailListing)
            {
                throw new InvalidOperationException("couldn't list them");
            }

            if (ListingFails is not null)
            {
                throw ListingFails;
            }

            string[] names = [.. Secrets.Keys.Order(StringComparer.Ordinal)];
            if (Listing is not null)
            {
                await Listing.Task;
            }

            return names;
        }
    }
}
