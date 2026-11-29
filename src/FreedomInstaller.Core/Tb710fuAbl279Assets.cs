using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

/// <summary>
/// The reviewed TB710FU 279 ABL, used as an AOSP-capable loader rather than a firmware-version-specific
/// image. This optional test-build asset is pinned by both length and SHA-256 and is staged into the
/// preparation's evidence directory only when a selected live ABL does not use the AOSP signing key as
/// its effective (primary) key. There is no path, stream or file-name input and no download or generation
/// at run time. The pinned facts live in <see cref="PinnedAospAbl.Tb710fu"/>.
/// </summary>
internal static class Tb710fuAbl279Assets
{
    internal const int ImageLength = 1_048_576;

    internal const string ImageSha256 =
        "6CFA16E65C2DADD0FC557DD356E6C383C693B4C3B7F0A651D92BB9F6E38B74A8";

    // Provenance of the pinned bytes only. Selection never compares this value with the device firmware.
    internal const string SourceFirmware = "TB710FU ZUI 17.0.04.279 (ZUXOS 1.5.04.495 no-unlock supplement)";

    internal static bool IsBundled => PinnedAospAbl.Tb710fu.IsBundled;

    internal static void RequirePinnedCandidate(VerifiedEdlFile candidate) =>
        PinnedAospAbl.Tb710fu.RequirePinnedCandidate(candidate);

    internal static Task<VerifiedEdlFile> StageAsync(
        string existingEvidenceDirectory,
        CancellationToken cancellationToken) =>
        PinnedAospAbl.Tb710fu.StageAsync(existingEvidenceDirectory, cancellationToken);
}
