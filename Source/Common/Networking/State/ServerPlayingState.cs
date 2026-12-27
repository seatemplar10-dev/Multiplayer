using System.Collections.Generic;
using System.Linq;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common
{
    public class ServerPlayingState(ConnectionBase conn) : MpConnectionState(conn)
    {
        [PacketHandler(Packets.Client_WorldReady)]
        public void HandleWorldReady(ByteReader data)
        {
            Player.UpdateStatus(PlayerStatus.Playing);
            Server.worldData.OnPostSettlePlayerReady(Player.id);
        }

        [PacketHandler(Packets.Client_RequestRejoin)]
        public void HandleRejoin(ByteReader data)
        {
            Player.ResetTimeVotes();
            Player.currentMapId = -1;
            Player.hasReportedCurrentMap = false;
            // FIXES row 438: a rejoin (Try resync) keeps Playing/Desynced otherwise; Simulating makes the hold count it until Client_WorldReady
            if ((!MultiplayerServer.rejoinHoldOff && !Player.IsHost && !Player.IsArbiter) ||
                (Player.IsArbiter && Server.worldData.IsPendingPostSettleResync(Player.id)))
                Player.UpdateStatus(PlayerStatus.Simulating);
            Server.worldData.OnPostSettlePlayerRejoinRequested(Player.id);
            connection.ChangeState(ConnectionStateEnum.ServerLoading);
        }

        [TypedPacketHandler]
        public void HandleDesynced(ClientDesyncedPacket packet) =>
            Server.playerManager.OnDesync(Player, packet.tick, packet.diffAt);

        [TypedPacketHandler]
        public void HandleTraces(ClientTracesPacket packet)
        {
            // Answers come from the side PlayerManager.OnDesync asked: the host, or the arbiter while it is Playing
            if (!Player.IsHost && !Player.IsArbiter) return;
            Server.GetPlayer(packet.playerId)?.SendPacket(ServerTracesPacket.Transfer(packet.rawTraces, packet.rawJittedMethods));
        }

        // FIXES row 447: the desynced client's traces go to the host (the host player writes Desync-host-<tick>.zip)
        [TypedPacketHandler]
        public void HandleDesyncTraces(ClientDesyncTracesPacket packet)
        {
            if (Player.IsHost || Player.IsArbiter) return;
            var host = Server.PlayingPlayers.FirstOrDefault(p => p.IsHost);
            if (host == null || host == Player)
            {
                ServerLog.Log($"Desync traces from {Player.Username} (opinion tick {packet.tick}): no host to forward them to");
                return;
            }
            ServerLog.Log($"Desync traces from {Player.Username} (opinion tick {packet.tick}, {packet.rawTraces?.Length ?? 0} B) forwarded to {host.Username}");
            host.conn.SendFragmented(ServerDesyncTracesPacket.From(Player.id, Player.Username, packet).Serialize());
        }

        [TypedPacketHandler]
        public void HandleClientCommand(ClientCommandPacket packet)
        {
            int? mapToResync = null;

            if (packet.type == CommandType.PlayerCount)
            {
                ByteReader reader = new ByteReader(packet.data);
                var prevMapId = reader.ReadInt32();
                var newMapId = reader.ReadInt32();
                if (Player.currentMapId != prevMapId)
                    ServerLog.Error($"Inconsistent player {Player.Username} map. Last known map: {Player.currentMapId}, " +
                                    $"however received command with transition: {prevMapId} -> {newMapId}");
                Player.currentMapId = newMapId;
                Player.hasReportedCurrentMap = true;

                if (Server.CanUseStandaloneMapStreaming(newMapId))
                    mapToResync = newMapId;
            }

            // todo check if map id is valid for the player

            Server.commands.Send(packet.type, Player.FactionId, packet.mapId, packet.data, Player);

            if (mapToResync is int currentMapId)
                Server.SendMapResponse(Player, currentMapId);
        }

        public const int MaxChatMsgLength = 128;

        [TypedPacketHandler]
        public void HandleChat(ClientChatPacket packet)
        {
            Player.helpOnlyUsableCommands = packet.helpOnlyUsableCommands;

            string msg = packet.msg;
            msg = msg.Trim();

            if (msg.Length == 0) return;

            if (msg.Length > MaxChatMsgLength)
                msg = msg[..MaxChatMsgLength];

            if (msg[0] == '/')
            {
                var cmd = msg[1..];
                Server.HandleChatCommand(Player, cmd);
            }
            else
            {
                Server.SendChat($"{connection.username}: {msg}");
            }
        }

        [PacketHandler(Packets.Client_WorldDataUpload, allowFragmented: true)]
        public void HandleWorldDataUpload(ByteReader data)
        {
            bool hasHostUploadToken = false;
            long hostUploadToken = 0;
            if (!Server.IsStandaloneServer && Player.IsHost && Server.worldData.UseHostPostSettleSnapshotToken)
                hasHostUploadToken = Server.worldData.TryDequeueLocalHostWorldUploadToken(out hostUploadToken);

            // On standalone, accept from any playing client; during post-Settle resync, accept host only even when arbiter is playing; otherwise host/arbiter
            if (!Server.IsStandaloneServer)
            {
                if (Server.worldData.IsWaitingForPostSettleSnapshot)
                {
                    if (!Player.IsHost)
                    {
                        data.Seek(data.Length);
                        return;
                    }

                    if (Server.worldData.UseHostPostSettleSnapshotToken &&
                        (!hasHostUploadToken || hostUploadToken != Server.worldData.CurrentPostSettleSnapshotToken))
                    {
                        ServerLog.Log($"Ignoring stale host world data upload while waiting for post-Settle snapshot (gotToken={(hasHostUploadToken ? hostUploadToken : -1)}, expected={Server.worldData.CurrentPostSettleSnapshotToken})");
                        data.Seek(data.Length);
                        return;
                    }
                }
                else if (Server.worldData.PostSettlePhase == PostSettleResyncPhase.WaitingForClients)
                {
                    ServerLog.Log($"Ignoring world data upload from {Player.Username} while waiting for post-Settle clients to rejoin");
                    data.Seek(data.Length);
                    return;
                }
                else if (Server.ArbiterPlaying ? !Player.IsArbiter : !Player.IsHost)
                {
                    data.Seek(data.Length);
                    return;
                }
                else if (Player.IsHost && Server.worldData.UseHostPostSettleSnapshotToken && hasHostUploadToken && hostUploadToken > 0)
                {
                    ServerLog.Log($"Ignoring expired post-Settle host upload (token={hostUploadToken}) after resync returned to Idle");
                    data.Seek(data.Length);
                    return;
                }
            }

            ServerLog.Detail($"Got world upload {data.Left}");

            Server.worldData.mapData = new Dictionary<int, byte[]>();

            int maps = data.ReadInt32();
            for (int i = 0; i < maps; i++)
            {
                int mapId = data.ReadInt32();
                Server.worldData.mapData[mapId] = data.ReadPrefixedBytes();
            }

            Server.worldData.savedGame = data.ReadPrefixedBytes();
            Server.worldData.sessionData = data.ReadPrefixedBytes();

            if (Server.worldData.CreatingJoinPoint)
                Server.worldData.EndJoinPointCreation();
        }

        [TypedPacketHandler]
        public void HandleStandaloneWorldSnapshot(ClientStandaloneWorldSnapshotPacket packet)
        {
            if (!Server.IsStandaloneServer)
                return;

            if (!Player.IsPlaying)
                return;

            var accepted = Server.worldData.TryAcceptStandaloneWorldSnapshot(Player, packet.tick,
                packet.worldData, packet.sessionData, packet.sha256Hash);

            if (accepted)
            {
                ServerLog.Detail(
                    $"Accepted standalone world snapshot tick={packet.tick} from {Player.Username}");
            }
            else
            {
                ServerLog.Detail(
                    $"Rejected standalone world snapshot tick={packet.tick} from {Player.Username}");
            }
        }

        [TypedPacketHandler]
        public void HandleStandaloneMapSnapshot(ClientStandaloneMapSnapshotPacket packet)
        {
            if (!Server.IsStandaloneServer)
                return;

            if (!Player.IsPlaying)
                return;

            var accepted = Server.worldData.TryAcceptStandaloneMapSnapshot(Player, packet.mapId, packet.tick,
                packet.mapData, packet.sha256Hash);

            if (accepted)
            {
                ServerLog.Detail(
                    $"Accepted standalone map snapshot map={packet.mapId} tick={packet.tick} from {Player.Username}");
            }
            else
            {
                ServerLog.Detail(
                    $"Rejected standalone map snapshot map={packet.mapId} tick={packet.tick} from {Player.Username}");
            }
        }

        [TypedPacketHandler]
        public void HandleCursor(ClientCursorPacket clientPacket)
        {
            if (Player.lastCursorTick == Server.NetTimer) return; // policy
            Player.lastCursorTick = Server.NetTimer;

            var serverPacket = new ServerCursorPacket(Player.id, clientPacket);
            Server.SendToIngame(serverPacket, reliable: false, excluding: Player);
        }

        [TypedPacketHandler]
        public void HandleSelected(ClientSelectedPacket packet) =>
            Server.SendToPlaying(new ServerSelectedPacket(Player.id, packet), excluding: Player);

        [TypedPacketHandler]
        public void HandlePing(ClientPingLocPacket packet) =>
            Server.SendToPlaying(new ServerPingLocPacket(Player.id, packet));

        [TypedPacketHandler]
        public void HandleClientKeepAlive(ClientKeepAlivePacket packet)
        {
            Player.ticksBehind = packet.ticksBehind;
            Player.ticksBehindReceivedAt = Server.gameTimer;
            Player.simulating = packet.simulating;
            Player.keepAliveAt = Server.NetTimer;

            if (Player.IsHost)
                Server.workTicks = packet.workTicks;

            var idMatched = Player.keepAliveId == packet.id;
            connection.OnKeepAliveArrived(idMatched);
            if (idMatched) Player.keepAliveId++;
        }

        [TypedPacketHandler]
        public void HandleDesyncCheck(ClientSyncInfoPacket packet)
        {
            if (Server.worldData.IsPostSettleResyncActive) return;

            var arbiter = Server.ArbiterPlaying;
            if (arbiter ? !Player.IsArbiter : !Player.IsHost) return; // policy

            // Keep at most 10 sync infos
            Server.worldData.syncInfos.Add(packet.rawSyncOpinion);
            if (Server.worldData.syncInfos.Count > 10)
                Server.worldData.syncInfos.RemoveAt(0);

            foreach (var p in Server.PlayingPlayers.Where(p => !p.IsArbiter && (arbiter || !p.IsHost)))
                p.conn.SendFragmented(new ServerSyncInfoPacket { rawSyncOpinion = packet.rawSyncOpinion }.Serialize());
        }

        [TypedPacketHandler]
        public void HandleFreeze(ClientFreezePacket packet)
        {
            Player.frozen = packet.freeze;

            if (!packet.freeze)
                Player.unfrozenAt = Server.NetTimer;
        }

        [TypedPacketHandler]
        public void HandleAutosaving(ClientAutosavingPacket packet)
        {
            if (packet.reason == JoinPointRequestReason.PostSettleResync)
            {
                ServerLog.Detail(
                    $"Received Client_Autosaving from {Player.Username}, standalone={Server.IsStandaloneServer}, " +
                    $"isHost={Player.IsHost}, reason={packet.reason}");
                Server.worldData.TryStartPostSettleResync(Player, Server.ElapsedMs);
                return;
            }

            var forceJoinPoint = packet.reason == JoinPointRequestReason.Save;

            ServerLog.Detail(
                $"Received Client_Autosaving from {Player.Username}, standalone={Server.IsStandaloneServer}, " +
                $"isHost={Player.IsHost}, reason={packet.reason}, force={forceJoinPoint}");

            // On standalone, any playing client can trigger a join point (always, regardless of settings)
            // On hosted, only the host can trigger and only if the Autosave flag is set
            if (Server.IsStandaloneServer ||
                (Player.IsHost && (forceJoinPoint || Server.settings.autoJoinPoint.HasFlag(AutoJoinPointFlags.Autosave))))
                // 1.7 lab (FIXES row 41): a host Save request always makes a join point - the hosted autosave no longer saves
                // on the host alone, it is written from the join point snapshot, so every instance saves at the same tick
                Server.worldData.TryStartJoinPointCreation(forceJoinPoint, sourcePlayer: Player);
        }

        [TypedPacketHandler]
        public void HandleDebug(ClientDebugPacket _)
        {
            if (!Server.commands.CanUseDevMode(Player))
                return;

            Server.worldData.mapCmds.Clear();
            Server.gameTimer = Server.startingTimer;

            Server.SendToPlaying(new ServerDebugPacket());
        }

        [TypedPacketHandler]
        public void HandleSetFaction(ClientSetFactionPacket packet)
        {
            // todo restrict handling

            int playerId = packet.playerId;
            int factionId = packet.factionId;

            var player = Server.GetPlayer(playerId);
            if (player == null) return;
            if (player.FactionId == factionId) return;

            player.FactionId = factionId;
            Server.SendToPlaying(new ServerSetFactionPacket(playerId, factionId));
        }

        [TypedPacketHandler]
        public void HandleFrameTime(ClientFrameTimePacket packet) => Player.frameTime = packet.frameTime;
    }
}
