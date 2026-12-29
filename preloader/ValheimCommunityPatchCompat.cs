using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace FiresGhettoNetworkMod
{
    // See the ValheimCommunityPatch compatibility path in upstream FGN 1.6.112.
    public static class ValheimCommunityPatchCompat
    {
        private const string PluginGuid = "MidnightsFX.ValheimCommunityPatch";

        public static bool SchedulesObjectCreation { get; private set; }
        public static bool SchedulesObjectRemoval { get; private set; }
        public static bool SchedulesSceneObjects { get { return SchedulesObjectCreation || SchedulesObjectRemoval; } }

        public static void Detect()
        {
            SchedulesObjectCreation =
                HasPrefixFrom(AccessTools.DeclaredMethod(typeof(ZNetScene), "CreateDestroyObjects", Type.EmptyTypes), null)
                || HasPrefixFrom(AccessTools.DeclaredMethod(typeof(ZNetScene), "CreateObjectsSorted"), null);
            SchedulesObjectRemoval = HasPrefixFrom(AccessTools.DeclaredMethod(typeof(ZNetScene), "RemoveObjects",
                new[] { typeof(List<ZDO>), typeof(List<ZDO>) }), null);
        }

        // TooManyLags 2.0.0 also uses this predicate when VCP's API yields scene scheduling.
        private static bool HasPrefixFrom(MethodBase target, string patchTypeName)
        {
            if (target == null) return false;
            Patches patches = Harmony.GetPatchInfo(target);
            if (patches == null) return false;
            for (int i = 0; i < patches.Prefixes.Count; i++)
            {
                Patch prefix = patches.Prefixes[i];
                if (prefix.owner == PluginGuid && (patchTypeName == null || prefix.PatchMethod.DeclaringType.FullName == patchTypeName))
                    return true;
            }
            return false;
        }
    }
}
