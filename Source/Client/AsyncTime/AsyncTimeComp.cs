using System;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.Client.AsyncTime;
using Multiplayer.Client.Comp;
using Multiplayer.Client.Desyncs;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Patches;
using Multiplayer.Client.Saving;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client
{
    public class AsyncTimeComp : IExposable, ITickable
    {
        public static Map tickingMap;
        public static Map executingCmdMap;

        public float TickRateMultiplier(TimeSpeed speed)
        {
            var comp = map.MpComp();

            var enforcePause = comp.sessionManager.IsAnySessionCurrentlyPausing(map) ||
                Multiplayer.WorldComp.sessionManager.IsAnySessionCurrentlyPausing(map);

            if (enforcePause)
                return 0f;

            if (mapTicks < slower.forceNormalSpeedUntil)
                return speed == TimeSpeed.Paused ? 0 : 1;

            switch (speed)
            {
                case TimeSpeed.Paused:
                    return 0f;
                case TimeSpeed.Normal:
                    return 1f;
                case TimeSpeed.Fast:
                    return 3f;
                case TimeSpeed.Superfast:
                    if (nothingHappeningCached)
                        return 12f;
                    return 6f;
                case TimeSpeed.Ultrafast:
                    return 15f;
                default:
                    return -1f;
            }
        }

        public TimeSpeed DesiredTimeSpeed
        {
            get => timeSpeedInt;
            set => timeSpeedInt = value;
        }

        public bool Paused => this.ActualRateMultiplier(DesiredTimeSpeed) == 0f;

        public float TimeToTickThrough { get; set; }

        public Queue<ScheduledCommand> Cmds => cmds;

        public int TickableId => map.uniqueID;

        public int GameStartAbsTick
        {
            get
            {
                if (gameStartAbsTickMap == 0)
                {
                    gameStartAbsTickMap = Find.TickManager?.gameStartAbsTick ?? 0;
                }

                return gameStartAbsTickMap;
            }
        }

        public Map map;
        public int mapTicks;
        private int gameStartAbsTickMap;
        private TimeSpeed timeSpeedInt;
        public bool forcedNormalSpeed;
        public int eventCount;

        public TimeSlower slower = new();

        public TickList tickListNormal = new(TickerType.Normal);
        public TickList tickListRare = new(TickerType.Rare);
        public TickList tickListLong = new(TickerType.Long);

        // Shared random state for ticking and commands
        public ulong randState;

        public Queue<ScheduledCommand> cmds = new();

        public int CurrentPlayerCount { get; private set; }
        public int VTR => CurrentPlayerCount > 0 ? VTRSync.MinimumVtr : VTRSync.MaximumVtr;

        public AsyncTimeComp(Map map, int gameStartAbsTick = 0)
        {
            this.map = map;
            this.gameStartAbsTickMap = gameStartAbsTick;

            // Use the world's constant rand seed and map tile ID as our initial randState.
            // Only fill the seed part, leave the iterations out.
            randState = (uint)Gen.HashCombineInt(map.uniqueID, Find.World.ConstantRandSeed);
        }

        public void Tick()
        {
            tickingMap = map;
            PreContext();

            //SimpleProfiler.Start();

            try
            {
                map.MapPreTick();
                mapTicks++;
                Factions.IdeoIsolation.OnMapTicked(map);
                Find.TickManager.ticksGameInt = mapTicks;

                //Either This line or PathFinderPatch can be commented out
                //ForeCompeleScheduledJobs here can prevent all Multithread Races,
                //but also force pathfinder to be done before tick runing
                //PathFinderPatch is the other way try to snapshot everything worker threads are using
                map.pathFinder.ForceCompleteScheduledJobs();

                tickListNormal.Tick();
                tickListRare.Tick();
                tickListLong.Tick();

                TickMapSessions();

                Find.Storyteller.StorytellerTick();
                Find.StoryWatcher.StoryWatcherTick();

                QuestManagerTickAsyncTime();

                map.MapPostTick();
                Find.TickManager.ticksThisFrame = 1;
                map.postTickVisuals.ProcessPostTickVisuals();
                Find.TickManager.ticksThisFrame = 0;

                UpdateManagers();
                CacheNothingHappening();
            }
            finally
            {
                PostContext();
                Multiplayer.game.sync.TryAddMapRandomState(map.uniqueID, randState);

                // FIXES row 113 item 3: a list order split is a desync at the checkpoint after it starts
                if (ListOrderHash.IsCheckpoint(mapTicks))
                    Multiplayer.game.sync.TryAddListCheckpoint(map.uniqueID, mapTicks, map.listerThings.AllThings,
                        tickListNormal, tickListRare, tickListLong);
                if (ListOrderHash.IsCheckpoint(mapTicks) && !LabOff.Row(444))
                    Multiplayer.game.sync.TryAddZoneOrder(map, mapTicks); // FIXES row 444
                if (ListOrderHash.IsCheckpoint(mapTicks) && !LabOff.Row(444))
                    Multiplayer.game.sync.TryAddDetailLists(map, mapTicks); // W444C

                eventCount++;
                tickingMap = null;
                WorldCurrentMapPin.FlushViewSwitch();

                //SimpleProfiler.Pause();
            }
        }

        public void TickMapSessions()
        {
            map.MpComp().sessionManager.TickSessions();
        }

        // These are normally called in Map.MapUpdate() and react to changes in the game state even when the game is paused (not ticking)
        // Update() methods are not deterministic, but in multiplayer all game state changes (which don't happen during ticking) happen in commands
        // Thus these methods can be moved to Tick() and ExecuteCmd() by way of this method
        public void UpdateManagers()
        {
            map.regionGrid.UpdateClean();
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            map.glowGrid.GlowGridUpdate_First();
        }

        private TimeSnapshot? prevTime;

        public void PreContext()
        {
            map.PushFaction(
                !Multiplayer.GameComp.multifaction || map.ParentFaction is { IsPlayer: true }
                    ? map.ParentFaction
                    : Multiplayer.WorldComp.spectatorFaction,
                force: true);

            prevTime = TimeSnapshot.GetAndSetFromMap(map);

            Rand.PushState();
            Rand.StateCompressed = randState;

            // Reset the effects of SkyManager.SkyManagerUpdate
            map.skyManager.curSkyGlowInt = map.skyManager.CurrentSkyTarget().glow;

            // 1.7 lab: per-PC inputs answered from synced state inside this context (Patches/SimGuards.cs, FIXES row 87)
            Patches.SimGuards.Enter(map);
        }

        public void PostContext()
        {
            bool unpin = Patches.SimGuards.Exit();
            try
            {
                prevTime?.Set();

                randState = Rand.StateCompressed;
                Rand.PopState();

                map.PopFaction();
            }
            finally
            {
                // C9 (FIXES row 97): after the map's random state and faction, like AsyncWorldTimeComp.PostContext
                if (unpin)
                    WorldCurrentMapPin.Unpin();
            }
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref mapTicks, "mapTicks");
            Scribe_Values.Look(ref timeSpeedInt, "timeSpeed");

            Scribe_Values.Look(ref gameStartAbsTickMap, "gameStartAbsTickMap");

            Scribe_Custom.LookULong(ref randState, "randState", 1);
        }

        public int IncreasePlayerCount() => CurrentPlayerCount += 1;
        // This should never go below 0, this is just defensive programming. Hopefully not needed anymore, but
        // nevertheless still left.
        public int DecreasePlayerCount() => CurrentPlayerCount = Math.Max(0, CurrentPlayerCount - 1);

        public void FinalizeInit()
        {
            cmds = new Queue<ScheduledCommand>(
                Multiplayer.session.dataSnapshot?.MapCmds.GetValueSafe(map.uniqueID) ?? new List<ScheduledCommand>()
            );

            Log.Message($"Init map with cmds {cmds.Count}");
        }

        public static bool keepTheMap;
        public static List<object> prevSelected;

        public void ExecuteCmd(ScheduledCommand cmd)
        {
            CommandType cmdType = cmd.type;
            LoggingByteReader data = new LoggingByteReader(cmd.data);
            data.Log.Node($"{cmdType} Map {map.uniqueID}");

            MpContext context = data.MpContext();

            keepTheMap = false;
            var prevMap = Current.Game.CurrentMap;
            // FIXES row 109: the command's map is Find.CurrentMap through the map pin, not a direct Game.currentMapIndex write.
            // With the write, a command that removes its own map (dev destroy map, a gizmo that abandons or leaves a pocket map)
            // made Game.DeinitAndRemoveMap switch the view on EVERY PC: map UI, and VTRSync's PlayerCount command from every PC.
            // The pin moves off a removed map, so only the PC that viewed it switches, after the command (FlushViewSwitch).
            // lab switch row 109 (package G, 17 Nov): off = old behaviour (direct Game.currentMapIndex write, no pin, no FlushViewSwitch)
            var oldView109 = LabOff.Row(109);
            if (oldView109)
                Current.Game.currentMapIndex = (sbyte)map.Index;
            else
                WorldCurrentMapPin.PinMap(map);

            executingCmdMap = map;
            TickPatch.currentExecutingCmdIssuedBySelf = cmd.IsIssuedBySelf() && !TickPatch.Simulating;
            TickPatch.currentExecutingCmdType = cmdType;

            PreContext();
            map.PushFaction(cmd.GetFaction(), force: true);

            context.map = map;

            prevSelected = Find.Selector.selected;
            Find.Selector.selected = new List<object>();

            SelectorDeselectPatch.deselected = new List<object>();

            bool prevDevMode = Prefs.data.devMode;
            bool prevGodMode = DebugSettings.godMode;
            Multiplayer.GameComp.playerData.GetValueOrDefault(cmd.playerId)?.SetContext();

            try
            {
                if (cmdType == CommandType.Sync)
                {
                    var handler = SyncUtil.HandleCmd(data);
                    data.Log.current.text = handler.ToString();
                }

                if (cmdType == CommandType.DebugTools)
                {
                    DebugSync.HandleCmd(data);
                }

                if (cmdType == CommandType.MapTimeSpeed && Multiplayer.GameComp.asyncTime)
                {
                    TimeSpeed speed = (TimeSpeed)data.ReadByte();
                    DesiredTimeSpeed = speed;

                    MpLog.Debug("Set map time speed " + speed);
                }

                if (cmdType == CommandType.Designator)
                {
                    HandleDesignator(data);
                }

                UpdateManagers();
            }
            catch (Exception e)
            {
                MpLog.Error($"Map cmd exception ({cmdType}): {e}");
                SyncTrace.Poison("MapCmd", cmdType.ToString(), e, requireSimActive: false);
            }
            finally
            {
                DebugSettings.godMode = prevGodMode;
                Prefs.data.devMode = prevDevMode;

                foreach (var deselected in SelectorDeselectPatch.deselected)
                    prevSelected.Remove(deselected);
                SelectorDeselectPatch.deselected = null;

                Find.Selector.selected = prevSelected;
                prevSelected = null;

                Find.MainButtonsRoot.tabs.Notify_SelectedObjectDespawned();

                map.PopFaction();
                PostContext();

                TickPatch.currentExecutingCmdIssuedBySelf = false;
                TickPatch.currentExecutingCmdType = null;
                executingCmdMap = null;

                // FIXES row 109: after PostContext (the command's random state and faction), like the map tick's pin. The outermost
                // Unpin puts back this PC's view, or leaves a removed view to FlushViewSwitch below.
                // lab switch row 109 (package G, 17 Nov): off = old behaviour (TrySetCurrentMap)
                if (oldView109)
                {
                    if (!keepTheMap)
                        OldTrySetCurrentMap109(prevMap);
                }
                else
                {
                    WorldCurrentMapPin.Unpin();
                    RestoreViewAfterCmd(prevMap);
                }

                keepTheMap = false;

                Multiplayer.game.sync.TryAddCommandRandomState(randState, cmd);
                if (!oldView109)
                    WorldCurrentMapPin.FlushViewSwitch();

                eventCount++;

                if (cmdType != CommandType.MapTimeSpeed)
                    Multiplayer.ReaderLog.AddCurrentNode(data);
            }
        }

        // FIXES row 109, after the outermost Unpin: as before the pin, a view switch inside the command (the Game.CurrentMap
        // setter) is undone, unless the issuer began targeting on the command map (keepTheMap, CancelBeginTargeting) and keeps
        // that map. CameraJumper jumps and selects do not switch: they skip a PC that does not view their map (row 109 fixup,
        // WorldCurrentMapPin.SkipViewSwitchInMapCmd); a skipped select still sets the same selection (SelectWithoutViewSwitch).
        // Not covered: a direct Find.Selector.Select of a thing on a map this PC does not view still calls the setter (vanilla
        // Selector.SelectInternal), and this restore then leaves VTRSync's count for that map off by one. Direct writes, as
        // before: the setter's MapUI.Notify_SwitchedMap would stop
        // that targeter. A view the command removed is switched by WorldCurrentMapPin.FlushViewSwitch (maps[0] and the world
        // view, as vanilla's removal).
        // lab switch row 109 (package G, 17 Nov): the pre-fix TrySetCurrentMap, only reached with the switch off
        private static void OldTrySetCurrentMap109(Map map)
        {
            if (!Find.Maps.Contains(map))
            {
                Current.Game.CurrentMap = Find.Maps.Any() ? Find.Maps[0] : null;
                Find.World.renderer.wantedMode = WorldRenderMode.Planet;
            }
            else
            {
                Current.Game.currentMapIndex = (sbyte)map.Index;
            }
        }

        private void RestoreViewAfterCmd(Map prevMap)
        {
            var view = keepTheMap ? map : prevMap;
            if (view != null && Find.Maps.Contains(view))
                Current.Game.currentMapIndex = (sbyte)view.Index;
        }

        private void HandleDesignator(ByteReader data)
        {
            Container<Area>? prevArea = null;

            bool SetState(Designator designator)
            {
                if (designator is Designator_AreaAllowed)
                {
                    Area area = SyncSerialization.ReadSync<Area>(data);
                    if (area == null) return false;

                    prevArea = Designator_AreaAllowed.selectedArea;
                    Designator_AreaAllowed.selectedArea = area;
                }

                if (designator is Designator_Install)
                {
                    Thing thing = SyncSerialization.ReadSync<Thing>(data);
                    if (thing == null) return false;

                    DesignatorInstall_SetThingToInstall.thingToInstall = thing;
                }

                if (designator is Designator_Zone)
                {
                    Zone zone = SyncSerialization.ReadSync<Zone>(data);
                    if (zone != null)
                        Find.Selector.selected.Add(zone);
                }

                if (designator is Designator_Plan_Add designatorPlanAdd)
                {
                    designatorPlanAdd.colorDef = SyncSerialization.ReadSync<ColorDef>(data);
                    designator = designatorPlanAdd;
                }

                if (designator is Designator_Plan_Copy designatorPlanCopy)
                {
                    designatorPlanCopy.cells.Clear();
                    designatorPlanCopy.cells.AddRange(SyncSerialization.ReadSync<List<IntVec3>>(data));
                    designator = designatorPlanCopy;
                }

                if (designator is Designator_Plan_CopySelectionPaste pasteDesignator)
                {
                    pasteDesignator.indices = SyncSerialization.ReadSync<CellIndices>(data);
                    pasteDesignator.rotation = SyncSerialization.ReadSync<Rot4>(data);

                    pasteDesignator.grid.Clear();
                    pasteDesignator.grid.AddRange(SyncSerialization.ReadSync<List<ColorDef>>(data));

                    pasteDesignator.colors.Clear();
                    pasteDesignator.colors.AddRange(SyncSerialization.ReadSync<HashSet<ColorDef>>(data));

                    designator = pasteDesignator;
                }

                return true;
            }

            void RestoreState()
            {
                if (prevArea.HasValue)
                    Designator_AreaAllowed.selectedArea = prevArea.Value.Inner;

                DesignatorInstall_SetThingToInstall.thingToInstall = null;
            }

            var mode = SyncSerialization.ReadSync<DesignatorMode>(data);
            var designator = SyncSerialization.ReadSync<Designator>(data);

            try
            {
                if (!SetState(designator)) return;

                if (mode == DesignatorMode.SingleCell)
                {
                    IntVec3 cell = SyncSerialization.ReadSync<IntVec3>(data);

                    designator.DesignateSingleCell(cell);
                    designator.Finalize(true);
                }
                else if (mode == DesignatorMode.MultiCell)
                {
                    IntVec3[] cells = SyncSerialization.ReadSync<IntVec3[]>(data);

                    designator.DesignateMultiCell(cells);
                }
                else if (mode == DesignatorMode.Thing)
                {
                    Thing thing = SyncSerialization.ReadSync<Thing>(data);
                    if (thing == null) return;

                    designator.DesignateThing(thing);
                    designator.Finalize(true);
                }

                SyncMethods.TryDirtyCurrentPawnTable(designator);
            }
            finally
            {
                RestoreState();
            }
        }

        private bool nothingHappeningCached;

        private void CacheNothingHappening()
        {
            nothingHappeningCached = true;
            var list = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer);

            foreach (var pawn in list)
            {
                if (pawn.HostFaction == null && pawn.RaceProps.Humanlike && pawn.Awake())
                    nothingHappeningCached = false;
            }

            if (nothingHappeningCached && map.IsPlayerHome && map.dangerWatcher.DangerRating >= StoryDanger.Low)
                nothingHappeningCached = false;
        }

        public override string ToString()
        {
            return $"{nameof(AsyncTimeComp)}_{map}";
        }

        public void QuestManagerTickAsyncTime()
        {
            if (!Multiplayer.GameComp.asyncTime || Paused) return;

            MultiplayerAsyncQuest.TickMapQuests(this);
        }
    }

    public enum DesignatorMode : byte
    {
        SingleCell,
        MultiCell,
        Thing
    }
}
