using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OpenBackupManager.Cli;

// obm's questions: Spectre.Console's, choosing with the arrows and searching as you type, or plain ones a line at a
// time, for screen readers and braille displays, the same as GitHub's CLI. Everything shown is escaped, because
// Spectre reads square brackets as styles and rclone's words have them. Asked with the command's token, because Ctrl+C
// can't end Spectre's prompts otherwise, so obm would wait out System.CommandLine's two seconds
internal sealed class Prompts(IAnsiConsole console, bool plain)
{
    // Set to anything but 0 or false
    public const string PlainVariable = "OBM_ACCESSIBLE_PROMPTS";

    // Plain too when the terminal can't redraw
    public static Prompts ForThisTerminal()
    {
        var plain = IsPlain(Environment.GetEnvironmentVariable(PlainVariable), Environment.GetEnvironmentVariable("TERM"));
        UseUtf8();
        // Without ANSI, Spectre's spinners and progress print lines rather than redrawing, with no colours
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = plain ? AnsiSupport.No : AnsiSupport.Detect });
        // Not wrapped at Spectre's 80 columns when it's piped, such as into a script, which reads it a line at a time
        if (Console.IsOutputRedirected)
        {
            console.Profile.Width = int.MaxValue;
        }

        return For(console, plain);
    }

    // Plain too without ANSI, which Spectre's pickers need. Outside Windows, Spectre only finds ANSI for the TERMs it
    // knows, so not in a terminal such as foot
    internal static Prompts For(IAnsiConsole console, bool plain) => new(console, plain || !console.Profile.Capabilities.Ansi);

    // A Windows console starts on its old code page, even in Windows Terminal, so Spectre would think it can't draw
    // symbols such as ✓. The code page is the console's own, shared with the shell, so it's put back on the way out.
    // Not when it's piped, where whatever reads it expects the code page it had
    private static void UseUtf8()
    {
        if (!OperatingSystem.IsWindows() || Console.IsOutputRedirected || Console.OutputEncoding.CodePage == Encoding.UTF8.CodePage)
        {
            return;
        }

        var before = Console.OutputEncoding;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.OutputEncoding = before;
    }

    internal static bool IsPlain(string? asked, string? term) =>
        (asked is { Length: > 0 } && asked != "0" && !asked.Equals("false", StringComparison.OrdinalIgnoreCase)) || term == "dumb";

    // Not in a script or with its input piped in, where a command names the option to pass instead
    public bool CanAsk => console.Profile.Capabilities.Interactive;

    // An option or argument that stands in for a question, such as --yes or <id>
    public static string RequiredWhenNotInteractive(string name) => $"`{name}` is required when not running interactively";

    public static string OnlyInteractive(string command) => $"`{command}` can only be run interactively";

    public bool Plain => plain;

    // Such as ✓ and ←, which an old Windows console or a terminal that isn't UTF-8 can't
    public bool CanDrawSymbols => console.Profile.Capabilities.Unicode;

    public void Say(string text) => _keys.WriteLine(text);

    // Such as a link, on one line however long, because Spectre would fold it with line breaks that copy with it
    public void SayToCopy(string text) => _keys.Write(new Unfolded(text, Style.Plain));

    // A spinner while it waits, or the line once in plain, because that's how Spectre's status prints without ANSI.
    // After is how long to wait first, for work that's often quick, so its spinner doesn't flicker
    public async Task<T> WaitAsync<T>(string text, Task<T> work, TimeSpan? after = null)
    {
        if (after is { } quick)
        {
            try
            {
                return await work.WaitAsync(quick);
            }
            catch (TimeoutException)
            {
            }
        }

        return await console.Status().StartAsync(Markup.Escape(text), _ => work);
    }

    // Each said in words as well as its colour, for whoever can't see the colour. Plain has none
    public void Warn(string text) => _keys.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(text)}");

    // For a line whose words already say what went wrong
    public void SayAsWarning(string text) => _keys.MarkupLine($"[yellow]{Markup.Escape(text)}[/]");

    // Such as why an answer wasn't taken, before the question's asked again
    public void Error(string text) => _keys.MarkupLine($"[red]Error:[/] {Markup.Escape(text)}");

    // Each question's keys first, for Esc to go back, Ctrl+U to clear the line, and an answer typed in for them
    private readonly Keys _keys = new(console);

    // Esc throws GoingBackException, for a question that can go back
    public bool EscGoesBack
    {
        get => _keys.EscGoesBack;
        set => _keys.EscGoesBack = value;
    }

    // ← goes back as Esc does, such as up a folder
    public bool LeftGoesBack
    {
        get => _keys.LeftGoesBack;
        set => _keys.LeftGoesBack = value;
    }

    // Starting on the default, which plainly is no answer. The hint helps choose, so it's after the question. Back is
    // what Esc chooses, through the picker's own cancel, because it clears the picker, which a key throwing wouldn't.
    // Once it's cleared, what was chosen is left as a line, as a typed answer is, so what's been answered can be seen.
    // A note is beside its choice, lined up after the longest, such as what it can't do. Without keep, nothing's left,
    // such as for a choice that only leads to another. Plainly, a choice can also be typed as its alias, such as a
    // remote's id
    public Task<T> ChooseAsync<T>(
        string question,
        IReadOnlyList<T> choices,
        Func<T, string> label,
        CancellationToken cancellationToken,
        T? defaultChoice = null,
        string? hint = null,
        T? back = null,
        Func<T, string?>? note = null,
        bool keep = true,
        string? error = null,
        Func<T, string>? alias = null)
        where T : class =>
        ChooseInGroupsAsync(question, [new ChoiceGroup<T>(null, choices)], label, cancellationToken, defaultChoice, hint, back, note, keep, error, alias);

    // The same, with each group's choices under its heading, which can't be chosen and the cursor passes over. Plain
    // says each heading as a line, numbering on through them, because it lists everything at once. An error is about
    // where it's choosing, such as a folder that's a backup, so it's part of the picker, cleared with it
    public async Task<T> ChooseInGroupsAsync<T>(
        string question,
        IReadOnlyList<ChoiceGroup<T>> groups,
        Func<T, string> label,
        CancellationToken cancellationToken,
        T? defaultChoice = null,
        string? hint = null,
        T? back = null,
        Func<T, string?>? note = null,
        bool keep = true,
        string? error = null,
        Func<T, string>? alias = null)
        where T : class
    {
        var choices = groups.SelectMany(group => group.Choices).ToList();
        _keys.Start();
        if (!plain)
        {
            var prompt = new SelectionPrompt<T>()
                .Title(Markup.Escape(question) + (hint is null ? "" : $"\n[grey]{Markup.Escape(hint)}[/]")
                    + (error is null ? "" : $"\n\n[red]Error:[/] {Markup.Escape(error)}"))
                .EnableSearch()
                .PageSize(10)
                .UseConverter(choice => Noted(choice));
            foreach (var group in groups)
            {
                if (group.Heading is { } heading)
                {
                    prompt.Mode(SelectionMode.Leaf).AddChoiceGroup(heading, group.Choices);
                }
                else
                {
                    prompt.AddChoices(group.Choices);
                }
            }

            prompt.CancelResult = back is null ? null : () => back;
            var escGoesBack = _keys.EscGoesBack;
            _keys.EscGoesBack = false;
            T chosen;
            try
            {
                chosen = await _keys.PromptAsync(defaultChoice is null ? prompt : prompt.DefaultValue(defaultChoice), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Spectre hides it while the picker's drawn, and only shows it again once something's chosen
                _keys.Cursor.Show();
                throw;
            }
            finally
            {
                _keys.EscGoesBack = escGoesBack;
            }

            if (keep)
            {
                Answered(question, ReferenceEquals(chosen, back) ? null : label(chosen), defaultChoice is null ? null : label(defaultChoice));
            }

            return chosen;
        }

        // Read once, then answered by its number or name
        _keys.WriteLine(question);
        if (hint is not null)
        {
            _keys.WriteLine(hint);
        }

        if (error is not null)
        {
            Error(error);
        }

        var number = 0;
        foreach (var group in groups)
        {
            if (group.Heading is { } heading)
            {
                _keys.WriteLine(Colon(label(heading)));
            }

            foreach (var choice in group.Choices)
            {
                _keys.WriteLine($"  {++number}. {label(choice)}" + (note?.Invoke(choice) is { } noted ? $" ({noted})" : ""));
            }
        }

        var asked = defaultChoice is null ? "Number or name:" : Colon($"Number or name, or nothing for {label(defaultChoice)}");
        var answer = await _keys.PromptAsync(
            new TextPrompt<string>(Markup.Escape(asked)).AllowEmpty().Validate(answer => Find(answer) is not null, "That isn't one of them"), cancellationToken);
        return choices[Find(answer)!.Value];

        // A heading's in bold, so it stands apart from its choices
        string Noted(T choice) =>
            groups.Any(group => ReferenceEquals(group.Heading, choice)) ? $"[bold]{Markup.Escape(label(choice))}[/]"
            : note?.Invoke(choice) is { } noted
                ? Markup.Escape(label(choice).PadRight(Math.Min(choices.Max(other => label(other).Length), 40))) + $"  [grey]{Markup.Escape(noted)}[/]"
                : Markup.Escape(label(choice));

        // Not a second after one, such as a drive's C:
        static string Colon(string text) => text.EndsWith(':') ? text : text + ":";

        // A name can be its start, if no other starts the same
        int? Find(string answer)
        {
            answer = answer.Trim();
            if (answer.Length == 0 && defaultChoice is not null)
            {
                return choices.ToList().IndexOf(defaultChoice);
            }

            if (int.TryParse(answer, out var number) && number >= 1 && number <= choices.Count)
            {
                return number - 1;
            }

            var named = Enumerable.Range(0, choices.Count)
                .Where(i => label(choices[i]).Equals(answer, StringComparison.OrdinalIgnoreCase)
                    || alias?.Invoke(choices[i]).Equals(answer, StringComparison.OrdinalIgnoreCase) == true)
                .ToList();
            if (named.Count == 0 && answer.Length > 0)
            {
                named = [.. Enumerable.Range(0, choices.Count).Where(i => label(choices[i]).StartsWith(answer, StringComparison.OrdinalIgnoreCase))];
            }

            return named.Count == 1 ? named[0] : null;
        }
    }

    // What a picker chose, as a line once it's cleared, the way a typed answer's left. Null is going back. Plain has
    // the answer that was typed already
    public void Answered(string question, string? answer, string? defaultAnswer = null)
    {
        if (!plain)
        {
            _keys.MarkupLine($"{Shown(question, defaultAnswer, canBeEmpty: false)} " + (answer is null ? "[grey]Back[/]" : Markup.Escape(answer)));
        }
    }

    private readonly HashSet<string> _hinted = [];

    // The hint says what it's for, on its own line before the question, so the question can stay short. CanBeEmpty
    // shows (empty) where a default would be, because that's what Enter gives. Typed is in the line already, as if they
    // had typed it, such as their answer before going back, so emptying it still gives the default. Plain says so,
    // because a screen reader reads it only once, as it's shown
    public Task<string> AskAsync(
        string question,
        CancellationToken cancellationToken,
        string? defaultAnswer = null,
        string? hint = null,
        bool canBeEmpty = false,
        string? typed = null)
    {
        Hint(question, hint);
        if (plain && typed is { Length: > 0 })
        {
            _keys.WriteLine("Your answer from before is typed in. Backspace or Ctrl+U to change it");
        }

        _keys.Start(typed);
        var prompt = new TextPrompt<string>(Shown(question, defaultAnswer, canBeEmpty)).AllowEmpty().HideDefaultValue();
        return _keys.PromptAsync(defaultAnswer is null ? prompt : prompt.DefaultValue(defaultAnswer), cancellationToken);
    }

    // Plain shows nothing as it's typed, because a screen reader reads each * aloud
    public Task<string> AskSecretAsync(string question, CancellationToken cancellationToken, string? hint = null, bool canBeEmpty = false)
    {
        Hint(question, hint);
        _keys.Start(echoed: !plain);
        return _keys.PromptAsync(new TextPrompt<string>(Shown(question, null, canBeEmpty)).AllowEmpty().Secret(plain ? null : '*'), cancellationToken);
    }

    // Each line labelled, with the labels lined up, such as about a type of remote once it's chosen
    public void Details(IReadOnlyList<(string Label, string Value)> lines)
    {
        var width = lines.Max(line => line.Label.Length) + 2;
        foreach (var (label, value) in lines)
        {
            _keys.MarkupLine($"[grey]{Markup.Escape((label + ":").PadRight(width))}[/]{Markup.Escape(value)}");
        }
    }

    // Where it's got to, for Erase to take back what's said after it, such as a type of remote's details once it's
    // gone back over. Only at the start of a line
    public Said Here() => new(_keys.Rows, new HashSet<string>(_hinted));

    // Hints and tips taken back are shown again. Plain takes nothing back, because a screen reader's already read it,
    // and nor can a terminal that can't move the cursor
    public void Erase(Said said)
    {
        if (plain || !console.Profile.Capabilities.Ansi)
        {
            return;
        }

        _keys.EraseTo(said.Rows);
        _hinted.IntersectWith(said.Hinted);
    }

    // Such as how to go back, said once before the first question it helps with, rather than on every one
    public void Tip(string text)
    {
        if (_hinted.Add(text))
        {
            _keys.MarkupLine($"[grey]{Markup.Escape(text)}[/]");
        }
    }

    // Until Esc is pressed, such as to go back while it waits for something else
    public async Task WaitForEscAsync(CancellationToken cancellationToken)
    {
        // Spectre's read gives no key once it's cancelled, rather than throwing
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        while (await console.Input.ReadKeyAsync(intercept: true, cancellationToken) is not { Key: ConsoleKey.Escape });
    }

    // Only the first time, not again when the question comes back after an answer that wasn't taken. By question too,
    // because rclone gives some the same, such as Leave blank normally
    private void Hint(string question, string? hint)
    {
        if (hint is not null && _hinted.Add(question + "\n" + hint))
        {
            // An indented line is one to copy, such as the command for rclone authorize
            foreach (var line in hint.ReplaceLineEndings("\n").Split('\n'))
            {
                if (line.StartsWith(' ') || line.StartsWith('\t'))
                {
                    _keys.Write(new Unfolded(line, new Style(Color.Grey)));
                }
                else
                {
                    _keys.MarkupLine($"[grey]{Markup.Escape(line)}[/]");
                }
            }
        }
    }

    // Ending in a colon, which Spectre only adds after a default, unless it's a question mark. Without rclone's full
    // stop
    private static string Shown(string question, string? defaultAnswer, bool canBeEmpty)
    {
        var shown = Markup.Escape(question.TrimEnd().TrimEnd('.', ':'));
        return (defaultAnswer ?? (canBeEmpty ? "empty" : null)) is { } given ? $"{shown} [green]({Markup.Escape(given)})[/]:"
            : shown.EndsWith('?') ? shown
            : shown + ":";
    }

    public Task<bool> ConfirmAsync(string question, bool defaultAnswer, CancellationToken cancellationToken)
    {
        _keys.Start();
        return _keys.PromptAsync(new ConfirmationPrompt(Markup.Escape(question)) { DefaultValue = defaultAnswer }, cancellationToken);
    }

    // No for Esc, for a question with nothing before it to go back to, such as whether to remove something
    public async Task<bool> ConfirmOrEscAsync(string question, CancellationToken cancellationToken)
    {
        EscGoesBack = true;
        try
        {
            return await ConfirmAsync(question, defaultAnswer: false, cancellationToken);
        }
        catch (GoingBackException)
        {
            return false;
        }
        finally
        {
            EscGoesBack = false;
        }
    }
}

// How many rows had been written, and which hints shown
internal sealed record Said(int Rows, IReadOnlySet<string> Hinted);

// Choices under a heading, or none
internal sealed record ChoiceGroup<T>(T? Heading, IReadOnlyList<T> Choices)
    where T : class;

// A line written as it is, for the terminal to wrap, which copies back as one line
internal sealed class Unfolded(string text, Style style) : IRenderable
{
    public Measurement Measure(RenderOptions options, int maxWidth) => new(text.Length, text.Length);

    public IEnumerable<Segment> Render(RenderOptions options, int maxWidth) => [new Segment(text, style), Segment.LineBreak];
}
