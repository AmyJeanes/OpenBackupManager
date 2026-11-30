using Spectre.Console;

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
        // Without ANSI, Spectre's spinners and progress print lines rather than redrawing, with no colours
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = plain ? AnsiSupport.No : AnsiSupport.Detect });
        // Not wrapped at Spectre's 80 columns when it's piped, such as into a script, which reads it a line at a time
        if (Console.IsOutputRedirected)
        {
            console.Profile.Width = int.MaxValue;
        }

        return new(console, plain);
    }

    internal static bool IsPlain(string? asked, string? term) =>
        (asked is { Length: > 0 } && asked != "0" && !asked.Equals("false", StringComparison.OrdinalIgnoreCase)) || term == "dumb";

    // Not in a script or with its input piped in, where a command names the option to pass instead
    public bool CanAsk => console.Profile.Capabilities.Interactive;

    public void Say(string text) => console.WriteLine(text);

    // A spinner while it waits, or the line once in plain, because that's how Spectre's status prints without ANSI
    public Task<T> WaitAsync<T>(string text, Task<T> work) => console.Status().StartAsync(Markup.Escape(text), _ => work);

    // Each said in words as well as its colour, for whoever can't see the colour. Plain has none
    public void Warn(string text) => console.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(text)}");

    // For a line whose words already say what went wrong
    public void SayAsWarning(string text) => console.MarkupLine($"[yellow]{Markup.Escape(text)}[/]");

    // Such as why an answer wasn't taken, before the question's asked again
    public void Error(string text) => console.MarkupLine($"[red]Error:[/] {Markup.Escape(text)}");

    // Starting on the default, which plainly is no answer. The hint helps choose, so it's after the question
    public async Task<T> ChooseAsync<T>(
        string question, IReadOnlyList<T> choices, Func<T, string> label, CancellationToken cancellationToken, T? defaultChoice = null, string? hint = null)
        where T : class
    {
        if (!plain)
        {
            var prompt = new SelectionPrompt<T>()
                .Title(Markup.Escape(question) + (hint is null ? "" : $"\n[grey]{Markup.Escape(hint)}[/]"))
                .EnableSearch()
                .PageSize(10)
                .AddChoices(choices)
                .UseConverter(choice => Markup.Escape(label(choice)));
            return await console.PromptAsync(defaultChoice is null ? prompt : prompt.DefaultValue(defaultChoice), cancellationToken);
        }

        // Read once, then answered by its number or name
        console.WriteLine(question);
        if (hint is not null)
        {
            console.WriteLine(hint);
        }

        for (var i = 0; i < choices.Count; i++)
        {
            console.WriteLine($"  {i + 1}. {label(choices[i])}");
        }

        var asked = defaultChoice is null ? "Number or name:" : $"Number or name, or nothing for {label(defaultChoice)}:";
        var answer = await console.PromptAsync(
            new TextPrompt<string>(Markup.Escape(asked)).AllowEmpty().Validate(answer => Find(answer) is not null, "That isn't one of them"), cancellationToken);
        return choices[Find(answer)!.Value];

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

            var named = Enumerable.Range(0, choices.Count).Where(i => label(choices[i]).Equals(answer, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 0 && answer.Length > 0)
            {
                named = [.. Enumerable.Range(0, choices.Count).Where(i => label(choices[i]).StartsWith(answer, StringComparison.OrdinalIgnoreCase))];
            }

            return named.Count == 1 ? named[0] : null;
        }
    }

    private readonly HashSet<string> _hinted = [];

    // The hint says what it's for, on its own line before the question, so the question can stay short. CanBeEmpty
    // shows (empty) where a default would be, because that's what Enter gives
    public Task<string> AskAsync(
        string question, CancellationToken cancellationToken, string? defaultAnswer = null, string? hint = null, bool canBeEmpty = false)
    {
        Hint(question, hint);
        var prompt = new TextPrompt<string>(Shown(question, defaultAnswer, canBeEmpty)).AllowEmpty().HideDefaultValue();
        return console.PromptAsync(defaultAnswer is null ? prompt : prompt.DefaultValue(defaultAnswer), cancellationToken);
    }

    // Plain shows nothing as it's typed, because a screen reader reads each * aloud
    public Task<string> AskSecretAsync(string question, CancellationToken cancellationToken, string? hint = null, bool canBeEmpty = false)
    {
        Hint(question, hint);
        return console.PromptAsync(new TextPrompt<string>(Shown(question, null, canBeEmpty)).AllowEmpty().Secret(plain ? null : '*'), cancellationToken);
    }

    // Only the first time, not again when the question comes back after an answer that wasn't taken. By question too,
    // because rclone gives some the same, such as Leave blank normally
    private void Hint(string question, string? hint)
    {
        if (hint is not null && _hinted.Add(question + "\n" + hint))
        {
            console.MarkupLine($"[grey]{Markup.Escape(hint)}[/]");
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

    public Task<bool> ConfirmAsync(string question, bool defaultAnswer, CancellationToken cancellationToken) =>
        console.PromptAsync(new ConfirmationPrompt(Markup.Escape(question)) { DefaultValue = defaultAnswer }, cancellationToken);
}
