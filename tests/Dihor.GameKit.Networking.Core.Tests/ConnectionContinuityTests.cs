using Dihor.GameKit.Networking.Core;

namespace Dihor.GameKit.Networking.Core.Tests;

public sealed class ConnectionContinuityTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 12, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RegisterCreatesNeutralPeerAndResumeCredential()
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1"));

        var result = coordinator.Register(new PeerId("peer-a"), new ConnectionId("connection-1"));

        Assert.Equal(RegisterPeerStatus.Connected, result.Status);
        Assert.Equal("token-1", result.ResumeToken);
        Assert.Equal(1, coordinator.PeerCount);
        Assert.Equal(1, coordinator.ConnectedPeerCount);
        Assert.Equal(new PeerId("peer-a"), coordinator.GetPeerId(new ConnectionId("connection-1")));
    }

    [Fact]
    public void ResumeRebindsReplacementConnectionWithoutDuplicatingPeer()
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1", "token-2"));
        var peerId = new PeerId("peer-a");
        var firstConnection = new ConnectionId("connection-1");
        var replacementConnection = new ConnectionId("connection-2");
        var registered = coordinator.Register(peerId, firstConnection);

        var disconnected = coordinator.MarkDisconnected(firstConnection);
        now = now.AddSeconds(10);
        var resumed = coordinator.Resume(peerId, registered.ResumeToken!, replacementConnection);

        Assert.Equal(DisconnectPeerStatus.Disconnected, disconnected.Status);
        Assert.Equal(ResumePeerStatus.Resumed, resumed.Status);
        Assert.Equal("token-2", resumed.ResumeToken);
        Assert.Equal(1, coordinator.PeerCount);
        Assert.Equal(1, coordinator.ConnectedPeerCount);
        Assert.Null(coordinator.GetPeerId(firstConnection));
        Assert.Equal(peerId, coordinator.GetPeerId(replacementConnection));
        Assert.Equal(PeerConnectionState.Connected, coordinator.GetPresence(peerId)!.State);
    }

    [Fact]
    public void ResumeWithWrongCredentialIsRejectedWithoutChangingBinding()
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1"));
        var peerId = new PeerId("peer-a");
        var firstConnection = new ConnectionId("connection-1");
        coordinator.Register(peerId, firstConnection);
        coordinator.MarkDisconnected(firstConnection);

        var result = coordinator.Resume(peerId, "wrong-token", new ConnectionId("connection-2"));

        Assert.Equal(ResumePeerStatus.InvalidResumeCredential, result.Status);
        Assert.Equal(1, coordinator.PeerCount);
        Assert.Equal(0, coordinator.ConnectedPeerCount);
        Assert.Equal(PeerConnectionState.AwaitingResume, coordinator.GetPresence(peerId)!.State);
    }

    [Fact]
    public void ResumeWithValidCredentialReplacesStaleConnectionBeforeTimeout()
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1", "token-2"));
        var peerId = new PeerId("peer-a");
        var staleConnection = new ConnectionId("connection-1");
        var replacementConnection = new ConnectionId("connection-2");
        var registered = coordinator.Register(peerId, staleConnection);

        now = now.AddSeconds(5);
        var resumed = coordinator.Resume(peerId, registered.ResumeToken!, replacementConnection);
        var lateClose = coordinator.MarkDisconnected(staleConnection);

        Assert.Equal(ResumePeerStatus.Resumed, resumed.Status);
        Assert.Equal("token-2", resumed.ResumeToken);
        Assert.Equal(staleConnection, resumed.ReplacedConnectionId);
        Assert.Equal(DisconnectPeerStatus.ConnectionNotFound, lateClose.Status);
        Assert.False(coordinator.RecordHeartbeat(staleConnection));
        Assert.Null(coordinator.GetPeerId(staleConnection));
        Assert.Equal(peerId, coordinator.GetPeerId(replacementConnection));
        Assert.Equal(1, coordinator.PeerCount);
        Assert.Equal(1, coordinator.ConnectedPeerCount);
        Assert.Equal(replacementConnection, coordinator.GetPresence(peerId)!.ConnectionId);
    }

    [Theory]
    [InlineData("wrong-token")]
    [InlineData("token-1")]
    public void ResumeWithInvalidOrRotatedCredentialKeepsLiveConnection(string presentedToken)
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1", "token-2", "token-3"));
        var peerId = new PeerId("peer-a");
        var liveConnection = new ConnectionId("connection-2");
        coordinator.Register(peerId, new ConnectionId("connection-1"));
        coordinator.Resume(peerId, "token-1", liveConnection);

        var result = coordinator.Resume(peerId, presentedToken, new ConnectionId("connection-3"));

        Assert.Equal(ResumePeerStatus.InvalidResumeCredential, result.Status);
        Assert.Null(result.ReplacedConnectionId);
        Assert.Equal(liveConnection, coordinator.GetPresence(peerId)!.ConnectionId);
        Assert.True(coordinator.RecordHeartbeat(liveConnection));
        Assert.Equal(ResumePeerStatus.Resumed,
            coordinator.Resume(peerId, "token-2", new ConnectionId("connection-4")).Status);
    }

    [Fact]
    public void HeartbeatTimeoutMarksConnectivityLossButKeepsLogicalPeer()
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1"));
        var peerId = new PeerId("peer-a");
        var connectionId = new ConnectionId("connection-1");
        coordinator.Register(peerId, connectionId);

        now = now.AddSeconds(31);
        var timedOut = coordinator.SweepTimeouts();

        var timeout = Assert.Single(timedOut);
        Assert.Equal(peerId, timeout.PeerId);
        Assert.Equal(connectionId, timeout.ConnectionId);
        Assert.Equal(1, coordinator.PeerCount);
        Assert.Equal(0, coordinator.ConnectedPeerCount);
        Assert.Equal(PeerConnectionState.AwaitingResume, coordinator.GetPresence(peerId)!.State);
    }

    [Fact]
    public void RecordHeartbeatExtendsConnectivityWithoutProductLifecycleSemantics()
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1"));
        var connectionId = new ConnectionId("connection-1");
        coordinator.Register(new PeerId("peer-a"), connectionId);

        now = now.AddSeconds(20);
        Assert.True(coordinator.RecordHeartbeat(connectionId));
        now = now.AddSeconds(20);

        Assert.Empty(coordinator.SweepTimeouts());
    }

    [Fact]
    public void ExpireReconnectWindowsRemovesOnlyExpiredCommunicationIdentity()
    {
        var now = Start;
        var coordinator = CreateCoordinator(() => now, Tokens("token-1"));
        var peerId = new PeerId("peer-a");
        var connectionId = new ConnectionId("connection-1");
        coordinator.Register(peerId, connectionId);
        coordinator.MarkDisconnected(connectionId);

        now = now.AddMinutes(3);
        var expired = coordinator.ExpireReconnectWindows();

        Assert.Equal(peerId, Assert.Single(expired));
        Assert.Equal(0, coordinator.PeerCount);
        Assert.Null(coordinator.GetPresence(peerId));
    }

    private static ConnectionContinuityCoordinator CreateCoordinator(
        Func<DateTimeOffset> utcNow,
        Func<string> tokenFactory) =>
        new(
            new ConnectionContinuityOptions(
                peerTimeout: TimeSpan.FromSeconds(30),
                reconnectWindow: TimeSpan.FromMinutes(2)),
            utcNow,
            tokenFactory);

    private static Func<string> Tokens(params string[] tokens)
    {
        var queue = new Queue<string>(tokens);
        return () => queue.Dequeue();
    }
}
