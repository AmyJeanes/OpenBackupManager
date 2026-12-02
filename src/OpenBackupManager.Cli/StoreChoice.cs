using System.Globalization;
using OpenBackupManager.Core.Platform;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli;

// Before obm remote add saves its first secret, because Linux has no store until one is chosen. Only the stores the
// engine can use are offered, as it's what keeps them, and as a service it can see a different session from the shell's
internal static class StoreChoice
{
    private const string Question = "Where should this device keep secrets?";

    private static readonly string FileStore = SecretStoreKind.File.Name();

    // Returns false when none was chosen, having said so
    public static async Task<bool> EnsureAsync(
        SecretsStatus secrets,
        Func<CancellationToken, Task<CheckSecretStoresResult>> check,
        Func<string, CancellationToken, Task<MigrateSecretsResult>> choose,
        bool lingering,
        Prompts prompts,
        CancellationToken cancellationToken)
    {
        if (secrets.Store is not null)
        {
            return true;
        }

        var stores = (await check(cancellationToken)).Stores;
        prompts.Say("This device has nowhere to keep secrets yet, such as the password that protects your remotes' connection details.");
        prompts.Say("");
        var unavailable = stores.Where(store => store.State == SecretStoreState.Unavailable && store.Store != FileStore).ToList();
        var offered = stores.Where(store => store.State != SecretStoreState.Unavailable || store.Store == FileStore).ToList();
        foreach (var store in unavailable)
        {
            prompts.Say($"{Label(store)} can't be used here: {store.Reason}.");
            prompts.Say("");
        }

        foreach (var store in offered)
        {
            prompts.Say($"{Label(store)}: {SecretStoreKinds.Parse(store.Store)!.Value.Facts(CultureInfo.CurrentCulture)}");
            prompts.Say("");
        }

        var (chosen, result) = offered.Count == 1
            ? await FileAsync(offered[0], choose, prompts, cancellationToken)
            : await ChooseAsync(offered, check, choose, prompts, cancellationToken);
        if (chosen is null)
        {
            prompts.Say("Nothing was added.");
            return false;
        }

        prompts.Say($"{Migrate.Moved(result!, chosen)}. To change that later, run obm secrets migrate.");
        if (chosen == SecretStoreKind.SecretService.Name() && lingering)
        {
            prompts.Say(SystemdService.LockedWhileSignedOut + ".");
        }

        return true;
    }

    // The only store left, so it's asked about rather than chosen from a list of one
    private static async Task<(string?, MigrateSecretsResult?)> FileAsync(
        SecretStoreCheck file,
        Func<string, CancellationToken, Task<MigrateSecretsResult>> choose,
        Prompts prompts,
        CancellationToken cancellationToken)
    {
        if (!await prompts.ConfirmAsync("Keep secrets in a file?", true, cancellationToken))
        {
            return (null, null);
        }

        try
        {
            return (file.Store, await choose(file.Store, cancellationToken));
        }
        catch (EngineException e)
        {
            prompts.Error(e.Message);
            return (null, null);
        }
    }

    // Starting on the OS's own store, with nothing to say it's the better one. One that's locked says so beside it,
    // and choosing it says how to go on, as it'll work once it's unlocked. One refused is checked again, so a store
    // locked since the list was made says so too
    private static async Task<(string?, MigrateSecretsResult?)> ChooseAsync(
        List<SecretStoreCheck> offered,
        Func<CancellationToken, Task<CheckSecretStoresResult>> check,
        Func<string, CancellationToken, Task<MigrateSecretsResult>> choose,
        Prompts prompts,
        CancellationToken cancellationToken)
    {
        string? error = null;
        SecretStoreCheck? chosen = null;
        while (true)
        {
            chosen = await prompts.ChooseAsync(
                Question,
                offered,
                Label,
                cancellationToken,
                chosen,
                note: store => store.State == SecretStoreState.Locked ? "locked" : null,
                keep: false,
                error: error);
            error = null;
            if (chosen.State == SecretStoreState.Locked)
            {
                chosen = await CheckAgainAsync(chosen);
            }

            if (chosen.State != SecretStoreState.Locked)
            {
                try
                {
                    var result = await choose(chosen.Store, cancellationToken);
                    prompts.Answered(Question, Label(chosen));
                    return (chosen.Store, result);
                }
                catch (EngineException e)
                {
                    error = e.Message;
                    chosen = await CheckAgainAsync(chosen);
                }
            }

            if (chosen.State == SecretStoreState.Locked)
            {
                error = $"{Label(chosen)}'s keyring is locked. Unlock it, then choose it again, or choose a file.";
            }
        }

        // Every store, so each one's note is up to date. Returns the one chosen as it is now
        async Task<SecretStoreCheck> CheckAgainAsync(SecretStoreCheck store)
        {
            var now = (await check(cancellationToken)).Stores;
            offered = [.. offered.Select(offer => now.FirstOrDefault(again => again.Store == offer.Store) ?? offer)];
            return offered.Find(offer => offer.Store == store.Store)!;
        }
    }

    // Such as Secret Service, or A file
    private static string Label(SecretStoreCheck store)
    {
        var title = SecretStoreKinds.Parse(store.Store)!.Value.Title();
        return char.ToUpperInvariant(title[0]) + title[1..];
    }
}
