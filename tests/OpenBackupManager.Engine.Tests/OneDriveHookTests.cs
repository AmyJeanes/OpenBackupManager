using System.Net;
using OpenBackupManager.Rclone;

namespace OpenBackupManager.Engine.Tests;

public class OneDriveHookTests
{
    private const string Token = "{\"access_token\":\"the-access-token\",\"token_type\":\"Bearer\"}";

    // As a work account with a retention policy lists them, both named OneDrive, the retention library first
    [Test]
    public async Task TheDrive_IsAnsweredWithTheAccountsOwn()
    {
        var graph = new FakeGraph(HttpStatusCode.OK, "{\"id\":\"b!own\",\"name\":\"OneDrive\",\"driveType\":\"business\"}");
        var asked = Drives(("b!retention", "OneDrive (business)"), ("b!own", "OneDrive (business)"));
        using var http = new HttpClient(graph);

        var hooked = await new OneDriveHook(http).AskingAsync(asked, Config(Token), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooked.Answer, Is.EqualTo("b!own"));
            Assert.That(graph.Asked?.RequestUri, Is.EqualTo(new Uri("https://graph.microsoft.com/v1.0/me/drive")));
            Assert.That(graph.Asked?.Headers.Authorization?.ToString(), Is.EqualTo("Bearer the-access-token"));
        }
    }

    [Test]
    public async Task AnotherQuestion_IsAskedAsItIs()
    {
        var graph = new FakeGraph(HttpStatusCode.OK, "{}");
        var asked = Drives(("a", "OneDrive (personal)")) with { Name = "config_is_local" };
        using var http = new HttpClient(graph);

        var hooked = await new OneDriveHook(http).AskingAsync(asked, Config(Token), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooked, Is.EqualTo(Hooked.Ask(asked)));
            Assert.That(graph.Asked, Is.Null);
        }
    }

    // Such as when the drive couldn't be read, which answering the same again would only repeat
    [Test]
    public async Task TheDriveAskedAgainWithAnError_IsAsked()
    {
        var graph = new FakeGraph(HttpStatusCode.OK, "{\"id\":\"b!own\"}");
        var asked = Drives(("b!retention", "PreservationHoldLibrary (business)"), ("b!own", "OneDrive (business)")) with { Error = "Failed to query root for drive" };
        using var http = new HttpClient(graph);

        var hooked = await new OneDriveHook(http).AskingAsync(asked, Config(Token), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooked.Answer, Is.Null);
            Assert.That(hooked.Asked.Choices, Is.EqualTo((SetupChoice[])[new("b!own", "OneDrive (business)")]));
            Assert.That(graph.Asked, Is.Null);
        }
    }

    // Such as a work account whose OneDrive hasn't been made yet
    [Test]
    public async Task WhenMicrosoftHasNone_ItsAsked_SayingWhy()
    {
        var graph = new FakeGraph(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"itemNotFound\"}}");
        var asked = Drives(("b!own", "OneDrive (business)"));
        using var http = new HttpClient(graph);

        var hooked = await new OneDriveHook(http).AskingAsync(asked, Config(Token), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooked.Answer, Is.Null);
            Assert.That(hooked.Why, Does.StartWith("the account's own drive couldn't be found: ").And.Contain("404"));
        }
    }

    [Test]
    public async Task WhenItsOwnIsntAmongThem_ItsAsked_SayingWhy()
    {
        var graph = new FakeGraph(HttpStatusCode.OK, "{\"id\":\"b!other\"}");
        var asked = Drives(("b!own", "OneDrive (business)"));
        using var http = new HttpClient(graph);

        var hooked = await new OneDriveHook(http).AskingAsync(asked, Config(Token), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooked.Answer, Is.Null);
            Assert.That(hooked.Why, Is.EqualTo("the account's own drive isn't one of those rclone found"));
        }
    }

    // Without saying what it was
    [TestCase("not a token")]
    [TestCase("{\"refresh_token\":\"x\"}")]
    [TestCase(null)]
    public async Task ATokenItCantRead_IsAsked_SayingWhy(string? token)
    {
        var graph = new FakeGraph(HttpStatusCode.OK, "{\"id\":\"b!own\"}");
        var asked = Drives(("b!own", "OneDrive (business)"));
        using var http = new HttpClient(graph);

        var hooked = await new OneDriveHook(http).AskingAsync(asked, Config(token), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooked.Why, Is.EqualTo("the account's own drive couldn't be found: rclone's sign-in token couldn't be read"));
            Assert.That(graph.Asked, Is.Null);
        }
    }

    // As a personal account lists them, where Bundles is the same drive as OneDrive and the rest are Microsoft's own
    [Test]
    public void Asked_ItOffersOnlyThoseNamedOneDrive()
    {
        var asked = Drives(("own", "Bundles_1 (personal)"), ("own_meta", "ODCMetadataArchive (personal)"), ("own", "OneDrive (personal)"), ("own_2", "x (personal)"));

        var offered = OneDriveHook.Narrowed(asked);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(offered.Choices, Is.EqualTo((SetupChoice[])[new("own", "OneDrive (personal)")]));
            Assert.That(offered.Default, Is.EqualTo("own"));
        }
    }

    // Such as a work account with two, where rclone found which is the account's own
    [Test]
    public void Asked_ItKeepsRclonesDefault_WhenItsNamedOneDrive()
    {
        var asked = Drives(("b!other", "OneDrive (business)"), ("b!own", "OneDrive (business)")) with { Default = "b!own" };

        Assert.That(OneDriveHook.Narrowed(asked).Default, Is.EqualTo("b!own"));
    }

    [Test]
    public void Asked_ItStartsOnTheFirstNamedOneDrive_WhenRclonesDefaultIsnt()
    {
        var asked = Drives(("b!retention", "PreservationHoldLibrary (business)"), ("b!own", "OneDrive (business)"));

        Assert.That(OneDriveHook.Narrowed(asked).Default, Is.EqualTo("b!own"));
    }

    [Test]
    public void Asked_WithNoneNamedOneDrive_ItOffersThemAll()
    {
        var asked = Drives(("a", "Documents (documentLibrary)"), ("b", "Teams Wiki Data (documentLibrary)"));

        Assert.That(OneDriveHook.Narrowed(asked), Is.EqualTo(asked));
    }

    // rclone's default is the first
    private static Rclone.SetupQuestion Drives(params (string Id, string Label)[] drives) => new(
        "config_driveid",
        "Select drive you want to use",
        drives[0].Id,
        [.. drives.Select(drive => new SetupChoice(drive.Id, drive.Label))],
        Required: false,
        IsPassword: false,
        Exclusive: true,
        "string");

    private static Func<CancellationToken, Task<Dictionary<string, string>>> Config(string? token) =>
        _ => Task.FromResult<Dictionary<string, string>>(token is null ? [] : new() { ["token"] = token });

    private sealed class FakeGraph(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
