using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using StatusRelay.Core.Configuration;

namespace StatusRelay.Web;

/// <summary>What <see cref="KeyProtection.Apply"/> found, logged once the app has started.</summary>
public sealed record KeyProtectionNotes(IReadOnlyList<string> Notes);

/// <summary>
/// Optional protection for the keys in data/keys, which decrypt the secrets saved on the settings screen and sign
/// sign-in cookies. Without it they are plain files, so anyone who can read the data folder can decrypt the secrets.
/// Settings: StatusRelay:KeyProtection:Mode (None, Dpapi, DpapiMachine or Certificate), and for Certificate,
/// CertificatePath and CertificatePassword (which may be an env: or file: reference).
/// </summary>
public static class KeyProtection
{
    public const string Section = "StatusRelay:KeyProtection";

    /// <summary>Applies the protection and returns notes to log once the app is built. Bad settings throw, so startup stops.</summary>
    public static IReadOnlyList<string> Apply(IDataProtectionBuilder builder, IConfiguration configuration, string keysFolder)
    {
        var mode = configuration[$"{Section}:Mode"]?.Trim();
        if (string.IsNullOrEmpty(mode) || mode.Equals("None", StringComparison.OrdinalIgnoreCase))
            return [];

        string description;
        if (mode.Equals("Dpapi", StringComparison.OrdinalIgnoreCase) || mode.Equals("DpapiMachine", StringComparison.OrdinalIgnoreCase))
        {
            if (!OperatingSystem.IsWindows())
                throw new InvalidOperationException($"{Section}:Mode {mode} only works on Windows. Use Certificate instead.");
            var machine = mode.Equals("DpapiMachine", StringComparison.OrdinalIgnoreCase);
            builder.ProtectKeysWithDpapi(protectToLocalMachine: machine);
            description = machine ? "Windows DPAPI for this machine" : "Windows DPAPI for the account StatusRelay runs as";
        }
        else if (mode.Equals("Certificate", StringComparison.OrdinalIgnoreCase))
        {
            var certificate = LoadCertificate(configuration);
            builder.ProtectKeysWithCertificate(certificate);
            description = $"the certificate {certificate.Thumbprint}";
        }
        else
        {
            throw new InvalidOperationException($"{Section}:Mode '{mode}' is not valid. Use None, Dpapi, DpapiMachine or Certificate.");
        }

        var notes = new List<string> { $"Encryption keys in the data folder are protected with {description}." };
        var plain = UnprotectedKeys(keysFolder);
        if (plain > 0)
            notes.Add($"{plain} key file(s) in {keysFolder} were written before protection was turned on and are still readable. " +
                "They are replaced within 90 days; to protect them now, stop StatusRelay, delete them, start it again, and re-enter the secrets saved on the settings screen.");
        return notes;
    }

    private static X509Certificate2 LoadCertificate(IConfiguration configuration)
    {
        var path = configuration[$"{Section}:CertificatePath"];
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"{Section}:Mode Certificate needs {Section}:CertificatePath, a .pfx file with its private key.");
        if (!File.Exists(path))
            throw new InvalidOperationException($"{Section}:CertificatePath points to a file that doesn't exist.");

        var password = configuration[$"{Section}:CertificatePassword"] is { Length: > 0 } secret ? SecretValue.Resolve(secret) : null;
        X509Certificate2 certificate;
        try
        {
            // Ephemeral: the private key stays in memory instead of being copied into the account's key store.
            var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
            certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password, flags);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidOperationException($"{Section}:CertificatePath can't be opened. Check that it is a .pfx file and that CertificatePassword is right.");
        }

        if (!certificate.HasPrivateKey)
            throw new InvalidOperationException($"{Section}:CertificatePath has no private key, so it can't decrypt the keys. Export it as a .pfx with the private key.");
        return certificate;
    }

    /// <summary>Key files whose secret is stored as plain XML rather than encrypted.</summary>
    internal static int UnprotectedKeys(string keysFolder)
    {
        if (!Directory.Exists(keysFolder)) return 0;
        return Directory.EnumerateFiles(keysFolder, "key-*.xml")
            .Count(file => !File.ReadAllText(file).Contains("<encryptedSecret", StringComparison.Ordinal));
    }
}
