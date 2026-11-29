using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

/// <summary>The chosen backup destination cannot hold the requested capture.</summary>
public sealed class BackupDestinationSpaceException : InvalidOperationException
{
    internal BackupDestinationSpaceException(long availableBytes, long requiredBytes, string diagnostic)
        : base(diagnostic)
    {
        AvailableBytes = availableBytes;
        RequiredBytes = requiredBytes;
    }

    public long AvailableBytes { get; }
    public long RequiredBytes { get; }
}

/// <summary>
/// Selected global capture. Every region is read from the device with explicit, sector-aligned
/// spans, compressed into GZip chunks, then verified by a full decompression/hash pass before the ZIP
/// is published. Nothing here writes to the device, resets the device or deletes anything outside the
/// work files this run created.
/// </summary>
public static partial class GlobalEdlBackup
{
    private const int CaptureLunCount = 6;
    private const long CaptureMaxGptFragmentBytes = 16L * 1024 * 1024;
    private const long CaptureMaxEntryArrayBytes = 4L * 1024 * 1024;
    private const long CaptureSpaceMarginBytes = 32L * 1024 * 1024;
    private const int CaptureStreamBufferBytes = 128 * 1024;
    private const string CaptureStatePartial = "partial";
    private const string CaptureStateComplete = "complete";
    private const string CaptureKindPartition = "partition";
    private const string CaptureRoleGptPrimary = "gpt-primary";
    private const string CaptureRoleGptBackup = "gpt-backup";

    private static readonly uint[] CaptureCrc32Table = CaptureCreateCrc32Table();

    /// <summary>
    /// Captures to a ZIP under <paramref name="chosenParent"/>. The final name is published only after verification.
    /// </summary>
    /// <param name="client">Connected client; it is only ever read from.</param>
    /// <param name="chosenParent">Absolute, existing directory that will receive the backup ZIP.</param>
    /// <param name="progress">Optional progress sink; faults raised by it are ignored.</param>
    /// <param name="token">Cancellation token; cancellation keeps every file produced so far.</param>
    /// <param name="selectPartitions">Select roles from the verified GPTs, or use the default Android selection.</param>
    public static async Task<GlobalEdlBackupSet> CreateAsync(
        EdlClient client,
        string chosenParent,
        IProgress<GlobalEdlProgress>? progress = null,
        CancellationToken token = default,
        Func<IReadOnlyList<GlobalEdlPartitionChoice>, CancellationToken, Task<IReadOnlySet<string>>>? selectPartitions = null)
    {
        if (client is null)
        {
            throw new ArgumentNullException(nameof(client));
        }

        GlobalEdlIdentity identity = IdentityFor(client);
        if (identity is null)
        {
            throw new InvalidOperationException(
                "The connected device has no offline identity, so the global backup scope is unknown.");
        }

        string model = client.Toolchain?.Model ?? string.Empty;
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException(
                "The connected device does not report a known model; refusing to capture a global backup with an unknown layout scope.");
        }

