using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

public enum PostSettleResyncPhase
{
    Idle,
    WaitingForSnapshot,
    WaitingForClients,
}

public static class SnapshotUploadGate
{
    public static bool ShouldSend(
        long generation,
        long currentGeneration,
        long postSettleSnapshotToken,
        bool hostOnlySnapshot,
        WorldData? localWorldData)
    {
        if (generation != currentGeneration)
            return false;

        if (localWorldData != null)
        {
            if (hostOnlySnapshot)
            {
                if (!localWorldData.IsWaitingForPostSettleSnapshot ||
                    localWorldData.CurrentPostSettleSnapshotToken != postSettleSnapshotToken)
                    return false;
            }
            else if (localWorldData.PostSettlePhase != PostSettleResyncPhase.Idle)
            {
                return false;
            }
        }

        return true;
    }
}

public class WorldData
{
    public const long SnapshotTimeoutMs = 90_000;
    public const long ClientRejoinTimeoutMs = 120_000;

    public int hostFactionId;
    public int spectatorFactionId;
    public byte[]? savedGame; // Compressed game save
    public byte[]? sessionData; // Compressed semi persistent data
    public Dictionary<int, byte[]> mapData = new(); // Map id to compressed map data

    public Dictionary<int, List<byte[]>> mapCmds = new(); // Map id to serialized cmds list
    public Dictionary<int, List<byte[]>>? tmpMapCmds;
    public int lastJoinPointAtTick = -1;

    public List<byte[]> syncInfos = new();

    public StandaloneWorldSnapshotState standaloneWorldSnapshot = new();
    public Dictionary<int, StandaloneMapSnapshotState> standaloneMapSnapshots = new();

    private TaskCompletionSource<WorldData>? dataSource;

    private PostSettleResyncPhase postSettlePhase = PostSettleResyncPhase.Idle;
    private readonly HashSet<int> awaitingRejoinPlayerIds = new();
    private readonly HashSet<int> awaitingReadyPlayerIds = new();
    private bool postSettleQueued;
    private long phaseStartedMs;

    private long postSettleSnapshotToken;
    private readonly ConcurrentQueue<long> localHostUploadTokens = new();

    public bool CreatingJoinPoint => tmpMapCmds != null;

    public PostSettleResyncPhase PostSettlePhase => postSettlePhase;
    public bool IsPostSettleQueued => postSettleQueued;
    public bool IsPostSettleResyncActive => postSettlePhase != PostSettleResyncPhase.Idle || postSettleQueued;
    public bool IsWaitingForPostSettleSnapshot => postSettlePhase == PostSettleResyncPhase.WaitingForSnapshot;
    public bool ShouldHoldGameTimerForPostSettleResync =>
        postSettlePhase == PostSettleResyncPhase.WaitingForClients &&
        (awaitingRejoinPlayerIds.Count > 0 || awaitingReadyPlayerIds.Count > 0);
    public bool IsPendingPostSettleResync(int playerId) =>
        postSettlePhase == PostSettleResyncPhase.WaitingForClients &&
        (awaitingRejoinPlayerIds.Contains(playerId) || awaitingReadyPlayerIds.Contains(playerId));
    internal IEnumerable<ServerPlayer> PendingPostSettleResyncPlayers =>
        Server.JoinedPlayers.Where(p => awaitingRejoinPlayerIds.Contains(p.id) || awaitingReadyPlayerIds.Contains(p.id));

    public bool UseHostPostSettleSnapshotToken { get; set; }
    public long CurrentPostSettleSnapshotToken => Volatile.Read(ref postSettleSnapshotToken);

    public void RecordLocalHostWorldUploadEnqueued(long snapshotToken)
    {
        if (UseHostPostSettleSnapshotToken)
            localHostUploadTokens.Enqueue(snapshotToken);
    }

    internal bool TryDequeueLocalHostWorldUploadToken(out long snapshotToken) =>
        localHostUploadTokens.TryDequeue(out snapshotToken);

    public MultiplayerServer Server { get; }

    public WorldData(MultiplayerServer server)
    {
        Server = server;
    }

    private int CurrentJoinPointTick => Server.IsStandaloneServer ? Server.gameTimer : Server.workTicks;

    public bool TryStartJoinPointCreation(bool force = false, ServerPlayer? sourcePlayer = null, bool hostOnlySnapshot = false)
    {
        if (IsPostSettleResyncActive)
        {
            ServerLog.Detail("Join point skipped: post-Settle resync active");
            return false;
        }

        return TryStartJoinPointCreationInternal(force, sourcePlayer, hostOnlySnapshot);
    }

