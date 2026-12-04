using System.CommandLine;
using OpenBackupManager.Cli;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Platform;
using OpenBackupManager.Core.Protocol;
using Velopack.Locators;

var homeOption = new Option<string>("--home")
{
    Description = "Keep everything in this folder instead of the usual ones",
    HelpName = "folder",
    Recursive = true,
};

// On each command that reports something, not the root, so help only offers it where it does something
var jsonOption = new Option<bool>("--json") { Description = "Print as JSON" };

var statusCommand = new Command("status", "Show whether the engine is running, and which, and any new crash reports") { jsonOption };
statusCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? Status.RunAsync(Paths(parseResult), ServiceFor(parseResult), parseResult.GetValue(jsonOption), Console.Out, Console.Error, cancellationToken));

var installCommand = new Command("install", "Start the engine now and whenever you sign in, and restart if it fails");
installCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? (ServiceFor(parseResult) is { } service ? Service.InstallAsync(Paths(parseResult), service, cancellationToken) : OnWindows()));

var uninstallCommand = new Command("uninstall", "Stop the engine, and stop it starting when you sign in");
uninstallCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? (ServiceFor(parseResult) is { } service ? Service.UninstallAsync(Paths(parseResult), service, cancellationToken) : OnWindows()));

// Not on Windows, where the app starts the engine instead, but it still says so to anyone who tries it
var serviceCommand = new Command("service", "Keep the engine running from when you sign in, through the OS's own service manager")
{
    installCommand,
    uninstallCommand,
};
serviceCommand.Hidden = OperatingSystem.IsWindows();

var storeArgument = new Argument<string>("store") { Description = "The store to keep them in from now on" };
storeArgument.AcceptOnlyFromAmong([.. SecretStoreKinds.NamesOn(CurrentOS.Platform)]);
var migrateCommand = new Command("migrate", "Move this device's secrets to another store, and keep them there") { storeArgument };
migrateCommand.SetAction((parseResult, cancellationToken) =>
    WithEngine(parseResult, engine => Migrate.RunAsync(engine, parseResult.GetValue(storeArgument)!, cancellationToken), cancellationToken));

var secretsCommand = new Command("secrets", "Where this device keeps its secrets, such as the password that protects your remotes' connection details")
{
    migrateCommand,
};

var reloadCommand = new Command("reload", "Have the engine read `config.toml` again, for when it can't see the file change, such as on a network drive")
{
    jsonOption,
};
reloadCommand.SetAction((parseResult, cancellationToken) =>
    WithEngine(parseResult, engine => Config.ReloadAsync(engine, parseResult.GetValue(jsonOption), cancellationToken), cancellationToken, notRunning: Config.NothingToReload));

var fileOption = new Option<string?>("--file", "-f")
{
    Description = "Check this file instead of `config.toml`",
    HelpName = "file",
};
var envOption = new Option<bool>("--env")
{
    Description = "Also apply this shell's `OBM_` environment variables",
};
var validateCommand = new Command("validate", "Check `config.toml` for errors and warnings, without the engine")
{
    fileOption,
    envOption,
    jsonOption,
};
validateCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? Task.FromResult(Config.Validate(Paths(parseResult), parseResult.GetValue(fileOption), parseResult.GetValue(envOption), parseResult.GetValue(jsonOption), Console.Out, Console.Error)));

var configCommand = new Command("config", "This device's settings, in `config.toml`")
{
    reloadCommand,
    validateCommand,
};

var listCommand = new Command("list", "List the crash reports, newest first") { jsonOption };
listCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? Task.FromResult(Crashes.List(Paths(parseResult), parseResult.GetValue(jsonOption))));

var numberArgument = new Argument<int>("number")
{
    Description = "Which crash report, chosen by its number in `obm crashes list`",
    Arity = ArgumentArity.ZeroOrOne,
    DefaultValueFactory = _ => 1,
};
var showCommand = new Command("show", "Show a crash report, the newest unless you give its number. It and older ones are then counted as seen")
{
    numberArgument,
};
showCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? Task.FromResult(Crashes.Show(Paths(parseResult), parseResult.GetValue(numberArgument))));

var noBrowserOption = new Option<bool>("--no-browser", "-n")
{
    Description = "Print the link rather than opening it",
};
var reportCommand = new Command("report", "Open a new GitHub issue with a crash report filled in, the newest unless you give its number")
{
    numberArgument,
    noBrowserOption,
};
reportCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? Task.FromResult(Crashes.Report(Paths(parseResult), parseResult.GetValue(numberArgument), parseResult.GetValue(noBrowserOption))));

var crashesCommand = new Command("crashes", "Reports of the app or the engine closing unexpectedly")
{
    listCommand,
    showCommand,
    reportCommand,
};

var outputOption = new Option<string?>("--output", "-o")
{
    Description = "Save it here instead of the current folder. A folder gets the usual name",
    HelpName = "file",
};
var exportCommand = new Command("export", "Save a zip of the logs, crash reports, `config.toml` and more, to attach to an issue")
{
    outputOption,
};
exportCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? Diagnostics.ExportAsync(Paths(parseResult), ServiceFor(parseResult), Installed, parseResult.GetValue(outputOption), cancellationToken));

var diagnosticsCommand = new Command("diagnostics", "What helps find out what went wrong")
{
    exportCommand,
};

var yesOption = new Option<bool>("--yes", "-y") { Description = "Don't ask for confirmation" };
var removeCommand = new Command("remove", "Remove all of Open Backup Manager's data from this device, secrets included") { yesOption };
removeCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? Data.RemoveAsync(
        Paths(parseResult),
        AppHome.Chosen(parseResult.GetValue(homeOption), Environment.GetEnvironmentVariable("OBM_HOME")),
        ServiceFor(parseResult),
        parseResult.GetValue(yesOption),
        Prompts.ForThisTerminal(),
        cancellationToken));

