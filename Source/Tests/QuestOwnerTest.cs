using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Multiplayer.Client.Comp;

namespace Tests;

[TestFixture]
public class QuestOwnerTest
{
    private sealed class FakeQuest(int id)
    {
        public int Id { get; } = id;
    }

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "AsyncTime", "MultiplayerAsyncQuest.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    [Test]
    public void AddWorldQuest_DeduplicatesOnGenerateThenAccept_A23()
    {
        var mapCache = new Dictionary<string, List<FakeQuest>>();
        var worldCache = new List<FakeQuest>();
        var q1 = new FakeQuest(10);

        // QuestGen.Generate caches quest to world
        QuestOwnerCore.AddWorldQuest(mapCache, worldCache, q1);
        worldCache.Should().ContainSingle().Which.Should().BeSameAs(q1);

        // Quest.Accept caches the same world quest again -> MUST NOT duplicate (prevents 2x ticking)
        QuestOwnerCore.AddWorldQuest(mapCache, worldCache, q1);
        worldCache.Should().ContainSingle().Which.Should().BeSameAs(q1);

        // If quest was previously cached on a map, moving to world removes it from the map cache too
        var q2 = new FakeQuest(11);
        mapCache["map1"] = new List<FakeQuest> { q2 };
        QuestOwnerCore.AddWorldQuest(mapCache, worldCache, q2);
        mapCache["map1"].Should().BeEmpty();
        worldCache.Should().Equal(q1, q2);
    }

    [Test]
    public void RemoveQuest_ClearsDuplicatesAcrossMultipleMapsAndWorldWithoutThrowing_A24()
    {
        var q = new FakeQuest(42);
        var other = new FakeQuest(99);
        var mapCache = new Dictionary<string, List<FakeQuest>>
        {
            ["map1"] = new() { q, other, q },
            ["map2"] = new() { q },
        };
        var worldCache = new List<FakeQuest> { q, other, q };

        bool removed = QuestOwnerCore.RemoveQuest(mapCache, worldCache, q);

        removed.Should().BeTrue();
        mapCache["map1"].Should().Equal(other);
        mapCache["map2"].Should().BeEmpty();
        worldCache.Should().Equal(other);

        // Removing again returns false
        QuestOwnerCore.RemoveQuest(mapCache, worldCache, q).Should().BeFalse();
    }

    [Test]
    public void MoveMapQuestsToWorld_DeduplicatesAndInvokesOwnerRecorder()
    {
        var q1 = new FakeQuest(1);
        var q2 = new FakeQuest(2);
        var mapCache = new Dictionary<string, List<FakeQuest>>
        {
            ["mapA"] = new() { q1, q2 },
        };
        var worldCache = new List<FakeQuest> { q1 };
        var recorded = new List<int>();

        bool moved = QuestOwnerCore.MoveMapQuestsToWorld(mapCache, worldCache, "mapA", q => recorded.Add(q.Id));

        moved.Should().BeTrue();
        mapCache.Should().NotContainKey("mapA");
        worldCache.Should().Equal(q1, q2);
        recorded.Should().Equal(1, 2);
    }

    [Test]
    public void ResolveOwnerFactionId_MinimalChainOnly_SavedThenAccepterThenNull_A25()
    {
        var realPlayers = new HashSet<int> { 32, 36 }; // Spectator = 35 (not in realPlayers)
        bool IsReal(int id) => realPlayers.Contains(id);

        var saved = new Dictionary<int, int>
        {
            [1] = 36,
            [2] = 35, // stale/spectator saved id -> must fall back to accepter
            [3] = 999, // dead faction -> must fall back
        };

        // 1. Saved real player wins over accepter pawn
        QuestOwnerCore.ResolveOwnerFactionId(1, saved, accepterFactionId: 32, IsReal).Should().Be(36);

        // 2. Non-real saved ID falls back to real accepter pawn
        QuestOwnerCore.ResolveOwnerFactionId(2, saved, accepterFactionId: 32, IsReal).Should().Be(32);

        // 3. Dead saved ID with spectator accepter returns null (no guessing)
        QuestOwnerCore.ResolveOwnerFactionId(3, saved, accepterFactionId: 35, IsReal).Should().BeNull();

        // 4. Unowned public quest with no saved owner and no accepter returns null
        QuestOwnerCore.ResolveOwnerFactionId(4, saved, accepterFactionId: null, IsReal).Should().BeNull();

        // 5. Missing saved owner falls back to real accepter pawn
        QuestOwnerCore.ResolveOwnerFactionId(5, saved, accepterFactionId: 36, IsReal).Should().Be(36);
    }

    [Test]
    public void GetSortedOwnerEntries_SortsAscendingByQuestId()
    {
        var owners = new Dictionary<int, int>
        {
            [50] = 32,
            [10] = 36,
            [25] = 32,
        };

        QuestOwnerCore.GetSortedOwnerEntries(owners).Should().Equal(
            (10, 36),
            (25, 32),
            (50, 32));
    }

    [Test]
    public void Contract_A25DefaultOffBehindLabOff558_AndSpectatorOnlyPush()
    {
        var src = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "AsyncTime", "MultiplayerAsyncQuest.cs"));
        src.Should().Contain("public static bool EnableQuestOwnerPush = false;");
        src.Should().Contain("if (!MultiplayerAsyncQuest.EnableQuestOwnerPush) return;");
        src.Should().Contain("if (Faction.OfPlayerSilentFail != worldComp.spectatorFaction) return;");
        src.Should().Contain("if (LabOff.Row(558)) return;");
        src.Should().Contain("nameof(Quest.QuestTick)");
        src.Should().Contain("nameof(Quest.Notify_SignalReceived)");
    }
}