    private bool TryStartJoinPointCreationInternal(bool force, ServerPlayer? sourcePlayer, bool hostOnlySnapshot)
    {
        int currentTick = CurrentJoinPointTick;

        if (!force && lastJoinPointAtTick >= 0 && currentTick - lastJoinPointAtTick < 30)
        {
            ServerLog.Detail($"Join point skipped: cooldown active at tick={currentTick}, last={lastJoinPointAtTick}, standalone={Server.IsStandaloneServer}");
            return false;
        }

        if (CreatingJoinPoint)
        {
            ServerLog.Detail("Join point skipped: already creating one");
            return false;
        }

        var issuingPlayer = sourcePlayer;
        if (Server.IsStandaloneServer && issuingPlayer == null)
        {
            issuingPlayer = Server.PlayingPlayers.FirstOrDefault(player => player.IsHost)
                ?? Server.PlayingPlayers.FirstOrDefault();

            if (issuingPlayer == null)
            {
                ServerLog.Detail("Join point skipped: no playing player available for standalone creation");
                return false;
            }
        }

        ServerLog.Detail($"Join point started at tick={currentTick}, force={force}, hostOnlySnapshot={hostOnlySnapshot}, standalone={Server.IsStandaloneServer}");
        Server.SendChat("Creating a join point...");

        Server.commands.Send(
            CommandType.CreateJoinPoint,
            ScheduledCommand.NoFaction,
            ScheduledCommand.Global,
            hostOnlySnapshot ? ByteWriter.GetBytes(true) : Array.Empty<byte>(),
            sourcePlayer: Server.IsStandaloneServer ? issuingPlayer : null
        );
        tmpMapCmds = new Dictionary<int, List<byte[]>>();
        dataSource = new TaskCompletionSource<WorldData>();

        return true;
    }

    public bool TryStartPostSettleResync(ServerPlayer requester, long nowMs)
    {
        if (Server.IsStandaloneServer || requester == null || !requester.IsHost || !Server.JoinedPlayers.Any(p => !p.IsHost))
            return false;

        Server.commands.PauseAll();

        if (postSettlePhase == PostSettleResyncPhase.WaitingForClients)
        {
            postSettleQueued = true;
            ServerLog.Detail("Post-Settle resync queued: waiting for active post-Settle client rejoins to finish");
            return true;
        }

        if (CreatingJoinPoint)
        {
            if (postSettlePhase == PostSettleResyncPhase.Idle && !postSettleQueued)
                phaseStartedMs = nowMs;
            postSettleQueued = true;
            ServerLog.Detail("Post-Settle resync queued: join point already in progress");
            return true;
        }

        postSettlePhase = PostSettleResyncPhase.WaitingForSnapshot;
        phaseStartedMs = nowMs;
        awaitingRejoinPlayerIds.Clear();
        awaitingReadyPlayerIds.Clear();
        long token = Interlocked.Increment(ref postSettleSnapshotToken);

        ServerLog.Log($"Post-Settle resync started by {requester.Username}: waiting for host snapshot (token={token})");
        if (!TryStartJoinPointCreationInternal(force: true, sourcePlayer: requester, hostOnlySnapshot: true))
        {
            postSettlePhase = PostSettleResyncPhase.Idle;
            return false;
        }

        return true;
    }

    public void EndJoinPointCreation()
    {
        int currentTick = CurrentJoinPointTick;
        ServerLog.Detail($"Join point completed at tick={currentTick}, standalone={Server.IsStandaloneServer}");
        mapCmds = tmpMapCmds!;
        tmpMapCmds = null;
        lastJoinPointAtTick = currentTick;

        if (Server.IsStandaloneServer && Server.persistence != null)
        {
            try
            {
                Server.persistence.WriteJoinPoint(this, currentTick);
            }
            catch (Exception e)
            {
                ServerLog.Error($"Failed to persist standalone join point at tick={currentTick}: {e}");
            }
        }

        if (postSettlePhase == PostSettleResyncPhase.WaitingForSnapshot)
        {
            syncInfos.Clear();

            awaitingRejoinPlayerIds.Clear();
            awaitingReadyPlayerIds.Clear();
            var playingNonHosts = Server.PlayingPlayers.Where(p => !p.IsHost).ToList();
            foreach (var player in playingNonHosts)
                awaitingRejoinPlayerIds.Add(player.id);

            foreach (var player in Server.JoinedPlayers)
            {
                if (!player.IsHost && player.conn.State == ConnectionStateEnum.ServerLoading)
                    awaitingReadyPlayerIds.Add(player.id);
            }

            if (awaitingRejoinPlayerIds.Count == 0 && awaitingReadyPlayerIds.Count == 0)
            {
                postSettleQueued = false;
                postSettlePhase = PostSettleResyncPhase.Idle;
                ServerLog.Log("Post-Settle resync completed immediately: no non-host players remain");
            }
            else
            {
                postSettlePhase = PostSettleResyncPhase.WaitingForClients;
                phaseStartedMs = Server.ElapsedMs;
                ServerLog.Log($"Post-Settle snapshot received; requesting rejoin from {playingNonHosts.Count} playing client(s), waiting on {awaitingRejoinPlayerIds.Count + awaitingReadyPlayerIds.Count} client(s)");
            }

            var postSettleSource = dataSource;
            dataSource = null;
            postSettleSource?.SetResult(this);

            if (postSettlePhase == PostSettleResyncPhase.WaitingForClients)
            {
                foreach (var player in playingNonHosts)
                {
                    if (player.IsPlaying)
                        player.SendPacket(new ServerRequestRejoinPacket());
                }
            }

            return;
        }

        var source = dataSource;
        dataSource = null;
        source!.SetResult(this);

        TryDrainQueuedPostSettleResync(Server.ElapsedMs);
    }

