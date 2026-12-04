using System.CommandLine;
using System.CommandLine.Parsing;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli;

// What each command that needs the engine does first, so they all say the same when they can't run
internal static class EngineCommand
{
    // Asks is given for a command that can't do without its questions. NotRunning is for one with nothing to do while
    // the engine's off, because the engine does it as it starts
    public static async Task<int> RunAsync(
        AppPaths paths,
        string command,
        TextWriter error,
        Func<EngineClient, Task<int>> run,
        CancellationToken cancellationToken,
        Prompts? asks = null,
        string? notRunning = null)
    {
        if (asks is { CanAsk: false })
        {
            await error.WriteLineAsync("obm: " + Prompts.OnlyInteractive(command), cancellationToken);
            return 1;
        }

        try
        {
            using var engine = await EngineClient.ConnectAsync(paths, cancellationToken);
            if (engine is null)
            {
                await error.WriteLineAsync("obm: " + (notRunning ?? $"`{command}` can only be run while the engine is running"), cancellationToken);
                return 1;
            }

            return await run(engine);
        }
        catch (EngineException e)
        {
            await error.WriteLineAsync("obm: " + e.Message, cancellationToken);
            return 1;
        }
    }

    // Such as obm remote add, from what was run rather than written out, so it can't differ
    public static string Name(ParseResult parseResult)
    {
        var names = new List<string>();
        for (var result = parseResult.CommandResult; result.Parent is CommandResult parent; result = parent)
        {
            names.Insert(0, result.Command.Name);
        }

        return string.Join(' ', ["obm", .. names]);
    }
}
