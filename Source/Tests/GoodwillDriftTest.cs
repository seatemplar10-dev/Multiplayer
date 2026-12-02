using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using FluentAssertions;
using Multiplayer.Client.Factions;
using Multiplayer.Common;

namespace Tests;

[TestFixture]
public class GoodwillDriftTest
{
    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "Factions", "GoodwillPatches.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    [Test]
    public void P1InsideNaturalRange_DoesNotResetP2Timer()
    {
        var timers = new Dictionary<long, int>
        {
            [GoodwillDriftCore.PackPair(32, 100)] = 500_000,
            [GoodwillDriftCore.PackPair(36, 100)] = 1_234_567,
        };

        // P1 (32) is inside [0 - 50, 0 + 50], P2 (36) is at -80 (below -50)
        int d1 = GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 100, baseGoodwill: 10, naturalGoodwill: 0);
        int d2 = GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 36, 100, baseGoodwill: -80, naturalGoodwill: 0);

        d1.Should().Be(0);
        d2.Should().Be(0);
        timers.ContainsKey(GoodwillDriftCore.PackPair(32, 100)).Should().BeFalse();
        timers[GoodwillDriftCore.PackPair(36, 100)].Should().Be(1_234_568);
    }

    [Test]
    public void TwoPlayersOutOfRange_IncrementIndependently_AndP1DriftDoesNotStarveP2()
    {
        var timers = new Dictionary<long, int>
        {
            [GoodwillDriftCore.PackPair(32, 100)] = GoodwillDriftCore.NaturalGoodwillTimerInterval - 1,
            [GoodwillDriftCore.PackPair(36, 100)] = GoodwillDriftCore.NaturalGoodwillTimerInterval - 2,
        };

        // Tick 1: P1 triggers (+10), P2 increments to interval - 1 (not starved or reset!)
        int d1Tick1 = GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 100, baseGoodwill: -100, naturalGoodwill: 0);
        int d2Tick1 = GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 36, 100, baseGoodwill: -75, naturalGoodwill: 0);

        d1Tick1.Should().Be(10);
        d2Tick1.Should().Be(0);
        timers.ContainsKey(GoodwillDriftCore.PackPair(32, 100)).Should().BeFalse();
        timers[GoodwillDriftCore.PackPair(36, 100)].Should().Be(GoodwillDriftCore.NaturalGoodwillTimerInterval - 1);

        // Tick 2: P1 starts fresh at 1, P2 triggers (+10)
        int d1Tick2 = GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 100, baseGoodwill: -90, naturalGoodwill: 0);
        int d2Tick2 = GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 36, 100, baseGoodwill: -75, naturalGoodwill: 0);

        d1Tick2.Should().Be(0);
        d2Tick2.Should().Be(10);
        timers[GoodwillDriftCore.PackPair(32, 100)].Should().Be(1);
        timers.ContainsKey(GoodwillDriftCore.PackPair(36, 100)).Should().BeFalse();
    }

    [Test]
    public void DriftClampsPositiveAndNegativeDeltasToNaturalRangeEdges()
    {
        var timers = new Dictionary<long, int>();

        // Positive small gap: natural=0 -> range [-50, 50], base=-54 -> min - base = 4 (< 10)
        timers[GoodwillDriftCore.PackPair(32, 10)] = GoodwillDriftCore.NaturalGoodwillTimerInterval - 1;
        GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 10, baseGoodwill: -54, naturalGoodwill: 0).Should().Be(4);

        // Positive large gap: natural=20 -> range [-30, 70], base=-100 -> clamped to +10
        timers[GoodwillDriftCore.PackPair(32, 11)] = GoodwillDriftCore.NaturalGoodwillTimerInterval - 1;
        GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 11, baseGoodwill: -100, naturalGoodwill: 20).Should().Be(10);

        // Negative small gap: natural=0 -> range [-50, 50], base=53 -> -(53 - 50) = -3
        timers[GoodwillDriftCore.PackPair(32, 12)] = GoodwillDriftCore.NaturalGoodwillTimerInterval - 1;
        GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 12, baseGoodwill: 53, naturalGoodwill: 0).Should().Be(-3);

        // Negative large gap: natural=-20 -> range [-70, 30], base=100 -> clamped to -10
        timers[GoodwillDriftCore.PackPair(32, 13)] = GoodwillDriftCore.NaturalGoodwillTimerInterval - 1;
        GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 13, baseGoodwill: 100, naturalGoodwill: -20).Should().Be(-10);

        // Exact inclusive boundary (-50 and +50) resets timer to 0 with 0 delta
        timers[GoodwillDriftCore.PackPair(32, 14)] = 999;
        GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 14, baseGoodwill: -50, naturalGoodwill: 0).Should().Be(0);
        timers.ContainsKey(GoodwillDriftCore.PackPair(32, 14)).Should().BeFalse();

        timers[GoodwillDriftCore.PackPair(32, 15)] = 999;
        GoodwillDriftCore.StepNaturalGoodwillTimer(timers, 32, 15, baseGoodwill: 50, naturalGoodwill: 0).Should().Be(0);
        timers.ContainsKey(GoodwillDriftCore.PackPair(32, 15)).Should().BeFalse();
    }

    [Test]
    public void SortedSerializationAndDeadFactionPruningAreDeterministic()
    {
        var timers = new Dictionary<long, int>
        {
            [GoodwillDriftCore.PackPair(69, 40)] = 200,
            [GoodwillDriftCore.PackPair(67, 40)] = 100,
            [GoodwillDriftCore.PackPair(67, 17)] = 300,
            [GoodwillDriftCore.PackPair(69, 17)] = 0, // zero should be omitted
            [GoodwillDriftCore.PackPair(67, 99)] = 50, // dead NPC 99
        };

        var alive = new HashSet<int> { 67, 69, 17, 40 };
        var sorted = GoodwillDriftCore.GetSortedEntries(timers, id => alive.Contains(id));

        sorted.Should().Equal(
            (67, 17, 300),
            (67, 40, 100),
            (69, 40, 200));

        // Prune temporary NPC 40 removes both P1 and P2 entries for 40
        int pruned = GoodwillDriftCore.PruneFaction(timers, 40);
        pruned.Should().Be(2);
        timers.ContainsKey(GoodwillDriftCore.PackPair(67, 40)).Should().BeFalse();
        timers.ContainsKey(GoodwillDriftCore.PackPair(69, 40)).Should().BeFalse();
        timers[GoodwillDriftCore.PackPair(67, 17)].Should().Be(300);
    }

    [Test]
    public void OrbitalShipsPreservedOnlyOnOtherRealPlayerMaps_A27()
    {
        const int spectator = 35;
        const int p1 = 32;
        const int p2 = 36;

        // P1 became hostile: P2's map keeps its orbital ships
        GoodwillDriftCore.ShouldPreserveOrbitalShipsOnMap(true, p2, mapOwnerIsPlayer: true, spectator, p1).Should().BeTrue();
        // P1's own map loses orbital ships
        GoodwillDriftCore.ShouldPreserveOrbitalShipsOnMap(true, p1, mapOwnerIsPlayer: true, spectator, p1).Should().BeFalse();
        // Spectator / neutral / non-player maps do not suppress removal
        GoodwillDriftCore.ShouldPreserveOrbitalShipsOnMap(true, spectator, mapOwnerIsPlayer: true, spectator, p1).Should().BeFalse();
        GoodwillDriftCore.ShouldPreserveOrbitalShipsOnMap(true, 100, mapOwnerIsPlayer: false, spectator, p1).Should().BeFalse();
        GoodwillDriftCore.ShouldPreserveOrbitalShipsOnMap(true, null, mapOwnerIsPlayer: false, spectator, p1).Should().BeFalse();
        // Non-multifaction never suppresses
        GoodwillDriftCore.ShouldPreserveOrbitalShipsOnMap(false, p2, mapOwnerIsPlayer: true, spectator, p1).Should().BeFalse();
    }

    [Test]
    public void Contract_A32_Protocol62_HardVetoes_AndWave1Invariants()
    {
        var root = SourceRoot();

        // 1. Protocol MUST remain locked at 62
        MpVersion.Protocol.Should().Be(62);

        // 2. A7/F1 HARD VETO: GetMaxGoodwillPatch & GetNaturalGoodwillPatch untouched (still return false -> 0, NEVER __result = 100)
        var mfSrc = File.ReadAllText(Path.Combine(root, "Client", "Factions", "MultifactionPatches.cs"));
        var getMaxBlock = Regex.Match(mfSrc, @"class GetMaxGoodwillPatch\s*\{[^}]*\}[^}]*\}", RegexOptions.Singleline).Value;
        getMaxBlock.Should().Contain("return other is not { IsPlayer: true };");
        getMaxBlock.Should().NotContain("__result = 100");
        mfSrc.Should().Contain("if (Multiplayer.RealPlayerFaction != Faction.OfPlayer)"); // F-0735 LetterStack invariant

        // 3. A9 + A10 + A5: GoodwillPatches skips player pairs in Recalculate, GetSituations, and FactionManagerTick via FactionRepeater.Template
        var gwSrc = File.ReadAllText(Path.Combine(root, "Client", "Factions", "GoodwillPatches.cs"));
        gwSrc.Should().Contain("nameof(GoodwillSituationManager.Recalculate)");
        gwSrc.Should().Contain("nameof(GoodwillSituationManager.GetSituations)");
        gwSrc.Should().Contain("if (other == null || other.IsPlayer)");
        gwSrc.Should().Contain("Multiplayer.InInterface && !__instance.cachedData.ContainsKey(other)");
        gwSrc.Should().Contain("FactionRepeater.Template(");
        gwSrc.Should().Contain("if (npc == null || npc.IsPlayer || !npc.HasGoodwill || npc.def.permanentEnemy)");
        gwSrc.Should().NotContain("CheckSettlementProximityGoodwillChange"); // A6 deferred

        // 4. A1 + A2 + A13: storage on MultiplayerWorldComp with ??= new, NO legacy migration, GSM swapped ONLY in FactionContext.Set
        var wcSrc = File.ReadAllText(Path.Combine(root, "Client", "Comp", "World", "MultiplayerWorldComp.cs"));
        wcSrc.Should().Contain("naturalGoodwillTimers");
        wcSrc.Should().Contain("naturalGoodwillTimersScribe ??= new List<NaturalGoodwillTimerEntry>()");
        wcSrc.Should().Contain("questOwnerFactionIdsScribe ??= new List<QuestOwnerEntry>()");
        wcSrc.Should().NotContain("naturalGoodwillTimersMigrated"); // A2 dropped
        wcSrc.Should().NotContain("goodwillSituationManager"); // A13 swap ONLY in FactionContext.Set

        var fcSrc = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionContext.cs"));
        fcSrc.Should().Contain("fm.goodwillSituationManager = data.goodwillSituationManager;");
        fcSrc.Should().Contain("MpLifecycleEvents.RaiseFactionContextChanged(newFaction);");
        fcSrc.Should().Contain("MpLifecycleEvents.RaiseFactionContextChanged(f);");

        var sbSrc = File.ReadAllText(Path.Combine(root, "Client", "Factions", "SidebarPatch.cs"));
        sbSrc.Should().Contain("FactionContext.Set(Multiplayer.RealPlayerFaction);");

        // 5. Folds M1, M3, ConfigDiffEngine 3-key hygiene, and 10 LabOff rows
        var gsSrc = File.ReadAllText(Path.Combine(root, "Client", "Patches", "GravshipTravelSessionPatches.cs"));
        gsSrc.Should().Contain("World world = Find.World;");
        gsSrc.Should().Contain("List<WorldComponent> list = world.components;"); // M1: no null-World swallow

        var atSrc = File.ReadAllText(Path.Combine(root, "Client", "AsyncTime", "AsyncTimePatches.cs"));
        atSrc.Should().Contain("class CancelRoomRebuildOutsideSim");
        atSrc.Should().NotContain("ForeignThread.Now"); // M3 hard veto

        var cdeSrc = File.ReadAllText(Path.Combine(root, "Common", "ConfigDiffEngine.cs"));
        cdeSrc.Should().Contain("\"AboutFileLastWriteTimeUtcTicks\"");
        cdeSrc.Should().Contain("\"lastSeenVersion\"");
        cdeSrc.Should().Contain("\"lastSeenUpdateNoticeVersion\"");
        cdeSrc.Should().NotContain("\"LastVersion\"");

        var labSrc = File.ReadAllText(Path.Combine(root, "Client", "LabOff.cs"));
        foreach (var row in new[] { 76, 241, 242, 258, 293, 294, 449, 486, 557, 558 })
            labSrc.Should().MatchRegex($@"\b{row}\b", $"LabOff.Owned must contain Wave-1 row {row}");
    }
}
