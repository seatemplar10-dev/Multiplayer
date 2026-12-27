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
}
