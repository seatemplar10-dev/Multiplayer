using RimWorld;
using RimWorld.Planet;
using System.Collections.Generic;
using System.Linq;
using Verse;
using Multiplayer.Client.Comp;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Persistent;
using Multiplayer.Client.Saving;
using Multiplayer.Common;

namespace Multiplayer.Client;

public class MultiplayerWorldComp : IHasSessionData
{
    // SortedDictionary to ensure determinism
    public SortedDictionary<int, FactionWorldData> factionData = new();

    public World world;

    public TileTemperaturesComp uiTemperatures;
    public List<MpTradeSession> trading = new(); // Should only be modified from MpTradeSession in PostAdd/Remove and ExposeData
    public SessionManager sessionManager = new(null);

    public Faction spectatorFaction;

    internal int currentFactionId;

    // FIXES row 280: one World StoryState per player faction. The World is one incident target for every faction's
    // storyteller, so its StoryState (lastFireTicks, colonistCountTicks, recent quests) was shared: once the first faction
    // fired a world quest gated on it (Royalty's Intro_Wimp: StorytellerComp_SingleOnceFixed skips when
    // target.StoryState.lastFireTicks has the incident), no other faction ever got it. The first player faction
    // (lowest id, the first one FactionRepeater ticks) keeps world.storyState, which holds what it fired so far;
    // every other faction gets its own, made empty on first use. Sim only, same order on every PC.
    public List<FactionStoryState> factionWorldStoryStates = new();

    // A1: Per-(playerFaction, npcFaction) natural goodwill drift timers (keyed by ((long)playerId << 32) | (uint)npcId).
    // Stored on MultiplayerWorldComp (not FactionWorldData, avoiding ExposeFactionData stripping currentFactionId).
    // No legacy Spectator timer migration (A2): all timers start cleanly at 0.
    public Dictionary<long, int> naturalGoodwillTimers = new();
    private List<NaturalGoodwillTimerEntry> naturalGoodwillTimersScribe;

    // A25 (row 558): Quest ID -> owning real player faction ID (minimal owner attribution for world quests).
    public Dictionary<int, int> questOwnerFactionIds = new();
    private List<QuestOwnerEntry> questOwnerFactionIdsScribe;

    public StoryState WorldStoryStateFor(int factionId)
    {
        foreach (var (id, _) in factionData)
        {
            if (spectatorFaction != null && id == spectatorFaction.loadID) continue;
            if (id == factionId) return world.storyState;
            break;
        }

        foreach (var s in factionWorldStoryStates)
            if (s.factionId == factionId)
                return s.storyState;

        var state = new FactionStoryState(world) { factionId = factionId, storyState = new StoryState(world) };
        factionWorldStoryStates.Add(state);
        return state.storyState;
    }

    public MultiplayerWorldComp(World world)
    {
        this.world = world;
        uiTemperatures = new TileTemperaturesComp(world);
    }

    // Called from AsyncWorldTimeComp.ExposeData (for backcompat)
    public void ExposeData()
    {
        ExposeFactionData();

        // FIXES row 280: missing in older saves = every faction but the first starts with an empty one
        Scribe_Collections.Look(ref factionWorldStoryStates, "factionWorldStoryStates", LookMode.Deep, world);
        factionWorldStoryStates ??= new List<FactionStoryState>();

        ExposeNaturalGoodwillTimers();
        ExposeQuestOwnerFactionIds();

        sessionManager.ExposeSessions();
        // Ensure a pause lock session exists if there's any pause locks registered
        if (!PauseLockSession.pauseLocks.NullOrEmpty() && Scribe.mode == LoadSaveMode.PostLoadInit)
            sessionManager.AddSession(new PauseLockSession(null));

        DoBackCompat();
    }

    private void ExposeNaturalGoodwillTimers()
    {
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            var fm = Find.FactionManager;
            var sorted = GoodwillDriftCore.GetSortedEntries(
                naturalGoodwillTimers,
                fm != null ? id => fm.GetById(id) != null : null);
            naturalGoodwillTimersScribe = new List<NaturalGoodwillTimerEntry>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
            {
                var e = sorted[i];
                naturalGoodwillTimersScribe.Add(new NaturalGoodwillTimerEntry
                {
                    playerFactionId = e.playerFactionId,
                    npcFactionId = e.npcFactionId,
                    ticks = e.ticks
                });
            }
        }

