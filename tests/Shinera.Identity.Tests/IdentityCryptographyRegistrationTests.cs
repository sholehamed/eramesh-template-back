using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Modules.System.Identity;
using OpenIddict.Server;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class IdentityCryptographyRegistrationTests
{
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Deployed_environments_reject_missing_cryptography_settings(string environment)
    {
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() => services.AddIdentityCryptography(
            new ConfigurationBuilder().Build(), new TestEnvironment(environment)));
        Assert.Contains("Identity:DataProtection:KeyRingPath", error.Message);
    }

    [Fact]
    public void Development_retains_local_defaults_without_mounted_secrets()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIdentityCryptography(new ConfigurationBuilder().Build(),
            new TestEnvironment(Environments.Development));
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IDataProtectionProvider>());
    }

    [Fact]
    public void Deployed_registration_uses_separate_certificates_and_encrypted_persistent_cookie_keys()
    {
        using var fixture = new CertificateFixture();
        using var first = Build(fixture.Settings);
        using var second = Build(fixture.Settings);
        var configured = new OpenIddictServerOptions();
        // Inspect the actual registered server-option callbacks without
        // substituting a fake OpenIddict key or opening a database.
        foreach (var configure in first.GetServices<IConfigureOptions<OpenIddictServerOptions>>())
            configure.Configure(configured);
        Assert.Equal(fixture.SigningThumbprint,
            Assert.IsType<X509SecurityKey>(Assert.Single(configured.SigningCredentials).Key).Certificate.Thumbprint);
        Assert.Equal(fixture.EncryptionThumbprint,
            Assert.IsType<X509SecurityKey>(Assert.Single(configured.EncryptionCredentials).Key).Certificate.Thumbprint);

        var firstProtector = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("test.browser.ticket");
        var protectedValue = firstProtector.Protect("synthetic-login");
        var ringFiles = Directory.GetFiles(fixture.RingPath, "key-*.xml");
        Assert.NotEmpty(ringFiles);
        Assert.All(ringFiles, path => Assert.Contains(
            XDocument.Load(path).Descendants(), node => node.Name.LocalName == "encryptedSecret"));

        // Independent service providers with a shared mounted ring and
        // identical application discriminator can read a pre-restart ticket.
        var secondProtector = second.GetRequiredService<IDataProtectionProvider>().CreateProtector("test.browser.ticket");
        Assert.Equal("synthetic-login", secondProtector.Unprotect(protectedValue));
        var isolatedSettings = new Dictionary<string, string?>(fixture.Settings)
        {
            ["Identity:DataProtection:ApplicationName"] = "other-fixture-environment"
        };
        using var isolated = Build(isolatedSettings);
        Assert.ThrowsAny<CryptographicException>(() => isolated.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("test.browser.ticket").Unprotect(protectedValue));
    }

    [Fact]
    public void Wrong_password_missing_path_wrong_key_usage_and_reused_keys_fail_closed()
    {
        using var fixture = new CertificateFixture();
        var wrongPassword = new Dictionary<string, string?>(fixture.Settings)
        {
            ["Identity:Certificates:SigningPassword"] = "wrong-fixture-secret"
        };
        var error = Assert.Throws<InvalidOperationException>(() => Build(wrongPassword));
        Assert.DoesNotContain("wrong-fixture-secret", error.ToString());

        var noRing = new Dictionary<string, string?>(fixture.Settings)
        {
            ["Identity:DataProtection:KeyRingPath"] = Path.Combine(fixture.RingPath, "not-mounted")
        };
        Assert.Throws<InvalidOperationException>(() => Build(noRing));

        var wrongUsage = new Dictionary<string, string?>(fixture.Settings)
        {
            ["Identity:Certificates:SigningPath"] = fixture.Settings["Identity:Certificates:EncryptionPath"]
        };
        Assert.Throws<InvalidOperationException>(() => Build(wrongUsage));

        var reuse = new Dictionary<string, string?>(fixture.Settings)
        {
            ["Identity:DataProtection:CertificatePath"] = fixture.Settings["Identity:Certificates:EncryptionPath"]
        };
        Assert.Throws<InvalidOperationException>(() => Build(reuse));
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configure = services.AddIdentityCryptography(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            new TestEnvironment(Environments.Production));
        services.AddOpenIddict().AddServer(configure);
        return services.BuildServiceProvider();
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Foundation.Tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CertificateFixture : IDisposable
    {
        private const string Password = "synthetic-pfx-password";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "foundation-crypto-" + Guid.NewGuid().ToString("N"));
        public string RingPath { get; }
        public string SigningThumbprint { get; }
        public string EncryptionThumbprint { get; }
        public Dictionary<string, string?> Settings { get; }

        public CertificateFixture()
        {
            RingPath = Path.Combine(_root, "ring");
            Directory.CreateDirectory(RingPath);
            var (signing, signingThumbprint) = CreatePfx("signing", X509KeyUsageFlags.DigitalSignature);
            var (encryption, encryptionThumbprint) = CreatePfx("encryption", X509KeyUsageFlags.KeyEncipherment);
            var (protection, _) = CreatePfx("protection", X509KeyUsageFlags.KeyEncipherment);
            SigningThumbprint = signingThumbprint;
            EncryptionThumbprint = encryptionThumbprint;
            Settings = new()
            {
                ["Identity:Certificates:SigningPath"] = signing,
                ["Identity:Certificates:SigningPassword"] = Password,
                ["Identity:Certificates:EncryptionPath"] = encryption,
                ["Identity:Certificates:EncryptionPassword"] = Password,
                ["Identity:DataProtection:CertificatePath"] = protection,
                ["Identity:DataProtection:CertificatePassword"] = Password,
                ["Identity:DataProtection:KeyRingPath"] = RingPath,
                ["Identity:DataProtection:ApplicationName"] = "foundation-crypto-fixture"
            };
        }

        private (string Path, string Thumbprint) CreatePfx(string name, X509KeyUsageFlags usage)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            var path = Path.Combine(_root, name + ".pfx");
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, Password));
            return (path, cert.Thumbprint);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
