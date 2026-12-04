using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

/// <summary>
/// AVB01: the first-install AOSP re-sign proof for a locked TB322FC whose current ABL uses the AOSP AVB key
/// as its effective (primary) key. Every input here is a synthetic fixture that already exists in the
/// repository; nothing reads, restores, substitutes or writes an ABL, and no original/historical backup is
/// involved.
/// </summary>
public sealed class DirectAospAblTrustTests
{
    private const string SupportedModel = "TB322FC";

    private static readonly Type RecoveryType = typeof(EdlRawBootBuilder).Assembly
        .GetType("FreedomInstaller.Core.BootMaintenanceAblRecovery", throwOnError: true)!;

    private static readonly Type NodeType = typeof(EdlRawBootBuilder).Assembly
        .GetType("FreedomInstaller.Core.EdlRawResignedAvbNode", throwOnError: true)!;

    /// <summary>
    /// An OEM vbmeta root on a locked device is accepted for an AOSP re-sign when that slot's current ABL
    /// uses the AOSP key as its effective key beside a secondary OEM key. Zero replacements exist and no
    /// original backup is needed, on slot A and on slot B alike.
    /// </summary>
    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task LockedFirstInstallAuthorizesAospResignForEveryOemRootSlot(string slot)
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Oem);

        object? proof = CreateDirectProof(
            BootloaderState.Locked,
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            DualKeyEvidenceForBothSlots());

        Assert.NotNull(proof);

        // Zero replacements: the proof carries no ABL role and can never authorize a replacement write.
        Assert.Equal(0, ReplacementCount(proof!));
        Assert.False(MatchesReplacement(proof!));

        object node = await ResignOemRootAsync(fixture.Sources["vbmeta_" + slot]);
        Assert.True(AuthorizesRoot(proof!, slot, node));
    }

    /// <summary>
    /// The same OEM vbmeta root without a referenced AOSP key in that slot's ABL: the proof is null, and the
    /// existing locked gate still refuses the AOSP re-sign with its compatibility code.
    /// </summary>
    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task MissingAospEvidenceReturnsNullAndCannotAuthorize(string slot)
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Oem);

        Dictionary<string, string> evidence = DualKeyEvidenceForBothSlots();
        evidence[slot] = PrimaryKeyHash(AblAvbTrustTests.DualKeyImage(aospReferenced: false));

        object? proof = CreateDirectProof(
            BootloaderState.Locked,
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            evidence);

        Assert.Null(proof);

        object node = await ResignOemRootAsync(fixture.Sources["vbmeta_" + slot]);
        var error = Assert.Throws<InvalidOperationException>(
            () => RequireDirectAvbRootTrust(slot, BootloaderState.Locked, node, proof: null));
        Assert.StartsWith("requires-compatible-bootloader:", error.Message);
    }

    /// <summary>
    /// Reviewed device evidence: the live TB322FC OEM ABL references the AOSP key as a secondary blob but
    /// uses the OEM key as its effective key. That is not acceptance, so no re-sign proof may be made.
    /// </summary>
    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task OemPrimaryWithSecondaryAospReferenceDoesNotAuthorize(string slot)
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Oem);

        Dictionary<string, string> evidence = DualKeyEvidenceForBothSlots();
        evidence[slot] = PrimaryKeyHash(AblAvbTrustTests.DualKeyImage());

        object? proof = CreateDirectProof(
            BootloaderState.Locked,
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            evidence);

        Assert.Null(proof);

        object node = await ResignOemRootAsync(fixture.Sources["vbmeta_" + slot]);
        var error = Assert.Throws<InvalidOperationException>(
            () => RequireDirectAvbRootTrust(slot, BootloaderState.Locked, node, proof: null));
        Assert.StartsWith("requires-compatible-bootloader:", error.Message);
    }

    /// <summary>
    /// When the strict inactive-slot proof maps both targets to slot A, slot B is not a source: its stale
    /// vbmeta facts must neither be authenticated nor authorize anything, and they cannot block the proof.
    /// </summary>
    [Fact]
    public async Task UnusedMappedSlotIsNeitherAuthenticatedNorAuthorized()
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Oem);

        var sourceSlots = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "a", ["b"] = "a" };

        // Slot B facts are offered deliberately (stale root and stale vbmeta hash) but no AOSP evidence.
        object? proof = CreateDirectProof(
            BootloaderState.Locked,
            sourceSlots,
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a"] = PrimaryKeyHash(AblAvbTrustTests.AospPrimaryDualKeyImage()),
            });

        Assert.NotNull(proof);

        // Only the selected source keeps authenticated facts; the unused physical slot was never read.
        Assert.Equal(new[] { "a" }, RetainedSlots(proof!, "_rootKeys"));
        Assert.Equal(new[] { "a" }, RetainedSlots(proof!, "_vbmetaSha256"));

        object nodeA = await ResignOemRootAsync(fixture.Sources["vbmeta_a"]);
        object nodeB = await ResignOemRootAsync(fixture.Sources["vbmeta_b"]);
        Assert.True(AuthorizesRoot(proof!, "a", nodeA));
        Assert.False(AuthorizesRoot(proof!, "b", nodeB));
    }

    /// <summary>
    /// The proof authorizes only the vbmeta bytes it actually recorded. An otherwise valid proof whose
    /// selected slot carries a different 64-hex vbmeta hash must refuse a genuinely resigned node of the real
    /// backup, so stale evidence can never silently authorize a changed vbmeta.
    /// </summary>
    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task ChangedRecordedVbmetaCannotAuthorizeResignedNode(string slot)
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Oem);
        object node = await ResignOemRootAsync(fixture.Sources["vbmeta_" + slot]);

        object? genuine = CreateDirectProof(
            BootloaderState.Locked,
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            DualKeyEvidenceForBothSlots());
        Assert.NotNull(genuine);
        Assert.True(AuthorizesRoot(genuine!, slot, node));

        Dictionary<string, string> stale = CurrentVbmeta(fixture);
        string recorded = stale[slot];
        stale[slot] = (recorded[0] == '0' ? "1" : "0") + recorded[1..];
        Assert.Equal(64, stale[slot].Length);
        Assert.NotEqual(recorded, stale[slot]);

        object? tampered = CreateDirectProof(
            BootloaderState.Locked,
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            stale,
            DualKeyEvidenceForBothSlots());
        Assert.NotNull(tampered);

        Assert.False(AuthorizesRoot(tampered!, slot, node));
    }

    /// <summary>All original roots already use the AOSP key: the existing path owns them and no proof is made.</summary>
    [Fact]
    public void AllAospOriginalRootsReturnNull()
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Aosp);

        object? proof = CreateDirectProof(
            BootloaderState.Locked,
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            DualKeyEvidenceForBothSlots());

        Assert.Null(proof);
    }

    /// <summary>
    /// An unlocked TB322FC gets the same proof as a locked one, so its AOSP re-sign keeps the live ABL that
    /// already uses the AOSP key and replaces nothing.
    /// </summary>
    [Fact]
    public void UnlockedFirstInstallGetsTheSameZeroReplacementProof()
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Oem);

        object? proof = CreateDirectProof(
            BootloaderState.Unlocked,
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            DualKeyEvidenceForBothSlots());

        Assert.NotNull(proof);
        Assert.Equal(0, ReplacementCount(proof!));
    }

    /// <summary>
    /// The proof only exists for a TB322FC whose lock fact is known; every other model or an unknown fact keeps
    /// its path.
    /// </summary>
    [Theory]
    [InlineData("TB323FU", "Locked")]
    [InlineData("TB323FU", "Unlocked")]
    [InlineData("TB322FC", "Unknown")]
    public void NonApplicableModelOrLockStateReturnsNull(string model, string stateName)
    {
        using var fixture = new DirectAvbSourceTestFixture(DirectAvbSourceKind.Oem);

        object? proof = CreateDirectProof(
            Enum.Parse<BootloaderState>(stateName),
            SelfSourcedBothSlots(),
            OriginalRootKeys(fixture),
            CurrentVbmeta(fixture),
            DualKeyEvidenceForBothSlots(),
            model);

        Assert.Null(proof);
    }

    // ------------------------------------------------------------------ helpers

    private static Dictionary<string, string> SelfSourcedBothSlots() =>
        new(StringComparer.Ordinal) { ["a"] = "a", ["b"] = "b" };

    private static Dictionary<string, string> OriginalRootKeys(DirectAvbSourceTestFixture fixture) =>
        new(StringComparer.Ordinal)
        {
            ["a"] = fixture.OriginalRootKeySha256BySlot["A"],
            ["b"] = fixture.OriginalRootKeySha256BySlot["B"],
        };

    private static Dictionary<string, string> CurrentVbmeta(DirectAvbSourceTestFixture fixture) =>
        new(StringComparer.Ordinal)
        {
            ["a"] = fixture.Sources["vbmeta_a"].Sha256,
            ["b"] = fixture.Sources["vbmeta_b"].Sha256,
        };

    private static Dictionary<string, string> DualKeyEvidenceForBothSlots() =>
        new(StringComparer.Ordinal)
        {
            ["a"] = PrimaryKeyHash(AblAvbTrustTests.AospPrimaryDualKeyImage()),
            ["b"] = PrimaryKeyHash(AblAvbTrustTests.AospPrimaryDualKeyImage()),
        };

    /// <summary>The effective key the production single-key view reports for the synthetic dual-key ABL.</summary>
    private static string PrimaryKeyHash(byte[] pe)
    {
        object facts = AblAvbTrustTests.Inspect(pe);
        return (string)facts.GetType().GetProperty("KeySha256")!.GetValue(facts)!;
    }

    private static object? CreateDirectProof(
        BootloaderState lockState,
        Dictionary<string, string> sourceSlots,
        Dictionary<string, string> originalRootKeys,
        Dictionary<string, string> currentVbmetaSha256,
        Dictionary<string, string> primaryAblKeySha256,
        string model = SupportedModel)
    {
        MethodInfo method = RecoveryType
            .GetMethod("CreateDirect", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BootMaintenanceAblRecovery.CreateDirect was not found.");

        try
        {
            return method.Invoke(null, new object?[]
            {
                model,
                lockState,
                sourceSlots,
                originalRootKeys,
                currentVbmetaSha256,
                primaryAblKeySha256,
                new List<VerifiedEdlFile>(),
            });
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static async Task<object> ResignOemRootAsync(VerifiedEdlFile root)
    {
        MethodInfo method = typeof(EdlRawBootBuilder)
            .GetMethod("ResignAvbNodeAsync", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("EdlRawBootBuilder.ResignAvbNodeAsync was not found.");
        Type kindType = typeof(EdlRawBootBuilder).Assembly
            .GetType("FreedomInstaller.Core.EdlRawAvbNodeKind", throwOnError: true)!;
        object kind = Enum.Parse(kindType, "Vbmeta");

        string candidatePath = Path.Combine(NewCaseDirectory(), "avb01-vbmeta.bin");
        var task = (Task)method.Invoke(null, new object[] { root, kind, candidatePath, CancellationToken.None })!;
        await task.ConfigureAwait(false);

        object node = task.GetType().GetProperty("Result")!.GetValue(task)
            ?? throw new InvalidOperationException("ResignAvbNodeAsync produced no node.");
        Assert.Equal(NodeType, node.GetType());
        return node;
    }

    private static bool AuthorizesRoot(object proof, string slot, object node) =>
        (bool)RecoveryType.GetMethod("AuthorizesRoot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(proof, new[] { slot, node })!;

    private static int ReplacementCount(object proof) =>
        ((IEnumerable)RecoveryType.GetProperty("Replacements", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(proof)!).Cast<object>().Count();

    /// <summary>The source slots whose authenticated facts the proof actually retains.</summary>
    private static string[] RetainedSlots(object proof, string fieldName) =>
        ((IReadOnlyDictionary<string, string>)RecoveryType
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(proof)!)
        .Keys
        .OrderBy(slot => slot, StringComparer.Ordinal)
        .ToArray();

    private static bool MatchesReplacement(object proof) =>
        (bool)RecoveryType.GetMethod("MatchesReplacement", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(proof, new object[]
            {
                "abl_a", 0, 0L, 0L, 0L, new string('0', 64), new string('0', 64),
            })!;

    private static void RequireDirectAvbRootTrust(string slot, BootloaderState state, object node, object? proof)
    {
        Type context = typeof(EdlRawBootBuilder).Assembly
            .GetType("FreedomInstaller.Core.InternalInstallPreparationContext", throwOnError: true)!;
        MethodInfo method = context
            .GetMethod("RequireDirectAvbRootTrust", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RequireDirectAvbRootTrust was not found.");

        try
        {
            method.Invoke(null, new object?[] { slot, state, node, proof });
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static string NewCaseDirectory()
    {
        string root = Environment.GetEnvironmentVariable("TEST_ARTIFACT_ROOT")
            ?? throw new InvalidOperationException("TEST_ARTIFACT_ROOT must be set for tests.");
        string directory = Path.Combine(root, "avb01-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
