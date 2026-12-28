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
}
