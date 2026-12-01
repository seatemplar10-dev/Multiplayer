using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Multiplayer.Common;

namespace Tests;

[TestFixture]
public class IdeoIsolationTest
{
    private delegate bool AdvanceFactionClockDelegate(
        ref int factionActiveTicks,
        ref int lastAdvanceMpTick,
        ref int advancesThisMpTick,
        ref int lastAdvanceSourceId,
        ref int curSourceAdvancesThisMpTick,
        int currentMpTick,
        int sourceId,
        int fallbackSeedTick);

    private Func<int, int, int> seedActiveTicks = null!;
    private AdvanceFactionClockDelegate advanceFactionClock = null!;
    private Func<int, int, int> cooldownRemaining = null!;
    private Func<int, int, int, int> toDisplayCooldownUntilTick = null!;
    private Func<int, int, int> ticksSinceLastPerformed = null!;
    private Func<bool, bool, int, int, int, bool> isRepeatPenaltyActive = null!;
    private Func<int, int, int> obligationActiveForTicks = null!;
    private Func<int, int, int, int> obligationTicksUntilExpiration = null!;
    private int repeatPenaltyDurationTicks;
    private string ideoIsolationSource = null!;

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "Factions", "IdeoIsolation.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    [OneTimeSetUp]
    public void CompileProductionMath()
    {
        var path = Path.Combine(SourceRoot(), "Client", "Factions", "IdeoIsolation.cs");
        ideoIsolationSource = File.ReadAllText(path);

        const string startMarker = "#region IdeoClockMath";
        const string endMarker = "#endregion";
        int start = ideoIsolationSource.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "Missing #region IdeoClockMath in IdeoIsolation.cs");
        int end = ideoIsolationSource.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThan(start), "Missing #endregion for IdeoClockMath");

        string regionBody = ideoIsolationSource.Substring(start + startMarker.Length, end - (start + startMarker.Length));
        string compilationSource = "using System;\nnamespace Multiplayer.Client.Factions;\n" + regionBody;

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var compilation = CSharpCompilation.Create(
            "IdeoClockMathTestAssembly",
            [CSharpSyntaxTree.ParseText(compilationSource, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        var errors = string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.That(emit.Success, Is.True, "Failed to compile IdeoClockMath region:\n" + errors);

        var asm = Assembly.Load(ms.ToArray());
        var mathType = asm.GetType("Multiplayer.Client.Factions.IdeoClockMath");
        Assert.That(mathType, Is.Not.Null);

        repeatPenaltyDurationTicks = (int)mathType!.GetField("RepeatPenaltyDurationTicks")!.GetRawConstantValue()!;
        seedActiveTicks = mathType.GetMethod("SeedActiveTicks")!.CreateDelegate<Func<int, int, int>>();
        advanceFactionClock = mathType.GetMethod("AdvanceFactionClock")!.CreateDelegate<AdvanceFactionClockDelegate>();
        cooldownRemaining = mathType.GetMethod("CooldownRemaining")!.CreateDelegate<Func<int, int, int>>();
        toDisplayCooldownUntilTick = mathType.GetMethod("ToDisplayCooldownUntilTick")!.CreateDelegate<Func<int, int, int, int>>();
        ticksSinceLastPerformed = mathType.GetMethod("TicksSinceLastPerformed")!.CreateDelegate<Func<int, int, int>>();
        isRepeatPenaltyActive = mathType.GetMethod("IsRepeatPenaltyActive")!.CreateDelegate<Func<bool, bool, int, int, int, bool>>();
        obligationActiveForTicks = mathType.GetMethod("ObligationActiveForTicks")!.CreateDelegate<Func<int, int, int>>();
        obligationTicksUntilExpiration = mathType.GetMethod("ObligationTicksUntilExpiration")!.CreateDelegate<Func<int, int, int, int>>();
    }

    [Test]
    public void SeedActiveTicks_PreservesExistingAndClampsNegativeFallback()
    {
        seedActiveTicks(142272, 50000).Should().Be(142272);
        seedActiveTicks(0, 50000).Should().Be(0);
        seedActiveTicks(-1, 89024).Should().Be(89024);
        seedActiveTicks(-1, -50).Should().Be(0);
    }

    [Test]
    public void AdvanceFactionClock_SingleMap1x_SeedsAndAdvancesOncePerMpTick()
    {
        int clock = -1;
        int lastMp = -1;
        int advThisTick = 0;
        int lastSrc = int.MinValue;
        int curSrcCount = 0;

        advanceFactionClock(ref clock, ref lastMp, ref advThisTick, ref lastSrc, ref curSrcCount,
            currentMpTick: 0, sourceId: 10, fallbackSeedTick: 999).Should().BeTrue();
        clock.Should().Be(1000);
        lastMp.Should().Be(0);

        advanceFactionClock(ref clock, ref lastMp, ref advThisTick, ref lastSrc, ref curSrcCount,
            currentMpTick: 1, sourceId: 10, fallbackSeedTick: 1000).Should().BeTrue();
        clock.Should().Be(1001);
    }

    [Test]
    public void AdvanceFactionClock_TwoMapsSameMpTick_Both1x_DeduplicatesToSingleAdvance()
    {
        int clock = 5000;
        int lastMp = -1;
        int advThisTick = 0;
        int lastSrc = int.MinValue;
        int curSrcCount = 0;

        advanceFactionClock(ref clock, ref lastMp, ref advThisTick, ref lastSrc, ref curSrcCount,
            currentMpTick: 42, sourceId: 1, fallbackSeedTick: 5000).Should().BeTrue();
        advanceFactionClock(ref clock, ref lastMp, ref advThisTick, ref lastSrc, ref curSrcCount,
            currentMpTick: 42, sourceId: 2, fallbackSeedTick: 12000).Should().BeFalse();

        clock.Should().Be(5001);
    }

    [Test]
    public void AdvanceFactionClock_SingleMap3xBurst_AdvancesAllThreeTicks()
    {
        int clock = 10000;
        int lastMp = 9;
        int advThisTick = 1;
        int lastSrc = 1;
        int curSrcCount = 1;

        for (int i = 0; i < 3; i++)
        {
            advanceFactionClock(ref clock, ref lastMp, ref advThisTick, ref lastSrc, ref curSrcCount,
                currentMpTick: 10, sourceId: 1, fallbackSeedTick: 0).Should().BeTrue();
        }

        clock.Should().Be(10003);
    }

    [Test]
    public void AdvanceFactionClock_TwoMapsMixedSpeeds_TakesMaxAcrossMapsOnSameMpTick()
    {
        // Map 1 at 1x, then Map 2 at 3x on MP tick 20 => +3 total
        int clockA = 100;
        int lastMpA = -1, advA = 0, lastSrcA = int.MinValue, curSrcA = 0;

        advanceFactionClock(ref clockA, ref lastMpA, ref advA, ref lastSrcA, ref curSrcA, 20, sourceId: 1, 0).Should().BeTrue();
        advanceFactionClock(ref clockA, ref lastMpA, ref advA, ref lastSrcA, ref curSrcA, 20, sourceId: 2, 0).Should().BeFalse();
        advanceFactionClock(ref clockA, ref lastMpA, ref advA, ref lastSrcA, ref curSrcA, 20, sourceId: 2, 0).Should().BeTrue();
        advanceFactionClock(ref clockA, ref lastMpA, ref advA, ref lastSrcA, ref curSrcA, 20, sourceId: 2, 0).Should().BeTrue();
        clockA.Should().Be(103);

        // Reverse order: Map 2 at 3x, then Map 1 at 1x on MP tick 20 => +3 total
        int clockB = 100;
        int lastMpB = -1, advB = 0, lastSrcB = int.MinValue, curSrcB = 0;

        advanceFactionClock(ref clockB, ref lastMpB, ref advB, ref lastSrcB, ref curSrcB, 20, sourceId: 2, 0).Should().BeTrue();
        advanceFactionClock(ref clockB, ref lastMpB, ref advB, ref lastSrcB, ref curSrcB, 20, sourceId: 2, 0).Should().BeTrue();
        advanceFactionClock(ref clockB, ref lastMpB, ref advB, ref lastSrcB, ref curSrcB, 20, sourceId: 2, 0).Should().BeTrue();
        advanceFactionClock(ref clockB, ref lastMpB, ref advB, ref lastSrcB, ref curSrcB, 20, sourceId: 1, 0).Should().BeFalse();
        clockB.Should().Be(103);
    }

    [Test]
    public void AdvanceFactionClock_RemainsMonotonicAfterSettlingTickZeroMap()
    {
        int clock = 142272;
        int lastMp = 500;
        int adv = 1;
        int lastSrc = 1;
        int curSrc = 1;

        advanceFactionClock(ref clock, ref lastMp, ref adv, ref lastSrc, ref curSrc,
            currentMpTick: 501, sourceId: 99, fallbackSeedTick: 0).Should().BeTrue();

        clock.Should().Be(142273);
    }

    [Test]
    public void CooldownConversion_PreservesExactRemainingAcrossDivergentDisplayClock()
    {
        int cooldownUntil = 142272;
        int factionClock = 100000;
        int displayClock = 40000;

        int rem = cooldownRemaining(cooldownUntil, factionClock);
        rem.Should().Be(42272);

        int displayUntil = toDisplayCooldownUntilTick(cooldownUntil, factionClock, displayClock);
        displayUntil.Should().Be(82272);
        (displayUntil - displayClock).Should().Be(rem);

        // Expired or unset cooldowns map to -1
        toDisplayCooldownUntilTick(142272, 142272, displayClock).Should().Be(-1);
        toDisplayCooldownUntilTick(142272, 150000, displayClock).Should().Be(-1);
        toDisplayCooldownUntilTick(-1, factionClock, displayClock).Should().Be(-1);

        // Overflow clamp
        toDisplayCooldownUntilTick(1000, 0, int.MaxValue - 50).Should().Be(int.MaxValue);
    }

    [Test]
    public void RepeatPenaltyMath_RespectsDurationAndGuards()
    {
        repeatPenaltyDurationTicks.Should().Be(1200000);

        ticksSinceLastPerformed(-1, 100000).Should().Be(int.MaxValue);
        isRepeatPenaltyActive(true, true, -1, 100000, repeatPenaltyDurationTicks).Should().BeFalse();

        // Recently finished (Sea's 89024 save case)
        ticksSinceLastPerformed(89024, 100000).Should().Be(10976);
        isRepeatPenaltyActive(true, true, 89024, 100000, repeatPenaltyDurationTicks).Should().BeTrue();

        // Exact 20-day boundary
        isRepeatPenaltyActive(true, true, 1000, 1000 + repeatPenaltyDurationTicks - 1, repeatPenaltyDurationTicks).Should().BeTrue();
        isRepeatPenaltyActive(true, true, 1000, 1000 + repeatPenaltyDurationTicks, repeatPenaltyDurationTicks).Should().BeFalse();

        // Disabled flags
        isRepeatPenaltyActive(false, true, 89024, 100000, repeatPenaltyDurationTicks).Should().BeFalse();
        isRepeatPenaltyActive(true, false, 89024, 100000, repeatPenaltyDurationTicks).Should().BeFalse();

        // Defensive clamp if clock < lastFinishedTick
        ticksSinceLastPerformed(200000, 100000).Should().Be(0);
    }

    [Test]
    public void ObligationClockMath_PausedFactionDoesNotExpire()
    {
        int triggered = 50000;
        const int daysToExpire = 9;

        obligationActiveForTicks(triggered, 50000).Should().Be(0);
        obligationTicksUntilExpiration(triggered, daysToExpire, 50000).Should().Be(540000);

        // Exactly at 9 active days: still valid (>= 0)
        obligationTicksUntilExpiration(triggered, daysToExpire, 50000 + 540000).Should().Be(0);
        // 1 tick past 9 active days: expired (< 0)
        obligationTicksUntilExpiration(triggered, daysToExpire, 50000 + 540001).Should().Be(-1);
    }

    [Test]
    public void Contract_M1HooksAndProtocol62Unchanged()
    {
        MpVersion.Protocol.Should().Be(62);
        ideoIsolationSource.Should().Contain("namespace Multiplayer.Client.Factions;");
        ideoIsolationSource.Should().Contain("public static class IdeoIsolation");
        ideoIsolationSource.Should().Contain("public static void OnMapTicked(Map map)");
        ideoIsolationSource.Should().Contain("public static void OnWorldTicked()");
    }
}
