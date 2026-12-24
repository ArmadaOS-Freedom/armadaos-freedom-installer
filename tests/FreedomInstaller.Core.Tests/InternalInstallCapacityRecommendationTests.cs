using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

/// <summary>
/// Boundary tests for <see cref="InternalPartitionPlanner.SnapAndroidGiBToRecommendation"/>. The helper only
/// moves a value onto the recommended 128 / 256 / 512 GiB choices when the value already lies inside the
/// selectable range and sits within 2 GiB of one of them; every other whole GiB is returned untouched so the
/// user's own choice is never clamped or rewritten.
/// </summary>
public sealed class InternalInstallCapacityRecommendationTests
{
    private const long WideMinimum = 16;
    private const long WideMaximum = 383;

    [Theory]
    [InlineData(126L, 128L)]
    [InlineData(127L, 128L)]
    [InlineData(128L, 128L)]
    [InlineData(129L, 128L)]
    [InlineData(130L, 128L)]
    [InlineData(254L, 256L)]
    [InlineData(255L, 256L)]
    [InlineData(256L, 256L)]
    [InlineData(257L, 256L)]
    [InlineData(258L, 256L)]
    public void Snap_WithinTwoGiBOf128Or256_ReturnsTheRecommendation(long value, long expected)
    {
        Assert.Equal(expected, InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, WideMinimum, WideMaximum));
    }

    [Theory]
    [InlineData(510L, 512L)]
    [InlineData(511L, 512L)]
    [InlineData(512L, 512L)]
    [InlineData(513L, 512L)]
    [InlineData(514L, 512L)]
    public void Snap_WithinTwoGiBOf512_Returns512(long value, long expected)
    {
        Assert.Equal(
            expected,
            InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, WideMinimum, 600));
    }

    [Theory]
    [InlineData(131L)]
    [InlineData(125L)]
    [InlineData(253L)]
    [InlineData(259L)]
    public void Snap_OutsideTheTwoGiBWindow_KeepsTheOriginalValue(long value)
    {
        Assert.Equal(value, InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, WideMinimum, WideMaximum));
    }

    [Fact]
    public void Snap_JustOutside512_KeepsTheOriginalValue()
    {
        Assert.Equal(
            515L,
            InternalPartitionPlanner.SnapAndroidGiBToRecommendation(515L, WideMinimum, 600));
        Assert.Equal(
            509L,
            InternalPartitionPlanner.SnapAndroidGiBToRecommendation(509L, WideMinimum, 600));
    }

    [Theory]
    [InlineData(16L)]
    [InlineData(64L)]
    [InlineData(100L)]
    [InlineData(192L)]
    [InlineData(300L)]
    [InlineData(383L)]
    public void Snap_OrdinaryWholeGiBValues_AreNeverClamped(long value)
    {
        // Protects: a recommendation must not quietly clamp the user's own integer choice.
        Assert.Equal(value, InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, WideMinimum, WideMaximum));
    }

    [Theory]
    [InlineData(16L, 120L, 129L)]   // 128 is above the range: no snap even though the value is within 2 GiB
    [InlineData(300L, 383L, 513L)]  // 512 is above the range
    [InlineData(126L, 127L, 128L)]  // recommendation is the exclusive upper bound
    public void Snap_RecommendationOutsideTheRange_KeepsTheOriginalValue(long minimum, long maximum, long value)
    {
        Assert.Equal(value, InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, minimum, maximum));
    }

    [Theory]
    [InlineData(128L, 128L)]        // exactly the recommendation: returned unchanged
    [InlineData(256L, 256L)]
    [InlineData(512L, 512L)]
    public void Snap_ExactlyOnARecommendation_ReturnsIt(long value, long expected)
    {
        Assert.Equal(expected, InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, WideMinimum, 600));
    }

    [Theory]
    [InlineData(15L)]               // below the range
    [InlineData(384L)]              // above the range
    [InlineData(0L)]
    [InlineData(-1L)]
    public void Snap_ValueOutsideTheRange_KeepsTheOriginalValue(long value)
    {
        Assert.Equal(value, InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, WideMinimum, WideMaximum));
    }
}
