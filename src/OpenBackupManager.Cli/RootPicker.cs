using System.Text;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Cli;

// Where backups go on a remote being set up, browsed a folder at a time or typed. A new folder's opened as if it were
// there, and only made once it's chosen, so looking around makes nothing. It's kept for the whole setup, so an answer
// that isn't used, such as no to its confirm, comes back to where it was. Without a way to list, the path's typed
internal sealed class RootPicker(Func<string, CancellationToken, Task<ListFoldersResult>>? list)
{
    private const string Question = "Where should backups go?";

    private const string Hint = "Open Backup Manager only uses this folder on the remote, and never touches anything outside it. "
        + "All your backups go inside it, along with its own files.";

    // The remote's own name, as the browser's top
    public string Name { get; set; } = "";

    // Opened so far, from the top
    private readonly List<Level> _levels = [];

    // How the last answer was given, to come back to, or null when there's none to
    private Way? _answered;

    // Before what was said of the answer, to take it back if it isn't used
    private Said? _before;

    // To start on, such as the folder just come up from
    private string? _from;

    public async Task<string?> AskAsync(SetupQuestion question, Prompts prompts, CancellationToken cancellationToken)
    {
        var way = list is null ? Way.Type : _answered;
        while (true)
        {
            if (way is null)
            {
                Way chosen;
                try
                {
                    chosen = await prompts.ChooseAsync(
                        Question, Ways, way => way.Label, cancellationToken, hint: Hint, back: question.CanGoBack ? GoBack : null, keep: false);
                }
                // Plain's Esc, which goes back by throwing, as it has no Back to choose
                catch (GoingBackException)
                {
                    Forget();
                    throw;
                }

                if (ReferenceEquals(chosen, GoBack))
                {
                    prompts.Answered(Question, null);
                    Forget();
                    return null;
                }

                way = chosen;
            }

            var answer = way == Way.Browse ? await BrowseAsync(prompts, cancellationToken) : await TypeAsync(question, prompts, cancellationToken);
            if (answer is not null)
            {
                _answered = way;
                return answer;
            }

            // Back to how, which typed is all there is to without a way to list
            if (list is null)
            {
                return null;
            }

            way = null;
            _answered = null;
        }
    }

    // Once it's gone back past, as what's listed can change before it's asked again, such as signing in to another
    // account
    private void Forget()
    {
        _levels.Clear();
        _answered = null;
        _from = null;
    }

    // What's there, then anything to know about it, each apart, as a type of remote's said once it's chosen. No, or
    // Esc, takes it back, with the answer it was about, so going back over it doesn't fill the screen
    public async Task<string> ConfirmAsync(SetupQuestion question, Prompts prompts, CancellationToken cancellationToken)
    {
        var folder = question.Folder!;
        var named = folder.Path.Length > 0 ? Remote.Named(folder.Path) : "The whole remote";
        prompts.Say("");
        prompts.Details([("Folder", named), ("Contents", Contents(folder))]);
        List<string> warnings = [];
        if (folder.State == RootFolderState.HasFiles)
        {
            warnings.Add("This folder isn't empty. Your files are left alone, with Open Backup Manager's own folders added beside them");
        }

        if (folder.NearMiss is { } near)
        {
            warnings.Add($"Did you mean the existing folder \"{Remote.Named(near)}\"?");
        }

        // Such as with an S3 key kept to one bucket, where it's normal, so the default stays. Never for the whole
        // remote, because nothing above it is looked at
        if (folder.AboveUnlisted)
        {
            warnings.Add($"Couldn't check whether any folder above \"{named}\" has another remote's \".obm\" folder. If one does, choose a different folder.");
        }

        foreach (var warning in warnings)
        {
            prompts.Say("");
            prompts.Warn(warning);
        }

        prompts.Say("");
        var anyway = warnings.Count > 0 ? " anyway" : "";
        var asked = folder.NearMiss is not null ? $"Create \"{named}\" anyway?"
            : folder.Path.Length == 0 ? $"Use the whole remote{anyway}?"
            : $"Use this folder{anyway}?";
        bool yes;
        try
        {
            yes = await prompts.ConfirmAsync(asked, (question.Previous ?? question.Default) == "yes", cancellationToken);
        }
        catch (GoingBackException)
        {
            TakeBack(prompts);
            throw;
        }

        if (!yes)
        {
            TakeBack(prompts);
        }

        return yes ? "yes" : "no";
    }

