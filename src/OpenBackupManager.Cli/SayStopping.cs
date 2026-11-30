using System.CommandLine;
using System.CommandLine.Invocation;

namespace OpenBackupManager.Cli;

// Ctrl+C cancels a running command's token, and it can take a moment to end, so that's said at once rather than obm
// seeming not to have heard. Only while one's running, which is the only time Ctrl+C doesn't simply end obm, so it
// wraps each command's action, the one System.CommandLine gives the token to
internal sealed class SayStopping(AsynchronousCommandLineAction action, TextWriter error) : AsynchronousCommandLineAction
{
    // Each command's action, and its subcommands', replaced with one that says so and then runs it
    public static void Wrap(Command command, TextWriter error)
    {
        if (command.Action is AsynchronousCommandLineAction action)
        {
            command.Action = new SayStopping(action, error);
        }

        foreach (var subcommand in command.Subcommands)
        {
            Wrap(subcommand, error);
        }
    }

    public override async Task<int> InvokeAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        // The command gets its own token, cancelled once it's said, because a token tells the last to listen first, so
        // the command would end before it was said. On a line of its own, as Ctrl+C usually comes partway through one
        using var forCommand = new CancellationTokenSource();
        await using var said = cancellationToken.Register(() =>
        {
            error.WriteLine("\nStopping...");
            forCommand.Cancel();
        });
        return await action.InvokeAsync(parseResult, forCommand.Token);
    }
}
