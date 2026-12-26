using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.Common;
using Verse;

namespace Multiplayer.Client.Util;

public static class TypeCache
{
    internal static Dictionary<Type, List<Type>> subClasses = new(); // Type to all subtypes
    internal static Dictionary<Type, List<Type>> subClassesOrdered = new(); // Type to all subtypes, ordered by abstractness then name
    internal static Dictionary<Type, List<Type>> subClassesNonAbstract = new(); // Type to non-abstract subtypes
    internal static Dictionary<Type, List<Type>> interfaceImplementations = new(); // Interface to implementations
    internal static Dictionary<Type, List<Type>> interfaceImplementationsOrdered = new(); // Interface to implementations, ordered by name

    private static bool refreshing;
    internal static long cachedAssembliesSignature;
    internal static long serializationAssembliesSignature;

    internal static long ComputeLoadedAssembliesSignature()
    {
        int count = 0;
        unchecked
        {
            int hash = 17;
            var mods = LoadedModManager.RunningModsListForReading;
            if (mods != null)
            {
                for (int i = 0; i < mods.Count; i++)
                {
                    var loaded = mods[i]?.assemblies?.loadedAssemblies;
                    if (loaded == null) continue;
                    for (int j = 0; j < loaded.Count; j++)
                    {
                        var asm = loaded[j];
                        if (asm == null) continue;
                        count++;
                        hash = hash * 31 + RuntimeHelpers.GetHashCode(asm);
                    }
                }
            }
            return ((long)count << 32) | (uint)hash;
        }
    }

    internal static void MarkSerializationSynced()
    {
        serializationAssembliesSignature = ComputeLoadedAssembliesSignature();
    }

    internal static void Refresh()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            var newSubClasses = new Dictionary<Type, List<Type>>();
            var newSubClassesNonAbstract = new Dictionary<Type, List<Type>>();
            var newInterfaceImplementations = new Dictionary<Type, List<Type>>();
            var newTypeByName = new Dictionary<string, Type>();
            var newTypeByFullName = new Dictionary<string, Type>();

            foreach (var type in GenTypes.AllTypes)
            {
                for (var baseType = type.BaseType; baseType != null; baseType = baseType.BaseType)
                {
                    newSubClasses.GetOrAddNew(baseType).Add(type);
                    if (!type.IsAbstract)
                        newSubClassesNonAbstract.GetOrAddNew(baseType).Add(type);
                }

                foreach (var i in type.GetInterfaces())
                    newInterfaceImplementations.GetOrAddNew(i).Add(type);

                newTypeByName.TryAdd(type.Name, type);
                if (type.FullName != null)
                    newTypeByFullName.TryAdd(type.FullName, type);
            }

            var newSubClassesOrdered = newSubClasses.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.OrderBy(t => t.IsAbstract).ThenBy(t => t.Name).ToList()
            );

            var newInterfaceImplementationsOrdered = newInterfaceImplementations.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.OrderBy(t => t.IsInterface).ThenBy(t => t.Name).ToList()
            );

            subClasses = newSubClasses;
            subClassesOrdered = newSubClassesOrdered;
            subClassesNonAbstract = newSubClassesNonAbstract;
            interfaceImplementations = newInterfaceImplementations;
            interfaceImplementationsOrdered = newInterfaceImplementationsOrdered;
            typeByName = newTypeByName;
            typeByFullName = newTypeByFullName;
            cachedAssembliesSignature = ComputeLoadedAssembliesSignature();
        }
        finally
        {
            refreshing = false;
        }
    }

    internal static void RefreshAfterModConstructors()
    {
        long current = ComputeLoadedAssembliesSignature();
        if (current == cachedAssembliesSignature && current == serializationAssembliesSignature)
            return;

        int prevCount = (int)(serializationAssembliesSignature >> 32);
        int currCount = (int)(current >> 32);

        if (current != cachedAssembliesSignature)
        {
            // GenTypes.ClearCache() triggers GenTypesClearCachePatch.Postfix -> TypeCache.Refresh(),
            // keeping both Verse.GenTypes and Multiplayer.Client.Util.TypeCache synchronized.
            GenTypes.ClearCache();
            if (cachedAssembliesSignature != current)
                Refresh();
        }

        if (current != serializationAssembliesSignature && Multiplayer.serialization != null)
        {
            CompSerialization.Init();
            ApiSerialization.Init();
            DefSerialization.Init();
            serializationAssembliesSignature = current;
            Log.Message($"Multiplayer :: Refreshed TypeCache and serialization caches after late mod assemblies loaded ({prevCount} -> {currCount} assemblies).");
        }
    }

    internal static void CacheTypeHierarchy()
    {
        foreach (var type in GenTypes.AllTypes)
        {
            for (var baseType = type.BaseType; baseType != null; baseType = baseType.BaseType)
            {
                subClasses.GetOrAddNew(baseType).Add(type);
                if (!type.IsAbstract)
                    subClassesNonAbstract.GetOrAddNew(baseType).Add(type);
            }

            foreach (var i in type.GetInterfaces())
                interfaceImplementations.GetOrAddNew(i).Add(type);
        }

        subClassesOrdered = subClasses.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.OrderBy(t => t.IsAbstract).ThenBy(t => t.Name).ToList()
        );

        interfaceImplementationsOrdered = interfaceImplementations.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.OrderBy(t => t.IsInterface).ThenBy(t => t.Name).ToList()
        );
    }

    internal static Dictionary<string, Type> typeByName = new();
    internal static Dictionary<string, Type> typeByFullName = new();

    internal static void CacheTypeByName()
    {
        foreach (var type in GenTypes.AllTypes)
        {
            typeByName.TryAdd(type.Name, type);
            typeByFullName.TryAdd(type.FullName, type);
        }
        cachedAssembliesSignature = ComputeLoadedAssembliesSignature();
    }

    public static IEnumerable<Type> AllSubtypesAndSelf(this Type t)
    {
        return t.AllSubclasses().Concat(t);
    }

    public static IEnumerable<Type> AllImplementing(this Type type)
    {
        return interfaceImplementations.GetValueSafe(type) ?? Enumerable.Empty<Type>();
    }

    public static Type[] AllInterfaceImplementationsOrdered(Type type)
    {
        return type.AllImplementing()
            .OrderBy(t => t.IsInterface)
            .ThenBy(t => t.Name)
            .ToArray();
    }

    public static Type[] AllSubclassesNonAbstractOrdered(Type type)
    {
        return type
            .AllSubclassesNonAbstract()
            .OrderBy(t => t.Name)
            .ToArray();
    }
}
