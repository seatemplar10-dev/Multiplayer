using FluentAssertions;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;

namespace Tests;

[TestFixture]
[NonParallelizable]
public class PostSettleResyncTest
{
    private MultiplayerServer server = null!;
    private long fakeNowMs;
    private int nextPlayerId;
    private bool prevRejoinHoldOff;

    private sealed class CapturingConnection : ConnectionBase
    {
        public List<(Packets Id, byte[] Payload)> Sent { get; } = new();
        public List<ScheduledCommand> SentCommands { get; } = new();

        public CapturingConnection(string username)
        {
            this.username = username;
        }

        public override int Latency { get => 0; set { } }

        protected override void SendRaw(byte[] raw, bool reliable)
        {
            if (raw.Length == 0)
                return;

            var packetId = (Packets)(raw[0] & 0x3F);
            var payload = raw.Length > 1 ? raw[1..] : Array.Empty<byte>();
            Sent.Add((packetId, payload));

            if (packetId == Packets.Server_Command)
            {
                var packet = default(ServerCommandPacket);
                packet.Bind(new PacketReader(new ByteReader(payload)));
                SentCommands.Add(packet.ToCommand());
            }
        }

        protected override void OnClose(ServerDisconnectPacket? goodbye) { }

        public int CountPacket(Packets id) => Sent.Count(p => p.Id == id);
    }

    [SetUp]
    public void SetUp()
    {
        prevRejoinHoldOff = MultiplayerServer.rejoinHoldOff;
        MultiplayerServer.rejoinHoldOff = false;
        fakeNowMs = 1_000;
        nextPlayerId = 1;

        server = MultiplayerServer.instance = new MultiplayerServer(new ServerSettings
        {
            gameName = "PostSettleTest",
            direct = false,
            lan = false,
            timeControl = TimeControl.EveryoneControls,
            autoJoinPoint = 0,
        });
        server.elapsedMsProvider = () => fakeNowMs;
        server.worldData.savedGame = [1, 2, 3];
        server.worldData.sessionData = [4, 5, 6];
    }

    [TearDown]
    public void TearDown()
    {
        MultiplayerServer.rejoinHoldOff = prevRejoinHoldOff;
        MultiplayerServer.instance = null;
    }

    private (ServerPlayer Player, CapturingConnection Conn) AddPlayer(
        string username,
        bool isHost = false,
        PlayerType type = PlayerType.Normal,
        ConnectionStateEnum state = ConnectionStateEnum.ServerPlaying,
        PlayerStatus status = PlayerStatus.Playing)
    {
        var conn = new CapturingConnection(username);
        var player = new ServerPlayer(nextPlayerId++, conn)
        {
            type = type,
            status = status,
            hasJoined = state is ConnectionStateEnum.ServerLoading or ConnectionStateEnum.ServerPlaying,
        };
        conn.serverPlayer = player;
        conn.ChangeState(state);

        if (isHost)
            server.hostUsername = username;

        server.playerManager.Players.Add(player);
        return (player, conn);
    }

