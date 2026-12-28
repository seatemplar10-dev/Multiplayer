namespace Multiplayer.Client.Util;

public enum StatCacheRoute
{
    Sim = 0,
    Ui = 1,
    Bypass = 2
}

public enum LocalIdBucket
{
    Synced = 0,
    OrderLocal = 1,
    NonSimIsolated = 2
}

// Pure deterministic policy helpers for Multiplayer Engine Walls 1–4 (linked directly into Tests.csproj).
public static class EngineWallsCore
{
    // Separate negative ID ceiling for non-simulation/UI-isolated IDs (Vlad Wall 1 refinement).
    // Regular UI order construction (right-click jobs/bills resolved via CrossRefHandler_Clear_Patch) uses -2 downward;
    // non-sim background/ExecuteWhenFinished/off-thread allocations use -1,000,000,000 downward and trigger a save/sim alarm if leaked.
    public const int NonSimLocalIdStart = -1_000_000_000;

    // Wall 1A: StatWorker.temporaryStatCache routing.
    // Simulation (main thread + Ticking/ExecutingCmds/SimulatingLongEvent) exclusively owns worker.temporaryStatCache.
    // UI/non-sim main-thread reads use a separate per-worker UI cache so they can NEVER evict simulation cache entries.
    // Off-thread reads (Waylith parallel pre-draw) bypass caching completely (zero Dictionary races).
    public static StatCacheRoute ResolveStatCacheRoute(
        bool inMp,
        bool mainThread,
        bool ticking,
        bool executingCmds,
        bool simulatingLongEvent)
    {
        if (!inMp) return StatCacheRoute.Sim;
        if (!mainThread) return StatCacheRoute.Bypass;
        if (ticking || executingCmds || simulatingLongEvent) return StatCacheRoute.Sim;
        return StatCacheRoute.Ui;
    }

    // Wall 1B: WealthWatcher.ForceRecount positive simulation gate.
    // Keeps Map.FinalizeLoading's ForceRecount(allowDuringInit: true) working during MapInitializing (!isPlaying)
    // while blocking UI/non-sim recounts (even if a mod passes allowDuringInit: true during ProgramState.Playing).
    public static bool AllowWealthForceRecount(
        bool inMp,
        bool allowDuringInit,
        bool isPlaying,
        bool mainThread,
        bool ticking,
        bool executingCmds,
        bool simulatingLongEvent)
    {
        if (!inMp) return true;
        if (allowDuringInit && !isPlaying) return true;
        return mainThread && (ticking || executingCmds || simulatingLongEvent);
    }

    // Wall 1C: Local ID bucketing for UniqueIDsManager.GetNextID.
    // Preserves synced IDs during main-thread simulation, marked ExecuteWhenFinished queues, Game.LoadGame, and non-UI Scribe loads.
    // Tests inInterface BEFORE isScribeLoading so UI-side Scribe preset dialogs / SyncField snapshots stay OrderLocal (Claude F2).
    // Routes explicit override and Multiplayer.InInterface orders to OrderLocal (-2 downward).
    // Routes non-sim calls (unmarked ExecuteWhenFinished during reload/init, off-thread workers, Entry) to NonSimIsolated (-1e9 downward).
    public static LocalIdBucket ResolveLocalIdBucket(
        bool overrideOn,
        bool inInterface,
        bool entry,
        bool mainThread,
        bool row514On,
        bool isLoadGameThread,
        bool isSimActive,
        bool isExecutingMarkedQueue,
        bool isScribeLoading)
    {
        if (overrideOn) return LocalIdBucket.OrderLocal;
        if (isLoadGameThread) return LocalIdBucket.Synced;
        if (!mainThread) return row514On ? LocalIdBucket.NonSimIsolated : LocalIdBucket.Synced;
        if (isSimActive || isExecutingMarkedQueue) return LocalIdBucket.Synced;
        if (inInterface) return LocalIdBucket.OrderLocal;
        if (isScribeLoading) return LocalIdBucket.Synced;
        if (entry) return LocalIdBucket.NonSimIsolated;
        // Main thread in MP, outside simulation/load/scribe/marked-queue/interface (e.g., unmarked ExecuteWhenFinished preloaders like NiceBillTabExpansion)
        return LocalIdBucket.NonSimIsolated;
    }

