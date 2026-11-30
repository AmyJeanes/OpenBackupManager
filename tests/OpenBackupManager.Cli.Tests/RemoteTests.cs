using System.Globalization;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;
using Spectre.Console.Testing;

namespace OpenBackupManager.Cli.Tests;

public class RemoteTests
{
    private string _home = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Path.Combine(Path.GetTempPath(), "obm-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_home);
        // With no rclone config, so it needs setting up
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n\n[[remotes]]\nid = \"onedrive\"\nname = \"onedrive\"\nroot = \"\"\n");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    // Through the local backend because it needs no account. Its id is made from its type, and its name from rclone's
    [Test]
    public async Task Add_SetsItUp_AnsweringEachQuestion()
    {
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n");
        var target = Path.Combine(_home, "files");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        using var console = new TestConsole().Interactive().Width(200);
        // What type of remote is it? A folder, the second of the Optimised ones
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        // Name: the default, rclone's Local Disk
        console.Input.PushKey(ConsoleKey.Enter);
        if (OperatingSystem.IsWindows())
        {
            // Windows only, rclone's "Disable UNC (long path names) conversion": the default No
            console.Input.PushKey(ConsoleKey.Enter);
        }

        // Folder, or empty for the whole remote
        console.Input.PushTextWithEnter(target);
        // Use this folder? The default yes
        console.Input.PushKey(ConsoleKey.Enter);
        var error = new StringWriter();

        var exitCode = await Remote.AddAsync(AppPaths.InHome(_home), null, advanced: false, new Prompts(console, plain: false), error, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Does.Contain("Name (Local Disk):"));
            Assert.That(console.Output, Does.Contain($"Checking the folder \"{target}\"..."));
            Assert.That(console.Output, Does.Contain("doesn't exist yet, so it'll be created"));
            Assert.That(console.Output, Does.Contain("Setting up the remote..."));
            Assert.That(console.Output, Does.EndWith("Added and started remote \"Local Disk\".\n"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Does.Contain("[[remotes]]\nid = \"local\"\nname = \"Local Disk\"\n"));
            Assert.That(() => Tool.Run("obm", "status", "--home", _home).Output, Does.Contain("Local Disk (local): running").After(15_000, 500));
        }
    }

    // Which obm asked, so the engine's setup is cancelled, and another's started once it's chosen again
    [Test]
    public async Task Add_BackFromItsFirstQuestion_AsksWhatTypeItIsAgain()
    {
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n");
        var target = Path.Combine(_home, "files");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        // Name: back
        console.Input.PushKey(ConsoleKey.Escape);
        // What type of remote is it? Started on a folder
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Enter);
        if (OperatingSystem.IsWindows())
        {
            // Windows only, rclone's "Disable UNC (long path names) conversion": the default No
            console.Input.PushKey(ConsoleKey.Enter);
        }

        console.Input.PushTextWithEnter(target);
        console.Input.PushKey(ConsoleKey.Enter);
        var error = new StringWriter();

