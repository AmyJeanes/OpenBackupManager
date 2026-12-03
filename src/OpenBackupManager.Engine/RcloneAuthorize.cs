using System.Text;
using System.Text.Json;

namespace OpenBackupManager.Engine;

// What rclone authorize prints on another device, to paste into a setup: base64 of a JSON object of config values, the
// sign-in being its token, from a command given the remote's options, or else the token's own JSON, from one without.
// rclone takes any such object as signed in, even one with no token, such as the command's own options
internal static class RcloneAuthorize
{
    // Only whether there's one, as the remote's the judge of whether it works
    public static bool HasSignIn(string printed)
    {
        // As rclone reads it, without any whitespace, in base64 without padding
        var compact = string.Concat(printed.Where(character => !char.IsWhiteSpace(character)));
        if (Base64(compact) is { } decoded && Text(Object(decoded), "token") is { } token)
        {
            return token.Length > 0;
        }

        return Text(Object(Encoding.UTF8.GetBytes(printed)), "access_token") is { Length: > 0 };
    }

    private static byte[]? Base64(string text)
    {
        if (text.Length % 4 == 1)
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(text + new string('=', (4 - (text.Length % 4)) % 4));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // Null when it isn't a JSON object
    private static JsonElement? Object(byte[] json)
    {
        try
        {
            using var parsed = JsonDocument.Parse(json);
            return parsed.RootElement.ValueKind == JsonValueKind.Object ? parsed.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Null too when its bytes aren't text, such as from one character of it pasted wrongly
    private static string? Text(JsonElement? json, string name)
    {
        if (json is not { } found || !found.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
