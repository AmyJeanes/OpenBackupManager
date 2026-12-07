using System.Globalization;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli;

// obm remote: the remotes in config.toml, each with its own rclone
internal static class Remote
{
    // Through the engine, which asks the name, rclone's questions and then ours, and makes the id unless it's given.
    // The setup is the connection's, so quitting, such as with Ctrl+C, ends it
    public static async Task<int> AddAsync(EngineClient engine, string? id, bool advanced, Prompts prompts, CancellationToken cancellationToken)
    {
        if (!await StoreChoice.EnsureAsync(
                (await engine.StatusAsync(cancellationToken)).Secrets,
                async ct => await engine.CheckSecretStoresAsync(ct),
                engine.MigrateSecretsAsync,
                OperatingSystem.IsLinux() && SystemdService.Lingering,
                prompts,
                cancellationToken))
        {
            return 1;
        }

        var backends = (await engine.ListBackendsAsync(cancellationToken)).Backends;
        BackendInfo? backend = null;
        SetupStep? step = null;
        Task? cancelling = null;
        var reset = false;
        while (step is null)
        {
            // Before its answer, which going back takes too, as it's asked again, so the screen doesn't fill
            var chosen = prompts.Here();
            backend = await ChooseTypeAsync(backends, backend, prompts, cancellationToken);
            Describe(backend, prompts);
            if (Warnings(backend).Count > 0 && !await SureAsync(backend, prompts, cancellationToken))
            {
                prompts.Erase(chosen);
                continue;
            }

            var start = new SetupRemoteParams(backend.Type, id, StartAfresh: reset, Advanced: advanced);
            try
            {
                (step, cancelling) = await SetUpAsync(engine, start, cancelling, prompts, cancellationToken);
            }
            catch (EngineException e) when (e.Problem == EngineProblem.NoConfigPassword)
            {
                switch (await ResetAsync(e.Message, prompts, cancellationToken))
                {
                    case false:
                        prompts.Say("Nothing was added. Once the password's back, `obm remote retry` reconnects each remote, or restart the engine");
                        return 1;
                    case null:
                        prompts.Erase(chosen);
                        continue;
                }

                reset = true;
                (step, cancelling) = await SetUpAsync(engine, start with { StartAfresh = true }, cancelling, prompts, cancellationToken);
            }

            if (step is null)
            {
                prompts.Erase(chosen);
            }
        }

        // 0 even when it couldn't start, because it's added, and obm remote list --json tells scripts how it's going
        var (said, isWarning) = Added(step.Remote!, DateTimeOffset.UtcNow, CultureInfo.CurrentCulture);
        if (reset)
        {
            var remotes = (await engine.ListRemotesAsync(cancellationToken)).Remotes.Select(remote => remote.Status);
            said += SetUpAgain([.. remotes.Where(remote => remote.State == RemoteState.NeedsSetup && remote.Id != step.Remote!.Id)]);
        }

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

    // All in one list, so typing searches every type at once, the Optimised ones under their heading first. Starting on
    // the one chosen before going back to it
    internal static Task<BackendInfo> ChooseTypeAsync(
        IReadOnlyList<BackendInfo> backends, BackendInfo? before, Prompts prompts, CancellationToken cancellationToken)
    {
        ChoiceGroup<BackendInfo>[] groups =
        [
            new(OptimisedHeading, [.. backends.Where(backend => backend.Optimised)]),
            new(SupportedHeading, [.. backends.Where(backend => !backend.Optimised)]),
        ];
        return prompts.ChooseInGroupsAsync(
            "What type of remote is it?",
            [.. groups.Where(group => group.Choices.Count > 0)],
            backend => backend.Title ?? backend.Name,
            cancellationToken,
            before,
            "All remotes are powered by rclone, with some optimised for a smoother experience out of the box",
            note: Noted);
    }

    // Not among the types, and never chosen
    private static readonly BackendInfo OptimisedHeading = new("", "Optimised for Open Backup Manager", Optimised: true, 0, new Uri("https://rclone.org/"));

    private static readonly BackendInfo SupportedHeading = new("", "Supported", Optimised: false, 0, new Uri("https://rclone.org/"));

    // Quick setup says which group it's in once its heading's scrolled away, as searching does. Otherwise, that it has
    // warnings, which its details say once it's chosen. Experimental's apart, because it's a risk rather than something
    // it can't do
    private static string? Noted(BackendInfo backend)
    {
        string?[] notes =
        [
            backend.Optimised ? "quick setup" : null,
            backend.CanSync && backend.CanVersion ? null : "limited features",
            backend.Tier >= Experimental ? "experimental" : null,
        ];
        return string.Join(", ", notes.OfType<string>()) is { Length: > 0 } noted ? noted : null;
    }

    // rclone's tier names, as on rclone.org/tiers
    private static readonly string[] Tiers = ["", "Core", "Stable", "Supported", "Experimental"];

    private const int Experimental = 4;

    // What's the same for every type, then what it can't do or what's risky, each apart, so none is missed
    internal static void Describe(BackendInfo backend, Prompts prompts)
    {
        prompts.Say("");
        prompts.Details(
        [
            ("Remote type", backend.Title ?? backend.Name),
            .. backend.Description is { } description ? [("Description", description)] : Array.Empty<(string, string)>(),
            ("App support", backend.Optimised ? "Optimised" : "Supported"),
            ("Rclone support", $"Tier {backend.Tier}, {Tiers[backend.Tier]} ({backend.Docs})"),
        ]);
        foreach (var warning in Warnings(backend))
        {
            prompts.Say("");
            prompts.Warn(warning);
        }

        prompts.Say("");
    }

    internal static IReadOnlyList<string> Warnings(BackendInfo backend) =>
    [
        .. backend.CanSync ? Array.Empty<string>() : ["This remote cannot two-way sync, only one-way backup and mirror"],
        .. backend.CanVersion ? Array.Empty<string>() : ["File versioning isn't recommended on this remote"],
        .. backend.Tier >= Experimental ? ["This remote is experimental in rclone"] : Array.Empty<string>(),
    ];

    // Once there's a warning, so Enter through setup doesn't pass it unread. Yes when it only does less, but no when
    // it's experimental, which is a risk. Esc goes back too
    internal static async Task<bool> SureAsync(BackendInfo backend, Prompts prompts, CancellationToken cancellationToken)
    {
        prompts.Tip("Press Esc to go back to the question before");
        prompts.EscGoesBack = true;
        try
        {
            return await prompts.ConfirmAsync($"Set up {backend.Title ?? backend.Name} anyway?", backend.Tier < Experimental, cancellationToken);
        }
        catch (GoingBackException)
        {
            return false;
        }
        finally
        {
            prompts.EscGoesBack = false;
        }
    }

    // When the password for the other remotes' connection details is gone, as only a new one lets this one be set up.
    // No by default, because bringing the store back keeps them. Null for Esc, back to the type, as every type's asked
    internal static async Task<bool?> ResetAsync(string refused, Prompts prompts, CancellationToken cancellationToken)
    {
        prompts.Error(refused);
        prompts.Say("");
        prompts.Warn("Resetting deletes their connection details, and each is set up again with `obm remote add --id <id>`, signing in again");
        prompts.Say("");
        prompts.Say("Your backups stay on the remotes as they are. To keep the connection details, bring back the store the password was in "
            + $"instead: {AppLinks.Guide("files/#lost-config-password")}");
        prompts.Tip("Press Esc to go back to the question before");
        prompts.EscGoesBack = true;
        try
        {
            return await prompts.ConfirmAsync("Reset your remotes' connection details?", false, cancellationToken);
        }
        catch (GoingBackException)
        {
            return null;
        }
        finally
        {
            prompts.EscGoesBack = false;
        }
    }

    // After resetting, the ones whose connection details were deleted, and any others that needed it already
    internal static string SetUpAgain(IReadOnlyList<RemoteStatus> remotes) => remotes switch
    {
        [] => "",
        [var only] => $". Set up {only.Name} again with `obm remote add --id {only.Id}`",
        _ => $". Set up {string.Join(", ", remotes.Select(remote => remote.Name).SkipLast(1))} and {remotes[^1].Name} again with `obm remote add --id <id>`",
    };

    // The last step, or none when its first question goes back. That's to the type of remote, which is ours to ask, so
    // the setup's cancelled, and another's started once it's chosen again. Cancelling stops its rclone, which takes a
    // moment, so it's left going while the kind's chosen again, and the next waits for it
    private static async Task<(SetupStep? Done, Task? Cancelling)> SetUpAsync(
        EngineClient engine, SetupRemoteParams start, Task? cancelling, Prompts prompts, CancellationToken cancellationToken)
    {
        var started = await prompts.WaitAsync("Starting the setup...", StartAsync(), after: TimeSpan.FromMilliseconds(250));
        var step = new SetupStep(started.Question, started.Remote);
        var root = new RootPicker((path, listing) => engine.ListFoldersAsync(started.Id, path, listing));
        while (step.Question is { } question)
        {
            var first = !question.CanGoBack && question.Name != SetupQuestion.SignInDone;
            var asked = first ? question with { CanGoBack = true } : question;
            SetupStep? next = null;
            if (await AnswerAsync(asked, prompts, cancellationToken, root) is { } answer)
            {
                // Named as the engine names it, for the top of its folders
                if (question.Name == SetupQuestion.RemoteName)
                {
                    root.Name = answer.Trim() is { Length: > 0 } named ? named : question.Default;
                }

                next = asked is { Name: SetupQuestion.SignIn, CanGoBack: true } ? await SignedInOrBackAsync(engine, started.Id, prompts, cancellationToken)
                    : Waiting(asked, answer) is { } waiting ? await prompts.WaitAsync(waiting, engine.AnswerSetupAsync(started.Id, answer, cancellationToken))
                    : await engine.AnswerSetupAsync(started.Id, answer, cancellationToken);
            }

            if (next is null && first)
            {
                return (null, engine.CancelSetupAsync(started.Id, cancellationToken));
            }

            if (next is null)
            {
                step = await engine.BackSetupAsync(started.Id, cancellationToken);
                continue;
            }

            if (SignedIn(question, next))
            {
                prompts.Say("Signed in");
            }

            step = next;
        }

        return (step, null);

        async Task<SetupRemoteResult> StartAsync()
        {
            if (cancelling is not null)
            {
                await cancelling;
            }

            return await engine.SetupRemoteAsync(start, cancellationToken);
        }
    }

    // The engine waits for it to start, though only so long
    internal static (string Said, bool IsWarning) Added(RemoteStatus remote, DateTimeOffset now, CultureInfo culture) => remote.State switch
    {
        RemoteState.Running => ($"Added and started remote \"{remote.Name}\"", false),
        RemoteState.Starting => ($"Added remote \"{remote.Name}\", but it's still starting. `obm remote list` shows when it's running", false),
        _ => ($"Added remote \"{remote.Name}\", but it {CouldntStart(remote, now, culture)}", true),
    };

    internal static (string Said, bool IsWarning) Retried(RetryRemoteResult result, DateTimeOffset now, CultureInfo culture) => result.Remote switch
    {
        { State: RemoteState.Running } remote when result.WasRunning => ($"Remote \"{remote.Name}\" is already running", false),
        { State: RemoteState.Running } remote => ($"Started remote \"{remote.Name}\"", false),
        { State: RemoteState.Starting } remote => ($"Remote \"{remote.Name}\" is still starting. `obm remote list` shows when it's running", false),
        var remote => ($"Remote \"{remote.Name}\" {CouldntStart(remote, now, culture)}", true),
    };

    // Why, and what happens next
    private static string CouldntStart(RemoteStatus remote, DateTimeOffset now, CultureInfo culture) =>
        $"couldn't start because {remote.Message(culture)}" + remote.State switch
        {
            RemoteState.Retrying => string.Create(culture, $". It'll try again in {Status.SecondsToNextTry(remote, now)}s"),
            RemoteState.WaitingForSecrets => ". It'll carry on once it's unlocked",
            RemoteState.NeedsSetup => $". Set it up again with `obm remote add --id {remote.Id}`",
            _ => "",
        };

    // Null when Esc stops waiting, to go back, which stops the sign-in. One that finishes as Esc is pressed is kept
    private static async Task<SetupStep?> SignedInOrBackAsync(EngineClient engine, string id, Prompts prompts, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var answering = engine.AnswerSetupAsync(id, "", waiting.Token);
        var esc = prompts.WaitForEscAsync(waiting.Token);
        await prompts.WaitAsync("Waiting for you to finish signing in... (Esc to go back, Ctrl+C to cancel)", Task.WhenAny(answering, esc));
        await waiting.CancelAsync();
        try
        {
            await esc;
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            return await answering;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // Null to go back, with Esc, where it can. How is said once, before the first that can. The root's asked through
    // root, which lists the remote's folders, or else it's typed
    internal static async Task<string?> AnswerAsync(
        SetupQuestion question, Prompts prompts, CancellationToken cancellationToken, RootPicker? root = null, Func<string, string?>? environment = null)
    {
        if (question.CanGoBack)
        {
            prompts.Tip("Press Esc to go back to the question before");
        }

        prompts.EscGoesBack = question.CanGoBack;
        try
        {
            return await AskAsync(question, prompts, root ?? new RootPicker(null), environment ?? Environment.GetEnvironmentVariable, cancellationToken);
        }
        catch (GoingBackException)
        {
            return null;
        }
        finally
        {
            prompts.EscGoesBack = false;
        }
    }

    // rclone's in its own words, which are its help, and ours in words of our own. An answer from before going back is
    // typed in, or chosen, to keep with Enter
    private static async Task<string?> AskAsync(
        SetupQuestion question, Prompts prompts, RootPicker root, Func<string, string?> environment, CancellationToken cancellationToken)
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
                var opened = Browser.CanOpen(environment) && Browser.TryOpen(link);
                prompts.Say(opened ? "Continue in your browser to sign in. If it didn't open, go to:" : "Couldn't open your browser. Open this link to sign in:");
                prompts.SayToCopy(link);
                return "";
            case SetupQuestion.SignInDone:
                return "";
            case SetupQuestion.RemoteName:
                return await prompts.AskAsync(
                    "Name",
                    cancellationToken,
                    question.Default,
                    hint: "A name to tell this remote apart, such as Personal or Work. You can change it any time",
                    typed: Typed(question));
            case SetupQuestion.Root:
                return await root.AskAsync(question, prompts, cancellationToken);
            // No to a near miss goes back to the folder question, to give the one meant
            case SetupQuestion.RootConfirm:
                return await root.ConfirmAsync(question, prompts, cancellationToken);
        }

        // Its first paragraph is the question, joined where rclone wraps it, and any after it help answer it
        var paragraphs = (question.Help.Length > 0 ? question.Help : question.Name).ReplaceLineEndings("\n").Split("\n\n", 2);
        var asked = string.Join(' ', paragraphs[0].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var hint = paragraphs.Length > 1 && paragraphs[1].Trim() is { Length: > 0 } rest ? rest : null;
        if (question.Choices.Count > 0)
        {
            // Not exclusive, they're only suggestions, such as OneDrive's drives, so another answer can be typed.
            // Started there when the answer from before, or the default, isn't one of them
            var choices = question.Exclusive ? question.Choices : [.. question.Choices, SomethingElse];
            // Signing in on another device first, where a browser can't be opened here, such as over SSH
            var start = question.Previous ?? (question.Name == BrowserHere && !Browser.CanOpen(environment) ? "false" : question.Default);
            // A choice is named by its help, such as a drive's name rather than its ID
            var chosen = await prompts.ChooseAsync(
                asked,
                choices,
                choice => choice.Help.Length > 0 ? choice.Help.ReplaceLineEndings(" ") : choice.Value,
                cancellationToken,
                choices.FirstOrDefault(choice => choice.Value == start) ?? (question.Exclusive ? null : SomethingElse),
                hint,
                question.CanGoBack ? GoBack : null);
            if (ReferenceEquals(chosen, GoBack))
            {
                return null;
            }

            if (!ReferenceEquals(chosen, SomethingElse))
            {
                return chosen.Value;
            }
        }

        return question.IsPassword
            ? await prompts.AskSecretAsync(asked, cancellationToken, hint, canBeEmpty: !question.Required)
            : await prompts.AskAsync(
                asked, cancellationToken, question.Default.Length > 0 ? question.Default : null, hint, canBeEmpty: !question.Required, typed: Typed(question));
    }

    // Not the default, which Enter gives anyway, and which can be long enough to wrap, where Backspace can't reach
    private static string? Typed(SetupQuestion question) => question.Previous != question.Default ? question.Previous : null;

    private static readonly SetupChoice SomethingElse = new("", "Something else");

    // rclone's, for every type that signs in in a browser
    private const string BrowserHere = "config_is_local";

    // What Esc chooses, not among the choices
    private static readonly SetupChoice GoBack = new("", "Back");

    // Only once rclone's past it, whether straight after the browser or once it's checked the account, because the
    // browser's part being over doesn't mean it worked. Not when it's asked again with why it didn't
    internal static bool SignedIn(SetupQuestion answered, SetupStep next) =>
        answered.Name is SetupQuestion.SignIn or SetupQuestion.SignInDone && next.Question is not { Name: SetupQuestion.SignInDone } and not { Error: not null };

    // Only for the answers the engine takes a while over, because a spinner for the rest would just flicker
    private static string? Waiting(SetupQuestion question, string answer) => question.Name switch
    {
        // rclone carries on, such as listing a OneDrive's drives, which can take a while
        SetupQuestion.SignInDone => "Checking your account...",
        // It lists the folder on the remote, over the network
        SetupQuestion.Root => answer.Length > 0 ? $"Checking the folder \"{Named(answer)}\"..." : "Checking the remote...",
        // It's the last answer, and the engine waits for the remote to start
        SetupQuestion.RootConfirm when answer == "yes" => "Setting up the remote...",
        _ => null,
    };

    // Without the slash rclone ends a folder with, such as obm-e2e-test1/ or C:\Backups\, unless it's all there is,
    // such as / or C:\
    internal static string Named(string path) =>
        path.TrimEnd('/', '\\') is { Length: > 0 } named && !named.EndsWith(':') ? named : path;

    public static async Task<int> ListAsync(EngineClient engine, bool json, TextWriter output, CancellationToken cancellationToken)
    {
        var listed = await engine.ListRemotesAsync(cancellationToken);
        if (json)
        {
            output.WriteLine(Json.Format(listed, ProtocolJson.Default.ListRemotesResult));
            return 0;
        }

        // Only when there's a type to name, because the engine starts an rclone to list them the first time
        var names = listed.Remotes.Any(remote => remote.Type is not null)
            ? (await engine.ListBackendsAsync(cancellationToken)).Backends.ToDictionary(backend => backend.Type, backend => backend.Name)
            : [];
        foreach (var line in Listed(listed.Remotes, names, DateTimeOffset.UtcNow, CultureInfo.CurrentUICulture))
        {
            output.WriteLine(line);
        }

        return 0;
    }

    // Each type by its backend's name, or as rclone names it when obm doesn't offer it, such as crypt
    internal static IEnumerable<string> Listed(
        IReadOnlyList<RemoteInfo> remotes, IReadOnlyDictionary<string, string> names, DateTimeOffset now, CultureInfo culture)
    {
        if (remotes.Count == 0)
        {
            return [NoRemotes];
        }

        var blocks = remotes.SelectMany(remote => (string[])
        [
            $"{remote.Name} ({remote.Id})",
            "  Type: " + (remote.Type is { } type ? names.GetValueOrDefault(type, type) : "(unknown until started)"),
            "  Folder: " + (remote.Root.Length > 0 ? Named(remote.Root) : "the whole remote"),
            "  State: " + Status.State(remote.Status, now, culture),
            "",
        ]);
        var hints = Status.Hints([.. remotes.Select(remote => remote.Status)]).ToList();
        return hints.Count > 0 ? [.. blocks, .. hints] : blocks.SkipLast(1);
    }

    private const string NoRemotes = "No remotes yet. Add one with `obm remote add`";

    // 1 when it couldn't start, because getting it running is what it's for. Without an id, it's chosen from those
    // that aren't running or starting
    public static async Task<int> RetryAsync(EngineClient engine, string? id, Prompts prompts, TextWriter error, CancellationToken cancellationToken)
    {
        if (id is null)
        {
            if (!prompts.CanAsk)
            {
                error.WriteLine("obm: " + Prompts.RequiredWhenNotInteractive("<id>"));
                return 1;
            }

            var remotes = (await engine.ListRemotesAsync(cancellationToken)).Remotes;
            var stopped = remotes.Where(remote => remote.Status.State is not (RemoteState.Running or RemoteState.Starting)).ToList();
            if (remotes.Count == 0 || stopped.Count == 0)
            {
                prompts.Say(remotes.Count == 0 ? NoRemotes : "Every remote is running or starting, so there's nothing to retry");
                return 0;
            }

            if (await ChooseAsync("Which remote should be retried?", stopped, prompts, cancellationToken) is not { } chosen)
            {
                prompts.Say("Nothing was retried");
                return 1;
            }

            id = chosen.Id;
        }

        var result = await prompts.WaitAsync("Retrying the remote...", engine.RetryRemoteAsync(id, cancellationToken));
        var (said, isWarning) = Retried(result, DateTimeOffset.UtcNow, CultureInfo.CurrentCulture);
        if (isWarning)
        {
            prompts.SayAsWarning(said);
            return 1;
        }

        prompts.Say(said);
        return 0;
    }

    // The engine tries every remote as it starts
    public const string NothingToRetry = "the engine isn't running, so there's nothing to retry";

    // The engine takes it out of config.toml, stops its rclone and deletes its connection details and cache. What's
    // on the remote stays. 1 when its connection details couldn't be deleted, because they hold its secrets
    public static async Task<int> RemoveAsync(EngineClient engine, string? id, bool yes, Prompts prompts, TextWriter error, CancellationToken cancellationToken)
    {
        if (!prompts.CanAsk && (id is null || !yes))
        {
            error.WriteLine("obm: " + Prompts.RequiredWhenNotInteractive(id is null ? "<id>" : "--yes"));
            return 1;
        }

        // Before it's asked, rather than refused once it's confirmed
        if ((await engine.StatusAsync(cancellationToken)).ConfigProblems.FirstOrDefault(problem => problem.IsError) is { } problem)
        {
            error.WriteLine($"obm: `config.toml` has to be fixed first: {problem}");
            return 1;
        }

        var remotes = (await engine.ListRemotesAsync(cancellationToken)).Remotes;
        RemoteInfo? remote;
        if (id is not null)
        {
            remote = remotes.FirstOrDefault(remote => remote.Id == id);
            if (remote is null)
            {
                error.WriteLine($"obm: There's no remote called {id}");
                return 1;
            }
        }
        else if (remotes.Count == 0)
        {
            prompts.Say(NoRemotes);
            return 0;
        }
        else if ((remote = await ChooseAsync("Which remote should be removed?", remotes, prompts, cancellationToken)) is null)
        {
            prompts.Say("Nothing was removed");
            return 1;
        }

        if (!yes)
        {
            prompts.Say("The remote will be removed from this device. Any backups on it won't be deleted");
            if (!await prompts.ConfirmOrEscAsync($"Remove remote \"{remote.Name}\" ({remote.Id})?", cancellationToken))
            {
                prompts.Say("Nothing was removed");
                return 1;
            }
        }

        var result = await prompts.WaitAsync("Removing the remote...", engine.RemoveRemoteAsync(remote.Id, cancellationToken));
        if (result.ConfigNotDeleted is { } reason)
        {
            prompts.SayAsWarning(
                $"Removed remote \"{remote.Name}\", but its connection details are still on this device: {reason}. The engine tries deleting them again when it next starts");
            return 1;
        }

        prompts.Say($"Removed remote \"{remote.Name}\"");
        return 0;
    }

    // Null for Esc, which is how to choose none
    private static async Task<RemoteInfo?> ChooseAsync(string question, IReadOnlyList<RemoteInfo> remotes, Prompts prompts, CancellationToken cancellationToken)
    {
        // For the plain question, which has no picker for Esc to cancel
        prompts.EscGoesBack = true;
        try
        {
            var chosen = await prompts.ChooseAsync(question, remotes, remote => $"{remote.Name} ({remote.Id})", cancellationToken, back: NoRemote, alias: remote => remote.Id);
            return ReferenceEquals(chosen, NoRemote) ? null : chosen;
        }
        catch (GoingBackException)
        {
            return null;
        }
        finally
        {
            prompts.EscGoesBack = false;
        }
    }

    // What Esc chooses, not among the remotes
    private static readonly RemoteInfo NoRemote = new("", "", "", new RemoteStatus("", "", RemoteState.Stopped));
}
