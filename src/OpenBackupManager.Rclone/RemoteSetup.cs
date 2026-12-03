using System.Text.Json;

namespace OpenBackupManager.Rclone;

/// <summary>
/// Sets one remote up in an rcd's config through rclone's own questions, a step at a time: each call returns the next
/// question, or null once it's set up. rclone saves the config after every step, so one stopped part way leaves it half
/// written
/// </summary>
public sealed class RemoteSetup
{
    // rclone's "Edit advanced config?"
    private const string EditAdvanced = "config_fs_advanced";

    private readonly RcClient _client;
    private readonly string _name;
    private readonly Dictionary<string, string> _parameters;
    private bool _editedAdvanced;
    private string? _state;
    private SetupQuestion? _asked;

    // Parameters answer any question by its name, such as a preset's, so it's never asked. Advanced asks the backend's
    // advanced options, rather than asking whether to
    public RemoteSetup(RcClient client, string name, IReadOnlyDictionary<string, string> parameters, bool advanced = false)
    {
        _client = client;
        _name = name;
        // rclone doesn't open a browser to sign in. The client opens it where the person is. rclone may not be there,
        // such as in a service
        _parameters = new Dictionary<string, string>(parameters) { ["config_auth_no_browser"] = "true" };
        if (!advanced)
        {
            _parameters[EditAdvanced] = "false";
        }
    }

    // Afresh each time, because rclone starts the remote's section again
    public async Task<SetupQuestion?> StartAsync(string type, CancellationToken cancellationToken)
    {
        _editedAdvanced = false;
        return await NextAsync(await _client.CreateConfigAsync(_name, type, _parameters, cancellationToken), cancellationToken);
    }

    // The question waiting, to come back to. Its config is as it was asked, because only answering changes it
    public async Task<Point> HereAsync(CancellationToken cancellationToken)
    {
        var asked = _asked ?? throw new InvalidOperationException("There's no question waiting for an answer");
        return new(_state!, asked, _editedAdvanced, (await _client.GetConfigAsync(_name, cancellationToken)).Keys.ToHashSet());
    }

    // Asking the question there again, even once it's done, because rclone goes on from whichever step it's given.
    // Without what was answered since, which another way through might not ask again, such as S3's endpoint once the
    // provider's changed to AWS
    public async Task RewindAsync(Point point, CancellationToken cancellationToken)
    {
        var since = (await _client.GetConfigAsync(_name, cancellationToken)).Keys.Where(key => !point.Keys.Contains(key)).ToList();
        if (since.Count > 0)
        {
            await _client.UnsetConfigAsync(_name, since, cancellationToken);
        }

        (_state, _asked, _editedAdvanced) = (point.State, point.Asked, point.EditedAdvanced);
    }

    // An empty password stays empty, because obscuring makes it something
    public async Task<SetupQuestion?> AnswerAsync(string answer, CancellationToken cancellationToken)
    {
        var asked = _asked ?? throw new InvalidOperationException("There's no question waiting for an answer");
        if (asked.IsPassword && answer.Length > 0)
        {
            answer = await _client.ObscureAsync(answer, cancellationToken);
        }

        var at = _state!;
        var step = await _client.ContinueConfigAsync(_name, _parameters, at, answer, cancellationToken);
        // Such as a sign-in pasted that it couldn't read, which going on would answer again as empty, so signed out
        if (step is { Error.Length: > 0, Option: null } && step.State == at)
        {
            _asked = asked with { Error = step.Error.Trim() };
            return _asked;
        }

        return await NextAsync(step, cancellationToken);
    }

    // A step with no question goes straight on, like rclone's own prompt, and its error comes with the next. One
    // that's followed by another error rather than a question stops it, because nothing new would be asked to fix it.
    // Not one back at the step just answered, which AnswerAsync asks again
    private async Task<SetupQuestion?> NextAsync(ConfigStep step, CancellationToken cancellationToken)
    {
        _asked = null;
        string? error = null;
        while (true)
        {
            if (step.Error is { Length: > 0 } stepError)
            {
                if (error is not null || step.State is not { Length: > 0 })
                {
                    throw new RcloneException($"rclone couldn't set the remote up: {stepError.Trim()}");
                }

                error = stepError.Trim();
            }

            if (step.State is not { Length: > 0 } state)
            {
                return null;
            }

            // Yes only the first time, because rclone asks again once they're done, so a parameter would go round
            // forever
            if (step.Option is { Name: EditAdvanced })
            {
                step = await _client.ContinueConfigAsync(_name, _parameters, state, _editedAdvanced ? "false" : "true", cancellationToken);
                _editedAdvanced = true;
                continue;
            }

            if (step.Option is { } option)
            {
                _state = state;
                _asked = Question(option, error);
                return _asked;
            }

            step = await _client.ContinueConfigAsync(_name, _parameters, state, step.Result ?? "", cancellationToken);
        }
    }

    private static SetupQuestion Question(ConfigOption option, string? error) => new(
        option.Name,
        option.Help ?? "",
        option.Default.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : option.DefaultStr ?? "",
        [.. (option.Examples ?? []).Select(example => new SetupChoice(example.Value, example.Help ?? ""))],
        option.Required,
        option.IsPassword,
        option.Exclusive,
        option.Type ?? "string",
        error);

    // Where a question was asked: rclone's step, and what the config had then
    public sealed class Point
    {
        internal Point(string state, SetupQuestion asked, bool editedAdvanced, IReadOnlySet<string> keys) =>
            (State, Asked, EditedAdvanced, Keys) = (state, asked, editedAdvanced, keys);

        internal string State { get; }

        internal SetupQuestion Asked { get; }

        internal bool EditedAdvanced { get; }

        internal IReadOnlySet<string> Keys { get; }
    }
}

/// <summary>
/// One of rclone's setup questions, in its own words (only in English). Choices are the answers it suggests,
/// and Exclusive says it has to be one of them. Error is what rclone said about the step before, if anything
/// </summary>
public sealed record SetupQuestion(
    string Name,
    string Help,
    string Default,
    IReadOnlyList<SetupChoice> Choices,
    bool Required,
    bool IsPassword,
    bool Exclusive,
    string Type,
    string? Error = null);

public sealed record SetupChoice(string Value, string Help);
