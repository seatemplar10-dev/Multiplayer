using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

// Row 587 (F-0754): FactionContext.Set runs in single player (e.g. RecalculateFactionIdeosContext, CaravanFactionScope
// row 450 fallback, WealthRecountFactionPatch, Patch_FogGrid_Faction) when Multiplayer.game == null.
// Reading Multiplayer.WorldComp directly throws NullReferenceException inside get_WorldComp => game.worldComp before '?.'.
// Single player still needs the bare ofPlayer swap (vanilla FactionIdeosTracker.RecalculateIdeosBasedOnPlayerPawns checks
// HomeFaction == Faction.OfPlayer, exercised by Codex selftests cst-sp-same and pl-role-faction).
[TestFixture]
public class Row587FactionContextSpTest
{
    private Assembly compiledAsm = null!;
    private Type factionContextType = null!;
    private Type factionType = null!;
    private Type factionDefType = null!;
    private Type factionManagerType = null!;
    private Type gsmType = null!;
    private Type findType = null!;
    private Type mpType = null!;
    private Type mpGameType = null!;
    private Type mpWorldCompType = null!;
    private Type factionWorldDataType = null!;
    private Type lifecycleType = null!;
    private Type labOffType = null!;

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "Factions", "FactionContext.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    [OneTimeSetUp]
    public void CompileRealFactionContext()
    {
        var fcPath = Path.Combine(SourceRoot(), "Client", "Factions", "FactionContext.cs");
        var fcSource = File.ReadAllText(fcPath);

        const string stubs = """
            using System.Collections.Generic;

            namespace RimWorld
            {
                public class FactionDef
                {
                    public bool isPlayer;
                }

                public class Faction
                {
                    public int loadID;
                    public FactionDef def = new();
                }

                public class GoodwillSituationManager { }

                public class FactionManager
                {
                    public Faction ofPlayer;
                    public Faction OfPlayer => ofPlayer;
                    public GoodwillSituationManager goodwillSituationManager;
                }
            }

            namespace Verse
            {
                public static class Find
                {
                    public static RimWorld.FactionManager FactionManager;
                }
            }

            namespace Multiplayer.Client
            {
                public class FactionWorldData
                {
                    public RimWorld.GoodwillSituationManager goodwillSituationManager;
                }

                public class MultiplayerWorldComp
                {
                    public Dictionary<int, FactionWorldData> factionData = new();
                }

                public class MultiplayerGame
                {
                    public MultiplayerWorldComp worldComp;
                }

                public static class Multiplayer
                {
                    public static MultiplayerGame game;
                    // Intentionally mirrors Source/Client/Multiplayer.cs:51 (no '?.' on game).
                    public static MultiplayerWorldComp WorldComp => game.worldComp;
                }

                public static class MpLifecycleEvents
                {
                    public static int RaiseCount;
                    public static RimWorld.Faction LastFaction;

                    public static void RaiseFactionContextChanged(RimWorld.Faction faction)
                    {
                        RaiseCount++;
                        LastFaction = faction;
                    }
                }

                internal static class LabOff
                {
                    public static bool Row587Off;
                    public static bool Row(int row) => row == 587 && Row587Off;
                }
            }
            """;

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var compilation = CSharpCompilation.Create(
            "Row587FactionContextSpTestAssembly",
            [
                CSharpSyntaxTree.ParseText(stubs, parseOptions),
                CSharpSyntaxTree.ParseText(fcSource, parseOptions)
            ],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        var errors = string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.That(emit.Success, Is.True, "Failed to compile FactionContext.cs:\n" + errors);

        compiledAsm = Assembly.Load(ms.ToArray());
        factionContextType = compiledAsm.GetType("Multiplayer.Client.FactionContext")!;
        factionType = compiledAsm.GetType("RimWorld.Faction")!;
        factionDefType = compiledAsm.GetType("RimWorld.FactionDef")!;
        factionManagerType = compiledAsm.GetType("RimWorld.FactionManager")!;
        gsmType = compiledAsm.GetType("RimWorld.GoodwillSituationManager")!;
        findType = compiledAsm.GetType("Verse.Find")!;
        mpType = compiledAsm.GetType("Multiplayer.Client.Multiplayer")!;
        mpGameType = compiledAsm.GetType("Multiplayer.Client.MultiplayerGame")!;
        mpWorldCompType = compiledAsm.GetType("Multiplayer.Client.MultiplayerWorldComp")!;
        factionWorldDataType = compiledAsm.GetType("Multiplayer.Client.FactionWorldData")!;
        lifecycleType = compiledAsm.GetType("Multiplayer.Client.MpLifecycleEvents")!;
        labOffType = compiledAsm.GetType("Multiplayer.Client.LabOff")!;
    }

    [SetUp]
    public void ResetStatics()
    {
        mpType.GetField("game")!.SetValue(null, null);
        findType.GetField("FactionManager")!.SetValue(null, null);
        lifecycleType.GetField("RaiseCount")!.SetValue(null, 0);
        lifecycleType.GetField("LastFaction")!.SetValue(null, null);
        labOffType.GetField("Row587Off")!.SetValue(null, false);
        factionContextType.GetMethod("Clear")!.Invoke(null, null);
    }

    private object NewPlayerFaction(int id)
    {
        var def = Activator.CreateInstance(factionDefType)!;
        factionDefType.GetField("isPlayer")!.SetValue(def, true);
        var f = Activator.CreateInstance(factionType)!;
        factionType.GetField("loadID")!.SetValue(f, id);
        factionType.GetField("def")!.SetValue(f, def);
        return f;
    }

    private object SetupFactionManager(object initialOfPlayer, out object initialGsm)
    {
        initialGsm = Activator.CreateInstance(gsmType)!;
        var fm = Activator.CreateInstance(factionManagerType)!;
        factionManagerType.GetField("ofPlayer")!.SetValue(fm, initialOfPlayer);
        factionManagerType.GetField("goodwillSituationManager")!.SetValue(fm, initialGsm);
        findType.GetField("FactionManager")!.SetValue(null, fm);
        return fm;
    }

    private object? InvokePush(object faction, bool force = false)
    {
        try
        {
            return factionContextType.GetMethod("Push")!.Invoke(null, [faction, force]);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            throw tie.InnerException;
        }
    }

    private object? InvokePop()
    {
        try
        {
            return factionContextType.GetMethod("Pop")!.Invoke(null, null);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            throw tie.InnerException;
        }
    }

    private int StackCount()
    {
        var stackObj = factionContextType.GetField("stack")!.GetValue(null)!;
        return ((ICollection)stackObj).Count;
    }

    private int RaiseCount() => (int)lifecycleType.GetField("RaiseCount")!.GetValue(null)!;

    [Test]
    public void OutsideSession_SecondPlayerFaction_SwapsOfPlayerOnly()
    {
        var factionA = NewPlayerFaction(10);
        var factionB = NewPlayerFaction(20);
        var fm = SetupFactionManager(factionA, out var initialGsm);

        var pushed = InvokePush(factionB);
        Assert.That(pushed, Is.SameAs(factionB));
        Assert.That(factionManagerType.GetField("ofPlayer")!.GetValue(fm), Is.SameAs(factionB));
        Assert.That(StackCount(), Is.EqualTo(1));
        Assert.That(factionManagerType.GetField("goodwillSituationManager")!.GetValue(fm), Is.SameAs(initialGsm));
        Assert.That(RaiseCount(), Is.EqualTo(1));

        var popped = InvokePop();
        Assert.That(popped, Is.SameAs(factionA));
        Assert.That(factionManagerType.GetField("ofPlayer")!.GetValue(fm), Is.SameAs(factionA));
        Assert.That(StackCount(), Is.EqualTo(0));
        Assert.That(factionManagerType.GetField("goodwillSituationManager")!.GetValue(fm), Is.SameAs(initialGsm));
        Assert.That(RaiseCount(), Is.EqualTo(2));
    }

    [Test]
    public void LabArm_RestoresCrash_AndPopRestoresOfPlayer()
    {
        labOffType.GetField("Row587Off")!.SetValue(null, true);
        var factionA = NewPlayerFaction(10);
        var factionB = NewPlayerFaction(20);
        var fm = SetupFactionManager(factionA, out _);

        Assert.Throws<NullReferenceException>(() => InvokePush(factionB));
        Assert.Throws<NullReferenceException>(() => InvokePop());
        Assert.That(factionManagerType.GetField("ofPlayer")!.GetValue(fm), Is.SameAs(factionA));
        Assert.That(StackCount(), Is.EqualTo(0));
    }

    [Test]
    public void InSession_SwapsGoodwillManagerPerFaction()
    {
        var factionA = NewPlayerFaction(10);
        var factionB = NewPlayerFaction(20);
        var fm = SetupFactionManager(factionA, out _);

        var dataA = Activator.CreateInstance(factionWorldDataType)!;
        var dataB = Activator.CreateInstance(factionWorldDataType)!;
        var worldComp = Activator.CreateInstance(mpWorldCompType)!;
        var dict = (IDictionary)mpWorldCompType.GetField("factionData")!.GetValue(worldComp)!;
        dict.Add(10, dataA);
        dict.Add(20, dataB);

        var game = Activator.CreateInstance(mpGameType)!;
        mpGameType.GetField("worldComp")!.SetValue(game, worldComp);
        mpType.GetField("game")!.SetValue(null, game);

        InvokePush(factionB);
        var gsmB = factionWorldDataType.GetField("goodwillSituationManager")!.GetValue(dataB);
        Assert.That(gsmB, Is.Not.Null);
        Assert.That(factionManagerType.GetField("goodwillSituationManager")!.GetValue(fm), Is.SameAs(gsmB));

        InvokePop();
        var gsmA = factionWorldDataType.GetField("goodwillSituationManager")!.GetValue(dataA);
        Assert.That(gsmA, Is.Not.Null);
        Assert.That(gsmA, Is.Not.SameAs(gsmB));
        Assert.That(factionManagerType.GetField("goodwillSituationManager")!.GetValue(fm), Is.SameAs(gsmA));
    }

    [Test]
    public void InSession_NullFactionData_SwapsOfPlayerWithoutThrow()
    {
        var factionA = NewPlayerFaction(10);
        var factionB = NewPlayerFaction(20);
        var fm = SetupFactionManager(factionA, out var initialGsm);

        var worldComp = Activator.CreateInstance(mpWorldCompType)!;
        mpWorldCompType.GetField("factionData")!.SetValue(worldComp, null);

        var game = Activator.CreateInstance(mpGameType)!;
        mpGameType.GetField("worldComp")!.SetValue(game, worldComp);
        mpType.GetField("game")!.SetValue(null, game);

        Assert.DoesNotThrow(() => InvokePush(factionB));
        Assert.That(factionManagerType.GetField("ofPlayer")!.GetValue(fm), Is.SameAs(factionB));
        Assert.That(factionManagerType.GetField("goodwillSituationManager")!.GetValue(fm), Is.SameAs(initialGsm));

        Assert.DoesNotThrow(() => InvokePop());
        Assert.That(factionManagerType.GetField("ofPlayer")!.GetValue(fm), Is.SameAs(factionA));
        Assert.That(StackCount(), Is.EqualTo(0));
    }

    [Test]
    public void Contract_Row587_SinglePlayerKeepsBareSwap()
    {
        var root = SourceRoot();
        var fcText = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionContext.cs"));
        Assert.That(fcText, Does.Contain("Multiplayer.game != null || LabOff.Row(587)"));
        Assert.That(fcText, Does.Contain("worldComp?.factionData?.TryGetValue"));
        Assert.That(fcText, Does.Not.Contain("Multiplayer.WorldComp?."));

        var settersText = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionContextSetters.cs"));
        Assert.That(settersText, Does.Contain("static bool NoMpGame() => Multiplayer.game == null && !LabOff.Row(450);"));

        string[] spSwapSetters =
        [
            "AttackNowPatch",
            "MapGenFactionPatch",
            "CaravanEnterFactionPatch",
            "WealthRecountFactionPatch",
            "RecalculateFactionIdeosContext",
            "GravshipArriveNewMapFactionPatch"
        ];

        foreach (var cls in spSwapSetters)
        {
            var marker = "class " + cls;
            var start = settersText.IndexOf(marker, StringComparison.Ordinal);
            Assert.That(start, Is.GreaterThanOrEqualTo(0), $"Missing {marker} in FactionContextSetters.cs");
            var nextPatch = settersText.IndexOf("[HarmonyPatch", start + marker.Length, StringComparison.Ordinal);
            var block = nextPatch >= 0 ? settersText.Substring(start, nextPatch - start) : settersText.Substring(start);
            Assert.That(
                block,
                Does.Not.Contain("Multiplayer.Client == null"),
                $"{cls} must keep the bare SP ofPlayer swap for RecalculateIdeosBasedOnPlayerPawns and Codex pl-role-faction");
        }

        var labOffText = File.ReadAllText(Path.Combine(root, "Client", "LabOff.cs"));
        Assert.That(labOffText, Does.Match(@"Owned = \{[^}]*\b587\b"));
    }

    [Test]
    public void Ratchet_RootGetterNullChecks()
    {
        var clientDir = Path.Combine(SourceRoot(), "Client");
        var rx = new Regex(@"Multiplayer\.(WorldComp|GameComp|AsyncWorldTime|ThingsById)\s*(\?\.|\?\?|is\s|==\s*null|!=\s*null)", RegexOptions.Compiled);
        var hits = new List<string>();

        foreach (var file in Directory.EnumerateFiles(clientDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(clientDir, file).Replace('\\', '/');
            if (rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                continue;

            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal)
                    || trimmed.StartsWith("*", StringComparison.Ordinal)
                    || trimmed.StartsWith("/*", StringComparison.Ordinal))
                    continue;
                // Case-sensitive check: "Multiplayer.GameComp" must NOT satisfy "Multiplayer.game".
                if (lines[i].Contains("Multiplayer.game", StringComparison.Ordinal))
                    continue;
                if (rx.IsMatch(lines[i]))
                    hits.Add($"{rel}:{i + 1}: {trimmed}");
            }
        }

        Assert.That(
            hits.Count,
            Is.LessThanOrEqualTo(39),
            $"Found {hits.Count} root-getter null-check sites (ratchet <= 39). Prefer reading Multiplayer.game?.<field> directly (F-0754, row 450):\n"
            + string.Join("\n", hits));
    }
}
