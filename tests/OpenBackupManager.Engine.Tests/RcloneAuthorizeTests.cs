using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenBackupManager.Rclone;

namespace OpenBackupManager.Engine.Tests;

public class RcloneAuthorizeTests
{
    private const string Token = """{"access_token":"made-up","token_type":"bearer"}""";

    [Test]
    public void ItsOptionsWithASignIn_HaveOne() =>
        Assert.That(RcloneAuthorize.HasSignIn(Encoded(new() { ["token"] = Token })), Is.True);

    // As rclone takes out any whitespace, such as where a terminal wrapped it
    [Test]
    public void ItsOptionsSplitOverLines_HaveOne()
    {
        var encoded = Encoded(new() { ["token"] = Token });

        Assert.That(RcloneAuthorize.HasSignIn($"  {encoded[..20]}\n{encoded[20..]} \r\n"), Is.True);
    }

    // Such as the command's own, which rclone would take as signed in, with no token
    [Test]
    public void OptionsWithoutASignIn_HaveNone() =>
        Assert.That(RcloneAuthorize.HasSignIn(Encoded(new() { ["client_id"] = "id", ["access_scopes"] = "Files.ReadWrite.All" })), Is.False);

    [Test]
    public void AnEmptySignIn_IsNone() =>
        Assert.That(RcloneAuthorize.HasSignIn(Encoded(new() { ["token"] = "" })), Is.False);

    // As rclone authorize prints it without the remote's options
    [Test]
    public void AToken_IsOne() =>
        Assert.That(RcloneAuthorize.HasSignIn(Token), Is.True);

    [Test]
    public void JsonWithoutAToken_IsNone() =>
        Assert.That(RcloneAuthorize.HasSignIn("""{"token_type":"bearer"}"""), Is.False);

    // Such as from one character of it pasted wrongly, whose bytes then aren't text
    [Test]
    public void ASignInThatIsntText_IsNone()
    {
        byte[] json = [.. Encoding.UTF8.GetBytes("""{"token":"""), (byte)'"', 0xE1, (byte)'"', (byte)'}'];

        Assert.That(RcloneAuthorize.HasSignIn(Convert.ToBase64String(json).TrimEnd('=')), Is.False);
    }

    [Test]
    public void ATokenThatIsntText_IsNone() =>
        Assert.That(RcloneAuthorize.HasSignIn("""{"access_token":"\ud800"}"""), Is.False);

    [TestCase("")]
    [TestCase("x8")]
    [TestCase("Paste the following into your remote machine --->")]
    [TestCase("<---End paste")]
    [TestCase("[\"made-up\"]")]
    public void AnythingElse_IsNone(string printed) =>
        Assert.That(RcloneAuthorize.HasSignIn(printed), Is.False);

    // In both forms, as the bundled rclone prints them, so a change in what it prints fails here, rather than every
    // sign-in pasted being refused. Through a token server of the test's own, which signs nobody in
    [Test]
    public async Task WhatTheBundledRclonePrints_HasASignIn()
    {
        using var tokens = new TcpListener(IPAddress.Loopback, 0);
        tokens.Start();
        var serving = SetupsTests.ServeATokenAsync(tokens);
        var folder = Directory.CreateTempSubdirectory("obm-authorize-").FullName;
        try
        {
            var options = Encoded(new()
            {
                ["client_id"] = "id",
                ["client_secret"] = "secret",
                ["token_url"] = $"http://127.0.0.1:{((IPEndPoint)tokens.LocalEndpoint).Port}/token",
            });
            // A config of its own, because without one rclone makes its config folder in the real home
            var start = new ProcessStartInfo(
                BundledRclone.FilePath, ["authorize", "dropbox", options, "--auth-no-open-browser", "--config", Path.Combine(folder, "rclone.conf")])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var rclone = Process.Start(start) ?? throw new InvalidOperationException("rclone didn't start");
            var output = rclone.StandardOutput.ReadToEndAsync();
            // The link it's waiting at, in its log
            string? state = null;
            while (state is null && await rclone.StandardError.ReadLineAsync() is { } line)
            {
                state = line.Contains("state=", StringComparison.Ordinal) ? line.Split("state=")[1].Trim() : null;
            }

            var log = rclone.StandardError.ReadToEndAsync();
            using var browser = new HttpClient();
            using var signedIn = await browser.GetAsync($"http://127.0.0.1:53682/?state={state}&code=code");
            await rclone.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await serving.WaitAsync(TimeSpan.FromSeconds(15));
            var lines = (await output).ReplaceLineEndings("\n").Split('\n');
            var printed = lines.SkipWhile(line => line != "Paste the following into your remote machine --->").Skip(1).FirstOrDefault() ?? "";
            // What it prints without the remote's options, as it does for a command given none
            var token = JsonSerializer.Deserialize<Dictionary<string, string>>(Convert.FromBase64String(printed + new string('=', (4 - (printed.Length % 4)) % 4)))!["token"];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rclone.ExitCode, Is.Zero, await log);
                Assert.That(RcloneAuthorize.HasSignIn(printed), Is.True, printed);
                Assert.That(RcloneAuthorize.HasSignIn(token), Is.True, token);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // As rclone writes options, in base64 without padding
    private static string Encoded(Dictionary<string, string> options) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(options))).TrimEnd('=');
}
