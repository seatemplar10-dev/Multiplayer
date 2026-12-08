using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml;
using HarmonyLib;
using Multiplayer.Client.Desyncs;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace Multiplayer.Client.Factions;

#region IdeoClockMath
// Pure C# math helpers (no RimWorld/Verse/Harmony types) so Source/Tests/IdeoIsolationTest.cs
// can compile and unit-test this exact region directly.
public static class IdeoClockMath
{
    public const int RepeatPenaltyDurationTicks = 1200000; // 20 days * 60000 ticks/day
    public const int TicksPerDay = 60000;

    public static int SeedActiveTicks(int currentActiveTicks, int fallbackTick)
    {
        if (currentActiveTicks >= 0)
            return currentActiveTicks;
        return fallbackTick > 0 ? fallbackTick : 0;
    }

    // Advances a faction's monotonic active clock while deduplicating across multiple maps
    // ticking during the same MP tick (TickPatch.Timer), yet preserving multi-tick bursts
    // when a single map runs at 3x/6x/15x speed within one MP tick (takes max ticks across
    // all sources owned by the faction during that MP tick).
    public static bool AdvanceFactionClock(
        ref int factionActiveTicks,
        ref int lastAdvanceMpTick,
        ref int advancesThisMpTick,
        ref int lastAdvanceSourceId,
        ref int curSourceAdvancesThisMpTick,
        int currentMpTick,
        int sourceId,
        int fallbackSeedTick)
    {
        if (factionActiveTicks < 0)
            factionActiveTicks = fallbackSeedTick > 0 ? fallbackSeedTick : 0;

        if (currentMpTick != lastAdvanceMpTick)
        {
            lastAdvanceMpTick = currentMpTick;
            advancesThisMpTick = 1;
            lastAdvanceSourceId = sourceId;
            curSourceAdvancesThisMpTick = 1;
            factionActiveTicks++;
            return true;
        }

        if (sourceId == lastAdvanceSourceId)
        {
            curSourceAdvancesThisMpTick++;
        }
        else
        {
            lastAdvanceSourceId = sourceId;
            curSourceAdvancesThisMpTick = 1;
        }

        if (curSourceAdvancesThisMpTick > advancesThisMpTick)
        {
            advancesThisMpTick = curSourceAdvancesThisMpTick;
            factionActiveTicks++;
            return true;
        }

        return false;
    }

    public static int CooldownRemaining(int cooldownUntilTick, int factionClock)
    {
        if (cooldownUntilTick <= 0)
            return 0;
        int remaining = cooldownUntilTick - factionClock;
        return remaining > 0 ? remaining : 0;
    }

    public static int ToDisplayCooldownUntilTick(int cooldownUntilTick, int factionClock, int displayClock)
    {
        int remaining = CooldownRemaining(cooldownUntilTick, factionClock);
        if (remaining <= 0)
            return -1;
        long target = (long)displayClock + remaining;
        return target > int.MaxValue ? int.MaxValue : (int)target;
    }

    public static int TicksSinceLastPerformed(int lastFinishedTick, int factionClock)
    {
        if (lastFinishedTick < 0)
            return int.MaxValue;
        int elapsed = factionClock - lastFinishedTick;
        return elapsed > 0 ? elapsed : 0;
    }

    public static bool IsRepeatPenaltyActive(
        bool isAnytime,
        bool useRepeatPenalty,
        int lastFinishedTick,
        int factionClock,
        int durationTicks = RepeatPenaltyDurationTicks)
    {
        if (!isAnytime || !useRepeatPenalty || lastFinishedTick < 0)
            return false;
        return TicksSinceLastPerformed(lastFinishedTick, factionClock) < durationTicks;
    }

    public static int ObligationActiveForTicks(int triggeredTick, int factionClock)
    {
        return factionClock - triggeredTick;
    }

    public static int ObligationTicksUntilExpiration(int triggeredTick, int daysToExpire, int factionClock)
    {
        return triggeredTick + daysToExpire * TicksPerDay - factionClock;
    }
}
#endregion

public static class IdeoCloner
{
    internal static bool cloning;

    public static Ideo CloneClassicIdeo(Ideo source, int deterministicSeed)
    {
        if (source == null)
            return null;

        if (Scribe.mode != LoadSaveMode.Inactive)
        {
            Log.Error($"[Multiplayer] IdeoCloner.CloneClassicIdeo called while Scribe.mode={Scribe.mode}; refusing nested Scribe.");
            return null;
        }

        bool prevExternal = GameDataSaveLoader.isSavingOrLoadingExternalIdeo;
        string prevVersion = ScribeMetaHeaderUtility.loadedGameVersion;
        LoadedObjectDirectory prevLoadedDir = Scribe.loader.crossRefs.loadedObjectDirectory;
        Ideo clone = null;

        cloning = true;
        Rand.PushState(deterministicSeed);
        try
        {
            GameDataSaveLoader.isSavingOrLoadingExternalIdeo = true;
            ScribeMetaHeaderUtility.loadedGameVersion = VersionControl.CurrentVersionStringWithRev;

            // Round-trip through an isolated in-memory XmlDocument without touching ScribeUtil.sharedCrossRefs or ScribeUtil.loading.
            ScribeUtil.StartWritingToDoc();
            Scribe.EnterNode(GameDataSaveLoader.SavedIdeoParentNodeName);
            Ideo sourceRef = source;
            Scribe_Deep.Look(ref sourceRef, GameDataSaveLoader.IdeoNodeName);
            XmlDocument doc = ScribeUtil.FinishWritingToDoc();

            Scribe.loader.crossRefs.loadedObjectDirectory = new LoadedObjectDirectory();
            Scribe.loader.curXmlParent = doc.DocumentElement;
            Scribe.mode = LoadSaveMode.LoadingVars;
            Scribe_Deep.Look(ref clone, GameDataSaveLoader.IdeoNodeName);
            Scribe.loader.FinalizeLoading();

            if (clone == null)
                return null;

            clone.id = Find.UniqueIDsManager.GetNextIdeoID();
            clone.classicMode = source.classicMode;
            clone.classicExtraMode = source.classicExtraMode;
            clone.createdFromNoExpansionGame = source.createdFromNoExpansionGame;
            clone.hidden = source.hidden;
            clone.initialPlayerIdeo = false;

            if (clone.Fluid && clone.development == null)
                clone.development = new IdeoDevelopmentTracker(clone);

            foreach (var precept in clone.PreceptsListForReading)
            {
                if (precept == null) continue;
                if (precept.Id < 0)
                    precept.ID = Find.UniqueIDsManager.GetNextPreceptID();

                if (precept is Precept_Ritual ritual)
                {
                    ritual.abilityOnCooldownUntilTick = -1;
                    ritual.lastFinishedTick = -1;
                    ritual.activeObligations?.Clear();
                    ritual.completedObligations?.Clear();
                    ritual.outcomeEffect?.ResetCompDatas();
                }
            }

            clone.RecachePrecepts();
        }
        catch (Exception ex)
        {
            Scribe.ForceStop();
            Log.Error($"[Multiplayer] IdeoCloner.CloneClassicIdeo failed for ideo {source.id} ({source.name}): {ex}");
            SyncTrace.Poison("IdeoCloner", $"ideo:{source.id}", ex, requireSimActive: false);
            return null;
        }
        finally
        {
            Scribe.loader.crossRefs.loadedObjectDirectory = prevLoadedDir;
            ScribeMetaHeaderUtility.loadedGameVersion = prevVersion;
            GameDataSaveLoader.isSavingOrLoadingExternalIdeo = prevExternal;
            Rand.PopState();
            cloning = false;
        }

        Find.IdeoManager?.Add(clone);
        return clone;
    }
}

