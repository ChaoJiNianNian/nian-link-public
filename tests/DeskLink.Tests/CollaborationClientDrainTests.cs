using System.Net;
using System.Net.Sockets;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Collaboration.LivePreview;

namespace DeskLink.Tests;

public sealed class CollaborationClientDrainTests
{
    private static CollaborationClient CreateClient(int port) => new(new DeskLinkPairingBundle
    {
        Host = "127.0.0.1", CertificateSha256 = new string('A', 64),
        Token = Convert.ToBase64String(new byte[32]), WindowsName = "Host", MacName = "Peer"
    }, true, port);

    [Fact]
    public async Task DisposeCancelsAndDrainsAllOutstandingTlsHandshakes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var client = CreateClient(port);
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sockets = new List<Socket>();
        var requests = new List<Task>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                requests.Add(client.GetStatusAsync(testTimeout.Token));
                var socket = await listener.AcceptSocketAsync(testTimeout.Token);
                sockets.Add(socket);
                var hello = new byte[16];
                Assert.True(await socket.ReceiveAsync(hello, SocketFlags.None, testTimeout.Token) > 0);
            }
            var stopA = client.DisposeAsync().AsTask();
            var stopB = client.DisposeAsync().AsTask();
            await Task.WhenAll(stopA, stopB).WaitAsync(TimeSpan.FromSeconds(3));
            foreach (var request in requests)
            {
                Assert.Same(request, await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(2))));
                await Assert.ThrowsAnyAsync<Exception>(() => request.WaitAsync(TimeSpan.FromSeconds(3)));
            }
            foreach (var socket in sockets)
            {
                var buffer = new byte[1024];
                while (await socket.ReceiveAsync(buffer, SocketFlags.None, testTimeout.Token) != 0) { }
            }
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetStatusAsync());
            await client.DisposeAsync();
        }
        finally
        {
            testTimeout.Cancel();
            foreach (var socket in sockets) socket.Dispose();
            foreach (var request in requests) { try { await request; } catch { } }
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeStopsLivePreviewDuringHandshake()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = CreateClient(((IPEndPoint)listener.LocalEndpoint).Port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var preview = client.LivePreview.ReceiveAsync(Guid.NewGuid(), new LivePreviewCaptureOptions(), (_, _) => { }, timeout.Token);
        using var socket = await listener.AcceptSocketAsync(timeout.Token);
        var hello = new byte[16];
        Assert.True(await socket.ReceiveAsync(hello, SocketFlags.None, timeout.Token) > 0);
        try
        {
            await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(preview, await Task.WhenAny(preview, Task.Delay(TimeSpan.FromSeconds(2))));
            await Assert.ThrowsAnyAsync<Exception>(() => preview);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.LivePreview.ReceiveAsync(Guid.NewGuid(), new(), (_, _) => { }));
        }
        finally { timeout.Cancel(); try { await preview; } catch { } await client.DisposeAsync(); }
    }

    [Fact]
    public async Task DisposeDrainsAnEstablishedLivePreviewStream()
    {
        using var folder = new TestFolder();
        await using var control = new PairedControlServer(new() { ProfileDirectory = folder.Path, Port = 0, AllowedTargets = ["Host", "Peer"] },
            _ => Task.FromResult(new DeskLinkState()), (_, _) => Task.FromResult(new DeskLinkSwitchResult()));
        await control.StartAsync();
        await using var server = new CollaborationServer(new() { ProfileDirectory = folder.Path, Port = 0 });
        server.LivePreview.SetLocalCaptureProvider(new IdleCapture());
        await server.StartAsync();
        var client = new CollaborationClient(control.CreatePairingBundle("127.0.0.1", "Host", "Peer"), true, server.Port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preview = client.LivePreview.ReceiveAsync(Guid.NewGuid(), new(), (_, _) => frame.TrySetResult(), timeout.Token);
        try
        {
            var first = await Task.WhenAny(frame.Task, preview).WaitAsync(timeout.Token);
            if (first == preview) await preview;
            Assert.Same(frame.Task, first);
            await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(preview, await Task.WhenAny(preview, Task.Delay(TimeSpan.FromSeconds(2))));
            try { await preview; } catch (OperationCanceledException) { } catch (IOException) { }
        }
        finally { timeout.Cancel(); try { await preview; } catch { } await client.DisposeAsync(); }
    }

    private sealed class IdleCapture : ILivePreviewCaptureProvider
    {
        public bool IsSupported => true;
        public async IAsyncEnumerable<LivePreviewCapturePacket> CaptureAsync(LivePreviewCaptureOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new() { Kind = LivePreviewCaptureKind.HealthyIdle, Sequence = 1 };
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    [Fact]
    public async Task DisposeTimeoutKeepsPendingDrainForAnotherWaiter()
    {
        var client = CreateClient(24802);
        var operation = client.BeginOperation(CancellationToken.None);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => client.DisposeAsync().AsTask());
            var retry = client.DisposeAsync().AsTask();
            Assert.False(retry.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetStatusAsync());
            operation.Dispose();
            await retry.WaitAsync(TimeSpan.FromSeconds(3));
            await client.DisposeAsync();
        }
        finally { operation.Dispose(); await client.DisposeAsync(); }
    }

    [Fact]
    public async Task DisposeWaitsForTransferBetweenNetworkRequests()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "transfer.txt");
        await File.WriteAllTextAsync(path, "synthetic transfer");
        var client = CreateClient(24802);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfer = Task.Run(() => client.SendFilesAsync([path], new BlockingProgress(entered, release)));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<TimeoutException>(() => client.DisposeAsync().AsTask());
            var retry = client.DisposeAsync().AsTask();
            Assert.False(retry.IsCompleted);
            release.Set();
            await Assert.ThrowsAnyAsync<Exception>(() => transfer.WaitAsync(TimeSpan.FromSeconds(3)));
            await retry.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { release.Set(); try { await transfer; } catch { } await client.DisposeAsync(); }
    }

    private sealed class BlockingProgress(TaskCompletionSource entered, ManualResetEventSlim release) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress progress)
        {
            if (progress.State != "preparing") return;
            entered.TrySetResult();
            release.Wait();
        }
    }
}
