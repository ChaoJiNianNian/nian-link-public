#if DISPLAY_LINK_CANDIDATE
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task LiveAnchorFollowsFocusBothWaysWithoutClaimingVisibleScreen()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        var keyboard = CurrentKeyboard(env.Runtime);
        LiveAnchor? anchor = null;
        var port = env.Runtime.ControlPort;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        Assert.Same(keyboard, CurrentKeyboard(env.Runtime)); Assert.Equal(port, env.Runtime.ControlPort);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(env.Runtime);
        keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(env.Runtime);
        Assert.Equal(new[] { "one", "host" }, anchor!.Targets);
        Assert.All(anchor.Outcomes, value => Assert.Equal("acceptedUnverified", value));
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }

    [Fact]
    public async Task LiveAnchorSlowFirstCommandDoesNotDispatchReturnUntilTerminal()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseAfterAdmission = true }, default);
        try
        {
            var keyboard = CurrentKeyboard(env.Runtime);
            keyboard.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(env.Runtime);
            keyboard.ExternalFocus("host"); await anchor.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { "one" }, anchor.Targets);
            anchor.Resume.TrySetResult();
            await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(env.Runtime);
            Assert.Equal(new[] { "one", "host" }, anchor.Targets);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }

    [Fact]
    public async Task LiveAnchorPendingOperationUsesOnlyNewestFocusAfterCompletion()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseAfterAdmission = true }, default);
        try
        {
            var keyboard = CurrentKeyboard(env.Runtime);
            keyboard.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(env.Runtime);
            keyboard.ExternalFocus("host"); await anchor.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            keyboard.ExternalFocus("one");
            anchor.Resume.TrySetResult(); await WaitForFocusHandlerAsync(env.Runtime);
            Assert.Equal(new[] { "one", "one" }, anchor.Targets);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("disconnect")]
    [InlineData("revision")]
    public async Task LiveAnchorRechecksStateAfterWaiting(string change)
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseAfterAdmission = true }, default);
        try
        {
            var keyboard = CurrentKeyboard(env.Runtime);
            keyboard.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(env.Runtime);
            keyboard.ExternalFocus("host"); await anchor.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (change == "preview") keyboard.TestDisplaySuppressed = true;
            else if (change == "disconnect") keyboard.TestDisconnected = true;
            else keyboard.AdvanceRevisionWithoutEvent();
            anchor.Resume.TrySetResult(); await WaitForFocusHandlerAsync(env.Runtime);
            Assert.Equal(new[] { "one" }, anchor.Targets);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }

    [Fact]
    public async Task LiveAnchorUnknownDispatchedResultRemainsBlocked()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { FailAfterAdmission = true }, default);
        try
        {
            var keyboard = CurrentKeyboard(env.Runtime);
            keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(env.Runtime);
            keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(env.Runtime);
            Assert.Equal(new[] { "one" }, anchor!.Targets);
            Assert.Contains("显示器", env.Runtime.LastError);
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.StopAsync(default));
        }
        finally
        {
            await ResetUnknownForTestAsync(env.Runtime, anchor!);
        }
    }

    [Fact]
    public async Task LiveAnchorLateUnknownBlocksStopWithoutAnotherFocusEvent()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseAfterAdmission = true, FailAfterAdmission = true }, default);
        try
        {
            CurrentKeyboard(env.Runtime).ExternalFocus("one");
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(env.Runtime);
            anchor.Resume.TrySetResult(); await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.StopAsync(default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.StartAsync(env.Vault.GetTrustedDevices(), default));
        }
        finally
        {
            anchor!.Resume.TrySetResult();
            await ResetUnknownForTestAsync(env.Runtime, anchor);
        }
    }

    [Fact]
    public async Task LiveAnchorPrematureAcceptedStillReportsPendingAndLateUnknownBlocks()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping)
            { PauseAfterAdmission = true, FailAfterAdmission = true, ReturnEarlyAccepted = true }, default);
        try
        {
            var switching = env.Runtime.SwitchKeyboardAsync("one", default);
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var result = await switching.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("failed", result.VideoStatus);
            Assert.Contains("尚未结束", result.Error);
            anchor.Resume.TrySetResult(); await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.StopAsync(default));
        }
        finally { anchor!.Resume.TrySetResult(); await ResetUnknownForTestAsync(env.Runtime, anchor); }
    }

    [Fact]
    public async Task LiveAnchorFactoryMustUseConfirmedMapping()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        CandidateAnchorMapping? supplied = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) =>
        {
            supplied = mapping;
            return new LiveAnchor(admission, mapping with { PeerInput = 16 });
        }, default));
        Assert.Equal(new CandidateAnchorMapping("shared", "host", "one", "host-monitor", 17, 15), supplied);
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }

    [Fact]
    public async Task LiveAnchorChangedScreenConfigurationPreventsDispatch()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        var old = env.Settings.GetScreenConfiguration()!;
        var changed = old.Screens[0] with { Attachments = [new("host", "host-monitor", 18), new("one", "peer-monitor", 15)] };
        await env.Settings.SetScreenConfigurationAsync(old with { Screens = [changed] });
        CurrentKeyboard(env.Runtime).ExternalFocus("one");
        await WaitForFocusHandlerAsync(env.Runtime);
        Assert.Empty(anchor!.Targets);
    }

    [Fact]
    public async Task LiveAnchorRevokedGrantPreventsNewDispatch()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        Assert.True(await env.Vault.RevokeAsync("one"));
        CurrentKeyboard(env.Runtime).ExternalFocus("one");
        await WaitForFocusHandlerAsync(env.Runtime);
        Assert.Empty(anchor!.Targets);
    }

    [Fact]
    public async Task LiveAnchorStopFencesUnsentWorkAndRetainsItsOwnerUntilTerminal()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await AnchorReviewAsync(env);
        LiveAnchor? anchor = null;
        await review.InstallAnchorOnCurrentRuntimeAsync((_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseBeforeAdmission = true }, default);
        try
        {
            CurrentKeyboard(env.Runtime).ExternalFocus("one");
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(env.Runtime);
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.StopAsync(default));
            anchor.Resume.TrySetResult();
            await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(anchor.Targets);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; await env.Runtime.StopAsync(default); }
    }

    // Test-only teardown. Never clear unknown state until every synthetic task
    // and its bookkeeping continuation have actually completed.
    private static async Task ResetUnknownForTestAsync(MultiPeerRuntime runtime, LiveAnchor anchor)
    {
        if (anchor.Work is { } work) await work.WaitAsync(TimeSpan.FromSeconds(3));
        var manager = typeof(MultiPeerRuntime).GetField("previewManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime);
        var display = manager is null ? null : typeof(MultiPeerPreviewManager).GetField("display", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager);
        var receipt = display?.GetType().GetField("pendingReceipt", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(display) as Task;
        if (receipt is not null) await receipt.WaitAsync(TimeSpan.FromSeconds(3));
        anchor.ResolveForTest();
        display?.GetType().GetField("blocked", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(display, false);
    }

    private static StatefulKeyboard CurrentKeyboard(MultiPeerRuntime runtime) =>
        (StatefulKeyboard)typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime)!;

    private static async Task<MultiPeerRuntime.CandidateExecutionReview> AnchorReviewAsync(TransitionFixture env)
    {
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");
        return review;
    }

    private sealed class LiveAnchor(ICandidateAnchorAdmission admission, CandidateAnchorMapping mapping) : IConfiguredCandidateAnchor, ICandidateAnchorManualRecovery
    {
        private readonly object sync = new();
        internal readonly List<string> Targets = [];
        internal readonly List<string> Outcomes = [];
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseBeforeAdmission, PauseAfterAdmission, FailAfterAdmission, ReturnEarlyAccepted, RejectNextBeforeAdmission;
        internal void ResolveForTest() { Assert.True(Work is null or { IsCompleted: true }); FailAfterAdmission = false; Work = null; }
        internal Task? Work;
        private bool closing;
        public ICandidateAnchorAdmission Admission => admission;
        public CandidateAnchorMapping Mapping => mapping;
        public async Task<DisplaySwitchOutcome?> WaitForTerminalAsync(CancellationToken ct)
        {
            Task<DisplaySwitchOutcome>? work; lock (sync) work = Work as Task<DisplaySwitchOutcome>;
            if (work is { IsCompleted: false }) Waiting.TrySetResult();
            return work is null ? null : await work.WaitAsync(ct);
        }
        public bool HasUnresolvedOperation { get { lock (sync) return Work is { IsCompleted: false }; } }
        public void BeginClose() { lock (sync) closing = true; }
        public bool TryReleaseUnknownAfterUserCheck() { lock (sync) return closing && Work is null or { IsCompleted: true }; }
        public async Task<DisplaySwitchOutcome> ApplyAsync(string computer, CancellationToken ct)
        {
            Task<DisplaySwitchOutcome> work;
            lock (sync) { work = RunAsync(computer); Work = work; }
            try { return await work.WaitAsync(TimeSpan.FromMilliseconds(50), ct); }
            catch (TimeoutException) { return ReturnEarlyAccepted ? new("acceptedUnverified") : new("failed", "Synthetic work remains pending."); }
        }
        private async Task<DisplaySwitchOutcome> RunAsync(string computer)
        {
            await Task.Yield();
            if (RejectNextBeforeAdmission) { RejectNextBeforeAdmission = false; return new("notAttempted", "Synthetic refusal before dispatch."); }
            if (PauseBeforeAdmission) { Entered.TrySetResult(); await Resume.Task; }
            if (!admission.TryAdmit(computer, () => Targets.Add(computer))) return new("notAttempted");
            if (PauseAfterAdmission) { Entered.TrySetResult(); await Resume.Task; }
            if (FailAfterAdmission) return new("failed", "Synthetic outcome unknown.");
            Outcomes.Add("acceptedUnverified");
            return new("acceptedUnverified");
        }
    }
}
#endif