public static class IdeoIsolation
{
    private static readonly ConditionalWeakTable<LordJob_Ritual, List<RitualOutcomeComp_Data>> lordJobCompDatas = new();

    internal static Faction ritualFactionOverride;
    internal static Faction abilityCasterFactionOverride;
    internal static int inTryExecuteOnDepth;

    public static bool IsMultifactionActive =>
        Multiplayer.Client != null
        && Multiplayer.game != null
        && Multiplayer.GameComp is { multifaction: true };

    public static bool IsRealPlayerFaction(Faction faction) =>
        faction != null
        && faction.IsPlayer
        && faction != Multiplayer.WorldComp?.spectatorFaction;

    // MP-5a: Push a ritual lord's owning real player faction when it differs from the current context
    // (e.g. a visiting faction running a ritual on another faction's map or under Spectator).
    internal static bool TryPushLordFaction(LordJob_Ritual ritualJob, Faction lordFaction, out Map pushedMap)
    {
        pushedMap = null;
        if (lordFaction is not { IsPlayer: true }) return false;
        var spectator = Multiplayer.game?.worldComp?.spectatorFaction;
        if (lordFaction == spectator || lordFaction == Faction.OfPlayerSilentFail) return false;

        var map = ritualJob?.lord?.lordManager?.map;
        if (map != null && map.MpComp()?.factionData?.ContainsKey(lordFaction.loadID) == true)
        {
            map.PushFaction(lordFaction, force: true);
            pushedMap = map;
        }
        else
        {
            FactionExtensions.PushFaction(null, lordFaction, force: true);
        }
        return true;
    }

    public static FactionWorldData GetFactionWorldData(Faction faction)
    {
        if (faction == null || Multiplayer.game == null || Multiplayer.WorldComp == null)
            return null;
        return Multiplayer.WorldComp.factionData.TryGetValue(faction.loadID, out var data) ? data : null;
    }

    public static Map FindPrimaryMapForFaction(Faction faction)
    {
        if (faction == null || Find.Maps == null)
            return null;

        Map firstHome = null;
        Map firstAny = null;
        var maps = Find.Maps;
        for (int i = 0; i < maps.Count; i++)
        {
            var m = maps[i];
            if (m == null || m.ParentFaction != faction) continue;

            if (firstAny == null || m.uniqueID < firstAny.uniqueID)
                firstAny = m;

            if (m.Parent is Settlement && (firstHome == null || m.uniqueID < firstHome.uniqueID))
                firstHome = m;
        }

        return firstHome ?? firstAny;
    }

    public static int ComputeSeedClockForFaction(Faction faction)
    {
        var primaryMap = FindPrimaryMapForFaction(faction);
        if (primaryMap != null)
        {
            var asyncTime = primaryMap.AsyncTime();
            if (asyncTime != null)
                return asyncTime.mapTicks;
        }

        if (Multiplayer.game != null && Multiplayer.AsyncWorldTime != null)
            return Multiplayer.AsyncWorldTime.worldTicks;

        return Find.TickManager?.TicksGame ?? 0;
    }

    public static int GetFactionClock(Faction faction)
    {
        if (!IsMultifactionActive || !IsRealPlayerFaction(faction))
            return Find.TickManager?.TicksGame ?? 0;

        var fwd = GetFactionWorldData(faction);
        if (fwd == null)
            return Find.TickManager?.TicksGame ?? 0;

        if (fwd.factionActiveTicks < 0)
            fwd.factionActiveTicks = IdeoClockMath.SeedActiveTicks(fwd.factionActiveTicks, ComputeSeedClockForFaction(faction));

        return fwd.factionActiveTicks;
    }

    public static FactionRitualState GetOrCreateRitualState(Faction faction, int ritualPreceptId)
    {
        var fwd = GetFactionWorldData(faction);
        if (fwd == null)
            return null;

        fwd.ritualStates ??= new Dictionary<int, FactionRitualState>();
        if (!fwd.ritualStates.TryGetValue(ritualPreceptId, out var state) || state == null)
        {
            state = new FactionRitualState();
            fwd.ritualStates[ritualPreceptId] = state;
        }
        return state;
    }

    // M1 coordination hook: called right after mapTicks++ in AsyncTimeComp.Tick().
    public static void OnMapTicked(Map map)
    {
        if (!IsMultifactionActive || map == null)
            return;

        var faction = map.ParentFaction;
        if (!IsRealPlayerFaction(faction))
            return;

        var fwd = GetFactionWorldData(faction);
        if (fwd == null)
            return;

        int mapTicks = map.AsyncTime()?.mapTicks ?? Find.TickManager?.TicksGame ?? 0;
        int fallbackSeed = mapTicks > 0 ? mapTicks - 1 : 0;

        IdeoClockMath.AdvanceFactionClock(
            ref fwd.factionActiveTicks,
            ref fwd.lastActiveAdvanceMpTick,
            ref fwd.activeAdvancesThisMpTick,
            ref fwd.lastAdvanceSourceId,
            ref fwd.curSourceAdvancesThisMpTick,
            TickPatch.Timer,
            map.uniqueID,
            fallbackSeed);
    }

    // M1 coordination hook: called right after worldTicks++ in AsyncWorldTimeComp.Tick().
    public static void OnWorldTicked()
    {
        if (!IsMultifactionActive || Find.FactionManager == null || Multiplayer.WorldComp == null)
            return;

        var maps = Find.Maps;
        int worldTicks = Multiplayer.AsyncWorldTime?.worldTicks ?? Find.TickManager?.TicksGame ?? 0;
        int fallbackSeed = worldTicks > 0 ? worldTicks - 1 : 0;

        var spectator = Multiplayer.WorldComp.spectatorFaction;
        var factions = Find.FactionManager.AllFactionsListForReading;

        // Collect real player factions with no active map, sorted deterministically by loadID
        List<Faction> maplessFactions = null;
        for (int i = 0; i < factions.Count; i++)
        {
            var f = factions[i];
            if (f == null || !f.IsPlayer || f == spectator) continue;

            bool hasActiveMap = false;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    if (maps[m]?.ParentFaction == f)
                    {
                        hasActiveMap = true;
                        break;
                    }
                }
            }

