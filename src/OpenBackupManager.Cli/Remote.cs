using System.Globalization;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli;

// obm remote: the remotes in config.toml, each with its own rclone
internal static class Remote
{
    // Through the engine, which asks the name, rclone's questions and then ours, and makes the id unless it's given.
    // The setup is the connection's, so quitting, such as with Ctrl+C, ends it
    public static async Task<int> AddAsync(
        AppPaths paths, string? id, bool advanced, Prompts prompts, TextWriter error, CancellationToken cancellationToken)
    {
        if (!prompts.CanAsk)
        {
            await error.WriteLineAsync("obm: obm remote add has to be run in an interactive terminal", cancellationToken);
            return 1;
        }

        try
        {
            using var engine = await EngineClient.ConnectAsync(paths, cancellationToken);
            if (engine is null)
            {
                await error.WriteLineAsync("obm: the engine has to be running to set up a remote", cancellationToken);
                return 1;
            }

            var backends = (await engine.ListBackendsAsync(cancellationToken)).Backends;
            var backend = await prompts.ChooseAsync("What kind of remote is it?", backends, backend => $"{backend.Type}: {backend.Description}", cancellationToken);
            var started = await engine.SetupRemoteAsync(new SetupRemoteParams(backend.Type, id, Advanced: advanced), cancellationToken);
            var step = new SetupStep(started.Question, started.Remote);
            while (step.Question is { } question)
            {
                var answer = await AnswerAsync(question, prompts, cancellationToken);
                var answering = engine.AnswerSetupAsync(started.Id, answer, cancellationToken);
                step = Waiting(question, answer) is { } waiting ? await prompts.WaitAsync(waiting, answering) : await answering;
                if (SignedIn(question, step))
                {
                    prompts.Say("Signed in.");
                }
            }

            // 0 even when it couldn't start, because it's added, and obm status --json tells scripts how it's going
            var (said, isWarning) = Added(step.Remote!, DateTimeOffset.UtcNow, CultureInfo.CurrentCulture);
            if (isWarning)
            {
                prompts.SayAsWarning(said);
            }
            else
            {
                prompts.Say(said);
            }

            return 0;
        }
        catch (EngineException e)
        {
            await error.WriteLineAsync("obm: " + e.Message, cancellationToken);
            return 1;
        }
    }

    // The engine waits for it to start, though only so long
    internal static (string Said, bool IsWarning) Added(RemoteStatus remote, DateTimeOffset now, CultureInfo culture) => remote.State switch
    {
        RemoteState.Running => ($"Added and started remote \"{remote.Name}\".", false),
        RemoteState.Starting => ($"Added remote \"{remote.Name}\", but it's still starting. obm status shows when it's running.", false),
        _ => ($"Added remote \"{remote.Name}\", but it {CouldntStart(remote, now, culture)}", true),
    };

    internal static (string Said, bool IsWarning) Retried(RetryRemoteResult result, DateTimeOffset now, CultureInfo culture) => result.Remote switch
    {
        { State: RemoteState.Running } remote when result.WasRunning => ($"Remote \"{remote.Name}\" is already running.", false),
        { State: RemoteState.Running } remote => ($"Started remote \"{remote.Name}\".", false),
        { State: RemoteState.Starting } remote => ($"Remote \"{remote.Name}\" is still starting. obm status shows when it's running.", false),
        var remote => ($"Remote \"{remote.Name}\" {CouldntStart(remote, now, culture)}", true),
    };

    // Why, and what happens next
    private static string CouldntStart(RemoteStatus remote, DateTimeOffset now, CultureInfo culture) =>
        $"couldn't start because {remote.Message(culture)}." + remote.State switch
        {
            RemoteState.Retrying => string.Create(culture, $" It'll try again in {Status.SecondsToNextTry(remote, now)}s."),
            RemoteState.WaitingForSecrets => " It'll carry on once it's unlocked.",
            RemoteState.NeedsSetup => $" Set it up again with obm remote add --id {remote.Id}.",
            _ => "",
        };

