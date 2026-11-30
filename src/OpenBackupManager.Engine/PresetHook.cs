namespace OpenBackupManager.Engine;

// A backend's code for what its preset can't say as answers and words, such as finding OneDrive's own drive. Each of
// rclone's questions is put to it before it's asked. Config is the remote's config so far, such as its sign-in token
internal interface IPresetHook
{
    Task<Hooked> AskingAsync(
        Rclone.SetupQuestion asked, Func<CancellationToken, Task<Dictionary<string, string>>> config, CancellationToken cancellationToken);
}

// The answer to give rclone in place of asking, or else the question to ask, perhaps changed, and why it isn't answered
internal sealed record Hooked(string? Answer, Rclone.SetupQuestion Asked, string? Why = null)
{
    public static Hooked Answered(Rclone.SetupQuestion asked, string answer) => new(answer, asked);

    public static Hooked Ask(Rclone.SetupQuestion asked, string? why = null) => new(null, asked, why);
}
