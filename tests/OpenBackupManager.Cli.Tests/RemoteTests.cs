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

    // Through the local backend because it needs no account. Its id comes from its type, and its name from its preset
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
        // Name: the default, its preset's. Its preset answers the rest of rclone's
        console.Input.PushKey(ConsoleKey.Enter);
        // Where should backups go? Down to Type a path, then the folder
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter(target);
        // Use this folder? The default yes
        console.Input.PushKey(ConsoleKey.Enter);
        var error = new StringWriter();

        var exitCode = await AddAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Does.Contain("Name (Local or network folder):"));
            Assert.That(console.Output, Does.Contain($"Checking the folder \"{target}\"..."));
            Assert.That(console.Output, Does.Contain("Contents: Empty (new folder)"));
            Assert.That(console.Output, Does.Contain("Setting up the remote..."));
            Assert.That(console.Output, Does.EndWith("Added and started remote \"Local or network folder\"\n"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Does.Contain("[[remotes]]\nid = \"local\"\nname = \"Local or network folder\"\n"));
            Assert.That(() => Tool.Run("obm", "status", "--home", _home).Output, Does.Contain("Local or network folder (local): running").After(15_000, 500));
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
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter(target);
        console.Input.PushKey(ConsoleKey.Enter);
        var error = new StringWriter();

        var exitCode = await AddAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            // TestConsole keeps each of the picker's redraws, so it's on the line after them
            Assert.That(console.Output, Does.Contain("Name (Local or network folder): Back\n").And.Contain(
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
        // Turn off long path support? Its preset answers it, so it's asked only as advanced: No
        console.Input.PushKey(ConsoleKey.Enter);

        Assert.That(
            async () => await AddAsync(new Prompts(console, plain: false), new StringWriter(), advanced: true),
            Throws.InvalidOperationException);
        Assert.That(console.Output, Does.Contain("Turn off long path support on Windows?").And.Contain("Follow symlinks and copy the pointed to item."));
    }

    // Once the engine's waited for it to start. Yellow when it couldn't, but in words too
    [TestCase(RemoteState.Running, null, null, "Added and started remote \"NAS\"", false)]
    [TestCase(RemoteState.Starting, null, null, "Added remote \"NAS\", but it's still starting. `obm remote list` shows when it's running", false)]
    [TestCase(RemoteState.Retrying, RemoteReason.Exited, "1", "Added remote \"NAS\", but it couldn't start because rclone stopped with exit code 1. It'll try again in 4s", true)]
    [TestCase(RemoteState.Retrying, RemoteReason.CouldntStart, "Access is denied", "Added remote \"NAS\", but it couldn't start because of an error: Access is denied. It'll try again in 4s", true)]
    [TestCase(RemoteState.WaitingForSecrets, RemoteReason.SecretStoreLocked, "secret-service", "Added remote \"NAS\", but it couldn't start because Secret Service is locked. It'll carry on once it's unlocked", true)]
    [TestCase(RemoteState.NeedsSetup, RemoteReason.NoConfig, null, "Added remote \"NAS\", but it couldn't start because it has no rclone config. Set it up again with `obm remote add --id nas`", true)]
    [TestCase(RemoteState.NeedsSetup, RemoteReason.NoPassword, null, "Added remote \"NAS\", but it couldn't start because the password for its rclone config isn't in the secret store. Set it up again with `obm remote add --id nas`", true)]
    [TestCase(RemoteState.Stopped, RemoteReason.Bug, "Something went wrong", "Added remote \"NAS\", but it couldn't start because a bug stopped it: Something went wrong. The engine's log has more", true)]
    public void TheEnd_SaysWhetherItStarted(RemoteState state, RemoteReason? reason, string? value, string said, bool isWarning)
    {
        var now = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
        var remote = new RemoteStatus("nas", "NAS", state, reason, value, now.AddSeconds(3.2));

        Assert.That(Remote.Added(remote, now, CultureInfo.InvariantCulture), Is.EqualTo((said, isWarning)));
    }

    // Once the engine's waited for it to start, the same as adding one
    [TestCase(RemoteState.Running, true, null, null, "Remote \"NAS\" is already running", false)]
    [TestCase(RemoteState.Running, false, null, null, "Started remote \"NAS\"", false)]
    [TestCase(RemoteState.Starting, false, null, null, "Remote \"NAS\" is still starting. `obm remote list` shows when it's running", false)]
    [TestCase(RemoteState.Retrying, false, RemoteReason.CouldntStart, "Access is denied", "Remote \"NAS\" couldn't start because of an error: Access is denied. It'll try again in 4s", true)]
    [TestCase(RemoteState.WaitingForSecrets, false, RemoteReason.SecretStoreLocked, "secret-service", "Remote \"NAS\" couldn't start because Secret Service is locked. It'll carry on once it's unlocked", true)]
    [TestCase(RemoteState.NeedsSetup, false, RemoteReason.NoPassword, null, "Remote \"NAS\" couldn't start because the password for its rclone config isn't in the secret store. Set it up again with `obm remote add --id nas`", true)]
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

    // Where a browser can't be opened here, signing in on another device is what's wanted
    [Test]
    public async Task TheBrowserQuestion_StartsOnAnotherDevice_OverSSH([Values] bool ssh)
    {
        var browser = new SetupQuestion(
            "config_is_local",
            "Sign in with a web browser on this computer?",
            "true",
            [new("true", "Yes, open the browser here"), new("false", "No, sign in on another device")],
            Required: false,
            IsPassword: false,
            Exclusive: true,
            "bool");
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(ConsoleKey.Enter);

        var answer = await Remote.AnswerAsync(
            browser,
            new Prompts(console, plain: false),
            CancellationToken.None,
            environment: name => name switch
            {
                "SSH_CONNECTION" => ssh ? "192.0.2.1 50000 192.0.2.2 22" : null,
                // Or Linux would count it as having no screen
                "DISPLAY" => ":0",
                _ => null,
            });

        Assert.That(answer, Is.EqualTo(ssh ? "false" : "true"));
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
                "\nFolder:   Work/Bakups\n"
                + "Contents: Empty (new folder)\n"
                + "\nWarning: Did you mean the existing folder \"Work/Backups\"?\n"
                + "\nCreate \"Work/Bakups\" anyway? [y/n] (n):"));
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

    // As the question before is asked again, saying why, such as when it was refused in the browser
    [TestCase(SetupQuestion.SignIn)]
    [TestCase(SetupQuestion.SignInDone)]
    public void SignedIn_IsntSaid_WhenItDidnt(string answered) =>
        Assert.That(
            Remote.SignedIn(Own(answered), new SetupStep(Own("config_is_local") with { Error = "Couldn't sign in: access_denied" })),
            Is.False);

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
            Assert.That(console.Output.Split("Press Esc to go back to the question before").Length, Is.EqualTo(2));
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
                console.Output.Contains("Your answer from before is typed in. Backspace or Ctrl+U to change it", StringComparison.Ordinal),
                Is.EqualTo(plain));
        }
    }

    // Which Enter gives anyway, and can be long enough to wrap, where Backspace can't reach. Backspace first would take
    // a character off one typed in
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAnswerFromBeforeThatsTheDefault_IsntTypedIn(bool plain)
    {
        var chunks = new SetupQuestion("chunk_size", "Chunk size", "10Mi", [], Required: false, IsPassword: false, Exclusive: false, "string", Previous: "10Mi");
        using var console = new TestConsole().Interactive().Width(200);
        console.Input.PushKey(ConsoleKey.Backspace);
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
            Error: "\"[Work]\" is an existing Open Backup Manager backup");
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("Backups");

        await Remote.AnswerAsync(again, new Prompts(console, plain: true), CancellationToken.None);

        Assert.That(console.Output, Does.StartWith("Error: \"[Work]\" is an existing Open Backup Manager backup\n"));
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
                "\nFolder:   bucket/Work\n"
                + "Contents: Empty\n"
                + "\nWarning: Couldn't check whether any folder above \"bucket/Work\" has another remote's `.obm` folder. If one does, "
                + "choose a different folder\n\nUse this folder anyway? [y/n] (y):"));
        }
    }

    // Saying its files are left alone, so it doesn't sound as if they could be changed
    [TestCase("Work/", "Work", "Use this folder anyway?")]
    [TestCase("", "The whole remote", "Use the whole remote anyway?")]
    public async Task TheCheck_OfAFolderWithFiles_WarnsTheyreLeftAlone(string root, string named, string asked)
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
            $"\nFolder:   {named}\n"
            + "Contents: 12 files, 3 folders\n"
            + "\nWarning: This folder isn't empty. Your files are left alone, with Open Backup Manager's own folders added beside them\n"
            + $"\n{asked} [y/n] (n):"));
    }

    // A OneDrive, as the engine lists it. Music can't be opened
    private static Func<string, CancellationToken, Task<ListFoldersResult>> Listing(FolderLevel top = FolderLevel.Folder) => (path, _) => path switch
    {
        "" when top == FolderLevel.Drives => Task.FromResult(new ListFoldersResult(
            "", ["C:\\", "D:\\"], Separator: "\\", Level: FolderLevel.Drives, IgnoresCase: true, Labels: new Dictionary<string, string> { ["C:\\"] = "Windows" })),
        "C:\\" => Task.FromResult(new ListFoldersResult("C:\\", ["Users"], 2, "\\", IgnoresCase: true)),
        "" => Task.FromResult(new ListFoldersResult("", ["Documents", "Music"], 3, Level: top, IgnoresCase: true)),
        "Documents/" => Task.FromResult(new ListFoldersResult("Documents/", [".obm-history", "Work", "Old PC"], 12, IgnoresCase: true)),
        // A backup, as its .obm says
        "Documents/Old PC/" => Task.FromResult(new ListFoldersResult("Documents/Old PC/", [".obm", "Photos"], 1, IgnoresCase: true)),
        "Documents/Old PC/Photos/" => Task.FromResult(new ListFoldersResult("Documents/Old PC/Photos/", [], 20, IgnoresCase: true)),
        "Documents/Work/" => Task.FromResult(new ListFoldersResult("Documents/Work/", [], IgnoresCase: true)),
        _ => Task.FromException<ListFoldersResult>(new EngineException($"Couldn't open \"{path.TrimEnd('/')}\": permission denied")),
    };

    private static RootPicker Picker(FolderLevel top = FolderLevel.Folder) => new(Listing(top)) { Name = "Personal" };

    private static readonly SetupQuestion Root = Own(SetupQuestion.Root) with { CanGoBack = true };

    private static TestConsole Browsing()
    {
        var console = new TestConsole().Interactive().Width(200);
        console.Profile.Capabilities.Unicode = true;
        // Browse the remote's folders
        console.Input.PushKey(ConsoleKey.Enter);
        return console;
    }

    // Starting on the first folder, with what's in the one it's in beside Use, and the remote's own name for its top
    [Test]
    public async Task Browsing_OpensAFolderAtATime_AndUsesOne()
    {
        using var console = Browsing();
        // Into Documents, then up past New folder to Use
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(Up);
        console.Input.PushKey(Up);
        console.Input.PushKey(ConsoleKey.Enter);

        var answer = await Picker().AskAsync(Root, new Prompts(console, plain: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo("Documents/"));
            // Spectre pads the title to the picker's width
            Assert.That(console.Output, Does.Contain("Choose a folder: Personal › Documents").And.Contain("\nEnter to open a folder, ← or Esc to go back"));
            Assert.That(console.Output, Does.Contain("✓ Use the whole remote  3 files").And.Contain("✓ Use this folder  12 files"));
            Assert.That(console.Output, Does.Contain("> Documents/").And.Contain("Work/"));
            Assert.That(console.Output, Does.Not.Contain(".obm-history"));
            Assert.That(console.Output, Does.EndWith("Where should backups go? Documents\n"));
        }
    }

    // ← and Esc each go up, and from the top back to browse or type
    [Test]
    public async Task GoingBack_GoesUpAFolder_ThenToHowItsChosen()
    {
        using var console = Browsing();
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.LeftArrow);
        console.Input.PushKey(ConsoleKey.Escape);
        // Type a path
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter("Music");

        var answer = await Picker().AskAsync(Root, new Prompts(console, plain: false), CancellationToken.None);

        Assert.That(answer, Is.EqualTo("Music"));
    }

    // Such as to sign in to another account, so what's shown after is that account's
    [Test]
    public async Task GoingBackPastIt_ListsAfresh()
    {
        var listed = 0;
        var picker = new RootPicker(ListAsync) { Name = "Personal" };
        using var console = Browsing();
        // Up from the top to how, then back past the question
        console.Input.PushKey(ConsoleKey.Escape);
        console.Input.PushKey(ConsoleKey.Escape);
        // Browse again, and up past New folder to Use
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(Up);
        console.Input.PushKey(Up);
        console.Input.PushKey(ConsoleKey.Enter);
        var prompts = new Prompts(console, plain: false);

        var before = await picker.AskAsync(Root, prompts, CancellationToken.None);
        var answer = await picker.AskAsync(Root, prompts, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.Null);
            Assert.That(answer, Is.EqualTo(""));
            Assert.That(listed, Is.EqualTo(2));
            Assert.That(console.Output, Does.Contain("✓ Use the whole remote  7 files").And.Contain("> Photos/"));
        }

        // The first account, then the second
        Task<ListFoldersResult> ListAsync(string path, CancellationToken cancellationToken) => Task.FromResult(++listed == 1
            ? new ListFoldersResult(path, ["Documents", "Music"], 3, IgnoresCase: true)
            : new ListFoldersResult(path, ["Photos"], 7, IgnoresCase: true));
    }

    // Where Esc at how to choose goes back by throwing, as obm's own questions do, rather than as the picker's Back
    [Test]
    public async Task GoingBackPastIt_Plainly_ListsAfresh()
    {
        var listed = 0;
        var picker = new RootPicker(ListAsync) { Name = "Personal" };
        using var console = new TestConsole().Width(200);
        // Browse, up from the top to how, then back past the question
        console.Input.PushTextWithEnter("1");
        console.Input.PushKey(ConsoleKey.Escape);
        console.Input.PushKey(ConsoleKey.Escape);
        // Browse again, and use the whole remote
        console.Input.PushTextWithEnter("1");
        console.Input.PushTextWithEnter("1");
        var prompts = new Prompts(console, plain: true) { EscGoesBack = true };

        Assert.That(() => picker.AskAsync(Root, prompts, CancellationToken.None), Throws.InstanceOf<GoingBackException>());
        var answer = await picker.AskAsync(Root, prompts, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo(""));
            Assert.That(listed, Is.EqualTo(2));
            Assert.That(console.Output, Does.Contain("1. Use the whole remote (7 files)"));
        }

        Task<ListFoldersResult> ListAsync(string path, CancellationToken cancellationToken) => Task.FromResult(++listed == 1
            ? new ListFoldersResult(path, ["Documents", "Music"], 3, IgnoresCase: true)
            : new ListFoldersResult(path, ["Photos"], 7, IgnoresCase: true));
    }

    // Opened as if it were there, each part marked new, and made only once it's chosen. A part that's there is
    // opened as it is, in its own case, as the remote ignores case
    [TestCase("Backups/Laptop", "Backups/Laptop/", "Personal › Backups (new) › Laptop (new)")]
    [TestCase("documents/drafts/", "Documents/drafts/", "Personal › Documents › drafts (new)")]
    public async Task ANewFolder_IsOpened_AndChosenFromInside(string typed, string path, string crumbs)
    {
        using var console = Browsing();
        // Up from Documents to New folder
        console.Input.PushKey(Up);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter(typed);
        // Use this folder, as there are none in it
        console.Input.PushKey(ConsoleKey.Enter);

        var answer = await Picker().AskAsync(Root, new Prompts(console, plain: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo(path));
            Assert.That(console.Output, Does.Contain("Such as Backups, or Backups/Laptop for one inside another. It's made once it's chosen"));
            Assert.That(console.Output, Does.Contain($"Choose a folder: {crumbs}\n"));
            Assert.That(console.Output, Does.Contain("✓ Use this folder  no files or folders"));
        }
    }

    // Said, and it stays where it was, on that folder
    [Test]
    public async Task AFolderThatCantBeOpened_IsAnError()
    {
        using var console = Browsing();
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        // From Music up past Documents and New folder to Use
        console.Input.PushKey(Up);
        console.Input.PushKey(Up);
        console.Input.PushKey(Up);
        console.Input.PushKey(ConsoleKey.Enter);

        var answer = await Picker().AskAsync(Root, new Prompts(console, plain: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.Empty);
            // Set apart from the picker after it
            Assert.That(console.Output, Does.Contain("Error: Couldn't open \"Music\": permission denied\n\n"));
            Assert.That(console.Output, Does.EndWith("Where should backups go? The whole remote\n"));
        }
    }

    // Nothing in a backup can be used, so it's said, naming the backup further in, and there's only going on or back
    [Test]
    public async Task GoingIntoABackup_SaysSo_WithNothingToUse()
    {
        using var console = Browsing();
        // Into Documents, down from Work to Old PC, into it and on into Photos
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Enter);
        // Photos has no folders, so Back's all there is, and Esc goes on up to Documents, on Old PC
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Escape);
        console.Input.PushKey(Up);
        console.Input.PushKey(Up);
        console.Input.PushKey(Up);
        console.Input.PushKey(ConsoleKey.Enter);

        var answer = await Picker().AskAsync(Root, new Prompts(console, plain: false), CancellationToken.None);

        var inside = console.Output[console.Output.IndexOf("› Old PC (backup)", StringComparison.Ordinal)..];
        inside = inside[..inside.IndexOf("(Type to search)", StringComparison.Ordinal)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo("Documents/"));
            // After a blank line, which Spectre pads to the picker's width
            Assert.That(inside, Does.Match("go back *\\n *\\nError: This folder is an existing Open Backup Manager backup *\\n"));
            Assert.That(inside, Does.Not.Contain("Use this folder").And.Not.Contain("New folder"));
            Assert.That(console.Output, Does.Contain(
                "Choose a folder: Personal › Documents › Old PC (backup) › Photos").And.Contain(
                "Error: This folder is inside \"Documents/Old PC\", an existing Open Backup Manager backup").And.Contain(
                "> ← Back"));
        }
    }

    // Nothing can be kept at the top of local's drives, nor made there, and a bucket remote's top holds only buckets
    [Test]
    public async Task ATopThatHoldsNoFiles_HasNoUse([Values(FolderLevel.Drives, FolderLevel.Buckets)] FolderLevel top)
    {
        using var console = Browsing();
        console.Input.PushKey(ConsoleKey.Escape);
        console.Input.PushKey(ConsoleKey.Escape);

        var answer = await Picker(top).AskAsync(Root, new Prompts(console, plain: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.Null);
            Assert.That(console.Output, Does.Not.Contain("Use the whole remote"));
            if (top == FolderLevel.Drives)
            {
                Assert.That(console.Output, Does.Contain("> C:\\  Windows").And.Not.Contain("New"));
            }
            else
            {
                Assert.That(console.Output, Does.Contain("+ New bucket"));
            }
        }
    }

    // Where the console can't draw ✓, › or ←, such as an old Windows console
    [Test]
    public async Task WithoutSymbols_ItsSaidPlainly()
    {
        using var console = Browsing();
        console.Profile.Capabilities.Unicode = false;
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Escape);
        console.Input.PushKey(ConsoleKey.Escape);
        console.Input.PushKey(ConsoleKey.Escape);

        await Picker().AskAsync(Root, new Prompts(console, plain: false), CancellationToken.None);

        Assert.That(console.Output, Does.Contain("Choose a folder: Personal > Documents").And.Contain("Enter to open a folder, Left or Esc to go back")
            .And.Contain("* Use this folder").And.Not.Contain("✓"));
    }

    // Numbered, saying what the folders are, with a Back, as plain has no ← or Esc
    [Test]
    public async Task BrowsingPlainly_NumbersEverything()
    {
        using var console = new TestConsole().Width(200);
        console.Input.PushTextWithEnter("1");
        console.Input.PushTextWithEnter("3");
        console.Input.PushTextWithEnter("1");

        var answer = await Picker().AskAsync(Root, new Prompts(console, plain: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer, Is.EqualTo("Documents/"));
            Assert.That(console.Output, Does.Contain(
                "Choose a folder: Personal\n"
                + "  1. Use the whole remote (3 files)\n"
                + "  2. New folder\n"
                + "Folders:\n"
                + "  3. Documents\n"
                + "  4. Music\n"
                + "Number or name, or nothing for Documents:"));
            Assert.That(console.Output, Does.Contain(
                "  1. Use this folder (12 files)\n"
                + "  2. New folder\n"
                + "  3. Back\n"
                + "Folders in Documents:\n"
                + "  4. Work\n"));
        }
    }

    // As after no to its confirm, which takes back what was said, so it's where it was, on Use
    [Test]
    public async Task AskedAgain_ItsWhereItWas()
    {
        using var console = Browsing().EmitAnsiSequences();
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(Up);
        console.Input.PushKey(Up);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter("n");
        console.Input.PushKey(ConsoleKey.Enter);
        var picker = Picker();
        var prompts = new Prompts(console, plain: false);

        var first = await picker.AskAsync(Root, prompts, CancellationToken.None);
        var confirmed = await picker.ConfirmAsync(
            Own(SetupQuestion.RootConfirm) with { Default = "yes", Folder = new RootFolder("Documents/", RootFolderState.HasFiles, 1, 12) }, prompts, CancellationToken.None);
        var taken = console.Output;
        var again = await picker.AskAsync(Root with { Previous = first }, prompts, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((first, confirmed, again), Is.EqualTo(("Documents/", "no", "Documents/")));
            // The answer, a blank line, Folder and Contents, the warning after a blank, then the question after one
            Assert.That(taken, Does.EndWith("\u001b[8A\r\u001b[J"));
        }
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
                + "All remotes are powered by rclone, with some optimised for a smoother experience out of the box\n"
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

    private static readonly ConsoleKeyInfo Up = new('\0', ConsoleKey.UpArrow, shift: false, alt: false, control: false);

    // Only a new password lets it be set up, which leaves the others' connection details unreadable
    [Test]
    public async Task WithoutTheConfigPassword_Resetting_SetsItUp_AndSaysWhichToSetUpAgain()
    {
        var unreadable = EncryptedConfig("onedrive");
        var target = Path.Combine(_home, "files");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        // Reset your remotes' connection details? Yes
        console.Input.PushTextWithEnter("y");
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter(target);
        console.Input.PushKey(ConsoleKey.Enter);
        var error = new StringWriter();

        var exitCode = await AddAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Does.Contain(
                "Error: The password for your remotes' connection details isn't in the secret store, so onedrive (onedrive) can't connect\n\n"
                + "Warning: Resetting deletes their connection details, and each is set up again with `obm remote add --id <id>`, signing in again\n\n"
                + "Your backups stay on the remotes as they are. To keep the connection details, bring back the store the password was in instead: "
                + AppLinks.Guide("files/#lost-config-password") + "\n"));
            Assert.That(console.Output, Does.Contain("Reset your remotes' connection details?"));
            Assert.That(console.Output, Does.EndWith("Added and started remote \"Local or network folder\". Set up onedrive again with `obm remote add --id onedrive`\n"));
            Assert.That(File.Exists(unreadable), Is.False);
        }
    }

    // As bringing the store back keeps them. Esc goes back to the type, which is refused the same
    [Test]
    public async Task WithoutTheConfigPassword_NotResetting_AddsNothing([Values] bool back)
    {
        var unreadable = EncryptedConfig("onedrive");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        if (back)
        {
            console.Input.PushKey(ConsoleKey.Escape);
            // What type of remote is it? Started on a folder
            console.Input.PushKey(ConsoleKey.Enter);
        }

        // Reset your remotes' connection details? The default no
        console.Input.PushKey(ConsoleKey.Enter);
        var error = new StringWriter();

        var exitCode = await AddAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), error.ToString() + console.Output);
            Assert.That(error.ToString(), Is.Empty);
            Assert.That(console.Output.Split("so onedrive (onedrive) can't connect").Length - 1, Is.EqualTo(back ? 2 : 1));
            Assert.That(console.Output, Does.EndWith(
                "Nothing was added. Once the password's back, `obm remote retry` reconnects each remote, or restart the engine\n"));
            Assert.That(File.Exists(unreadable), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Does.Not.Contain("id = \"local\""));
        }
    }

    // As by a password that's no longer in the secret store
    private string EncryptedConfig(string id)
    {
        var folder = Path.Combine(AppPaths.InHome(_home).State, "rclone");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, id + ".conf");
        File.WriteAllText(file, "RCLONE_ENCRYPT_V0:\nunreadable\n");
        return file;
    }

    [Test]
    public void Add_WithoutATerminal_SaysSo()
    {
        var (exitCode, output) = Tool.Run("obm", "remote", "add", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("obm: `obm remote add` can only be run interactively"));
        }
    }

    [Test]
    public void List_ShowsEachRemote_ThenHowToFixThoseThatArentRunning()
    {
        var now = DateTimeOffset.UtcNow;
        RemoteInfo[] remotes =
        [
            new("photos", "Photos", "Backups/", new("photos", "Photos", RemoteState.Running), "dropbox"),
            new("nas", "Home NAS", "", new("nas", "Home NAS", RemoteState.NeedsSetup, RemoteReason.NoConfig)),
        ];

        Assert.That(Remote.Listed(remotes, new Dictionary<string, string> { ["dropbox"] = "Dropbox" }, now, CultureInfo.InvariantCulture), Is.EqualTo([
            "Photos (photos)",
            "  Type: Dropbox",
            "  Folder: Backups",
            "  State: running",
            "",
            "Home NAS (nas)",
            "  Type: (unknown until started)",
            "  Folder: the whole remote",
            "  State: needs setting up because it has no rclone config",
            "",
            "Try one again now with `obm remote retry`",
            "Set one up again with `obm remote add --id <id>`",
        ]));
    }

    // Such as crypt, which obm remote add doesn't offer
    [Test]
    public void List_ATypeObmDoesntName_IsRclones()
    {
        RemoteInfo[] remotes = [new("secret", "Secret", "Backups/", new("secret", "Secret", RemoteState.Running), "crypt")];

        Assert.That(
            Remote.Listed(remotes, new Dictionary<string, string>(), DateTimeOffset.UtcNow, CultureInfo.InvariantCulture),
            Is.EqualTo(["Secret (secret)", "  Type: crypt", "  Folder: Backups", "  State: running"]));
    }

    [Test]
    public void List_WithNoRemotes_SaysHowToAddOne() =>
        Assert.That(
            Remote.Listed([], new Dictionary<string, string>(), DateTimeOffset.UtcNow, CultureInfo.InvariantCulture),
            Is.EqualTo(["No remotes yet. Add one with `obm remote add`"]));

    [Test]
    public void List_FromTheEngine_ShowsARemoteThatNeedsSettingUp()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", "remote", "list", "--home", _home);
        var (jsonExitCode, json) = Tool.Run("obm", "remote", "list", "--json", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Does.StartWith(string.Join(
                Environment.NewLine,
                "onedrive (onedrive)",
                "  Type: (unknown until started)",
                "  Folder: the whole remote",
                "  State: needs setting up because it has no rclone config",
                "",
                "Try one again now with `obm remote retry`")));
            Assert.That(jsonExitCode, Is.Zero, json);
            Assert.That(json, Does.Contain("\"root\": \"\",").And.Contain("\"state\": \"needsSetup\""));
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
                "  Try one again now with `obm remote retry`",
                "  Set one up again with `obm remote add --id <id>`")));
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
            Assert.That(output, Does.Contain("Remote \"onedrive\" couldn't start because it has no rclone config. Set it up again with `obm remote add --id onedrive`"));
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
            Assert.That(output, Does.Contain("obm: the engine isn't running, so there's nothing to retry"));
        }
    }

    // Only those that aren't running or starting, because retrying one that is does nothing
    [Test]
    public async Task Retry_WithoutAnId_AsksWhichOfThoseNotRunning()
    {
        WithRunningRemote("nas");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");
        daemon.WaitFor("Started rclone for remote nas");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushKey(ConsoleKey.Enter);
        var error = new StringWriter();

        var exitCode = await RetryAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), error.ToString() + console.Output);
            Assert.That(error.ToString(), Is.Empty);
            Assert.That(console.Output, Does.Contain("Which remote should be retried? onedrive (onedrive)\n"));
            Assert.That(console.Output, Does.Not.Contain("nas (nas)"));
            Assert.That(console.Output, Does.EndWith("Remote \"onedrive\" couldn't start because it has no rclone config. Set it up again with `obm remote add --id onedrive`\n"));
        }
    }

    [Test]
    public async Task Retry_WithoutAnId_WhenEveryRemoteIsRunning_SaysSo()
    {
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n");
        WithRunningRemote("nas");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("Started rclone for remote nas");
        using var console = new TestConsole().Interactive();
        var error = new StringWriter();

        var exitCode = await RetryAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Is.EqualTo("Every remote is running or starting, so there's nothing to retry\n"));
        }
    }

    [Test]
    public async Task Retry_WithoutAnId_WithNoRemotes_SaysHowToAddOne()
    {
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        using var console = new TestConsole().Interactive();
        var error = new StringWriter();

        var exitCode = await RetryAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Is.EqualTo("No remotes yet. Add one with `obm remote add`\n"));
        }
    }

    [Test]
    public async Task Retry_EscInTheList_RetriesNothing([Values] bool plain)
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushKey(ConsoleKey.Escape);
        var error = new StringWriter();

        var exitCode = await RetryAsync(new Prompts(console, plain), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), error.ToString() + console.Output);
            Assert.That(console.Output, Does.EndWith("Nothing was retried\n"));
            Assert.That(Times(daemon, "needs setting up"), Is.EqualTo(1));
        }
    }

    [Test]
    public void Retry_WithoutAnIdOrATerminal_SaysTheIdsNeeded()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", "remote", "retry", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("obm: `<id>` is required when not running interactively"));
        }
    }

    [Test]
    public async Task Remove_AsksFirst_ThenRemovesIt()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushTextWithEnter("y");
        var error = new StringWriter();

        var exitCode = await RemoveAsync("onedrive", yes: false, new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(error.ToString(), Is.Empty);
            Assert.That(console.Output, Does.StartWith("The remote will be removed from this device. Any backups on it won't be deleted\nRemove remote \"onedrive\" (onedrive)?"));
            Assert.That(console.Output, Does.EndWith("Removed remote \"onedrive\"\n"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Is.EqualTo("secret-store = \"file\"\n"));
        }
    }

    [Test]
    public async Task Remove_WithoutAnId_AsksWhichRemote()
    {
        WithRunningRemote("nas");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("Started rclone for remote nas");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushKey(Down);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter("y");
        var error = new StringWriter();

        var exitCode = await RemoveAsync(null, yes: false, new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Does.Contain("Which remote should be removed? nas (nas)\n"));
            Assert.That(console.Output, Does.EndWith("Removed remote \"nas\"\n"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Does.Contain("id = \"onedrive\"").And.Not.Contain("id = \"nas\""));
            Assert.That(Path.Combine(AppPaths.InHome(_home).State, "rclone", "nas.conf"), Does.Not.Exist);
        }
    }

    // Its id, as obm remote list shows it, when the name is something else
    [Test]
    public async Task Remove_Plainly_TakesTheIdTyped()
    {
        File.AppendAllText(Path.Combine(_home, "config.toml"), "\n[[remotes]]\nid = \"nas\"\nname = \"Home NAS\"\nroot = \"\"\n");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushTextWithEnter("nas");
        console.Input.PushTextWithEnter("y");
        var error = new StringWriter();

        var exitCode = await RemoveAsync(null, yes: false, new Prompts(console, plain: true), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Does.EndWith("Removed remote \"Home NAS\"\n"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Does.Contain("id = \"onedrive\"").And.Not.Contain("id = \"nas\""));
        }
    }

    // No is the default, because what it deletes can't be brought back without signing in again
    [TestCase("n")]
    [TestCase("")]
    [TestCase(null, Description = "Esc")]
    public async Task Remove_NotConfirmed_RemovesNothing(string? typed)
    {
        var config = File.ReadAllText(Path.Combine(_home, "config.toml"));
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");
        using var console = new TestConsole().Interactive().Width(300);
        if (typed is null)
        {
            console.Input.PushKey(ConsoleKey.Escape);
        }
        else
        {
            console.Input.PushTextWithEnter(typed);
        }
        var error = new StringWriter();

        var exitCode = await RemoveAsync("onedrive", yes: false, new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), error.ToString() + console.Output);
            Assert.That(console.Output, Does.EndWith("Nothing was removed\n"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Is.EqualTo(config));
        }
    }

    [Test]
    public async Task Remove_EscInTheList_RemovesNothing([Values] bool plain)
    {
        var config = File.ReadAllText(Path.Combine(_home, "config.toml"));
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");
        using var console = new TestConsole().Interactive().Width(300);
        console.Input.PushKey(ConsoleKey.Escape);
        var error = new StringWriter();

        var exitCode = await RemoveAsync(null, yes: false, new Prompts(console, plain), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), error.ToString() + console.Output);
            Assert.That(console.Output, Does.EndWith("Nothing was removed\n"));
            Assert.That(console.Output, Does.Not.Contain("Remove remote"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Is.EqualTo(config));
        }
    }

    [Test]
    public async Task Remove_WithoutAnId_WithNoRemotes_SaysHowToAddOne()
    {
        File.WriteAllText(Path.Combine(_home, "config.toml"), "secret-store = \"file\"\n");
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("started, process");
        using var console = new TestConsole().Interactive();
        var error = new StringWriter();

        var exitCode = await RemoveAsync(null, yes: false, new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, error.ToString() + console.Output);
            Assert.That(console.Output, Is.EqualTo("No remotes yet. Add one with `obm remote add`\n"));
        }
    }

    [Test]
    public void Remove_WithYes_DoesntAsk()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", "remote", "remove", "onedrive", "--yes", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Is.EqualTo("Removing the remote..." + Environment.NewLine + "Removed remote \"onedrive\""));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Is.EqualTo("secret-store = \"file\"\n"));
        }
    }

    // The id first, because --yes alone wouldn't be enough
    [TestCase(false, "<id>")]
    [TestCase(true, "--yes")]
    public void Remove_WithoutATerminal_SaysWhatsNeeded(bool withId, string what)
    {
        var config = File.ReadAllText(Path.Combine(_home, "config.toml"));
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", ["remote", "remove", .. withId ? ["onedrive"] : Array.Empty<string>(), "--home", _home]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Is.EqualTo($"obm: `{what}` is required when not running interactively"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Is.EqualTo(config));
        }
    }

    [Test]
    public void Remove_ARemoteThatIsntThere_SaysSo()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", "remote", "remove", "nas", "--yes", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Is.EqualTo("obm: There's no remote called nas"));
        }
    }

    // Before it's asked, rather than refused once it's confirmed. Nothing's typed, so asking would fail
    [Test]
    public async Task Remove_WithAnErrorInConfigToml_SaysToFixItFirst()
    {
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");
        var file = Path.Combine(_home, "config.toml");
        File.WriteAllText(file, "version = \"one\"\n" + File.ReadAllText(file));
        Tool.Run("obm", "config", "reload", "--home", _home);
        using var console = new TestConsole().Interactive().Width(300);
        var error = new StringWriter();

        var exitCode = await RemoveAsync("onedrive", yes: false, new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), error.ToString() + console.Output);
            Assert.That(error.ToString(), Does.StartWith("obm: `config.toml` has to be fixed first: line 1: "));
            Assert.That(console.Output, Is.Empty);
        }
    }

    [Test]
    public void Remove_WithNoEngine_SaysSo()
    {
        var (exitCode, output) = Tool.Run("obm", "remote", "remove", "onedrive", "--yes", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Is.EqualTo("obm: `obm remote remove` can only be run while the engine is running"));
        }
    }

    // Its secrets are still there, so it fails, though it's no longer a remote
    [Test]
    public void Remove_WhenItsConnectionDetailsCantBeDeleted_Warns()
    {
        // Deleting a folder as a file fails on every OS
        Directory.CreateDirectory(Path.Combine(AppPaths.InHome(_home).State, "rclone", "onedrive.conf"));
        using var daemon = Tool.Start("obmd", "--home", _home);
        daemon.WaitFor("needs setting up");

        var (exitCode, output) = Tool.Run("obm", "remote", "remove", "onedrive", "--yes", "--home", _home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain("Removed remote \"onedrive\", but its connection details are still on this device: "));
            Assert.That(output, Does.Contain(". The engine tries deleting them again when it next starts"));
            Assert.That(File.ReadAllText(Path.Combine(_home, "config.toml")), Is.EqualTo("secret-store = \"file\"\n"));
        }
    }

    // With a plain rclone config, so it runs
    private void WithRunningRemote(string id)
    {
        File.AppendAllText(Path.Combine(_home, "config.toml"), $"\n[[remotes]]\nid = \"{id}\"\nname = \"{id}\"\nroot = \"\"\n");
        var folder = Path.Combine(AppPaths.InHome(_home).State, "rclone");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, id + ".conf"), "[remote]\ntype = local\n");
    }

    // As obm remote retry runs it without an id
    private Task<int> RetryAsync(Prompts prompts, TextWriter error) =>
        EngineCommand.RunAsync(
            AppPaths.InHome(_home),
            "obm remote retry",
            error,
            engine => Remote.RetryAsync(engine, null, prompts, error, CancellationToken.None),
            CancellationToken.None);

    // As obm remote remove runs it
    private Task<int> RemoveAsync(string? id, bool yes, Prompts prompts, TextWriter error) =>
        EngineCommand.RunAsync(
            AppPaths.InHome(_home),
            "obm remote remove",
            error,
            engine => Remote.RemoveAsync(engine, id, yes, prompts, error, CancellationToken.None),
            CancellationToken.None);

    [Test]
    public async Task Add_WithNoEngine_SaysItNeedsOne()
    {
        using var console = new TestConsole();
        console.Profile.Capabilities.Interactive = true;
        var error = new StringWriter();

        var exitCode = await AddAsync(new Prompts(console, plain: false), error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(error.ToString(), Is.EqualTo("obm: `obm remote add` can only be run while the engine is running" + Environment.NewLine));
            Assert.That(console.Output, Is.Empty);
        }
    }

    // As obm remote add runs it
    private Task<int> AddAsync(Prompts prompts, TextWriter error, bool advanced = false) =>
        EngineCommand.RunAsync(
            AppPaths.InHome(_home),
            "obm remote add",
            error,
            engine => Remote.AddAsync(engine, null, advanced, prompts, CancellationToken.None),
            CancellationToken.None,
            asks: prompts);
}