    private void TakeBack(Prompts prompts)
    {
        if (_before is { } before)
        {
            prompts.Erase(before);
        }
    }

    private static string Contents(RootFolder folder) => folder.State switch
    {
        RootFolderState.Missing => "Empty (new folder)",
        RootFolderState.Empty => "Empty",
        _ => string.Join(", ", new[] { Counted(folder.Files, "file"), Counted(folder.Folders, "folder") }.Where(said => said.Length > 0)),
    };

    private static string Counted(int count, string what) => count switch
    {
        0 => "",
        1 => $"1 {what}",
        _ => $"{count} {what}s",
    };

    // Typed, starting with what was typed before, Esc going back to how
    private async Task<string?> TypeAsync(SetupQuestion question, Prompts prompts, CancellationToken cancellationToken)
    {
        var before = prompts.Here();
        var escGoesBack = prompts.EscGoesBack;
        prompts.EscGoesBack = list is not null || question.CanGoBack;
        try
        {
            var typed = await prompts.AskAsync(
                "Folder path, or empty for the whole remote",
                cancellationToken,
                hint: list is null ? Hint : null,
                typed: list is null || _answered == Way.Type ? question.Previous : null);
            _before = before;
            return typed;
        }
        catch (GoingBackException) when (list is not null)
        {
            prompts.Erase(before);
            return null;
        }
        finally
        {
            prompts.EscGoesBack = escGoesBack;
        }
    }

    // Null to go back to how, from the top. Each folder's picker clears itself, leaving nothing, so only the answer
    // is left as a line
    private async Task<string?> BrowseAsync(Prompts prompts, CancellationToken cancellationToken)
    {
        if (_levels.Count == 0)
        {
            var top = await ListAsync("", "the remote", prompts, cancellationToken);
            if (top is null)
            {
                return null;
            }

            _levels.Add(new Level(top.Path, Name, New: false, top));
            _from = null;
        }

        Said? warned = null;
        while (true)
        {
            var level = _levels[^1];
            var (groups, start) = Choices(level, prompts);
            Pick chosen;
            var escGoesBack = prompts.EscGoesBack;
            prompts.EscGoesBack = true;
            prompts.LeftGoesBack = true;
            try
            {
                chosen = await prompts.ChooseInGroupsAsync(
                    $"Choose a folder: {Crumbs(prompts)}",
                    groups,
                    pick => pick.Label,
                    cancellationToken,
                    start,
                    prompts.Plain ? null : prompts.CanDrawSymbols ? "Enter to open a folder, ← or Esc to go back." : "Enter to open a folder, Left or Esc to go back.",
                    Up,
                    pick => pick.Note,
                    keep: false,
                    error: InABackup(level));
            }
            catch (GoingBackException)
            {
                chosen = Up;
            }
            finally
            {
                prompts.EscGoesBack = escGoesBack;
                prompts.LeftGoesBack = false;
            }

            // Said about the folder before, such as that it couldn't be opened
            if (warned is { } said)
            {
                prompts.Erase(said);
                warned = null;
            }

            switch (chosen.Kind)
            {
                case PickKind.Up when _levels.Count == 1:
                    return null;
                case PickKind.Up:
                    _from = level.Name;
                    _levels.RemoveAt(_levels.Count - 1);
                    break;
                case PickKind.Use:
                    _from = OnUse;
                    _before = prompts.Here();
                    prompts.Answered(Question, level.Path.Length > 0 ? Remote.Named(level.Path) : "The whole remote");
                    return level.Path;
                case PickKind.New:
                    var making = prompts.Here();
                    if (!await MakeAsync(prompts, cancellationToken))
                    {
                        warned = making;
                    }

                    break;
                default:
                    var opening = prompts.Here();
                    if (!await OpenAsync(level, chosen.Folder!, prompts, cancellationToken))
                    {
                        warned = opening;
                        _from = chosen.Folder;
                    }

                    break;
            }
        }
    }

