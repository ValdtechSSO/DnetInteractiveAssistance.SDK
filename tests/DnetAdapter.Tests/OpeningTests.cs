using Dnet.NetWasm.Assistance;
using InteractiveAssistance.Core;
using InteractiveAssistance.Dictation;
using InteractiveAssistance.Transport;
using SemaTrail.Contracts.Runtime;

namespace DnetAdapter.Tests;

public class OpeningTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static DnetAssistanceService Service(Func<CancellationToken, ValueTask<IMessageChannel>> connect) =>
        new(new DnetAssistanceOptions { AppId = "app", AppVersion = "v1", Locale = "en-US", Connect = connect });

    private static async Task<T> Read<T>(IAsyncEnumerator<ProtocolMessage> input) where T : ProtocolMessage
    {
        Assert.True(await input.MoveNextAsync().AsTask().WaitAsync(Timeout));
        return Assert.IsType<T>(input.Current);
    }

    private static ValueTask Ready(InProcessChannel host, SessionStart start) => host.SendAsync(new SessionReady
    {
        SessionId = start.SessionId, Mode = AssistanceMode.Guided, Commands = [CommandNames.Explain],
        StateOnQuestion = true, KnowledgeAvailable = true
    });

    [Theory]
    [InlineData("es-ES", "No elimines la cuenta")]
    [InlineData("en-US", "Do not delete the account")]
    public async Task Dictation_returns_only_a_draft_after_ready(string locale, string text)
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        var widget = new DnetAssistanceService(new DnetAssistanceOptions
        {
            AppId = "app", AppVersion = "1", Locale = locale, Connect = _ => new(client)
        });
        using var revoked = new CancellationTokenSource();
        var service = new SimulatedService(text, revoked.Token);
        var preparing = DictationAttempt.PrepareAsync(
            async ct => await widget.ConnectAsync(ct) && widget.Mode.Peek() == AssistanceMode.Guided,
            service, locale, default);
        var start = await Read<SessionStart>(input);
        Assert.False(preparing.IsCompleted);
        Assert.Equal(0, service.Authorizations);
        await Ready(server, start);
        await using var attempt = await preparing.WaitAsync(Timeout);
        Assert.NotNull(attempt);
        Assert.Equal(1, service.Authorizations);
        Assert.Null(widget.Voice);
        var result = await attempt.TranscribeAsync(new(DictationFormat.WebMOpus, new byte[] { 1 }));
        Assert.Equal(attempt.Id, result.Id);
        Assert.Equal(text, result.Draft);
        Assert.Equal(DictationError.None, result.Error);
        Assert.True(attempt.IsCurrent);
        revoked.Cancel();
        Assert.True(attempt.Invalidated.IsCancellationRequested);
        Assert.False(attempt.IsCurrent);
        Assert.Empty(widget.Entries.Peek());
        await widget.StopAsync();
        // El siguiente mensaje debe ser el cierre, sin userMessage ni observación entre ambos.
        Assert.Equal(start.SessionId, (await Read<SessionEnd>(input)).SessionId);
    }

    [Theory]
    [InlineData("es-ES", 1999, true)]
    [InlineData("en-US", 2000, true)]
    [InlineData("es-ES", 2000, false)]
    public async Task Confirmation_uses_the_existing_session_and_observes_only_the_final_question(string locale, int length, bool state)
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        int connections = 0, observations = 0;
        var widget = new DnetAssistanceService(new DnetAssistanceOptions
        {
            AppId = "app", AppVersion = "1", Locale = locale, Connect = _ => { connections++; return new(client); }
        });
        widget.Registry.Refreshing += () => observations++;
        var opening = widget.ConnectAsync();
        var preparing = widget.PrepareDictationAsync(default);
        var start = await Read<SessionStart>(input);
        await server.SendAsync(new SessionReady
        {
            SessionId = start.SessionId, Mode = AssistanceMode.Guided, Commands = [CommandNames.Explain],
            StateOnQuestion = state, KnowledgeAvailable = true
        });
        Assert.True(await opening.WaitAsync(Timeout));
        var session = Assert.IsType<DnetAssistanceService.DictationSession>(await preparing.WaitAsync(Timeout));
        Assert.Equal(locale, session.Locale);
        Assert.False(session.Paused);
        foreach (var invalid in new[] { " ", "a\ud800", new string('a', 1996) + "😀 not" })
            Assert.False(await widget.ConfirmDictationAsync(session, invalid));
        Assert.Empty(widget.Entries.Peek());
        Assert.Equal(0, observations);

        var text = new string('a', length - 5) + "😀 not";
        Assert.True(await widget.ConfirmDictationAsync(session, text));
        Assert.False(await widget.ConfirmDictationAsync(session, "repeat"));
        var message = await Read<UserMessage>(input);
        Assert.Equal(start.SessionId, message.SessionId);
        Assert.Equal(text, message.Text);
        Assert.Equal(text, Assert.Single(widget.Entries.Peek()).Text);
        Assert.Equal(state, message.State is not null);
        Assert.Equal(state ? 1 : 0, observations);
        Assert.Equal(1, connections);
        await widget.StopAsync();
        await Read<SessionEnd>(input);
    }

    [Fact]
    public async Task Cancelled_superseded_paused_and_disconnected_drafts_cannot_reopen_or_resume()
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        int connections = 0;
        var service = Service(_ => { connections++; return new(client); });
        using var lifetime = new CancellationTokenSource();
        var preparing = service.PrepareDictationAsync(lifetime.Token);
        await Ready(server, await Read<SessionStart>(input));
        var cancelled = await preparing.WaitAsync(Timeout);
        Assert.NotNull(cancelled);
        lifetime.Cancel();
        Assert.False(await service.ConfirmDictationAsync(cancelled, "cancelled"));
        var previous = await service.PrepareDictationAsync(default);
        Assert.NotNull(previous);
        Assert.True(await service.TryAskAsync("typed"));
        Assert.False(await service.ConfirmDictationAsync(previous, "draft"));
        Assert.Equal("typed", (await Read<UserMessage>(input)).Text);
        var active = await service.PrepareDictationAsync(default);
        Assert.NotNull(active);
        await service.PauseAsync();
        await Read<Pause>(input);
        Assert.False(await service.ConfirmDictationAsync(active, "resume without agreement"));
        var paused = await service.PrepareDictationAsync(default);
        Assert.NotNull(paused);
        Assert.True(paused.Paused);
        await service.StopAsync();
        await Read<SessionEnd>(input);
        Assert.False(await service.ConfirmDictationAsync(paused, "reopen"));
        Assert.Equal("typed", Assert.Single(service.Entries.Peek()).Text);
        Assert.Equal(1, connections);
    }

    private sealed class FailingChannel(IMessageChannel inner, bool failResume) : IMessageChannel
    {
        public readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts;
        public async ValueTask SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default)
        {
            if (message is UserMessage || (message is Resume && failResume))
            {
                Attempts++;
                await Blocked.Task.WaitAsync(Timeout);
                throw new IOException();
            }
            await inner.SendAsync(message, cancellationToken);
        }
        public IAsyncEnumerable<ProtocolMessage> ReadAllAsync(CancellationToken cancellationToken = default) =>
            inner.ReadAllAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Uncertain_confirmation_blocks_competitors_and_does_not_retry(bool paused)
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        var failing = new FailingChannel(client, paused);
        var service = Service(_ => new(failing));
        var opening = service.ConnectAsync();
        await Ready(server, await Read<SessionStart>(input));
        Assert.True(await opening.WaitAsync(Timeout));
        if (paused)
        {
            await service.PauseAsync();
            await Read<Pause>(input);
        }
        var session = await service.PrepareDictationAsync(default);
        Assert.NotNull(session);
        var pending = service.ConfirmDictationAsync(session, "confirmed");
        Assert.False(pending.IsCompleted);
        Assert.False(await service.ConfirmDictationAsync(session, "same"));
        Assert.False(await service.TryAskAsync("typed"));
        Assert.Null(await service.PrepareDictationAsync(default));
        failing.Blocked.SetResult();
        Assert.False(await pending.WaitAsync(Timeout));
        Assert.False(await service.ConfirmDictationAsync(session, "repeat"));
        Assert.Equal(1, failing.Attempts);
        Assert.Collection(service.Entries.Peek(), first => Assert.Equal("confirmed", first.Text),
            second => Assert.Contains("uncertain", second.Text));
        await service.StopAsync();
        await Read<SessionEnd>(input);
    }

    private sealed class SimulatedService(string text, CancellationToken revoked) : IDictationService
    {
        public int Authorizations { get; private set; }
        public Task<IDictationPermission?> AuthorizeAsync(DictationId id, string locale, CancellationToken ct)
        {
            Authorizations++;
            return Task.FromResult<IDictationPermission?>(new Permission(id, locale, text, revoked));
        }

        private sealed class Permission(DictationId id, string locale, string text, CancellationToken revoked)
            : IDictationPermission
        {
            public DictationId Id => id;
            public string Locale => locale;
            public System.Collections.Immutable.ImmutableArray<DictationFormat> Formats => [DictationFormat.WebMOpus];
            public DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(1);
            public CancellationToken Revoked => revoked;
            public Task<DictationResult> TranscribeAsync(DictationClip clip, CancellationToken ct) =>
                Task.FromResult(DictationResult.Final(id, text));
            public ValueTask DisposeAsync() => default;
        }
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("en-US")]
    public async Task Dictation_can_prepare_a_shared_guided_session_without_a_question_or_observation(string locale)
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        int connections = 0;
        var service = new DnetAssistanceService(new DnetAssistanceOptions
        {
            AppId = "app", AppVersion = "1", Locale = locale,
            Connect = _ => { connections++; return new(client); }
        });
        Assert.Null(service.Voice);
        Assert.Equal(0, connections);
        var programmatic = service.ConnectAsync();
        var dictation = service.ConnectAsync();
        var start = await Read<SessionStart>(input);
        Assert.Equal(locale, start.Locale);
        Assert.False(dictation.IsCompleted);
        await Ready(server, start);
        Assert.True(await dictation.WaitAsync(Timeout));
        Assert.True(await programmatic.WaitAsync(Timeout));
        Assert.Equal(AssistanceMode.Guided, service.Mode.Peek());
        await service.PauseAsync();
        Assert.Equal(start.SessionId, (await Read<Pause>(input)).SessionId);
        Assert.True(await service.ConnectAsync().WaitAsync(Timeout));
        Assert.Equal(SessionState.Paused, service.State.Peek());
        Assert.Equal(1, connections);
        Assert.Empty(service.Entries.Peek());
        await service.StopAsync();
        Assert.Equal(start.SessionId, (await Read<SessionEnd>(input)).SessionId);
    }

    [Fact]
    public async Task Cancelling_dictation_before_ready_keeps_the_first_typed_question_and_its_fresh_state()
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        using var entry = new CancellationTokenSource();
        int connections = 0;
        var service = Service(_ => { connections++; return new(client); });
        var dictation = service.ConnectAsync(entry.Token);
        var start = await Read<SessionStart>(input);
        var other = service.ConnectAsync();
        var typed = service.TryAskAsync("Create a process");
        Assert.Null(await service.PrepareDictationAsync(default));
        entry.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dictation.WaitAsync(Timeout));
        Assert.False(typed.IsCompleted);
        Assert.Equal("Create a process", Assert.Single(service.Entries.Peek()).Text);
        var sent = Read<UserMessage>(input);
        Assert.False(sent.IsCompleted);
        await Ready(server, start);
        Assert.True(await other.WaitAsync(Timeout));
        Assert.True(await typed.WaitAsync(Timeout));
        var question = await sent;
        Assert.Equal(start.SessionId, question.State?.SessionId);
        Assert.Equal("Create a process", question.Text);
        Assert.Equal(question.Text, Assert.Single(service.Entries.Peek()).Text);
        Assert.Equal(1, connections);
        await service.StopAsync();
        await Read<SessionEnd>(input);
    }

    [Theory]
    [InlineData(1999)]
    [InlineData(2000)]
    public async Task Questions_count_scalars_and_keep_the_final_negation(int length)
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        var service = Service(_ => new(client));
        var text = new string('a', length - 5) + "😀 not";
        var asking = service.TryAskAsync(text);
        await Ready(server, await Read<SessionStart>(input));
        Assert.True(await asking.WaitAsync(Timeout));
        Assert.Equal(text, (await Read<UserMessage>(input)).Text);
        Assert.Equal(text, Assert.Single(service.Entries.Peek()).Text);
        await service.StopAsync();
    }

    [Fact]
    public async Task Invalid_questions_never_open_a_channel_or_enter_history()
    {
        var service = Service(_ => throw new InvalidOperationException());
        foreach (var text in new[] { " ", "test\ud800", "\udc00", new string('a', 1996) + "😀 not" })
            Assert.False(await service.TryAskAsync(text));
        Assert.Empty(service.Entries.Peek());
    }

    [Fact]
    public async Task Two_language_changes_keep_only_the_last_opening_and_never_repeat_the_question()
    {
        var (old, first) = InProcessChannel.CreatePair();
        var (intermediate, second) = InProcessChannel.CreatePair();
        var (current, third) = InProcessChannel.CreatePair();
        await using var a = first.ReadAllAsync().GetAsyncEnumerator();
        await using var b = second.ReadAllAsync().GetAsyncEnumerator();
        await using var c = third.ReadAllAsync().GetAsyncEnumerator();
        var connections = new Queue<InProcessChannel>([old, intermediate, current]);
        var service = Service(_ => new(connections.Dequeue()));
        var ask = service.TryAskAsync("Old question");
        Assert.Equal("en-US", (await Read<SessionStart>(a)).Locale);
        var change = service.ChangeLocaleAsync("es-ES");
        Assert.Equal("es-ES", (await Read<SessionStart>(b)).Locale);
        var last = service.ChangeLocaleAsync("en-GB");
        var start = await Read<SessionStart>(c);
        Assert.Equal("en-GB", start.Locale);
        await Ready(third, start);
        await Task.WhenAll(change, last).WaitAsync(Timeout);
        Assert.False(await ask);
        Assert.Empty(service.Entries.Peek());
        await service.StopAsync();
        await Read<SessionEnd>(c);
        await first.DisposeAsync();
        await second.DisposeAsync();
        await third.DisposeAsync();
    }

    [Fact]
    public async Task Programmatic_open_and_question_share_the_handshake_and_wait_for_ready()
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        int calls = 0;
        var service = Service(_ => { calls++; return new(client); });
        var first = service.ConnectAsync();
        var start = await Read<SessionStart>(input);
        var second = service.ConnectAsync();
        var question = service.AskAsync("How do I start?");
        Assert.False(service.IsActive);
        Assert.False(second.IsCompleted);
        Assert.False(question.IsCompleted);
        Assert.Equal("en-US", start.Locale);

        await Ready(server, start);
        Assert.True(await first.WaitAsync(Timeout));
        Assert.True(await second.WaitAsync(Timeout));
        await question.WaitAsync(Timeout);
        var message = await Read<UserMessage>(input);
        Assert.Equal("How do I start?", message.Text);
        Assert.Equal(start.SessionId, message.State?.SessionId);
        Assert.Equal(1, calls);
        await service.StopAsync();
        await Read<SessionEnd>(input);
    }

    [Fact]
    public async Task Cancelling_one_waiter_leaves_the_other_connected_without_a_question()
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        using var entry = new CancellationTokenSource();
        var service = Service(_ => new(client));
        var cancelled = service.ConnectAsync(entry.Token);
        var staying = service.ConnectAsync();
        var start = await Read<SessionStart>(input);
        entry.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
        await Ready(server, start);
        Assert.True(await staying.WaitAsync(Timeout));
        await service.StopAsync();
        await Read<SessionEnd>(input);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_channel_is_disposed_without_affecting_the_replacement(bool stop)
    {
        var late = new TaskCompletionSource<IMessageChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (abandoned, oldHost) = InProcessChannel.CreatePair();
        await using var oldServer = oldHost;
        await using var oldInput = oldServer.ReadAllAsync().GetAsyncEnumerator();
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        using var entry = new CancellationTokenSource();
        int calls = 0;
        CancellationToken opening = default;
        var service = Service(ct =>
        {
            if (++calls != 1) return new(client);
            opening = ct;
            return new(late.Task);
        });
        var first = service.ConnectAsync(entry.Token);
        if (stop)
        {
            await service.StopAsync();
            Assert.False(await first.WaitAsync(Timeout));
        }
        else
        {
            entry.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        }
        Assert.True(opening.IsCancellationRequested);
        var second = service.ConnectAsync();
        await Ready(server, await Read<SessionStart>(input));
        Assert.True(await second.WaitAsync(Timeout));
        late.SetResult(abandoned);
        Assert.False(await oldInput.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.True(service.IsActive);
        Assert.Equal(SessionState.Ready, service.State.Value);
        Assert.Equal(2, calls);
        await service.StopAsync();
    }

    [Fact]
    public async Task Stop_during_handshake_closes_the_channel_even_without_session_ready()
    {
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        var service = Service(_ => new(client));
        var opening = service.ConnectAsync();
        await Read<SessionStart>(input);
        await service.StopAsync();
        Assert.False(await opening.WaitAsync(Timeout));
        Assert.False(await input.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.False(service.IsActive);
        Assert.Equal(SessionState.Cancelled, service.State.Value);
    }

    [Fact]
    public async Task Failed_open_is_shared_and_does_not_prevent_an_explicit_retry()
    {
        var failed = new TaskCompletionSource<IMessageChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, host) = InProcessChannel.CreatePair();
        await using var server = host;
        await using var input = server.ReadAllAsync().GetAsyncEnumerator();
        int calls = 0;
        var service = Service(_ => ++calls == 1 ? new(failed.Task) : new(client));
        var first = service.ConnectAsync();
        var second = service.ConnectAsync();
        failed.SetException(new IOException());
        Assert.False(await first.WaitAsync(Timeout));
        Assert.False(await second.WaitAsync(Timeout));
        Assert.False(service.IsActive);
        var retry = service.ConnectAsync();
        await Ready(server, await Read<SessionStart>(input));
        Assert.True(await retry.WaitAsync(Timeout));
        Assert.Equal(2, calls);
        await service.StopAsync();
    }
}
