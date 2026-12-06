using DesktopToolbox.Mac.Services.Display;

namespace DesktopToolbox.Mac.Tests;

public sealed class MacDdcProtocolTests
{
    [Fact]
    public void RejectsObservedChecksumValidButSemanticallyInvalidFrame()
    {
        var frame = Convert.FromHexString("6E8802006038293C7665EA");
        Assert.False(MacDdcProtocol.TryParseInput(frame, out var current, out var maximum));
        Assert.Equal((ushort)0, current);
        Assert.Equal((ushort)0, maximum);
    }

    [Theory]
    [InlineData(0x38, 15)]
    [InlineData(0x02, 15)]
    [InlineData(0x00, 0)]
    [InlineData(0x00, 256)]
    public void RejectsUnknownTypeAndInputOutsideOneByte(byte type, ushort input)
    {
        Assert.False(MacDdcProtocol.TryParseInput(Reply(type, input, 1), out var current, out var maximum));
        Assert.Equal((ushort)0, current);
        Assert.Equal((ushort)0, maximum);
    }

    [Theory]
    [InlineData(0x00, 15, 1)]
    [InlineData(0x01, 16, 255)]
    [InlineData(0x00, 255, 1)]
    public void AcceptsValidTypesAndByteSizedInputsWithoutAssumingMaximumIsAnInputLimit(byte type, ushort input, ushort max)
    {
        Assert.True(MacDdcProtocol.TryParseInput(Reply(type, input, max), out var current, out var maximum));
        Assert.Equal(input, current);
        Assert.Equal(max, maximum);
    }

    [Fact]
    public async Task InvalidObservedRepliesAreReportedAsUnreadableByDisplayControl()
    {
        var api = new FakeApi(Convert.FromHexString("6E8802006038293C7665EA"));
        using var display = new MacNativeDisplayControl(api);
        var result = await display.ReadInputAsync(new MacDisplayIdentity(1, 2));
        Assert.False(result.Ok);
        Assert.Null(result.CurrentInput);
        Assert.Equal("invalid_vcp_reply", result.Error);
        Assert.Equal(8, result.Attempts.Count);
    }

    [Fact]
    public async Task DisplayControlCanContinueToAValidReplyAfterInvalidOne()
    {
        var api = new FakeApi(Convert.FromHexString("6E8802006038293C7665EA"), Reply(0, 15, 1));
        using var display = new MacNativeDisplayControl(api);
        var result = await display.ReadInputAsync(new MacDisplayIdentity(1, 2));
        Assert.True(result.Ok);
        Assert.Equal((ushort)15, result.CurrentInput);
        Assert.Equal(2, result.Attempts.Count);
    }

    [Fact]
    public async Task DisplayThatRequiresTwelveByteReadsCanStillReportAValidInput()
    {
        var api = new LengthSensitiveApi(Reply(0, 16, 1));
        using var display = new MacNativeDisplayControl(api);
        var result = await display.ReadInputAsync(new MacDisplayIdentity(1, 2));
        Assert.True(result.Ok);
        Assert.Equal((ushort)16, result.CurrentInput);
        Assert.Contains(12, api.ReadLengths);
    }

    [Fact]
    public async Task TwelveByteFallbackDoesNotAcceptAnInvalidReply()
    {
        var api = new LengthSensitiveApi(Convert.FromHexString("6E8802006038293C7665EA"));
        using var display = new MacNativeDisplayControl(api);
        var result = await display.ReadInputAsync(new MacDisplayIdentity(1, 2));
        Assert.False(result.Ok);
        Assert.Null(result.CurrentInput);
        Assert.Contains(12, api.ReadLengths);
    }

    [Fact]
    public async Task TwelveByteFallbackRejectsCorruptedChecksum()
    {
        var reply = Reply(0, 16, 1);
        reply[^1] ^= 1;
        var api = new LengthSensitiveApi(reply);
        using var display = new MacNativeDisplayControl(api);
        var result = await display.ReadInputAsync(new MacDisplayIdentity(1, 2));
        Assert.False(result.Ok);
        Assert.Null(result.CurrentInput);
    }

    [Fact]
    public async Task TwelveByteFallbackRejectsTruncatedBufferEvenWithValidFrame()
    {
        var api = new LengthSensitiveApi(Reply(0, 16, 1), truncate: true);
        using var display = new MacNativeDisplayControl(api);
        var result = await display.ReadInputAsync(new MacDisplayIdentity(1, 2));
        Assert.False(result.Ok);
        Assert.Null(result.CurrentInput);
    }

    [Fact]
    public async Task ReportsMalformedReplyWhenLaterAttemptsEncounterNativeErrors()
    {
        var api = new MixedFailureApi();
        using var display = new MacNativeDisplayControl(api);
        var result = await display.ReadInputAsync(new MacDisplayIdentity(1, 2));
        Assert.False(result.Ok);
        Assert.Equal("invalid_vcp_reply", result.Error);
        Assert.Contains(result.Attempts, attempt => attempt.ReadError != 0);
    }

    private sealed class LengthSensitiveApi(byte[] reply, bool truncate = false) : IMacNativeDisplayApi, IMacDdcChannel
    {
        public List<int> ReadLengths { get; } = [];
        public IReadOnlyList<MacDisplayDescriptor> List() => [new(new(1, 2), 1, 1, "test", null, 0x37)];
        public IMacDdcChannel Open(MacDisplayDescriptor descriptor) => this;
        public int Write(byte[] packet) => 0;
        public (int Error, byte[] Bytes) Read(uint offset, int length)
        {
            ReadLengths.Add(length);
            return length == 12 ? (0, truncate ? reply : [.. reply, 0]) : (-1, new byte[length]);
        }
        public void Dispose() { }
    }

    private sealed class MixedFailureApi : IMacNativeDisplayApi, IMacDdcChannel
    {
        private int reads;
        public IReadOnlyList<MacDisplayDescriptor> List() => [new(new(1, 2), 1, 1, "test", null, 0x37)];
        public IMacDdcChannel Open(MacDisplayDescriptor descriptor) => this;
        public int Write(byte[] packet) => 0;
        public (int Error, byte[] Bytes) Read(uint offset, int length) => ++reads == 1
            ? (0, Convert.FromHexString("6E8802006038293C7665EA"))
            : (-1, new byte[length]);
        public void Dispose() { }
    }

    private sealed class FakeApi(params byte[][] replies) : IMacNativeDisplayApi, IMacDdcChannel
    {
        private int next;
        public IReadOnlyList<MacDisplayDescriptor> List() => [new(new(1, 2), 1, 1, "test", null, 0x37)];
        public IMacDdcChannel Open(MacDisplayDescriptor descriptor) => this;
        public int Write(byte[] packet) => 0;
        public (int Error, byte[] Bytes) Read(uint offset, int length) => (0, replies[Math.Min(next++, replies.Length - 1)]);
        public void Dispose() { }
    }

    private static byte[] Reply(byte type, ushort current, ushort maximum)
    {
        byte[] value = [0x6e, 0x88, 0x02, 0x00, 0x60, type, (byte)(maximum >> 8), (byte)maximum,
            (byte)(current >> 8), (byte)current, 0];
        byte checksum = 0x50;
        for (var i = 0; i < value.Length - 1; i++) checksum ^= value[i];
        value[^1] = checksum;
        return value;
    }
}
