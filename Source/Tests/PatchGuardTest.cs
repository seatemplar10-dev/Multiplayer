using System;
using System.Collections.Generic;
using System.Reflection;
using FluentAssertions;
using HarmonyLib;
using Multiplayer.Client.Util;

namespace Tests;

public class PatchGuardTest
{
    public class FakeDesignatorBase
    {
        public virtual int DesignateSingleCell(int x) => x;
    }

    public class CellDesignator<TArea> : FakeDesignatorBase
    {
        public override int DesignateSingleCell(int x) => x + 10;
    }

    public sealed class ClosedAreaDesignator : CellDesignator<string>
    {
        public override int DesignateSingleCell(int x) => x + 20;
    }

    public sealed class UnoverriddenClosedDesignator : CellDesignator<int>
    {
    }

    public static class GenericMethodHost
    {
        public static int GenericMethod<T>(int x) => x + 1;
    }

    static bool InterceptPrefix(ref int __result)
    {
        __result = 999;
        return false;
    }

    static HarmonyMethod PrefixMethod() =>
        new(typeof(PatchGuardTest).GetMethod(nameof(InterceptPrefix), BindingFlags.Static | BindingFlags.NonPublic)!);

    [Test]
    public void RawHarmonyPatchThrowsOnOpenGenericDeclaringType()
    {
        var harmony = new Harmony("tests.patchguard.raw");
        var openMethod = typeof(CellDesignator<>).GetMethod(
            nameof(FakeDesignatorBase.DesignateSingleCell),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)!;

        // Harmony rejects open generic declaring types (ArgumentException in CoreCLR PrepareMethod, NotSupportedException in Mono)
        Action act = () => harmony.Patch(openMethod, prefix: PrefixMethod());
        act.Should().Throw<Exception>().Where(e => e is NotSupportedException || e is ArgumentException);
    }

    [Test]
    public void IsOpenGenericDistinguishesOpenAndClosedTypesAndMethods()
    {
        var openType = typeof(CellDesignator<>);
        var closedConstructedType = typeof(CellDesignator<string>);
        var closedSubclassType = typeof(ClosedAreaDesignator);

        var openTypeMethod = openType.GetMethod(nameof(FakeDesignatorBase.DesignateSingleCell))!;
        var closedConstructedMethod = closedConstructedType.GetMethod(nameof(FakeDesignatorBase.DesignateSingleCell))!;
        var closedSubclassMethod = closedSubclassType.GetMethod(nameof(FakeDesignatorBase.DesignateSingleCell))!;
        var openGenericMethod = typeof(GenericMethodHost).GetMethod(nameof(GenericMethodHost.GenericMethod))!;
        var closedGenericMethod = openGenericMethod.MakeGenericMethod(typeof(int));

        PatchGuard.IsOpenGeneric(openType).Should().BeTrue();
        PatchGuard.IsOpenGeneric(closedConstructedType).Should().BeFalse();
        PatchGuard.IsOpenGeneric(closedSubclassType).Should().BeFalse();
        PatchGuard.IsOpenGeneric((Type?)null).Should().BeFalse();

        PatchGuard.IsOpenGeneric(openTypeMethod).Should().BeTrue();
        PatchGuard.IsOpenGeneric(openGenericMethod).Should().BeTrue();
        PatchGuard.IsOpenGeneric(closedConstructedMethod).Should().BeFalse();
        PatchGuard.IsOpenGeneric(closedSubclassMethod).Should().BeFalse();
        PatchGuard.IsOpenGeneric(closedGenericMethod).Should().BeFalse();
        PatchGuard.IsOpenGeneric((MethodBase?)null).Should().BeFalse();
    }

    [Test]
    public void PatchOrSkipOpenGenericSkipsOpenTypeAndLogsInfo()
    {
        var harmony = new Harmony("tests.patchguard.skip.opentype");
        var openMethod = typeof(CellDesignator<>).GetMethod(
            nameof(FakeDesignatorBase.DesignateSingleCell),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)!;
        var logs = new List<string>();

        var result = PatchGuard.PatchOrSkipOpenGeneric(harmony, openMethod, prefix: PrefixMethod(), onSkipLog: logs.Add);

        result.Should().BeNull();
        logs.Should().ContainSingle().Which.Should().Contain("Skipping Harmony patch on open generic method")
            .And.Contain("CellDesignator`1:DesignateSingleCell");
    }

    [Test]
    public void PatchOrSkipOpenGenericSkipsOpenGenericMethodAndLogsInfo()
    {
        var harmony = new Harmony("tests.patchguard.skip.openmethod");
        var openGenericMethod = typeof(GenericMethodHost).GetMethod(nameof(GenericMethodHost.GenericMethod))!;
        var logs = new List<string>();

        var result = PatchGuard.PatchOrSkipOpenGeneric(harmony, openGenericMethod, prefix: PrefixMethod(), onSkipLog: logs.Add);

        result.Should().BeNull();
        logs.Should().ContainSingle().Which.Should().Contain("GenericMethodHost:GenericMethod");
    }

    [Test]
    public void PatchOrSkipOpenGenericPatchesClosedGenericAndSubtypeMethods()
    {
        var harmony = new Harmony("tests.patchguard.closed");
        var logs = new List<string>();

        var closedConstructedMethod = typeof(CellDesignator<int>).GetMethod(
            nameof(FakeDesignatorBase.DesignateSingleCell),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)!;
        var closedSubclassMethod = typeof(ClosedAreaDesignator).GetMethod(
            nameof(FakeDesignatorBase.DesignateSingleCell),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)!;

        PatchGuard.PatchOrSkipOpenGeneric(harmony, closedConstructedMethod, prefix: PrefixMethod(), onSkipLog: logs.Add)
            .Should().NotBeNull();
        PatchGuard.PatchOrSkipOpenGeneric(harmony, closedSubclassMethod, prefix: PrefixMethod(), onSkipLog: logs.Add)
            .Should().NotBeNull();

        logs.Should().BeEmpty();
        new UnoverriddenClosedDesignator().DesignateSingleCell(1).Should().Be(999);
        new ClosedAreaDesignator().DesignateSingleCell(1).Should().Be(999);
    }
}
