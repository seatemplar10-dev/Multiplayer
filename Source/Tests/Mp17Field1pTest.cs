using System.Collections;
using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Multiplayer.Common;

namespace Tests;

[TestFixture]
public class Mp17Field1pTest
{
    private Assembly c13Asm = null!;
    private Type c13PlanType = null!;
    private Type targetEntryType = null!;
    private Type patchEntryType = null!;
    private MethodInfo decideMethod = null!;

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Client", "Patches", "InterfaceSkipPostfixGuardPlan.cs")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Source root not found");
        return dir!.FullName;
    }

    [OneTimeSetUp]
    public void CompileC13Plan()
    {
        var planPath = Path.Combine(SourceRoot(), "Client", "Patches", "InterfaceSkipPostfixGuardPlan.cs");
        var planSource = File.ReadAllText(planPath);

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var compilation = CSharpCompilation.Create(
            "Mp17C13PlanTestAssembly",
            [CSharpSyntaxTree.ParseText(planSource, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        var errors = string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.That(emit.Success, Is.True, "Failed to compile InterfaceSkipPostfixGuardPlan.cs:\n" + errors);

        c13Asm = Assembly.Load(ms.ToArray());
        c13PlanType = c13Asm.GetType("Multiplayer.Client.Patches.C13Plan")!;
        targetEntryType = c13Asm.GetType("Multiplayer.Client.Patches.C13Plan+TargetEntry")!;
        patchEntryType = c13Asm.GetType("Multiplayer.Client.Patches.C13Plan+PatchEntry")!;
        decideMethod = c13PlanType.GetMethod("Decide")!;
    }

    private object MakePatch(string kind, string owner, string name, bool returnsVoid = true, bool returnsBool = false)
    {
        var p = Activator.CreateInstance(patchEntryType)!;
        patchEntryType.GetField("kind")!.SetValue(p, kind);
        patchEntryType.GetField("owner")!.SetValue(p, owner);
        patchEntryType.GetField("name")!.SetValue(p, name);
        patchEntryType.GetField("declaringType")!.SetValue(p, name.Split("::")[0]);
        patchEntryType.GetField("returnsVoid")!.SetValue(p, returnsVoid);
        patchEntryType.GetField("returnsBool")!.SetValue(p, returnsBool);
        return p;
    }

    private object RunDecide(string targetName, string mpPrefixName, string foreignOwner, string foreignPostfixName)
    {
        var t = Activator.CreateInstance(targetEntryType)!;
        targetEntryType.GetField("name")!.SetValue(t, targetName);
        targetEntryType.GetField("returnsVoid")!.SetValue(t, true);
        var patches = (IList)targetEntryType.GetField("patches")!.GetValue(t)!;
        patches.Add(MakePatch("prefix", "multiplayer", mpPrefixName, returnsVoid: false, returnsBool: true));
        patches.Add(MakePatch("postfix", foreignOwner, foreignPostfixName, returnsVoid: true, returnsBool: false));
        return decideMethod.Invoke(null, [t])!;
    }

    [Test]
    public void Mp3_C13Plan_PrefixSkipDeny_UnblocksSaveLoadAndTickManagerUpdate()
    {
        var deny = (IDictionary<string, string>)c13PlanType.GetField("PrefixSkipDeny")!.GetValue(null)!;
        deny.Should().ContainKey("Verse.LoadedObjectDirectory::Clear");
        deny.Should().ContainKey("Verse.SavedGameLoaderNow::LoadGameFromSaveFileNow");
        deny.Should().ContainKey("Verse.TickManager::TickManagerUpdate");

        var loadDecision = RunDecide(
            "Verse.SavedGameLoaderNow::LoadGameFromSaveFileNow",
            "Multiplayer.Client.LoadPatch::Prefix",
            "alienworlds",
            "AlienWorlds.PostSaveLoadHook::Postfix");
        ((bool)loadDecision.GetType().GetProperty("Guarded")!.GetValue(loadDecision)!).Should().BeFalse();
        ((bool)loadDecision.GetType().GetField("prefixChannel")!.GetValue(loadDecision)!).Should().BeFalse();
        ((string)loadDecision.GetType().GetField("targetReason")!.GetValue(loadDecision)!).Should().Contain("substitutes");
        ((IList)loadDecision.GetType().GetField("notGated")!.GetValue(loadDecision)!).Count.Should().Be(1);

        var tickDecision = RunDecide(
            "Verse.TickManager::TickManagerUpdate",
            "Multiplayer.Client.TickPatch::Prefix",
            "chezhoulib",
            "ChezhouLib.Patch_ClRenderPatchSynchronization::Postfix");
        ((bool)tickDecision.GetType().GetProperty("Guarded")!.GetValue(tickDecision)!).Should().BeFalse();
        ((bool)tickDecision.GetType().GetField("prefixChannel")!.GetValue(tickDecision)!).Should().BeFalse();
        ((string)tickDecision.GetType().GetField("targetReason")!.GetValue(tickDecision)!).Should().Contain("substitutes");
        ((IList)tickDecision.GetType().GetField("notGated")!.GetValue(tickDecision)!).Count.Should().Be(1);

        // Control: non-denied void target with a Multiplayer bool prefix remains gated
        var controlDecision = RunDecide(
            "RimWorld.SomeTarget::DoWork",
            "Multiplayer.Client.SomePatch::Prefix",
            "somemod",
            "SomeMod.SomePostfix::Postfix");
        ((bool)controlDecision.GetType().GetProperty("Guarded")!.GetValue(controlDecision)!).Should().BeTrue();
        ((bool)controlDecision.GetType().GetField("prefixChannel")!.GetValue(controlDecision)!).Should().BeTrue();
        ((IList)controlDecision.GetType().GetField("gated")!.GetValue(controlDecision)!).Count.Should().Be(1);
    }

    [Test]
    public void Mp1_FinalizeLoadingFactionPatches_PresentAndTrimmed()
    {
        var root = SourceRoot();
        var setters = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionContextSetters.cs"));
        setters.Should().Contain("[HarmonyPatch(typeof(Map), nameof(Map.FinalizeLoading))]");
        setters.Should().Contain("class MapFinalizeLoadingFactionPatch");
        setters.Should().Contain("[HarmonyPatch(typeof(MapParent), nameof(MapParent.FinalizeLoading))]");
        setters.Should().Contain("class MapParentFinalizeLoadingFactionPatch");
        setters.Should().Contain("__instance.PushFaction(target, force: true)");
        setters.Should().Contain("map.PushFaction(faction, force: true)");

        // Council trim: PostMapInit must not be added to ThingMethodPatches
        var thingPatches = File.ReadAllText(Path.Combine(root, "Client", "Patches", "ThingMethodPatches.cs"));
        thingPatches.Should().NotContain("PostMapInit");
    }

    [Test]
    public void Mp2_TryGetQuestMap_EvaluatesIsPlayerHomeUnderMapParentFaction()
    {
        var src = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "AsyncTime", "MultiplayerAsyncQuest.cs"));
        src.Should().Contain("if (mapParent.Faction is { IsPlayer: true })");
        src.Should().Contain("using (MpScope.PushFaction(mapParent.Faction))");
        src.Should().Contain("isPlayerHome = mapParent.Map.IsPlayerHome;");
    }

    [Test]
    public void Mp4_Forbiddables_PatchesPostSplitOffAndRemovesActiveDropPodSkip()
    {
        var src = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "Factions", "Forbiddables.cs"));
        src.Should().Contain("[HarmonyPatch(typeof(CompForbiddable), nameof(CompForbiddable.PostSplitOff))]");
        src.Should().Contain("class PostSplitOffForbidPatch");
        src.Should().Contain("piece.SetForbidden(__instance.Forbidden, false);");
        src.Should().NotContain("ThingDefOf.ActiveDropPod");
    }

    [Test]
    public void Mp5a_IdeoIsolation_PushesAndPopsLordFactionInTickAndApplyOutcome()
    {
        var src = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "Factions", "IdeoIsolation.cs"));
        src.Should().Contain("internal static bool TryPushLordFaction(LordJob_Ritual ritualJob, Faction lordFaction, out Map pushedMap)");
        src.Should().Contain("map.PushFaction(lordFaction, force: true);");
        src.Should().Contain("FactionExtensions.PushFaction(null, lordFaction, force: true);");

        int tickIdx = src.IndexOf("class LordJobRitualTickCompDatasPatch", StringComparison.Ordinal);
        int outcomeIdx = src.IndexOf("class LordJobRitualApplyOutcomePatch", StringComparison.Ordinal);
        int exposeIdx = src.IndexOf("class LordJobRitualExposeCompDatasPatch", StringComparison.Ordinal);
        tickIdx.Should().BeGreaterThan(0);
        outcomeIdx.Should().BeGreaterThan(tickIdx);
        exposeIdx.Should().BeGreaterThan(outcomeIdx);

        var tickBlock = src.Substring(tickIdx, outcomeIdx - tickIdx);
        tickBlock.Should().Contain("IdeoIsolation.TryPushLordFaction");
        tickBlock.Should().Contain("__state.pushedMap.PopFaction();");

        var outcomeBlock = src.Substring(outcomeIdx, exposeIdx - outcomeIdx);
        outcomeBlock.Should().Contain("IdeoIsolation.TryPushLordFaction");
        outcomeBlock.Should().Contain("__state.pushedMap.PopFaction();");
    }

    [Test]
    public void Mp5b_RitualSession_GuardsAllThreeSyncedMethodsAndPreservesProtocol62()
    {
        MpVersion.Protocol.Should().Be(62);
        var src = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "Persistent", "RitualSession.cs"));
        var occurrences = src.Split("if (!BelongsTo(Faction.OfPlayerSilentFail)) return;").Length - 1;
        occurrences.Should().Be(3, "Remove(), Start(), and SetGravshipRitualData() must each guard synced ownership");
    }

    [Test]
    public void Mp5c_DateNotifierPatch_GuardsSpNullAndMultifaction()
    {
        var src = File.ReadAllText(Path.Combine(SourceRoot(), "Client", "AsyncTime", "AsyncTimePatches.cs"));
        int idx = src.IndexOf("class DateNotifierPatch", StringComparison.Ordinal);
        int nextIdx = src.IndexOf("class TickListAdd", idx, StringComparison.Ordinal);
        var block = src.Substring(idx, nextIdx - idx);

        block.Should().NotContain("Multiplayer.Client == null && Multiplayer.RealPlayerFaction != null");
        block.Should().Contain("Multiplayer.Client == null || Multiplayer.game == null || Multiplayer.RealPlayerFaction == null || Multiplayer.game.gameComp is { multifaction: true }");
        block.Should().Contain("var asyncTime = map?.AsyncTime();");
    }

    [Test]
    public void Mp5f_FactionCreatorFullPushAndImguiMouseReplayWarningLogsException()
    {
        var root = SourceRoot();
        var fc = File.ReadAllText(Path.Combine(root, "Client", "Factions", "FactionCreator.cs"));
        fc.Should().NotContain("MpScope.PushFaction(newFaction)");
        int genIdx = fc.IndexOf("if (creationData.generateMap)", StringComparison.Ordinal);
        int initIdx = fc.IndexOf("InitNewGame(scenario);", genIdx, StringComparison.Ordinal);
        var genBlock = fc.Substring(genIdx, initIdx - genIdx);
        genBlock.Should().Contain("FactionExtensions.PushFaction(null, newFaction, force: true);");
        genBlock.Should().Contain("FactionExtensions.PopFaction();");

        var replay = File.ReadAllText(Path.Combine(root, "Client", "Patches", "ImguiMouseReplay.cs"));
        replay.Should().Contain("Log.Warning($\"Multiplayer: mouse event replay (row 197) failed and is now off for this session: {e}\");");
    }
}