        var exitCode = await Remote.AddAsync(AppPaths.InHome(_home), null, advanced: false, new Prompts(console, plain: false), error, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            // TestConsole keeps each of the picker's redraws, so it's on the line after them
            Assert.That(console.Output, Does.Contain("Name (Local Disk): Back\n").And.Contain(
                "What type of remote is it? (A folder on this computer or a NAS): A folder on this computer or a NAS\n"));
            // The first, cancelled, didn't keep its id
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Does.Contain("[[remotes]]\nid = \"local\"\n"));
        }
    }

    // Through local, as far as its first advanced option, copy_links, where it runs out of answers, because local has
    // many and they change with rclone
    [Test]
    public void Add_WithAdvanced_AsksTheAdvancedOptionsToo()
    {
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        // Name: the default
        console.Input.PushKey(ConsoleKey.Enter);
        // rclone's "Disable UNC (long path names) conversion", advanced except on Windows, so asked on all: No
        console.Input.PushKey(ConsoleKey.Enter);

        Assert.That(
            async () => await Remote.AddAsync(AppPaths.InHome(_home), null, advanced: true, new Prompts(console, plain: false), new StringWriter(), CancellationToken.None),
            Throws.InvalidOperationException);
        Assert.That(console.Output, Does.Contain("Follow symlinks and copy the pointed to item."));
    }

    // Once the engine's waited for it to start. Yellow when it couldn't, but in words too
    [TestCase(RemoteState.Running, null, null, "Added and started remote \"NAS\".", false)]
    [TestCase(RemoteState.Starting, null, null, "Added remote \"NAS\", but it's still starting. obm status shows when it's running.", false)]
    [TestCase(RemoteState.Retrying, RemoteReason.Exited, "1", "Added remote \"NAS\", but it couldn't start because rclone stopped with exit code 1. It'll try again in 4s.", true)]
    [TestCase(RemoteState.Retrying, RemoteReason.CouldntStart, "Access is denied", "Added remote \"NAS\", but it couldn't start because of an error: Access is denied. It'll try again in 4s.", true)]
    [TestCase(RemoteState.WaitingForSecrets, RemoteReason.SecretStoreLocked, "secret-service", "Added remote \"NAS\", but it couldn't start because Secret Service is locked. It'll carry on once it's unlocked.", true)]
    [TestCase(RemoteState.NeedsSetup, RemoteReason.NoConfig, null, "Added remote \"NAS\", but it couldn't start because it has no rclone config. Set it up again with obm remote add --id nas.", true)]
    [TestCase(RemoteState.NeedsSetup, RemoteReason.NoPassword, null, "Added remote \"NAS\", but it couldn't start because the password for its rclone config isn't in the secret store. Set it up again with obm remote add --id nas.", true)]
    [TestCase(RemoteState.Stopped, RemoteReason.Bug, "Something went wrong", "Added remote \"NAS\", but it couldn't start because a bug stopped it: Something went wrong. The engine's log has more.", true)]
    public void TheEnd_SaysWhetherItStarted(RemoteState state, RemoteReason? reason, string? value, string said, bool isWarning)
    {
        var now = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
        var remote = new RemoteStatus("nas", "NAS", state, reason, value, now.AddSeconds(3.2));

        Assert.That(Remote.Added(remote, now, CultureInfo.InvariantCulture), Is.EqualTo((said, isWarning)));
    }

    // Once the engine's waited for it to start, the same as adding one
    [TestCase(RemoteState.Running, true, null, null, "Remote \"NAS\" is already running.", false)]
    [TestCase(RemoteState.Running, false, null, null, "Started remote \"NAS\".", false)]
    [TestCase(RemoteState.Starting, false, null, null, "Remote \"NAS\" is still starting. obm status shows when it's running.", false)]
    [TestCase(RemoteState.Retrying, false, RemoteReason.CouldntStart, "Access is denied", "Remote \"NAS\" couldn't start because of an error: Access is denied. It'll try again in 4s.", true)]
    [TestCase(RemoteState.WaitingForSecrets, false, RemoteReason.SecretStoreLocked, "secret-service", "Remote \"NAS\" couldn't start because Secret Service is locked. It'll carry on once it's unlocked.", true)]
    [TestCase(RemoteState.NeedsSetup, false, RemoteReason.NoPassword, null, "Remote \"NAS\" couldn't start because the password for its rclone config isn't in the secret store. Set it up again with obm remote add --id nas.", true)]
    public void Retrying_SaysWhetherItStarted(RemoteState state, bool wasRunning, RemoteReason? reason, string? value, string said, bool isWarning)
    {
        var now = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
        var result = new RetryRemoteResult(new RemoteStatus("nas", "NAS", state, reason, value, now.AddSeconds(3.2)), wasRunning);

        Assert.That(Remote.Retried(result, now, CultureInfo.InvariantCulture), Is.EqualTo((said, isWarning)));
    }

    // Such as S3's regions, where others are taken too, each named by its help
    [Test]
    public async Task Suggestions_AreChosenByName_OrAnotherAnswerGiven()
    {
        var regions = new SetupQuestion(
            "region",
            "Region to connect to.",
            "us-east-1",
            [new("us-east-1", "US East (N. Virginia)"), new("eu-west-2", "EU (London)")],
            Required: false,
            IsPassword: false,
            Exclusive: false,
            "string");
        using var console = new TestConsole().Interactive().Width(200);
        // First time: from the default, down to the second region
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        // Second time: down past both regions to Something else, then typing one
        console.Input.PushKey(Down);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter("ap-south-2");
        var prompts = new Prompts(console, plain: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Remote.AnswerAsync(regions, prompts, CancellationToken.None), Is.EqualTo("eu-west-2"));
            Assert.That(await Remote.AnswerAsync(regions, prompts, CancellationToken.None), Is.EqualTo("ap-south-2"));
            Assert.That(console.Output, Does.Contain("Something else"));
            Assert.That(console.Output, Does.Not.Contain("eu-west-2"));
        }
    }

    // rclone's help is the question, then what helps answer it, and each choice is named by its own help
    [Test]
    public async Task AQuestion_IsItsHelpsFirstLine_WithTheRestAsAHint()
    {
        // S3's, as rclone gives it
        var location = new SetupQuestion(
            "location_constraint",
            "Location constraint - must be set to match the Region.\n\nLeave blank if not sure. Used when creating buckets only.",
            "",
            [new("", "Empty for US Region, Northern Virginia, or Pacific Northwest"), new("eu-west-2", "EU (London) Region")],
            Required: false,
            IsPassword: false,
            Exclusive: false,
            "string");
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("2");

        var answer = await Remote.AnswerAsync(location, new Prompts(console, plain: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo("eu-west-2"));
            Assert.That(console.Output, Does.StartWith(
                // The question
                "Location constraint - must be set to match the Region.\n"
                // The hint, without the blank line before it
                + "Leave blank if not sure. Used when creating buckets only.\n"
                // The choices
                + "  1. Empty for US Region, Northern Virginia, or Pacific Northwest\n"
                + "  2. EU (London) Region\n"
                + "  3. Something else\n"));
        }
    }

    // rclone wraps its words, so a question can run over more than one line
    [Test]
    public async Task AQuestionOverMoreThanOneLine_IsJoined()
    {
        // As rclone asks for what rclone authorize printed
        var paste = new SetupQuestion(
            "config_token",
            "For this to work, you will need rclone available on a machine that has\na web browser available.\n\nThen paste the result.\n",
            "",
            [],
            Required: false,
            IsPassword: false,
            Exclusive: false,
            "string");
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("{}");

        await Remote.AnswerAsync(paste, new Prompts(console, plain: true), CancellationToken.None);

        Assert.That(console.Output, Does.StartWith(
            "Then paste the result.\nFor this to work, you will need rclone available on a machine that has a web browser available (empty): "));
    }

    // The same for one that's typed, with the rest before it
    [Test]
    public async Task ATypedQuestion_IsItsHelpsFirstLine_WithTheRestAsAHint()
    {
        // OneDrive's, as rclone gives it
        var secret = new SetupQuestion("client_secret", "OAuth Client Secret.\n\nLeave blank normally.", "", [], Required: false, IsPassword: false, Exclusive: false, "string");
        using var console = new TestConsole().Width(200);
        console.Input.PushKey(ConsoleKey.Enter);

        var answer = await Remote.AnswerAsync(secret, new Prompts(console, plain: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.Empty);
            Assert.That(console.Output, Is.EqualTo("Leave blank normally.\nOAuth Client Secret (empty): \n"));
        }
    }

    // Likely a typo, so it warns. No (the engine's default for it) goes back to give the folder meant
    [Test]
    public async Task TheCheck_OfAFolderNearlyNamedAsOneThatsThere_Warns()
    {
        var check = new SetupQuestion(
            SetupQuestion.RootConfirm,
            "",
            "no",
            [new("yes", ""), new("no", "")],
            Required: true,
            IsPassword: false,
            Exclusive: true,
            "string",
            Folder: new RootFolder("Work/Bakups/", RootFolderState.Missing, 0, 0, NearMiss: "Work/Backups/"));
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("");

        var answer = await Remote.AnswerAsync(check, new Prompts(console, plain: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo("no"));
            Assert.That(console.Output, Does.StartWith(
                "The folder \"Work/Bakups\" doesn't exist yet, so it'll be created.\n"
                + "Warning: Did you mean the existing folder \"Work/Backups\"?\n"
                + "Create \"Work/Bakups\" anyway? [y/n] (n):"));
        }
    }

    // Nothing's said yet, because it may still fail, such as when access was refused in the browser
    [Test]
    public async Task TheBrowsersPartBeingOver_SaysNothing()
    {
        using var console = new TestConsole().Width(200);

        var answer = await Remote.AnswerAsync(Own(SetupQuestion.SignInDone), new Prompts(console, plain: true), CancellationToken.None);

        Assert.That((answer, console.Output), Is.EqualTo(("", "")));
    }

    // Once rclone's past the sign-in, whether straight away or after checking the account, and never before
    [TestCase(SetupQuestion.SignIn, "config_driveid", true)]
    [TestCase(SetupQuestion.SignIn, null, true)]
    [TestCase(SetupQuestion.SignIn, SetupQuestion.SignInDone, false)]
    [TestCase(SetupQuestion.SignInDone, SetupQuestion.Root, true)]
    [TestCase(SetupQuestion.Root, SetupQuestion.RootConfirm, false)]
    public void SignedIn_IsSaid_OnceItsKnown(string answered, string? next, bool said) =>
        Assert.That(Remote.SignedIn(Own(answered), new SetupStep(next is null ? null : Own(next))), Is.EqualTo(said));

    private static SetupQuestion Own(string name) => new(name, "", "", [], Required: false, IsPassword: false, Exclusive: false, "string");

    // At a typed question, a choice or yes or no, plain too. Said once, before the first that can
    [Test]
    public async Task Esc_GoesBack_WhereItCan([Values("typed", "choice", "confirm")] string kind, [Values] bool plain)
    {
        var question = kind switch
        {
            "typed" => new SetupQuestion("host", "Host", "", [], Required: true, IsPassword: false, Exclusive: false, "string", CanGoBack: true),
            "choice" => new SetupQuestion("region", "Region", "", [new("eu-west-2", "London")], Required: false, IsPassword: false, Exclusive: true, "string", CanGoBack: true),
            _ => Own(SetupQuestion.RootConfirm) with { Folder = new RootFolder("Backups/", RootFolderState.Missing, 0, 0), CanGoBack = true },
        };
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(ConsoleKey.Escape);
        console.Input.PushKey(ConsoleKey.Escape);
        var prompts = new Prompts(console, plain);

        var first = await Remote.AnswerAsync(question, prompts, CancellationToken.None);
        var second = await Remote.AnswerAsync(question, prompts, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.Null);
            Assert.That(second, Is.Null);
            Assert.That(console.Output.Split("Press Esc to go back to the question before.").Length, Is.EqualTo(2));
            Assert.That(console.Output, Does.Contain(": Back\n"));
        }
    }

    // In place of what was typed, so the line ends rather than running into the question before
    [Test]
    public async Task Esc_SaysBack_InPlaceOfWhatWasTyped()
    {
        var region = new SetupQuestion("region", "Region", "", [], Required: false, IsPassword: false, Exclusive: false, "string", Previous: "eu-west-2", CanGoBack: true);
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushText("x");
        console.Input.PushKey(ConsoleKey.Escape);

        var answer = await Remote.AnswerAsync(region, new Prompts(console, plain: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.Null);
            Assert.That(console.Output, Does.EndWith("Region (empty): eu-west-2x" + string.Concat(Enumerable.Repeat("\b \b", 10)) + "Back\n"));
        }
    }

    // As though they'd typed it, so Enter keeps it, and emptying it gives what Enter would have the first time
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAnswerFromBefore_IsTypedIn(bool plain)
    {
        var region = new SetupQuestion("region", "Region", "", [], Required: false, IsPassword: false, Exclusive: false, "string", Previous: "eu-west-2", CanGoBack: true);
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Backspace);
        console.Input.PushTextWithEnter("1");
        console.Input.PushKey(new ConsoleKeyInfo('\u0015', ConsoleKey.U, shift: false, alt: false, control: true));
        console.Input.PushKey(ConsoleKey.Enter);
        var prompts = new Prompts(console, plain);

        var kept = await Remote.AnswerAsync(region, prompts, CancellationToken.None);
        var changed = await Remote.AnswerAsync(region, prompts, CancellationToken.None);
        var cleared = await Remote.AnswerAsync(region, prompts, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(kept, Is.EqualTo("eu-west-2"));
            Assert.That(changed, Is.EqualTo("eu-west-1"));
            Assert.That(cleared, Is.Empty);
            Assert.That(console.Output, Does.Contain("Region (empty): eu-west-2"));
            Assert.That(
                console.Output.Contains("Your answer from before is typed in. Backspace or Ctrl+U to change it.", StringComparison.Ordinal),
                Is.EqualTo(plain));
        }
    }

    // Which Enter gives anyway, and can be long enough to wrap, where Backspace can't reach
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAnswerFromBeforeThatsTheDefault_IsntTypedIn(bool plain)
    {
        var chunks = new SetupQuestion("chunk_size", "Chunk size", "10Mi", [], Required: false, IsPassword: false, Exclusive: false, "string", Previous: "10Mi");
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(ConsoleKey.Enter);

        var answer = await Remote.AnswerAsync(chunks, new Prompts(console, plain), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo("10Mi"));
            Assert.That(console.Output, Is.EqualTo("Chunk size (10Mi): 10Mi\n"));
        }
    }

    // Including one that isn't among them, typed in after Something else
    [TestCase("eu-west-1", "eu-west-1")]
    [TestCase("ap-south-2", "ap-south-2")]
    public async Task AChoiceFromBefore_IsWhereItStarts(string previous, string answer)
    {
        var region = new SetupQuestion(
            "region", "Region", "eu-west-2", [new("eu-west-2", "London"), new("eu-west-1", "Ireland")], Required: false, IsPassword: false, Exclusive: false, "string", Previous: previous);
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Enter);

        Assert.That(await Remote.AnswerAsync(region, new Prompts(console, plain: false), CancellationToken.None), Is.EqualTo(answer));
    }

    // Why the answer before wasn't taken, in the words it came in. rclone's can't be cut down without reading them
    [Test]
    public async Task AQuestionAskedAgain_SaysWhyFirst()
    {
        var again = new SetupQuestion(
            SetupQuestion.Root,
            "",
            "",
            [],
            Required: false,
            IsPassword: false,
            Exclusive: false,
            "string",
            Error: "There's already an Open Backup Manager backup in [Work]/. Joining one isn't available yet");
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("Backups");

        await Remote.AnswerAsync(again, new Prompts(console, plain: true), CancellationToken.None);

        Assert.That(console.Output, Does.StartWith("Error: There's already an Open Backup Manager backup in [Work]/. Joining one isn't available yet\n"));
    }

    // Normal for an S3 key kept to one bucket, so it warns but keeps the default
    [Test]
    public async Task TheCheck_WhereTheFoldersAboveCouldntBeListed_Warns()
    {
        var check = new SetupQuestion(
            SetupQuestion.RootConfirm,
            "",
            "yes",
            [new("yes", ""), new("no", "")],
            Required: true,
            IsPassword: false,
            Exclusive: true,
            "string",
            Folder: new RootFolder("bucket/Work/", RootFolderState.Empty, 0, 0, AboveUnlisted: true));
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("");

        var answer = await Remote.AnswerAsync(check, new Prompts(console, plain: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo("yes"));
            Assert.That(console.Output, Does.StartWith(
                "The folder \"bucket/Work\" is empty.\n"
                + "Warning: Couldn't check whether any folder above \"bucket/Work\" has another remote's \".obm\" folder. If one does, "
                + "choose a different folder.\nUse this folder? [y/n] (y):"));
        }
    }

    // Naming what it adds, so it doesn't sound as if it could change what's there
    [TestCase("Work/", "The folder \"Work\"", "Use this folder?")]
    [TestCase("", "The whole remote", "Use the whole remote?")]
    public async Task TheCheck_OfAFolderWithFiles_SaysWhatItAdds(string root, string named, string asked)
    {
        var check = new SetupQuestion(
            SetupQuestion.RootConfirm,
            "",
            "no",
            [new("yes", ""), new("no", "")],
            Required: true,
            IsPassword: false,
            Exclusive: true,
            "string",
            Folder: new RootFolder(root, RootFolderState.HasFiles, 3, 12));
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("");

        await Remote.AnswerAsync(check, new Prompts(console, plain: true), CancellationToken.None);

        Assert.That(console.Output, Does.StartWith(
            $"{named} isn't empty. Open Backup Manager will create its \".obm\" and \".obm-history\" folders next to your "
            + $"existing files.\n{asked} [y/n] (n):"));
    }

    private static readonly BackendInfo[] Types =
    [
        new("onedrive", "OneDrive", Optimised: true, 1, new Uri("https://rclone.org/onedrive/")),
        new("drive", "Google Drive", Optimised: false, 1, new Uri("https://rclone.org/drive/")),
        new("internxt", "Internxt Drive", Optimised: false, 2, new Uri("https://rclone.org/internxt/"), CanSync: false, CanVersion: false),
    ];

    // Down from OneDrive passes over the Supported heading. Optimised ones say so, and the rest only their warnings
    [Test]
    public async Task EveryType_IsInOneList_UnderItsHeading()
    {
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);

        var chosen = await Remote.ChooseTypeAsync(Types, null, new Prompts(console, plain: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen.Type, Is.EqualTo("drive"));
            Assert.That(console.Output, Does.Contain("Optimised for Open Backup Manager").And.Contain("Supported"));
            Assert.That(console.Output, Does.Contain("OneDrive        quick setup"));
            Assert.That(console.Output, Does.Contain("Internxt Drive  limited features"));
        }
    }

    // Every type, not only those under the heading on screen
    [Test]
    public async Task Searching_FindsAnyType()
    {
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushText("intern");
        console.Input.PushKey(ConsoleKey.Enter);

        var chosen = await Remote.ChooseTypeAsync(Types, null, new Prompts(console, plain: false), CancellationToken.None);

        Assert.That(chosen.Type, Is.EqualTo("internxt"));
    }

    [Test]
    public async Task ChoosingPlainly_ListsEachHeading_NumberingOnThroughThem()
    {
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("3");

        var chosen = await Remote.ChooseTypeAsync(Types, null, new Prompts(console, plain: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen.Type, Is.EqualTo("internxt"));
            Assert.That(console.Output, Does.StartWith(
                "What type of remote is it?\n"
                + "All remotes are powered by rclone, with some optimised for a smoother experience out of the box.\n"
                + "Optimised for Open Backup Manager:\n"
                + "  1. OneDrive (quick setup)\n"
                + "Supported:\n"
                + "  2. Google Drive\n"
                + "  3. Internxt Drive (limited features)\n"));
        }
    }

    // As after going back to it, such as with No to being sure
    [TestCase(0)]
    [TestCase(2)]
    public async Task ChoosingAgain_StartsOnTheTypeChosenBefore(int before)
    {
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(ConsoleKey.Enter);

        var chosen = await Remote.ChooseTypeAsync(Types, Types[before], new Prompts(console, plain: false), CancellationToken.None);

        Assert.That(chosen, Is.EqualTo(Types[before]));
    }

    // What's the same for every type, then each warning apart
    [Test]
    public void AChosenType_IsDescribed_ThenWarnedAbout()
    {
        using var console = new TestConsole().Width(200);
        var sia = new BackendInfo("sia", "Sia", Optimised: false, 4, new Uri("https://rclone.org/sia/"), CanSync: false, CanVersion: false);

        Remote.Describe(sia, new Prompts(console, plain: true));

        Assert.That(console.Output, Is.EqualTo(
            "\n"
            + "Remote type:    Sia\n"
            + "App support:    Supported\n"
            + "Rclone support: Tier 4, Experimental (https://rclone.org/sia/)\n"
            + "\nWarning: This remote cannot two-way sync, only one-way backup and mirror\n"
            + "\nWarning: File versioning isn't recommended on this remote\n"
            + "\nWarning: This remote is experimental in rclone\n"
            + "\n"));
    }

    [Test]
    public void AnOptimisedType_IsDescribedInItsPresetsWords_WithNoWarnings()
    {
        using var console = new TestConsole().Width(200);

        Remote.Describe(Types[0] with { Description = "Your own OneDrive" }, new Prompts(console, plain: true));

        Assert.That(console.Output, Does.Contain("Description:    Your own OneDrive\nApp support:    Optimised\n").And.Not.Contain("Warning"));
    }

    // Yes for one that only does less, no for an experimental one, and Esc goes back
    [TestCase(2, false, true)]
    [TestCase(4, false, false)]
    [TestCase(2, true, false)]
    public async Task SettingUpOneWithWarnings_AsksToBeSure(int tier, bool esc, bool sure)
    {
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(esc ? ConsoleKey.Escape : ConsoleKey.Enter);
        var internxt = Types[2] with { Tier = tier };

        var answer = await Remote.SureAsync(internxt, new Prompts(console, plain: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo(sure));
            Assert.That(console.Output, Does.Contain($"Set up Internxt Drive anyway? [y/n] ({(tier < 4 ? "y" : "n")})"));
        }
    }

    // As a terminal gives it. TestConsole's own gives it the character (, which searching takes as typed
    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, shift: false, alt: false, control: false);

    [Test]
    public async Task Add_WithoutATerminal_SaysSo()
    {
        using var console = new TestConsole();
        var error = new StringWriter();

        var exitCode = await Remote.AddAsync(AppPaths.InHome(_home), null, advanced: false, new Prompts(console, plain: false), error, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(error.ToString(), Does.Contain("obm: obm remote add has to be run in an interactive terminal"));
        }
    }

    [Test]
    public void Status_ShowsARemoteThatNeedsSettingUp()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", "status", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Does.Contain(string.Join(
                Environment.NewLine,
                "  Remotes:",
                "    onedrive (onedrive): needs setting up because it has no rclone config",
                "  Try one again now with obm remote retry <id>",
                "  Set one up again with obm remote add --id <id>")));
        }
    }

    // Still with no config, so it says why it couldn't start, and fails
    [Test]
    public void Retry_TriesItAgain_AndSaysHowItWent()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", "remote", "retry", "onedrive", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), output);
            Assert.That(output, Does.Contain("Remote \"onedrive\" couldn't start because it has no rclone config. Set it up again with obm remote add --id onedrive."));
            Assert.That(() => Times(daemon, "needs setting up"), Is.EqualTo(2).After(15_000, 100));
        }
    }

    private static int Times(Tool tool, string text) => tool.Output.Split(text).Length - 1;

    [Test]
    public void Retry_ARemoteThatIsntThere_SaysSo()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");

        var (exitCode, output) = Tool.Run("obm", "remote", "retry", "nas", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("obm: There's no remote called nas"));
        }
    }

    [Test]
    public void Retry_WithNoEngine_SaysSo()
    {
        var (exitCode, output) = Tool.Run("obm", "remote", "retry", "onedrive", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("the engine isn't running. It tries every remote as it starts"));
        }
    }
}
