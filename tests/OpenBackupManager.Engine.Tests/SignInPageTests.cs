namespace OpenBackupManager.Engine.Tests;

public class SignInPageTests
{
    // rclone refuses an option with a line break in it
    [Test]
    public void ThePage_IsOneLine_NamedForTheType()
    {
        var page = SignInPage.For("Google Drive");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page, Does.Not.Contain('\n').And.Not.Contain('\r'));
            Assert.That(page, Does.Contain("<h1>Signed in to Google Drive</h1>").And.Contain("<h1>Couldn't sign in to Google Drive</h1>"));
            Assert.That(page, Does.Not.Contain("{type}"));
            // Inline, as the page is served from this computer
            Assert.That(page, Does.Contain("<link rel=\"icon\" href=\"data:image/svg+xml,"));
        }
    }

    // Neither HTML nor part of rclone's template
    [Test]
    public void ATypesName_IsOnlyText()
    {
        var page = SignInPage.For("<b>{{.Code}}</b>");

        Assert.That(page, Does.Contain("Signed in to &lt;b&gt;&#123;&#123;.Code&#125;&#125;&lt;/b&gt;").And.Not.Contain("{{.Code}}"));
    }

    [Test]
    public void APageGiven_IsKept()
    {
        var parameters = SignInPage.With(new Dictionary<string, string> { [SignInPage.Option] = "<p>Mine</p>" }, "OneDrive");

        Assert.That(parameters[SignInPage.Option], Is.EqualTo("<p>Mine</p>"));
    }
}
