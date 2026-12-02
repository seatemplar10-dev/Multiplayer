using System;
using System.Collections;
using System.Collections.Generic;
using FluentAssertions;
using Multiplayer.Client;

namespace Tests;

[TestFixture]
public class FactionRepeaterTest
{
    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "Factions", "FactionRepeater.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    [Test]
    public void NormalRun_SkipsSpectator_SetsIgnoreDuringCallbacks_AndBalancesPushPop()
    {
        var data = new Dictionary<int, string>
        {
            [1] = "spectator",
            [2] = "alpha",
            [3] = "beta",
        };

        var stack = new Stack<int>();
        var visited = new List<(int id, string value, bool reentrantSkipped)>();
        var errors = new List<(int id, Exception ex)>();
        bool ignore = false;

        bool runOriginal = FactionRepeater.Execute(
            data,
            spectatorId: 1,
            state: stack,
            pushFaction: static (s, id) => s.Push(id),
            popFaction: static s => s.Pop(),
            dataProcessor: val =>
            {
                ignore.Should().BeTrue();
                bool reentrant = FactionRepeater.Execute(
                    data,
                    spectatorId: 1,
                    state: stack,
                    pushFaction: static (s, id) => s.Push(id),
                    popFaction: static s => s.Pop(),
                    dataProcessor: _ => Assert.Fail("Re-entrant call should be skipped while ignore is true"),
                    onError: (_, _) => Assert.Fail("Re-entrant call should not run"),
                    ref ignore);
                visited.Add((stack.Peek(), val, reentrant));
            },
            onError: (id, ex) => errors.Add((id, ex)),
            ref ignore);

        runOriginal.Should().BeFalse();
        ignore.Should().BeFalse();
        stack.Should().BeEmpty();
        errors.Should().BeEmpty();
        visited.Should().Equal((2, "alpha", true), (3, "beta", true));
    }

    [Test]
    public void CallbackThrows_ResetsIgnore_PopsFaction_ReportsError_AndContinuesRemainingFactions()
    {
        var data = new Dictionary<int, string>
        {
            [10] = "boom",
            [20] = "ok",
        };

        var stack = new Stack<int>();
        var processed = new List<string>();
        var errors = new List<(int id, int activeFactionDuringError, Exception ex)>();
        bool ignore = false;

        bool runOriginal = FactionRepeater.Execute(
            data,
            spectatorId: 99,
            state: stack,
            pushFaction: static (s, id) => s.Push(id),
            popFaction: static s => s.Pop(),
            dataProcessor: val =>
            {
                if (val == "boom")
                    throw new InvalidOperationException("sim failure");
                processed.Add(val);
            },
            onError: (id, ex) => errors.Add((id, stack.Peek(), ex)),
            ref ignore);

        runOriginal.Should().BeFalse();
        ignore.Should().BeFalse();
        stack.Should().BeEmpty();
        processed.Should().Equal("ok");
        errors.Should().ContainSingle();
        errors[0].id.Should().Be(10);
        errors[0].activeFactionDuringError.Should().Be(10);
        errors[0].ex.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("sim failure");
    }

    [Test]
    public void PushThrows_DoesNotPopUnpushedFaction_ResetsIgnore_AndContinuesRemainingFactions()
    {
        var data = new Dictionary<int, string>
        {
            [10] = "bad-push",
            [20] = "ok",
        };

        var stack = new Stack<int>();
        int popCount = 0;
        var processed = new List<string>();
        var errors = new List<(int id, Exception ex)>();
        bool ignore = false;

        bool runOriginal = FactionRepeater.Execute(
            data,
            spectatorId: 99,
            state: stack,
            pushFaction: (s, id) =>
            {
                if (id == 10)
                    throw new KeyNotFoundException("missing faction");
                s.Push(id);
            },
            popFaction: s =>
            {
                popCount++;
                s.Pop();
            },
            dataProcessor: val => processed.Add(val),
            onError: (id, ex) => errors.Add((id, ex)),
            ref ignore);

        runOriginal.Should().BeFalse();
        ignore.Should().BeFalse();
        stack.Should().BeEmpty();
        popCount.Should().Be(1);
        processed.Should().Equal("ok");
        errors.Should().ContainSingle();
        errors[0].id.Should().Be(10);
        errors[0].ex.Should().BeOfType<KeyNotFoundException>();
    }