            if (!hasActiveMap)
            {
                maplessFactions ??= new List<Faction>(2);
                maplessFactions.Add(f);
            }
        }

        if (maplessFactions == null)
            return;

        maplessFactions.Sort((a, b) => a.loadID.CompareTo(b.loadID));

        for (int i = 0; i < maplessFactions.Count; i++)
        {
            var fwd = GetFactionWorldData(maplessFactions[i]);
            if (fwd == null) continue;

            IdeoClockMath.AdvanceFactionClock(
                ref fwd.factionActiveTicks,
                ref fwd.lastActiveAdvanceMpTick,
                ref fwd.activeAdvancesThisMpTick,
                ref fwd.lastAdvanceSourceId,
                ref fwd.curSourceAdvancesThisMpTick,
                TickPatch.Timer,
                -1,
                fallbackSeed);
        }
    }

    public static bool IsIdeoSharedByMultipleRealPlayerFactions(Ideo ideo)
    {
        if (ideo == null || Find.FactionManager == null)
            return false;

        var spectator = Multiplayer.WorldComp?.spectatorFaction;
        var factions = Find.FactionManager.AllFactionsListForReading;
        int count = 0;
        for (int i = 0; i < factions.Count; i++)
        {
            var f = factions[i];
            if (f != null && f.IsPlayer && f != spectator && f.ideos != null && f.ideos.Has(ideo))
            {
                count++;
                if (count > 1)
                    return true;
            }
        }
        return false;
    }

    public static bool IsLowestLoadIdRealPlayerWithIdeo(Faction faction, Ideo ideo)
    {
        if (faction == null || ideo == null || Find.FactionManager == null)
            return false;

        var spectator = Multiplayer.WorldComp?.spectatorFaction;
        var factions = Find.FactionManager.AllFactionsListForReading;
        int minId = int.MaxValue;
        for (int i = 0; i < factions.Count; i++)
        {
            var f = factions[i];
            if (f != null && f.IsPlayer && f != spectator && f.ideos != null && f.ideos.Has(ideo))
            {
                if (f.loadID < minId)
                    minId = f.loadID;
            }
        }
        return faction.loadID == minId;
    }

    public static Faction FindPrimaryOrFirstRealPlayerOwner(Ideo ideo)
    {
        if (ideo == null || Find.FactionManager == null)
            return null;

        var spectator = Multiplayer.WorldComp?.spectatorFaction;
        var factions = Find.FactionManager.AllFactionsListForReading;
        Faction primaryBest = null;
        Faction anyBest = null;

        for (int i = 0; i < factions.Count; i++)
        {
            var f = factions[i];
            if (f == null || !f.IsPlayer || f == spectator || f.ideos == null || !f.ideos.Has(ideo))
                continue;

            if (anyBest == null || f.loadID < anyBest.loadID)
                anyBest = f;

            if (f.ideos.IsPrimary(ideo) && (primaryBest == null || f.loadID < primaryBest.loadID))
                primaryBest = f;
        }

        return primaryBest ?? anyBest;
    }

    public static Faction ResolveRitualContextFaction(Precept_Ritual ritual)
    {
        if (ritualFactionOverride != null)
            return IsRealPlayerFaction(ritualFactionOverride) ? ritualFactionOverride : null;

        var cur = Faction.OfPlayerSilentFail;
        if (IsRealPlayerFaction(cur))
            return cur;

        return FindPrimaryOrFirstRealPlayerOwner(ritual?.ideo);
    }

    public static Faction ResolveObligationFaction(RitualObligation obligation)
    {
        if (obligation == null)
            return null;

        if (obligation.targetA.HasThing)
        {
            var thing = obligation.targetA.Thing;
            if (thing is Pawn p && IsRealPlayerFaction(p.Faction))
                return p.Faction;
            if (thing is Corpse c && IsRealPlayerFaction(c.InnerPawn?.Faction))
                return c.InnerPawn.Faction;
            if (IsRealPlayerFaction(thing.Faction))
                return thing.Faction;
        }

        if (obligation.targetA.Map != null && IsRealPlayerFaction(obligation.targetA.Map.ParentFaction))
            return obligation.targetA.Map.ParentFaction;

        if (!obligation.onlyForPawns.NullOrEmpty())
        {
            for (int i = 0; i < obligation.onlyForPawns.Count; i++)
            {
                var p = obligation.onlyForPawns[i];
                if (p != null && IsRealPlayerFaction(p.Faction))
                    return p.Faction;
            }
        }

        var owner = FindPrimaryOrFirstRealPlayerOwner(obligation.precept?.ideo);
        if (owner != null)
            return owner;

        var cur = Faction.OfPlayerSilentFail;
        return IsRealPlayerFaction(cur) ? cur : null;
    }

    public static bool TryGetEffectiveRitualState(
        Precept_Ritual ritual,
        Faction faction,
        out int cooldownUntil,
        out int lastFinished)
    {
        cooldownUntil = -1;
        lastFinished = -1;

        if (ritual == null || !IsRealPlayerFaction(faction))
            return false;

        var fwd = GetFactionWorldData(faction);
        if (fwd?.ritualStates != null && fwd.ritualStates.TryGetValue(ritual.Id, out var state) && state != null)
        {
            cooldownUntil = state.abilityOnCooldownUntilTick;
            lastFinished = state.lastFinishedTick;
            return true;
        }

        // Defense-in-depth: if multiple real player factions still share this Ideo (e.g. non-classic shared Ideo),
        // a faction with no recorded state sees clean (-1 / -1), never another faction's raw fields.
        if (IsIdeoSharedByMultipleRealPlayerFactions(ritual.ideo))
            return true;

        return false;
    }

    internal static List<(Precept_Ritual ritual, int prevCooldownUntil)> PushRitualCooldownDisplayForFaction(Faction faction)
    {
        if (faction?.ideos == null || Find.TickManager == null)
            return null;

        int factionClock = GetFactionClock(faction);
        int displayClock = Find.TickManager.TicksGame;
        List<(Precept_Ritual, int)> saved = null;

        foreach (var ideo in faction.ideos.AllIdeos)
        {
            if (ideo == null) continue;
            var precepts = ideo.PreceptsListForReading;
            for (int i = 0; i < precepts.Count; i++)
            {
                if (precepts[i] is not Precept_Ritual ritual) continue;
                if (!TryGetEffectiveRitualState(ritual, faction, out int cooldownUntil, out _))
                    continue;

                saved ??= new List<(Precept_Ritual, int)>(4);
                saved.Add((ritual, ritual.abilityOnCooldownUntilTick));
                ritual.abilityOnCooldownUntilTick =
                    IdeoClockMath.ToDisplayCooldownUntilTick(cooldownUntil, factionClock, displayClock);
            }
        }

        return saved;
    }

    internal static void PopRitualCooldownDisplay(List<(Precept_Ritual ritual, int prevCooldownUntil)> saved)
    {
        if (saved == null) return;
        for (int i = saved.Count - 1; i >= 0; i--)
            saved[i].ritual.abilityOnCooldownUntilTick = saved[i].prevCooldownUntil;
    }

    internal static List<RitualOutcomeComp_Data> MakeFreshCompDatas(RitualOutcomeEffectWorker worker)
    {
        if (worker?.def?.comps == null)
            return null;

        var list = new List<RitualOutcomeComp_Data>(worker.def.comps.Count);
        for (int i = 0; i < worker.def.comps.Count; i++)
            list.Add(worker.def.comps[i].MakeData());
        return list;
    }

    internal static List<RitualOutcomeComp_Data> GetOrCreateCompDatas(LordJob_Ritual job)
    {
        var worker = job?.Ritual?.outcomeEffect;
        if (worker?.def?.comps == null)
            return null;

        if (lordJobCompDatas.TryGetValue(job, out var existing) && existing != null && existing.Count == worker.def.comps.Count)
            return existing;

        var fresh = MakeFreshCompDatas(worker);
        if (fresh != null)
            lordJobCompDatas.AddOrUpdate(job, fresh);
        return fresh;
    }

    internal static bool TryGetSavedCompDatas(LordJob_Ritual job, out List<RitualOutcomeComp_Data> datas) =>
        lordJobCompDatas.TryGetValue(job, out datas);

    internal static void SetSavedCompDatas(LordJob_Ritual job, List<RitualOutcomeComp_Data> datas)
    {
        if (job == null) return;
        if (datas == null)
            lordJobCompDatas.Remove(job);
        else
            lordJobCompDatas.AddOrUpdate(job, datas);
    }

    internal static void RemoveCompDatas(LordJob_Ritual job)
    {
        if (job != null)
            lordJobCompDatas.Remove(job);
    }

    internal static bool HasMultipleActiveRitualsWithOutcomeEffect(RitualOutcomeEffectWorker worker)
    {
        if (worker == null || Find.Maps == null)
            return false;

        int count = 0;
        var maps = Find.Maps;
        for (int i = 0; i < maps.Count; i++)
        {
            var lords = maps[i]?.lordManager?.lords;
            if (lords == null) continue;
            for (int j = 0; j < lords.Count; j++)
            {
                if (lords[j]?.LordJob is LordJob_Ritual r && !r.ended && r.Ritual?.outcomeEffect == worker)
                {
                    count++;
                    if (count > 1)
                        return true;
                }
            }
        }
        return false;
    }

    internal static Precept MatchPreceptInClone(Precept oldPrecept, Ideo sourceIdeo, Ideo clonedIdeo)
    {
        if (oldPrecept == null || clonedIdeo == null)
            return null;

        if (sourceIdeo != null)
        {
            int targetOrdinal = 0;
            bool found = false;
            var srcList = sourceIdeo.PreceptsListForReading;
            for (int i = 0; i < srcList.Count; i++)
            {
                if (srcList[i] == oldPrecept)
                {
                    found = true;
                    break;
                }
                if (srcList[i]?.def == oldPrecept.def)
                    targetOrdinal++;
            }

            if (found)
            {
                int seen = 0;
                var dstList = clonedIdeo.PreceptsListForReading;
                for (int i = 0; i < dstList.Count; i++)
                {
                    if (dstList[i]?.def == oldPrecept.def)
                    {
                        if (seen == targetOrdinal)
                            return dstList[i];
                        seen++;
                    }
                }
            }
        }

        return clonedIdeo.GetPrecept(oldPrecept.def);
    }
}

