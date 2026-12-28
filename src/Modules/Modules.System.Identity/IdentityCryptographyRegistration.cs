using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Modules.System.Identity;

/// <summary>Installation-owned Identity credentials and protected cookie key ring.</summary>
public static class IdentityCryptographyRegistration
{
    public static Action<OpenIddictServerBuilder> AddIdentityCryptography(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
        {
            services.AddDataProtection();
            return options =>
            {
                options.AddDevelopmentEncryptionCertificate()
                    .AddDevelopmentSigningCertificate();
            };
        }

        // All deployed environments require stable, distinct credentials.
        // Never generate development/self-signed fallback keys in a running pod.
        var ringPath = Required(configuration, "Identity:DataProtection:KeyRingPath");
        var applicationName = Required(configuration, "Identity:DataProtection:ApplicationName");
        if (!Path.IsPathFullyQualified(ringPath) || !Directory.Exists(ringPath))
            throw new InvalidOperationException(
                "Identity:DataProtection:KeyRingPath must be an existing absolute mounted directory.");

        // Detect a missing or read-only mount before opening application traffic.
        try
        {
            using var probe = new FileStream(
                Path.Combine(ringPath, ".foundation-write-probe-" + Guid.NewGuid().ToString("N")),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException(
                "Identity:DataProtection:KeyRingPath must be writable by the runtime user.");
        }

        X509Certificate2? signing = null, encryption = null, protection = null;
        try
        {
            signing = LoadCertificate(configuration, "Identity:Certificates:Signing", X509KeyUsageFlags.DigitalSignature);
            encryption = LoadCertificate(configuration, "Identity:Certificates:Encryption", X509KeyUsageFlags.KeyEncipherment);
            protection = LoadCertificate(configuration, "Identity:DataProtection:Certificate", X509KeyUsageFlags.KeyEncipherment);

            if (SameKey(signing, encryption) || SameKey(signing, protection) || SameKey(encryption, protection))
                throw new InvalidOperationException(
                    "Identity signing, token encryption and Data Protection require distinct RSA keys.");

            services.AddDataProtection()
                .SetApplicationName(applicationName)
                .PersistKeysToFileSystem(new DirectoryInfo(ringPath))
                .ProtectKeysWithCertificate(protection);

            // The options and Data Protection infrastructure retain these
            // certificates for the host lifetime; private keys remain ephemeral
            // in memory, backed by the operator-provided PFX files on restart.
            return options =>
            {
                options.AddSigningCertificate(signing)
                    .AddEncryptionCertificate(encryption);
            };
        }
        catch
        {
            signing?.Dispose();
            encryption?.Dispose();
            protection?.Dispose();
            throw;
        }
    }

    private static string Required(IConfiguration configuration, string key)
        => !string.IsNullOrWhiteSpace(configuration[key]) ? configuration[key]!
            : throw new InvalidOperationException(key + " is required outside Development.");

    private static X509Certificate2 LoadCertificate(
        IConfiguration configuration, string prefix, X509KeyUsageFlags usage)
    {
        var path = Required(configuration, prefix + "Path");
        var password = Required(configuration, prefix + "Password");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new InvalidOperationException(prefix + "Path must identify an existing absolute PFX file.");

        X509Certificate2 cert;
        try
        {
            cert = X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Never disclose a secret, mounted path or raw parser exception.
            throw new InvalidOperationException(prefix + " could not be loaded from its configured PFX.");
        }

        try
        {
            using var rsa = cert.GetRSAPrivateKey();
            var now = DateTime.UtcNow;
            var keyUsage = cert.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault();
            if (!cert.HasPrivateKey || rsa is null || rsa.KeySize < 2048 ||
                cert.NotBefore.ToUniversalTime() > now || cert.NotAfter.ToUniversalTime() <= now ||
                keyUsage is null || (keyUsage.KeyUsages & usage) != usage)
                throw new InvalidOperationException(
                    prefix + " requires a currently valid RSA private key (at least 2048 bits) with the required key usage.");
            return cert;
        }
        catch
        {
            cert.Dispose();
            throw;
        }
    }

    private static bool SameKey(X509Certificate2 first, X509Certificate2 second)
    {
        using var a = first.GetRSAPublicKey()!;
        using var b = second.GetRSAPublicKey()!;
        return a.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(b.ExportSubjectPublicKeyInfo());
    }
}