    [Test]
    public void PopThrows_StillResetsIgnore()
    {
        var data = new Dictionary<int, string> { [10] = "a" };
        bool ignore = false;

        Action act = () => FactionRepeater.Execute(
            data,
            spectatorId: 99,
            state: 0,
            pushFaction: static (_, _) => { },
            popFaction: static _ => throw new InvalidOperationException("pop failed"),
            dataProcessor: static _ => { },
            onError: static (_, _) => { },
            ref ignore);

        act.Should().Throw<InvalidOperationException>().WithMessage("pop failed");
        ignore.Should().BeFalse();
    }

    [Test]
    public void OnErrorThrows_StillPopsPushedFaction_AndResetsIgnore()
    {
        var data = new Dictionary<int, string> { [10] = "a" };
        var stack = new Stack<int>();
        bool ignore = false;

        Action act = () => FactionRepeater.Execute(
            data,
            spectatorId: 99,
            state: stack,
            pushFaction: static (s, id) => s.Push(id),
            popFaction: static s => s.Pop(),
            dataProcessor: static _ => throw new InvalidOperationException("inner"),
            onError: static (_, _) => throw new ApplicationException("logger failed"),
            ref ignore);

        act.Should().Throw<ApplicationException>().WithMessage("logger failed");
        stack.Should().BeEmpty();
        ignore.Should().BeFalse();
    }

    [Test]
    public void ThrowingEnumerator_StillResetsIgnore()
    {
        bool ignore = false;

        Action act = () => FactionRepeater.Execute<string, int>(
            new ThrowingDictionary(),
            spectatorId: 99,
            state: 0,
            pushFaction: static (_, _) => { },
            popFaction: static _ => { },
            dataProcessor: static _ => { },
            onError: static (_, _) => { },
            ref ignore);

        act.Should().Throw<InvalidOperationException>().WithMessage("modified during enumeration");
        ignore.Should().BeFalse();
    }

    [Test]
    public void ProductionSource_WiresPoisonAndNonSimLongEventFinalizer()
    {
        var repeaterSrc = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "Factions", "FactionRepeater.cs"));
        repeaterSrc.Should().Contain("SyncTrace.Poison(\"FactionRepeater\"");
        repeaterSrc.Should().Contain("requireSimActive: false");

        var pinSrc = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "AsyncTime", "WorldCurrentMapPin.cs"));
        pinSrc.Should().Contain("SyncTrace.Poison(\"LongEventFinalizer\", \"Pin\", e, requireSimActive: false)");
        pinSrc.Should().NotContain("requireSimActive: true");
    }

    private sealed class ThrowingDictionary : IDictionary<int, string>
    {
        public IEnumerator<KeyValuePair<int, string>> GetEnumerator() =>
            throw new InvalidOperationException("modified during enumeration");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public string this[int key] { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public ICollection<int> Keys => Array.Empty<int>();
        public ICollection<string> Values => Array.Empty<string>();
        public int Count => 1;
        public bool IsReadOnly => true;
        public void Add(int key, string value) => throw new NotSupportedException();
        public void Add(KeyValuePair<int, string> item) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public bool Contains(KeyValuePair<int, string> item) => false;
        public bool ContainsKey(int key) => false;
        public void CopyTo(KeyValuePair<int, string>[] array, int arrayIndex) => throw new NotSupportedException();
        public bool Remove(int key) => throw new NotSupportedException();
        public bool Remove(KeyValuePair<int, string> item) => throw new NotSupportedException();
        public bool TryGetValue(int key, out string value) { value = string.Empty; return false; }
    }
}
