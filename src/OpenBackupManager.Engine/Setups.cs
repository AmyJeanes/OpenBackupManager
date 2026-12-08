using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Configuration;
using OpenBackupManager.Core.Protocol;
using OpenBackupManager.Rclone;
using SetupChoice = OpenBackupManager.Core.Protocol.SetupChoice;
using SetupQuestion = OpenBackupManager.Core.Protocol.SetupQuestion;

namespace OpenBackupManager.Engine;

// Sets remotes up through rclone's own questions, each with an rcd of its own while it lasts. It writes a copy of the
// remote's config. The copy replaces its own only once it's set up, so one stopped part way, or one being set up
// again, leaves what was there. A new one is added to config.toml last, which starts its own rcd
internal sealed partial class Setups(
    AppPaths paths, ConfigWatcher config, RcloneConfig rcloneConfig, Remotes remotes, IServiceProvider services, ILogger<Setups> logger)
{
    // The account's section in the remote's config, named the way crypt over it would be [crypt]
    internal const string Section = "remote";

    private readonly HashSet<string> _settingUp = [];

    // The longest id made from a type, so a number such as -999 still fits
    private const int LongestStem = 28;

    // Longer is a sentence rather than a name, such as S3's list of the providers it covers
    private const int LongestName = 30;

    // Its first question is in Question, which is null when nothing needed asking
    public async Task<Setup> StartAsync(SetupRemoteParams start, CancellationToken cancellationToken)
    {
        // As a typed one is, so a blank one is asked for rather than refused once it's all set up
        start = start with { Name = start.Name?.Trim() is { Length: > 0 } name ? name : null };
        if (start.Id is { } given)
        {
            if (!RemoteSettings.IsValidId(given))
            {
                throw new EngineException("It can't be set up: " + new ConfigProblem(0, ConfigProblemKind.RemoteIdNotValid, IsError: true, given).Message(CultureInfo.InvariantCulture));
            }

            if (remotes.Status().FirstOrDefault(remote => remote.Id == given) is { State: not RemoteState.NeedsSetup })
            {
                throw new EngineException($"{given} is already set up. To set it up again, take it out of `config.toml` first");
            }
        }

        // Or it couldn't be added once it's set up
        if (config.Result.HasErrors)
        {
            throw new EngineException($"`config.toml` has to be fixed first: {config.Result.Problems.First(p => p.IsError)}");
        }

        string id;
        lock (_settingUp)
        {
            id = start.Id ?? FreeId(start.Type);
            if (!_settingUp.Add(id))
            {
                throw new EngineException($"{id} is already being set up");
            }
        }

        var options = remotes.Options(id, setup: true);
        Rcd? rcd = null;
        Setup? setup = null;
        try
        {
            // One just removed still has files to delete, and this one would share its cache
            await remotes.LeftAsync(id).WaitAsync(cancellationToken);
            var password = await RcloneAsync(id, () => rcloneConfig.PasswordForSetupAsync(id, start.StartAfresh, cancellationToken));
            // Checked again, as a new password deletes their configs, so it's no longer the password they need. Not
            // this one, which finishing starts again
            foreach (var other in remotes.Status().Where(remote => remote is { State: RemoteState.NeedsSetup, Reason: RemoteReason.NoPassword } && remote.Id != id))
            {
                remotes.Retry(other.Id);
            }

            rcd = await RcloneAsync(id, async () =>
            {
                RunFolder.Create(paths);
                PrivateFiles.CreateFolder(Path.GetDirectoryName(options.Config)!);
                PrivateFiles.CreateFolder(Path.GetDirectoryName(options.LogFile)!);
                // Left by an engine that stopped in the middle of one
                File.Delete(options.Config);
                var started = await Rcd.StartAsync(options, cancellationToken);
                try
                {
                    // Before anything's written, because without it rclone writes the config in plain text
                    await started.Client.UnlockConfigAsync(password.Reveal(), cancellationToken);
                }
                catch
                {
                    await started.DisposeAsync();
                    throw;
                }

                return started;
            });

            LogSettingUp(id, start.Type);
            // Ours, in order. One set up again keeps its root
            var folders = new RemoteFolders(rcd.Client, Section + ":", fullPathsOnly: start.Type == "local");
            var root = config.Config.Remotes.FirstOrDefault(remote => remote.Id == id)?.Root;
            var isNew = root is null;
            var choices = new SetupChoices { Root = root };
            OwnQuestion[] own = isNew ? [new RootQuestion(folders, choices), new RootConfirmQuestion(folders, choices)] : [];
            var preset = Preset.For(start.Type);
            var typeName = await RcloneAsync(id, () => TypeNameAsync(id, rcd.Client, start.Type, preset, cancellationToken));
            setup = new Setup(
                this,
                id,
                start,
                // Advanced asks what the preset would answer, so its answers are only the defaults
                new RemoteSetup(rcd.Client, Section, SignInPage.With(Preset.Answer(start.Advanced ? null : preset, start.Parameters), typeName), start.Advanced),
                preset,
                services.GetKeyedService<IPresetHook>(start.Type),
                own,
                choices,
                folders,
                rcd,
                options.Config);
            if (isNew && start.Name is null)
            {
                setup.AskName(Numbered(typeName, config.Config.Remotes.Select(remote => remote.Name)));
            }
            else
            {
                await setup.StartRcloneAsync(cancellationToken);
            }

            return setup;
        }
        catch
        {
            if (setup is not null)
            {
                await setup.DisposeAsync();
            }
            else if (rcd is not null)
            {
                await EndAsync(id, rcd, options.Config);
            }
            else
            {
                Release(id);
            }

            throw;
        }
    }

    // Takes it out of config.toml, and Remotes then stops it and deletes its files. Not while it's being set up again,
    // which would put it back as it finishes
    internal void Remove(string id)
    {
        lock (_settingUp)
        {
            if (_settingUp.Contains(id))
            {
                throw new EngineException($"{id} is being set up. Finish or cancel that first");
            }

            try
            {
                config.Remove("remotes", "id", id);
            }
            catch (Exception e) when (e is ConfigException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw new EngineException($"{id} wasn't removed because changing `config.toml` failed: {e.Message.TrimEnd('.')}", e);
            }
        }
    }

    // The type, numbered from 2 when that's taken, such as onedrive-2. Under the lock. Not one whose rclone config is
    // still there, such as while config.toml can't be relied on to list them all, because finishing would replace it
    private string FreeId(string type)
    {
        var taken = config.Config.Remotes.Select(remote => remote.Id).Concat(_settingUp).ToHashSet();
        var stem = IdStem(type);
        return Enumerable.Range(1, int.MaxValue - 1).Select(n => n == 1 ? stem : $"{stem}-{n}")
            .First(id => !taken.Contains(id) && !File.Exists(rcloneConfig.FileFor(id)));
    }

    // rclone's types are already lowercase letters and digits, but one that isn't still makes an id
    internal static string IdStem(string type)
    {
        var stem = NotInAnId().Replace(type.ToLowerInvariant(), "-").Trim('-');
        stem = stem[..Math.Min(stem.Length, LongestStem)].TrimEnd('-');
        return RemoteSettings.IsValidId(stem) ? stem : "remote";
    }

    // The preset's, rclone's description when it's short enough to be a name, such as Google Drive, or else the type.
    // A new remote's suggested name, numbered when it's taken, and what the sign-in page says it signed in to. A type
    // rclone doesn't have is refused here, before the name's asked, because rclone's own questions only start once
    // it's answered
    private static async Task<string> TypeNameAsync(string id, RcClient client, string type, Preset? preset, CancellationToken cancellationToken)
    {
        if (preset?.Name is { } name)
        {
            return name;
        }

        var provider = (await client.ProvidersAsync(cancellationToken)).Providers.FirstOrDefault(provider => provider.Prefix == type)
            ?? throw new EngineException($"{id} couldn't be set up because rclone has no backend called {type}");
        return provider.Description is { Length: > 0 and <= LongestName } description ? description : type;
    }

    internal static string Numbered(string name, IEnumerable<string> names)
    {
        var taken = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Enumerable.Range(1, int.MaxValue - 1).Select(n => n == 1 ? name : $"{name} {n}").First(named => !taken.Contains(named));
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInAnId();

    // A step's failure: rclone's and the engine's own both say what's wrong
    internal static async Task<T> RcloneAsync<T>(string id, Func<Task<T>> step)
    {
        try
        {
            return await step();
        }
        catch (Exception e) when (e is RcloneException or HttpRequestException or IOException or UnauthorizedAccessException or Win32Exception
            or InvalidOperationException)
        {
            throw new EngineException($"{id} couldn't be set up: {e.Message}", e);
        }
    }

    // Once the copy is in place, so the rcd config.toml starts finds it
    internal async Task FinishAsync(Setup setup, Rcd rcd, string copy)
    {
        var id = setup.Id;
        try
        {
            // So nothing writes it once it's moved
            await rcd.DisposeAsync();
            var file = rcloneConfig.FileFor(id);
            await RcloneAsync(id, () =>
            {
                File.Move(copy, file, overwrite: true);
                return Task.FromResult(true);
            });

            if (config.Config.Remotes.Any(remote => remote.Id == id))
            {
                remotes.Retry(id);
            }
            else
            {
                try
                {
                    config.Add("remotes", [("id", id), ("name", setup.Name), ("root", setup.Root)]);
                }
                catch (Exception e) when (e is ConfigException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    File.Delete(file);
                    throw new EngineException($"{id} wasn't set up because adding it to `config.toml` failed: {e.Message.TrimEnd('.')}. Once that's fixed, set it up again", e);
                }
            }

            LogSetUp(id);
        }
        finally
        {
            Release(id);
        }
    }

    // Leaving the remote's own config as it was
    internal async Task EndAsync(string id, Rcd rcd, string copy)
    {
        try
        {
            await rcd.DisposeAsync();
            File.Delete(copy);
        }
        // Deleted as the next setup of it starts
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            Release(id);
        }
    }

    private void Release(string id)
    {
        lock (_settingUp)
        {
            _settingUp.Remove(id);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Setting up remote {Id}, of type {Type}")]
    private partial void LogSettingUp(string id, string type);

    [LoggerMessage(Level = LogLevel.Information, Message = "Set up remote {Id}")]
    private partial void LogSetUp(string id);

    // Not the answer, such as which OneDrive, whose name can name the person, and logs go with bug reports
    [LoggerMessage(Level = LogLevel.Information, Message = "Remote {Id}'s {Question} was answered by its preset")]
    internal partial void LogHookAnswered(string id, string question);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Remote {Id}'s {Question} is asked, because {Why}")]
    internal partial void LogHookAsked(string id, string question, string why);
}

// One remote's setup, which belongs to the connection that started it, and ends with it: rclone's questions, then
// our own
internal sealed partial class Setup(
    Setups setups,
    string id,
    SetupRemoteParams start,
    RemoteSetup remoteSetup,
    Preset? preset,
    IPresetHook? hook,
    IReadOnlyList<OwnQuestion> own,
    SetupChoices choices,
    RemoteFolders folders,
    Rcd rcd,
    string copy) : IAsyncDisposable
{
    // How often it looks whether rclone's step is waiting for a sign-in, because rclone doesn't say
    private static readonly TimeSpan SignInCheck = TimeSpan.FromMilliseconds(100);

    // rclone's, for a sign-in pasted from rclone authorize on another device
    private const string PastedSignIn = "config_token";

    // Such as one of the lines around it, only part of it, or the command's own options, and in place of rclone's when
    // it can't read what's pasted
    internal const string NotPasted = "Couldn't sign in with that. Paste the whole line between the arrows, and nothing else";

    // What's been answered, latest on top, each with the way back to asking it
    private readonly Stack<Given> _given = new();

    // Answers gone back over, by question, offered again if their questions are
    private readonly Dictionary<string, string> _taken = [];

    private bool _ended;

    // rclone's latest, which may still be going, and where it started, to take again to sign in again
    private Task<Rclone.SetupQuestion?>? _step;
    private RemoteSetup.Point? _stepFrom;
    private Func<RemoteSetup, CancellationToken, Task<Rclone.SetupQuestion?>>? _stepTaken;

    // Cancelled to stop it, because rclone's step can outlast the client's call, such as one waiting for a sign-in
    private CancellationTokenSource? _stepping;

    // Once rclone's questions are done, because only then can it reach the remote
    private bool _signedIn;

    // Which of our own it's at
    private int _own;

    public string Id => id;

    public string? Name { get; private set; } = start.Name;

    public string? Root => choices.Root;

    // Null once it's set up. Not back from SignInDone, because rclone's busy with the sign-in by then
    public SetupQuestion? Question
    {
        get => field is null ? null : field with { CanGoBack = _given.Count > 0 && field.Name != SetupQuestion.SignInDone };
        private set;
    }

    public Task AnswerAsync(string answer, CancellationToken cancellationToken) =>
        Question?.Name == SetupQuestion.RemoteName ? NamedAsync(answer, cancellationToken)
        : Question?.Name == SetupQuestion.SignIn ? SignedInAsync(cancellationToken)
        : Question?.Name == SetupQuestion.SignInDone ? RcloneDoneAsync(cancellationToken)
        : _signedIn ? AnswerOwnAsync(answer, cancellationToken)
        : AnswerRcloneAsync(answer, cancellationToken);

    // The question before, asked again with what was answered, as if nothing after it was. Each answer knows its way
    // back, because rclone's need its step and config as they were, and ours only where they were
    public async Task BackAsync(CancellationToken cancellationToken)
    {
        if (Question is not { CanGoBack: true })
        {
            throw new InvalidOperationException("There's no question before this one to go back to");
        }

        var given = _given.Pop();
        if (Remembers(given.Asked))
        {
            _taken[given.Asked.Name] = given.Answer;
        }

        await given.BackAsync(cancellationToken);
    }

    // Without changing where the setup is, so a client can look around before it answers
    public async Task<ListFoldersResult> ListFoldersAsync(string path, CancellationToken cancellationToken)
    {
        if (!_signedIn)
        {
            throw new EngineException($"{Id} isn't signed in yet, so its folders can't be listed");
        }

        try
        {
            return await folders.ListAsync(path, cancellationToken);
        }
        catch (MissingFolderException e)
        {
            throw new EngineException($"There's no folder {e.Path} on {Id}", e);
        }
        catch (Exception e) when (e is RcloneException or HttpRequestException or IOException or ArgumentException)
        {
            throw new EngineException($"Couldn't open {RootQuestion.Quoted(path)}: {e.Message}", e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_ended)
        {
            _ended = true;
            await StopStepAsync();
            await setups.EndAsync(Id, rcd, copy);
        }

        _stepping?.Dispose();
    }

    // A new one's first question, before rclone's
    internal void AskName(string suggested) =>
        Question = new SetupQuestion(SetupQuestion.RemoteName, "", suggested, [], Required: false, IsPassword: false, Exclusive: false, "string");

    // Back to it starts rclone again, which starts the remote's config again
    private Task NamedAsync(string answer, CancellationToken cancellationToken)
    {
        var asked = Question!;
        Name = answer.Trim() is { Length: > 0 } named ? named : asked.Default;
        _given.Push(new Given(asked, answer, async _ =>
        {
            await BackToRcloneAsync();
            Question = WithPrevious(asked, answer);
        }));
        return StartRcloneAsync(cancellationToken);
    }

    internal Task StartRcloneAsync(CancellationToken cancellationToken) =>
        StepAsync(null, (remoteSetup, ending) => remoteSetup.StartAsync(start.Type, ending), cancellationToken);

    // A sign-in pasted without one in it is asked for again, because rclone would carry on without one, such as for a
    // blank, or the command's own options
    private async Task AnswerRcloneAsync(string answer, CancellationToken cancellationToken)
    {
        if (Question is { Name: PastedSignIn } question && !RcloneAuthorize.HasSignIn(answer))
        {
            Question = question with { Error = string.IsNullOrWhiteSpace(answer) ? "Paste what `rclone authorize` printed" : NotPasted };
            return;
        }

        // rclone's API would carry on without it, though its own prompt refuses it, in these words
        if (Question is { Required: true, Default: "" } required && answer.Length == 0)
        {
            Question = required with { Error = "This value is required and it has no default" };
            return;
        }

        // As Enter gives at rclone's own prompt, which its API doesn't, and a default from a preset or hook is ours, so
        // rclone hasn't seen it. Not a password, where empty is none
        if (answer.Length == 0 && Question is { IsPassword: false } defaulted)
        {
            answer = defaulted.Default;
        }

        // Without why it was asked again, so going back to it once this answer's taken doesn't say so again
        var asked = Question! with { Error = null };
        var here = await Setups.RcloneAsync(Id, () => remoteSetup.HereAsync(cancellationToken));
        _given.Push(new Given(asked, answer, async backCancellation =>
        {
            await BackToRcloneAsync();
            await Setups.RcloneAsync(Id, async () =>
            {
                await remoteSetup.RewindAsync(here, backCancellation);
                return true;
            });
            Question = WithPrevious(asked, answer);
        }));
        await StepAsync(here, (remoteSetup, ending) => remoteSetup.AnswerAsync(answer, ending), cancellationToken);
        // Asked again with why, such as a sign-in pasted that it couldn't read, as if this answer was never given, so
        // going back goes to the question before. rclone's already back at it, so only the answer's forgotten
        if (Question is { Error: not null } again && again.Name == asked.Name)
        {
            _given.Pop();
        }
    }

    // From is where rclone was asking, or null to start it
    internal Task StepAsync(
        RemoteSetup.Point? from, Func<RemoteSetup, CancellationToken, Task<Rclone.SetupQuestion?>> step, CancellationToken cancellationToken)
    {
        _stepping?.Dispose();
        _stepping = new CancellationTokenSource();
        var stepping = _stepping.Token;
        (_stepFrom, _stepTaken) = (from, step);
        _step = Setups.RcloneAsync(Id, () => step(remoteSetup, stepping));
        return AskedAsync(cancellationToken);
    }

    // Stopping whatever rclone's doing, such as waiting for a sign-in, and leaving our own questions
    private async Task BackToRcloneAsync()
    {
        await StopStepAsync();
        _signedIn = false;
        _own = 0;
    }

    // Not a password, or a sign-in pasted, which would be shown
    private static bool Remembers(SetupQuestion asked) => !asked.IsPassword && asked.Name is not (PastedSignIn or SetupQuestion.SignIn);

    // Only where it can be the answer again, among the choices of one that has to be one of them
    private static SetupQuestion WithPrevious(SetupQuestion asked, string answer) =>
        !Remembers(asked) || (asked.Exclusive && !asked.Choices.Any(choice => choice.Value == answer)) ? asked : asked with { Previous = answer };

    // One answered, and the way back to asking it again
    private sealed record Given(SetupQuestion Asked, string Answer, Func<CancellationToken, Task> BackAsync);

    // Once rclone's asked its next question, or is waiting for a sign-in, which is asked as our own, with its link
    private async Task AskedAsync(CancellationToken cancellationToken)
    {
        var step = _step!;
        while (await Task.WhenAny(step, Task.Delay(SignInCheck, cancellationToken)) != step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((await Setups.RcloneAsync(Id, () => rcd.Client.OAuthStatusAsync(cancellationToken))).AuthUrl is { } link)
            {
                Question = new SetupQuestion(SetupQuestion.SignIn, "", "", [], Required: false, IsPassword: false, Exclusive: false, "string", Link: new Uri(link));
                return;
            }
        }

        await NextAsync(await step, cancellationToken);
    }

    // Once rclone stops waiting for the browser, rather than once its step's done, which can take a while longer. A
    // client that stops waiting leaves it waiting, so it can go back, which stops it. Back over it once it's over
    // takes rclone's step again, from before its token, which starts another sign-in
    private async Task SignedInAsync(CancellationToken cancellationToken)
    {
        var step = _step!;
        while (await Task.WhenAny(step, Task.Delay(SignInCheck, cancellationToken)) != step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((await Setups.RcloneAsync(Id, () => rcd.Client.OAuthStatusAsync(cancellationToken))).AuthUrl is null)
            {
                SignedIn();
                Question = new SetupQuestion(SetupQuestion.SignInDone, "", "", [], Required: false, IsPassword: false, Exclusive: false, "string");
                return;
            }
        }

        SignedIn();
        await SignedInNextAsync(step, cancellationToken);

        void SignedIn()
        {
            var (asked, from, taken) = (Question!, _stepFrom, _stepTaken!);
            _given.Push(new Given(asked, "", async backCancellation =>
            {
                await BackToRcloneAsync();
                if (from is not null)
                {
                    await Setups.RcloneAsync(Id, async () =>
                    {
                        await remoteSetup.RewindAsync(from, backCancellation);
                        return true;
                    });
                }

                await StepAsync(from, taken, backCancellation);
            }));
        }
    }

    private Task RcloneDoneAsync(CancellationToken cancellationToken) => SignedInNextAsync(_step!, cancellationToken);

    // A browser that came back without a sign-in, such as when it was refused, asks rclone's question before it again,
    // saying why, as the sign-in page says to go back and try again. Anything else still ends the setup
    private async Task SignedInNextAsync(Task<Rclone.SetupQuestion?> step, CancellationToken cancellationToken)
    {
        Rclone.SetupQuestion? next;
        try
        {
            next = await step.WaitAsync(cancellationToken);
        }
        catch (EngineException e) when (NotSignedIn(e) is { } why && _given.Count > 1 && _given.ElementAt(1).Asked.Name != SetupQuestion.RemoteName)
        {
            _given.Pop();
            await _given.Pop().BackAsync(cancellationToken);
            Question = Question! with { Error = $"Couldn't sign in: {why}" };
            return;
        }

        await NextAsync(next, cancellationToken);
    }

    // rclone's words for it, with the provider's error after its own "No code returned by remote server"
    private static string? NotSignedIn(EngineException e) =>
        e.InnerException is RcloneException && SignInRefused().Match(e.InnerException.Message) is { Success: true } refused ? refused.Groups["why"].Value : null;

    [GeneratedRegex(@"\nDescription: (?:No code returned by remote server: )?(?<why>[^\n]+)\nHelp:")]
    private static partial Regex SignInRefused();

    // rclone often suggests only the answer that changes something, such as true alone for local's nounc (false unless
    // changed), so the default is added. A yes or no always has both, because nothing else is taken
    internal static SetupQuestion Offered(Rclone.SetupQuestion asked)
    {
        var choices = asked.Choices.Select(choice => new SetupChoice(choice.Value, choice.Help)).ToList();
        if (asked.Type == "bool")
        {
            foreach (var (value, help) in (ReadOnlySpan<(string, string)>)[("true", "Yes"), ("false", "No")])
            {
                if (!choices.Exists(choice => choice.Value == value))
                {
                    choices.Add(new(value, help));
                }
            }
        }
        else if (choices.Count > 0 && asked.Default.Length > 0 && !choices.Exists(choice => choice.Value == asked.Default))
        {
            choices.Insert(0, new(asked.Default, ""));
        }

        return new(
            asked.Name,
            asked.Help,
            asked.Default,
            choices,
            asked.Required,
            asked.IsPassword,
            asked.Exclusive || asked.Type == "bool",
            asked.Type,
            asked.Error);
    }

    // Our words around the command rclone gives on a line of its own, as it has no call that gives it, and for its
    // error when it can't read what's pasted. rclone's are kept when it isn't found, such as if rclone words it
    // differently
    internal static SetupQuestion Pasted(SetupQuestion question)
    {
        var command = question.Name == PastedSignIn
            ? question.Help.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("rclone authorize ", StringComparison.Ordinal))
            : null;
        return command is null ? question : question with
        {
            Help = "Paste what `rclone authorize` printed\n\nOn a device with a web browser, run this with rclone, from rclone.org/install:\n\n"
                + $"    {command}\n\nIt signs in there, then prints a line to paste here, between ---> and <---",
            Error = question.Error is null ? null : NotPasted,
        };
    }

    private async Task NextAsync(Rclone.SetupQuestion? asked, CancellationToken cancellationToken)
    {
        if (asked is not null && hook is not null)
        {
            var hooked = await hook.AskingAsync(asked, config => rcd.Client.GetConfigAsync(Setups.Section, config), cancellationToken);
            // With Advanced, its answer is only the default, the same as the preset's
            if (hooked.Answer is { } suggested && start.Advanced)
            {
                hooked = Hooked.Ask(hooked.Asked with { Default = suggested });
            }

            if (hooked.Answer is { } answer)
            {
                setups.LogHookAnswered(Id, asked.Name);
                var here = await Setups.RcloneAsync(Id, () => remoteSetup.HereAsync(cancellationToken));
                await StepAsync(here, (remoteSetup, ending) => remoteSetup.AnswerAsync(answer, ending), cancellationToken);
                return;
            }

            if (hooked.Why is { } why)
            {
                setups.LogHookAsked(Id, asked.Name, why);
            }

            asked = hooked.Asked;
        }

        if (asked is not null)
        {
            if (start.Advanced && preset?.Answers.GetValueOrDefault(asked.Name) is { } presets)
            {
                asked = asked with { Default = presets };
            }

            var question = Pasted(Offered(asked));
            question = preset?.Word(question) ?? question;
            Question = _taken.GetValueOrDefault(question.Name) is { } taken ? WithPrevious(question, taken) : question;
            return;
        }

        _signedIn = true;
        await AskOwnAsync(null, cancellationToken);
    }

    // Now rather than as its rcd stops, to free rclone's sign-in port for the next. Seen to end, or the engine would
    // log its failure as one nothing saw
    private async Task StopStepAsync()
    {
        if (_step is not { IsCompleted: false } step)
        {
            return;
        }

        try
        {
            if ((await rcd.Client.OAuthStatusAsync(CancellationToken.None)).AuthUrl is not null)
            {
                await rcd.Client.OAuthStopAsync(CancellationToken.None);
            }
        }
        // Its rcd has gone, and the step with it
        catch (Exception e) when (e is RcloneException or HttpRequestException or IOException)
        {
        }

        await _stepping!.CancelAsync();
        try
        {
            await step;
        }
        catch (Exception e) when (e is EngineException or OperationCanceledException)
        {
        }
    }

    // No, from RootConfirm, goes back to the root as Back would
    private async Task AnswerOwnAsync(string answer, CancellationToken cancellationToken)
    {
        // Without why it was asked again, so going back to it once this answer's taken doesn't say so again
        var (asked, at) = (Question! with { Error = null }, _own);
        var answered = await own[_own].AnswerAsync(answer, cancellationToken);
        // Ours take rclone's errors as the answer's fault, so they'd be asked forever with nothing to reach the remote
        if (rcd.HasExited)
        {
            throw new EngineException($"{Id} couldn't be set up because rclone stopped with exit code {rcd.ExitCode}");
        }

        if (answered.Move > 0)
        {
            _given.Push(new Given(asked, answer, _ =>
            {
                _own = at;
                Question = WithPrevious(asked, answer);
                return Task.CompletedTask;
            }));
        }
        else if (answered.Move < 0 && _given.TryPop(out var before) && Remembers(before.Asked))
        {
            _taken[before.Asked.Name] = before.Answer;
        }

        _own += answered.Move;
        await AskOwnAsync(answered.Why, cancellationToken);
    }

    private async Task AskOwnAsync(string? why, CancellationToken cancellationToken)
    {
        if (_own < own.Count)
        {
            var asked = own[_own].Ask() with { Error = why };
            Question = _taken.GetValueOrDefault(asked.Name) is { } taken ? WithPrevious(asked, taken) : asked;
            return;
        }

        // One set up again has no root question to go back to
        if (!choices.Written)
        {
            try
            {
                await folders.WriteTestAsync(choices.Root!, cancellationToken);
            }
            catch (Exception e) when (e is RcloneException or HttpRequestException or IOException)
            {
                throw new EngineException($"{Id} couldn't be set up because {RootQuestion.Named(choices.Root!)} can't hold files: {e.Message}", e);
            }
        }

        Question = null;
        _ended = true;
        await setups.FinishAsync(this, rcd, copy);
    }
}