    public void AbortJoinPointCreation()
    {
        postSettleQueued = false;
        postSettlePhase = PostSettleResyncPhase.Idle;
        phaseStartedMs = 0;
        awaitingRejoinPlayerIds.Clear();
        awaitingReadyPlayerIds.Clear();

        if (!CreatingJoinPoint)
            return;

        tmpMapCmds = null;
        var source = dataSource;
        dataSource = null;
        source?.SetResult(this);
    }

    public void OnPostSettlePlayerRejoinRequested(int playerId)
    {
        if (postSettlePhase != PostSettleResyncPhase.WaitingForClients)
            return;

        if (awaitingRejoinPlayerIds.Remove(playerId))
        {
            awaitingReadyPlayerIds.Add(playerId);
            ServerLog.Detail($"Post-Settle resync: player {playerId} started rejoin ({awaitingRejoinPlayerIds.Count} awaiting rejoin, {awaitingReadyPlayerIds.Count} awaiting ready)");
        }
    }

    public void OnPostSettlePlayerReady(int playerId)
    {
        if (postSettlePhase != PostSettleResyncPhase.WaitingForClients)
            return;

        // Ignore stale in-flight Client_WorldReady while the player has not yet sent Client_RequestRejoin.
        if (!awaitingReadyPlayerIds.Remove(playerId))
            return;

        int remaining = awaitingRejoinPlayerIds.Count + awaitingReadyPlayerIds.Count;
        ServerLog.Detail($"Post-Settle resync: player {playerId} ready ({remaining} remaining)");
        if (remaining == 0)
        {
            postSettlePhase = PostSettleResyncPhase.Idle;
            phaseStartedMs = 0;
            ServerLog.Log("Post-Settle resync completed: all clients ready");
            TryDrainQueuedPostSettleResync(Server.ElapsedMs);
        }
    }

    public void OnPostSettlePlayerDisconnected(ServerPlayer player)
    {
        if (player == null)
            return;

        if (player.IsHost)
        {
            postSettleQueued = false;
            postSettlePhase = PostSettleResyncPhase.Idle;
            phaseStartedMs = 0;
            awaitingRejoinPlayerIds.Clear();
            awaitingReadyPlayerIds.Clear();
            return;
        }

        if (postSettleQueued && !Server.JoinedPlayers.Any(p => !p.IsHost))
        {
            postSettleQueued = false;
            if (postSettlePhase == PostSettleResyncPhase.Idle)
                phaseStartedMs = 0;
        }

        bool removed = awaitingRejoinPlayerIds.Remove(player.id) | awaitingReadyPlayerIds.Remove(player.id);
        if (removed &&
            postSettlePhase == PostSettleResyncPhase.WaitingForClients &&
            awaitingRejoinPlayerIds.Count == 0 &&
            awaitingReadyPlayerIds.Count == 0)
        {
            postSettlePhase = PostSettleResyncPhase.Idle;
            phaseStartedMs = 0;
            ServerLog.Log("Post-Settle resync completed: no pending clients remain");
            TryDrainQueuedPostSettleResync(Server.ElapsedMs);
        }
    }

