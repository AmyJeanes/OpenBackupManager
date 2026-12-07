using Spectre.Console.Testing;

namespace OpenBackupManager.Cli.Tests;

public class PromptsTests
{
    private static readonly string[] Backends = ["OneDrive", "Local folder or NAS", "Dropbox", "Drive [Google]"];

    // As a terminal gives it. TestConsole's own gives it the character (, which searching takes as typed
    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, shift: false, alt: false, control: false);

    private static readonly CancellationToken None = CancellationToken.None;

    private static readonly CancellationToken Cancelled = new(canceled: true);

    private TestConsole _console = null!;

    [SetUp]
    public void SetUp() => _console = new TestConsole().Interactive();

    [TearDown]
    public void TearDown() => _console.Dispose();

    [Test]
    public async Task Choosing_MovesWithTheArrows()
    {
        _console.Input.PushKey(Down);
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);

        Assert.That(await Prompts(plain: false).ChooseAsync("Where should backups go?", Backends, backend => backend, None), Is.EqualTo("Dropbox"));
    }

    [Test]
    public async Task Choosing_SearchesAsItsTyped()
    {
        _console.Input.PushText("goo");
        _console.Input.PushKey(ConsoleKey.Enter);

        Assert.That(await Prompts(plain: false).ChooseAsync("Where should backups go?", Backends, backend => backend, None), Is.EqualTo("Drive [Google]"));
    }

    // Read by a screen reader once because it's never redrawn
    [TestCase("2", "Local folder or NAS")]
    [TestCase("dropbox", "Dropbox")]
    [TestCase("one", "OneDrive")]
    public async Task Choosing_Plainly_ListsThemNumbered_AndTakesANumberOrName(string answer, string chosen)
    {
        _console.Input.PushTextWithEnter(answer);

        var choice = await Prompts(plain: true).ChooseAsync("Where should backups go?", Backends, backend => backend, None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(choice, Is.EqualTo(chosen));
            Assert.That(_console.Output, Does.Contain("Where should backups go?\n  1. OneDrive\n  2. Local folder or NAS\n  3. Dropbox\n  4. Drive [Google]\n"));
        }
    }

    // Such as a remote's id, which is what the commands take. Before another's name that starts the same
    [Test]
    public async Task Choosing_Plainly_TakesAnAlias()
    {
        _console.Input.PushTextWithEnter("nas");

        var choice = await Prompts(plain: true).ChooseAsync(
            "Which remote should be retried?", ["Nas backup (old)", "Home NAS (nas)"], remote => remote, None, alias: remote => remote.Split('(')[1].TrimEnd(')'));

        Assert.That(choice, Is.EqualTo("Home NAS (nas)"));
    }

    // Such as the start of more than one, which the plain question asks again
    [Test]
    public async Task Choosing_Plainly_AsksAgain_ForOneThatIsntThere()
    {
        _console.Input.PushTextWithEnter("d");
        _console.Input.PushTextWithEnter("5");
        _console.Input.PushTextWithEnter("4");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Prompts(plain: true).ChooseAsync("Where should backups go?", Backends, backend => backend, None), Is.EqualTo("Drive [Google]"));
            Assert.That(_console.Output.Split("That isn't one of them").Length, Is.EqualTo(3));
        }
    }

    // As a typed answer is, with the default too, once the picker's cleared, so what's been answered can be seen. Back
    // in grey, as typed
    [Test]
    public async Task Choosing_LeavesWhatWasChosen()
    {
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);
        _console.Input.PushKey(ConsoleKey.Escape);
        var prompts = Prompts(plain: false);

        var chosen = await prompts.ChooseAsync("Where should backups go?", Backends, backend => backend, None);
        var back = await prompts.ChooseAsync("Which folder:", Backends, backend => backend, None, defaultChoice: "Dropbox", back: "Back");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chosen, Is.EqualTo("Local folder or NAS"));
            Assert.That(back, Is.EqualTo("Back"));
            Assert.That(_console.Output, Does.Contain("Where should backups go? Local folder or NAS\n").And.EndWith("Which folder (Dropbox): Back\n"));
        }
    }

    [Test]
    public async Task Choosing_StartsOnTheDefault()
    {
        _console.Input.PushKey(Down);
        _console.Input.PushKey(ConsoleKey.Enter);

        Assert.That(await Prompts(plain: false).ChooseAsync("Where should backups go?", Backends, backend => backend, None, "Local folder or NAS"), Is.EqualTo("Dropbox"));
    }

    [Test]
    public async Task Choosing_Plainly_GivesTheDefault_ForNoAnswer()
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        var choice = await Prompts(plain: true).ChooseAsync("Where should backups go?", Backends, backend => backend, None, "Dropbox");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(choice, Is.EqualTo("Dropbox"));
            Assert.That(_console.Output, Does.Contain("Number or name, or nothing for Dropbox:"));
        }
    }

    [Test]
    public async Task Asking_GivesTheDefault_ForNoAnswer()
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        Assert.That(await Prompts(plain: false).AskAsync("Name [it]?", None, "Backups"), Is.EqualTo("Backups"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Choosing_SaysItsHint_AfterTheQuestion(bool plain)
    {
        _console.Input.PushTextWithEnter(plain ? "1" : "");

        await Prompts(plain).ChooseAsync("Where should backups go?", Backends, backend => backend, None, hint: "Tested [ones] first.");

        // The picker pads its lines to its width
        Assert.That(_console.Output, Does.StartWith("Where should backups go?\nTested [ones] first."));
    }

    // Without ANSI, the same as plain, so a screen reader reads it once rather than a spinner redrawn
    [Test]
    public async Task Waiting_SaysWhatFor()
    {
        using var plain = new TestConsole();

        var done = await new Prompts(plain, plain: true).WaitAsync("Waiting for you to [sign] in...", Task.FromResult(1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(done, Is.EqualTo(1));
            Assert.That(plain.Output, Does.Contain("Waiting for you to [sign] in..."));
        }
    }

    // Only once it's taken a moment, so one that's quick doesn't flicker
    [Test]
    public async Task Waiting_AfterAMoment_SaysNothing_WhenItsQuick()
    {
        using var plain = new TestConsole();

        var done = await new Prompts(plain, plain: true).WaitAsync("Starting the setup...", Task.FromResult(1), after: TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(done, Is.EqualTo(1));
            Assert.That(plain.Output, Is.Empty);
        }
    }

    [Test]
    public async Task Waiting_AfterAMoment_SaysWhatFor_OnceItsTakenThatLong()
    {
        using var plain = new TestConsole();

        var done = await new Prompts(plain, plain: true).WaitAsync("Starting the setup...", SlowAsync(), after: TimeSpan.FromMilliseconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(done, Is.EqualTo(1));
            Assert.That(plain.Output, Does.Contain("Starting the setup..."));
        }

        static async Task<int> SlowAsync()
        {
            await Task.Delay(500);
            return 1;
        }
    }

    [Test]
    public async Task AskingAgain_DoesntSayTheHintAgain()
    {
        _console.Input.PushTextWithEnter("Bakups");
        _console.Input.PushTextWithEnter("Backups");
        var prompts = Prompts(plain: true);

        await prompts.AskAsync("Folder:", None, hint: "Where backups go.");
        await prompts.AskAsync("Folder:", None, hint: "Where backups go.");

        Assert.That(_console.Output, Is.EqualTo("Where backups go.\nFolder: Bakups\nFolder: Backups\n"));
    }

    // rclone gives some the same, such as OneDrive's client ID and secret
    [Test]
    public async Task TwoQuestionsWithTheSameHint_EachSayIt()
    {
        _console.Input.PushKey(ConsoleKey.Enter);
        _console.Input.PushKey(ConsoleKey.Enter);
        var prompts = Prompts(plain: true);

        await prompts.AskAsync("Client ID", None, hint: "Leave blank normally.");
        await prompts.AskAsync("Client secret", None, hint: "Leave blank normally.");

        Assert.That(_console.Output, Is.EqualTo("Leave blank normally.\nClient ID: \nLeave blank normally.\nClient secret: \n"));
    }

    // Where a default would be, because that's what Enter gives. Always with a colon, though Spectre only adds one
    // after a default, and without rclone's full stop
    [TestCase(false, false, "Client ID:")]
    [TestCase(true, false, "Client ID (empty):")]
    [TestCase(true, true, "Client ID (abc):")]
    public async Task Asking_SaysWhatEnterGives(bool canBeEmpty, bool hasDefault, string shown)
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        await Prompts(plain: true).AskAsync("Client ID.", None, hasDefault ? "abc" : null, canBeEmpty: canBeEmpty);

        Assert.That(_console.Output, Does.StartWith(shown + " "));
    }

    [Test]
    public async Task ASecretThatCanBeEmpty_SaysSo()
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        await Prompts(plain: true).AskSecretAsync("Password", None, canBeEmpty: true);

        Assert.That(_console.Output, Does.StartWith("Password (empty): "));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Asking_SaysItsHint_First(bool plain)
    {
        _console.Input.PushTextWithEnter("Work");

        await Prompts(plain).AskAsync("Name", None, "OneDrive", hint: "To tell [them] apart.");

        Assert.That(_console.Output, Does.StartWith("To tell [them] apart.\nName (OneDrive): Work"));
    }

    // Such as rclone authorize's command, which pasted from folded lines would run without what was folded off
    [TestCase(false)]
    [TestCase(true)]
    public async Task AHintsIndentedLine_IsntFolded(bool plain)
    {
        _console.Width(40);
        _console.Input.PushTextWithEnter("token");
        var command = "    rclone authorize \"onedrive\" \"" + new string('x', 60) + "\"";

        await Prompts(plain).AskAsync("Paste it", None, hint: "On a device with a web browser, run this:\n\n" + command);

        Assert.That(_console.Output, Does.Contain("\n" + command + "\n"));
    }

    [Test]
    public void ALineToCopy_IsntFolded()
    {
        _console.Width(40);
        var link = "https://login.example.com/authorize?client_id=" + new string('x', 60);

        Prompts(plain: false).SayToCopy(link);

        Assert.That(_console.Output, Is.EqualTo(link + "\n"));
    }

    // A screen reader would read each * aloud
    [TestCase(false, "******")]
    [TestCase(true, "")]
    public async Task ASecret_IsntShown(bool plain, string shown)
    {
        _console.Input.PushTextWithEnter("hunter");

        var secret = await Prompts(plain).AskSecretAsync("Password?", None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secret, Is.EqualTo("hunter"));
            Assert.That(_console.Output, Does.Not.Contain("hunter"));
            Assert.That(_console.Output.TrimEnd(), Is.EqualTo(("Password? " + shown).TrimEnd()));
        }
    }

    // Such as obm remote add's "Keep secrets in a file?", where nothing goes back, so it's as if it wasn't pressed
    [Test]
    public async Task Esc_IsPassedOver_WhereNothingGoesBack()
    {
        _console.Input.PushKey(ConsoleKey.Escape);
        _console.Input.PushTextWithEnter("y");

        Assert.That(await Prompts(plain: false).ConfirmAsync("Remove them?", defaultAnswer: false, None), Is.True);
    }

    // Other keys are passed over
    [Test]
    public async Task WaitingForEsc_EndsOnceItsPressed()
    {
        _console.Input.PushText("b");
        _console.Input.PushKey(ConsoleKey.Escape);
        _console.Input.PushText("c");

        await Prompts(plain: false).WaitForEscAsync(None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_console.Output, Is.Empty);
            // Read up to Esc and no further
            Assert.That(_console.Input.ReadKey(intercept: true)?.KeyChar, Is.EqualTo('c'));
        }
    }

    [Test]
    public void WaitingForEsc_EndsWhenCancelled() =>
        Assert.That(() => Prompts(plain: false).WaitForEscAsync(Cancelled), Throws.InstanceOf<OperationCanceledException>());

    // At once on Ctrl+C, rather than once System.CommandLine stops waiting for obm. With no answer given, which would
    // otherwise be TestConsole's InvalidOperationException
    [TestCase(false)]
    [TestCase(true)]
    public void Choosing_EndsWhenCancelled(bool plain) =>
        Assert.That(
            () => Prompts(plain).ChooseAsync("Where should backups go?", Backends, backend => backend, Cancelled),
            Throws.InstanceOf<OperationCanceledException>());

    // Which Spectre's picker hides while it's drawn, and only shows again once something's chosen
    [Test]
    public void Choosing_Cancelled_ShowsTheCursorAgain()
    {
        _console.EmitAnsiSequences();

        Assert.That(
            () => Prompts(plain: false).ChooseAsync("Where should backups go?", Backends, backend => backend, Cancelled),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(_console.Output, Does.Contain("\u001b[?25l").And.EndWith("\u001b[?25h"));
    }

    // Such as a drive, C:, after which another would read C::
    [Test]
    public async Task ChoosingPlainly_DoesntAddAColonAfterOne()
    {
        _console.Input.PushTextWithEnter("");

        await Prompts(plain: true).ChooseInGroupsAsync("Choose a folder: C:", [new ChoiceGroup<string>("Folders in C:", ["C:", "Windows"])], name => name, None, "C:");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_console.Output, Does.Contain("\nFolders in C:\n").And.Contain("Number or name, or nothing for C: "));
            Assert.That(_console.Output, Does.Not.Contain("C::"));
        }
    }

    [Test]
    public void Asking_EndsWhenCancelled() =>
        Assert.That(() => Prompts(plain: false).AskAsync("Name", Cancelled), Throws.InstanceOf<OperationCanceledException>());

    [Test]
    public void AskingASecret_EndsWhenCancelled() =>
        Assert.That(() => Prompts(plain: false).AskSecretAsync("Password", Cancelled), Throws.InstanceOf<OperationCanceledException>());

    [Test]
    public void Confirming_EndsWhenCancelled() =>
        Assert.That(() => Prompts(plain: false).ConfirmAsync("Remove them?", false, Cancelled), Throws.InstanceOf<OperationCanceledException>());

    [TestCase(null, null, false)]
    [TestCase("1", null, true)]
    [TestCase("yes", null, true)]
    [TestCase("0", null, false)]
    [TestCase("False", null, false)]
    [TestCase("", null, false)]
    [TestCase(null, "dumb", true)]
    [TestCase(null, "xterm-256color", false)]
    public void Plain_WhenAsked_OrTheTerminalCantRedraw(string? asked, string? term, bool plain) =>
        Assert.That(Cli.Prompts.IsPlain(asked, term), Is.EqualTo(plain));

    // Such as foot, whose TERM Spectre doesn't know, so it finds no ANSI, which its pickers need
    [TestCase(true, false, false)]
    [TestCase(false, false, true)]
    [TestCase(true, true, true)]
    public void Plain_WhenTheTerminalHasNoAnsi(bool ansi, bool asked, bool plain)
    {
        _console.Profile.Capabilities.Ansi = ansi;

        Assert.That(Cli.Prompts.For(_console, asked).Plain, Is.EqualTo(plain));
    }

    [Test]
    public async Task ANote_IsBesideItsChoice_LinedUpAfterTheLongest()
    {
        _console.Width(200);
        _console.Input.PushKey(ConsoleKey.Enter);

        await Prompts(plain: false).ChooseAsync("Where should backups go?", Backends, backend => backend, None, note: backend => backend == "Dropbox" ? "quick setup" : null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_console.Output, Does.Contain("Dropbox" + new string(' ', "Local folder or NAS".Length - "Dropbox".Length + 2) + "quick setup"));
            // Not part of the answer
            Assert.That(_console.Output, Does.EndWith("Where should backups go? OneDrive\n"));
        }
    }

    [Test]
    public async Task ANote_Plainly_IsAfterItsChoice()
    {
        _console.Input.PushTextWithEnter("3");

        await Prompts(plain: true).ChooseAsync("Where should backups go?", Backends, backend => backend, None, note: backend => backend == "Dropbox" ? "quick setup" : null);

        Assert.That(_console.Output, Does.Contain("  2. Local folder or NAS\n  3. Dropbox (quick setup)\n"));
    }

    // Including one folded over rows, and a full one, which only moves down once the next starts
    [Test]
    public void Erasing_TakesBackTheRowsSaidSince()
    {
        _console.EmitAnsiSequences().Width(10);
        var prompts = Prompts(plain: false);
        prompts.Say("before");
        var said = prompts.Here();
        prompts.Say("one");
        prompts.Say("twelve chars");
        prompts.Say("ten chars!");

        prompts.Erase(said);

        Assert.That(_console.Output, Does.EndWith("\u001b[4A\r\u001b[J"));
    }

    // Echoed a key at a time, so it's the terminal that wraps it: "Name: " and 17 keys over three rows
    [Test]
    public async Task Erasing_TakesBackAnAnswerTheTerminalWrapped()
    {
        _console.EmitAnsiSequences().Width(10);
        var prompts = Prompts(plain: false);
        var said = prompts.Here();
        _console.Input.PushTextWithEnter("abcdefghijklmnopq");
        await prompts.AskAsync("Name", None);

        prompts.Erase(said);

        Assert.That(_console.Output, Does.EndWith("\u001b[3A\r\u001b[J"));
    }

    // Over the rows the terminal wraps it to, 25 characters over three
    [Test]
    public void Erasing_TakesBackALineToCopy()
    {
        _console.EmitAnsiSequences().Width(10);
        var prompts = Prompts(plain: false);
        var said = prompts.Here();
        prompts.SayToCopy("https://example.com/abcde");

        prompts.Erase(said);

        Assert.That(_console.Output, Does.EndWith("\u001b[3A\r\u001b[J"));
    }

    // A tip taken back is said again, as if it never was
    [Test]
    public void Erasing_TakesBackATip()
    {
        _console.EmitAnsiSequences().Width(80);
        var prompts = Prompts(plain: false);
        var said = prompts.Here();
        prompts.Tip("Press Esc to go back.");

        prompts.Erase(said);
        prompts.Tip("Press Esc to go back.");

        Assert.That(_console.Output.Split("Press Esc to go back.").Length - 1, Is.EqualTo(2));
    }

    // A screen reader's already read it out
    [Test]
    public void Erasing_Plainly_TakesNothingBack()
    {
        var prompts = Prompts(plain: true);
        var said = prompts.Here();
        prompts.Tip("Press Esc to go back.");

        prompts.Erase(said);
        prompts.Tip("Press Esc to go back.");

        Assert.That(_console.Output, Is.EqualTo("Press Esc to go back.\n"));
    }

    private Prompts Prompts(bool plain) => new(_console, plain);
}
