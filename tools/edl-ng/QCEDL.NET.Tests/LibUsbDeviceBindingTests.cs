using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Qualcomm.EmergencyDownload.Layers.APSS.Firehose;
using Qualcomm.EmergencyDownload.Layers.APSS.Firehose.Xml.Elements;
using Qualcomm.EmergencyDownload.Transport;

namespace QCEDL.NET.Tests;

public sealed class LibUsbDeviceBindingTests
{
    private const string Serial = "0011AABB";
    private const string OriginalProduct = "QUSB__BULK_CID:0402_SN:0011AABB";
    private static readonly byte[] Ack = "<data><response value=\"ACK\" /></data>"u8.ToArray();

    [Theory]
    [InlineData(null, StorageType.Ufs)]
    [InlineData(StorageType.Ufs, StorageType.Ufs)]
    [InlineData(StorageType.Sdcc, StorageType.Sdcc)]
    [InlineData(StorageType.Nand, StorageType.Nand)]
    public void RecoveryAndConfigurationResolveTheSameStorageType(StorageType? requested, StorageType resolved)
    {
        Assert.Equal(resolved, requested.WithFirehoseDefault());
    }

    private sealed class Device(string? productWhenOpened, FirehoseEraseRecordingTransport? transport = null)
    {
        internal string? ProductWhenOpened { get; set; } = productWhenOpened;
        internal bool IsOpen { get; set; }
        internal string? Product => IsOpen ? ProductWhenOpened : OriginalProduct;
        internal List<string> Calls { get; } = [];

        internal UfsBootSelectionResult SelectBootUnit(int target)
        {
            Assert.True(IsOpen);
            Assert.NotNull(transport);
            return new QualcommFirehose(transport).SelectBootUnit(target);
        }
    }

    private static Device Bind(IEnumerable<Device> devices)
    {
        return LibUsbDeviceBinding.OpenSingle(devices,
            device =>
            {
                device.Calls.Add("open");
                device.IsOpen = true;
            },
            device =>
            {
                device.Calls.Add("read product");
                return device.Product;
            },
            device =>
            {
                device.Calls.Add("close");
                device.IsOpen = false;
            },
            Serial);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("QUSB__BULK_CID:0402")]
    [InlineData("QUSB__BULK_CID:0402_SN:")]
    [InlineData("QUSB__BULK_CID:0402_SN:0011AABZ")]
    [InlineData("QUSB__BULK_CID:0402_SN:0011AABBC")]
    [InlineData("QUSB__BULK_CID:0402_SN:0011AABB_SN:0011AABB")]
    [InlineData("QUSB__BULK_CID:0402_SN:2233CCDD_SN:0011AABB")]
    [InlineData("QUSB__BULK_CID:0402_SN:2233CCDD")]
    public void InvalidOpenedProductClosesHandleBeforeAnyProtocolCommand(string? actualProduct)
    {
        using var transport = new FirehoseEraseRecordingTransport(Ack, Ack) { Backend = TransportBackend.LibUsb };
        var found = new Device(actualProduct, transport);
        Assert.Equal(OriginalProduct, found.Product);

        _ = Assert.ThrowsAny<IOException>(() => Bind([found]).SelectBootUnit(1));

        Assert.Equal(["open", "read product", "close"], found.Calls);
        Assert.False(found.IsOpen);
        Assert.Empty(transport.Commands);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void AmbiguousDiscoveryOpensNoHandle(int count)
    {
        var devices = Enumerable.Range(0, count).Select(_ => new Device(OriginalProduct)).ToArray();

        _ = Assert.ThrowsAny<IOException>(() => Bind(devices));

        Assert.All(devices, device => Assert.Empty(device.Calls));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void VerifiedHandleCanSelectEitherBootUnit(int target)
    {
        using var transport = new FirehoseEraseRecordingTransport(Ack, Ack) { Backend = TransportBackend.LibUsb };
        var device = new Device("QUSB__BULK_CID:0402_SN:0011aabb", transport);
        var opened = Bind([device]);

        Assert.Same(device, opened);
        Assert.True(opened.IsOpen);
        Assert.Equal(["open", "read product"], opened.Calls);
        Assert.Equal(UfsBootSelectionResult.SetAccepted, opened.SelectBootUnit(target));
        var selection = XDocument.Parse(Encoding.UTF8.GetString(transport.Commands[1])).Root!.Element("setbootablestoragedrive");
        Assert.Equal(target.ToString(CultureInfo.InvariantCulture), selection?.Attribute("value")?.Value);
    }

    [Fact]
    public void ReopenDoesNotReusePriorIdentity()
    {
        using var nextSession = new FirehoseEraseRecordingTransport(Ack, Ack) { Backend = TransportBackend.LibUsb };
        var device = new Device(OriginalProduct, nextSession);
        _ = Bind([device]);
        device.IsOpen = false;
        device.ProductWhenOpened = "QUSB__BULK_CID:0402_SN:2233CCDD";

        _ = Assert.ThrowsAny<IOException>(() => Bind([device]).SelectBootUnit(2));

        Assert.Equal(["open", "read product", "open", "read product", "close"], device.Calls);
        Assert.False(device.IsOpen);
        Assert.Empty(nextSession.Commands);
    }
}
