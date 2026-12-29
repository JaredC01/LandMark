namespace LandMark.Updates;

/// <summary>
/// The public halves of the keys LandMark's releases are signed with: the everyday key and a backup kept elsewhere.
/// The private halves never leave their owner. An update that neither key signed is deleted, not installed.
/// </summary>
public static class UpdateKeys
{
    /// <summary>ECDSA P-256 public keys (SubjectPublicKeyInfo, base64). Written by the signing tool.</summary>
    public static readonly IReadOnlyList<string> Trusted =
    [
        // keys:begin
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE0bJb3NDFzRjRhPfxOom4Om0rZQUIIrIGCW2rpKbLR6cxEzdcFP8A3+NM457BTYij2N31uHYjBO7oTBwbNrVCGA==",
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEIlDIgxnXE1QDT9Y+rjD402R3d3Gu1grelRC2R9V55GuHxmxEdCLZc6jiS3TT1HToZDSk6n7Djlp7cqPe80jcjg==",
        // keys:end
    ];
}
