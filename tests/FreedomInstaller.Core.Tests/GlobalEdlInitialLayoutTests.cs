using System.Collections.Generic;
using System.IO;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

/// <summary>
/// The per-model layout checks used to determine restore eligibility. Each synthetic LUN's GPT
/// pair is decoded and checked before its layout is passed to the production validator.
/// </summary>
public sealed class GlobalEdlInitialLayoutTests
{
    [Fact]
    public void Tb710fu_layout_satisfies_the_tb710fu_contract()
    {
        Validate(new GlobalEdlTestDevice(tb710fu: true), "TB710FU");
    }

    [Fact]
    public void G4_and_G5_layouts_still_satisfy_their_own_contracts()
    {
        Validate(new GlobalEdlTestDevice(), "TB322FC");
        Validate(new GlobalEdlTestDevice(gen5: true), "TB323FU");
    }

    [Fact]
    public void Tb710fu_layout_does_not_satisfy_the_g4_contract()
    {
        // TB322FC requires lenovocust / lenovoraw, which the TB710FU layout does not carry.
        Assert.Throws<InvalidDataException>(() => Validate(new GlobalEdlTestDevice(tb710fu: true), "TB322FC"));
    }

    [Fact]
    public void G5_layout_does_not_satisfy_the_tb710fu_contract()
    {
        // TB710FU requires proinfo / lenovolock, which the G5 layout does not carry.
        Assert.Throws<InvalidDataException>(() => Validate(new GlobalEdlTestDevice(gen5: true), "TB710FU"));
    }

    [Theory]
    [InlineData("tb710fu")]
    [InlineData(" TB710FU")]
    [InlineData("TB710F")]
    public void Tb710fu_contract_is_selected_only_by_the_exact_model(string model)
    {
        Assert.Throws<InvalidDataException>(() => Validate(new GlobalEdlTestDevice(tb710fu: true), model));
    }

    private static void Validate(GlobalEdlTestDevice device, string model)
    {
        var tables = new Dictionary<int, GptTable>();
        var sources = new Dictionary<int, GlobalEdlGptSource>();
        foreach ((int lun, byte[] disk) in device.Disks)
        {
            // The whole synthetic disk is both fragments: primary from LBA 0, backup ending at the disk end.
            tables[lun] = OriginalGptImporter.Parse(disk, disk, GlobalEdlTestDevice.SectorSize, disk.LongLength);
            sources.Add(lun, GlobalEdlGptSource.MatchingPair);
        }
        GlobalEdlBackup.ValidateObservedLayout(tables, model, sources);
    }
}
