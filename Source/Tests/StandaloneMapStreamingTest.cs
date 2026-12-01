using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;

namespace Tests;

[TestFixture]
public class StandaloneMapStreamingTest
{
    private MultiplayerServer server = null!;
    private int nextPlayerId;

    [SetUp]
    public void SetUp()
    {
        server = MultiplayerServer.instance = new MultiplayerServer(new ServerSettings
        {
            gameName = "Test",
            direct = false,
            lan = false
        })
        {
            IsStandaloneServer = true,
        };
        nextPlayerId = 1;
    }

    [TearDown]
    public void TearDown()
    {
        MultiplayerServer.instance = null;
    }

    private (ServerPlayer player, RecordingConnection conn) AddPlayer(string username, int currentMapId, bool hasReportedCurrentMap = true)
    {
        var conn = new RecordingConnection(username);
        var player = new ServerPlayer(nextPlayerId++, conn)
        {
            currentMapId = currentMapId,
            hasReportedCurrentMap = hasReportedCurrentMap,
        };
        conn.serverPlayer = player;
        conn.ChangeState(ConnectionStateEnum.ServerPlaying);
        server.playerManager.Players.Add(player);
        return (player, conn);
    }

    [Test]
    public void StandaloneStreamingDisabled_KeepsBroadcastBehavior()
    {
        server.worldData.mapData[1] = [1, 2, 3];
        var (playerOnMap, connOnMap) = AddPlayer("map1", 1);
        var (_, connOtherMap) = AddPlayer("map2", 2);

        server.commands.Send(CommandType.Designator, 0, 1, [], sourcePlayer: playerOnMap);

        Assert.That(connOnMap.SentPackets, Does.Contain(Packets.Server_Command));
        Assert.That(connOtherMap.SentPackets, Does.Contain(Packets.Server_Command));
    }

    [Test]
    public void NonStandaloneServer_KeepsBroadcastBehavior()
    {
        server.IsStandaloneServer = false;
        server.worldData.mapData[1] = [1, 2, 3];
        var (playerOnMap, connOnMap) = AddPlayer("map1", 1);
        var (_, connOtherMap) = AddPlayer("map2", 2);

        server.commands.Send(CommandType.Designator, 0, 1, [], sourcePlayer: playerOnMap);

        Assert.That(connOnMap.SentPackets, Does.Contain(Packets.Server_Command));
        Assert.That(connOtherMap.SentPackets, Does.Contain(Packets.Server_Command));
    }

    [Test]
    public void StandaloneStreamingDisabled_BroadcastsEvenWithWorldViewer()
    {
        server.worldData.mapData[1] = [1, 2, 3];
        var (playerOnMap, connOnMap) = AddPlayer("map1", 1);
        var (_, connWorldMap) = AddPlayer("world", -2);
        var (_, connOtherMap) = AddPlayer("map2", 2);

        server.commands.Send(CommandType.Designator, 0, 1, [], sourcePlayer: playerOnMap);

        Assert.That(connOnMap.SentPackets, Does.Contain(Packets.Server_Command));
        Assert.That(connWorldMap.SentPackets, Does.Contain(Packets.Server_Command));
        Assert.That(connOtherMap.SentPackets, Does.Contain(Packets.Server_Command));
    }

    [Test]
    public void InitialPlayerCountMapReport_DoesNotSendMapResponse()
    {
        server.worldData.mapData[5] = [9, 9, 9];
        server.worldData.mapCmds[5] = [ScheduledCommand.Serialize(new ScheduledCommand(CommandType.Designator, 10, 0, 5, 1, []))];
        var (player, conn) = AddPlayer("player", -1, hasReportedCurrentMap: false);

        var state = player.conn.GetState<ServerPlayingState>()!;
        state.HandleClientCommand(new ClientCommandPacket(
            CommandType.PlayerCount,
            ScheduledCommand.Global,
            ByteWriter.GetBytes(-1, 5)
        ));

        Assert.That(player.currentMapId, Is.EqualTo(5));
        Assert.That(player.hasReportedCurrentMap, Is.True);
        Assert.That(conn.SentPackets, Does.Not.Contain(Packets.Server_MapResponse));
    }

    [Test]
    public void WorldToMapTransition_DoesNotSendMapResponse()
    {
        server.worldData.mapData[5] = [9, 9, 9];
        server.worldData.mapCmds[5] = [ScheduledCommand.Serialize(new ScheduledCommand(CommandType.Designator, 10, 0, 5, 1, []))];
        var (player, conn) = AddPlayer("player", -2);

        var state = player.conn.GetState<ServerPlayingState>()!;
        state.HandleClientCommand(new ClientCommandPacket(
            CommandType.PlayerCount,
            ScheduledCommand.Global,
            ByteWriter.GetBytes(-2, 5)
        ));

        Assert.That(player.currentMapId, Is.EqualTo(5));
        Assert.That(conn.SentPackets, Does.Not.Contain(Packets.Server_MapResponse));
    }

