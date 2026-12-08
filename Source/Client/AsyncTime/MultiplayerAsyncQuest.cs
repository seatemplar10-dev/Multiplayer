using HarmonyLib;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Verse;

namespace Multiplayer.Client.Comp
{

    [HarmonyPatch(typeof(SettlementAbandonUtility), nameof(SettlementAbandonUtility.Abandon))]
    static class RemoveMapCacheOnAbandon
    {
        static void Prefix(MapParent settlement)
        {
            if (Multiplayer.Client == null) return;
            if (!Multiplayer.GameComp.asyncTime) return;

            var mapAsyncTimeComp = settlement.Map.AsyncTime();
            if (mapAsyncTimeComp != null)
            {
                MultiplayerAsyncQuest.TryRemoveCachedMap(mapAsyncTimeComp);
            }
        }
    }

    [HarmonyPatch(typeof(QuestGen), nameof(QuestGen.Generate))]
    static class CacheQuestAfterGeneration
    {
        static void Postfix(ref Quest __result)
        {
            if (Multiplayer.Client == null) return;

            MultiplayerAsyncQuest.RecordQuestOwnerOnGenerate(__result);

            if (!Multiplayer.GameComp.asyncTime) return;

            MultiplayerAsyncQuest.CacheQuest(__result);
        }
    }

    [HarmonyPatch(typeof(QuestManager), nameof(QuestManager.QuestManagerTick))]
    [HarmonyPriority(Priority.Last)]
    static class DisableQuestManagerTickTest
    {
        static bool Prefix()
        {
            if (Multiplayer.Client == null) return true;
            if (!Multiplayer.GameComp.asyncTime) return true;

            //Only tick world quest during world time
            MultiplayerAsyncQuest.TickWorldQuests();
            return false;
        }
    }

    //Clear Cache then Cache all quests on game load
    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    [HarmonyPriority(Priority.Last)]
    static class SetupAsyncTimeLookupForQuests
    {
        static void Postfix()
        {
            if (Multiplayer.Client == null) return;
            if (!Multiplayer.GameComp.asyncTime) return;

            MultiplayerAsyncQuest.Reset();

            foreach (var quest in Find.QuestManager.QuestsListForReading)
            {
                MultiplayerAsyncQuest.CacheQuest(quest);
            }
        }
    }

    [HarmonyPatch]
    static class SetContextForQuest
    {
        static IEnumerable<MethodInfo> TargetMethods()
        {
            yield return AccessTools.PropertyGetter(typeof(Quest), nameof(Quest.TicksSinceAppeared));
            yield return AccessTools.PropertyGetter(typeof(Quest), nameof(Quest.TicksSinceAccepted));
            yield return AccessTools.PropertyGetter(typeof(Quest), nameof(Quest.TicksSinceCleanup));
            yield return AccessTools.Method(typeof(Quest), nameof(Quest.SetInitiallyAccepted));
            yield return AccessTools.Method(typeof(Quest), nameof(Quest.CleanupQuestParts));
        }

        static void Prefix(Quest __instance, ref AsyncTimeComp __state)
        {
            if (Multiplayer.Client == null) return;
            if (!Multiplayer.GameComp.asyncTime) return;

            __state = MultiplayerAsyncQuest.TryGetCachedQuestMap(__instance);
            __state?.PreContext();
        }

        // Finalizer, not Postfix: an exception in the original would skip a Postfix and leave the map context open
        // (Rand pushed, faction pushed, sim guards / C9 pin on; review 19 Oct, FIXES row 97)
        static void Finalizer(AsyncTimeComp __state) => __state?.PostContext();
    }

    [HarmonyPatch(typeof(Quest), nameof(Quest.Accept))]
    static class SetContextForAccept
    {
        static void Prefix(Quest __instance, Pawn by, ref AsyncTimeComp __state)
        {
            if (Multiplayer.Client == null) return;

            MultiplayerAsyncQuest.RecordQuestOwnerOnAccept(__instance, by);

            //Make sure quest is accepted and async time is enabled and there are parts to this quest
            if (__instance.State != QuestState.NotYetAccepted || !Multiplayer.GameComp.asyncTime || __instance.parts == null) return;

            __state = MultiplayerAsyncQuest.CacheQuest(__instance);
            __state?.PreContext();
        }

