using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using Mono.Cecil;

namespace Botanic.FgnVcp
{
    public static class FgnVcpPatcher
    {
        private const string FgnId = "com.Fire.FiresGhettoNetworkMod";
        private const string TmlId = "botanic.toomanylags.fgnaddon";
        internal const string VcpId = "MidnightsFX.ValheimCommunityPatch";
        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("FGN VCP Patcher");
        private static string fgnPath;
        private static System.Version fgnVersion;
        private static byte[] patchedFgn;

        public static IEnumerable<string> TargetDLLs { get { return new string[0]; } }
        public static void Patch(AssemblyDefinition assembly) { }

        public static void Finish()
        {
            new Harmony("botanic.fgn.vcp.preloader").Patch(
                AccessTools.DeclaredMethod(typeof(Chainloader), "Start", Type.EmptyTypes),
                transpiler: new HarmonyMethod(typeof(FgnVcpPatcher), "RedirectFgnStartup"));
        }

        private static IEnumerable<CodeInstruction> RedirectFgnStartup(IEnumerable<CodeInstruction> source)
        {
            var instructions = source.ToList();
            var findPlugins = instructions.Where(instruction =>
            {
                var method = instruction.operand as MethodInfo;
                return method != null && method.DeclaringType == typeof(TypeLoader) && method.Name == "FindPluginTypes"
                    && method.IsGenericMethod && method.GetGenericArguments().SequenceEqual(new[] { typeof(PluginInfo) });
            }).ToArray();
            MethodInfo loadFile = AccessTools.DeclaredMethod(typeof(Assembly), "LoadFile", new[] { typeof(string) });
            var loadPlugins = instructions.Where(instruction => instruction.opcode == OpCodes.Call && Equals(instruction.operand, loadFile)).ToArray();
            if (findPlugins.Length != 1 || loadPlugins.Length != 1)
            {
                Log.LogWarning("Unsupported BepInEx chainloader. Using its original plugin loading rules.");
                return instructions;
            }
            findPlugins[0].operand = AccessTools.DeclaredMethod(typeof(FgnVcpPatcher), "FindPlugins");
            loadPlugins[0].operand = AccessTools.DeclaredMethod(typeof(FgnVcpPatcher), "LoadPluginFile");
            return instructions;
        }

        private static Dictionary<string, List<PluginInfo>> FindPlugins(string directory,
            Func<TypeDefinition, PluginInfo> selector, Func<AssemblyDefinition, bool> filter, string cache)
        {
            var plugins = TypeLoader.FindPluginTypes(directory, selector, filter, cache);
            var entries = plugins.SelectMany(pair => pair.Value.Select(plugin => new { Path = pair.Key, Info = plugin })).ToArray();
            if (!entries.Any(entry => entry.Info.Metadata.GUID == VcpId)
                || !entries.Any(entry => entry.Info.Metadata.GUID == TmlId)) return plugins;
            var fgn = entries.Where(entry => entry.Info.Metadata.GUID == FgnId).ToArray();
            if (fgn.Length != 1) return plugins;
            var candidate = fgn[0];
            var info = candidate.Info;
            var incompatibilities = info.Incompatibilities.ToArray();
            if (!incompatibilities.Any(block => block.IncompatibilityGUID == VcpId)) return plugins;

            var originalDependencies = info.Dependencies;
            MethodInfo setIncompatibilities = AccessTools.PropertySetter(typeof(PluginInfo), "Incompatibilities");
            MethodInfo setDependencies = AccessTools.PropertySetter(typeof(PluginInfo), "Dependencies");
            if (setIncompatibilities == null || setDependencies == null)
            {
                Log.LogWarning("Plugin metadata setters are unavailable. Using the original FGN compatibility rule.");
                return plugins;
            }
            byte[] updated;
            bool metadataTouched = false;
            try
            {
                updated = FgnAssembly.WithVcpCompatibility(File.ReadAllBytes(candidate.Path), FgnId);
                var dependencies = originalDependencies.ToList();
                if (!dependencies.Any(dependency => dependency.DependencyGUID == VcpId))
                    dependencies.Add(new BepInDependency(VcpId, BepInDependency.DependencyFlags.SoftDependency));
                metadataTouched = true;
                setDependencies.Invoke(info, new object[] { dependencies });
                setIncompatibilities.Invoke(info, new object[] { incompatibilities.Where(block => block.IncompatibilityGUID != VcpId).ToArray() });
            }
            catch (Exception error)
            {
                if (metadataTouched)
                {
                    setDependencies.Invoke(info, new object[] { originalDependencies });
                    setIncompatibilities.Invoke(info, new object[] { incompatibilities });
                }
                Log.LogWarning("FGN " + info.Metadata.Version + " compatibility check failed. Using the original FGN loading rules. " + error.GetBaseException().Message);
                return plugins;
            }
            fgnPath = candidate.Path;
            fgnVersion = info.Metadata.Version;
            patchedFgn = updated;
            return plugins;
        }

        private static Assembly LoadPluginFile(string path)
        {
            if (path != fgnPath || patchedFgn == null) return Assembly.LoadFile(path);
            Assembly assembly = Assembly.Load(patchedFgn);
            patchedFgn = null;
            Log.LogInfo("Loaded FGN " + fgnVersion + " with VCP compatibility in memory.");
            return assembly;
        }
    }
}