var dataCommand = new Command("data", "Everything Open Backup Manager keeps on this device")
{
    removeCommand,
};

var remoteIdArgument = new Argument<string?>("id")
{
    Arity = ArgumentArity.ZeroOrOne,
    Description = "The remote's id, as `obm remote list` shows it. Leave it out to choose from a list",
};
var retryCommand = new Command("retry", "Try a remote's rclone again now, such as once its password is back in the secret store") { remoteIdArgument };
retryCommand.SetAction((parseResult, cancellationToken) =>
    WithEngine(
        parseResult,
        engine => Remote.RetryAsync(engine, parseResult.GetValue(remoteIdArgument), Prompts.ForThisTerminal(), Console.Error, cancellationToken),
        cancellationToken,
        notRunning: Remote.NothingToRetry));

var remoteRemoveCommand = new Command("remove", "Remove a remote from this device. Any backups on it aren't deleted") { remoteIdArgument, yesOption };
remoteRemoveCommand.SetAction((parseResult, cancellationToken) =>
    WithEngine(
        parseResult,
        engine => Remote.RemoveAsync(
            engine, parseResult.GetValue(remoteIdArgument), parseResult.GetValue(yesOption), Prompts.ForThisTerminal(), Console.Error, cancellationToken),
        cancellationToken));

var idOption = new Option<string?>("--id")
{
    Description = "Its id in `config.toml`, rather than one made from its type, such as onedrive-2. An existing one's sets it up again",
};
var advancedOption = new Option<bool>("--advanced") { Description = "Also ask what's normally answered for you, and rclone's advanced options" };
var addCommand = new Command("add", "Set up somewhere new for backups to go, answering rclone's questions and then ours") { idOption, advancedOption };
addCommand.SetAction((parseResult, cancellationToken) =>
{
    var prompts = Prompts.ForThisTerminal();
    return WithEngine(
        parseResult,
        engine => Remote.AddAsync(engine, parseResult.GetValue(idOption), parseResult.GetValue(advancedOption), prompts, cancellationToken),
        cancellationToken,
        asks: prompts);
});

var remoteListCommand = new Command("list", "List the remotes, with each one's type, folder and state") { jsonOption };
remoteListCommand.SetAction((parseResult, cancellationToken) =>
    WithEngine(parseResult, engine => Remote.ListAsync(engine, parseResult.GetValue(jsonOption), Console.Out, cancellationToken), cancellationToken));

var remoteCommand = new Command("remote", "Where this device's backups go, such as a cloud account or a NAS")
{
    addCommand,
    remoteListCommand,
    remoteRemoveCommand,
    retryCommand,
};

var checkOption = new Option<bool>("--check") { Description = "Only check whether there's a newer version" };
var updateCommand = new Command("update", "Update `obm` and `obmd` to the newest version on GitHub") { checkOption };
updateCommand.SetAction((parseResult, cancellationToken) =>
    RefuseUnderSudo() ?? (OperatingSystem.IsWindows() ? AppUpdates()
        : Update.RunAsync(Paths(parseResult), ServiceFor(parseResult), parseResult.GetValue(checkOption), cancellationToken)));
// Not on Windows, where the app updates itself and obm with it
updateCommand.Hidden = OperatingSystem.IsWindows();

var command = new RootCommand("Open Backup Manager's command line")
{
    homeOption,
    statusCommand,
    remoteCommand,
    serviceCommand,
    secretsCommand,
    configCommand,
    crashesCommand,
    diagnosticsCommand,
    dataCommand,
    updateCommand,
};

SayStopping.Wrap(command, Console.Error);
return await command.Parse(args).InvokeAsync();

AppPaths Paths(ParseResult parseResult) => AppHome.CommandLinePaths(parseResult.GetValue(homeOption), Installed);

Task<int> WithEngine(
    ParseResult parseResult, Func<EngineClient, Task<int>> run, CancellationToken cancellationToken, Prompts? asks = null, string? notRunning = null) =>
    RefuseUnderSudo() ?? EngineCommand.RunAsync(Paths(parseResult), EngineCommand.Name(parseResult), Console.Error, run, cancellationToken, asks, notRunning);

// The service is given the home as a path, because it gets none of the shell's environment
EngineService? ServiceFor(ParseResult parseResult) =>
    EngineService.ForThisOS(AppHome.Chosen(parseResult.GetValue(homeOption), Environment.GetEnvironmentVariable("OBM_HOME")));

// Checked in each command, so --help and --version still work. An elevated obm on Windows reaches the user's engine,
// so it only matters elsewhere
static Task<int>? RefuseUnderSudo()
{
    if (OperatingSystem.IsWindows() || !RunningAs.SwitchedFromAnotherUser())
    {
        return null;
    }

    Console.Error.WriteLine("obm: `sudo` or similar started this as another user, so it would look for their engine instead of yours. Run it again without `sudo`");
    return Task.FromResult(1);
}

static Task<int> OnWindows()
{
    Console.Error.WriteLine("obm: on Windows, the app starts the engine when you sign in. To run the engine without the app, start `obmd` with Task Scheduler instead");
    return Task.FromResult(1);
}

static Task<int> AppUpdates()
{
    Console.Error.WriteLine("obm: on Windows, the app updates itself, and `obm` with it. To check now, use Check for updates in About");
    return Task.FromResult(1);
}

// Velopack installs obm beside the app, so it finds the same install
static bool Installed() => VelopackLocator.CreateDefaultForPlatform().CurrentlyInstalledVersion is not null;
