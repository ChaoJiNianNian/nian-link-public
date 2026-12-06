using DesktopToolbox.Windows.DeskSwitch;

namespace MultiDevice.Windows.Tests;

public sealed class NativeMonitorWriteTests
{
    [Theory]
    [InlineData("monitor|0")]
    [InlineData("MONITOR|0")]
    public void DuplicateIdentityIsRejectedBeforeEitherMonitorIsWritten(string duplicate)
    {
        var snapshot = new FakeSnapshot(("monitor|0", 1), (duplicate, 2));
        var control = new NativeMonitorControl(() => snapshot);
        Assert.Throws<InvalidOperationException>(() => control.SetInput("monitor|0", 15));
        Assert.Empty(snapshot.Writes);
        Assert.Equal(2, snapshot.Released);
    }

    [Fact]
    public void UniqueMatchIsWrittenOnceWhileItsHandleIsLiveAndAllBatchesReleased()
    {
        var snapshot = new FakeSnapshot(("other|0", 1), ("monitor|0", 2), ("third|0", 3));
        var control = new NativeMonitorControl(() => snapshot);
        control.SetInput("monitor|0", 17);
        Assert.Equal([(new IntPtr(2), 17u)], snapshot.Writes);
        Assert.Equal(3, snapshot.Released);
    }

    [Fact]
    public void EnumerationFailureAfterMatchPreventsWriteAndReleasesAcquiredHandles()
    {
        var snapshot = new FakeSnapshot(("monitor|0", 1), ("other|0", 2)) { FailAfter = 2 };
        var control = new NativeMonitorControl(() => snapshot);
        Assert.Throws<InvalidOperationException>(() => control.SetInput("monitor|0", 17));
        Assert.Empty(snapshot.Writes);
        Assert.Equal(2, snapshot.Released);
    }

    [Fact]
    public void FailedWriteReleasesEveryAcquiredHandle()
    {
        var snapshot = new FakeSnapshot(("monitor|0", 1), ("other|0", 2)) { FailWrite = true };
        var control = new NativeMonitorControl(() => snapshot);
        Assert.Throws<InvalidOperationException>(() => control.SetInput("monitor|0", 17));
        Assert.Equal(2, snapshot.Released);
    }

    [Fact]
    public void MissingHandleDoesNotWrite()
    {
        var snapshot = new FakeSnapshot(("other|0", 1));
        var control = new NativeMonitorControl(() => snapshot);
        Assert.Throws<InvalidOperationException>(() => control.SetInput("monitor|0", 17));
        Assert.Empty(snapshot.Writes);
        Assert.Equal(1, snapshot.Released);
    }

    [Fact]
    public void SuccessfullyAcquiredZeroHandleIsPassedToNativeWriter()
    {
        var snapshot = new FakeSnapshot(("monitor|0", 0));
        new NativeMonitorControl(() => snapshot).SetInput("monitor|0", 17);
        Assert.Equal([(IntPtr.Zero, 17u)], snapshot.Writes);
        Assert.Equal(1, snapshot.Released);
    }

    [Fact]
    public void UnavailableBatchWithSameDeviceIdentityCannotProveAnotherIndexUnique()
    {
        var snapshot = new FakeSnapshot(("monitor|1", 1), ("MONITOR|0", -1));
        var control = new NativeMonitorControl(() => snapshot);
        Assert.Throws<InvalidOperationException>(() => control.SetInput("monitor|1", 17));
        Assert.Empty(snapshot.Writes);
        Assert.Equal(2, snapshot.Released);
    }

    private sealed class FakeSnapshot(params (string Id, int Handle)[] entries) : NativeMonitorControl.IMonitorWriteSnapshot
    {
        private int acquired;
        private bool disposed;
        internal int Released;
        internal int FailAfter = -1;
        internal bool FailWrite;
        internal List<(IntPtr Handle, uint Input)> Writes { get; } = [];
        public void Visit(Func<string, IntPtr?, bool> visit)
        {
            foreach (var (id, handle) in entries)
            {
                acquired++;
                if (acquired == FailAfter) throw new InvalidOperationException("synthetic enumeration failure");
                if (!visit(id, handle < 0 ? null : new IntPtr(handle))) return;
            }
        }
        public void Write(IntPtr handle, uint input)
        {
            Assert.False(disposed);
            if (FailWrite) throw new InvalidOperationException("synthetic write failure");
            Writes.Add((handle, input));
        }
        public void Dispose() { Assert.False(disposed); disposed = true; Released += acquired; }
    }
}