// Persists FactionWorldData's clock & ritualStates for currentFactionId, since
// MultiplayerWorldComp.ExposeFactionData excludes currentFactionId from savedFactionData
// and rebuilds it via FactionWorldData.FromCurrent on load.
[HarmonyPatch(typeof(MultiplayerWorldComp), nameof(MultiplayerWorldComp.ExposeData))]
static class MultiplayerWorldCompExposeCurrentFactionIdeoData
{
    static void Postfix(MultiplayerWorldComp __instance)
    {
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            FactionWorldData curData = null;
            if (Find.ResearchManager != null)
            {
                foreach (var kv in __instance.factionData)
                {
                    if (kv.Value.researchManager == Find.ResearchManager)
                    {
                        curData = kv.Value;
                        break;
                    }
                }
            }

            int activeTicks = curData?.factionActiveTicks ?? -1;
            int lastAdvance = curData?.lastActiveAdvanceMpTick ?? -1;
            int advancesThisTick = curData?.activeAdvancesThisMpTick ?? 0;
            int lastSource = curData?.lastAdvanceSourceId ?? int.MinValue;
            int curSourceCount = curData?.curSourceAdvancesThisMpTick ?? 0;
            Dictionary<int, FactionRitualState> states = curData?.ritualStates;

            Scribe_Values.Look(ref activeTicks, "currentFactionActiveTicks", -1);
            Scribe_Values.Look(ref lastAdvance, "currentFactionLastActiveAdvanceMpTick", -1);
            Scribe_Values.Look(ref advancesThisTick, "currentFactionActiveAdvancesThisMpTick", 0);
            Scribe_Values.Look(ref lastSource, "currentFactionLastAdvanceSourceId", int.MinValue);
            Scribe_Values.Look(ref curSourceCount, "currentFactionCurSourceAdvancesThisMpTick", 0);
            Scribe_Collections.Look(ref states, "currentFactionRitualStates", LookMode.Value, LookMode.Deep);
        }
        else if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            if (__instance.factionData.TryGetValue(__instance.currentFactionId, out var curData) && curData != null)
            {
                Scribe_Values.Look(ref curData.factionActiveTicks, "currentFactionActiveTicks", -1);
                Scribe_Values.Look(ref curData.lastActiveAdvanceMpTick, "currentFactionLastActiveAdvanceMpTick", -1);
                Scribe_Values.Look(ref curData.activeAdvancesThisMpTick, "currentFactionActiveAdvancesThisMpTick", 0);
                Scribe_Values.Look(ref curData.lastAdvanceSourceId, "currentFactionLastAdvanceSourceId", int.MinValue);
                Scribe_Values.Look(ref curData.curSourceAdvancesThisMpTick, "currentFactionCurSourceAdvancesThisMpTick", 0);
                Scribe_Collections.Look(ref curData.ritualStates, "currentFactionRitualStates", LookMode.Value, LookMode.Deep);
                curData.ritualStates ??= new Dictionary<int, FactionRitualState>();
            }
        }
    }
}