    [Test]
    public void MapToMapTransition_DoesNotSendMapResponseWhenStreamingDisabled()
    {
        server.worldData.mapData[5] = [9, 9, 9];
        server.worldData.mapCmds[5] = [ScheduledCommand.Serialize(new ScheduledCommand(CommandType.Designator, 10, 0, 5, 1, []))];
        var (player, conn) = AddPlayer("player", 3);

        var state = player.conn.GetState<ServerPlayingState>()!;
        state.HandleClientCommand(new ClientCommandPacket(
            CommandType.PlayerCount,
            ScheduledCommand.Global,
            ByteWriter.GetBytes(3, 5)
        ));

        Assert.That(player.currentMapId, Is.EqualTo(5));
        Assert.That(conn.SentPackets, Does.Not.Contain(Packets.Server_MapResponse));
    }

    [Test]
    public void HandleDebug_IgnoredWhenDevModeDisabled()
    {
        server.gameTimer = 123;
        server.startingTimer = 5;
        server.worldData.mapCmds[1] = [[1]];
        var (player, conn) = AddPlayer("player", 1);

        var state = player.conn.GetState<ServerPlayingState>()!;
        state.HandleDebug(new ClientDebugPacket());

        Assert.That(server.gameTimer, Is.EqualTo(123));
        Assert.That(server.worldData.mapCmds[1], Has.Count.EqualTo(1));
        Assert.That(conn.SentPackets, Does.Not.Contain(Packets.Server_Debug));
    }

    [Test]
    public void HandleDebug_AllowsPlayersWhenDevModeEnabled()
    {
        server.settings.debugMode = true;
        server.settings.devModeScope = DevModeScope.Everyone;
        server.gameTimer = 123;
        server.startingTimer = 5;
        server.worldData.mapCmds[1] = [[1]];
        var (player, conn) = AddPlayer("player", 1);

        var state = player.conn.GetState<ServerPlayingState>()!;
        state.HandleDebug(new ClientDebugPacket());

        Assert.That(server.gameTimer, Is.EqualTo(5));
        Assert.That(server.worldData.mapCmds, Is.Empty);
        Assert.That(conn.SentPackets, Does.Contain(Packets.Server_Debug));
    }

    [Test]
    public void NonStandaloneCommands_StoreInUnifiedGlobalBucketInArrivalOrder()
    {
        server.IsStandaloneServer = false;
        var (p1, _) = AddPlayer("p1", 0);
        server.gameTimer = 100;

        server.commands.Send(CommandType.Designator, 0, 0, [1], sourcePlayer: p1);
        server.commands.Send(CommandType.PlayerCount, 0, ScheduledCommand.Global, [2], sourcePlayer: p1);
        server.commands.Send(CommandType.Designator, 0, 1, [3], sourcePlayer: p1);

        Assert.That(server.worldData.mapCmds.ContainsKey(0), Is.False);
        Assert.That(server.worldData.mapCmds.ContainsKey(1), Is.False);
        Assert.That(server.worldData.mapCmds[ScheduledCommand.Global], Has.Count.EqualTo(3));

        var cmds = server.worldData.mapCmds[ScheduledCommand.Global]
            .Select(raw => ScheduledCommand.Deserialize(new ByteReader(raw)))
            .ToList();
        Assert.That(cmds.Select(c => c.mapId), Is.EqualTo(new[] { 0, ScheduledCommand.Global, 1 }));
    }

    [Test]
    public void HandleRejoin_ResetsPlayerMapAndTimeVotesBeforeLoading()
    {
        server.IsStandaloneServer = false;
        server.worldData.savedGame = [1];
        server.worldData.sessionData = [2];
        var (player, conn) = AddPlayer("rejoiner", 3, hasReportedCurrentMap: true);
        player.status = PlayerStatus.Desynced;

        var state = player.conn.GetState<ServerPlayingState>()!;
        state.HandleRejoin(new ByteReader([]));

        Assert.That(player.currentMapId, Is.EqualTo(-1));
        Assert.That(player.hasReportedCurrentMap, Is.False);
        Assert.That(player.status, Is.EqualTo(PlayerStatus.Simulating));
        Assert.That(server.worldData.mapCmds[ScheduledCommand.Global], Has.Count.EqualTo(1));
    }
}
