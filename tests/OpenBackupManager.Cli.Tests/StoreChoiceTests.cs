using System.Globalization;
using OpenBackupManager.Core.Platform;
using OpenBackupManager.Core.Protocol;
using Spectre.Console.Testing;

namespace OpenBackupManager.Cli.Tests;

// With what the engine does standing in for it, because only on Linux is there no store until one is chosen
public class StoreChoiceTests
{
    private const string File = "/home/amy/.local/state/openbackupmanager/secrets.json";

    private const string Intro = "This device has nowhere to keep secrets yet, such as the password that protects your remotes' connection details.";

    private const string Locked = "Secret Service's keyring is locked. Unlock it, then choose it again, or choose a file.";

    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, shift: false, alt: false, control: false);

    private static readonly SecretsStatus NoneChosen = new();

    private static readonly SecretStoreCheck File_ = new("file", SecretStoreState.Usable);

    private static readonly SecretStoreCheck SecretService = new("secret-service", SecretStoreState.Usable);

    private static readonly SecretStoreCheck SecretServiceLocked = new("secret-service", SecretStoreState.Locked, "the keyring is locked");

    private static readonly SecretStoreCheck NoSecretService = new("secret-service", SecretStoreState.Unavailable, "nothing provides it, such as GNOME Keyring or KWallet");

    private static string SecretServiceFacts => "Secret Service: " + SecretStoreKind.SecretService.Facts(CultureInfo.CurrentCulture);

    private static string FileFacts => "A file: " + SecretStoreKind.File.Facts(CultureInfo.CurrentCulture);

    private readonly List<string> _chosen = [];
    private TestConsole _console = null!;
    private Queue<SecretStoreCheck[]> _checks = null!;
    private int _checked;

    [SetUp]
    public void SetUp()
    {
        _chosen.Clear();
        _checked = 0;
        // Wide enough that the facts aren't wrapped
        _console = new TestConsole().Interactive().Width(1000);
    }

    [TearDown]
    public void TearDown() => _console.Dispose();

    [Test]
    public async Task WithAStoreChosen_AsksNothing()
    {
        var chosen = await EnsureAsync([SecretService, File_], secrets: new SecretsStatus("secret-service"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen, Is.True);
            Assert.That(_chosen, Is.Empty);
            Assert.That(_checked, Is.Zero);
            Assert.That(_console.Output, Is.Empty);
        }
    }

    [Test]
    public async Task Asks_WithEachStoresFacts()
    {
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);

        var chosen = await EnsureAsync([SecretService, File_]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen, Is.True);
            Assert.That(_chosen, Is.EqualTo(["file"]));
            Assert.That(_console.Output, Does.StartWith(string.Join("\n", Intro, "", SecretServiceFacts, "", FileFacts, "")));
            Assert.That(_console.Output, Does.Contain("Where should this device keep secrets? A file"));
            Assert.That(_console.Output, Does.EndWith($"Secrets will be kept in {File}. To change that later, run obm secrets migrate.\n"));
        }
    }

    // With nothing to say it's the better one
    [Test]
    public async Task StartsOnSecretService()
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        await EnsureAsync([SecretService, File_]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_chosen, Is.EqualTo(["secret-service"]));
            Assert.That(_console.Output, Does.EndWith("Secrets will be kept in Secret Service. To change that later, run obm secrets migrate.\n"));
        }
    }

    [Test]
    public async Task ALockedStore_SaysSo_AndChoosingIt_SaysHowToGoOn()
    {
        _console.Input.PushKey(ConsoleKey.Enter);
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);

        var chosen = await EnsureAsync([SecretServiceLocked, File_], [SecretServiceLocked, File_]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen, Is.True);
            Assert.That(_chosen, Is.EqualTo(["file"]));
            Assert.That(_console.Output, Does.Contain("Secret Service  locked"));
            Assert.That(_console.Output, Does.Contain("Error: " + Locked));
        }
    }

    [Test]
    public async Task ALockedStore_UnlockedSince_IsChosen()
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        await EnsureAsync([SecretServiceLocked, File_], [SecretService, File_]);

        Assert.That(_chosen, Is.EqualTo(["secret-service"]));
    }

    [Test]
    public async Task AStoreRefused_SaysWhy_AndAsksAgain()
    {
        _console.Input.PushKey(ConsoleKey.Enter);
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);

        var chosen = await EnsureAsync([SecretService, File_], [SecretService, File_], refuse: "secret-service");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen, Is.True);
            Assert.That(_chosen, Is.EqualTo(["secret-service", "file"]));
            Assert.That(_console.Output, Does.Contain("Error: Secret Service couldn't list the saved secrets: it didn't answer within 10 seconds"));
            Assert.That(_console.Output, Does.EndWith($"Secrets will be kept in {File}. To change that later, run obm secrets migrate.\n"));
        }
    }

    // Such as a keyring locked between the list and choosing it
    [Test]
    public async Task AStoreRefused_ThatsLockedNow_SaysHowToGoOn()
    {
        _console.Input.PushKey(ConsoleKey.Enter);
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);

        await EnsureAsync([SecretService, File_], [SecretServiceLocked, File_], refuse: "secret-service");

        Assert.That(_console.Output, Does.Contain("Error: " + Locked));
    }

    [Test]
    public async Task WithOnlyAFile_AsksToKeepThemThere_SayingWhy()
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        var chosen = await EnsureAsync([NoSecretService, File_]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen, Is.True);
            Assert.That(_chosen, Is.EqualTo(["file"]));
            Assert.That(_console.Output, Does.StartWith(string.Join(
                "\n", Intro, "", "Secret Service can't be used here: nothing provides it, such as GNOME Keyring or KWallet.", "", FileFacts, "", "Keep secrets in a file?")));
            Assert.That(_console.Output, Does.Not.Contain(SecretServiceFacts));
            Assert.That(_console.Output, Does.EndWith($"Secrets will be kept in {File}. To change that later, run obm secrets migrate.\n"));
        }
    }

    [Test]
    public async Task WithOnlyAFile_No_AddsNothing()
    {
        _console.Input.PushTextWithEnter("n");

        var chosen = await EnsureAsync([NoSecretService, File_]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen, Is.False);
            Assert.That(_chosen, Is.Empty);
            Assert.That(_console.Output, Does.EndWith("Nothing was added.\n"));
        }
    }

    // It's locked while signed out, which the engine runs through then
    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task SecretService_WithLingering_SaysBackupsWait(bool lingering, bool said)
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        await EnsureAsync([SecretService, File_], lingering: lingering);

        Assert.That(_console.Output.Contains(SystemdService.LockedWhileSignedOut + ".\n", StringComparison.Ordinal), Is.EqualTo(said));
    }

    [Test]
    public async Task AFile_WithLingering_SaysNothingMore()
    {
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);

        await EnsureAsync([SecretService, File_], lingering: true);

        Assert.That(_console.Output, Does.Not.Contain(SystemdService.LockedWhileSignedOut));
    }

    // Each check in turn, the first before asking and any more once one's chosen
    private async Task<bool> EnsureAsync(
        SecretStoreCheck[] first, SecretStoreCheck[]? then = null, string? refuse = null, bool lingering = false, SecretsStatus? secrets = null)
    {
        _checks = new Queue<SecretStoreCheck[]>(then is null ? [first] : [first, then]);
        return await StoreChoice.EnsureAsync(
            secrets ?? NoneChosen,
            _ =>
            {
                _checked++;
                return Task.FromResult(new CheckSecretStoresResult(_checks.Count > 1 ? _checks.Dequeue() : _checks.Peek()));
            },
            (store, _) =>
            {
                _chosen.Add(store);
                return store == refuse
                    ? throw new EngineException("Secret Service couldn't list the saved secrets: it didn't answer within 10 seconds")
                    : Task.FromResult(new MigrateSecretsResult(0, [], File));
            },
            lingering,
            new Prompts(_console, plain: false),
            CancellationToken.None);
    }
}
