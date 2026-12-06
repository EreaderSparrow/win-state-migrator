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

    [Theory]
    [InlineData("MediaTek Inc. - Ports - 3.0.1511.0", "3.0.1511.0")]
    [InlineData("Alienware SoftwareComponent Driver Update (2.11.5.0)", "2.11.5.0")]
    [InlineData("Microsoft Corporation AudioProcessingObject Driver Update (1.0.4.55794)", "1.0.4.55794")]
    [InlineData("Generic Hardware Driver Update", "Latest WHQL")]
    public void ExtractVersionFromTitle_ExtractsExactVersionStrings(string title, string expected)
    {
        Assert.Equal(expected, DriverUpdateService.ExtractVersionFromTitle(title));
    }

    [Fact]
    public void InstalledHardwareDriverInfo_FormatsBeforeAndAfterColumnsAccurately()
    {
        var withUpdate = new InstalledHardwareDriverInfo(
            DeviceId: @"SWC\VID001&PID0001",
            HardwareId: @"SWC\VID001&PID0001",
            DeviceName: "Alienware Component",
            Category: DriverHardwareCategory.PeripheralsAndOther,
            CategoryLabel: "Peripherals & Other",
            DeviceClass: "SOFTWARECOMPONENT",
            Manufacturer: "Alienware",
            DriverProvider: "Alienware",
            DriverVersion: "2.9.2.0",
            DriverDate: new DateTime(2025, 8, 14),
            IsSigned: true,
            IsMicrosoftInbox: false,
            ConfigErrorCode: 0,
            HealthStatus: DriverHealthStatus.UpdateAvailable,
            StatusText: "Update Available",
            MatchedUpdateId: "u1",
            AvailableVersion: "2.11.5.0",
            AvailableDate: new DateTime(2026, 10, 23));

        Assert.True(withUpdate.HasAvailableUpdate);
        Assert.Equal("2.9.2.0  (2025-08-14)", withUpdate.BeforeVersionDateText);
        Assert.Equal("2.11.5.0  (2026-10-23)", withUpdate.AfterVersionDateText);

        var upToDate = withUpdate with { MatchedUpdateId = null, AvailableVersion = null, AvailableDate = null };
        Assert.False(upToDate.HasAvailableUpdate);
        Assert.Equal("Up to date", upToDate.AfterVersionDateText);
    }

    [Fact]
    public void LiveTerminalBus_SplitsMultilineOutputAndDeliversFormattedEvents()
    {
        var captured = new List<TerminalLogLine>();
        void Handler(TerminalLogLine line) => captured.Add(line);

        LiveTerminalBus.LineWritten += Handler;
        try
        {
            LiveTerminalBus.Command("pnputil.exe /scan-devices");
            LiveTerminalBus.Output("Line 1\r\nLine 2\n");

            Assert.True(captured.Count >= 3);
            Assert.Contains(captured, l => l.Kind == TerminalLineKind.Command && l.Text.Contains("pnputil.exe"));
            Assert.Contains(captured, l => l.Kind == TerminalLineKind.Output && l.Text == "Line 1");
            Assert.Contains(captured, l => l.Kind == TerminalLineKind.Output && l.Text == "Line 2");
        }
        finally
        {
            LiveTerminalBus.LineWritten -= Handler;
        }
    }

    [Theory]
    [InlineData(unchecked((int)0x80240016), false, "Another driver installer")]
    [InlineData(unchecked((int)0x80240004), false, "PC restart")]
    [InlineData(unchecked((int)0x8024200B), true, "PC restart")]
    [InlineData(unchecked((int)0x800F020B), false, "unplugged")]
    public void DescribeWuHResult_MapsErrorCodesToClearReasons(int hr, bool rebootPending, string expectedSubstring)
    {
        var desc = DriverUpdateService.DescribeWuHResult(hr, rebootPending);
        Assert.Contains(expectedSubstring, desc, StringComparison.OrdinalIgnoreCase);
    }
}
