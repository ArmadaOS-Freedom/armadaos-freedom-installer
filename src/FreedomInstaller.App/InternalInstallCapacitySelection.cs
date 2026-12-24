using FreedomInstaller.Core;

namespace FreedomInstaller.App;

internal static class InternalInstallCapacitySelection
{
    internal static long Select(long value, long minimum, long maximum, bool pointerSelecting) =>
        pointerSelecting
            ? InternalPartitionPlanner.SnapAndroidGiBToRecommendation(value, minimum, maximum)
            : value;
}