    public static bool IsNonSimLeakId(int id) => id <= NonSimLocalIdStart;

    // Wall 2: Rand depth delta when a Thing.DoTick or Component tick exits (> 0 leaked PushStates; < 0 extra PopStates).
    public static int ComputeLeakedRandDepth(int expectedDepth, int currentDepth) =>
        currentDepth > expectedDepth ? currentDepth - expectedDepth : 0;

    public static int ComputeUnderflowRandDepth(int expectedDepth, int currentDepth) =>
        currentDepth < expectedDepth ? expectedDepth - currentDepth : 0;

    // Wall 4: Stable, runtime/OS-independent 32-bit FNV-1a hash for per-component LoadGame Rand seeding.
    public static uint Fnv1a32(string? text)
    {
        unchecked
        {
            const uint offsetBasis = 2166136261u;
            const uint prime = 16777619u;
            uint hash = offsetBasis;
            if (text != null)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    hash ^= (byte)(c & 0xFF);
                    hash *= prime;
                    hash ^= (byte)((c >> 8) & 0xFF);
                    hash *= prime;
                }
            }
            return hash;
        }
    }

    // Combines FNV-1a(typeFullName), scopeId (e.g., map uniqueID or component kind), and world ConstantRandSeed.
    public static int ComputeComponentLoadSeed(string? typeFullName, int scopeId, int worldConstantSeed)
    {
        unchecked
        {
            uint h = Fnv1a32(typeFullName);
            h ^= (uint)scopeId * 0x9E3779B1u;
            h *= 16777619u;
            h ^= (uint)worldConstantSeed * 0x85EBCA77u;
            h *= 16777619u;
            h ^= h >> 16;
            return (int)h;
        }
    }

    // Wall 4 (Vlad Scanner 3 gap fixes): stage-level load seeds and post-load ExecuteWhenFinished queue policy.
    public const int ScopeWorldExposeDataBase = 0x40000;
    public const int ScopeGameFinalizeInitStage = 0x40010;
    public const int ScopeLoadGameWhenFinished = 0x50001;

    public static int ComputeLoadStageSeed(string stageName, int scopeId, int worldConstantSeed) =>
        ComputeComponentLoadSeed(stageName, scopeId, worldConstantSeed);

    // Wall 4 (Vlad note #1): per-action deterministic seed for LoadGame ExecuteWhenFinished queues.
    // Keyed by (declaringType::methodName, per-method occurrence index, worldSeed) rather than global list index
    // so an extra UI-only action on one PC cannot shift the Rand/UnityRandom stream of any shared action after it.
    public static int ComputeLoadQueueActionSeed(
        string? declaringTypeFullName,
        string? methodName,
        int occurrenceIndex,
        int worldConstantSeed)
    {
        string key = (declaringTypeFullName ?? "<null>") + "::" + (methodName ?? "<null>");
        int scope = unchecked(ScopeLoadGameWhenFinished ^ (int)((uint)occurrenceIndex * 0x9E3779B1u));
        return ComputeComponentLoadSeed(key, scope, worldConstantSeed);
    }

    public static bool ShouldSeedLoadGameEndQueue(
        bool inMp,
        bool mainThread,
        bool currentEventIsNull,
        bool prevRunningMarkedQueue,
        bool alreadyPushedRand,
        bool matchesArmedLoadEvent)
    {
        return inMp && mainThread && currentEventIsNull && !prevRunningMarkedQueue && !alreadyPushedRand && matchesArmedLoadEvent;
    }

    // Only register cross-refs from PostLoadInit ExposeData patches during full game load or MP ScribeUtil.ReadExposable,
    // never during client-local mod XML preset loads (e.g. PawnEditor / CharacterEditor on Settle screen).
    public static bool ShouldRegisterOnExposePostLoad(bool isLoadGame, bool isScribeUtilLoading) =>
        isLoadGame || isScribeUtilLoading;

    // Prevent tick-time / non-QueueOrder command / sim-long-event TryTakeOrderedJob callers (CE, SimpleSidearms, HuntForMe)
    // from reading the local player's physical Shift key (KeyBindingDefOf.QueueOrder) when no synced command sets shouldQueue.
    public static bool ShouldForceQueueOrderDownFalse(
        bool inMp,
        bool hasShouldQueue,
        bool ticking,
        bool executingCmds,
        bool simulatingLongEvent) =>
        inMp && !hasShouldQueue && (ticking || executingCmds || simulatingLongEvent);

    // Priority tier for Host SP-to-MP Thing ID deduplication:
    //   0 = Pawn (highest priority: keep pawn IDs intact so cross-refs/relations never shift)
    //   1 = Normal Things (items, buildings, weapons, apparel, minified things)
    //   2 = Low-priority scenery (Plant, Filth, Mineable rocks: yield IDs on collision)
    public readonly struct ThingIdEntry
    {
        public readonly int OriginalIndex;
        public readonly int CurrentId;
        public readonly int PriorityTier;

        public ThingIdEntry(int originalIndex, int currentId, int priorityTier)
        {
            OriginalIndex = originalIndex;
            CurrentId = currentId;
            PriorityTier = priorityTier;
        }
    }

    public readonly struct ThingIdReassignment
    {
        public readonly int OriginalIndex;
        public readonly int OldId;
        public readonly int NewId;

        public ThingIdReassignment(int originalIndex, int oldId, int newId)
        {
            OriginalIndex = originalIndex;
            OldId = oldId;
            NewId = newId;
        }
    }

    // Pure deterministic plan for HostUtil.SetupGameFromSingleplayer Thing ID deduplication.
    // Guarantees unique non-negative IDs, preserves higher-priority owners, and bumps nextThingId above max seen ID.
    public static System.Collections.Generic.List<ThingIdReassignment> PlanHostThingIdDeduplication(
        System.Collections.Generic.IReadOnlyList<ThingIdEntry> entries,
        ref int nextThingId)
    {
        var reassignments = new System.Collections.Generic.List<ThingIdReassignment>();
        if (entries == null || entries.Count == 0)
            return reassignments;

        int maxSeen = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].CurrentId > maxSeen)
                maxSeen = entries[i].CurrentId;
        }

        if (maxSeen >= 0 && nextThingId <= maxSeen)
            nextThingId = maxSeen + 1;
        if (nextThingId < 0)
            nextThingId = 0;

        // Stable bucket order by priority tier (0 -> 1 -> 2), preserving original order within each tier.
        var ordered = new System.Collections.Generic.List<ThingIdEntry>(entries.Count);
        for (int tier = 0; tier <= 2; tier++)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].PriorityTier == tier)
                    ordered.Add(entries[i]);
            }
        }
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].PriorityTier < 0 || entries[i].PriorityTier > 2)
                ordered.Add(entries[i]);
        }

        var usedIds = new System.Collections.Generic.HashSet<int>();
        for (int i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            if (e.CurrentId < 0 || !usedIds.Add(e.CurrentId))
            {
                while (!usedIds.Add(nextThingId))
                    nextThingId++;
                int assigned = nextThingId++;
                reassignments.Add(new ThingIdReassignment(e.OriginalIndex, e.CurrentId, assigned));
            }
        }

        return reassignments;
    }

    // Waylith 1.7 minimized/occluded window LongEvent unblock policy:
    // Headless/arbiter unblocks immediately (0 frames); windowed MP sessions or Mp* events unblock
    // after `threshold` consecutive Update() frames with no OnGUI Repaint (minimized window skips OnGUI).
    public static bool ShouldUnblockUndisplayedLongEvent(
        bool isHeadless,
        bool inMpOrMpEvent,
        int waitingFrames,
        int threshold = 8)
    {
        if (isHeadless) return true;
        if (!inMpOrMpEvent) return false;
        return waitingFrames >= threshold;
    }
}
