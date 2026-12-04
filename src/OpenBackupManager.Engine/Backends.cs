using System.Globalization;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;
using OpenBackupManager.Rclone;

namespace OpenBackupManager.Engine;

// The backends setup offers: the Optimised ones, then the rest of the bundled rclone's, hidden by rclone's own ratings,
// so its updates change the list without a list of names here
internal sealed class Backends(AppPaths paths)
{
    // CI tests these, and each has a preset. local is another drive or a mounted NAS
    private static readonly string[] Optimised = ["onedrive", "local"];

    // rclone's fs.ModTimeNotSupported, a precision of 100 years
    private const long NoModTimes = 3_153_600_000_000_000_000;

    private readonly Lock _lock = new();
    private Task<IReadOnlyList<BackendInfo>>? _list;

    // Asked of rclone once, and again only after it failed
    public Task<IReadOnlyList<BackendInfo>> ListAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_list is null or { IsFaulted: true })
            {
                _list = AskRcloneAsync();
            }

            return _list.WaitAsync(cancellationToken);
        }
    }

    private async Task<IReadOnlyList<BackendInfo>> AskRcloneAsync()
    {
        // Its names can't be a remote's id (those have no underscores). No config, because it only lists backends
        var options = new RcdOptions(
            BundledRclone.FilePath,
            RunFolder.Socket(paths, "backends.sock"),
            "",
            Path.Combine(paths.Cache, "rclone", "_backends"),
            Path.Combine(paths.Logs, "rclone-_backends.log"),
            Remotes.UserAgent);
        RunFolder.Create(paths);
        PrivateFiles.CreateFolder(paths.Logs);

        // Not stopped by whoever asked first, because the next to ask waits on the same answer
        await using var rcd = await Rcd.StartAsync(options, CancellationToken.None);
        var providers = (await rcd.Client.ProvidersAsync(CancellationToken.None)).Providers;
        return
        [
            .. providers
                .Where(Offered)
                .Select(Info)
                .OrderBy(backend => backend.Optimised ? Array.IndexOf(Optimised, backend.Type) : Optimised.Length)
                .ThenBy(backend => backend.Optimised ? 0 : backend.Tier)
                .ThenBy(backend => backend.Title ?? backend.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    // An Optimised one in its preset's words. rclone says nothing it lacks for one it hasn't filled its features in for
    private static BackendInfo Info(Provider provider)
    {
        var optimised = Optimised.Contains(provider.Prefix);
        var preset = optimised ? Preset.For(provider.Prefix) : null;
        var overview = provider.Overview;
        return new BackendInfo(
            provider.Prefix,
            preset?.Name ?? Listed(provider.Description),
            optimised,
            Tier(overview.Tier)!.Value,
            Docs(provider),
            CanSync: overview.Precision != NoModTimes || overview.Hashes is { Count: > 0 },
            CanVersion: overview.Features is not { } features || features.Contains("Move") || features.Contains("Copy"),
            Description: preset?.Description,
            Title: preset?.Title);
    }

    // Such as Amazon S3 Compliant Storage Providers, without the sixty or so it goes on to name
    internal static string Listed(string description) => description.Split(" including ", 2)[0];

    // Not a wrapper, such as crypt, which comes later as part of setting up a remote; not an old name for another; not
    // one rclone no longer maintains (tier 5) or rates some other way; not one its tests can't run on (only the
    // read-only ones); and not memory, rclone's own for testing, which loses everything whenever its rclone stops
    private static bool Offered(Provider provider) =>
        !provider.Overview.Virtual && !provider.Hide && Tier(provider.Overview.Tier) < 5 && provider.Overview.IntegrationTests != "N/A"
        && provider.Prefix != "memory";

    // Named as rclone names the backend, without its spaces, such as rclone.org/googlecloudstorage
    private static Uri Docs(Provider provider) => new($"https://rclone.org/{provider.Name.Replace(" ", "", StringComparison.Ordinal)}/");

    // Such as "Tier 1", or null for a rating that isn't, so only that backend is left out rather than the list failing
    internal static int? Tier(string rating) =>
        int.TryParse(rating.Split(' ')[^1], CultureInfo.InvariantCulture, out var tier) ? tier : null;
}