    // rclone's in its own words, which are its help, and ours in words of our own
    internal static async Task<string> AnswerAsync(SetupQuestion question, Prompts prompts, CancellationToken cancellationToken)
    {
        if (question.Error is { } problem)
        {
            prompts.Error(problem);
        }

        switch (question.Name)
        {
            // The link's always given, because a browser said to have opened may not be one they can see, such as on
            // another screen
            case SetupQuestion.SignIn:
                var link = question.Link!.ToString();
                var opened = Browser.CanOpen(Environment.GetEnvironmentVariable) && Browser.TryOpen(link);
                prompts.Say(opened ? "Continue in your browser to sign in. If it didn't open, go to:" : "Couldn't open your browser. Open this link to sign in:");
                prompts.Say(link);
                return "";
            case SetupQuestion.SignInDone:
                return "";
            case SetupQuestion.RemoteName:
                return await prompts.AskAsync("Name", cancellationToken, question.Default, hint: "A name to tell this remote apart, such as Work OneDrive.");
            case SetupQuestion.Root:
                return await prompts.AskAsync(
                    "Folder, or empty for the whole remote:",
                    cancellationToken,
                    hint: "Open Backup Manager only uses this folder on the remote, and never touches anything outside it. "
                        + "All your backups go inside it, along with its own files.");
            // No to a near miss goes back to the folder question, to give the one meant
            case SetupQuestion.RootConfirm:
                var folder = question.Folder!;
                prompts.Say(Described(folder));
                if (folder.NearMiss is { } near)
                {
                    prompts.Warn($"Did you mean the existing folder \"{Named(near)}\"?");
                }

                // Such as with an S3 key kept to one bucket, where it's normal, so the default stays. Never for the
                // whole remote, because nothing above it is looked at
                if (folder.AboveUnlisted)
                {
                    prompts.Warn($"Couldn't check whether any folder above \"{Named(folder.Path)}\" has another remote's \".obm\" folder. If one does, choose a different folder.");
                }

                var confirm = folder.NearMiss is not null ? $"Create \"{Named(folder.Path)}\" anyway?"
                    : folder.Path.Length == 0 ? "Use the whole remote?"
                    : "Use this folder?";
                return await prompts.ConfirmAsync(confirm, question.Default == "yes", cancellationToken) ? "yes" : "no";
        }

        // Its first paragraph is the question, joined where rclone wraps it, and any after it help answer it
        var paragraphs = (question.Help.Length > 0 ? question.Help : question.Name).ReplaceLineEndings("\n").Split("\n\n", 2);
        var asked = string.Join(' ', paragraphs[0].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var hint = paragraphs.Length > 1 && paragraphs[1].Trim() is { Length: > 0 } rest ? rest : null;
        if (question.Choices.Count > 0)
        {
            // Not exclusive, they're only suggestions, such as OneDrive's drives, so another answer can be typed.
            // Started there when the default isn't one of them
            var choices = question.Exclusive ? question.Choices : [.. question.Choices, SomethingElse];
            // A choice is named by its help, such as a drive's name rather than its ID
            var chosen = await prompts.ChooseAsync(
                asked,
                choices,
                choice => choice.Help.Length > 0 ? choice.Help.ReplaceLineEndings(" ") : choice.Value,
                cancellationToken,
                choices.FirstOrDefault(choice => choice.Value == question.Default) ?? (question.Exclusive ? null : SomethingElse),
                hint);
            if (!ReferenceEquals(chosen, SomethingElse))
            {
                return chosen.Value;
            }
        }

        return question.IsPassword
            ? await prompts.AskSecretAsync(asked, cancellationToken, hint, canBeEmpty: !question.Required)
            : await prompts.AskAsync(asked, cancellationToken, question.Default.Length > 0 ? question.Default : null, hint, canBeEmpty: !question.Required);
    }

    private static readonly SetupChoice SomethingElse = new("", "Something else");

    // Only once rclone's past it, whether straight after the browser or once it's checked the account, because the
    // browser's part being over doesn't mean it worked
    internal static bool SignedIn(SetupQuestion answered, SetupStep next) =>
        answered.Name is SetupQuestion.SignIn or SetupQuestion.SignInDone && next.Question?.Name != SetupQuestion.SignInDone;

    // Only for the answers the engine takes a while over, because a spinner for the rest would just flicker
    private static string? Waiting(SetupQuestion question, string answer) => question.Name switch
    {
        // The engine only answers once they've signed in in their browser
        SetupQuestion.SignIn => "Waiting for you to finish signing in... (Ctrl+C to cancel)",
        // rclone carries on, such as listing a OneDrive's drives, which can take a while
        SetupQuestion.SignInDone => "Checking your account...",
        // It lists the folder on the remote, over the network
        SetupQuestion.Root => answer.Length > 0 ? $"Checking the folder \"{Named(answer)}\"..." : "Checking the remote...",
        // It's the last answer, and the engine waits for the remote to start
        SetupQuestion.RootConfirm when answer == "yes" => "Setting up the remote...",
        _ => null,
    };

    private static string Described(RootFolder folder)
    {
        var where = folder.Path.Length > 0 ? $"The folder \"{Named(folder.Path)}\"" : "The whole remote";
        var described = folder.State switch
        {
            RootFolderState.Missing => $"{where} doesn't exist yet, so it'll be created",
            RootFolderState.Empty => $"{where} is empty",
            // Named, so it's clear they're all it adds there
            _ => $"{where} isn't empty. Open Backup Manager will create its \".obm\" and \".obm-history\" folders next to your existing files",
        };
        return described + ".";
    }

    // Without the slash rclone ends a folder with, such as obm-e2e-test1/ or C:\Backups\, unless it's all there is,
    // such as / or C:\
    private static string Named(string path) =>
        path.TrimEnd('/', '\\') is { Length: > 0 } named && !named.EndsWith(':') ? named : path;

    // 1 when it couldn't start, because getting it running is what it's for
    public static async Task<int> RetryAsync(AppPaths paths, string id, Prompts prompts, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            using var engine = await EngineClient.ConnectAsync(paths, cancellationToken);
            if (engine is null)
            {
                await error.WriteLineAsync("obm: the engine isn't running. It tries every remote as it starts", cancellationToken);
                return 1;
            }

            var result = await prompts.WaitAsync($"Trying {id} again...", engine.RetryRemoteAsync(id, cancellationToken));
            var (said, isWarning) = Retried(result, DateTimeOffset.UtcNow, CultureInfo.CurrentCulture);
            if (isWarning)
            {
                prompts.SayAsWarning(said);
                return 1;
            }

            prompts.Say(said);
            return 0;
        }
        catch (EngineException e)
        {
            await error.WriteLineAsync("obm: " + e.Message, cancellationToken);
            return 1;
        }
    }
}
