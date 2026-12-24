using FreedomInstaller.Core;

namespace FreedomInstaller.App;

internal static class InternalInstallCapacitySelection
{
    internal static long Select(long value, long minimum, long maximum, bool pointerSelecting, bool thumbDragging) =>
        pointerSelecting && !thumbDragging
            ? InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, minimum, maximum)
            : value;
}
