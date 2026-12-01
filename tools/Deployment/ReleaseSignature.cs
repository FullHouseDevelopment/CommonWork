using System.Security.Cryptography;

namespace FullHouse.Deployment;

// A service-specific operator-provisioned RSA key authenticates the complete
// checksum inventory; the public key is never taken from the incoming bundle.
public static class ReleaseSignature
{
    public const string Manifest = "SHA256SUMS";
    public const string Signature = "SHA256SUMS.sig";

    private static RSA ReadKey(string path)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(File.ReadAllText(path));
            if (rsa.KeySize < 3072) throw new InvalidDataException("Release signing key must be at least 3072 bits");
            return rsa;
        }
        catch { rsa.Dispose(); throw; }
    }

    public static void Sign(string directory, string privateKey, string publicKey)
    {
        using var rsa = ReadKey(privateKey);
        using var manifest = File.OpenRead(Path.Combine(directory, Manifest));
        var signature = rsa.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var output = new FileStream(Path.Combine(directory, Signature), FileMode.CreateNew, FileAccess.Write);
        output.Write(signature);
        File.WriteAllText(publicKey, rsa.ExportSubjectPublicKeyInfoPem());
    }

    public static void Verify(string directory, string publicKey)
    {
        using var rsa = ReadKey(publicKey);
        using var manifest = File.OpenRead(Path.Combine(directory, Manifest));
        var path = Path.Combine(directory, Signature);
        if (new FileInfo(path).Length != rsa.KeySize / 8 ||
            !rsa.VerifyData(manifest, File.ReadAllBytes(path), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("Release signature verification failed");
    }
}
