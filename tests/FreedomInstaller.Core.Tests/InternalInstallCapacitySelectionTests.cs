using FreedomInstaller.App;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed class InternalInstallCapacitySelectionTests
{
    [Theory]
    [InlineData(127L)]
    [InlineData(129L)]
    [InlineData(255L)]
    [InlineData(257L)]
    [InlineData(511L)]
    [InlineData(513L)]
    public void KeyboardAdjustment_KeepsEveryWholeGiBValue(long value)
    {
        long selected = InternalInstallCapacitySelection.Select(
            value, 16, 600, pointerSelecting: false);

        Assert.Equal(value, selected);
    }

    [Theory]
    [InlineData(127L, 128L)]
    [InlineData(129L, 128L)]
    [InlineData(131L, 131L)]
    [InlineData(255L, 256L)]
    [InlineData(257L, 256L)]
    [InlineData(511L, 512L)]
    [InlineData(513L, 512L)]
    public void PointerAdjustment_PreservesRecommendationSnapping(long value, long expected)
    {
        long selected = InternalInstallCapacitySelection.Select(
            value, 16, 600, pointerSelecting: true);

        Assert.Equal(expected, selected);
    }
}
