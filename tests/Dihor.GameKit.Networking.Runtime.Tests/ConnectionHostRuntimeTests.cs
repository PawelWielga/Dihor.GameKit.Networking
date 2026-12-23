using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dihor.GameKit.Networking.Core;
using Dihor.GameKit.Networking.Protocol;
using Dihor.GameKit.Networking.Runtime;
using Dihor.GameKit.Networking.Transport.Abstractions;
using Dihor.GameKit.Networking.Transport.InMemory;

namespace Dihor.GameKit.Networking.Runtime.Tests;

public sealed class ConnectionHostRuntimeTests
{
    [Fact]
    public async Task CompletedTransportEventStreamFaultsHostWithoutWaitingForMaintenance()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = new ConnectionHostRuntime(new CompletingTransport());
        await host.StartAsync(cancellationToken);
        await using var hostEvents = host.ReadEventsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await hostEvents.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));

        Assert.Equal(
            "Transport event stream ended unexpectedly while the connection host was running.",
            exception.Message);
    }

    [Fact]
    public async Task ConnectAndApplicationMessageAreHandledByRuntime()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var transport = new InMemoryTransport();
        await using var host = new ConnectionHostRuntime(
            transport,
            messageIdFactory: SequenceIds("host"));
        await host.StartAsync(cancellationToken);
        await using var peer = await transport.OpenConnectionAsync(new ConnectionId("connection-1"), cancellationToken);
        await using var hostEvents = host.ReadEventsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using var peerMessages = peer.ReadMessagesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

        var peerId = new PeerId("peer-1");
        await peer.SendAsync(Serialize(
            ProtocolMessageTypes.ConnectRequest,
            "connect-1",
            new ConnectRequestPayload(peerId)), cancellationToken);

        Assert.True(await hostEvents.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
        var connected = Assert.IsType<ConnectionPeerConnected>(hostEvents.Current);
        Assert.Equal(peerId, connected.PeerId);
        Assert.False(connected.IsResume);

        Assert.True(await peerMessages.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
        var acceptanceJson = Encoding.UTF8.GetString(peerMessages.Current.Span);
        var acceptance = ProtocolJson.Read<ConnectAcceptedPayload>(
            acceptanceJson,
            ProtocolMessageTypes.ConnectAccepted);
        Assert.True(acceptance.IsSuccess);
        var resumeToken = acceptance.Message?.Payload.ResumeToken;
        Assert.False(string.IsNullOrWhiteSpace(resumeToken));

        using var dataDocument = JsonDocument.Parse("{\"choice\":2}");
        var application = DihorGameKitNetworkingMessages.Create(
            ProtocolMessageTypes.ApplicationMessage,
            "application-1",
            new ApplicationMessagePayload("game.choice", dataDocument.RootElement));
        var applicationBytes = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(application));
        await peer.SendAsync(applicationBytes, cancellationToken);
        await peer.SendAsync(applicationBytes, cancellationToken);

        Assert.True(await hostEvents.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
        var received = Assert.IsType<ConnectionApplicationMessage>(hostEvents.Current);
        Assert.Equal("application-1", received.MessageId);
        Assert.Equal("game.choice", received.ApplicationType);
        Assert.Equal(2, received.Data.GetProperty("choice").GetInt32());

        await peer.DisposeAsync();
        Assert.True(await hostEvents.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
        var disconnected = Assert.IsType<ConnectionPeerDisconnected>(hostEvents.Current);
        Assert.Equal(peerId, disconnected.PeerId);
        Assert.True(disconnected.CanResume);

        await using var replacement = await transport.OpenConnectionAsync(
            new ConnectionId("connection-2"),
            cancellationToken);
        await using var replacementMessages = replacement
            .ReadMessagesAsync(cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        await replacement.SendAsync(Serialize(
            ProtocolMessageTypes.ResumeRequest,
            "resume-1",
            new ResumeRequestPayload(peerId, resumeToken!)), cancellationToken);

        Assert.True(await hostEvents.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
        var resumed = Assert.IsType<ConnectionPeerConnected>(hostEvents.Current);
        Assert.Equal(peerId, resumed.PeerId);
        Assert.True(resumed.IsResume);
        Assert.True(await replacementMessages.MoveNextAsync().AsTask().WaitAsync(
            TimeSpan.FromSeconds(2),
            cancellationToken));
        var resumeJson = Encoding.UTF8.GetString(replacementMessages.Current.Span);
        var resumeAcceptance = ProtocolJson.Read<ResumeAcceptedPayload>(
            resumeJson,
            ProtocolMessageTypes.ResumeAccepted);
        Assert.True(resumeAcceptance.IsSuccess);
        Assert.NotEqual(resumeToken, resumeAcceptance.Message?.Payload.ResumeToken);
    }

    [Fact]
    public async Task ValidResumeReplacesStaleConnectionAndIgnoresItsLateClose()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var transport = new InMemoryTransport();
        await using var host = new ConnectionHostRuntime(transport);
        await host.StartAsync(cancellationToken);
        await using var hostEvents = host.ReadEventsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        var peerId = new PeerId("peer-1");
        await using var stale = await transport.OpenConnectionAsync(new ConnectionId("connection-1"), cancellationToken);
        await using var staleMessages = stale.ReadMessagesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        var token = await ConnectAsync(stale, staleMessages, peerId, cancellationToken);
        Assert.Equal(new ConnectionPeerConnected(peerId, IsResume: false), await NextAsync(hostEvents, cancellationToken));

        await using var replacement = await transport.OpenConnectionAsync(new ConnectionId("connection-2"), cancellationToken);
        await using var messages = replacement.ReadMessagesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await replacement.SendAsync(Serialize(
            ProtocolMessageTypes.ResumeRequest,
            "resume-1",
            new ResumeRequestPayload(peerId, token)), cancellationToken);

        var accepted = ProtocolJson.Read<ResumeAcceptedPayload>(
            Encoding.UTF8.GetString((await NextAsync(messages, cancellationToken)).Span),
            ProtocolMessageTypes.ResumeAccepted);
        Assert.True(accepted.IsSuccess);
        Assert.Equal(new ConnectionPeerDisconnected(peerId, CanResume: true), await NextAsync(hostEvents, cancellationToken));
        Assert.Equal(new ConnectionPeerConnected(peerId, IsResume: true), await NextAsync(hostEvents, cancellationToken));

        // The host closed the stale connection, so its outbound stream completes.
        Assert.False(await staleMessages.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));

        // The close event of the stale connection precedes this message in the transport stream.
        using var data = JsonDocument.Parse("{}");
        await replacement.SendAsync(Serialize(
            ProtocolMessageTypes.ApplicationMessage,
            "application-1",
            new ApplicationMessagePayload("sample", data.RootElement)), cancellationToken);
        Assert.IsType<ConnectionApplicationMessage>(await NextAsync(hostEvents, cancellationToken));
        await host.SendApplicationAsync(peerId, "sample.reply", data.RootElement, cancellationToken);
        Assert.Contains("sample.reply", Encoding.UTF8.GetString((await NextAsync(messages, cancellationToken)).Span), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidResumeIsRejectedWithoutAffectingLiveConnection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var transport = new InMemoryTransport();
        await using var host = new ConnectionHostRuntime(transport);
        await host.StartAsync(cancellationToken);
        await using var hostEvents = host.ReadEventsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        var peerId = new PeerId("peer-1");
        await using var live = await transport.OpenConnectionAsync(new ConnectionId("connection-1"), cancellationToken);
        await using var liveMessages = live.ReadMessagesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await ConnectAsync(live, liveMessages, peerId, cancellationToken);
        await NextAsync(hostEvents, cancellationToken);

        await using var intruder = await transport.OpenConnectionAsync(new ConnectionId("connection-2"), cancellationToken);
        await using var messages = intruder.ReadMessagesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await intruder.SendAsync(Serialize(
            ProtocolMessageTypes.ResumeRequest,
            "resume-1",
            new ResumeRequestPayload(peerId, "wrong-token")), cancellationToken);

        var rejected = ProtocolJson.Read<ResumeRejectedPayload>(
            Encoding.UTF8.GetString((await NextAsync(messages, cancellationToken)).Span),
            ProtocolMessageTypes.ResumeRejected);
        Assert.Equal(ConnectionRejectionCode.InvalidResumeCredential, rejected.Message?.Payload.Code);
        Assert.False(await messages.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));

        using var data = JsonDocument.Parse("{}");
        await live.SendAsync(Serialize(
            ProtocolMessageTypes.ApplicationMessage,
            "application-1",
            new ApplicationMessagePayload("sample", data.RootElement)), cancellationToken);
        Assert.IsType<ConnectionApplicationMessage>(await NextAsync(hostEvents, cancellationToken));
    }

    [Fact]
    public async Task ApplicationSendCannotOvertakeResumeAcceptance()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var transport = new ScriptedTransport();
        await using var host = new ConnectionHostRuntime(transport);
        await host.StartAsync(cancellationToken);
        await using var hostEvents = host.ReadEventsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        var peerId = new PeerId("peer-1");
        transport.Receive(new ConnectionId("connection-1"), Serialize(
            ProtocolMessageTypes.ConnectRequest, "connect-1", new ConnectRequestPayload(peerId)));
        await NextAsync(hostEvents, cancellationToken);
        var token = ProtocolJson.Read<ConnectAcceptedPayload>(
            Encoding.UTF8.GetString(transport.LastSent.Span),
            ProtocolMessageTypes.ConnectAccepted).Message!.Payload.ResumeToken!;

        transport.BlockSends();
        transport.Receive(new ConnectionId("connection-2"), Serialize(
            ProtocolMessageTypes.ResumeRequest, "resume-1", new ResumeRequestPayload(peerId, token)));
        await transport.SendStarted.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        using var data = JsonDocument.Parse("{}");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await host.SendApplicationAsync(peerId, "sample", data.RootElement, cancellationToken)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));

        transport.ReleaseSends();
        Assert.IsType<ConnectionPeerDisconnected>(await NextAsync(hostEvents, cancellationToken));
        Assert.IsType<ConnectionPeerConnected>(await NextAsync(hostEvents, cancellationToken));
        await host.SendApplicationAsync(peerId, "sample", data.RootElement, cancellationToken);
    }

    private static async Task<string> ConnectAsync(
        InMemoryTransportPeer peer,
        IAsyncEnumerator<ReadOnlyMemory<byte>> messages,
        PeerId peerId,
        CancellationToken cancellationToken)
    {
        await peer.SendAsync(Serialize(
            ProtocolMessageTypes.ConnectRequest,
            "connect-1",
            new ConnectRequestPayload(peerId)), cancellationToken);
        return ProtocolJson.Read<ConnectAcceptedPayload>(
            Encoding.UTF8.GetString((await NextAsync(messages, cancellationToken)).Span),
            ProtocolMessageTypes.ConnectAccepted).Message!.Payload.ResumeToken!;
    }

    private static async Task<T> NextAsync<T>(IAsyncEnumerator<T> source, CancellationToken cancellationToken)
    {
        Assert.True(await source.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
        return source.Current;
    }

    private static ReadOnlyMemory<byte> Serialize<TPayload>(
        string type,
        string messageId,
        TPayload payload) =>
        Encoding.UTF8.GetBytes(ProtocolJson.Serialize(
            DihorGameKitNetworkingMessages.Create(type, messageId, payload)));

    private static Func<string> SequenceIds(string prefix)
    {
        var sequence = 0;
        return () => $"{prefix}-{Interlocked.Increment(ref sequence)}";
    }

    private sealed class ScriptedTransport : IMessageTransport
    {
        private readonly Channel<TransportEvent> _events = Channel.CreateUnbounded<TransportEvent>();
        private readonly TaskCompletionSource _sendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _blocked;

        public ReadOnlyMemory<byte> LastSent { get; private set; }

        public Task SendStarted => _sendStarted.Task;

        public void BlockSends() => _blocked = true;

        public void ReleaseSends()
        {
            _blocked = false;
            _release.TrySetResult();
        }

        public void Receive(ConnectionId connectionId, ReadOnlyMemory<byte> payload) =>
            _events.Writer.TryWrite(new TransportMessageReceived(connectionId, payload));

        public IAsyncEnumerable<TransportEvent> ReadEventsAsync(
            CancellationToken cancellationToken = default) =>
            _events.Reader.ReadAllAsync(cancellationToken);

        public async ValueTask SendAsync(
            ConnectionId connectionId,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default)
        {
            LastSent = payload;
            if (_blocked)
            {
                _sendStarted.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }
        }

        public ValueTask BroadcastAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisconnectAsync(
            ConnectionId connectionId,
            TransportCloseReason reason = TransportCloseReason.Normal,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask StopAsync(CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CompletingTransport : IMessageTransport
    {
        private readonly Channel<TransportEvent> events = CreateCompletedChannel();

        public IAsyncEnumerable<TransportEvent> ReadEventsAsync(
            CancellationToken cancellationToken = default) =>
            events.Reader.ReadAllAsync(cancellationToken);

        public ValueTask SendAsync(
            ConnectionId connectionId,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask BroadcastAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisconnectAsync(
            ConnectionId connectionId,
            TransportCloseReason reason = TransportCloseReason.Normal,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask StopAsync(CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static Channel<TransportEvent> CreateCompletedChannel()
        {
            var channel = Channel.CreateUnbounded<TransportEvent>();
            channel.Writer.TryComplete();
            return channel;
        }
    }
}
