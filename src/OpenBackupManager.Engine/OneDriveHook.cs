using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenBackupManager.Rclone;

namespace OpenBackupManager.Engine;

// OneDrive's drive, answered with the one Microsoft calls the account's own, because rclone lists Microsoft's hidden
// drives first, such as a retention library also named OneDrive. Asked when it can't be found, offering only the
// drives named OneDrive
internal sealed class OneDriveHook([FromKeyedServices(OneDriveHook.GraphClient)] HttpClient graph) : IPresetHook
{
    // Microsoft Graph's, as the engine's services name it
    public const string GraphClient = "microsoft-graph";

    private const string DriveQuestion = "config_driveid";

    // The global cloud's, the only one the preset signs in to
    private static readonly Uri MeDrive = new("https://graph.microsoft.com/v1.0/me/drive");

    // Not for one rclone asks again with an error, which the same answer would only repeat
    public async Task<Hooked> AskingAsync(
        Rclone.SetupQuestion asked, Func<CancellationToken, Task<Dictionary<string, string>>> config, CancellationToken cancellationToken)
    {
        if (asked.Name != DriveQuestion)
        {
            return Hooked.Ask(asked);
        }

        if (asked.Error is not null)
        {
            return Hooked.Ask(Narrowed(asked));
        }

        string drive;
        try
        {
            drive = await FindAsync(graph, (await config(cancellationToken)).GetValueOrDefault("token"), cancellationToken);
        }
        catch (Exception e) when (e is RcloneException or HttpRequestException or InvalidDataException or JsonException
            || (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Hooked.Ask(Narrowed(asked), $"the account's own drive couldn't be found: {e.Message.TrimEnd('.')}");
        }

        return asked.Choices.Any(choice => choice.Value == drive)
            ? Hooked.Answered(asked, drive)
            : Hooked.Ask(Narrowed(asked), "the account's own drive isn't one of those rclone found");
    }

    // Its id, from the token rclone saved as it signed in
    internal static async Task<string> FindAsync(HttpClient http, string? token, CancellationToken cancellationToken)
    {
        string? access;
        try
        {
            using var json = JsonDocument.Parse(token ?? "");
            access = json.RootElement.TryGetProperty("access_token", out var value) ? value.GetString() : null;
        }
        // Not its message, which could quote the token
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            access = null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, MeDrive);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access ?? throw new InvalidDataException("rclone's sign-in token couldn't be read"));
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var drive = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        return drive.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } found
            ? found
            : throw new InvalidDataException("Microsoft didn't say the drive's id");
    }

    // rclone names each drive and its type, such as OneDrive (business). All of them when none is named OneDrive
    internal static Rclone.SetupQuestion Narrowed(Rclone.SetupQuestion asked)
    {
        var named = asked.Choices.Where(choice => choice.Help.StartsWith("OneDrive (", StringComparison.Ordinal)).ToList();
        return named.Count == 0
            ? asked
            : asked with { Choices = named, Default = named.Exists(choice => choice.Value == asked.Default) ? asked.Default : named[0].Value };
    }
}
