using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace PartitionPilot.Tests;

[Collection(ShellSettingsFileCollection.Name)]
public sealed class UpdateManifestTrustTests : IDisposable
{
    private const string Version = "99.0.0";
    private const string Installed = "98.0.0";
    private const string Package = "PartitionPilot-99.0.0-full.nupkg";
    private static readonly string PackageHash = new('A', 64);
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly ManifestHandler _handler = new();

    public UpdateManifestTrustTests()
    {
        UpdateService.NetworkAllowed = true;
        UpdateService.HandlerOverride = _handler;
    }

    public void Dispose()
    {
        UpdateService.NetworkAllowed = false;
        UpdateService.HandlerOverride = null;
    }

    [Fact]
    public async Task AManifestSignedByTheKey_ThatListsThePackage_LetsTheDownloadStart()
    {
        var (privateKey, publicKey) = KeyPair();
        _handler.Body = Signed(Manifest(), privateKey);

        var decision = await Check(publicKey);

        Assert.True(decision.MayDownload);
        Assert.Equal(ManifestTrust.Trusted, decision.Trust);
        Assert.Equal(UpdateService.BuildManifestUrl(Version), Assert.Single(_handler.Requested));
    }

    [Theory]
    [InlineData("wrong signature")]
    [InlineData("expired")]
    [InlineData("older than the running version")]
    [InlineData("package hash not listed")]
    [InlineData("no manifest")]
    public async Task AManifestThatDoesntCheckOut_StopsTheDownload(string problem)
    {
        var (privateKey, publicKey) = KeyPair();
        var (otherKey, _) = KeyPair();
        var manifest = Manifest(problem == "older than the running version" ? "97.0.0" : Version);
        if (problem == "expired")
            manifest.ExpiresAt = Now.AddDays(-1);
        if (problem == "package hash not listed")
            manifest.Artifacts[0].Sha256 = new string('B', 64);

        _handler.Body = problem == "no manifest"
            ? null
            : Signed(manifest, problem == "wrong signature" ? otherKey : privateKey);

        var decision = await Check(publicKey);

        Assert.False(decision.MayDownload);
        Assert.Equal(ManifestTrust.Rejected, decision.Trust);
    }

    [Fact]
    public async Task WithoutACompiledKey_TheChannelIsUnsigned_AndNothingIsFetched()
    {
        var decision = await Check(UpdateService.ReleaseManifestPublicKeyPem);

        Assert.True(decision.MayDownload);
        Assert.Equal(ManifestTrust.Unsigned, decision.Trust);
        Assert.Empty(_handler.Requested);
    }

    private static Task<UpdateTrustDecision> Check(string publicKey) =>
        UpdateService.CheckPackageTrustAsync(Version, Package, PackageHash.ToLowerInvariant(), publicKey, Installed, Now,
            ct: TestContext.Current.CancellationToken);

    private static ReleaseArtifactManifest Manifest(string version = Version) => new()
    {
        AppVersion = version,
        GeneratedAt = Now.AddDays(-2),
        SigningStatus = "SignedWithConfiguredCertificate",
        Artifacts =
        [
            new ReleaseArtifactEntry { FileName = $"PartitionPilot-{version}-full.nupkg", Length = 100, Sha256 = PackageHash },
            new ReleaseArtifactEntry { FileName = $"PartitionPilot-{version}-Setup.exe", Length = 200, Sha256 = new string('C', 64) }
        ]
    };

    private static string Signed(ReleaseArtifactManifest manifest, string privateKey)
    {
        ReleaseManifestSigning.Sign(manifest, privateKey);
        return JsonSerializer.Serialize(manifest);
    }

    private static (string PrivateKeyPem, string PublicKeyPem) KeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportECPrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    /// <summary>Serves the manifest, or a 404 when there is none, and records what was asked for.</summary>
    private sealed class ManifestHandler : HttpMessageHandler
    {
        public string? Body { get; set; }
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.ToString());
            return Task.FromResult(Body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body) });
        }
    }
}
