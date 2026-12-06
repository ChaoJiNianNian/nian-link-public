#if DISPLAY_LINK_CANDIDATE
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task RuntimeStopMustFenceAnchorBeforeItsUndeliveredWrite()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var grant = Convert.ToHexString(SHA256.HashData(token)); CryptographicOperations.ZeroMemory(token);
        StatefulKeyboard? keyboard = null;
        SyntheticOwnedAnchor? anchor = null;
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => keyboard = new StatefulKeyboard(), (_, admission) => anchor = new SyntheticOwnedAnchor(admission, 
                ct => vault.AreGrantKeysCurrentAsync([("one", grant)], ct), pauseBeforeWrite: true));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        try
        {
            keyboard!.ExternalFocus("one");
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await anchor.ApplyReturned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            anchor.Resume.TrySetResult();
            await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, anchor.Writes);
        }
        finally
        {
            anchor!.Resume.TrySetResult();
            if (anchor.Operation is { } task) await task.WaitAsync(TimeSpan.FromSeconds(3));
            await runtime.StopAsync(default);
        }
    }

    [Fact]
    public async Task RealVaultRevocationBeforeAnchorWriteRejectsThePendingCommand()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var grant = Convert.ToHexString(SHA256.HashData(token)); CryptographicOperations.ZeroMemory(token);
        StatefulKeyboard? keyboard = null;
        SyntheticOwnedAnchor? anchor = null;
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => keyboard = new StatefulKeyboard(), (_, admission) => anchor = new SyntheticOwnedAnchor(admission, 
                ct => vault.AreGrantKeysCurrentAsync([("one", grant)], ct), pauseBeforeWrite: true));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        try
        {
            keyboard!.ExternalFocus("one");
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(await vault.RevokeAsync("one"));
            anchor.Resume.TrySetResult();
            Assert.Equal("failed", (await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3))).Status);
            Assert.Equal(0, anchor.Writes);
        }
        finally
        {
            anchor!.Resume.TrySetResult();
            if (anchor.Operation is { } task) await task.WaitAsync(TimeSpan.FromSeconds(3));
            await runtime.StopAsync(default);
        }
    }

    [Fact]
    public async Task RuntimeKeepsDispatchedAnchorUnresolvedAndCannotRestartUntilTerminal()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('2', 64));
        StatefulKeyboard? keyboard = null;
        SyntheticOwnedAnchor? anchor = null;
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => keyboard = new StatefulKeyboard(), (_, admission) => anchor = new SyntheticOwnedAnchor(admission, _ => Task.FromResult(true), pauseAfterWrite: true));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        try
        {
            keyboard!.ExternalFocus("one");
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await anchor.ApplyReturned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, anchor.Writes);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
            Assert.False(anchor.Operation.IsCompleted);
            Assert.Equal(1, anchor.Writes);
            anchor.Resume.TrySetResult();
            await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, anchor.Writes);
        }
        finally
        {
            anchor!.Resume.TrySetResult();
            if (anchor.Operation is { } task) await task.WaitAsync(TimeSpan.FromSeconds(3));
            await runtime.StopAsync(default);
        }
    }

    [Fact]
    public async Task OldKeyboardCallbackCannotDispatchOnRestartedRuntime()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('2', 64));
        var keyboards = new List<StatefulKeyboard>(); var anchors = new List<SyntheticOwnedAnchor>();
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => { var keyboard = new StatefulKeyboard(); keyboards.Add(keyboard); return keyboard; },
            (_, admission) => { var anchor = new SyntheticOwnedAnchor(admission, _ => Task.FromResult(true)); anchors.Add(anchor); return anchor; });
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var eventField = typeof(StatefulKeyboard).GetField("FocusChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var oldCallback = Assert.IsType<EventHandler<FocusChangedEvent>>(eventField.GetValue(keyboards[0]));
        await runtime.StopAsync(default);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        try
        {
            var oldWrites = 0;
            Assert.NotSame(anchors[0].Admission, anchors[1].Admission);
            Assert.NotNull(typeof(ICandidateAnchorAdmission).GetMethod("TryAdmit", [typeof(Action)]));
            Assert.NotNull(typeof(ICandidateAnchorAdmission).GetMethod("TryAdmit", [typeof(string), typeof(Action)]));
            Assert.False(anchors[0].Admission.TryAdmit(() => oldWrites++));
            Assert.Equal(0, oldWrites);
            oldCallback(keyboards[0], new("one", 2));
            Assert.Equal(0, anchors[1].Writes);
            keyboards[1].ExternalFocus("one");
            await anchors[1].Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await anchors[1].Operation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, anchors[1].Writes);
        }
        finally { await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task ConcurrentStopsKeepUndeliveredAnchorFencedUntilItEnds()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('2', 64));
        StatefulKeyboard? keyboard = null;
        SyntheticOwnedAnchor? anchor = null;
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => keyboard = new StatefulKeyboard(), (_, admission) => anchor = new SyntheticOwnedAnchor(admission, _ => Task.FromResult(true), pauseBeforeWrite: true));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        try
        {
            keyboard!.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await anchor.ApplyReturned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var first = Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            var second = Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(anchor.CloseCalls >= 2);
            anchor.Resume.TrySetResult(); await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, anchor.Writes);
        }
        finally { anchor!.Resume.TrySetResult(); await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3)); await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task FailedCloseDoesNotReleaseTheOwnerAndCanBeRetriedBeforeDispatch()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('2', 64));
        StatefulKeyboard? keyboard = null;
        SyntheticOwnedAnchor? anchor = null;
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => keyboard = new StatefulKeyboard(), (_, admission) => anchor = new SyntheticOwnedAnchor(admission, _ => Task.FromResult(true), pauseBeforeWrite: true) { ThrowFirstClose = true });
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        try
        {
            keyboard!.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await anchor.ApplyReturned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            Assert.Equal(1, anchor.CloseCalls);
            Assert.False(anchor.Operation.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            Assert.Equal(2, anchor.CloseCalls);
            anchor.Resume.TrySetResult(); await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, anchor.Writes);
        }
        finally { anchor!.Resume.TrySetResult(); await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3)); await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task ThrowingCloseCannotLetAnUndeliveredAnchorWriteBeforeRetry()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('2', 64));
        StatefulKeyboard? keyboard = null;
        SyntheticOwnedAnchor? anchor = null;
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => keyboard = new StatefulKeyboard(), (_, admission) => anchor = new SyntheticOwnedAnchor(admission, _ => Task.FromResult(true), pauseBeforeWrite: true) { ThrowFirstClose = true });
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        try
        {
            keyboard!.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await anchor.ApplyReturned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            anchor.Resume.TrySetResult(); await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, anchor.Writes);
        }
        finally { anchor!.Resume.TrySetResult(); await anchor.Operation.WaitAsync(TimeSpan.FromSeconds(3)); await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task NullAnchorCannotBePublishedByTheLoopbackFactory()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('2', 64));
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), (_, _) => null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
        Assert.Empty(runtime.Devices);
    }

    [Fact]
    public async Task UnregisteredOrDifferentAdmissionCannotBePublishedOrDispatch()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('2', 64));
        var writes = 0;
        var wrongAdmission = new DeniedAdmission();
        await using var runtime = MultiPeerRuntime.CreateForLoopbackAnchorCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), (_, admission) =>
            {
                Assert.False(admission.TryAdmit(() => writes++));
                Assert.False(wrongAdmission.TryAdmit(() => writes++));
                return new SyntheticOwnedAnchor(wrongAdmission, _ => Task.FromResult(true));
            });
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
        Assert.Equal(0, writes);
        Assert.Empty(runtime.Devices);
    }

    private sealed class DeniedAdmission : ICandidateAnchorAdmission
    {
        public bool TryAdmit(Action admission) => false;
    }

    // Local fake only: no Windows display helper, native input or actual hardware.
    private sealed class SyntheticOwnedAnchor(ICandidateAnchorAdmission admission, Func<CancellationToken, Task<bool>> authorized, bool pauseBeforeWrite = false, bool pauseAfterWrite = false)
        : ICandidateAnchorLifetime
    {
        private readonly object gate = new();
        public ICandidateAnchorAdmission Admission => admission;
        private Task<DisplaySwitchOutcome>? operation;
        private int closing, writes, closeCalls;
        internal bool ThrowFirstClose;
        internal int CloseCalls => Volatile.Read(ref closeCalls);
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ApplyReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Writes => Volatile.Read(ref writes);
        internal Task<DisplaySwitchOutcome> Operation { get { lock (gate) return operation ?? throw new InvalidOperationException("No operation."); } }
        public bool HasUnresolvedOperation { get { lock (gate) return operation is { IsCompleted: false }; } }
        public void BeginClose()
        {
            lock (gate)
            {
                var call = Interlocked.Increment(ref closeCalls);
                if (ThrowFirstClose && call == 1) throw new InvalidOperationException("Synthetic close failure.");
                Interlocked.Exchange(ref closing, 1);
            }
        }
        public async Task<DisplaySwitchOutcome> ApplyAsync(string target, CancellationToken ct)
        {
            Task<DisplaySwitchOutcome> work;
            lock (gate)
            {
                if (Volatile.Read(ref closing) != 0 || operation is { IsCompleted: false }) return new("failed");
                work = ExecuteAsync(); operation = work;
            }
            try { return await work.WaitAsync(TimeSpan.FromMilliseconds(40), ct); }
            catch (TimeoutException) { return new("failed", "Synthetic driver is still pending."); }
            finally { ApplyReturned.TrySetResult(); }
        }
        private async Task<DisplaySwitchOutcome> ExecuteAsync()
        {
            await Task.Yield(); // Never enter the admission fence while holding the owner lock.
            if (pauseBeforeWrite) { Entered.TrySetResult(); await Resume.Task; }
            if (Volatile.Read(ref closing) != 0 || !await authorized(CancellationToken.None)) return new("failed");
            if (!admission.TryAdmit(() => Interlocked.Increment(ref writes))) return new("failed");
            Entered.TrySetResult();
            if (pauseAfterWrite) await Resume.Task;
            return new("acceptedUnverified");
        }
    }
}
#endif
