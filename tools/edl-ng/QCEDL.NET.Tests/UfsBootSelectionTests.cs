using System.Text;
using System.Xml.Linq;
using Qualcomm.EmergencyDownload.Layers.APSS.Firehose;

namespace QCEDL.NET.Tests;

public sealed class UfsBootSelectionTests
{
    private static readonly byte[] Ack = "<data><response value=\"ACK\" /></data>"u8.ToArray();
    private static readonly byte[] Nak = "<data><response value=\"NAK\" /></data>"u8.ToArray();
    private static byte[] Info(string line)
    {
        var entry = new XElement("data", new XElement("log", new XAttribute("value", line)));
        return Encoding.UTF8.GetBytes(entry.ToString(SaveOptions.DisableFormatting));
    }

    private static byte[] Enabled(int value)
    {
        return Info($"INFO: bBootLunEn = 0x{value:X}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ExplicitReadbackMatchesRequestedBootUnit(int target)
    {
        using var transport = new FirehoseEraseRecordingTransport(Enabled(3 - target), Ack, Ack, Enabled(target), Ack);
        var result = new QualcommFirehose(transport).SelectBootUnit(target);

        Assert.Equal(UfsBootSelectionResult.SetVerified, result);
        Assert.Equal(3, transport.Commands.Count);
        var setting = XDocument.Parse(Encoding.UTF8.GetString(transport.Commands[1])).Root!.Element("setbootablestoragedrive");
        Assert.Equal(target.ToString(System.Globalization.CultureInfo.InvariantCulture), setting?.Attribute("value")?.Value);
        Assert.NotNull(XDocument.Parse(Encoding.UTF8.GetString(transport.Commands[2])).Root!.Element("getstorageinfo"));
    }

    [Fact]
    public void MatchingIndependentReadingSkipsWrite()
    {
        using var transport = new FirehoseEraseRecordingTransport(Enabled(2), Ack);
        Assert.Equal(UfsBootSelectionResult.AlreadyVerified, new QualcommFirehose(transport).SelectBootUnit(2));
        _ = Assert.Single(transport.Commands);
    }

    [Fact]
    public void PerLunDescriptorAndBootCapabilityDoNotProveSelectedBootUnit()
    {
        using var transport = new FirehoseEraseRecordingTransport(
            Info("INFO: UFS Boot LUN ID: = 0x2"), Info("INFO: UFS Boot Partition Enabled: 0x1"), Ack, Ack);
        Assert.Equal(UfsBootSelectionResult.SetAccepted, new QualcommFirehose(transport).SelectBootUnit(2));
        Assert.Equal(2, transport.Commands.Count);
    }

    [Fact]
    public void RejectedSelectionCannotBeReportedAsAccepted()
    {
        using var transport = new FirehoseEraseRecordingTransport(Enabled(2), Ack, Nak);
        _ = Assert.Throws<IOException>(() => new QualcommFirehose(transport).SelectBootUnit(1));
        Assert.Equal(2, transport.Commands.Count);
    }

    [Fact]
    public void AckWithoutMatchingAvailableReadbackFails()
    {
        using var transport = new FirehoseEraseRecordingTransport(Enabled(2), Ack, Ack, Enabled(2), Ack);
        _ = Assert.Throws<InvalidDataException>(() => new QualcommFirehose(transport).SelectBootUnit(1));
    }

    [Fact]
    public void ReadbackDisappearingAfterWriteFails()
    {
        using var transport = new FirehoseEraseRecordingTransport(Enabled(2), Ack, Ack, Ack);
        _ = Assert.Throws<InvalidDataException>(() => new QualcommFirehose(transport).SelectBootUnit(1));
    }

    [Fact]
    public void BadQueryAndInvalidTargetDoNotTriggerWrite()
    {
        using var transport = new FirehoseEraseRecordingTransport(Nak);
        var device = new QualcommFirehose(transport);
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => device.SelectBootUnit(0));
        Assert.Empty(transport.Commands);
        _ = Assert.Throws<IOException>(() => device.SelectBootUnit(1));
        _ = Assert.Single(transport.Commands);
    }
}
