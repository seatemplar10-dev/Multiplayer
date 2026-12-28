using FluentAssertions;
using Multiplayer.Client.Util;

namespace Tests;

[TestFixture]
public class EngineWallsTest
{
    [Test]
    public void Wall1A_StatCacheRoutes_SimUiAndOffThread()
    {
        // Singleplayer always uses Sim
        EngineWallsCore.ResolveStatCacheRoute(inMp: false, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: false)
            .Should().Be(StatCacheRoute.Sim);

        // MP off-thread (Waylith pre-draw) bypasses caching completely even while main thread ticks
        EngineWallsCore.ResolveStatCacheRoute(inMp: true, mainThread: false, ticking: true, executingCmds: false, simulatingLongEvent: false)
            .Should().Be(StatCacheRoute.Bypass);

        // MP main-thread simulation owns temporaryStatCache
        EngineWallsCore.ResolveStatCacheRoute(inMp: true, mainThread: true, ticking: true, executingCmds: false, simulatingLongEvent: false)
            .Should().Be(StatCacheRoute.Sim);
        EngineWallsCore.ResolveStatCacheRoute(inMp: true, mainThread: true, ticking: false, executingCmds: true, simulatingLongEvent: false)
            .Should().Be(StatCacheRoute.Sim);
        EngineWallsCore.ResolveStatCacheRoute(inMp: true, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: true)
            .Should().Be(StatCacheRoute.Sim);

        // MP UI / non-sim main-thread reads go to isolated UI store (never evicting sim cache)
        EngineWallsCore.ResolveStatCacheRoute(inMp: true, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: false)
            .Should().Be(StatCacheRoute.Ui);
    }