    // Its folders, after Use and New where they can be, set apart by a heading, which is a blank line but for plain,
    // which says what they are, as it has nothing else to say it with. Starting on the folder come up from, or the
    // first, as looking further in is likelier than choosing, or else on Use
    private (IReadOnlyList<ChoiceGroup<Pick>> Groups, Pick Start) Choices(Level level, Prompts prompts)
    {
        var kind = level.Listing?.Level ?? FolderLevel.Folder;
        var (use, make, back) = prompts.Plain ? ("", "", "") : prompts.CanDrawSymbols ? ("✓ ", "+ ", "← ") : ("* ", "+ ", "< ");
        var folders = Folders(level.Listing).Select(folder => new Pick(
            PickKind.Folder,
            prompts.Plain ? Trimmed(folder) : folder.EndsWith(Separator, StringComparison.Ordinal) ? folder : folder + Separator,
            folder,
            level.Listing?.Labels?.GetValueOrDefault(folder))).ToList();

        // Nothing in a backup can be used, as two backups never share files, until joining one is built
        var inBackup = Backup() is not null;
        List<Pick> actions = [];
        if (kind == FolderLevel.Folder && !inBackup)
        {
            actions.Add(new Pick(PickKind.Use, use + (_levels.Count == 1 ? "Use the whole remote" : "Use this folder"), Note: Noted(level.Listing)));
        }

        if (kind != FolderLevel.Drives && !inBackup)
        {
            actions.Add(new Pick(PickKind.New, make + (kind == FolderLevel.Buckets ? "New bucket" : "New folder")));
        }

        // Plain has no ← or Esc, and a backup's folder with none in it would have nothing to choose
        if ((prompts.Plain && _levels.Count > 1) || (inBackup && folders.Count == 0))
        {
            actions.Add(new Pick(PickKind.Up, back + "Back"));
        }

        var heading = prompts.Plain
            ? kind switch
            {
                FolderLevel.Drives => "Drives",
                FolderLevel.Buckets => "Buckets",
                _ => _levels.Count == 1 ? "Folders" : $"Folders in {Trimmed(level.Name)}",
            }
            : "";
        IReadOnlyList<ChoiceGroup<Pick>> groups = actions.Count == 0 ? [new(null, folders)]
            : folders.Count == 0 ? [new(null, actions)]
            : [new(null, actions), new(new Pick(PickKind.Heading, heading), folders)];
        var start = (_from == OnUse ? actions.FirstOrDefault(pick => pick.Kind == PickKind.Use) : null)
            ?? folders.FirstOrDefault(pick => pick.Folder == _from) ?? folders.FirstOrDefault() ?? actions[0];
        return (groups, start);
    }

    // To start on Use, as when what it chose wasn't used. Never a folder's name
    private const string OnUse = "";

    // The highest folder opened that's a backup, found by its .obm once it's listed, because knowing any sooner would
    // mean listing every folder shown
    private Level? Backup() => _levels.FirstOrDefault(level => level.Listing?.Folders.Contains(".obm") == true);

