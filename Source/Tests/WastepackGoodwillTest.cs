using System;
using System.IO;
using FluentAssertions;
using Multiplayer.Client.Factions;

namespace Tests;

[TestFixture]
public class WastepackGoodwillTest
{
    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "Saving", "SavingPatches.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    [Test]
    public void AffectedSettlementFilter_ExcludesAllPlayerAndHiddenFactions_A19()
    {
        // Visible NPC faction settlement IS eligible
        GoodwillDriftCore.IsAffectedWastepackSettlement(factionIsNull: false, factionIsPlayer: false, factionIsHidden: false)
            .Should().BeTrue();

        // Any player faction settlement (even non-hidden P1 when P2 dissolves wastepacks) is excluded
        GoodwillDriftCore.IsAffectedWastepackSettlement(factionIsNull: false, factionIsPlayer: true, factionIsHidden: false)
            .Should().BeFalse();

        // Hidden player faction (Spectator or hidden P2) is excluded
        GoodwillDriftCore.IsAffectedWastepackSettlement(factionIsNull: false, factionIsPlayer: true, factionIsHidden: true)
            .Should().BeFalse();

        // Hidden NPC faction is excluded
        GoodwillDriftCore.IsAffectedWastepackSettlement(factionIsNull: false, factionIsPlayer: false, factionIsHidden: true)
            .Should().BeFalse();

        // Null faction is excluded safely
        GoodwillDriftCore.IsAffectedWastepackSettlement(factionIsNull: true, factionIsPlayer: false, factionIsHidden: false)
            .Should().BeFalse();
    }

    [Test]
    public void Contract_ClearAllUnconditionallyClearsDissolutionQueues_AndPatchesA19A20()
    {
        var root = SourceRoot();

        // A18: ClearAllPatch.Postfix clears both static dissolution queues without a Multiplayer.reloading guard
        var savingSrc = File.ReadAllText(Path.Combine(root, "Client", "Saving", "SavingPatches.cs"));
        savingSrc.Should().Contain("CompDissolutionEffect_Goodwill.pendingGoodwillEvents?.Clear();");
        savingSrc.Should().Contain("CompDissolutionEffect_Pollution.pendingWorldEvents?.Clear();");
        savingSrc.Should().NotContain("Multiplayer.reloading");

        // B13: Lifecycle events emitted in ClearAllPatch Prefix (before Dispose) and Postfix (after game = null)
        int beforeIdx = savingSrc.IndexOf("MpLifecycleEvents.RaiseBeforeClearAllMapsAndWorld();", StringComparison.Ordinal);
        int disposeIdx = savingSrc.IndexOf("SaveLoad.DisposeCurrentGameSafe();", StringComparison.Ordinal);
        int nullGameIdx = savingSrc.IndexOf("Multiplayer.game = null;", StringComparison.Ordinal);
        int afterIdx = savingSrc.IndexOf("MpLifecycleEvents.RaiseAfterClearAllMapsAndWorld();", StringComparison.Ordinal);
        beforeIdx.Should().BeGreaterThanOrEqualTo(0);
        beforeIdx.Should().BeLessThan(disposeIdx);
        afterIdx.Should().BeGreaterThan(nullGameIdx);

        // A19 + A20: TryGetAffectedSettlement and TriggerRetaliationEvent patched with tickingMap save/restore
        var gwSrc = File.ReadAllText(Path.Combine(root, "Client", "Factions", "GoodwillPatches.cs"));
        gwSrc.Should().Contain("nameof(CompDissolutionEffect_Goodwill.TryGetAffectedSettlement)");
        gwSrc.Should().Contain("nameof(CompDissolutionEffect_Goodwill.TriggerRetaliationEvent)");
        gwSrc.Should().Contain("var prev = AsyncTimeComp.tickingMap;");
        gwSrc.Should().Contain("AsyncTimeComp.tickingMap = prev;");
    }
}