// Deterministic one-time save migration for shared classic Ideos + spectator isolation + clock/ritual state seeding.
[HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
static class ClassicIdeoMigration
{
    [HarmonyPriority(Priority.First)]
    static void Prefix()
    {
        if (Multiplayer.Client == null || Multiplayer.game == null || Multiplayer.IsReplay
            || Multiplayer.GameComp == null || !Multiplayer.GameComp.multifaction)
            return;

        if (Find.IdeoManager == null || Find.FactionManager == null || Multiplayer.WorldComp == null)
            return;

        var spectator = Multiplayer.WorldComp.spectatorFaction;
        var realPlayerFactions = Find.FactionManager.AllFactionsListForReading
            .Where(f => f != null && f.IsPlayer && f != spectator)
            .OrderBy(f => f.loadID)
            .ToList();

        // Step A: Group real player factions by PrimaryIdeo in deterministic lowest-loadID order
        var byIdeo = new Dictionary<Ideo, List<Faction>>();
        var ideoOrder = new List<Ideo>();
        foreach (var f in realPlayerFactions)
        {
            var primary = f.ideos?.PrimaryIdeo;
            if (primary == null) continue;

            if (!byIdeo.TryGetValue(primary, out var list))
            {
                list = new List<Faction>();
                byIdeo[primary] = list;
                ideoOrder.Add(primary);
            }
            list.Add(f);
        }

        bool anySplitNeeded = ideoOrder.Any(ideo =>
            byIdeo[ideo].Count > 1 && (Find.IdeoManager.classicMode || ideo.classicMode));

        List<Map> mapsSorted = null;
        List<Pawn> allPawnsSorted = null;
        if (anySplitNeeded)
        {
            mapsSorted = Find.Maps != null
                ? Find.Maps.Where(m => m != null).OrderBy(m => m.uniqueID).ToList()
                : new List<Map>();

            var pawnSet = new HashSet<Pawn>();
            foreach (var map in mapsSorted)
            {
                var mapPawns = map.mapPawns?.AllPawns;
                if (mapPawns == null) continue;
                for (int i = 0; i < mapPawns.Count; i++)
                    if (mapPawns[i] != null)
                        pawnSet.Add(mapPawns[i]);
            }

            var worldPawns = Find.WorldPawns?.AllPawnsAliveOrDead;
            if (worldPawns != null)
            {
                for (int i = 0; i < worldPawns.Count; i++)
                    if (worldPawns[i] != null)
                        pawnSet.Add(worldPawns[i]);
            }

            allPawnsSorted = pawnSet.OrderBy(p => p.thingIDNumber).ToList();
        }

        foreach (var sharedIdeo in ideoOrder)
        {
            var sharingFactions = byIdeo[sharedIdeo];
            if (sharingFactions.Count <= 1) continue;
            if (!Find.IdeoManager.classicMode && !sharedIdeo.classicMode) continue;

            // Lowest-loadID faction (sharingFactions[0]) keeps sharedIdeo with its existing runtime state.
            for (int i = 1; i < sharingFactions.Count; i++)
            {
                var f = sharingFactions[i];
                var clone = IdeoCloner.CloneClassicIdeo(sharedIdeo, Gen.HashCombineInt(f.loadID, sharedIdeo.id));
                if (clone == null) continue;

                f.ideos.SetPrimary(clone);
                f.ideos.ideosMinor?.Remove(sharedIdeo);

                if (allPawnsSorted != null)
                {
                    for (int pIdx = 0; pIdx < allPawnsSorted.Count; pIdx++)
                    {
                        var pawn = allPawnsSorted[pIdx];
                        if (pawn.Faction != f || pawn.ideo == null || pawn.ideo.ideo != sharedIdeo)
                            continue;

                        // Direct swap (never SetIdeo: avoids Rand, apostate history, certainty reset, bed unclaim)
                        pawn.ideo.ideo = clone;
                        pawn.ideo.previousIdeos?.RemoveAll(prev => prev == sharedIdeo || prev == clone);

                        var memories = pawn.needs?.mood?.thoughts?.memories?.Memories;
                        if (memories != null)
                        {
                            for (int mIdx = 0; mIdx < memories.Count; mIdx++)
                            {
                                var mem = memories[mIdx];
                                if (mem?.sourcePrecept != null && mem.sourcePrecept.ideo == sharedIdeo)
                                    mem.sourcePrecept = IdeoIsolation.MatchPreceptInClone(mem.sourcePrecept, sharedIdeo, clone);
                            }
                        }

                        var abilities = pawn.abilities?.abilities;
                        if (abilities != null)
                        {
                            for (int aIdx = 0; aIdx < abilities.Count; aIdx++)
                            {
                                var ab = abilities[aIdx];
                                if (ab?.sourcePrecept != null && ab.sourcePrecept.ideo == sharedIdeo)
                                    ab.sourcePrecept = IdeoIsolation.MatchPreceptInClone(ab.sourcePrecept, sharedIdeo, clone);
                            }
                        }
                    }
                }

                // Remap any active LordJob_Ritual belonging to faction f from sharedIdeo to clone
                if (mapsSorted != null)
                {
                    foreach (var map in mapsSorted)
                    {
                        var lords = map.lordManager?.lords;
                        if (lords == null) continue;
                        for (int lIdx = 0; lIdx < lords.Count; lIdx++)
                        {
                            var lord = lords[lIdx];
                            if (lord?.LordJob is not LordJob_Ritual ritualJob) continue;
                            bool ownedByF = lord.faction == f || (lord.faction == null && map.ParentFaction == f);
                            if (!ownedByF || ritualJob.ritual == null || ritualJob.ritual.ideo != sharedIdeo) continue;

                            var oldRitual = ritualJob.ritual;
                            var matched = IdeoIsolation.MatchPreceptInClone(oldRitual, sharedIdeo, clone) as Precept_Ritual;
                            if (matched == null) continue;

                            ritualJob.ritual = matched;
                            if (ritualJob.obligation != null && ritualJob.obligation.precept == oldRitual)
                            {
                                oldRitual.activeObligations?.Remove(ritualJob.obligation);
                                matched.activeObligations ??= new List<RitualObligation>();
                                if (!matched.activeObligations.Contains(ritualJob.obligation))
                                    matched.activeObligations.Add(ritualJob.obligation);
                                ritualJob.obligation.precept = matched;
                            }
                        }
                    }
                }

                clone.RecacheColonistBelieverCount();
                Log.Message($"[Multiplayer] ClassicIdeoMigration: isolated faction {f.loadID} ('{f.Name}') onto cloned classic Ideo {clone.id} (from shared Ideo {sharedIdeo.id}).");
            }

            sharedIdeo.RecacheColonistBelieverCount();
        }

        // Step B: Isolate spectatorFaction if it shares a real player faction's PrimaryIdeo in classic mode
        if (spectator?.ideos?.PrimaryIdeo != null)
        {
            var specIdeo = spectator.ideos.PrimaryIdeo;
            bool sharedWithRealPlayer = realPlayerFactions.Any(f => f.ideos?.PrimaryIdeo == specIdeo);
            if (sharedWithRealPlayer && (Find.IdeoManager.classicMode || specIdeo.classicMode))
            {
                var specClone = IdeoCloner.CloneClassicIdeo(specIdeo, Gen.HashCombineInt(spectator.loadID, specIdeo.id));
                if (specClone != null)
                {
                    specClone.hidden = true;
                    specClone.initialPlayerIdeo = false;
                    spectator.ideos.SetPrimary(specClone);
                    spectator.ideos.ideosMinor?.Remove(specIdeo);
                    specIdeo.RecacheColonistBelieverCount();
                    specClone.RecacheColonistBelieverCount();
                    Log.Message($"[Multiplayer] ClassicIdeoMigration: isolated spectator faction onto hidden classic Ideo {specClone.id}.");
                }
            }
        }

        // Step C: Seed FactionWorldData.factionActiveTicks and ritualStates AFTER Step A/B split
        foreach (var f in realPlayerFactions)
        {
            var fwd = IdeoIsolation.GetFactionWorldData(f);
            if (fwd == null) continue;

            fwd.ritualStates ??= new Dictionary<int, FactionRitualState>();

            if (fwd.factionActiveTicks < 0)
                fwd.factionActiveTicks = IdeoClockMath.SeedActiveTicks(fwd.factionActiveTicks, IdeoIsolation.ComputeSeedClockForFaction(f));

            if (f.ideos == null) continue;

            foreach (var ideo in f.ideos.AllIdeos)
            {
                if (ideo == null) continue;
                bool canSeedFromRaw = !IdeoIsolation.IsIdeoSharedByMultipleRealPlayerFactions(ideo)
                    || IdeoIsolation.IsLowestLoadIdRealPlayerWithIdeo(f, ideo);
                if (!canSeedFromRaw) continue;

                var precepts = ideo.PreceptsListForReading;
                for (int pIdx = 0; pIdx < precepts.Count; pIdx++)
                {
                    if (precepts[pIdx] is not Precept_Ritual ritual) continue;
                    if (fwd.ritualStates.ContainsKey(ritual.Id)) continue;

                    if (ritual.abilityOnCooldownUntilTick > 0 || ritual.lastFinishedTick >= 0)
                    {
                        fwd.ritualStates[ritual.Id] = new FactionRitualState
                        {
                            abilityOnCooldownUntilTick = ritual.abilityOnCooldownUntilTick > 0 ? ritual.abilityOnCooldownUntilTick : -1,
                            lastFinishedTick = ritual.lastFinishedTick >= 0 ? ritual.lastFinishedTick : -1
                        };
                    }
                }
            }
        }
    }
}

// Track the casting pawn's faction across Ability.PreActivate -> Precept_Ritual.Notify_CooldownFromAbilityStarted.
[HarmonyPatch(typeof(Ability), nameof(Ability.PreActivate))]
static class AbilityPreActivateFactionContextPatch
{
    struct CastState
    {
        public bool pushed;
        public Faction prev;
    }

    static void Prefix(Ability __instance, ref CastState __state)
    {
        if (!IdeoIsolation.IsMultifactionActive) return;
        __state = new CastState
        {
            pushed = true,
            prev = IdeoIsolation.abilityCasterFactionOverride
        };
        IdeoIsolation.abilityCasterFactionOverride = __instance.pawn?.Faction;
    }

    static void Finalizer(CastState __state)
    {
        if (__state.pushed)
            IdeoIsolation.abilityCasterFactionOverride = __state.prev;
    }
}

// Record ritual ability cooldown against the owning faction's monotonic active clock.
[HarmonyPatch(typeof(Precept_Ritual), nameof(Precept_Ritual.Notify_CooldownFromAbilityStarted))]
static class PreceptRitualNotifyCooldownPatch
{
    struct CooldownState
    {
        public bool active;
        public int prevCooldownUntil;
    }

    static void Prefix(Precept_Ritual __instance, ref CooldownState __state)
    {
        if (!IdeoIsolation.IsMultifactionActive) return;
        __state.active = true;
        __state.prevCooldownUntil = __instance.abilityOnCooldownUntilTick;
    }

    static void Postfix(Precept_Ritual __instance, int cooldown, CooldownState __state)
    {
        if (!__state.active) return;

        var faction = IdeoIsolation.abilityCasterFactionOverride ?? Faction.OfPlayerSilentFail;
        bool shared = IdeoIsolation.IsIdeoSharedByMultipleRealPlayerFactions(__instance.ideo);

        if (IdeoIsolation.IsRealPlayerFaction(faction))
        {
            int until = IdeoIsolation.GetFactionClock(faction) + cooldown;
            var state = IdeoIsolation.GetOrCreateRitualState(faction, __instance.Id);
            if (state != null)
                state.abilityOnCooldownUntilTick = until;

            if (shared)
                __instance.abilityOnCooldownUntilTick = __state.prevCooldownUntil;
            else
                __instance.abilityOnCooldownUntilTick = until;
        }
        else if (shared)
        {
            __instance.abilityOnCooldownUntilTick = __state.prevCooldownUntil;
        }
    }
}

// Evaluate Precept_Ritual.TicksSinceLastPerformed against per-faction state and monotonic active clock.
[HarmonyPatch(typeof(Precept_Ritual), nameof(Precept_Ritual.TicksSinceLastPerformed), MethodType.Getter)]
static class PreceptRitualTicksSinceLastPerformedPatch
{
    static bool Prefix(Precept_Ritual __instance, ref int __result)
    {
        if (!IdeoIsolation.IsMultifactionActive) return true;

        var faction = IdeoIsolation.ResolveRitualContextFaction(__instance);
        if (!IdeoIsolation.TryGetEffectiveRitualState(__instance, faction, out _, out int lastFinished))
            return true;

        int clock = IdeoIsolation.GetFactionClock(faction);
        __result = IdeoClockMath.TicksSinceLastPerformed(lastFinished, clock);
        return false;
    }
}

// Evaluate Precept_Ritual.RepeatPenaltyActive against per-faction state and monotonic active clock.
[HarmonyPatch(typeof(Precept_Ritual), nameof(Precept_Ritual.RepeatPenaltyActive), MethodType.Getter)]
static class PreceptRitualRepeatPenaltyActivePatch
{
    static bool Prefix(Precept_Ritual __instance, ref bool __result)
    {
        if (!IdeoIsolation.IsMultifactionActive) return true;

        var faction = IdeoIsolation.ResolveRitualContextFaction(__instance);
        if (!IdeoIsolation.TryGetEffectiveRitualState(__instance, faction, out _, out int lastFinished))
            return true;

        int clock = IdeoIsolation.GetFactionClock(faction);
        __result = IdeoClockMath.IsRepeatPenaltyActive(
            __instance.isAnytime,
            __instance.def?.useRepeatPenalty ?? false,
            lastFinished,
            clock);
        return false;
    }
}

// Translate per-faction cooldown into Find.TickManager.TicksGame space around Command_Ritual.ValidateDisabledState.
[HarmonyPatch(typeof(Command_Ritual), nameof(Command_Ritual.ValidateDisabledState))]
static class CommandRitualValidateDisabledStatePatch
{
    struct SwapState
    {
        public bool swapped;
        public Precept_Ritual ritual;
        public int prevCooldownUntil;
    }

    static void Prefix(Command_Ritual __instance, ref SwapState __state)
    {
        if (!IdeoIsolation.IsMultifactionActive || __instance.ritual == null || Find.TickManager == null)
            return;

        var faction = IdeoIsolation.ResolveRitualContextFaction(__instance.ritual);
        if (!IdeoIsolation.TryGetEffectiveRitualState(__instance.ritual, faction, out int cooldownUntil, out _))
            return;

        int factionClock = IdeoIsolation.GetFactionClock(faction);
        __state = new SwapState
        {
            swapped = true,
            ritual = __instance.ritual,
            prevCooldownUntil = __instance.ritual.abilityOnCooldownUntilTick
        };
        __instance.ritual.abilityOnCooldownUntilTick =
            IdeoClockMath.ToDisplayCooldownUntilTick(cooldownUntil, factionClock, Find.TickManager.TicksGame);
    }

    static void Finalizer(SwapState __state)
    {
        if (__state.swapped && __state.ritual != null)
            __state.ritual.abilityOnCooldownUntilTick = __state.prevCooldownUntil;
    }
}

// Iterator-safe Postfix wrapping FloatMenuOptionProvider_StartRitual.GetOptionsFor so cooldown checks
// see per-faction remaining ticks translated into Find.TickManager.TicksGame space.
[HarmonyPatch(typeof(FloatMenuOptionProvider_StartRitual), nameof(FloatMenuOptionProvider_StartRitual.GetOptionsFor))]
static class FloatMenuStartRitualCooldownPatch
{
    static IEnumerable<FloatMenuOption> Postfix(IEnumerable<FloatMenuOption> __result)
    {
        if (!IdeoIsolation.IsMultifactionActive)
        {
            foreach (var opt in __result)
                yield return opt;
            yield break;
        }

        var faction = Faction.OfPlayerSilentFail;
        if (!IdeoIsolation.IsRealPlayerFaction(faction))
        {
            foreach (var opt in __result)
                yield return opt;
            yield break;
        }

        using var enumerator = __result.GetEnumerator();
        while (true)
        {
            bool moved;
            FloatMenuOption current;
            var saved = IdeoIsolation.PushRitualCooldownDisplayForFaction(faction);
            try
            {
                moved = enumerator.MoveNext();
                current = moved ? enumerator.Current : null;
            }
            finally
            {
                IdeoIsolation.PopRitualCooldownDisplay(saved);
            }

            if (!moved)
                yield break;

            yield return current;
        }
    }
}

// Per-LordJob_Ritual isolated outcomeEffect.compDatas + lord faction context during LordJobTick.
[HarmonyPatch(typeof(LordJob_Ritual), nameof(LordJob_Ritual.LordJobTick))]
static class LordJobRitualTickCompDatasPatch
{
    struct SwapState
    {
        public bool swapped;
        public RitualOutcomeEffectWorker worker;
        public List<RitualOutcomeComp_Data> prevCompDatas;
        public bool pushedFaction;
        public Map pushedMap;
    }

    static void Prefix(LordJob_Ritual __instance, ref SwapState __state)
    {
        if (!IdeoIsolation.IsMultifactionActive) return;

        var lordFaction = __instance.lord?.faction;
        if (IdeoIsolation.TryPushLordFaction(__instance, lordFaction, out var pushedMap))
        {
            __state.pushedFaction = true;
            __state.pushedMap = pushedMap;
        }

        var worker = __instance.Ritual?.outcomeEffect;
        if (worker == null) return;

        var isolated = IdeoIsolation.GetOrCreateCompDatas(__instance);
        if (isolated == null) return;

        __state.swapped = true;
        __state.worker = worker;
        __state.prevCompDatas = worker.compDatas;
        worker.compDatas = isolated;
    }

    static void Finalizer(SwapState __state)
    {
        if (__state.swapped && __state.worker != null)
            __state.worker.compDatas = __state.prevCompDatas;

        if (__state.pushedFaction)
            __state.pushedMap.PopFaction();
    }
}

// Per-LordJob_Ritual isolated outcomeEffect.compDatas + per-faction lastFinishedTick + lord faction context during ApplyOutcome.
[HarmonyPatch(typeof(LordJob_Ritual), nameof(LordJob_Ritual.ApplyOutcome))]
static class LordJobRitualApplyOutcomePatch
{
    struct OutcomeState
    {
        public bool active;
        public bool willFinish;
        public Faction lordFaction;
        public Faction prevFactionOverride;
        public int prevLastFinishedTick;
        public bool swappedCompDatas;
        public RitualOutcomeEffectWorker worker;
        public List<RitualOutcomeComp_Data> prevCompDatas;
        public bool pushedFaction;
        public Map pushedMap;
    }

    static void Prefix(LordJob_Ritual __instance, float progress, bool cancelled, ref OutcomeState __state)
    {
        if (!IdeoIsolation.IsMultifactionActive) return;

        var lordFaction = __instance.lord?.faction ?? Faction.OfPlayerSilentFail;
        __state = new OutcomeState
        {
            active = true,
            willFinish = !__instance.ended && __instance.RitualFinished(progress, cancelled),
            lordFaction = lordFaction,
            prevFactionOverride = IdeoIsolation.ritualFactionOverride,
            prevLastFinishedTick = __instance.ritual?.lastFinishedTick ?? -1
        };

        if (IdeoIsolation.TryPushLordFaction(__instance, lordFaction, out var pushedMap))
        {
            __state.pushedFaction = true;
            __state.pushedMap = pushedMap;
        }

        IdeoIsolation.ritualFactionOverride = lordFaction;

        var worker = __instance.Ritual?.outcomeEffect;
        if (worker != null)
        {
            var isolated = IdeoIsolation.GetOrCreateCompDatas(__instance);
            if (isolated != null)
            {
                __state.swappedCompDatas = true;
                __state.worker = worker;
                __state.prevCompDatas = worker.compDatas;
                worker.compDatas = isolated;
            }
        }
    }

    static void Postfix(LordJob_Ritual __instance, OutcomeState __state)
    {
        if (!__state.active) return;

        if (__state.willFinish && __instance.ritual != null)
        {
            bool shared = IdeoIsolation.IsIdeoSharedByMultipleRealPlayerFactions(__instance.ritual.ideo);
            if (IdeoIsolation.IsRealPlayerFaction(__state.lordFaction))
            {
                int factionClock = IdeoIsolation.GetFactionClock(__state.lordFaction);
                var state = IdeoIsolation.GetOrCreateRitualState(__state.lordFaction, __instance.ritual.Id);
                if (state != null)
                    state.lastFinishedTick = factionClock;

                if (shared)
                    __instance.ritual.lastFinishedTick = __state.prevLastFinishedTick;
                else
                    __instance.ritual.lastFinishedTick = factionClock;
            }
            else if (shared)
            {
                __instance.ritual.lastFinishedTick = __state.prevLastFinishedTick;
            }
        }
    }

    static void Finalizer(LordJob_Ritual __instance, OutcomeState __state)
    {
        if (!__state.active) return;

        IdeoIsolation.ritualFactionOverride = __state.prevFactionOverride;

        if (__state.swappedCompDatas && __state.worker != null)
            __state.worker.compDatas = __state.prevCompDatas;

        if (__instance.ended)
            IdeoIsolation.RemoveCompDatas(__instance);

        if (__state.pushedFaction)
            __state.pushedMap.PopFaction();
    }
}

// Persist each LordJob_Ritual's isolated compDatas across save/reload/join-points.
[HarmonyPatch(typeof(LordJob_Ritual), nameof(LordJob_Ritual.ExposeData))]
static class LordJobRitualExposeCompDatasPatch
{
    static void Postfix(LordJob_Ritual __instance)
    {
        if (Multiplayer.game == null || Multiplayer.GameComp is not { multifaction: true })
            return;

        if (Scribe.mode == LoadSaveMode.Saving)
        {
            IdeoIsolation.TryGetSavedCompDatas(__instance, out var list);
            Scribe_Collections.Look(ref list, "mpCompDatas", LookMode.Deep);
        }
        else if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            List<RitualOutcomeComp_Data> list = null;
            Scribe_Collections.Look(ref list, "mpCompDatas", LookMode.Deep);
            if (list != null)
                IdeoIsolation.SetSavedCompDatas(__instance, list);
        }
        else if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            if (IdeoIsolation.TryGetSavedCompDatas(__instance, out var list) && list != null)
            {
                int expected = __instance.Ritual?.outcomeEffect?.def?.comps?.Count ?? -1;
                if (expected >= 0 && list.Count != expected)
                    IdeoIsolation.RemoveCompDatas(__instance);
            }
        }
    }
}

