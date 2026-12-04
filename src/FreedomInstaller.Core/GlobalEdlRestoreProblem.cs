using System;
using System.IO;

namespace FreedomInstaller.Core;

/// <summary>A presentation category carried alongside the original diagnostic and stack.</summary>
public enum GlobalEdlRestoreProblem
{
    WrongPackage, UnreadableZip, InvalidEntries, MissingEntry, InvalidManifest, ManifestChecksum,
    UnsupportedVersion, InterruptedBackup, ChunkIntegrity, InvalidGpt, SlotConflict, UnknownSlot, BootMapping
}

internal static class GlobalEdlRestoreProblemDetails
{
    internal static InvalidDataException Error(this GlobalEdlRestoreProblem reason, string diagnostic) =>
        reason.Mark(new InvalidDataException(diagnostic));

    internal static InvalidDataException Mark(this GlobalEdlRestoreProblem reason, InvalidDataException exception)
    {
        if (!exception.Data.Contains(typeof(GlobalEdlRestoreProblem)))
            exception.Data[typeof(GlobalEdlRestoreProblem)] = reason;
        return exception;
    }
}