    private static ByteReader CreateWorldDataUploadPayload(byte marker = 42)
    {
        var writer = new ByteWriter();
        writer.WriteInt32(1); // 1 map
        writer.WriteInt32(0); // mapId 0
        writer.WritePrefixedBytes([marker, 1]);
        writer.WritePrefixedBytes([marker, 2]); // savedGame
        writer.WritePrefixedBytes([marker, 3]); // sessionData
        return new ByteReader(writer.ToArray());
    }

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "AsyncTime", "AsyncWorldTimeComp.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    // Case 1: 1-player host skip (+ standalone and non-host spoof guards)
    [Test]
    public void OnePlayerHost_PostSettleResync_IsSkipped()
    {
        var (_, hostConn) = AddPlayer("Host", isHost: true);

        new ServerPlayingState(hostConn).HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));

        server.worldData.CreatingJoinPoint.Should().BeFalse();
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        server.worldData.IsWaitingForPostSettleSnapshot.Should().BeFalse();
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.commands.SentCmds.Should().Be(0, "1-player host must skip without pausing or creating a join point");

        // Non-host spoof with 2 players is also skipped
        var (_, joinerConn) = AddPlayer("Joiner");
        new ServerPlayingState(joinerConn).HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        server.commands.SentCmds.Should().Be(0);

        // Standalone server is also skipped
        server.IsStandaloneServer = true;
        new ServerPlayingState(hostConn).HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        server.commands.SentCmds.Should().Be(0);
    }

    // Case 2: Host + 1 joiner happy path with time-command lock, desync suppression, rejoin, and release
    [Test]
    public void HostAndJoiner_HappyPath_LocksTime_SuppressesDesync_Rejoins_AndReleases()
    {
        var (host, hostConn) = AddPlayer("Host", isHost: true);
        var (joiner, joinerConn) = AddPlayer("Joiner");
        server.worldData.syncInfos.Add([9, 9, 9]);

        var hostState = new ServerPlayingState(hostConn);
        var joinerState = new ServerPlayingState(joinerConn);

        // Phase 1: Host requests post-Settle resync
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));

        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);
        server.worldData.IsPostSettleResyncActive.Should().BeTrue();
        server.worldData.IsWaitingForPostSettleSnapshot.Should().BeTrue();
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();

        // PauseAll + CreateJoinPoint(hostOnlySnapshot: true) sent
        hostConn.SentCommands.Should().Contain(c => c.type == CommandType.PauseAll);
        var jpCmd = hostConn.SentCommands.Last(c => c.type == CommandType.CreateJoinPoint);
        jpCmd.data.Should().Equal(ByteWriter.GetBytes(true));

        // Time commands from any player are rejected during Phase 1
        int cmdsBeforeLock = server.commands.SentCmds;
        server.commands.Send(CommandType.MapTimeSpeed, 0, 0, [1], sourcePlayer: host);
        server.commands.Send(CommandType.GlobalTimeSpeed, 0, -1, [1], sourcePlayer: joiner);
        server.commands.Send(CommandType.TimeSpeedVote, 0, -1, ByteWriter.GetBytes(TimeVote.Normal, -1), sourcePlayer: host);
        server.commands.SentCmds.Should().Be(cmdsBeforeLock);

        // Internal (sourcePlayer == null) PauseAll / ResetTimeVotes still pass
        server.commands.PauseAll();
        joiner.ResetTimeVotes();
        server.commands.SentCmds.Should().Be(cmdsBeforeLock + 2);

        // Desync checks are suppressed during Phase 1
        int syncBefore = joinerConn.CountPacket(Packets.Server_SyncInfo);
        hostState.HandleDesyncCheck(new ClientSyncInfoPacket { rawSyncOpinion = [7, 7, 7] });
        joinerConn.CountPacket(Packets.Server_SyncInfo).Should().Be(syncBefore);
        server.worldData.syncInfos.Should().HaveCount(1);

        // Non-host upload is rejected during Phase 1
        joinerState.HandleWorldDataUpload(CreateWorldDataUploadPayload(99));
        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);

        // Phase 2: Host uploads snapshot
        fakeNowMs = 5_000;
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(77));

        server.worldData.CreatingJoinPoint.Should().BeFalse();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.IsPostSettleResyncActive.Should().BeTrue();
        server.worldData.IsWaitingForPostSettleSnapshot.Should().BeFalse();
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeTrue();
        server.worldData.IsPendingPostSettleResync(host.id).Should().BeFalse();
        server.worldData.syncInfos.Should().BeEmpty("stale pre-Settle sync opinions must be cleared");
        server.worldData.savedGame.Should().Equal([77, 2]);

        // Joiner gets ServerRequestRejoinPacket; host does not
        joinerConn.CountPacket(Packets.Server_RequestRejoin).Should().Be(1);
        hostConn.CountPacket(Packets.Server_RequestRejoin).Should().Be(0);

        // Game timer hold is active even with rejoinHoldOff = true and 0 ticksBehind
        MultiplayerServer.rejoinHoldOff = true;
        var behind = new List<ServerPlayer>();
        server.ShouldPauseForPlayers(behind, out _).Should().BeTrue();

        // Time commands and desync checks remain locked during Phase 2
        int cmdsBeforePhase2Lock = server.commands.SentCmds;
        server.commands.Send(CommandType.MapTimeSpeed, 0, 0, [2], sourcePlayer: host);
        server.commands.Send(CommandType.GlobalTimeSpeed, 0, -1, [2], sourcePlayer: joiner);
        server.commands.Send(CommandType.TimeSpeedVote, 0, -1, ByteWriter.GetBytes(TimeVote.Fast, -1), sourcePlayer: joiner);
        server.commands.SentCmds.Should().Be(cmdsBeforePhase2Lock);

        hostState.HandleDesyncCheck(new ClientSyncInfoPacket { rawSyncOpinion = [8, 8, 8] });
        joinerConn.CountPacket(Packets.Server_SyncInfo).Should().Be(syncBefore);

        // Joiner rejoins (ServerLoadingState delivers the new snapshot and returns to ServerPlaying), then reports Client_WorldReady
        joinerState.HandleRejoin(new ByteReader(Array.Empty<byte>()));
        joinerConn.CountPacket(Packets.Server_WorldDataStart).Should().Be(1);
        joinerConn.State.Should().Be(ConnectionStateEnum.ServerPlaying);
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));

        // Released to Idle
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeFalse();
        server.ShouldPauseForPlayers(behind, out _).Should().BeFalse();

        // Time commands and desync checks work again after release
        int cmdsAfterRelease = server.commands.SentCmds;
        server.commands.Send(CommandType.MapTimeSpeed, 0, 0, [1], sourcePlayer: host);
        server.commands.SentCmds.Should().Be(cmdsAfterRelease + 1);

        hostState.HandleDesyncCheck(new ClientSyncInfoPacket { rawSyncOpinion = [5, 5, 5] });
        joinerConn.CountPacket(Packets.Server_SyncInfo).Should().Be(syncBefore + 1);
    }

    // Case 3: Arbiter present (Host-only upload even when ArbiterPlaying, Arbiter marked Simulating on rejoin, ServerLoading client tracked without double rejoin)
    [Test]
    public void ArbiterPresent_AcceptsHostUploadOnly_AndHoldsUntilArbiterJoinerAndLoadingClientReady()
    {
        var (host, hostConn) = AddPlayer("Host", isHost: true);
        var (arbiter, arbiterConn) = AddPlayer("Arbiter", type: PlayerType.Arbiter, status: PlayerStatus.Playing);
        var (joiner, joinerConn) = AddPlayer("Joiner", status: PlayerStatus.Playing);

        server.ArbiterPlaying.Should().BeTrue();

        var hostState = new ServerPlayingState(hostConn);
        var arbiterState = new ServerPlayingState(arbiterConn);

        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.IsWaitingForPostSettleSnapshot.Should().BeTrue();

        // A late joiner enters ServerLoading while the post-Settle snapshot is still in flight (awaits WaitJoinPoint)
        var (loadingClient, loadingConn) = AddPlayer("LateJoiner", state: ConnectionStateEnum.ServerLoading, status: PlayerStatus.Simulating);
        loadingConn.State.Should().Be(ConnectionStateEnum.ServerLoading);

        // Arbiter upload MUST be rejected during post-Settle WaitingForSnapshot even though ArbiterPlaying == true
        arbiterState.HandleWorldDataUpload(CreateWorldDataUploadPayload(11));
        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.IsWaitingForPostSettleSnapshot.Should().BeTrue();
        server.worldData.savedGame.Should().NotEqual([11, 2]);

        // Host upload MUST be accepted even though ArbiterPlaying == true
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(22));
        server.worldData.CreatingJoinPoint.Should().BeFalse();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.savedGame.Should().Equal([22, 2]);

        // All non-hosts (Arbiter, Joiner, ServerLoading LateJoiner) are pending; only Playing non-hosts receive ServerRequestRejoinPacket
        server.worldData.IsPendingPostSettleResync(arbiter.id).Should().BeTrue();
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeTrue();
        server.worldData.IsPendingPostSettleResync(loadingClient.id).Should().BeTrue();
        server.worldData.IsPendingPostSettleResync(host.id).Should().BeFalse();

        arbiterConn.CountPacket(Packets.Server_RequestRejoin).Should().Be(1);
        joinerConn.CountPacket(Packets.Server_RequestRejoin).Should().Be(1);
        loadingConn.CountPacket(Packets.Server_RequestRejoin).Should().Be(0, "ServerLoading client already receives the new snapshot via WaitJoinPoint");
        loadingConn.CountPacket(Packets.Server_WorldDataStart).Should().Be(1);
        hostConn.CountPacket(Packets.Server_RequestRejoin).Should().Be(0);

        // Arbiter rejoin marks Arbiter status = Simulating and streams fresh snapshot via ServerLoadingState
        arbiterState.HandleRejoin(new ByteReader(Array.Empty<byte>()));
        arbiter.status.Should().Be(PlayerStatus.Simulating);
        arbiterConn.CountPacket(Packets.Server_WorldDataStart).Should().Be(1);
        server.ArbiterPlaying.Should().BeFalse();

        // Joiner (rejoin -> ready) and loadingClient (already ServerLoading -> ready) finish; hold stays active for Arbiter
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();

        new ServerPlayingState(loadingConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();

        // Arbiter becomes ready -> hold releases
        new ServerPlayingState(arbiterConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();
        server.ArbiterPlaying.Should().BeTrue();
    }

    // Case 4: Disconnect mid-resync (Phase 2 disconnect releases hold; Phase 1 disconnect completes straight to Idle)
    [Test]
    public void DisconnectMidResync_ReleasesHoldCleanly()
    {
        var (_, hostConn) = AddPlayer("Host", isHost: true);
        var (joiner1, joiner1Conn) = AddPlayer("Joiner1");
        var (joiner2, joiner2Conn) = AddPlayer("Joiner2");

        var hostState = new ServerPlayingState(hostConn);
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(33));

        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.IsPendingPostSettleResync(joiner1.id).Should().BeTrue();
        server.worldData.IsPendingPostSettleResync(joiner2.id).Should().BeTrue();

        // Joiner1 rejoins and finishes, Joiner2 disconnects
        new ServerPlayingState(joiner1Conn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joiner1Conn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();

        server.playerManager.SetDisconnected(joiner2Conn, MpDisconnectReason.ClientLeft);

        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();

        var behind = new List<ServerPlayer>();
        server.ShouldPauseForPlayers(behind, out _).Should().BeFalse();

        // Phase 1 disconnect of last remaining non-host: when host upload arrives, completes directly to Idle
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);

        server.playerManager.SetDisconnected(joiner1Conn, MpDisconnectReason.ClientLeft);
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(34));

        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();
    }

    // Case 5: Phase 1 (90s) and Phase 2 (300s) timeouts
    [Test]
    public void Timeouts_Phase1AbortsSnapshot_Phase2ReleasesHoldWithChatWarning()
    {
        var (_, hostConn) = AddPlayer("Host", isHost: true);
        var (joiner, _) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        // Phase 1 timeout (90_000 ms)
        fakeNowMs = 10_000;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        var waitTask = server.worldData.WaitJoinPoint();
        waitTask.IsCompleted.Should().BeFalse();

        int chatBeforePhase1Timeout = hostConn.CountPacket(Packets.Server_Chat);
        server.worldData.TickPostSettleResync(10_000 + WorldData.SnapshotTimeoutMs - 1);
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);
        server.worldData.CreatingJoinPoint.Should().BeTrue();
        waitTask.IsCompleted.Should().BeFalse();

        server.worldData.TickPostSettleResync(10_000 + WorldData.SnapshotTimeoutMs);
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.CreatingJoinPoint.Should().BeFalse();
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        waitTask.IsCompleted.Should().BeTrue();
        hostConn.CountPacket(Packets.Server_Chat).Should().BeGreaterThan(chatBeforePhase1Timeout);

        // Phase 2 timeout (WorldData.ClientRejoinTimeoutMs)
        fakeNowMs = 200_000;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        fakeNowMs = 205_000;
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(55));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeTrue();

        int chatBeforePhase2Timeout = hostConn.CountPacket(Packets.Server_Chat);
        server.worldData.TickPostSettleResync(205_000 + WorldData.ClientRejoinTimeoutMs - 1);
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();

        server.worldData.TickPostSettleResync(205_000 + WorldData.ClientRejoinTimeoutMs);
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeFalse();
        hostConn.CountPacket(Packets.Server_Chat).Should().BeGreaterThan(chatBeforePhase2Timeout);
    }

    // Case 6: Overlapping normal join point queues post-Settle resync until normal join point finishes (and Abort clears queue)
    [Test]
    public void OverlappingNormalJoinPoint_QueuesPostSettleResync_AndAbortClearsQueue()
    {
        var (_, hostConn) = AddPlayer("Host", isHost: true);
        var (_, joinerConn) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        // Start a normal join point first
        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        var normalJpCmd = hostConn.SentCommands.Last(c => c.type == CommandType.CreateJoinPoint);
        normalJpCmd.data.Should().BeEmpty();

        // Post-Settle resync arrives while normal join point is in progress: pauses immediately and queues
        int cmdsBefore = server.commands.SentCmds;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.commands.SentCmds.Should().Be(cmdsBefore + 1, "PauseAll must fire immediately even when queued");
        hostConn.SentCommands.Last().type.Should().Be(CommandType.PauseAll);
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);

        // Normal join point completes -> queued post-Settle resync starts automatically
        fakeNowMs = 50_000;
        server.worldData.EndJoinPointCreation();

        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);
        server.worldData.IsWaitingForPostSettleSnapshot.Should().BeTrue();
        var queuedJpCmd = hostConn.SentCommands.Last(c => c.type == CommandType.CreateJoinPoint);
        queuedJpCmd.data.Should().Equal(ByteWriter.GetBytes(true));

        // Finish queued post-Settle resync cleanly
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(66));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        joinerConn.CountPacket(Packets.Server_RequestRejoin).Should().Be(1);
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);

        // AbortJoinPointCreation clears queued flag so later normal join points do not fire a stale resync
        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.AbortJoinPointCreation();

        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        server.worldData.EndJoinPointCreation();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.CreatingJoinPoint.Should().BeFalse();
    }

    // Case 7: Protocol 62, Row 124 ordering, InitData hygiene, and nullable ProgramState? contract assertions
    [Test]
    public void Contracts_Protocol62_Row124_InitDataHygiene_AndNullableProgramState()
    {
        // Protocol 62 unchanged and JoinPointRequestReason.PostSettleResync == 3 round-trips
        MpVersion.Protocol.Should().Be(62);
        ((byte)JoinPointRequestReason.PostSettleResync).Should().Be(3);

        var writer = new ByteWriter();
        var autosavePkt = new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync);
        autosavePkt.Bind(new PacketWriter(writer));
        var deserialized = default(ClientAutosavingPacket);
        deserialized.Bind(new PacketReader(new ByteReader(writer.ToArray())));
        deserialized.reason.Should().Be(JoinPointRequestReason.PostSettleResync);

        var root = SourceRoot();

        // Row 124 + hostOnlySnapshot ordering in AsyncWorldTimeComp.cs
        var asyncWorld = File.ReadAllText(Path.Combine(root, "Client", "AsyncTime", "AsyncWorldTimeComp.cs"));
        var jpStart = asyncWorld.IndexOf("cmdType == CommandType.CreateJoinPoint", StringComparison.Ordinal);
        var jpEnd = asyncWorld.IndexOf("QueueLongEvent(CreateJoinPointAndSendIfHost", jpStart, StringComparison.Ordinal);
        jpStart.Should().BeGreaterThanOrEqualTo(0);
        jpEnd.Should().BeGreaterThan(jpStart);
        var jpBlock = asyncWorld.Substring(jpStart, jpEnd - jpStart);
        var row124Pos = jpBlock.IndexOf("autosaveCounter = 0", StringComparison.Ordinal);
        var hostOnlyPos = jpBlock.IndexOf("hostOnlySnapshot", StringComparison.Ordinal);
        row124Pos.Should().BeGreaterThanOrEqualTo(0);
        hostOnlyPos.Should().BeGreaterThan(row124Pos, "Row 124 autosaveCounter zeroing must stay before hostOnlySnapshot early return");
        jpBlock.Should().Contain("data.Left > 0 && data.ReadBool()");
        jpBlock.Should().Contain("!Multiplayer.IsReplay && (Multiplayer.LocalServer == null || Multiplayer.arbiterInstance)");

        // InitData hygiene & PostSettleResync trigger in FactionCreator.cs
        var factionCreator = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionCreator.cs"));
        factionCreator.Should().Contain("Current.ProgramState != ProgramState.Playing || Current.Game == null");
        factionCreator.Should().Contain("Multiplayer.Client == null || Multiplayer.Client.State != ConnectionStateEnum.ClientPlaying");
        factionCreator.Should().Contain("Current.Game.InitData = null;");
        factionCreator.Should().Contain("Current.Game.InitData.startedFromEntry = true;");
        factionCreator.Should().Contain("JoinPointRequestReason.PostSettleResync");
        factionCreator.Should().Contain("new ClientSetFactionPacket(playerId, newFaction.loadID)");
        factionCreator.Should().Contain("if (!LabOff.Row(258))");

        // FactionSidebar.cs InitData cleanup + state guards
        var sidebar = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionSidebar.cs"));
        sidebar.Should().Contain("Current.Game.InitData = null;");
        const string stateGuard = "Current.ProgramState != ProgramState.Playing || Current.Game == null || Multiplayer.Client == null || Multiplayer.reloading || TickPatch.Simulating";
        var firstGuard = sidebar.IndexOf(stateGuard, StringComparison.Ordinal);
        firstGuard.Should().BeGreaterThanOrEqualTo(0);
        sidebar.IndexOf(stateGuard, firstGuard + 1, StringComparison.Ordinal)
            .Should().BeGreaterThan(firstGuard, "both OpenConfigurationPages and FactionCreationCanBeStarted must enforce the state guard");

        // Page_ConfigureStartingPawns_Multifaction.cs null-safe InitData & try-protected ProgramState mutation
        var configurePage = File.ReadAllText(Path.Combine(root, "Client", "Factions", "Page_ConfigureStartingPawns_Multifaction.cs"));
        configurePage.Should().Contain("if (Current.Game?.InitData != null)");
        var genStart = configurePage.IndexOf("private void GeneratePawnsForConfigurePage()", StringComparison.Ordinal);
        genStart.Should().BeGreaterThanOrEqualTo(0);
        var genBlock = configurePage.Substring(genStart, 500);
        var nullCheckPos = genBlock.IndexOf("if (Current.Game?.InitData == null)", StringComparison.Ordinal);
        var tryPos = genBlock.IndexOf("try", StringComparison.Ordinal);
        var entryPos = genBlock.IndexOf("SetEntryProgramStateForCorrectPawnCreation();", StringComparison.Ordinal);
        nullCheckPos.Should().BeGreaterThanOrEqualTo(0);
        tryPos.Should().BeGreaterThan(nullCheckPos);
        entryPos.Should().BeGreaterThan(tryPos, "SetEntryProgramStateForCorrectPawnCreation must run inside try");

        // FactionCreationPatches.cs nullable ProgramState? __state in both patches
        var patches = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionCreationPatches.cs"));
        patches.Should().NotContain("ref ProgramState __state");
        patches.Should().NotContain("Finalizer(ProgramState __state)");
        patches.Should().Contain("ref ProgramState? __state");
        patches.Should().Contain("Finalizer(ProgramState? __state)");
        patches.Should().Contain("if (__state.HasValue)");
        patches.Should().Contain("__instance is Page_ConfigureStartingPawns_Multifaction");
        patches.Should().Contain("Find.WindowStack?.IsOpen<Page_ConfigureStartingPawns_Multifaction>() == true");

        // Null-guards in ClientPlayingState.cs and MultiplayerGame.cs
        var clientPlaying = File.ReadAllText(Path.Combine(root, "Client", "Networking", "State", "ClientPlayingState.cs"));
        clientPlaying.Should().Contain("Find.FactionManager?.GetById(factionId)");
        var mpGame = File.ReadAllText(Path.Combine(root, "Client", "MultiplayerGame.cs"));
        mpGame.Should().Contain("if (newFaction == null)");

        // Stale upload guard contracts in SaveLoad.cs, HostUtil.cs, and AsyncWorldTimeComp.cs
        var saveLoad = File.ReadAllText(Path.Combine(root, "Client", "Saving", "SaveLoad.cs"));
        saveLoad.Should().Contain("Interlocked.Increment(ref sendGameDataGen)");
        saveLoad.Should().Contain("SnapshotUploadGate.ShouldSend");
        var maxSizePos = saveLoad.IndexOf("(long)data.Length + 8 > ConnectionBase.MaxFragmentPacketTotalSize", StringComparison.Ordinal);
        var recordTokenPos = saveLoad.IndexOf("RecordLocalHostWorldUploadEnqueued", StringComparison.Ordinal);
        maxSizePos.Should().BeGreaterThanOrEqualTo(0);
        recordTokenPos.Should().BeGreaterThan(maxSizePos, "oversize check must run before enqueueing FIFO host upload token");
        var hostUtil = File.ReadAllText(Path.Combine(root, "Client", "Networking", "HostUtil.cs"));
        hostUtil.Should().Contain("UseHostPostSettleSnapshotToken = true;");
        asyncWorld.Should().Contain("CreateHostOnlyJoinPointAndSend");
    }

    // Fix 1 (CRITICAL): Normal & desync join points blocked during WaitingForClients; 2nd Settle queues and drains after WaitingForClients
    [Test]
    public void NormalAndDesyncJoinPoints_BlockedDuringWaitingForClients_AndSecondSettleQueued()
    {
        server.settings.autoJoinPoint = AutoJoinPointFlags.Desync | AutoJoinPointFlags.Autosave;
        var (host, hostConn) = AddPlayer("Host", isHost: true);
        var (joiner, joinerConn) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        long firstToken = server.worldData.CurrentPostSettleSnapshotToken;
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(10));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);

        // External/normal join point requests must be rejected while WaitingForClients
        server.worldData.TryStartJoinPointCreation(force: true, sourcePlayer: host).Should().BeFalse();
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.Save));
        server.worldData.CreatingJoinPoint.Should().BeFalse();

        // PlayerManager.OnDesync must NOT start a join point while WaitingForClients
        server.playerManager.OnDesync(joiner, tick: 100, diffAt: 5);
        server.worldData.CreatingJoinPoint.Should().BeFalse();

        // A second PostSettleResync during WaitingForClients queues without interrupting active rejoins
        int cmdsBefore = server.commands.SentCmds;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.commands.SentCmds.Should().Be(cmdsBefore + 1, "PauseAll fires on queued second Settle");
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.CreatingJoinPoint.Should().BeFalse();
        server.worldData.IsPostSettleQueued.Should().BeTrue();

        // Joiner completes rejoin #1 -> queued post-Settle #2 automatically starts WaitingForSnapshot
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));

        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);
        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.IsPostSettleQueued.Should().BeFalse();
        server.worldData.CurrentPostSettleSnapshotToken.Should().BeGreaterThan(firstToken);
        hostConn.SentCommands.Last(c => c.type == CommandType.CreateJoinPoint).data.Should().Equal(ByteWriter.GetBytes(true));

        // Finish resync #2 cleanly
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(11));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
    }

    // Fix 2 (CRITICAL): Stale pre-Settle uploads dropped by generation gate and FIFO host snapshot token
    [Test]
    public void StalePreSettleHostUpload_DroppedByGenerationGateAndFifoSnapshotToken()
    {
        server.worldData.UseHostPostSettleSnapshotToken = true;
        var (_, hostConn) = AddPlayer("Host", isHost: true);
        var (_, joinerConn) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        // Part A: SnapshotUploadGate pure generation + phase checks
        SnapshotUploadGate.ShouldSend(generation: 1, currentGeneration: 2, postSettleSnapshotToken: 0, hostOnlySnapshot: false, server.worldData)
            .Should().BeFalse("older async generation must be dropped");

        // Normal join point in flight with post-Settle queued: normal upload is still allowed while Phase == Idle
        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.IsPostSettleQueued.Should().BeTrue();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        SnapshotUploadGate.ShouldSend(generation: 2, currentGeneration: 2, postSettleSnapshotToken: 0, hostOnlySnapshot: false, server.worldData)
            .Should().BeTrue("in-flight normal join point must be allowed to complete so queued post-Settle can start");

        // Complete normal join point -> automatically enters WaitingForSnapshot (token = 1)
        server.worldData.RecordLocalHostWorldUploadEnqueued(0);
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(1));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);
        long token = server.worldData.CurrentPostSettleSnapshotToken;
        token.Should().BeGreaterThan(0);

        // During WaitingForSnapshot: normal upload blocked, wrong token blocked, matching token allowed
        SnapshotUploadGate.ShouldSend(generation: 3, currentGeneration: 3, postSettleSnapshotToken: 0, hostOnlySnapshot: false, server.worldData)
            .Should().BeFalse();
        SnapshotUploadGate.ShouldSend(generation: 3, currentGeneration: 3, postSettleSnapshotToken: token - 1, hostOnlySnapshot: true, server.worldData)
            .Should().BeFalse();
        SnapshotUploadGate.ShouldSend(generation: 3, currentGeneration: 3, postSettleSnapshotToken: token, hostOnlySnapshot: true, server.worldData)
            .Should().BeTrue();

        // Part B: FIFO server-side defense against already-enqueued stale pre-Settle upload ahead of fresh post-Settle upload
        server.worldData.RecordLocalHostWorldUploadEnqueued(0);     // stale normal upload still in loopback queue
        server.worldData.RecordLocalHostWorldUploadEnqueued(token); // fresh post-Settle upload enqueued behind it

        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(88)); // stale upload arrives first
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot, "stale pre-Settle upload must NOT complete WaitingForSnapshot");
        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.savedGame.Should().NotEqual([88, 2]);

        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(99)); // fresh post-Settle upload arrives second
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.CreatingJoinPoint.Should().BeFalse();
        server.worldData.savedGame.Should().Equal([99, 2]);

        // Stray upload during WaitingForClients is also ignored without overwriting savedGame
        server.worldData.RecordLocalHostWorldUploadEnqueued(0);
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(77));
        server.worldData.savedGame.Should().Equal([99, 2]);
        SnapshotUploadGate.ShouldSend(generation: 4, currentGeneration: 4, postSettleSnapshotToken: 0, hostOnlySnapshot: false, server.worldData)
            .Should().BeFalse();

        // Finish WaitingForClients
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);

        // Expired post-Settle upload arriving after Idle must not complete a later normal join point
        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        server.worldData.RecordLocalHostWorldUploadEnqueued(token);
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(66));
        server.worldData.CreatingJoinPoint.Should().BeTrue("expired post-Settle token must not complete a later normal join point");
        server.worldData.savedGame.Should().Equal([99, 2]);
    }

    // Fix 3 (HIGH): Stale in-flight Client_WorldReady ignored while player is still in awaitingRejoinPlayerIds
    [Test]
    public void StaleWorldReadyBeforeRejoin_IsIgnoredUntilHandleRejoin()
    {
        var (_, hostConn) = AddPlayer("Host", isHost: true);
        var (joiner, joinerConn) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));

        // Add a ServerLoading client while snapshot is in flight (placed directly in awaitingReadyPlayerIds)
        var (loadingClient, loadingConn) = AddPlayer("LateJoiner", state: ConnectionStateEnum.ServerLoading, status: PlayerStatus.Simulating);

        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(44));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeTrue();
        server.worldData.IsPendingPostSettleResync(loadingClient.id).Should().BeTrue();

        // Stale in-flight Client_WorldReady from Joiner BEFORE Joiner has sent Client_RequestRejoin MUST be ignored
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeTrue("stale WorldReady before Rejoin must not clear pending rejoin");
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();

        // LateJoiner (already ServerLoading -> awaitingReadyPlayerIds) IS cleared by Client_WorldReady
        new ServerPlayingState(loadingConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.IsPendingPostSettleResync(loadingClient.id).Should().BeFalse();
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeTrue();
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();

        // Now Joiner actually processes ServerRequestRejoinPacket -> sends Client_RequestRejoin -> moves to awaitingReadyPlayerIds
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeTrue("still pending after Rejoin until post-rejoin WorldReady");
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeTrue();

        // Real post-rejoin Client_WorldReady clears Joiner and releases hold
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.IsPendingPostSettleResync(joiner.id).Should().BeFalse();
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse();
    }

    // Fix 4 (MEDIUM): postSettleQueued blocks unpause/time/desync/normal join points and times out cleanly if in-flight join point stalls
    [Test]
    public void PostSettleQueued_BlocksTimeAndDesync_AndTimesOutCleanlyWithoutDeadlock()
    {
        var (host, hostConn) = AddPlayer("Host", isHost: true);
        var (joiner, joinerConn) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        var waitTask = server.worldData.WaitJoinPoint();

        fakeNowMs = 10_000;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));

        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.IsPostSettleQueued.Should().BeTrue();
        server.worldData.IsPostSettleResyncActive.Should().BeTrue("queued post-Settle must keep time and desync locked");
        server.worldData.ShouldHoldGameTimerForPostSettleResync.Should().BeFalse("gameTimer is not held while in-flight normal join point finishes");

        // Time commands from any player are rejected while postSettleQueued == true
        int cmdsBefore = server.commands.SentCmds;
        server.commands.Send(CommandType.MapTimeSpeed, 0, 0, [1], sourcePlayer: host);
        server.commands.Send(CommandType.GlobalTimeSpeed, 0, -1, [1], sourcePlayer: joiner);
        server.commands.Send(CommandType.TimeSpeedVote, 0, -1, ByteWriter.GetBytes(TimeVote.Normal, -1), sourcePlayer: host);
        server.commands.SentCmds.Should().Be(cmdsBefore);

        // Desync checks are suppressed while postSettleQueued == true
        int syncBefore = joinerConn.CountPacket(Packets.Server_SyncInfo);
        hostState.HandleDesyncCheck(new ClientSyncInfoPacket { rawSyncOpinion = [3, 3, 3] });
        joinerConn.CountPacket(Packets.Server_SyncInfo).Should().Be(syncBefore);

        // Additional normal join points are rejected while postSettleQueued == true
        server.worldData.TryStartJoinPointCreation(force: true).Should().BeFalse();

        // If the in-flight normal join point exceeds 90s, ONLY clear postSettleQueued (do NOT abort the live normal join point!)
        server.worldData.TickPostSettleResync(10_000 + WorldData.SnapshotTimeoutMs - 1);
        server.worldData.IsPostSettleQueued.Should().BeTrue();

        int chatBefore = hostConn.CountPacket(Packets.Server_Chat);
        server.worldData.TickPostSettleResync(10_000 + WorldData.SnapshotTimeoutMs);
        server.worldData.IsPostSettleQueued.Should().BeFalse();
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        server.worldData.CreatingJoinPoint.Should().BeTrue("live in-flight normal join point must NOT be aborted by queued timeout");
        waitTask.IsCompleted.Should().BeFalse();
        hostConn.CountPacket(Packets.Server_Chat).Should().BeGreaterThan(chatBefore);

        // Time commands work again after queued timeout cleanup
        int cmdsAfter = server.commands.SentCmds;
        server.commands.Send(CommandType.MapTimeSpeed, 0, 0, [1], sourcePlayer: host);
        server.commands.SentCmds.Should().Be(cmdsAfter + 1);

        // When the normal join point's upload later arrives, it completes cleanly WITHOUT starting the cancelled post-Settle resync
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(51));
        server.worldData.CreatingJoinPoint.Should().BeFalse();
        waitTask.IsCompleted.Should().BeTrue();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        server.worldData.savedGame.Should().Equal([51, 2]);
    }

    // Seat 2 Fix 2 (MEDIUM): WaitingForClients 120s timeout drains a queued second Settle instead of dropping it
    [Test]
    public void WaitingForClientsTimeout_DrainsQueuedSecondSettle()
    {
        var (_, hostConn) = AddPlayer("Host", isHost: true);
        var (_, joinerConn) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        fakeNowMs = 10_000;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        long token1 = server.worldData.CurrentPostSettleSnapshotToken;

        fakeNowMs = 15_000;
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(12));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);

        // Second Settle arrives while Joiner is hung in WaitingForClients
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.IsPostSettleQueued.Should().BeTrue();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);

        // 120s timeout releases hung client AND immediately drains the queued second Settle into WaitingForSnapshot
        long timeoutAt = 15_000 + WorldData.ClientRejoinTimeoutMs;
        fakeNowMs = timeoutAt;
        int chatBefore = hostConn.CountPacket(Packets.Server_Chat);
        server.worldData.TickPostSettleResync(timeoutAt);

        hostConn.CountPacket(Packets.Server_Chat).Should().BeGreaterThan(chatBefore);
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);
        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.IsPostSettleQueued.Should().BeFalse();
        server.worldData.CurrentPostSettleSnapshotToken.Should().BeGreaterThan(token1);
        hostConn.SentCommands.Last(c => c.type == CommandType.CreateJoinPoint).data.Should().Equal(ByteWriter.GetBytes(true));

        // Second Settle completes cleanly
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(13));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForClients);
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
    }

    // Seat 2 Fix 4 (LOW): Transiently non-playing Host during TryDrainQueuedPostSettleResync retries on tick and expires cleanly at 90s
    [Test]
    public void QueuedPostSettle_TransientlyNonPlayingHost_RetriesOnTickAndExpiresAtTimeout()
    {
        var (_, hostConn) = AddPlayer("Host", isHost: true);
        var (_, joinerConn) = AddPlayer("Joiner");
        var hostState = new ServerPlayingState(hostConn);

        // Sub-case A: Host transiently leaves PlayingPlayers when normal join point ends, then returns before 90s
        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        fakeNowMs = 10_000;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        server.worldData.IsPostSettleQueued.Should().BeTrue();

        hostConn.ChangeState(ConnectionStateEnum.ServerBootstrap);
        server.worldData.EndJoinPointCreation();

        server.worldData.CreatingJoinPoint.Should().BeFalse();
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);
        server.worldData.IsPostSettleQueued.Should().BeTrue("must not drop queued post-Settle while Host is transiently non-playing");

        // Host returns to ServerPlaying -> TickPostSettleResync immediately drains into WaitingForSnapshot
        hostConn.ChangeState(ConnectionStateEnum.ServerPlaying);
        server.worldData.TickPostSettleResync(15_000);
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.WaitingForSnapshot);
        server.worldData.CreatingJoinPoint.Should().BeTrue();
        server.worldData.IsPostSettleQueued.Should().BeFalse();

        // Finish cleanly
        hostState.HandleWorldDataUpload(CreateWorldDataUploadPayload(21));
        new ServerPlayingState(joinerConn).HandleRejoin(new ByteReader(Array.Empty<byte>()));
        new ServerPlayingState(joinerConn).HandleWorldReady(new ByteReader(Array.Empty<byte>()));
        server.worldData.PostSettlePhase.Should().Be(PostSettleResyncPhase.Idle);

        // Sub-case B: Host stays non-playing past 90s -> queued flag expires cleanly with chat warning
        server.worldData.TryStartJoinPointCreation(force: true).Should().BeTrue();
        fakeNowMs = 200_000;
        hostState.HandleAutosaving(new ClientAutosavingPacket(JoinPointRequestReason.PostSettleResync));
        hostConn.ChangeState(ConnectionStateEnum.ServerBootstrap);
        server.worldData.EndJoinPointCreation();

        server.worldData.TickPostSettleResync(200_000 + WorldData.SnapshotTimeoutMs - 1);
        server.worldData.IsPostSettleQueued.Should().BeTrue();

        int chatBeforeExpire = joinerConn.CountPacket(Packets.Server_Chat);
        server.worldData.TickPostSettleResync(200_000 + WorldData.SnapshotTimeoutMs);
        server.worldData.IsPostSettleQueued.Should().BeFalse();
        server.worldData.IsPostSettleResyncActive.Should().BeFalse();
        joinerConn.CountPacket(Packets.Server_Chat).Should().BeGreaterThan(chatBeforeExpire);
    }
}
