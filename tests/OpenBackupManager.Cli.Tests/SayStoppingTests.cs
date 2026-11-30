using System.CommandLine;

namespace OpenBackupManager.Cli.Tests;

public class SayStoppingTests
{
    // As Ctrl+C does, through the token System.CommandLine gives the command
    [Test]
    public async Task ACommandCancelled_SaysItsStopping_BeforeItEnds()
    {
        var error = new StringWriter();
        string? saidBeforeEnding = null;
        var command = new RootCommand { new Command("wait") };
        command.Subcommands[0].SetAction(async (_, cancellationToken) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                saidBeforeEnding = error.ToString();
            }

            return 0;
        });
        SayStopping.Wrap(command, error);
        using var cancel = new CancellationTokenSource();

        var running = command.Parse(["wait"]).InvokeAsync(new InvocationConfiguration { Output = TextWriter.Null, Error = error }, cancel.Token);
        await cancel.CancelAsync();
        await running;

        Assert.That(saidBeforeEnding, Is.EqualTo("\nStopping..." + Environment.NewLine));
    }

    [Test]
    public async Task ACommandNotCancelled_SaysNothing()
    {
        var error = new StringWriter();
        var command = new RootCommand { new Command("now") };
        command.Subcommands[0].SetAction((_, _) => Task.FromResult(0));
        SayStopping.Wrap(command, error);

        await command.Parse(["now"]).InvokeAsync(new InvocationConfiguration { Output = TextWriter.Null, Error = error });

        Assert.That(error.ToString(), Is.Empty);
    }
}