// Guard RitualBehaviorWorker.TryExecuteOn -> outcomeEffect.ResetCompDatas() so starting a second
// concurrent ritual never wipes an already-running ritual's compDatas.
[HarmonyPatch(typeof(RitualBehaviorWorker), nameof(RitualBehaviorWorker.TryExecuteOn))]
static class RitualBehaviorTryExecuteOnGuardPatch
{
    static void Prefix(ref bool __state)
    {
        if (!IdeoIsolation.IsMultifactionActive) return;
        __state = true;
        IdeoIsolation.inTryExecuteOnDepth++;
    }

    static void Finalizer(bool __state)
    {
        if (__state && IdeoIsolation.inTryExecuteOnDepth > 0)
            IdeoIsolation.inTryExecuteOnDepth--;
    }
}

[HarmonyPatch(typeof(RitualOutcomeEffectWorker), nameof(RitualOutcomeEffectWorker.ResetCompDatas))]
static class RitualOutcomeResetCompDatasGuardPatch
{
    static bool Prefix(RitualOutcomeEffectWorker __instance)
    {
        if (IdeoIsolation.inTryExecuteOnDepth > 0
            && IdeoIsolation.IsMultifactionActive
            && IdeoIsolation.HasMultipleActiveRitualsWithOutcomeEffect(__instance))
            return false;

        return true;
    }
}