    // Said while it's in one, naming the backup when it's further up
    private string? InABackup(Level level) => Backup() is not { } backup ? null
        : backup == level ? (_levels.Count == 1 ? "The whole remote" : "This folder") + " is an existing Open Backup Manager backup"
        : $"This folder is inside {(backup == _levels[0] ? "the whole remote" : $"\"{Remote.Named(backup.Path)}\"")}, an existing Open Backup Manager backup";

    // Beside Use, from the listing the folders came from, so it costs nothing more. A new folder has nothing in it
    private static string Noted(ListFoldersResult? listing)
    {
        var files = listing?.Files ?? 0;
        var folders = Folders(listing).Count;
        var said = files == 0 ? "no files" : Counted(files, "file");
        return folders > 0 ? said : files == 0 ? "no files or folders" : said + ", no folders";
    }

    // Not Open Backup Manager's own, beside a backup's files
    private static List<string> Folders(ListFoldersResult? listing) =>
        [.. (listing?.Folders ?? []).Where(folder => folder is not (".obm" or ".obm-history"))];

    private string Separator => _levels.FirstOrDefault()?.Listing?.Separator ?? "/";

    // From the remote's own name, each new folder marked, so it's clear every one of them will be made, and a backup
    private string Crumbs(Prompts prompts) => string.Join(
        prompts.CanDrawSymbols ? " › " : " > ",
        _levels.Select((level, i) => (i == 0 ? Name : Trimmed(level.Name))
            + (level.New ? " (new)" : "") + (level.Listing?.Folders.Contains(".obm") == true ? " (backup)" : "")));

    // Such as C:\ as C:, which reads as the drive
    private static string Trimmed(string folder) => folder.TrimEnd('/', '\\') is { Length: > 0 } trimmed ? trimmed : folder;

    // In, once it's listed. Said while it waits, as it's over the network. False when it couldn't be, which is said
    private async Task<bool> OpenAsync(Level level, string folder, Prompts prompts, CancellationToken cancellationToken)
    {
        var path = level.Path + (folder.EndsWith(Separator, StringComparison.Ordinal) ? folder : folder + Separator);
        var listing = await ListAsync(path, Trimmed(folder), prompts, cancellationToken);
        if (listing is null)
        {
            return false;
        }

        _levels.Add(new Level(listing.Path, folder, New: false, listing));
        _from = null;
        return true;
    }

    private async Task<ListFoldersResult?> ListAsync(string path, string named, Prompts prompts, CancellationToken cancellationToken)
    {
        try
        {
            var waiting = named == "the remote" ? "Looking in the remote..." : $"Looking in \"{named}\"...";
            return await prompts.WaitAsync(waiting, list!(path, cancellationToken), after: TimeSpan.FromMilliseconds(250));
        }
        // An error, as what was tried didn't happen, set apart from the picker after it
        catch (EngineException e)
        {
            prompts.Error(e.Message);
            prompts.Say("");
            return null;
        }
    }

    // Its name, or several, such as Backups/Laptop, each opened in turn. One that's there is opened as it is, so only
    // the rest are new. Nothing typed, or Esc, goes back to the folder it was asked in. False when one that's there
    // couldn't be opened, which is said
    private async Task<bool> MakeAsync(Prompts prompts, CancellationToken cancellationToken)
    {
        var before = prompts.Here();
        string[] names;
        var escGoesBack = prompts.EscGoesBack;
        prompts.EscGoesBack = true;
        try
        {
            while (true)
            {
                var typed = await prompts.AskAsync(
                    "Name of the new folder",
                    cancellationToken,
                    hint: $"Such as Backups, or Backups{Separator}Laptop for one inside another. It's made once it's chosen.");
                names = Split(typed);
                if (!names.Any(name => name is "." or ".."))
                {
                    break;
                }

                prompts.Error("Give the name without . or ..");
            }
        }
        catch (GoingBackException)
        {
            names = [];
        }
        finally
        {
            prompts.EscGoesBack = escGoesBack;
        }

        prompts.Erase(before);
        foreach (var name in names)
        {
            var here = _levels[^1];
            if (Existing(here.Listing, name) is { } there)
            {
                if (!await OpenAsync(here, there, prompts, cancellationToken))
                {
                    return false;
                }

                continue;
            }

            _levels.Add(new Level(here.Path + name + Separator, name, New: true, null));
            _from = null;
        }

        return true;
    }

    // \ divides folders only for local on Windows. Elsewhere it can be in a name
    private string[] Split(string typed) =>
        typed.Split(Separator == "\\" ? ['/', '\\'] : ['/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // As typed before another form of it, because a remote that minds case can hold both. macOS and Windows can write
    // the same accented name two ways
    private static string? Existing(ListFoldersResult? listing, string name)
    {
        var folders = Folders(listing);
        var formed = name.Normalize(NormalizationForm.FormC);
        return folders.FirstOrDefault(folder => folder == name)
            ?? folders.FirstOrDefault(folder => folder.Normalize(NormalizationForm.FormC) == formed)
            ?? (listing?.IgnoresCase == true
                ? folders.FirstOrDefault(folder => string.Equals(folder.Normalize(NormalizationForm.FormC), formed, StringComparison.OrdinalIgnoreCase))
                : null);
    }

    private static readonly Way[] Ways = [Way.Browse, Way.Type];

    // What Esc chooses, not among the ways
    private static readonly Way GoBack = new("Back");

    private static readonly Pick Up = new(PickKind.Up, "");

    // Path ends in the separator unless it's the top. Listing is null for a new folder
    private sealed record Level(string Path, string Name, bool New, ListFoldersResult? Listing);

    private sealed class Way(string label)
    {
        public static readonly Way Browse = new("Browse the remote's folders");

        public static readonly Way Type = new("Type a path");

        public string Label => label;
    }

    private enum PickKind
    {
        Use,
        New,
        Up,
        Folder,
        Heading,
    }

    // Folder is its name as listed
    private sealed record Pick(PickKind Kind, string Label, string? Folder = null, string? Note = null);
}
