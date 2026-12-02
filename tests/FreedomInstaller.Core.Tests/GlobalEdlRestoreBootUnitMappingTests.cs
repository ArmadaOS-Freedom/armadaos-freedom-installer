using System.Collections.Generic;
using System.IO;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

/// <summary>
/// The per-model UFS boot unit mapping of a 9008 global restore. Every supported model keeps xbl_a on
/// LUN1 and xbl_b on LUN2, so slot a selects boot unit 1 and slot b selects boot unit 2.
/// </summary>
public sealed class GlobalEdlRestoreBootUnitMappingTests
{
    [Theory]
    [InlineData("TB322FC", false, false, "a", 1)]
    [InlineData("TB322FC", false, false, "b", 2)]
    [InlineData("TB323FU", true, false, "a", 1)]
    [InlineData("TB323FU", true, false, "b", 2)]
    [InlineData("TB710FU", false, true, "a", 1)]
    [InlineData("TB710FU", false, true, "b", 2)]
    public void Active_slot_selects_the_boot_unit_holding_its_xbl(
        string model, bool gen5, bool tb710fu, string slot, int expectedLun)
    {
        var tables = Tables(new GlobalEdlTestDevice(gen5: gen5, tb710fu: tb710fu, activeSlot: slot));

        (string resolved, int lun) = CurrentBootSlot.ResolveGlobalRestoreTarget(model, tables, new byte[32]);

        Assert.Equal(slot, resolved);
        Assert.Equal(expectedLun, lun);
    }

    [Fact]
    public void Tb710fu_without_any_slot_record_is_still_refused()
    {
        var tables = Tables(new GlobalEdlTestDevice(tb710fu: true, activeSlot: null));

        Assert.Throws<InvalidDataException>(
            () => CurrentBootSlot.ResolveGlobalRestoreTarget("TB710FU", tables, new byte[32]));
    }

    [Theory]
    [InlineData("tb710fu")]
    [InlineData("TB710F")]
    [InlineData("TB320FC")]
    public void Only_the_exact_supported_models_have_a_mapping(string model)
    {
        var tables = Tables(new GlobalEdlTestDevice(tb710fu: true));

        Assert.Throws<InvalidDataException>(
            () => CurrentBootSlot.ResolveGlobalRestoreTarget(model, tables, new byte[32]));
    }

    [Fact]
    public void Tb710fu_global_restore_write_route_stays_closed()
    {
        Assert.Throws<System.InvalidOperationException>(() => DeviceModelRoutes.RequireWriteRoute("TB710FU"));
    }

    private static Dictionary<int, GptTable> Tables(GlobalEdlTestDevice device)
    {
        var tables = new Dictionary<int, GptTable>();
        foreach ((int lun, byte[] disk) in device.Disks)
        {
            tables[lun] = OriginalGptImporter.Parse(disk, disk, GlobalEdlTestDevice.SectorSize, disk.LongLength);
        }

        return tables;
    }
}
