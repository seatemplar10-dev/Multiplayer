#nullable enable
using System;
using System.Reflection;
using HarmonyLib;

namespace Multiplayer.Client.Util;

/// <summary>
/// Guards Harmony patching against open-generic types and methods that Harmony cannot patch.
/// No game types here so unit tests can link this file directly.
/// </summary>
public static class PatchGuard
{
    public static bool IsOpenGeneric(Type? type) => type != null && type.ContainsGenericParameters;

    public static bool IsOpenGeneric(MethodBase? method) =>
        method != null && (method.ContainsGenericParameters || (method.DeclaringType?.ContainsGenericParameters ?? false));

    public static MethodInfo? PatchOrSkipOpenGeneric(
        Harmony harmony,
        MethodBase original,
        HarmonyMethod? prefix = null,
        HarmonyMethod? postfix = null,
        HarmonyMethod? transpiler = null,
        HarmonyMethod? finalizer = null,
        Action<string>? onSkipLog = null)
    {
        if (IsOpenGeneric(original))
        {
            var owner = original.DeclaringType?.FullName ?? original.DeclaringType?.Name ?? "<global>";
            onSkipLog?.Invoke($"Multiplayer :: Skipping Harmony patch on open generic method {owner}:{original.Name}");
            return null;
        }

        return harmony.Patch(original, prefix, postfix, transpiler, finalizer);
    }
}