// Tick player Ideos under their owning real player faction context in multifaction MP instead of Spectator.
[HarmonyPatch(typeof(IdeoManager), nameof(IdeoManager.IdeoManagerTick))]
static class IdeoManagerTickMultifactionPatch
{
    static bool Prefix(IdeoManager __instance)
    {
        if (!IdeoIsolation.IsMultifactionActive)
            return true;

        var ideos = __instance.ideos;
        for (int i = 0; i < ideos.Count; i++)
        {
            Ideo ideo = ideos[i];
            if (ideo == null) continue;

            var owner = IdeoIsolation.FindPrimaryOrFirstRealPlayerOwner(ideo);
            if (owner != null)
            {
                FactionExtensions.PushFaction(null, owner, force: true);
                try
                {
                    ideo.IdeoTick();
                }
                finally
                {
                    FactionExtensions.PopFaction();
                }
            }
            else
            {
                ideo.IdeoTick();
            }
        }

        var toRemove = __instance.toRemove;
        for (int num = toRemove.Count - 1; num >= 0; num--)
        {
            Ideo ideo = toRemove[num];
            toRemove.RemoveAt(num);
            __instance.Remove(ideo);
        }

        return false;
    }
}

// Stamp new RitualObligations with the owning faction's monotonic active clock so paused players'
// obligations (e.g. funerals) do not expire while another player ticks at 3x.
[HarmonyPatch(typeof(RitualObligation), MethodType.Constructor,
    typeof(Precept_Ritual), typeof(TargetInfo), typeof(TargetInfo), typeof(TargetInfo))]