    public void TickPostSettleResync(long nowMs)
    {
        if (postSettlePhase == PostSettleResyncPhase.Idle)
        {
            if (!postSettleQueued)
                return;

            if (!CreatingJoinPoint)
            {
                TryDrainQueuedPostSettleResync(nowMs);
                if (!postSettleQueued || postSettlePhase != PostSettleResyncPhase.Idle)
                    return;
            }

            long queuedElapsed = nowMs - phaseStartedMs;
            if (queuedElapsed >= SnapshotTimeoutMs)
            {
                ServerLog.Log($"Queued post-Settle resync timed out after {queuedElapsed}ms (creatingJoinPoint={CreatingJoinPoint}); clearing queued flag");
                postSettleQueued = false;
                phaseStartedMs = 0;
                Server.SendChat("Queued post-Settle resync timed out.");
            }
            return;
        }

        long elapsed = nowMs - phaseStartedMs;
        if (postSettlePhase == PostSettleResyncPhase.WaitingForSnapshot)
        {
            if (elapsed >= SnapshotTimeoutMs)
            {
                ServerLog.Log($"Post-Settle resync timed out waiting for host snapshot after {elapsed}ms; aborting");
                AbortJoinPointCreation();
                Server.SendChat("Post-Settle resync timed out waiting for host snapshot.");
            }
        }
        else if (postSettlePhase == PostSettleResyncPhase.WaitingForClients)
        {
            if (elapsed >= ClientRejoinTimeoutMs)
            {
                int remaining = awaitingRejoinPlayerIds.Count + awaitingReadyPlayerIds.Count;
                ServerLog.Log($"Post-Settle resync timed out waiting for {remaining} client(s) after {elapsed}ms; releasing hold");
                awaitingRejoinPlayerIds.Clear();
                awaitingReadyPlayerIds.Clear();
                postSettlePhase = PostSettleResyncPhase.Idle;
                phaseStartedMs = 0;
                if (CreatingJoinPoint)
                {
                    bool keepQueued = postSettleQueued;
                    AbortJoinPointCreation();
                    postSettleQueued = keepQueued;
                }
                Server.SendChat("Post-Settle resync timed out waiting for clients to rejoin.");
                TryDrainQueuedPostSettleResync(nowMs);
            }
        }
    }

    private void TryDrainQueuedPostSettleResync(long nowMs)
    {
        if (!postSettleQueued)
            return;

        if (!Server.JoinedPlayers.Any(p => !p.IsHost))
        {
            postSettleQueued = false;
            phaseStartedMs = 0;
            return;
        }

        var host = Server.PlayingPlayers.FirstOrDefault(p => p.IsHost);
        if (host == null)
        {
            if (phaseStartedMs == 0)
                phaseStartedMs = nowMs;
            return;
        }

        postSettleQueued = false;
        phaseStartedMs = 0;
        TryStartPostSettleResync(host, nowMs);
    }

    public Task<WorldData> WaitJoinPoint()
    {
        return dataSource?.Task ?? Task.FromResult(this);
    }

    public bool TryAcceptStandaloneWorldSnapshot(ServerPlayer player, int tick, byte[] worldSnapshot,
        byte[] sessionSnapshot, byte[] expectedHash)
    {
        if (tick < standaloneWorldSnapshot.tick)
            return false;

        var actualHash = ComputeHash(worldSnapshot, sessionSnapshot);
        if (expectedHash.Length > 0 && !actualHash.AsSpan().SequenceEqual(expectedHash))
            return false;

        savedGame = worldSnapshot;
        sessionData = sessionSnapshot;
        standaloneWorldSnapshot = new StandaloneWorldSnapshotState
        {
            tick = tick,
            producerPlayerId = player.id,
            producerUsername = player.Username,
            sha256Hash = actualHash
        };

        // Persist to disk
        Server.persistence?.WriteWorldSnapshot(worldSnapshot, sessionSnapshot, tick);

        return true;
    }

    public bool TryAcceptStandaloneMapSnapshot(ServerPlayer player, int mapId, int tick,
        byte[] mapSnapshot, byte[] expectedHash)
    {
        if (mapId < 0)
            return false;

        var snapshotState = standaloneMapSnapshots.GetOrAddNew(mapId);
        if (tick < snapshotState.tick)
            return false;

        var actualHash = ComputeHash(mapSnapshot);
        if (expectedHash.Length > 0 && !actualHash.AsSpan().SequenceEqual(expectedHash))
            return false;

        mapData[mapId] = mapSnapshot;
        snapshotState.tick = tick;
        snapshotState.producerPlayerId = player.id;
        snapshotState.producerUsername = player.Username;
        snapshotState.sha256Hash = actualHash;
        standaloneMapSnapshots[mapId] = snapshotState;

        // Persist to disk
        Server.persistence?.WriteMapSnapshot(mapId, mapSnapshot);

        return true;
    }

    private static byte[] ComputeHash(params byte[][] payloads)
    {
        using var hasher = SHA256.Create();
        foreach (var payload in payloads)
        {
            hasher.TransformBlock(payload, 0, payload.Length, null, 0);
        }

        hasher.TransformFinalBlock([], 0, 0);
        return hasher.Hash;
    }
}

public struct StandaloneWorldSnapshotState
{
    public StandaloneWorldSnapshotState() { }
    public int tick;
    public int producerPlayerId;
    public string producerUsername = "";
    public byte[] sha256Hash = Array.Empty<byte>();
}

public struct StandaloneMapSnapshotState
{
    public StandaloneMapSnapshotState() { }
    public int tick;
    public int producerPlayerId;
    public string producerUsername = "";
    public byte[] sha256Hash = Array.Empty<byte>();
}
