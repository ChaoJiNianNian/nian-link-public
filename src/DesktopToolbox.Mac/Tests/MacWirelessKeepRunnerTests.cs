using System.Xml;
using System.Xml.Linq;
using DesktopToolbox.Mac.Services;

namespace DesktopToolbox.Mac.Tests;

public sealed class MacWirelessKeepRunnerTests
{
    [Fact]
    public void EnableInstallsPersistentLaunchdPolicyInsteadOfOneShotIfconfig()
    {
        var start = MacWirelessCommandRunner.CreateStartInfo(MacWirelessCommand.EnableKeep);
        Assert.Equal("/usr/bin/osascript", start.FileName);
        Assert.Equal("-e", start.ArgumentList[0]);
        Assert.Contains("bootstrap", start.ArgumentList[1]);
        Assert.Contains(MacWirelessKeepDefinition.PlistPath, start.ArgumentList[1]);
        Assert.Contains("with administrator privileges", start.ArgumentList[1]);
        Assert.DoesNotContain("sudo", start.ArgumentList[1]);
    }

    [Fact]
    public void ReadPolicyNeverRequestsAdministratorAuthorization()
    {
        var start = MacWirelessCommandRunner.CreateStartInfo(MacWirelessCommand.ReadKeepState);
        Assert.Equal("/bin/sh", start.FileName);
        Assert.Equal("-c", start.ArgumentList[0]);
        Assert.DoesNotContain("administrator privileges", string.Join(" ", start.ArgumentList));
        Assert.DoesNotContain("launchctl enable", start.ArgumentList[1]);
        Assert.DoesNotContain("launchctl bootstrap", start.ArgumentList[1]);
        Assert.DoesNotContain("launchctl disable", start.ArgumentList[1]);
    }