static class RitualObligationCtorClockPatch
{
    static void Postfix(RitualObligation __instance)
    {
        if (!IdeoIsolation.IsMultifactionActive) return;

        var owner = IdeoIsolation.ResolveObligationFaction(__instance);
        if (owner != null)
            __instance.triggeredTick = IdeoIsolation.GetFactionClock(owner);
    }
}

[HarmonyPatch(typeof(RitualObligation), nameof(RitualObligation.TicksUntilExpiration), MethodType.Getter)]
static class RitualObligationTicksUntilExpirationPatch
{
    static bool Prefix(RitualObligation __instance, ref int __result)
    {
        if (!IdeoIsolation.IsMultifactionActive) return true;

        var owner = IdeoIsolation.ResolveObligationFaction(__instance);
        if (owner == null) return true;

        int clock = IdeoIsolation.GetFactionClock(owner);
        __result = IdeoClockMath.ObligationTicksUntilExpiration(__instance.triggeredTick, RitualObligation.DaysToExpire, clock);
        return false;
    }
}

[HarmonyPatch(typeof(RitualObligation), nameof(RitualObligation.ActiveForTicks), MethodType.Getter)]
static class RitualObligationActiveForTicksPatch
{
    static bool Prefix(RitualObligation __instance, ref int __result)
    {
        if (!IdeoIsolation.IsMultifactionActive) return true;

        var owner = IdeoIsolation.ResolveObligationFaction(__instance);
        if (owner == null) return true;

        int clock = IdeoIsolation.GetFactionClock(owner);
        __result = IdeoClockMath.ObligationActiveForTicks(__instance.triggeredTick, clock);
        return false;
    }
}
