using System.Net;

namespace OpenBackupManager.Engine;

// Ours in place of rclone's bare "Success!" once someone's signed in in the browser, named for the type
internal static class SignInPage
{
    // rclone's, which it reads for every type that signs in in a browser and leaves out of the remote's config, so it's
    // given to every setup
    internal const string Option = "config_template";

    private static readonly string Template = Load();

    // Unless the page was given, such as someone's own
    public static Dictionary<string, string> With(Dictionary<string, string> parameters, string typeName)
    {
        parameters.TryAdd(Option, For(typeName));
        return parameters;
    }

    // Braces too as entities, so a name can't be read as part of rclone's template
    internal static string For(string typeName) =>
        Template.Replace("{type}", WebUtility.HtmlEncode(typeName).Replace("{", "&#123;").Replace("}", "&#125;"));

    // On one line, as rclone refuses an option with a line break in it
    private static string Load()
    {
        using var stream = typeof(SignInPage).Assembly.GetManifestResourceStream("SignInPage.html")!;
        using var reader = new StreamReader(stream);
        return string.Join(' ', reader.ReadToEnd().Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
    }
}
