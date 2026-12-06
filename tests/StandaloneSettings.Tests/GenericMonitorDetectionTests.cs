using DesktopToolbox.Windows.DeskSwitch;
using NianLink.Windows;

public class GenericMonitorDetectionTests
{
    [Theory]
    [InlineData(true, 0u)]
    [InlineData(true, 256u)]
    [InlineData(false, 15u)]
    public void UnusableInputReplyIsNotReportedAsReadable(bool apiOk, uint current)
    {
        Assert.Null(MonitorInputCapabilities.ValidCurrentInput(apiOk, current));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(15u)]
    [InlineData(255u)]
    public void UsableInputReplyPreservesTheReportedCode(uint current)
    {
        Assert.Equal(current, MonitorInputCapabilities.ValidCurrentInput(true, current));
    }

    [Fact]
    public void SuccessfulApiWithZeroIsShownAsUnknownWhileReportedOptionsRemainAvailable()
    {
        var observed = MonitorInputCapabilities.FromObservation("screen", "screen", true, 0, 0,
            [new(15, "DP1"), new(16, "DP2")]);
        Assert.False(observed.CanReadInput);
        Assert.Null(observed.CurrentInput);
        Assert.Equal(2, observed.Inputs.Length);
        Assert.Contains("无效", observed.Message);
    }

    [Fact]
    public void FailedApiIsReportedAsUnreadableWithoutConfusingErrorWithInputValue()
    {
        var observed = MonitorInputCapabilities.FromObservation("screen", "screen", false, 15, 123, []);
        Assert.False(observed.CanReadInput);
        Assert.Null(observed.CurrentInput);
        Assert.Contains("123", observed.Message);
    }

    [Fact]
    public void ReportedVendorInputKeepsItsHexCodeWithoutAssumingItIsUsbC()
    {
        var input = Assert.Single(MonitorInputCapabilities.Parse("vcp(10 60(1B))"));
        Assert.Equal(27u, input.Value);
        Assert.DoesNotContain("USB-C", input.Label, StringComparison.OrdinalIgnoreCase);
        var screen = new DisplayMonitorInfo("id", "screen", 15, [input, new(15, "DP (15)")], true, "");
        Assert.Contains("0x1B", DisplayInputSelection.Choices(screen)[0].Label);
    }

    [Fact]
    public void StandardNamesAreHintsNotAnAssertionOfPhysicalPort()
    {
        var inputs = MonitorInputCapabilities.Parse("vcp(60(0F 10 11))");
        var screen = new DisplayMonitorInfo("id", "screen", 15, inputs, true, "");
        // The dropdown keeps the reported names short; the “names are display hints”
        // caveat is shown once in the page status line instead of every option.
        Assert.Equal(new[] { "DisplayPort 1", "DisplayPort 2", "HDMI 1" },
            DisplayInputSelection.Choices(screen).Select(choice => choice.Label));
        Assert.All(DisplayInputSelection.Choices(screen), choice => Assert.DoesNotContain("需确认", choice.Label));
    }

    [Fact]
    public void RealWorldNestedCapabilitiesExposeThreeReportedInputs()
    {
        const string capabilities = "(prot(monitor)type(lcd)model(Legion Y27q-30)cmds(01 02 03 07 0C E3 F3)vcp(02 04(4C 31 2E 32) 05 08 10 12 14(01 05 06 08 0B) 16 18 1A 52 72(05 78 FB 50 64 78 8C A0) 60(11 12 0F) AC AE B2 B6 C8 C9 CC(02 03 04 05 06 09 0A 0D) DF C6(03 00 DF 00 C0 C4 00 78 00 88 80 00 C8 00 64 00 00 00 00) C9(4C) 86(02 05) F6(02) F7(01(04) 02 09(01 03(05 78 FB 50 64 78 8C A0) 04(00 03 04 05 06)) 0A(01 03(05 78 FB 50 64 78 8C A0) 04(00 03 04 05 06)) 0B(00 01) 1C) F8(01(04) 02 09(01 03(05 78 FB 50 64 78 8C A0) 04(00 03 04 05 06)) 0A(01 03(05 78 FB 50 64 78 8C A0) 04(00 03 04 05 06)) 0B(00 01) 1C) F9(00 01 02 03 04 05 06 0A) FA(10 12 14 E0 EA EF) EB(01 02) EC(00 01) EF(00 01 06 07 08 09) D6(01 04 05) E0(00 03 04 05 06) EA(00 01) FB FC FD)mccs_ver(2.2)mswhql(1))";
        var choices = DisplayInputSelection.Choices(MonitorInputCapabilities.FromObservation("monitor", "screen", true, 17, 0, MonitorInputCapabilities.Parse(capabilities)));
        Assert.Equal(new uint[] { 17, 18, 15 }, choices.Select(choice => choice.Code));
        Assert.Equal(new[] { "HDMI 1", "HDMI 2", "DisplayPort 1" }, choices.Select(choice => choice.Label));
        Assert.All(choices, choice => Assert.DoesNotContain("需确认", choice.Label));
    }

    [Fact]
    public void ValidReplyIsAReportedNumberNotProofOfVisibleInput()
    {
        var monitor = MonitorInputCapabilities.FromObservation("monitor", "screen", true, 17, 0, []);
        Assert.True(monitor.CanReadInput);
        Assert.Contains("报告", monitor.Message);
        Assert.Contains("不代表实际画面", monitor.Message);
    }
}
