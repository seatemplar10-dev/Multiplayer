using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Multiplayer.Client.AsyncTime;
using Multiplayer.Client.Comp;
using Multiplayer.Client.Networking;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Client
{
    public static class HostUtil
    {
        // Host entry points:
        // - singleplayer save, server browser
        // - singleplayer save, ingame
        // - replay, server browser
        // - replay, ingame
        public static async ClientTask HostServer(ServerSettings settings, bool fromReplay)
        {
            Log.Message("Starting the server");

            CreateSession(settings);

            if (!fromReplay)
                SetupGameFromSingleplayer();

            // Server already pre-inited in HostWindow
            PrepareLocalServer(settings, fromReplay);

            var serverConn = CreateLocalClient(settings);
            PrepareGame();
            SetGameState(settings);

            Multiplayer.session.dataSnapshot = await CreateGameData();

            MakeHostOnServer(serverConn);

            // todo handle sending cmds for hosting from loaded replay?
            SaveLoad.SendGameData(Multiplayer.session.dataSnapshot, false);

            StartLocalServer();
        }

        private static void CreateSession(ServerSettings settings) =>
            Multiplayer.session = new MultiplayerSession
            {
                myFactionId = Faction.OfPlayer.loadID,
                gameName = settings.gameName,
                dataSnapshot = Multiplayer.session?.dataSnapshot // This is the case when hosting from a replay
            };

        private static void PrepareLocalServer(ServerSettings settings, bool fromReplay)
        {
            var localServer = Multiplayer.LocalServer;
            MultiplayerServer.instance = Multiplayer.LocalServer;

            localServer.hostUsername = Multiplayer.username;
            localServer.worldData.hostFactionId = Faction.OfPlayer.loadID;
            localServer.worldData.spectatorFactionId = Multiplayer.WorldComp.spectatorFaction.loadID;
            localServer.worldData.UseHostPostSettleSnapshotToken = true;

            if (fromReplay)
            {
                localServer.gameTimer = TickPatch.Timer;
                localServer.startingTimer = TickPatch.Timer;
            }

            var initData = ClientJoiningState.CreateInitDataPacket(settings.syncConfigs);
            localServer.StartInitData().SetResult(ServerInitData.FromNet(initData));
        }

        private static void PrepareGame()
        {
            foreach (var tickable in TickPatch.AllTickables)
                tickable.Cmds.Clear();

            Multiplayer.game.ChangeRealPlayerFaction(Faction.OfPlayer);
            Multiplayer.session.ReapplyPrefs();

            Find.MainTabsRoot.EscapeCurrentTab(false);

            Multiplayer.session.AddMsg("If you are having any issues with the mod and would like some help resolving them, then please reach out to us on our Discord server:", false);
            Multiplayer.session.AddMsg(new ChatMsg_Url(Multiplayer.DiscordLink), false);
        }

        private static void SetGameState(ServerSettings settings)
        {
            Multiplayer.AsyncWorldTime.DesiredTimeSpeed = TimeSpeed.Paused;
            foreach (var map in Find.Maps)
                map.AsyncTime().DesiredTimeSpeed = TimeSpeed.Paused;

            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;

            Multiplayer.GameComp.asyncTime = settings.asyncTime;
            Multiplayer.GameComp.multifaction = settings.multifaction;
            Multiplayer.GameComp.debugMode = settings.debugMode;
            Multiplayer.GameComp.logDesyncTraces = settings.desyncTraces;
            Multiplayer.GameComp.pauseOnLetter = settings.pauseOnLetter;
            Multiplayer.GameComp.timeControl = settings.timeControl;
        }

        private static async Task<GameDataSnapshot> CreateGameData()
        {
            await LongEventTask.ContinueInLongEvent("MpSaving", false);
            return SaveLoad.CreateGameDataSnapshot(SaveLoad.SaveAndReload(), Multiplayer.GameComp.multifaction);
        }

        private static void SetupGameFromSingleplayer()
        {
            var worldComp = new MultiplayerWorldComp(Find.World);

            Multiplayer.game = new MultiplayerGame
            {
                gameComp = new MultiplayerGameComp(),
                asyncWorldTimeComp = new AsyncWorldTimeComp(Find.World) { worldTicks = Find.TickManager.TicksGame },
                worldComp = worldComp
            };

            Faction.OfPlayer.Name = $"{Multiplayer.username}'s faction";

            var spectator = AddNewFaction("Spectator", FactionDefOf.PlayerColony);
            spectator.hidden = true;
            spectator.SetRelation(new FactionRelation(Faction.OfPlayer, FactionRelationKind.Neutral));
            worldComp.spectatorFaction = spectator;

            var playerFactionData = FactionWorldData.FromCurrent(Faction.OfPlayer.loadID);
            worldComp.factionData[Faction.OfPlayer.loadID] = playerFactionData;

            foreach (var faction in Find.FactionManager.AllFactions.Where(f => f.IsPlayer))
                if (faction != Faction.OfPlayer)
                {
                    var factionData = FactionWorldData.New(faction.loadID);
                    worldComp.factionData[faction.loadID] = factionData;

                    factionData.researchManager.progress = new(playerFactionData.researchManager.progress);
                    factionData.researchManager.techprints = new(playerFactionData.researchManager.techprints);
                    factionData.researchManager.anomalyKnowledge = new(playerFactionData.researchManager.anomalyKnowledge);
                    factionData.researchManager.currentAnomalyKnowledgeProjects = new(playerFactionData.researchManager.currentAnomalyKnowledgeProjects ?? Enumerable.Empty<ResearchManager.KnowledgeCategoryProject>());
                    factionData.researchManager.tabInfoVisibility = new();
                    if (playerFactionData.researchManager.tabInfoVisibility != null)
                    {
                        foreach (var (def, value) in playerFactionData.researchManager.tabInfoVisibility)
                            factionData.researchManager.tabInfoVisibility[def] = value;
                    }
                }

            foreach (FactionWorldData data in worldComp.factionData.Values)
                data.ReassignIds();

            // Heal any duplicate/negative Thing IDs (e.g. SP preset mods like PawnEditor colliding with MapGen Mineable rocks)
            // right before SaveAndReload() writes compressed maps and rebuilds ThingsById / sharedCrossRefs.
            DeduplicateThingIdsForHost();

            foreach (Map map in Find.Maps)
            {
                MapSetup.SetupMap(map, true);
            }
        }

        private sealed class HostThingRefComparer : IEqualityComparer<object>
        {
            public static readonly HostThingRefComparer Instance = new();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private static void DeduplicateThingIdsForHost()
        {
            if (Find.UniqueIDsManager == null) return;

            var seen = new HashSet<object>(HostThingRefComparer.Instance);
            var things = new List<Thing>();
            var entries = new List<EngineWallsCore.ThingIdEntry>();

            void CollectThing(Thing t)
            {
                if (t == null || !seen.Add(t)) return;

                if (t.def != null && t.def.HasThingIDNumber)
                {
                    int tier = t is Pawn ? 0
                        : (t is Mineable || t is Plant || t is Filth) ? 2
                        : 1;
                    entries.Add(new EngineWallsCore.ThingIdEntry(things.Count, t.thingIDNumber, tier));
                    things.Add(t);
                }

                if (t is IThingHolder holder)
                    CollectHolder(holder);
            }

            void CollectHolder(IThingHolder holder)
            {
                if (holder == null) return;
                if (holder is not Thing && !seen.Add(holder)) return;

                var direct = holder.GetDirectlyHeldThings();
                if (direct != null)
                {
                    for (int i = 0; i < direct.Count; i++)
                        CollectThing(direct[i]);
                }

                var children = new List<IThingHolder>();
                holder.GetChildHolders(children);
                for (int i = 0; i < children.Count; i++)
                    CollectHolder(children[i]);
            }

            // Collect player colonists and world pawns first so pawns keep stable priority within Tier 0
            if (Find.Maps != null)
            {
                for (int m = 0; m < Find.Maps.Count; m++)
                {
                    var pawns = Find.Maps[m]?.mapPawns?.AllPawns;
                    if (pawns != null)
                        for (int i = 0; i < pawns.Count; i++)
                            if (pawns[i]?.Faction?.IsPlayer == true)
                                CollectThing(pawns[i]);
                }
            }

            if (Find.WorldPawns?.AllPawnsAliveOrDead is { } worldPawns)
            {
                for (int i = 0; i < worldPawns.Count; i++)
                    CollectThing(worldPawns[i]);
            }

            if (Find.Maps != null)
            {
                for (int m = 0; m < Find.Maps.Count; m++)
                {
                    var map = Find.Maps[m];
                    var allThings = map?.listerThings?.AllThings;
                    if (allThings != null)
                        for (int i = 0; i < allThings.Count; i++)
                            CollectThing(allThings[i]);

                    var ships = map?.passingShipManager?.passingShips;
                    if (ships != null)
                        for (int i = 0; i < ships.Count; i++)
                            if (ships[i] is IThingHolder shipHolder)
                                CollectHolder(shipHolder);

                    var comps = map?.components;
                    if (comps != null)
                        for (int i = 0; i < comps.Count; i++)
                            if (comps[i] is IThingHolder compHolder)
                                CollectHolder(compHolder);
                }
            }

            if (Find.WorldObjects?.AllWorldObjects is { } worldObjects)
            {
                for (int i = 0; i < worldObjects.Count; i++)
                    if (worldObjects[i] is IThingHolder holder)
                        CollectHolder(holder);
            }

            int nextId = Find.UniqueIDsManager.nextThingID;
            var plan = EngineWallsCore.PlanHostThingIdDeduplication(entries, ref nextId);
            if (nextId > Find.UniqueIDsManager.nextThingID)
                Find.UniqueIDsManager.nextThingID = nextId;

            if (plan.Count == 0)
                return;

            int logged = 0;
            for (int i = 0; i < plan.Count; i++)
            {
                var step = plan[i];
                var t = things[step.OriginalIndex];
                t.thingIDNumber = step.NewId;
                RefreshThingVerbLoadIds(t);
                if (logged < 10)
                {
                    Log.Warning($"[Multiplayer] DeduplicateThingIdsForHost: reassigned {t.GetType().Name} ({t.def?.defName ?? "null"}) ID {step.OldId} -> {step.NewId}");
                    logged++;
                }
            }

            Log.Warning($"[Multiplayer] DeduplicateThingIdsForHost: healed {plan.Count} duplicate/negative Thing ID(s) across {things.Count} Things before Host SaveAndReload (nextThingID={Find.UniqueIDsManager.nextThingID}).");
        }

        internal static void RefreshVerbTracker(VerbTracker vt)
        {
            if (vt?.verbs == null || vt.directOwner == null) return;
            var verbProps = vt.directOwner.VerbProperties;
            int propCursor = 0;
            for (int j = 0; j < vt.verbs.Count; j++)
            {
                var verb = vt.verbs[j];
                if (verb == null) continue;
                if (verb.tool != null || verb.maneuver != null)
                {
                    verb.loadID = Verb.CalculateUniqueLoadID(vt.directOwner, verb.tool, verb.maneuver);
                }
                else if (verbProps != null && verbProps.Count > 0)
                {
                    int idx = (propCursor < verbProps.Count && ReferenceEquals(verb.verbProps, verbProps[propCursor]))
                        ? propCursor++
                        : verbProps.IndexOf(verb.verbProps);
                    if (idx >= 0)
                    {
                        propCursor = idx + 1;
                        verb.loadID = Verb.CalculateUniqueLoadID(vt.directOwner, idx);
                    }
                }
            }
        }

        internal static void RefreshThingVerbLoadIds(Thing t)
        {
            if (t == null) return;
            if (t is Pawn pawn)
            {
                RefreshVerbTracker(pawn.verbTracker);
                RefreshVerbTracker(pawn.meleeVerbs?.terrainVerbs?.VerbTracker);
                if (pawn.abilities?.abilities is { } abilities)
                    for (int i = 0; i < abilities.Count; i++)
                        RefreshVerbTracker(abilities[i]?.verbTracker);
                if (pawn.health?.hediffSet?.hediffs is { } hediffs)
                    for (int i = 0; i < hediffs.Count; i++)
                        if (hediffs[i] is HediffWithComps hwc && hwc.comps != null)
                            for (int c = 0; c < hwc.comps.Count; c++)
                                if (hwc.comps[c] is IVerbOwner vo)
                                    RefreshVerbTracker(vo.VerbTracker);
            }
            if (t is ThingWithComps twc && twc.AllComps != null)
            {
                for (int i = 0; i < twc.AllComps.Count; i++)
                    if (twc.AllComps[i] is IVerbOwner vo)
                        RefreshVerbTracker(vo.VerbTracker);
            }
        }

        public static Faction AddNewFaction(string name, FactionDef def)
        {
            Faction faction = new Faction { loadID = Find.UniqueIDsManager.GetNextFactionID(), def = def };

            faction.ideos = new FactionIdeosTracker(faction);

            var sourceIdeo = Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo;
            if (Find.IdeoManager != null
                && (Find.IdeoManager.classicMode || sourceIdeo is { classicMode: true })
                && sourceIdeo != null
                && Scribe.mode == LoadSaveMode.Inactive)
            {
                var clonedIdeo = Factions.IdeoCloner.CloneClassicIdeo(sourceIdeo, Gen.HashCombineInt(faction.loadID, sourceIdeo.id));
                if (clonedIdeo != null)
                {
                    if (name == "Spectator")
                        clonedIdeo.hidden = true;
                    clonedIdeo.initialPlayerIdeo = false;
                    faction.ideos.SetPrimary(clonedIdeo);
                }
                else
                {
                    faction.ideos.ChooseOrGenerateIdeo(new IdeoGenerationParms());
                }
            }
            else
            {
                faction.ideos.ChooseOrGenerateIdeo(new IdeoGenerationParms());
            }

            foreach (Faction other in Find.FactionManager.AllFactionsListForReading)
                faction.TryMakeInitialRelationsWith(other);

            faction.Name = name;
            faction.def = def;

            Find.FactionManager.Add(faction);

            return faction;
        }

        private static LocalConnection CreateLocalClient(ServerSettings settings)
        {
            if (settings.arbiter)
                StartArbiter();

            var (client, server) = LocalConnection.Paired(Multiplayer.username);
            client.ChangeState(ConnectionStateEnum.ClientPlaying);
            Multiplayer.session.client = client;
            return server;
        }

        private static void MakeHostOnServer(LocalConnection serverConnection)
        {
            var server = Multiplayer.LocalServer;
            var player = server.playerManager.OnConnected(serverConnection);
            server.playerManager.MakeHost(player);
            // Normally set during ClientJoiningState, but when hosting we skip straight through to the playing state.
            Multiplayer.session.playerId = player.id;
        }

        private static void StartLocalServer()
        {
            Multiplayer.LocalServer.running = true;

            Multiplayer.localServerThread = new Thread(Multiplayer.LocalServer.Run)
            {
                Name = "Local server thread"
            };
            Multiplayer.localServerThread.Start();

            const string text = "Server started.";
            Messages.Message(text, MessageTypeDefOf.SilentInput, false);
            Log.Message(text);
        }

        private static void StartArbiter()
        {
            Multiplayer.session.AddMsg("The Arbiter instance is starting...", false);

            var arbiterNet = LiteNetArbiterManager.Create(Multiplayer.LocalServer);
            if (arbiterNet == null) throw new Exception("Failed to setup Arbiter network.");
            Multiplayer.LocalServer.netManagers.Add(arbiterNet);

            // Launch, log capture and the arbiter's own save data: ArbiterLauncher
            try
            {
                Multiplayer.session.arbiter = ArbiterLauncher.Start(arbiterNet.Port);
            }
            catch (Exception ex)
            {
                Multiplayer.session.AddMsg("Arbiter failed to start.", false);
                Log.Error("Arbiter failed to start.");
                Log.Error(ex.ToString());
                if ((ex as Win32Exception ?? ex.InnerException as Win32Exception) is { } win32)
                {
                    Log.Error("Win32 Error Code: " + win32.NativeErrorCode);
                }
            }
        }
    }
}