    [Fact]
    public void SystemJobRunsOnlyAFixedShellBranchOnTheUserFlag()
    {
        using var reader = XmlReader.Create(new StringReader(MacWirelessKeepDefinition.Plist), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var children = XDocument.Load(reader).Root!.Element("dict")!.Elements().ToArray();
        var values = Enumerable.Range(0, children.Length / 2).ToDictionary(i => children[2 * i].Value, i => children[2 * i + 1]);
        Assert.Equal(MacWirelessKeepDefinition.Label, values["Label"].Value);
        Assert.Equal(new[] { "/bin/sh", "-c" }, values["ProgramArguments"].Elements("string").Take(2).Select(n => n.Value));
        var command = values["ProgramArguments"].Elements("string").Last().Value;
        Assert.Contains(MacWirelessKeepDefinition.FlagPath, command);
        Assert.Contains("/sbin/ifconfig awdl0 down", command);
        Assert.Contains("/sbin/ifconfig awdl0 up", command);
        Assert.Equal("true", values["RunAtLoad"].Name.LocalName);
        Assert.Equal("3", values["StartInterval"].Value);
        Assert.Equal("1", values["ThrottleInterval"].Value);
        Assert.Equal("/Users/Shared", values["WatchPaths"].Elements("string").Single().Value);
        Assert.False(values.ContainsKey("KeepAlive"));
        Assert.Equal(6, values.Count);
    }

    [Theory]
    [InlineData("NIAN_WIRELESS_KEEP_V3:1:1:1:0", true, true, true, true, false)]
    [InlineData("NIAN_WIRELESS_KEEP_V3:0:1:1:0", false, false, true, true, false)]
    [InlineData("NIAN_WIRELESS_KEEP_V3:1:0:0:0", true, true, false, false, false)]
    [InlineData("NIAN_WIRELESS_KEEP_V3:0:0:0:1", false, false, false, false, true)]
    public void PolicyProtocolMapsEveryStateWithoutGuessing(string output, bool keep, bool smoothKeep,
        bool installed, bool loaded, bool disabled)
    {
        var result = MacWirelessKeepDefinition.ParseReadResult(new(0, output));
        Assert.Equal(keep, result.KeepEnabled);
        Assert.Equal(smoothKeep, result.SmoothKeep);
        Assert.Equal(installed, result.SmoothInstalled);
        Assert.Equal(loaded, result.SmoothLoaded);
        Assert.Equal(disabled, result.SmoothDisabled);
        Assert.Empty(result.Error);
    }

    [Theory]
    [InlineData(73, "configuration conflict")]
    [InlineData(1, "permission denied")]
    [InlineData(5, "unavailable launchd domain")]
    public void UntrustedOrUnknownReadFailureNeverBecomesDisabled(int exitCode, string error)
    {
        var result = MacWirelessKeepDefinition.ParseReadResult(new(exitCode, "", error));
        Assert.Null(result.KeepEnabled);
        Assert.NotEmpty(result.Error);
        Assert.DoesNotContain(error, result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NIAN_WIRELESS_KEEP_V3:1:1:1:0\nNIAN_WIRELESS_KEEP_V3:0:1:1:0")]
    [InlineData("NIAN_WIRELESS_KEEP_V3:2:0:0:0")]
    [InlineData("NIAN_WIRELESS_KEEP_V3:1:1")]
    [InlineData("some other successful command")]
    public void UnexpectedReadProtocolRemainsUnknown(string output)
    {
        var result = MacWirelessKeepDefinition.ParseReadResult(new(0, output));
        Assert.Null(result.KeepEnabled);
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public void InterruptedReadPreservesCancellationAndTimeout()
    {
        var cancelled = new MacWirelessCommandResult(-1, Cancelled: true);
        var timedOut = new MacWirelessCommandResult(-1, TimedOut: true);
        Assert.Equal(cancelled, MacWirelessKeepDefinition.ParseReadResult(cancelled));
        Assert.Equal(timedOut, MacWirelessKeepDefinition.ParseReadResult(timedOut));
    }

    [Fact]
    public void PrivilegedInstallReplacesOnlyOurOwnPolicyFile()
    {
        var script = MacWirelessKeepDefinition.EnableScript;
        Assert.Contains("safe_dir /Library\nsafe_dir /Library/LaunchDaemons", script);
        Assert.Contains("chmod 644", script);
        Assert.Contains("/usr/bin/mktemp '/Library/LaunchDaemons/", script);
        Assert.Contains("/bin/mv -f \"$temporary\" \"$plist\"", script);
        Assert.Contains("/usr/bin/plutil -lint \"$temporary\"", script);
        Assert.Contains("launchctl enable", script);
        Assert.Contains("launchctl bootstrap", script);
        Assert.DoesNotContain("/tmp/", script);
        Assert.DoesNotContain("rm -r", script);
    }

    [Fact]
    public void SettlingUsesTheLiveFlagRatherThanForcingOneDirection()
    {
        var script = MacWirelessKeepDefinition.EnableScript;
        var down = script.IndexOf("/sbin/ifconfig awdl0 down", StringComparison.Ordinal);
        var up = script.IndexOf("/sbin/ifconfig awdl0 up", StringComparison.Ordinal);
        Assert.True(down > 0 && up > 0);
        Assert.Contains("if [ -f \"$flag\" ]; then /sbin/ifconfig awdl0 down; else /sbin/ifconfig awdl0 up; fi", script);
    }

    [Fact]
    public void MutationsAcquireKernelTransactionLockBeforeTouchingThePolicy()
    {
        var script = MacWirelessKeepDefinition.EnableScript;
        var acquire = script.IndexOf("/usr/bin/lockf -s -t 5 9", StringComparison.Ordinal);
        var bootout = script.IndexOf("/bin/launchctl bootout \"$service\"", StringComparison.Ordinal);
        Assert.True(acquire >= 0 && acquire < bootout);
        Assert.Contains("exec 9<>\"$lock\"", script);
        Assert.Contains("= '0:0:600'", script);
        Assert.DoesNotContain("rm -f \"$lock\"", script);
        Assert.DoesNotContain("exec 9<>", MacWirelessKeepDefinition.ReadScript);
    }

    [Fact]
    public void ReadOnlyVerifiesOurJobWithBoundedCommands()
    {
        var script = MacWirelessKeepDefinition.ReadScript;
        Assert.Contains("launchctl print \"$service\"", script);
        Assert.Contains("/usr/bin/cmp -s \"$plist\" -", script);
        Assert.Contains("/usr/bin/printf 'NIAN_WIRELESS_KEEP_V3:%s:%s:%s:%s", script);
        Assert.DoesNotContain("/bin/rm", script);
        Assert.DoesNotContain("bootout", script);
        Assert.DoesNotContain("launchctl enable", script);
    }

    [Fact]
    public void AppleScriptLiteralEscapesOnlySyntaxAndPreservesTheFixedShellText()
    {
        Assert.Equal("\"a\\\"b\\\\c\\nd\\re\"", MacWirelessKeepDefinition.AppleScriptLiteral("a\"b\\c\nd\re"));
        Assert.Throws<ArgumentOutOfRangeException>(() => MacWirelessCommandRunner.CreateStartInfo((MacWirelessCommand)99));
    }
}