    [Test]
    public void Wall1B_WealthForceRecount_PositiveSimulationGate()
    {
        // Singleplayer always allowed
        EngineWallsCore.AllowWealthForceRecount(inMp: false, allowDuringInit: false, isPlaying: true, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: false)
            .Should().BeTrue();
        // Map.FinalizeLoading(allowDuringInit: true) during MapInitializing (!isPlaying) is allowed
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: true, isPlaying: false, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: false)
            .Should().BeTrue();
        // Claude F4: UI mod passing allowDuringInit: true during Playing is BLOCKED
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: true, isPlaying: true, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: false)
            .Should().BeFalse();
        // Settle/simulation passing allowDuringInit: true during Playing is ALLOWED via executingCmds/simulatingLongEvent
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: true, isPlaying: true, mainThread: true, ticking: false, executingCmds: true, simulatingLongEvent: false)
            .Should().BeTrue();

        // UI / long-event / off-thread non-init recounts are blocked in MP
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: false, isPlaying: true, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: false)
            .Should().BeFalse();
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: false, isPlaying: true, mainThread: false, ticking: true, executingCmds: false, simulatingLongEvent: false)
            .Should().BeFalse();

        // Synced simulation contexts are allowed
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: false, isPlaying: true, mainThread: true, ticking: true, executingCmds: false, simulatingLongEvent: false)
            .Should().BeTrue();
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: false, isPlaying: true, mainThread: true, ticking: false, executingCmds: true, simulatingLongEvent: false)
            .Should().BeTrue();
        EngineWallsCore.AllowWealthForceRecount(inMp: true, allowDuringInit: false, isPlaying: true, mainThread: true, ticking: false, executingCmds: false, simulatingLongEvent: true)
            .Should().BeTrue();
    }

    [Test]
    public void Wall1C_LocalIdBuckets_IsolatesUnmarkedExecuteWhenFinishedAndOffThread()
    {
        // Synced cases
        EngineWallsCore.ResolveLocalIdBucket(false, false, false, true, true, isLoadGameThread: true, isSimActive: false, isExecutingMarkedQueue: false, isScribeLoading: false)
            .Should().Be(LocalIdBucket.Synced);
        EngineWallsCore.ResolveLocalIdBucket(false, false, false, true, true, isLoadGameThread: false, isSimActive: true, isExecutingMarkedQueue: false, isScribeLoading: false)
            .Should().Be(LocalIdBucket.Synced);
        EngineWallsCore.ResolveLocalIdBucket(false, false, false, true, true, isLoadGameThread: false, isSimActive: false, isExecutingMarkedQueue: true, isScribeLoading: false)
            .Should().Be(LocalIdBucket.Synced);
        EngineWallsCore.ResolveLocalIdBucket(false, false, false, true, true, isLoadGameThread: false, isSimActive: false, isExecutingMarkedQueue: false, isScribeLoading: true)
            .Should().Be(LocalIdBucket.Synced);

        // UI order local (-2 downward)
        EngineWallsCore.ResolveLocalIdBucket(false, inInterface: true, false, true, true, false, false, false, false)
            .Should().Be(LocalIdBucket.OrderLocal);
        EngineWallsCore.ResolveLocalIdBucket(overrideOn: true, false, false, true, true, true, true, false, false)
            .Should().Be(LocalIdBucket.OrderLocal);
        // Claude F2: UI Scribe preset dialog / SyncField snapshot (inInterface MUST beat isScribeLoading!)
        EngineWallsCore.ResolveLocalIdBucket(false, inInterface: true, false, true, true, false, false, false, isScribeLoading: true)
            .Should().Be(LocalIdBucket.OrderLocal);

        // Unmarked ExecuteWhenFinished preloader (e.g., NiceBillTabExpansion during reload when InInterface == false!)
        EngineWallsCore.ResolveLocalIdBucket(false, inInterface: false, entry: false, mainThread: true, row514On: true, isLoadGameThread: false, isSimActive: false, isExecutingMarkedQueue: false, isScribeLoading: false)
            .Should().Be(LocalIdBucket.NonSimIsolated);

        // Off-thread worker
        EngineWallsCore.ResolveLocalIdBucket(false, false, false, mainThread: false, row514On: true, false, true, false, false)
            .Should().Be(LocalIdBucket.NonSimIsolated);

        // Leak detector range
        EngineWallsCore.IsNonSimLeakId(EngineWallsCore.NonSimLocalIdStart).Should().BeTrue();
        EngineWallsCore.IsNonSimLeakId(EngineWallsCore.NonSimLocalIdStart - 42).Should().BeTrue();
        EngineWallsCore.IsNonSimLeakId(-2).Should().BeFalse();
        EngineWallsCore.IsNonSimLeakId(0).Should().BeFalse();
    }

    [Test]
    public void Wall2_RandDepthGuard_ComputesPositiveLeakOnly()
    {
        EngineWallsCore.ComputeLeakedRandDepth(2, 2).Should().Be(0);
        EngineWallsCore.ComputeLeakedRandDepth(2, 1).Should().Be(0);
        EngineWallsCore.ComputeLeakedRandDepth(2, 3).Should().Be(1);
        EngineWallsCore.ComputeLeakedRandDepth(2, 5).Should().Be(3);

        // Claude F7: underflow detection (extra PopState)
        EngineWallsCore.ComputeUnderflowRandDepth(2, 2).Should().Be(0);
        EngineWallsCore.ComputeUnderflowRandDepth(2, 3).Should().Be(0);
        EngineWallsCore.ComputeUnderflowRandDepth(2, 1).Should().Be(1);
        EngineWallsCore.ComputeUnderflowRandDepth(3, 0).Should().Be(3);
    }

    [Test]
    public void Wall4_ComponentLoadSeed_DeterministicAndDistinct()
    {
        int s1 = EngineWallsCore.ComputeComponentLoadSeed("Hospitality.Hospitality_MapComponent", 0, 12345);
        int s2 = EngineWallsCore.ComputeComponentLoadSeed("Hospitality.Hospitality_MapComponent", 0, 12345);
        int sOtherMap = EngineWallsCore.ComputeComponentLoadSeed("Hospitality.Hospitality_MapComponent", 1, 12345);
        int sOtherComp = EngineWallsCore.ComputeComponentLoadSeed("RimWorld.SomeOtherComp", 0, 12345);
        int sOtherWorld = EngineWallsCore.ComputeComponentLoadSeed("Hospitality.Hospitality_MapComponent", 0, 67890);

        s1.Should().Be(s2);
        s1.Should().NotBe(sOtherMap);
        s1.Should().NotBe(sOtherComp);
        s1.Should().NotBe(sOtherWorld);
    }

    [Test]
    public void Wall4_StageAndLoadQueueSeeds_DistinctAndPolicyExact()
    {
        int wLoad = EngineWallsCore.ComputeLoadStageSeed("Wall4.World.ExposeData", EngineWallsCore.ScopeWorldExposeDataBase + 1, 1);
        int wPost = EngineWallsCore.ComputeLoadStageSeed("Wall4.World.ExposeData", EngineWallsCore.ScopeWorldExposeDataBase + 4, 1);
        int gFin = EngineWallsCore.ComputeLoadStageSeed("Wall4.Game.FinalizeInit", EngineWallsCore.ScopeGameFinalizeInitStage, 999);
        int qEnd = EngineWallsCore.ComputeLoadStageSeed("Wall4.LoadGame.ExecuteWhenFinished", EngineWallsCore.ScopeLoadGameWhenFinished, 999);

        wLoad.Should().NotBe(wPost);
        gFin.Should().NotBe(qEnd);
        EngineWallsCore.ShouldSeedLoadGameEndQueue(true, true, true, false, false, true).Should().BeTrue();
        EngineWallsCore.ShouldSeedLoadGameEndQueue(true, true, true, false, false, false).Should().BeFalse();
        EngineWallsCore.ShouldSeedLoadGameEndQueue(true, true, true, false, true, true).Should().BeFalse();
        EngineWallsCore.ShouldSeedLoadGameEndQueue(false, true, true, false, false, true).Should().BeFalse();
    }

    [Test]
    public void Wall4_LoadQueueActionSeed_DeterministicAndIndependentOfExtraActions()
    {
        int a0 = EngineWallsCore.ComputeLoadQueueActionSeed("ModA.Loader", "OnFinished", 0, 777);
        int a0Repeat = EngineWallsCore.ComputeLoadQueueActionSeed("ModA.Loader", "OnFinished", 0, 777);
        int a1 = EngineWallsCore.ComputeLoadQueueActionSeed("ModA.Loader", "OnFinished", 1, 777);
        int b0 = EngineWallsCore.ComputeLoadQueueActionSeed("ModB.Loader", "OnFinished", 0, 777);
        int a0OtherWorld = EngineWallsCore.ComputeLoadQueueActionSeed("ModA.Loader", "OnFinished", 0, 888);

        a0.Should().Be(a0Repeat);
        a0.Should().NotBe(a1);
        a0.Should().NotBe(b0);
        a0.Should().NotBe(a0OtherWorld);

        // Simulate Host queue [ModA.OnFinished, ModB.OnFinished] vs Joiner queue [UiOnly.Warmup, ModA.OnFinished, ModB.OnFinished]:
        // per-method occurrence counters give ModA#0 and ModB#0 identical seeds on both PCs.
        static Dictionary<string, int> CollectSeeds((string Type, string Method)[] queue, int worldSeed)
        {
            var occ = new Dictionary<string, int>(StringComparer.Ordinal);
            var seeds = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in queue)
            {
                string key = item.Type + "::" + item.Method;
                occ.TryGetValue(key, out int idx);
                occ[key] = idx + 1;
                seeds[$"{key}#{idx}"] = EngineWallsCore.ComputeLoadQueueActionSeed(item.Type, item.Method, idx, worldSeed);
            }
            return seeds;
        }

        var host = CollectSeeds(new[] { ("ModA.Loader", "OnFinished"), ("ModB.Loader", "OnFinished") }, 4242);
        var joiner = CollectSeeds(new[] { ("UiMod.Panel", "Prewarm"), ("ModA.Loader", "OnFinished"), ("ModB.Loader", "OnFinished") }, 4242);

        joiner["ModA.Loader::OnFinished#0"].Should().Be(host["ModA.Loader::OnFinished#0"]);
        joiner["ModB.Loader::OnFinished#0"].Should().Be(host["ModB.Loader::OnFinished#0"]);
    }

    [Test]
    public void ExposePostLoadGuard_OnlyAllowsLoadGameOrScribeUtil()
    {
        EngineWallsCore.ShouldRegisterOnExposePostLoad(isLoadGame: true, isScribeUtilLoading: false).Should().BeTrue();
        EngineWallsCore.ShouldRegisterOnExposePostLoad(isLoadGame: false, isScribeUtilLoading: true).Should().BeTrue();
        EngineWallsCore.ShouldRegisterOnExposePostLoad(isLoadGame: true, isScribeUtilLoading: true).Should().BeTrue();
        // Client-local mod Scribe.loader.InitLoading (e.g. PawnEditor preset on Settle screen): MUST be false
        EngineWallsCore.ShouldRegisterOnExposePostLoad(isLoadGame: false, isScribeUtilLoading: false).Should().BeFalse();
    }

    [Test]
    public void KeyIsDownPatch_ForcesQueueOrderFalseDuringTicksAndSimLongEvents()
    {
        EngineWallsCore.ShouldForceQueueOrderDownFalse(inMp: true, hasShouldQueue: false, ticking: true, executingCmds: false, simulatingLongEvent: false).Should().BeTrue();
        EngineWallsCore.ShouldForceQueueOrderDownFalse(inMp: true, hasShouldQueue: false, ticking: false, executingCmds: true, simulatingLongEvent: false).Should().BeTrue();
        EngineWallsCore.ShouldForceQueueOrderDownFalse(inMp: true, hasShouldQueue: false, ticking: false, executingCmds: false, simulatingLongEvent: true).Should().BeTrue();
        // When a command sets shouldQueue explicitly, defer to shouldQueue
        EngineWallsCore.ShouldForceQueueOrderDownFalse(inMp: true, hasShouldQueue: true, ticking: true, executingCmds: true, simulatingLongEvent: false).Should().BeFalse();
        // UI clicks outside ticking/executingCmds/simLongEvent still read physical Shift normally
        EngineWallsCore.ShouldForceQueueOrderDownFalse(inMp: true, hasShouldQueue: false, ticking: false, executingCmds: false, simulatingLongEvent: false).Should().BeFalse();
        // Singleplayer untouched
        EngineWallsCore.ShouldForceQueueOrderDownFalse(inMp: false, hasShouldQueue: false, ticking: true, executingCmds: true, simulatingLongEvent: true).Should().BeFalse();
    }

    [Test]
    public void HostThingIdDeduplication_KeepsPawnsAndReassignsCollidingRocks()
    {
        // Simulates Sea's Map #74 exact failure: Mineable rock (tier 2) and Pawn (tier 0) both hold ID 8210,
        // Bedroll minified item (tier 1) and Mineable (tier 2) both hold ID 8204, plus a negative local ID -5,
        // while nextThingId lagged behind maxSeen (1000 < 8210).
        var entries = new[]
        {
            new EngineWallsCore.ThingIdEntry(originalIndex: 0, currentId: 8210, priorityTier: 2), // Mineable rock
            new EngineWallsCore.ThingIdEntry(originalIndex: 1, currentId: 8204, priorityTier: 2), // Mineable rock
            new EngineWallsCore.ThingIdEntry(originalIndex: 2, currentId: 8210, priorityTier: 0), // Pawn (Sea)
            new EngineWallsCore.ThingIdEntry(originalIndex: 3, currentId: 8204, priorityTier: 1), // MinifiedThing (Bedroll)
            new EngineWallsCore.ThingIdEntry(originalIndex: 4, currentId: -5,   priorityTier: 1), // Negative ID item
            new EngineWallsCore.ThingIdEntry(originalIndex: 5, currentId: 500,  priorityTier: 2), // Non-colliding rock
        };

        int nextId = 1000;
        var plan = EngineWallsCore.PlanHostThingIdDeduplication(entries, ref nextId);

        // Pawn (2) and Bedroll (3) keep 8210 and 8204; both colliding rocks (0, 1) and negative item (4) get fresh IDs >= 8211
        plan.Should().HaveCount(3);
        plan.Select(p => p.OriginalIndex).Should().BeEquivalentTo(new[] { 0, 1, 4 });
        plan.Select(p => p.NewId).Should().OnlyHaveUniqueItems();
        plan.All(p => p.NewId >= 8211).Should().BeTrue();
        nextId.Should().Be(8214);

        // Clean input with no duplicates produces zero reassignments and still bumps nextThingId above maxSeen
        var clean = new[]
        {
            new EngineWallsCore.ThingIdEntry(0, 10, 0),
            new EngineWallsCore.ThingIdEntry(1, 20, 1),
            new EngineWallsCore.ThingIdEntry(2, 30, 2),
        };
        int cleanNext = 25;
        EngineWallsCore.PlanHostThingIdDeduplication(clean, ref cleanNext).Should().BeEmpty();
        cleanNext.Should().Be(31);
    }

    [Test]
    public void MinimizedWindowLongEventUnblock_PolicyExact()
    {
        // Headless/arbiter unblocks immediately on frame 0/1
        EngineWallsCore.ShouldUnblockUndisplayedLongEvent(isHeadless: true, inMpOrMpEvent: false, waitingFrames: 1).Should().BeTrue();
        // Windowed singleplayer non-Mp event is never touched
        EngineWallsCore.ShouldUnblockUndisplayedLongEvent(isHeadless: false, inMpOrMpEvent: false, waitingFrames: 100).Should().BeFalse();
        // Windowed MP / Mp* event waits for visible OnGUI Repaint below threshold, then unblocks if minimized/occluded
        EngineWallsCore.ShouldUnblockUndisplayedLongEvent(isHeadless: false, inMpOrMpEvent: true, waitingFrames: 1).Should().BeFalse();
        EngineWallsCore.ShouldUnblockUndisplayedLongEvent(isHeadless: false, inMpOrMpEvent: true, waitingFrames: 7).Should().BeFalse();
        EngineWallsCore.ShouldUnblockUndisplayedLongEvent(isHeadless: false, inMpOrMpEvent: true, waitingFrames: 8).Should().BeTrue();
        EngineWallsCore.ShouldUnblockUndisplayedLongEvent(isHeadless: false, inMpOrMpEvent: true, waitingFrames: 50).Should().BeTrue();
    }

    [Test]
    public void Wall4_EngineWallsAndLongEvents_UseOffThreadRandCurrentStackDepth()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", ".."));
        var engineWalls = File.ReadAllText(Path.Combine(repoRoot, "Source", "Client", "Patches", "EngineWalls.cs"));
        var longEvents = File.ReadAllText(Path.Combine(repoRoot, "Source", "Client", "Patches", "LongEvents.cs"));
        var offThreadRand = File.ReadAllText(Path.Combine(repoRoot, "Source", "Client", "Patches", "OffThreadRand.cs"));

        offThreadRand.Should().Contain("public static int CurrentStackDepth =>");
        offThreadRand.Should().Contain("!UnityData.IsInMainThread && stack is { Count: > 0 }");
        engineWalls.Should().Contain("OffThreadRand.CurrentStackDepth");
        engineWalls.Should().NotContain("Rand.stateStack.Count");
        longEvents.Should().Contain("OffThreadRand.CurrentStackDepth");
        longEvents.Should().NotContain("Rand.stateStack.Count");

        var factionCreation = File.ReadAllText(Path.Combine(repoRoot, "Source", "Client", "Factions", "FactionCreationPatches.cs"));
        factionCreation.Should().Contain("RitualUtility.AllRolesForPawn");
        factionCreation.Should().Contain("Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo != null");
    }
}