        token.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(identity.BusSerialHex))
        {
            throw new InvalidOperationException(
                "The connected device identity carries no verified bus serial, so the global backup cannot be named.");
        }

        string parent = CaptureResolveParent(chosenParent);
        string unique = Guid.NewGuid().ToString("N");
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string fileName = $"ArmadaOS-9008-Backup-{model}-{stamp}-{unique[..8]}.zip";
        string directory = Path.Combine(parent, fileName + ".work");
        // Reserve this run's name before writing any scratch files. Never adopt an abandoned work directory.
        if (Directory.Exists(directory) || File.Exists(Path.Combine(parent, fileName)))
            throw new IOException("The chosen backup filename is already in use.");
        using GlobalEdlPackageWriter package = new(parent, fileName, directory);
        var captureProgress = new CaptureProgress(progress, package);
        progress = captureProgress;

        string workDirectory = Path.Combine(directory, "work");
        string logDirectory = Path.Combine(directory, "logs");
        Directory.CreateDirectory(workDirectory);
        Directory.CreateDirectory(logDirectory);
        RequireDirectory(workDirectory);
        RequireDirectory(logDirectory);

        GlobalEdlManifest manifest = new()
        {
            SchemaVersion = 3,
            CaptureIssues = new(),
            State = CaptureStatePartial,
            Identity = identity,
            CreatedUtc = DateTimeOffset.UtcNow,
            ChunkBytes = ChunkBytes,
            RawBytes = 0,
            CompressedBytes = 0,
            Luns = new List<GlobalEdlLun>(CaptureLunCount),
            Regions = new List<GlobalEdlRegion>()
        };

        bool completed = false;
        try
        {
            await WriteManifestAsync(directory, manifest, token).ConfigureAwait(false);

            // ---- stage 1: raw geometry of all six LUNs -------------------------------------------
            var geometries = new EdlGeometry?[CaptureLunCount];
            EdlGeometry? anchor = null;

            for (int lun = 0; lun < CaptureLunCount; lun++)
            {
                token.ThrowIfCancellationRequested();

                bool initialLoader = !client.HasInitialSaharaProof;
                string probeFile = Path.Combine(workDirectory, "probe-lun" + CaptureText(lun) + ".bin");
                CaptureReport(progress, "probe", null, lun, 0, 0);

                EdlProbeEvidence evidence;
                try
                {
                    evidence = await client.ProbeRawGeometryAsync(lun, initialLoader, probeFile, token).ConfigureAwait(false);
                }
                catch (Exception error) when (EdlClient.IsTransferFailure(error))
                {
                    if (anchor is not null)
                        await ConfirmCaptureEndpointAsync(client, anchor, workDirectory, token).ConfigureAwait(false);
                    manifest.CaptureIssues!.Add(new("gpt-unavailable", lun, $"lun{lun}", null));
                    continue;
                }

                if (evidence is null || evidence.Geometry is null)
                {
                    throw new InvalidDataException("LUN " + CaptureText(lun) + ": raw geometry probe returned no geometry.");
                }

                EdlGeometry geometry = evidence.Geometry;
                if (geometry.Lun != lun)
                {
                    throw new InvalidDataException(
                        "LUN " + CaptureText(lun) + ": raw geometry probe reported LUN " + CaptureText(geometry.Lun) + ".");
                }

                if (geometry.SectorSize != 512 && geometry.SectorSize != 4096)
                {
                    throw new InvalidDataException(
                        "LUN " + CaptureText(lun) + ": unsupported sector size " + CaptureText(geometry.SectorSize)
                        + "; only 512 or 4096 is accepted.");
                }

                if (geometry.TotalSectors <= 129)
                {
                    throw new InvalidDataException(
                        "LUN " + CaptureText(lun) + ": geometry reports only " + CaptureText(geometry.TotalSectors) + " sectors.");
                }

                geometries[lun] = geometry;
                anchor ??= geometry;

                string probeBusSerial = evidence.BusSerialHex;
                if (string.IsNullOrEmpty(probeBusSerial)
                    || !string.Equals(probeBusSerial, identity.BusSerialHex, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        "LUN " + CaptureText(lun) + ": raw geometry probe bus serial does not match the verified device identity.");
                }
            }

            if (anchor is null)
                throw new InvalidOperationException("No LUN could be read from the bound device.");

            // ---- stage 2: exact GPT metadata of all LUNs before any ordinary partition read -------
            Dictionary<int, GptTable> tables = new(CaptureLunCount);
            var copies = new Dictionary<(int Lun, bool Primary), CapturedGptCopy>();
            CaptureReport(progress, "read-gpt", null, null, 0, 0);

            for (int lun = 0; lun < CaptureLunCount; lun++)
            {
                token.ThrowIfCancellationRequested();
                EdlGeometry? geometry = geometries[lun];
                if (geometry is null) continue;
                foreach (bool primary in new[] { true, false })
                {
                    CapturedGptCopy? copy = null;
                    try
                    {
                        copy = await CaptureGptCopyAsync(client, geometry, primary,
                            workDirectory, logDirectory, token).ConfigureAwait(false);
                        copies[(lun, primary)] = copy;
                    }
                    catch (Exception error) when (EdlClient.IsTransferFailure(error))
                    {
                        // The GPT header read failed. The independent endpoint check below must succeed.
                    }
                    if (copy is null || copy.ReadFailed)
                        await ConfirmCaptureEndpointAsync(client, anchor, workDirectory, token).ConfigureAwait(false);
                }
                copies.TryGetValue((lun, true), out var front);
                copies.TryGetValue((lun, false), out var back);
                GptTable? table = DecodeCaptureTable(front?.Bytes, back?.Bytes, geometry.SectorSize,
                    checked(geometry.TotalSectors * geometry.SectorSize), out bool pair, out var disputed, out _);
                if (table is not null) tables.Add(lun, table);
                if (!pair)
                    manifest.CaptureIssues!.Add(new("gpt-unavailable", lun, $"lun{lun}", null));
                foreach (var part in disputed)
                    manifest.CaptureIssues!.Add(new("gpt-conflict", lun, $"lun{lun}_part{part.Number}", part.Name));
            }

            var choices = CaptureChoices(tables);
            IEnumerable<string> requestedRoles = selectPartitions is null
                ? choices.Where(choice => choice.SelectedByDefault).Select(choice => choice.Role)
                : await selectPartitions(choices, token).ConfigureAwait(false)
                    ?? throw new ArgumentException("No partition selection was returned.", nameof(selectPartitions));
            var selected = requestedRoles.ToHashSet(StringComparer.Ordinal);
            if (!selected.IsSubsetOf(choices.Select(choice => choice.Role)))
                throw new ArgumentException("The selection contains a partition not present in the verified GPTs.", nameof(selectPartitions));
            token.ThrowIfCancellationRequested();

            // ---- stage 3: manifest regions and the raw plan --------------------------------------
            List<string?> gptSources = new();
            long plannedRaw = 0;

            for (int lun = 0; lun < CaptureLunCount; lun++)
            {
                EdlGeometry? geometry = geometries[lun];
                if (geometry is null || (!copies.ContainsKey((lun, true)) && !copies.ContainsKey((lun, false))))
                    continue;
                tables.TryGetValue(lun, out var table);
                manifest.Luns.Add(new GlobalEdlLun
                {
                    Lun = lun, SectorSize = geometry.SectorSize, TotalSectors = geometry.TotalSectors,
                    DiskGuid = table?.DiskGuid ?? string.Empty,
                });
                foreach (bool primary in new[] { true, false })
                {
                    if (!copies.TryGetValue((lun, primary), out var copy)) continue;
                    var region = CaptureCreateGptRegion(lun, primary ? CaptureRoleGptPrimary : CaptureRoleGptBackup,
                        primary ? 0 : geometry.TotalSectors - copy.Sectors, copy.Sectors, geometry.SectorSize);
                    manifest.Regions.Add(region);
                    gptSources.Add(copy.File);
                    plannedRaw = checked(plannedRaw + region.SectorCount * geometry.SectorSize);
                }
                if (table is null) continue;
                foreach (GptPartition partition in table.Partitions)
                {
                    token.ThrowIfCancellationRequested();

                    string name = partition.Name ?? string.Empty;
                    if (BackupPartitionPolicy.IsExcluded(name))
                    {
                        // Excluded payloads (userdata, rawdump, metadata, any case) are never read or backed up on
                        // any LUN; only the GPT entry is kept so the layout is still fully captured.
                        continue;
                    }

                    string role = $"lun{lun}_part{partition.Number}";
                    if (!selected.Contains(role))
                    {
                        manifest.CaptureIssues!.Add(new("not-selected", lun, role, name));
                        continue;
                    }

                    if (partition.SectorCount <= 0)
                    {
                        throw new InvalidDataException(
                            "LUN " + CaptureText(lun) + " partition " + CaptureText(partition.Number) + " has no sectors.");
                    }

                    GlobalEdlRegion region = new()
                    {
                        Role = "lun" + CaptureText(lun) + "_part" + CaptureText(partition.Number),
                        Kind = CaptureKindPartition,
                        Lun = lun,
                        StartSector = partition.StartSector,
                        SectorCount = partition.SectorCount,
                        SectorSize = geometry.SectorSize,
                        PartitionNumber = partition.Number,
                        PartitionName = name,
                        PartUuid = partition.PartUuid,
                        Chunks = new List<GlobalEdlChunk>()
                    };

                    manifest.Regions.Add(region);
                    gptSources.Add(null);
                    plannedRaw = checked(plannedRaw + checked(region.SectorCount * geometry.SectorSize));
                }
            }

            manifest.RawBytes = plannedRaw;
            captureProgress.EstimatedRawBytes = plannedRaw;
            captureProgress.AvailableBytes = CaptureEnsureSpace(directory, Math.Min(ChunkBytes, plannedRaw));
            CaptureReport(progress, "read-gpt", null, null, 0, plannedRaw);
            // Keep geometry and selected roles available if power is lost just after the first block is stored.
            await WriteManifestAsync(directory, manifest, token).ConfigureAwait(false);

            // ---- stage 4: capture every region in manifest order ---------------------------------
            long regionBaseRaw = 0;
            for (int index = 0; index < manifest.Regions.Count; index++)
            {
                token.ThrowIfCancellationRequested();

                GlobalEdlRegion region = manifest.Regions[index];
                long regionRaw = checked(region.SectorCount * region.SectorSize);

                try
                {
                    await CaptureRegionAsync(
                        package,
                        client,
                        directory,
                        workDirectory,
                        logDirectory,
                        region,
                        gptSources[index],
                        index,
                        manifest,
                        plannedRaw,
                        regionBaseRaw,
                        captureProgress,
                        token).ConfigureAwait(false);
                }
                catch (Exception error) when (region.Kind == CaptureKindPartition && EdlClient.IsTransferFailure(error))
                {
                    await ConfirmCaptureEndpointAsync(client, anchor, workDirectory, token).ConfigureAwait(false);
                    manifest.CaptureIssues!.Add(new("read-failed", region.Lun, region.Role, region.PartitionName));
                }
                regionBaseRaw = checked(regionBaseRaw + regionRaw);
            }

            // ---- stage 5: publish and reopen -----------------------------------------------------
            manifest.Regions.RemoveAll(region => region.Chunks.Count == 0);
            manifest.RawBytes = manifest.Regions.Sum(region => region.Chunks.Sum(chunk => chunk.RawBytes));
            manifest.State = CaptureStateComplete;
            await WriteManifestAsync(directory, manifest, token).ConfigureAwait(false);

            await package.CompleteAsync(directory, token).ConfigureAwait(false);
            GlobalEdlBackupSet set = await OpenPackageForPublicationAsync(
                package.PartialPath, package.FinalPath, progress, token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                File.Move(package.PartialPath, package.FinalPath, overwrite: false);
                completed = true;
            }
            catch
            {
                set.Dispose();
                throw;
            }

            // This run's uniquely named scratch contains no user files or recovery data needed by the final ZIP.
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            CaptureReport(progress, "completed", null, null, manifest.RawBytes, manifest.RawBytes);
            return set;
        }
        catch
        {
            if (!completed)
            {
                manifest.State = CaptureStatePartial;
                try
                {
                    await WriteManifestAsync(directory, manifest, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best effort only: never mask the original failure.
                }
            }

            throw;
        }
    }

    private static GlobalEdlRegion CaptureCreateGptRegion(int lun, string role, long startSector, long sectorCount, int sectorSize)
    {
        return new GlobalEdlRegion
        {
            Role = "gpt_lun" + CaptureText(lun)
                + (string.Equals(role, CaptureRoleGptPrimary, StringComparison.Ordinal) ? "_primary" : "_backup"),
            Kind = role,
            Lun = lun,
            StartSector = startSector,
            SectorCount = sectorCount,
            SectorSize = sectorSize,
            PartitionNumber = null,
            PartitionName = null,
            PartUuid = null,
            Chunks = new List<GlobalEdlChunk>()
        };
    }

    private static async Task CaptureRegionAsync(
        GlobalEdlPackageWriter package,
        EdlClient client,
        string directory,
        string workDirectory,
        string logDirectory,
        GlobalEdlRegion region,
        string? gptSourcePath,
        int regionIndex,
        GlobalEdlManifest manifest,
        long plannedRaw,
        long regionBaseRaw,
        CaptureProgress progress,
        CancellationToken token)
    {
        int sectorSize = region.SectorSize;
        long chunkSectors = ChunkBytes / sectorSize;
        if (chunkSectors < 1)
        {
            throw new InvalidOperationException("Chunk size is smaller than one sector of " + CaptureText(sectorSize) + " bytes.");
        }

        long chunkCount = (region.SectorCount / chunkSectors) + (region.SectorCount % chunkSectors == 0 ? 0 : 1);

        for (long chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            token.ThrowIfCancellationRequested();

            long offsetSectors = chunkIndex * chunkSectors;
            long sectors = Math.Min(chunkSectors, region.SectorCount - offsetSectors);
            long offsetBytes = checked(offsetSectors * sectorSize);
            long rawBytes = checked(sectors * sectorSize);
            progress.AvailableBytes = CaptureEnsureSpace(directory, rawBytes);
            progress.BeginChunk(checked(regionBaseRaw + offsetBytes), rawBytes);

            string rawPath = Path.Combine(
                workDirectory,
                "capture-r" + CaptureText(regionIndex) + "-c" + CaptureText(chunkIndex) + ".raw");

            string rawSha;

            if (gptSourcePath is null)
            {
                CaptureTransferProgress adapter = new(
                    progress,
                    "read-partition",
                    region.Role,
                    region.Lun,
                    checked(regionBaseRaw + offsetBytes),
                    plannedRaw);

                EdlReadEvidence evidence;
                try
                {
                    evidence = await client
                        .ReadAsync(
                            region.Lun,
                            checked(region.StartSector + offsetSectors),
                            sectors,
                            rawPath,
                            adapter,
                            CaptureLogPath(logDirectory, region.Lun, "r" + CaptureText(regionIndex) + "-c" + CaptureText(chunkIndex)),
                            token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // A failed device read may leave part of a large chunk. Its bytes were never committed.
                    try { File.Delete(rawPath); }
                    catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        // Keep the transfer failure for endpoint verification and the capture report.
                    }
                    throw;
                }

                CaptureExpectRead(evidence, rawBytes, "LUN " + CaptureText(region.Lun) + " " + region.Role + " chunk " + CaptureText(chunkIndex));
                rawSha = CaptureNormalizeSha(evidence.Sha256, "device read");
            }
            else
            {
                rawSha = await CaptureSliceAsync(gptSourcePath, offsetBytes, rawBytes, rawPath, token).ConfigureAwait(false);
            }

            progress.ChunkRead(rawBytes);

            string baseName = "lun"
                + CaptureText(region.Lun) + "-"
                + CaptureSanitize(region.Role) + "-r"
                + CaptureText(regionIndex) + "-c"
                + CaptureText(chunkIndex) + ".gz";

            string partPath = Path.Combine(directory, baseName + ".part");


            long compressedLength;
            string compressedSha;

            long chunkStart = checked(regionBaseRaw + offsetBytes);
            long chunkDone = checked(chunkStart + rawBytes);

            CaptureReport(progress, "compress", region.Role, region.Lun, chunkStart, plannedRaw);

            using (FileStream rawStream = new(
                rawPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None,
                CaptureStreamBufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using (FileStream partStream = new(
                    partPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    CaptureStreamBufferBytes,
                    FileOptions.Asynchronous))
                {
                    using (GZipStream gzip = new(partStream, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        await rawStream.CopyToAsync(gzip, CaptureStreamBufferBytes, token).ConfigureAwait(false);
                        await gzip.FlushAsync(token).ConfigureAwait(false);
                    }

                    await partStream.FlushAsync(token).ConfigureAwait(false);
                    partStream.Flush(true);
                }
            }

            CaptureReport(progress, "compress", region.Role, region.Lun, chunkDone, plannedRaw);

            using (FileStream check = new(
                partPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                CaptureStreamBufferBytes,
                FileOptions.SequentialScan))
            {
                compressedLength = check.Length;
                compressedSha = Convert.ToHexString(await SHA256.HashDataAsync(check, token).ConfigureAwait(false));
            }

            GlobalEdlChunk chunk = new()
            {
                FileName = baseName,
                OffsetBytes = offsetBytes,
                RawBytes = rawBytes,
                RawSha256 = rawSha,
                CompressedBytes = compressedLength,
                CompressedSha256 = compressedSha
            };

            CaptureReport(progress, "verify-compression", region.Role, region.Lun, chunkStart, plannedRaw);

            // The exhaustive verification pass reads the finished ZIP, including every raw digest.
            // Append only this compressed chunk and checkpoint it before removing its two scratch files.
            await package.AppendChunkAsync(partPath, chunk, token).ConfigureAwait(false);

            CaptureReport(progress, "verify-compression", region.Role, region.Lun, chunkDone, plannedRaw);

            File.Delete(partPath);

            region.Chunks.Add(chunk);
            manifest.CompressedBytes = checked(manifest.CompressedBytes + compressedLength);
            await WriteManifestAsync(directory, manifest, token).ConfigureAwait(false);

            // The ZIP data and receipt are durable; no previous raw chunk is needed for the next read.
            File.Delete(rawPath);
        }
    }

    private static async Task<string> CaptureSliceAsync(
        string sourcePath,
        long offset,
        long length,
        string destinationPath,
        CancellationToken token)
    {
        if (length <= 0 || length > CaptureMaxGptFragmentBytes)
        {
            throw new InvalidDataException("GPT work slice of " + CaptureText(length) + " bytes is outside the supported bound.");
        }

        byte[] buffer = new byte[checked((int)length)];

        using (FileStream source = new(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CaptureStreamBufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            source.Seek(offset, SeekOrigin.Begin);

            int read = 0;
            while (read < buffer.Length)
            {
                int value = await source
                    .ReadAsync(buffer.AsMemory(read, buffer.Length - read), token)
                    .ConfigureAwait(false);
                if (value <= 0)
                {
                    throw new EndOfStreamException("GPT work file ended before the planned fragment could be sliced.");
                }

                read += value;
            }
        }

        using (FileStream destination = new(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            CaptureStreamBufferBytes,
            FileOptions.Asynchronous))
        {
            await destination.WriteAsync(buffer, token).ConfigureAwait(false);
            await destination.FlushAsync(token).ConfigureAwait(false);
            destination.Flush(true);
        }

        return Sha256Text.Hex(buffer).ToUpperInvariant();
    }

    private static byte[] CaptureReadAllBytes(string path, long expectedLength)
    {
        if (expectedLength <= 0 || expectedLength > CaptureMaxGptFragmentBytes)
        {
            throw new InvalidDataException("Requested work file length of " + CaptureText(expectedLength) + " bytes is outside the supported bound.");
        }

        using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CaptureStreamBufferBytes,
            FileOptions.SequentialScan);

        if (stream.Length != expectedLength)
        {
            throw new InvalidDataException(
                "Work file " + Path.GetFileName(path) + " holds " + CaptureText(stream.Length) + " bytes, expected " + CaptureText(expectedLength) + ".");
        }

        byte[] buffer = new byte[checked((int)expectedLength)];
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
            {
                throw new EndOfStreamException("Work file " + Path.GetFileName(path) + " ended early.");
            }

            offset += read;
        }

        return buffer;
    }

    private static void CaptureExpectRead(EdlReadEvidence evidence, long expectedBytes, string what)
    {
        if (evidence is null)
        {
            throw new InvalidOperationException(what + ": device read returned no evidence.");
        }

        if (evidence.Length != expectedBytes)
        {
            throw new InvalidDataException(what + ": device read produced " + CaptureText(evidence.Length) + " bytes, expected " + CaptureText(expectedBytes) + ".");
        }

        if (string.IsNullOrWhiteSpace(evidence.Sha256))
        {
            throw new InvalidDataException(what + ": device read returned no SHA-256.");
        }
    }

    private static string CaptureNormalizeSha(string? value, string what)
    {
        if (value is null || value.Length != 64)
        {
            throw new InvalidDataException(what + ": SHA-256 is missing or malformed.");
        }

        if (!Sha256Text.IsHex(value))
        {
            throw new InvalidDataException(what + ": SHA-256 is not hexadecimal.");
        }

        return value.ToUpperInvariant();
    }

    private static CaptureGptHeader CaptureDecodeHeader(
        ReadOnlySpan<byte> sector,
        int sectorSize,
        bool primary,
        long myLba,
        long altLba,
        long totalSectors)
    {
        if (sectorSize < 512 || sector.Length < sectorSize)
        {
            throw new InvalidDataException("GPT header sector is too small.");
        }

        if (!sector.Slice(0, 8).SequenceEqual("EFI PART"u8))
        {
            throw new InvalidDataException("GPT header signature 'EFI PART' is missing.");
        }

        uint revision = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(8, 4));
        if (revision != 0x00010000u)
        {
            throw new InvalidDataException("Unsupported GPT revision 0x" + revision.ToString("X8", CultureInfo.InvariantCulture) + ".");
        }

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(12, 4));
        if (headerSize < 92u || headerSize > (uint)sectorSize || headerSize > (uint)sector.Length)
        {
            throw new InvalidDataException("GPT header size " + CaptureText(headerSize) + " is outside 92.." + CaptureText(sectorSize) + ".");
        }

        uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(20, 4));
        if (reserved != 0u)
        {
            throw new InvalidDataException("GPT header reserved field is not zero.");
        }

        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(16, 4));
        byte[] headerCopy = sector.Slice(0, (int)headerSize).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(headerCopy.AsSpan(16, 4), 0u);
        if (CaptureCrc32(headerCopy) != storedCrc)
        {
            throw new InvalidDataException("GPT header CRC32 does not match the header bytes.");
        }

        long headerMyLba = CaptureReadU64(sector.Slice(24, 8), "MyLBA");
        long headerAltLba = CaptureReadU64(sector.Slice(32, 8), "AlternateLBA");
        if (headerMyLba != myLba || headerAltLba != altLba)
        {
            throw new InvalidDataException(
                "GPT header points at MyLBA " + CaptureText(headerMyLba) + " / AlternateLBA " + CaptureText(headerAltLba)
                + ", expected " + CaptureText(myLba) + " / " + CaptureText(altLba) + ".");
        }

        long firstUsable = CaptureReadU64(sector.Slice(40, 8), "FirstUsableLBA");
        long lastUsable = CaptureReadU64(sector.Slice(48, 8), "LastUsableLBA");
        if (firstUsable < 2 || lastUsable < firstUsable || lastUsable >= totalSectors)
        {
            throw new InvalidDataException(
                "GPT usable range " + CaptureText(firstUsable) + ".." + CaptureText(lastUsable)
                + " is outside a disk of " + CaptureText(totalSectors) + " sectors.");
        }

        Guid diskGuid = new(sector.Slice(56, 16));
        if (diskGuid == Guid.Empty)
        {
            throw new InvalidDataException("GPT disk GUID is empty.");
        }

        long entryLba = CaptureReadU64(sector.Slice(72, 8), "PartitionEntryLBA");
        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(80, 4));
        uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(84, 4));

        if (entryCount == 0u)
        {
            throw new InvalidDataException("GPT partition entry count is zero.");
        }

        if (entrySize != 128u)
        {
            throw new InvalidDataException("GPT partition entry size " + CaptureText(entrySize) + " is not 128.");
        }

        long arrayBytes = checked((long)entryCount * entrySize);
        if (arrayBytes <= 0 || arrayBytes > CaptureMaxEntryArrayBytes)
        {
            throw new InvalidDataException("GPT partition entry array of " + CaptureText(arrayBytes) + " bytes exceeds the 4 MiB bound.");
        }

        long arraySectors = (arrayBytes / sectorSize) + (arrayBytes % sectorSize == 0 ? 0 : 1);
        if (arraySectors <= 0)
        {
            throw new InvalidDataException("GPT partition entry array covers no sector.");
        }

        if (primary)
        {
            if (entryLba < 2)
            {
                throw new InvalidDataException("Primary GPT partition entry array starts at LBA " + CaptureText(entryLba) + ", before LBA 2.");
            }

            if (checked(entryLba + arraySectors) > firstUsable)
            {
                throw new InvalidDataException("Primary GPT partition entry array overlaps the first usable sector.");
            }
        }
        else
        {
            if (entryLba <= lastUsable)
            {
                throw new InvalidDataException("Backup GPT partition entry array starts inside the usable range.");
            }

            if (checked(entryLba + arraySectors) > totalSectors - 1)
            {
                throw new InvalidDataException("Backup GPT partition entry array overlaps the last sector.");
            }
        }

        return new CaptureGptHeader(entryLba, arraySectors, firstUsable, lastUsable, diskGuid);
    }

    private static long CaptureReadU64(ReadOnlySpan<byte> value, string field)
    {
        ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(value);
        if (raw > long.MaxValue)
        {
            throw new InvalidDataException("GPT " + field + " is out of range.");
        }

        return (long)raw;
    }

    private static uint[] CaptureCreateCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint index = 0; index < 256u; index++)
        {
            uint value = index;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1u) != 0u ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[(int)index] = value;
        }

        return table;
    }

    private static uint CaptureCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in data)
        {
            crc = CaptureCrc32Table[(int)((crc ^ value) & 0xFFu)] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static string CaptureResolveParent(string chosenParent)
    {
        if (string.IsNullOrWhiteSpace(chosenParent))
        {
            throw new ArgumentException("The backup parent directory must be supplied.", nameof(chosenParent));
        }

        if (!Path.IsPathFullyQualified(chosenParent))
        {
            throw new ArgumentException("The backup parent directory must be an absolute path.", nameof(chosenParent));
        }

        string full = Path.GetFullPath(chosenParent);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException("The backup parent directory does not exist: " + full);
        }

        FileAttributes attributes = File.GetAttributes(full);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("The backup parent directory is a reparse point; choose a real directory.");
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            throw new InvalidOperationException("The backup parent path is not a directory: " + full);
        }

        return full;
    }

    /// <summary>Whether the selected volume is known to limit individual ZIP files to less than 4 GiB.</summary>
    public static bool HasFat32PackageLimit(string directory)
    {
        try
        {
            return IsFat32PackageFormat(BackupDestinationVolumeFormat(directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static long? CaptureEnsureSpace(string directory, long nextRawBytes)
    {
        long required;
        try
        {
            // Raw staging, a possibly incompressible gzip chunk, and the ZIP append coexist briefly.
            required = checked(3 * nextRawBytes + CaptureSpaceMarginBytes);
        }
        catch (OverflowException)
        {
            required = long.MaxValue;
        }

        long? available = GetDestinationFreeBytes(directory);

        if (available.HasValue && available.Value < required)
        {
            throw new BackupDestinationSpaceException(
                available.Value,
                required,
                "Not enough free space on " + directory + ": " + CaptureText(available.Value)
                + " bytes available, at least " + CaptureText(required) + " bytes are required for this capture.");
        }
        return available;
    }

    public static long? GetDestinationFreeBytes(string directory) =>
        InternalInstallPackageSnapshot.TryGetAvailableFreeBytes(directory);

    private sealed class CaptureProgress(IProgress<GlobalEdlProgress>? observer, GlobalEdlPackageWriter package)
        : IProgress<GlobalEdlProgress>
    {
        private long _previouslyRead;
        private long _chunkRead;
        private long _chunkSize;
        private long _planOffset;

        public long EstimatedRawBytes { get; set; }
        public long? AvailableBytes { get; set; }

        public void BeginChunk(long planOffset, long size)
        {
            _previouslyRead += _chunkRead;
            _chunkRead = 0;
            _chunkSize = size;
            _planOffset = planOffset;
        }

        public void ChunkRead(long bytes) => _chunkRead = Math.Clamp(bytes, _chunkRead, _chunkSize);

        public void Report(GlobalEdlProgress value)
        {
            if (value.Stage == "read-partition")
                ChunkRead(value.CompletedBytes - _planOffset);
            observer?.Report(value with
            {
                Capture = new(EstimatedRawBytes, _previouslyRead + _chunkRead, package.StoredBytes, AvailableBytes),
            });
        }
    }

    private static string CaptureLogPath(string logDirectory, int lun, string suffix)
    {
        return Path.Combine(logDirectory, "lun" + CaptureText(lun) + "-" + suffix);
    }

    private static string CaptureSanitize(string value)
    {
        StringBuilder builder = new(value.Length);
        foreach (char c in value)
        {
            if (c < 128 && char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append('_');
            }
        }

        string text = builder.ToString();
        if (text.Length == 0)
        {
            return "region";
        }

        return text.Length > 40 ? text.Substring(0, 40) : text;
    }

    private static string CaptureText(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string CaptureText(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string CaptureText(uint value) => value.ToString(CultureInfo.InvariantCulture);

    private static void CaptureReport(
        IProgress<GlobalEdlProgress>? progress,
        string stage,
        string? role,
        int? lun,
        long completedBytes,
        long totalBytes)
    {
        if (progress is null)
        {
            return;
        }

        try
        {
            Report(progress, stage, role, lun, completedBytes, totalBytes);
        }
        catch
        {
            // A faulty display callback must never abort a capture.
        }
    }

    private sealed record CaptureGptHeader(
        long EntryLba,
        long ArraySectors,
        long FirstUsable,
        long LastUsable,
        Guid DiskGuid);

    /// <summary>
    /// Forwards approximate device-transfer counters synchronously; no synchronization context is captured and
    /// no value is queued.
    /// </summary>
    private sealed class CaptureTransferProgress : IProgress<EdlTransferProgress>
    {
        private readonly IProgress<GlobalEdlProgress>? _outer;
        private readonly string _stage;
        private readonly string? _role;
        private readonly int _lun;
        private readonly long _baseCompleted;
        private readonly long _total;

        internal CaptureTransferProgress(
            IProgress<GlobalEdlProgress>? outer,
            string stage,
            string? role,
            int lun,
            long baseCompleted,
            long total)
        {
            _outer = outer;
            _stage = stage;
            _role = role;
            _lun = lun;
            _baseCompleted = baseCompleted;
            _total = total;
        }

        public void Report(EdlTransferProgress value)
        {
            long completed = _baseCompleted;
            if (value is not null && value.CompletedBytes > 0)
            {
                completed = value.CompletedBytes > long.MaxValue - _baseCompleted
                    ? long.MaxValue
                    : _baseCompleted + value.CompletedBytes;
            }

            if (_total > 0 && completed > _total)
            {
                completed = _total;
            }

            CaptureReport(_outer, _stage, _role, _lun, completed, _total);
        }
    }
}