        // Finalizer, not Postfix: an exception in the original would skip a Postfix and leave the map context open
        // (Rand pushed, faction pushed, sim guards / C9 pin on; review 19 Oct, FIXES row 97)
        static void Finalizer(AsyncTimeComp __state) => __state?.PostContext();
    }

    [HarmonyPatch(typeof(Quest), nameof(Quest.End))]
    static class RemoveQuestFromCacheOnQuestEnd
    {
        static void Postfix(Quest __instance)
        {
            if (Multiplayer.Client == null) return;
            MultiplayerAsyncQuest.TryRemoveCachedQuest(__instance);
        }
    }

    // A25: Prune saved quest owner entry when QuestManager removes a quest.
    [HarmonyPatch(typeof(QuestManager), nameof(QuestManager.Remove))]
    static class PruneQuestOwnerOnRemove
    {
        static void Postfix(Quest quest)
        {
            if (Multiplayer.Client == null || quest == null) return;
            Multiplayer.WorldComp?.questOwnerFactionIds?.Remove(quest.id);
        }
    }

    // A25 (LabOff row 558): Push owning real player faction during Quest.QuestTick and Quest.Notify_SignalReceived
    // ONLY when Faction.OfPlayer == spectatorFaction, using minimal owner chain (saved ID -> AccepterPawn.Faction -> null).
    // Default-OFF for Field (EnableQuestOwnerPush = false) until V4 2-PC Codex F-0735 soak passes.
    [HarmonyPatch]
    static class PushQuestOwnerContextPatch
    {
        static IEnumerable<MethodInfo> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Quest), nameof(Quest.QuestTick));
            yield return AccessTools.Method(typeof(Quest), nameof(Quest.Notify_SignalReceived), new[] { typeof(Signal) });
        }

        static void Prefix(Quest __instance, out bool __state)
        {
            __state = false;
            if (!MultiplayerAsyncQuest.EnableQuestOwnerPush) return;
            if (Multiplayer.Client == null || Multiplayer.GameComp is not { multifaction: true }) return;
            var worldComp = Multiplayer.WorldComp;
            if (worldComp == null || __instance == null) return;
            if (Faction.OfPlayerSilentFail != worldComp.spectatorFaction) return;
            if (LabOff.Row(558)) return;

            var owner = MultiplayerAsyncQuest.ResolveQuestOwnerFaction(__instance, worldComp);
            if (owner == null) return;

            FactionExtensions.PushFaction(null, owner);
            __state = true;
        }

        static void Finalizer(bool __state)
        {
            if (__state && FactionContext.stack.Count > 0)
                FactionExtensions.PopFaction();
        }
    }

    public static class MultiplayerAsyncQuest
    {
        // A25 (LabOff row 558): Field gate rule (Judge 3) — default OFF until V4 2-PC Codex F-0735 soak passes;
        // once green, flip to true with LabOff.Row(558) as its lab kill-switch.
        public static bool EnableQuestOwnerPush = false;

        //Probably should move this to a class so its not a Dictionary of Lists
        private static readonly Dictionary<AsyncTimeComp, List<Quest>> mapQuestsCache = new Dictionary<AsyncTimeComp, List<Quest>>();
        private static readonly List<Quest> worldQuestsCache = new List<Quest>();

        internal static bool IsRealPlayerFaction(Faction faction, MultiplayerWorldComp worldComp) =>
            faction is { IsPlayer: true } && worldComp != null && faction != worldComp.spectatorFaction;

        internal static void RecordQuestOwnerOnGenerate(Quest quest)
        {
            if (quest == null || Multiplayer.GameComp is not { multifaction: true }) return;
            var worldComp = Multiplayer.WorldComp;
            if (worldComp == null) return;

            var current = Faction.OfPlayerSilentFail;
            if (IsRealPlayerFaction(current, worldComp))
                worldComp.questOwnerFactionIds[quest.id] = current.loadID;
        }

        internal static void RecordQuestOwnerOnAccept(Quest quest, Pawn by)
        {
            if (quest == null || quest.State != QuestState.NotYetAccepted || Multiplayer.GameComp is not { multifaction: true }) return;
            var worldComp = Multiplayer.WorldComp;
            if (worldComp == null) return;

            var owner = IsRealPlayerFaction(by?.Faction, worldComp)
                ? by.Faction
                : IsRealPlayerFaction(Faction.OfPlayerSilentFail, worldComp)
                    ? Faction.OfPlayerSilentFail
                    : null;

            if (owner != null)
                worldComp.questOwnerFactionIds[quest.id] = owner.loadID;
        }

        internal static Faction ResolveQuestOwnerFaction(Quest quest, MultiplayerWorldComp worldComp)
        {
            if (quest == null || worldComp == null || Find.FactionManager == null) return null;

            int? ownerId = QuestOwnerCore.ResolveOwnerFactionId(
                quest.id,
                worldComp.questOwnerFactionIds,
                quest.AccepterPawn?.Faction?.loadID,
                id => IsRealPlayerFaction(Find.FactionManager.GetById(id), worldComp));

            return ownerId.HasValue ? Find.FactionManager.GetById(ownerId.Value) : null;
        }

        //List of quest parts that have mapParent as field
        private static readonly List<Type> questPartsToCheck = new List<Type>()
        {
            typeof(QuestPart_DropPods),
            typeof(QuestPart_SpawnThing),
            typeof(QuestPart_PawnsArrive),
            typeof(QuestPart_Incident),
            typeof(QuestPart_RandomRaid),
            typeof(QuestPart_ThreatsGenerator),
            typeof(QuestPart_Infestation),
            typeof(QuestPart_GameCondition),
            typeof(QuestPart_JoinPlayer),
            typeof(QuestPart_TrackWhenExitMentalState),
            typeof(QuestPart_RequirementsToAcceptBedroom),
            typeof(QuestPart_MechCluster),
            typeof(QuestPart_DropMonumentMarkerCopy),
            typeof(QuestPart_PawnsAvailable)
        };

        /// <summary>
        /// Tries to remove Map from cache, then moves all Quests cached to that map to WorldQuestsCache
        /// </summary>
        /// <param name="mapAsyncTimeComp">Map to remove</param>
        /// <returns>If map is found in cache</returns>
        public static bool TryRemoveCachedMap(AsyncTimeComp mapAsyncTimeComp)
        {
            var worldComp = Multiplayer.Client != null && Multiplayer.GameComp is { multifaction: true }
                ? Multiplayer.WorldComp
                : null;
            var mapOwner = mapAsyncTimeComp?.map?.ParentFaction;
            bool recordOwner = IsRealPlayerFaction(mapOwner, worldComp);

            return QuestOwnerCore.MoveMapQuestsToWorld(
                mapQuestsCache,
                worldQuestsCache,
                mapAsyncTimeComp,
                recordOwner
                    ? q =>
                    {
                        if (!worldComp.questOwnerFactionIds.ContainsKey(q.id))
                            worldComp.questOwnerFactionIds[q.id] = mapOwner.loadID;
                    }
                    : null);
        }

        /// <summary>
        /// Tries to remove Quest from Map and World cache (A24: removes from every map list and world list)
        /// </summary>
        /// <param name="quest">Quest to remove</param>
        /// <returns>If quest is found in cache</returns>
        public static bool TryRemoveCachedQuest(Quest quest)
            => QuestOwnerCore.RemoveQuest(mapQuestsCache, worldQuestsCache, quest);

        /// <summary>
        /// Attempts to get the MapAsyncTimeComp cached for that quest
        /// </summary>
        /// <param name="quest">Quest to find MapAsyncTimeComp for</param>
        /// <returns>MapAsyncTimeComp for that quest or Null if not found</returns>
        public static AsyncTimeComp TryGetCachedQuestMap(Quest quest)
        {
            if (!Multiplayer.GameComp.asyncTime || quest == null) return null;
            return mapQuestsCache.FirstOrDefault(x => x.Value.Contains(quest)).Key;
        }

        /// <summary>
        /// Determines if a quest has a MapAsyncTimeComp, if it does it will cache it to the mapQuestsCache otherwise to worldQuestsCache
        /// </summary>
        /// <param name="quest">Quest to Cache</param>
        /// <returns>MapAsyncTimeComp for that quest or Null if not found</returns>
        public static AsyncTimeComp CacheQuest(Quest quest)
        {
            if (!Multiplayer.GameComp.asyncTime || quest == null) return null;

            //Check if quest targets players map
            var mapAsyncTimeComp = TryGetQuestMap(quest);

            //if it does add it to the cache for that map
            if (mapAsyncTimeComp != null)
            {
                UpsertQuestMap(mapAsyncTimeComp, quest);
                if (MpVersion.IsDebug)
                    Log.Message($"Info: Found AsyncTimeMap: '{mapAsyncTimeComp.map.Parent.Label}' for Quest: '{quest.name}'");
            }
            //if it doesn't add it to the world quest list (A23: deduplicate before adding to prevent 2x ticking)
            else
            {
                QuestOwnerCore.AddWorldQuest(mapQuestsCache, worldQuestsCache, quest);
                if (MpVersion.IsDebug)
                    Log.Message($"Info: Could not find AsyncTimeMap for Quest: '{quest.name}'");
            }

            return mapAsyncTimeComp;
        }

        /// <summary>
        /// Clears all cache for both mapQuestsCache and worldQuestsCache as they are static and requires manually clearing on load
        /// </summary>
        public static void Reset()
        {
            mapQuestsCache.Clear();
            worldQuestsCache.Clear();
        }

        /// <summary>
        /// Runs QuestTick() on all quests cached for worldQuestsCache
        /// </summary>
        public static void TickWorldQuests()
        {
            TickQuests(worldQuestsCache);
        }

        /// <summary>
        /// Runs QuestTick() on all quests cached for a specific map
        /// </summary>
        /// <param name="mapAsyncTimeComp">Map to tick Quests for</param>
        public static void TickMapQuests(AsyncTimeComp mapAsyncTimeComp)
        {
            if (mapQuestsCache.TryGetValue(mapAsyncTimeComp, out var quests))
            {
                TickQuests(quests);
            }
        }

        /// <summary>
        /// Runs QuestTick() on all quests passed
        /// </summary>
        /// <param name="quests">Quests to run QuestTick() on</param>
        private static void TickQuests(IEnumerable<Quest> quests)
        {
            foreach (var quest in quests.ToList())
            {
                quest.QuestTick();
            }
        }

        /// <summary>
        /// Attempts to find the map the quest will target, via its Quest Parts. Filtering on Map.IsPlayerHome and then check if it contains a MapAsyncTimeComp
        /// </summary>
        /// <param name="quest">Quest to check Map Parts on</param>
        /// <returns>MapAsyncTimeComp for that quest or Null if not found</returns>
        private static AsyncTimeComp TryGetQuestMap(Quest quest)
        {
            //Really terrible way to determine if any quest parts have a map which also has an async time
            foreach (var part in quest.parts.Where(x => x != null && questPartsToCheck.Contains(x.GetType())))
            {
                if (part.GetType().GetField("mapParent")?.GetValue(part) is MapParent { Map: not null } mapParent)
                {
                    bool isPlayerHome;
                    if (mapParent.Faction is { IsPlayer: true })
                    {
                        using (MpScope.PushFaction(mapParent.Faction))
                            isPlayerHome = mapParent.Map.IsPlayerHome;
                    }
                    else
                    {
                        isPlayerHome = mapParent.Map.IsPlayerHome;
                    }

                    var mapAsyncTimeComp = isPlayerHome ? mapParent.Map.AsyncTime() : null;
                    if (mapAsyncTimeComp != null) return mapAsyncTimeComp;
                }
            }

            return null;
        }

        /// <summary>
        /// Attempts to update or insert a new cache for a Map and Quest, will always attempt to remove the quest before adding in case it existed on another map.
        /// </summary>
        /// <param name="mapAsyncTimeComp">Map that will hold the quest</param>
        /// <param name="quest">Quest for the map</param>
        private static void UpsertQuestMap(AsyncTimeComp mapAsyncTimeComp, Quest quest)
        {
            //if there is more then one map with the quest something went wrong - removes quest object in case it changes map
            TryRemoveCachedQuest(quest);

            if (mapQuestsCache.TryGetValue(mapAsyncTimeComp, out var quests))
            {
                quests.Add(quest);
            }
            else
            {
                mapQuestsCache[mapAsyncTimeComp] = new List<Quest> { quest };
            }
        }
    }
}
