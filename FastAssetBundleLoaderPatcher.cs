using System;
using System.Collections.Generic;
using HarmonyLib;
using Mono.Cecil;

namespace FastAssetBundleLoader;

public static class FastAssetBundleLoaderPatcher
{
    internal static Harmony Harmony { get; } = new("FastAssetBundleLoader");

    public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();

    public static void Finish()
    {
        Harmony.PatchAll(typeof(FastAssetBundleLoaderPatcher).Assembly);
    }

    public static void Patch(AssemblyDefinition _)
    {
    }
}
