using Microsoft.Extensions.Hosting;
using OpenBackupManager.Core;
using OpenBackupManager.Core.Protocol;

namespace OpenBackupManager.Engine.Tests;

public class BackendsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private AppPaths _home = null!;
    private IHost? _engine;

    [SetUp]
    public async Task SetUp()
    {
        _home = AppPaths.InHome(Path.Combine(Path.GetTempPath(), "obm-backends-" + Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(_home.Config);
        await File.WriteAllTextAsync(_home.ConfigFile, "secret-store = \"file\"\n");
        _engine = EngineHost.Build(_home);
        await _engine.StartAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_engine is not null)
        {
            await _engine.StopAsync();
            _engine.Dispose();
            _engine = null;
        }

        TestFolders.Delete(_home.State);
    }

    [Test]
    public async Task TheOptimisedOnes_ComeFirst_InTheirPresetsWords_ThenTheRestByTierAndName()
    {
        using var client = await ConnectAsync();

        var backends = (await client.ListBackendsAsync(CancellationToken.None)).Backends;

        BackendInfo[] optimised =
        [
            new("onedrive", "OneDrive", Optimised: true, 1, new Uri("https://rclone.org/onedrive/"),
                Description: "Your own OneDrive, personal or work or school, signed in to in your browser"),
            new("local", "Local or network folder", Optimised: true, 1, new Uri("https://rclone.org/local/"),
                Description: "A folder on this computer, another drive, or a NAS mounted as a drive", Title: "A folder on this computer or a NAS"),
        ];
        var rest = backends.Skip(2).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(backends.Take(2), Is.EqualTo(optimised));
            Assert.That(rest.Select(backend => backend.Tier), Is.Ordered);
            foreach (var tier in rest.GroupBy(backend => backend.Tier))
            {
                Assert.That(tier.Select(backend => backend.Name), Is.Ordered.Using<string>(StringComparer.OrdinalIgnoreCase), $"Tier {tier.Key}");
            }

            Assert.That(rest.Any(backend => backend.Optimised || backend.Description is not null), Is.False);
            Assert.That(rest.Single(backend => backend.Type == "mega").Tier, Is.EqualTo(2));
            Assert.That(rest.Single(backend => backend.Type == "gcs").Docs, Is.EqualTo(new Uri("https://rclone.org/googlecloudstorage/")));
        }
    }

    [Test]
    public async Task WhatABackendCantDo_IsRclones()
    {
        using var client = await ConnectAsync();

        var backends = (await client.ListBackendsAsync(CancellationToken.None)).Backends.ToDictionary(backend => backend.Type);

        using (Assert.EnterMultipleScope())
        {
            // Neither modified times nor checksums
            Assert.That(backends["mega"].CanSync, Is.False);
            // Neither a move nor a copy on the server
            Assert.That(backends["netstorage"].CanVersion, Is.False);
            // Copies without moving, which still keeps an old version on the server
            Assert.That(backends["s3"].CanVersion, Is.True);
            Assert.That(backends["drive"].CanSync && backends["drive"].CanVersion, Is.True);
        }
    }

    [Test]
    public async Task ADescriptionThatGoesOnToNameProviders_IsListedWithoutThem()
    {
        using var client = await ConnectAsync();

        var backends = (await client.ListBackendsAsync(CancellationToken.None)).Backends;

        Assert.That(backends.Single(backend => backend.Type == "s3").Name, Is.EqualTo("Amazon S3 Compliant Storage Providers"));
    }

    // A wrapper, an old name, one rclone no longer maintains, one its tests can't run on, and its in-memory one
    [TestCase("crypt")]
    [TestCase("tardigrade")]
    [TestCase("gphotos")]
    [TestCase("http")]
    [TestCase("memory")]
    public async Task OnesRcloneRatesOut_AreLeftOut(string type)
    {
        using var client = await ConnectAsync();

        var backends = (await client.ListBackendsAsync(CancellationToken.None)).Backends;

        Assert.That(backends.Select(backend => backend.Type), Has.No.Member(type));
    }

    [TestCase("Tier 1", 1)]
    [TestCase("Unrated", null)]
    public void ATier_IsReadFromRclonesRating(string rating, int? tier) => Assert.That(Backends.Tier(rating), Is.EqualTo(tier));

    [Test]
    public async Task TheRcloneAsked_IsntLeftRunning()
    {
        using var client = await ConnectAsync();

        await client.ListBackendsAsync(CancellationToken.None);

        Assert.That(File.Exists(RunFolder.Socket(_home, "backends.sock")), Is.False);
    }

    private async Task<EngineClient> ConnectAsync() =>
        await EngineClient.ConnectAsync(_home, Timeout, CancellationToken.None) ?? throw new AssertionException("The engine isn't running");
}
