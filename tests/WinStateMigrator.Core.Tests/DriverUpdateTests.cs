using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class DriverUpdateTests
{
    [Theory]
    [InlineData(@"PCI\VEN_1002&DEV_7550", "AMD Radeon RX 9070 XT", "DISPLAY", DriverHardwareCategory.GpuAndDisplay)]
    [InlineData(@"DISPLAY\DELA212\7&27C3EF70", "Alienware AW3423DWF(DisplayPort1)", "Monitor", DriverHardwareCategory.GpuAndDisplay)]
    [InlineData(@"USB\VID_1C75&PID_0213", "Minifuse 1", "MEDIA", DriverHardwareCategory.SoundAndAudio)]
    [InlineData(@"HDAUDIO\FUNC_01&VEN_10EC", "Realtek High Definition Audio", "MEDIA", DriverHardwareCategory.SoundAndAudio)]
    [InlineData(@"ACPI\GenuineIntel_-_Intel64", "Intel(R) Core(TM) i7-14700KF", "Processor", DriverHardwareCategory.CpuAndMotherboard)]
    [InlineData(@"PCI\VEN_8086&DEV_7A23", "Intel(R) SMBus - 7A23", "System", DriverHardwareCategory.CpuAndMotherboard)]
    [InlineData(@"PCI\VEN_10EC&DEV_8125", "Realtek Gaming 2.5GbE Family Controller", "Net", DriverHardwareCategory.NetworkAndWireless)]
    [InlineData(@"PCI\VEN_144D&DEV_A80A", "Standard NVM Express Controller", "SCSIAdapter", DriverHardwareCategory.StorageAndUsb)]
    public void ClassifyHardware_RoutesEveryPartToRightCategory(string deviceId, string name, string cls, DriverHardwareCategory expected)
    {
        var actual = DriverUpdateService.ClassifyHardware(deviceId, name, cls, "");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(@"ROOT\NdisWanIp\0000", "WAN Miniport (IP)", "Net", true)]
    [InlineData(@"SWD\MMDEVAPI\Audio", "Speakers", "AudioEndpoint", true)]
    [InlineData(@"ACPI\PNP0800\4&123", "System speaker", "System", true)]
    [InlineData(@"PCI\VEN_1002&DEV_7550", "AMD Radeon RX 9070 XT", "DISPLAY", false)]
    [InlineData(@"USB\VID_1532&PID_0529", "Razer USB Sound Card", "MEDIA", false)]
    public void ShouldExcludeVirtualOrNoiseDevice_FiltersJunkAndKeepsRealHardware(string deviceId, string name, string cls, bool expectedExclude)
    {
        var actual = DriverUpdateService.ShouldExcludeVirtualOrNoiseDevice(deviceId, name, cls, "Microsoft");
        Assert.Equal(expectedExclude, actual);
    }

    [Fact]
    public void ParseWmiDate_ParsesDmtfFormatCleanly()
    {
        var dt = DriverUpdateService.ParseWmiDate("20261023000000.000000+***");
        Assert.NotNull(dt);
        Assert.Equal(new DateTime(2026, 10, 23), dt.Value);
        Assert.Null(DriverUpdateService.ParseWmiDate(""));
    }
}
