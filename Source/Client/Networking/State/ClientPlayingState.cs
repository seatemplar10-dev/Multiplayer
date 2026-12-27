using System;
using System.Collections.Generic;
using System.Linq;
using Ionic.Zlib;
using Multiplayer.Client.Desyncs;
using Multiplayer.Client.Saving;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Client
{
    [PacketHandlerClass(inheritHandlers: true)]
    public class ClientPlayingState(ConnectionBase connection) : ClientBaseState(connection)
    {
        [TypedPacketHandler]
        public void HandleCommand(ServerCommandPacket packet)
        {
            Session.ScheduleCommand(packet.ToCommand());
            Multiplayer.session.receivedCmds++;
            Multiplayer.session.ProcessTimeControl();
        }

        [TypedPacketHandler]
        public void HandlePlayerList(ServerPlayerListPacket packet)
        {
            if (packet.action == PlayerListAction.Add)
            {
                foreach (var info in packet.players)
                {
                    if (!Multiplayer.session.players.Any(p => p.id == info.id || p.username == info.username))
                    {
                        ServerLog.Log($"PlayerList: Adding player {info.id}:{info.username}");
                        Multiplayer.session.players.Add(PlayerInfo.FromNet(info));
                    }
                    else
                    {
                        ServerLog.Error($"PlayerList: Adding player {info.id}:{info.username} - player already exists");
                    }
                }
            }
            else if (packet.action == PlayerListAction.Remove)
            {
                ServerLog.Log($"PlayerList: Removing player with id {packet.playerId}");
                var matches = Multiplayer.session.players.RemoveAll(p => p.id == packet.playerId);
                if (matches > 1)
                {
                    ServerLog.Error($"PlayerList: Removing player with id {packet.playerId} -- occurred {matches} times. This should not happen");
                }
            }
            else if (packet.action == PlayerListAction.List)
            {
                ServerLog.Log($"PlayerList: Received player list with {packet.players.Length} entries");

                Multiplayer.session.players.Clear();
                foreach (var info in packet.players)
                {
                    ServerLog.Log($"PlayerList: Adding player from list {info.id}:{info.username}");
                    Multiplayer.session.players.Add(PlayerInfo.FromNet(info));
                }
            }
            else if (packet.action == PlayerListAction.Latencies)
            {
                foreach (var latency in packet.latencies)
                {
                    var player = Multiplayer.session.GetPlayerInfo(latency.playerId);
                    if (player == null)
                    {
                        ServerLog.Log($"PlayerList: Received latency info for unknown player with id {latency.playerId}");
                        continue;
                    }
                    player.latency = latency.latency;
                    player.ticksBehind = latency.ticksBehind;
                    player.simulating = latency.simulating;
                    player.frameTime = latency.frameTime;
                }
            }
            else if (packet.action == PlayerListAction.Status)
            {
                var player = Multiplayer.session.GetPlayerInfo(packet.playerId);
                if (player == null)
                {
                    ServerLog.Log($"PlayerList: Received player status ({packet.status}) for unknown player with id {packet.playerId}");
                }
                else
                {
                    player.status = packet.status;
                }
            }
        }

        [TypedPacketHandler]
        public void HandleChat(ServerChatPacket packet) => Multiplayer.session.AddMsg(packet.msg, rawMessage: packet.rawMessage);

        [TypedPacketHandler]
        public void HandleCursor(ServerCursorPacket packet)
        {
            var player = Multiplayer.session.GetPlayerInfo(packet.playerId);
            if (player == null) return;

            var data = packet.data;
            if (data.seq < player.cursorSeq && player.cursorSeq - data.seq < 128) return;

            player.map = data.map;
            if (data.map == byte.MaxValue) return;

            player.cursorSeq = data.seq;
            player.lastCursor = player.cursor;
            player.lastDelta = Multiplayer.clock.ElapsedMillisDouble() - player.updatedAt;
            player.cursor = new Vector3(data.x, 0, data.z);
            player.updatedAt = Multiplayer.clock.ElapsedMillisDouble();
            player.cursorIcon = data.icon;

            player.dragStart = data.HasDrag ? new Vector3(data.dragX, 0, data.dragZ) : PlayerInfo.Invalid;
        }

        [TypedPacketHandler]
        public void HandleSelected(ServerSelectedPacket packet)
        {
            var player = Multiplayer.session.GetPlayerInfo(packet.playerId);
            if (player == null) return;

            var data = packet.data;
            if (data.reset) player.selectedThings.Clear();

            foreach (var id in data.newlySelectedIds)
                player.selectedThings[id] = Time.realtimeSinceStartup;

            foreach (var id in data.unselectedIds)
                player.selectedThings.Remove(id);
        }

        [TypedPacketHandler]
        public void HandlePing(ServerPingLocPacket packet) => Session.locationPings.ReceivePing(packet);

        [PacketHandler(Packets.Server_MapResponse, allowFragmented: true)]
        public void HandleMapResponse(ByteReader data)
        {
            int mapId = data.ReadInt32();

            int mapCmdsLen = data.ReadInt32();
            List<ScheduledCommand> mapCmds = new List<ScheduledCommand>(mapCmdsLen);
            for (int j = 0; j < mapCmdsLen; j++)
                mapCmds.Add(ScheduledCommand.Deserialize(new ByteReader(data.ReadPrefixedBytes())));

            Session.dataSnapshot.MapCmds[mapId] = mapCmds;

            byte[] mapData = GZipStream.UncompressBuffer(data.ReadPrefixedBytes());
            Session.dataSnapshot.MapData[mapId] = mapData;

            OnMainThread.Enqueue(() =>
            {
                var mapsToLoad = Find.Maps.Select(m => m.uniqueID).Append(mapId).Distinct().ToList();
                Loader.ReloadGame(mapsToLoad, false, Multiplayer.game?.gameComp.asyncTime ?? false);
            });
        }

        [TypedPacketHandler]
        public void HandleNotification(ServerNotificationPacket packet)
        {
            var namedArgs = Array.ConvertAll(packet.args, s => (NamedArgument)s);
            var msg = packet.key.Translate(namedArgs);
            Messages.Message(msg, MessageTypeDefOf.SilentInput, false);
            ServerLog.Log($"Notification: {msg} ({packet.key}, {packet.args.Join(", ")})");
        }

        [TypedPacketHandler]
        public void HandleDesyncCheck(ServerSyncInfoPacket packet) =>
            Multiplayer.game?.sync.AddClientOpinionAndCheckDesync(ClientSyncOpinion.FromNet(packet.SyncOpinion));

        [TypedPacketHandler]
        public void HandleFreeze(ServerFreezePacket packet)
        {
            TickPatch.serverFrozen = packet.frozen;
            TickPatch.frozenAt = packet.gameTimer;
        }

        [TypedPacketHandler]
        public void HandleTraces(ServerTracesPacket packet)
        {
            if (packet.mode == ServerTracesPacket.Mode.Request)
            {
                DeferredStackTracing.TriggerFastBoost("desync trace request");
                var known = Multiplayer.game.sync.knownClientOpinions;
                var info = known.FirstOrDefault(b => b.startTick == packet.tick);
                // First line names the answering side: the report keeps the file name host_traces.txt, but since
                // PlayerManager.OnDesync asks the arbiter while it is Playing, the traces may be the arbiter's
                var side = Multiplayer.arbiterInstance ? "arbiter" : Multiplayer.LocalServer != null ? "host" : "client";
                var header = $"Traces from: {side} {Multiplayer.username} (opinion start tick {packet.tick}, trace {packet.diffAt})\n";

                // FIXES row 315: the reply (host_traces.txt in the other PC's zip) names this side's tracing state, with a
                // warning here when there is nothing to send (P2), and this side writes its thing lists of every map (P1)
                var traceHashes = info?.desyncStackTraceHashes.Count;
                var tracing = DesyncEvidence.TracingState(traceHashes);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var thingsFile = DesyncEvidence.WriteAllMapsFile(side, packet.tick, out int things, out long bytes);
                Log.Message($"[MP] desync thing list: {things} things, {watch.ElapsedMilliseconds} ms, {bytes} B");
                header += $"Tracing here: {tracing}\nThing lists here: {thingsFile}\n";
                if (traceHashes is null or 0)
                    Log.Warning($"Multiplayer: desync trace request for opinion tick {packet.tick} (player {packet.playerId}): " +
                                $"this {side} has no trace hashes to send ({tracing}); that player's desync report will " +
                                "have no trace comparison");
                Log.Message($"Multiplayer: desync thing lists of every map on this {side}: {thingsFile}");

                var response = header + (info?.GetFormattedStackTracesForRange(packet.diffAt) ??
                    $"Traces not available: no opinion with start tick {packet.tick} among the {known.Count} kept here" +
                    (known.Count > 0 ? $" (start ticks {known[0].startTick}..{known[known.Count - 1].startTick})" : ""));
                DesyncCollector.RememberSent(packet.tick, packet.playerId, response); // FIXES row 447
                Log.Message($"Multiplayer: desync trace request for opinion tick {packet.tick} (trace {packet.diffAt}, " +
                            $"player {packet.playerId}): " +
                            (info != null ? $"sending {info.desyncStackTraces.Count} traces" : "not available"));

                connection.Send(new ClientTracesPacket
                    {
                        playerId = packet.playerId,
                        rawTraces = GZipStream.CompressString(response),
                        rawJittedMethods = GZipStream.CompressString(JittedMethods.GetJittedMethodsString())
                    });
            }
            else if (packet.mode == ServerTracesPacket.Mode.Transfer)
            {
                var traces = GZipStream.UncompressString(packet.rawTraces);
                var jittedMethods = GZipStream.UncompressString(packet.rawJittedMethods);
                var hostInfo = new SaveableDesyncInfo.HostInfo(traces, jittedMethods);
                var window = Find.WindowStack.WindowOfType<DesyncedWindow>();
                var firstLine = traces.Split('\n')[0];
                Log.Message($"Multiplayer: desync traces received ({traces.Length} chars, \"{firstLine}\")" +
                            (window == null ? " but no desync window is open: not saved" : ""));
                window?.HandleHostDesyncInfo(hostInfo);
            }
        }

        // FIXES row 447: the desynced client's own traces; the host writes Desync-host-<tick>.zip from them
        [TypedPacketHandler]
        public void HandleDesyncTraces(ServerDesyncTracesPacket packet)
        {
            DeferredStackTracing.TriggerFastBoost("client desync traces");
            DesyncCollector.OnClientTraces(packet);
        }

        [TypedPacketHandler]
        public void HandleDebug(ServerDebugPacket _) => Rejoiner.DoRejoin();

        [TypedPacketHandler]
        public void HandleRequestRejoin(ServerRequestRejoinPacket _) => Rejoiner.DoRejoin();

        [TypedPacketHandler]
        public void HandleSetFaction(ServerSetFactionPacket packet)
        {
            var playerId = packet.playerId;
            var factionId = packet.factionId;
            // Row 407: the player may not be in the list yet (a join or list packet still to come). The server sets
            // ServerPlayer.FactionId before it broadcasts this packet, and every later PlayerList Add/List carries the
            // current factionId (PlayerInfo.FromNet), so the faction is not lost; do not throw and leave the game.
            var playerInfo = Session.GetPlayerInfo(playerId);
            if (playerInfo != null || LabOff.Row(407))
                playerInfo.factionId = factionId;
            else
                ServerLog.Log($"SetFaction: player {playerId} not in the player list yet, faction {factionId} comes with its list entry");

            if (Session.playerId == playerId)
            {
                Session.myFactionId = factionId;
                var targetFaction = Find.FactionManager?.GetById(factionId);
                if (targetFaction == null)
                {
                    ServerLog.Log($"SetFaction: faction {factionId} not present yet on local client; deferring faction switch until loaded");
                    return;
                }

                Multiplayer.game?.ChangeRealPlayerFaction(targetFaction);
                var faction = Multiplayer.RealPlayerFaction;
                if (!Multiplayer.IsReplay && Current.Game != null && Current.Game.currentMapIndex < 0
                    && faction != null && faction.IsPlayer && faction != Multiplayer.WorldComp?.spectatorFaction)
                    AsyncTime.WorldCurrentMapPin.RestoreViewAfterLoad(faction, Multiplayer.WorldComp?.spectatorFaction);
            }
        }
    }

}
