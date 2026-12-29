using System.Security.Cryptography;
using System.Text.Json;

namespace LandMark.Updates;

/// <summary>One download of a release, as its signed list describes it.</summary>
public sealed record UpdateFile(string Name, long Size, string Sha256);

/// <summary>
/// The signed list of a release's downloads (LandMark-&lt;version&gt;-update.json, beside them on GitHub). It names the
/// version, so an older signed release can't be passed off as a newer one, and each file's size and SHA-256.
/// </summary>
public static class UpdateManifest
{
    private const string App = "LandMark";
    public const int MaxBytes = 64 * 1024;

    private sealed record Payload(string App, string Version, List<UpdateFile> Files);
    private sealed record Envelope(string Signed, List<string> Signatures);

    public static string FileName(string version) => $"LandMark-{version}-update.json";

    /// <summary>Makes the list for a release, signed with the given private key.</summary>
    public static byte[] Create(string version, IEnumerable<UpdateFile> files, ECDsa key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(App, version, files.ToList()));
        var signature = key.SignData(payload, HashAlgorithmName.SHA256);
        return JsonSerializer.SerializeToUtf8Bytes(
            new Envelope(Convert.ToBase64String(payload), [Convert.ToBase64String(signature)]), new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// The signed details of one download, or null unless a trusted key signed this list, for this app, this version
    /// and this file. Nothing in the list is read before its signature has been checked.
    /// </summary>
    public static UpdateFile? Verify(byte[] manifest, IEnumerable<string> trustedKeys, string version, string file)
    {
        try
        {
            if (manifest.Length > MaxBytes) return null;
            if (JsonSerializer.Deserialize<Envelope>(manifest) is not { Signed: { } signed, Signatures: { } signatures }) return null;
            var payload = Convert.FromBase64String(signed);
            if (!trustedKeys.Any(key => signatures.Any(s => IsSignedBy(key, payload, s)))) return null;
            if (JsonSerializer.Deserialize<Payload>(payload) is not { Files: { } files } p) return null;
            if (p.App != App || p.Version != version) return null;
            return files.SingleOrDefault(f => f.Name == file) is { Size: > 0, Sha256.Length: 64 } found ? found : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsSignedBy(string key, byte[] payload, string signature)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
        return ecdsa.VerifyData(payload, Convert.FromBase64String(signature), HashAlgorithmName.SHA256);
    }
}
