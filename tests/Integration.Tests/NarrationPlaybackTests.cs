using InteractiveAssistance.Browser;
using Microsoft.Extensions.Time.Testing;
using SemaTrail.Contracts.Runtime;

namespace Integration.Tests;

public sealed class NarrationPlaybackTests
{
    private sealed class Device : INarrationDevice, INarrationPreferences
    {
        public readonly TaskCompletionSource<bool> Visible = new();
        public readonly TaskCompletionSource<bool> Download = new();
        public readonly TaskCompletionSource<bool> Move = new();
        public readonly TaskCompletionSource<NarrationSettings?> Saved = new();
        public readonly TaskCompletionSource Started = new();
        public int Loads, Plays, Resumes;
        public bool Speaking;
        public bool StopFails;
        public bool Held;
        public Task<NarrationSettings?> ReadAsync() => Saved.Task;
        public Task WriteAsync(NarrationSettings value) => Task.CompletedTask;
        public void Unlock() { }
        public void Configure(int volume, int speed) { }
        public Task<bool> PresentedAsync(int entry, string text) => Visible.Task;
        public Task<bool> LoadAsync(AgentCommand order, string text, bool repeat) { Loads++; return Download.Task; }
        public Task<bool> PlayAsync(bool manual)
        {
            Plays++;
            Speaking = true;
            Started.TrySetResult();
            return Task.FromResult(true);
        }
        public Task<bool> ConfirmMovementAsync(AgentCommand order) { Held = true; return Move.Task; }
        public void ResumeMovement() { Held = false; Resumes++; }
        public void Stop()
        {
            if (StopFails) throw new IOException();
            Speaking = false;
        }
    }

    private readonly Device device = new();
    private readonly FakeTimeProvider clock = new();
    private static AgentCommand Order => new() { SessionId = "s", CommandId = "c1", Sequence = 1, Action = CommandNames.Explain };
    private NarrationPlayback Player()
    {
        var voice = new NarrationPlayback(device, () => 1, clock, device);
        voice.Panel(true);
        return voice;
    }

    [Fact]
    public void Dictation_requires_confirmed_silence_and_preserves_an_independent_capture()
    {
        var voice = Player();
        voice.Set(new(true));
        device.StopFails = true;
        Assert.Null(voice.TryBeforeCapture());
        device.StopFails = false;
        using var application = voice.BeforeCapture();
        using var assistant = voice.TryBeforeCapture();
        Assert.NotNull(assistant);
        voice.Explain(Order, "Uno");
        assistant.Dispose();
        Assert.False(voice.CanRepeat);
        application.Dispose();
        Assert.True(voice.CanRepeat);
        Assert.Equal(0, device.Loads);
        Assert.Equal(0, device.Plays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Presentation_and_download_can_finish_in_either_order(bool renderFirst)
    {
        var voice = Player();
        voice.Set(new(true));
        voice.Explain(Order, "Uno");
        (renderFirst ? device.Visible : device.Download).SetResult(true);
        Assert.Equal(0, device.Plays);
        (renderFirst ? device.Download : device.Visible).SetResult(true);
        await device.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, device.Plays);
        voice.Panel(false);
        Assert.False(device.Speaking);
        voice.Panel(true);
        Assert.Equal(1, device.Plays);
        voice.Repeat();
        Assert.Equal(2, device.Plays);
        voice.Close();
        Assert.False(voice.Settings.Enabled);
        Assert.False(device.Speaking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pending_failed_or_stale_preference_reads_never_enable_audio(bool failed)
    {
        var voice = Player();
        var loading = voice.RestoreAsync();
        voice.Explain(Order, "Uno");
        Assert.Equal(0, device.Loads);
        if (failed) device.Saved.SetException(new IOException("unavailable"));
        else { voice.Set(new(false)); device.Saved.SetResult(new(true)); }
        await loading;
        voice.Explain(Order, "Dos");
        voice.Repeat();
        Assert.Equal(0, device.Loads);
        Assert.False(voice.Settings.Enabled);
    }

    [Fact]
    public async Task Muting_before_reopening_wins_over_the_previous_session_preference()
    {
        var voice = Player();
        device.Saved.SetResult(new(true));
        await voice.RestoreAsync();
        Assert.True(voice.Settings.Enabled);
        voice.Close();
        voice.Set(new(false));
        await voice.RestoreAsync();
        voice.Explain(Order, "Dos");
        Assert.False(voice.Settings.Enabled);
        Assert.Equal(0, device.Loads);
    }

    [Fact]
    public void Capture_blocks_both_automatic_and_manual_voice_and_only_releases_its_own_reservation()
    {
        var voice = Player();
        device.Visible.SetResult(true);
        device.Download.SetResult(true);
        voice.Set(new(true));
        voice.Explain(Order, "Uno");
        Assert.True(device.Speaking);
        using var a = voice.BeforeCapture();
        Assert.False(device.Speaking);
        using var b = voice.BeforeCapture();
        a.Dispose();
        voice.Explain(Order, "Dos");
        a.Dispose();
        voice.Repeat();
        Assert.Equal(1, device.Loads);
        b.Dispose();
        Assert.Equal(1, device.Plays);
        voice.Repeat();
        Assert.Equal(2, device.Plays);
        voice.Set(new(false));
        voice.Repeat();
        Assert.Equal(2, device.Plays);
        Assert.False(device.Speaking);
    }

    [Theory]
    [InlineData(250, true)]
    [InlineData(301, false)]
    public async Task Drag_only_resumes_the_original_clip_after_timely_confirmation(int delay, bool accepted)
    {
        var voice = Player();
        device.Visible.SetResult(true);
        device.Download.SetResult(true);
        voice.Set(new(true));
        voice.Explain(Order, "Arrastra");
        voice.Move(Order with { CommandId = "c2", Sequence = 2, Action = CommandNames.MoveCursor });
        Assert.True(device.Held);
        var stopped = new TaskCompletionSource();
        voice.Changed += () => stopped.TrySetResult();
        clock.Advance(TimeSpan.FromMilliseconds(delay));
        device.Move.SetResult(true);
        if (!accepted) await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(accepted ? 1 : 0, device.Resumes);
        Assert.Equal(accepted, device.Speaking);
        Assert.Equal(1, device.Plays);
    }

    [Fact]
    public async Task Download_after_the_useful_window_is_discarded()
    {
        var voice = Player();
        voice.Set(new(true));
        device.Visible.SetResult(true);
        voice.Explain(Order, "Paso");
        var fallback = new TaskCompletionSource();
        voice.Changed += () => fallback.TrySetResult();
        clock.Advance(TimeSpan.FromMilliseconds(1201));
        await fallback.Task.WaitAsync(TimeSpan.FromSeconds(2));
        device.Download.SetResult(true);
        Assert.Equal("Paso", voice.Announcement);
        Assert.Equal(0, device.Plays);
    }
}
