using System;
using System.Collections.Generic;
using System.Linq;

namespace FreedomInstaller.Core;

public sealed record GlobalEdlPartitionChoice(int Lun, string Role, string Name, long Bytes, bool SelectedByDefault);

public sealed record GlobalEdlCaptureIssue(string Code, int Lun, string Role, string? PartitionName);

public static partial class GlobalEdlBackup
{
    internal static IReadOnlyList<GlobalEdlPartitionChoice> CaptureChoices(IReadOnlyDictionary<int, GptTable> tables)
    {
        var choices = new List<GlobalEdlPartitionChoice>();
        foreach (var (lun, table) in tables.OrderBy(pair => pair.Key))
        {
            foreach (var part in table.Partitions)
            {
                if (BackupPartitionPolicy.IsExcluded(part.Name)) continue;
                bool linux = IsRejectedName(part.Name)
                    || string.Equals(part.TypeGuid, LinuxRootTypeGuid, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(part.TypeGuid, LinuxSwapTypeGuid, StringComparison.OrdinalIgnoreCase);
                choices.Add(new(lun, $"lun{lun}_part{part.Number}", part.Name,
                    checked(part.SectorCount * table.SectorSize), !linux));
            }
        }
        return choices.AsReadOnly();
    }
}
