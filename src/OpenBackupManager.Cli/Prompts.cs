using Spectre.Console;

namespace OpenBackupManager.Cli;

// obm's questions: Spectre.Console's, choosing with the arrows and searching as you type, or plain ones a line at a
// time, for screen readers and braille displays, the same as GitHub's CLI. Everything shown is escaped, because
// Spectre reads square brackets as styles and rclone's words have them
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
    public T Choose<T>(string question, IReadOnlyList<T> choices, Func<T, string> label, T? defaultChoice = null, string? hint = null)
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
            return console.Prompt(defaultChoice is null ? prompt : prompt.DefaultValue(defaultChoice));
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
        var answer = console.Prompt(new TextPrompt<string>(Markup.Escape(asked)).AllowEmpty().Validate(answer => Find(answer) is not null, "That isn't one of them"));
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

    // The hint says what it's for, on its own line before the question, so the question can stay short. Said only the
    // first time, not again when the question comes back after an answer that wasn't taken
    public string Ask(string question, string? defaultAnswer = null, string? hint = null)
    {
        if (hint is not null && _hinted.Add(hint))
        {
            console.MarkupLine($"[grey]{Markup.Escape(hint)}[/]");
        }

        var prompt = new TextPrompt<string>(Markup.Escape(question)).AllowEmpty();
        return console.Prompt(defaultAnswer is null ? prompt : prompt.DefaultValue(defaultAnswer));
    }

    // Plain shows nothing as it's typed, because a screen reader reads each * aloud
    public string AskSecret(string question) =>
        console.Prompt(new TextPrompt<string>(Markup.Escape(question)).AllowEmpty().Secret(plain ? null : '*'));

    public bool Confirm(string question, bool defaultAnswer) =>
        console.Prompt(new ConfirmationPrompt(Markup.Escape(question)) { DefaultValue = defaultAnswer });
}