        Scribe_Collections.Look(ref naturalGoodwillTimersScribe, "naturalGoodwillTimers", LookMode.Deep);
        naturalGoodwillTimersScribe ??= new List<NaturalGoodwillTimerEntry>();

        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            naturalGoodwillTimers = new Dictionary<long, int>(naturalGoodwillTimersScribe.Count);
            for (int i = 0; i < naturalGoodwillTimersScribe.Count; i++)
            {
                var e = naturalGoodwillTimersScribe[i];
                if (e != null && e.ticks > 0)
                    naturalGoodwillTimers[GoodwillDriftCore.PackPair(e.playerFactionId, e.npcFactionId)] = e.ticks;
            }
        }
        else if (Scribe.mode == LoadSaveMode.PostLoadInit || Scribe.mode == LoadSaveMode.Saving)
        {
            naturalGoodwillTimers ??= new Dictionary<long, int>();
            naturalGoodwillTimersScribe = null;
        }
    }

    private void ExposeQuestOwnerFactionIds()
    {
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            HashSet<int> liveQuests = null;
            if (Find.QuestManager != null)
            {
                liveQuests = new HashSet<int>();
                var all = Find.QuestManager.QuestsListForReading;
                for (int i = 0; i < all.Count; i++)
                    if (all[i] != null)
                        liveQuests.Add(all[i].id);
            }

            var sorted = QuestOwnerCore.GetSortedOwnerEntries(questOwnerFactionIds);
            questOwnerFactionIdsScribe = new List<QuestOwnerEntry>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
            {
                var e = sorted[i];
                if (liveQuests != null && !liveQuests.Contains(e.questId))
                    continue;
                questOwnerFactionIdsScribe.Add(new QuestOwnerEntry
                {
                    questId = e.questId,
                    factionId = e.factionId
                });
            }
        }

        Scribe_Collections.Look(ref questOwnerFactionIdsScribe, "questOwnerFactionIds", LookMode.Deep);
        questOwnerFactionIdsScribe ??= new List<QuestOwnerEntry>();

        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            questOwnerFactionIds = new Dictionary<int, int>(questOwnerFactionIdsScribe.Count);
            for (int i = 0; i < questOwnerFactionIdsScribe.Count; i++)
            {
                var e = questOwnerFactionIdsScribe[i];
                if (e != null)
                    questOwnerFactionIds[e.questId] = e.factionId;
            }
        }
        else if (Scribe.mode == LoadSaveMode.PostLoadInit || Scribe.mode == LoadSaveMode.Saving)
        {
            questOwnerFactionIds ??= new Dictionary<int, int>();
            questOwnerFactionIdsScribe = null;
        }
    }

    private void DoBackCompat()
    {
        if (Scribe.mode != LoadSaveMode.PostLoadInit)
            return;

        if (spectatorFaction == null)
        {
            void AddSpectatorFaction()
            {
                spectatorFaction = HostUtil.AddNewFaction("Spectator", FactionDefOf.PlayerColony);

                factionData[spectatorFaction.loadID] = FactionWorldData.New(spectatorFaction.loadID);
                factionData[spectatorFaction.loadID].ReassignIds();

                foreach (var map in Find.Maps)
                    MapSetup.InitNewFactionData(map, spectatorFaction);
            }

            void RemoveOpponentFaction()
            {
                // Test faction left in by mistake in version 0.7
                var opponent =
                    Find.FactionManager.AllFactions.FirstOrDefault(f => f.Name == "Opponent" && f.IsPlayer);

                if (opponent is not null)
                {
                    opponent.RemoveAllRelations();
                    Find.FactionManager.allFactions.Remove(opponent);
                    Log.Warning("Multiplayer removed dummy Opponent faction");
                }
            }

            AddSpectatorFaction();
            RemoveOpponentFaction();
        }

        // Fix old save files by ensuring all factions have access to Anomaly research if
        // it was enabled. This needs to be done since Anomaly state is shared by all players.
        var anomaly = Find.Anomaly;
        // Don't use anomaly.Level, as it'll return 0 due to monolith not being
        // spawned. If we want to include that check then we'd need to move this
        // code into a postfix to Building_VoidMonolith:SpawnSetup.
        if (anomaly.level > 0 && anomaly.monolith != null)
        {
            foreach (var (_, data) in factionData)
                data.researchManager.Notify_MonolithLevelChanged(anomaly.level);
        }
    }

    private void ExposeFactionData()
    {
        Scribe_References.Look(ref spectatorFaction, "spectatorFaction");

        if (Scribe.mode == LoadSaveMode.Saving)
        {
            int currentFactionId = GetFactionId(Find.ResearchManager);
            Scribe_Custom.LookValue(currentFactionId, "currentFactionId");

            var savedFactionData = new SortedDictionary<int, FactionWorldData>(factionData);
            savedFactionData.Remove(currentFactionId);

            Scribe_Custom.LookValueDeep(ref savedFactionData, "factionData");
        }
        else
        {
            // The faction whose data is currently set
            Scribe_Values.Look(ref currentFactionId, "currentFactionId");

            Scribe_Custom.LookValueDeep(ref factionData, "factionData");
            factionData ??= new SortedDictionary<int, FactionWorldData>();
        }

        if (Scribe.mode == LoadSaveMode.LoadingVars && Multiplayer.session != null && Multiplayer.game != null)
        {
            Multiplayer.game.myFactionLoading =
                Find.FactionManager.GetById(Multiplayer.session.myFactionId) ?? spectatorFaction;
        }

        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            // Game manager order?
            factionData[currentFactionId] = FactionWorldData.FromCurrent(currentFactionId);
        }
    }

    public void WriteSessionData(ByteWriter writer)
    {
        sessionManager.WriteSessionData(writer);
    }

    public void ReadSessionData(ByteReader data)
    {
        sessionManager.ReadSessionData(data);
    }

    public void TickWorldSessions()
    {
        sessionManager.TickSessions();
    }

    public void RemoveTradeSession(MpTradeSession session)
    {
        // Cleanup and removal from `trading` field is handled in PostRemoveSession
        sessionManager.RemoveSession(session);
    }

    public void SetFaction(Faction faction)
    {
        if (!factionData.TryGetValue(faction.loadID, out FactionWorldData data))
            return;

        Game game = Current.Game;
        game.researchManager = data.researchManager;
        game.drugPolicyDatabase = data.drugPolicyDatabase;
        game.outfitDatabase = data.outfitDatabase;
        game.foodRestrictionDatabase = data.foodRestrictionDatabase;
        game.playSettings = data.playSettings;

        game.history = data.history;
        game.storyteller = data.storyteller;
        game.storyWatcher = data.storyWatcher;
    }

    public void DirtyColonyTradeForMap(Map map)
    {
        if (map == null) return;
        foreach (MpTradeSession session in trading)
            if (session.playerNegotiator.Map == map)
                session.deal.recacheColony = true;
    }

    public void DirtyTraderTradeForTrader(ITrader trader)
    {
        if (trader == null) return;
        foreach (MpTradeSession session in trading)
            if (session.trader == trader)
                session.deal.recacheTrader = true;
    }

    public void DirtyTradeForSpawnedThing(Thing t)
    {
        if (t is not { Spawned: true }) return;
        foreach (MpTradeSession session in trading)
            if (session.playerNegotiator.Map == t.Map)
                session.deal.recacheThings.Add(t);
    }

    public bool AnyTradeSessionsOnMap(Map map)
    {
        foreach (MpTradeSession session in trading)
            if (session.playerNegotiator.Map == map)
                return true;
        return false;
    }

    public int GetFactionId(ResearchManager researchManager)
    {
        return factionData.First(kv => kv.Value.researchManager == researchManager).Key;
    }

    public override string ToString()
    {
        return $"{nameof(MultiplayerWorldComp)}_{world}";
    }
}

// FIXES row 280: one player faction's World StoryState (MultiplayerWorldComp.WorldStoryStateFor)
public class FactionStoryState : IExposable
{
    private readonly World world;

    public int factionId;
    public StoryState storyState;

    public FactionStoryState(World world)
    {
        this.world = world;
    }

    public void ExposeData()
    {
        Scribe_Values.Look(ref factionId, "factionId");
        Scribe_Deep.Look(ref storyState, "storyState", world);
        if (Scribe.mode == LoadSaveMode.LoadingVars)
            storyState ??= new StoryState(world);
    }
}

public class NaturalGoodwillTimerEntry : IExposable
{
    public int playerFactionId;
    public int npcFactionId;
    public int ticks;

    public void ExposeData()
    {
        Scribe_Values.Look(ref playerFactionId, "playerFactionId");
        Scribe_Values.Look(ref npcFactionId, "npcFactionId");
        Scribe_Values.Look(ref ticks, "ticks");
    }
}

public class QuestOwnerEntry : IExposable
{
    public int questId;
    public int factionId;

    public void ExposeData()
    {
        Scribe_Values.Look(ref questId, "questId");
        Scribe_Values.Look(ref factionId, "factionId");
    }
}
