using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Botanic.FgnVcp
{
    internal static class FgnAssembly
    {
        private const string CompatibilityType = "FiresGhettoNetworkMod.ValheimCommunityPatchCompat";

        internal static byte[] WithVcpCompatibility(byte[] original, string pluginId)
        {
            using (var resolver = new DefaultAssemblyResolver())
            using (var input = new MemoryStream(original, false))
            {
                resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(Paths).Assembly.Location));
                if (!string.IsNullOrEmpty(Paths.ManagedPath)) resolver.AddSearchDirectory(Paths.ManagedPath);
                var reader = new ReaderParameters { AssemblyResolver = resolver };
                using (var assembly = AssemblyDefinition.ReadAssembly(input, reader))
                using (var patcher = AssemblyDefinition.ReadAssembly(typeof(FgnAssembly).Assembly.Location, reader))
                using (var updated = new MemoryStream())
                {
                    AddCompatibility(assembly.MainModule, patcher.MainModule, pluginId);
                    assembly.Write(updated);
                    return updated.ToArray();
                }
            }
        }

        private static void AddCompatibility(ModuleDefinition module, ModuleDefinition patcher, string pluginId)
        {
            var plugin = module.GetTypes().SingleOrDefault(type => type.CustomAttributes.Any(attribute =>
                attribute.AttributeType.FullName == "BepInEx.BepInPlugin" && pluginId.Equals(attribute.ConstructorArguments[0].Value)));
            if (plugin == null)
                throw new NotSupportedException("FGN's plugin entry does not match the discovered metadata.");

            var vcpBlock = plugin.CustomAttributes.FirstOrDefault(attribute => HasPluginAttribute(attribute, "BepInIncompatibility"));
            if (vcpBlock == null) throw new NotSupportedException("FGN's VCP block does not match the discovered metadata.");

            var awake = RequireMethod(plugin, "AwakeCore", false, "System.Void");
            var initialize = RequireMethod(plugin, "ApplyServerSideSimulationPatches", true, "System.Void");
            var summary = RequireMethod(plugin, "EmitServerFeatureSummary", true, "System.Void", "System.Boolean");
            var zoneLoad = module.GetType("FiresGhettoNetworkMod.AutoTune.ZoneLoadPatches");
            var create = RequireMethod(zoneLoad, "ServerCreate", true, "System.Boolean", "ZNetScene",
                "System.Collections.Generic.List`1<ZDO>", "System.Collections.Generic.List`1<ZDO>");
            var initializeCall = FindCall(awake, initialize);
            var summaryCall = FindCall(awake, summary);

            awake.Body.SimplifyMacros();
            var summaryStart = summaryCall.Previous;
            var simulationFlag = initializeCall.Next;
            var setActive = simulationFlag == null ? null : simulationFlag.Next;
            var setSummary = setActive == null || setActive.Next == null ? null : setActive.Next.Next;
            if (summaryStart == null || summaryStart.OpCode != OpCodes.Ldloc
                || simulationFlag == null || simulationFlag.OpCode != OpCodes.Ldc_I4 || !Equals(simulationFlag.Operand, 1)
                || setActive == null || setActive.OpCode != OpCodes.Stsfld
                || ((FieldReference)setActive.Operand).Name != "SimulationActive"
                || ((FieldReference)setActive.Operand).FieldType.FullName != "System.Boolean"
                || setActive.Next == null || setActive.Next.OpCode != OpCodes.Ldc_I4 || !Equals(setActive.Next.Operand, 1)
                || setSummary == null || setSummary.OpCode != OpCodes.Stloc || !Equals(setSummary.Operand, summaryStart.Operand)
                || !awake.Body.Instructions.TakeWhile(instruction => instruction != initializeCall).Any(instruction =>
                    instruction.OpCode == OpCodes.Stloc && Equals(instruction.Operand, summaryStart.Operand)
                    && instruction.Previous != null && instruction.Previous.OpCode == OpCodes.Ldc_I4 && Equals(instruction.Previous.Operand, 0))
                || summaryStart.Offset <= setSummary.Offset
                || IsInsideExceptionRegion(awake, initializeCall) || IsInsideExceptionRegion(awake, summaryStart)
                || IsInsideExceptionRegion(create, create.Body.Instructions[0]))
                throw new NotSupportedException("FGN's server simulation startup no longer has the expected guarded continuation.");

            // TML binds this compatibility type in the FGN assembly.
            var compatibility = module.GetType(CompatibilityType);
            if (compatibility == null) compatibility = CopyCompatibilityType(patcher.GetType(CompatibilityType), module);
            var detect = RequireMethod(compatibility, "Detect", true, "System.Void");
            var sceneGuard = RequireMethod(compatibility, "get_SchedulesSceneObjects", true, "System.Boolean");
            var createGuard = RequireMethod(compatibility, "get_SchedulesObjectCreation", true, "System.Boolean");
            var presence = RequireMethod(compatibility, "HasPrefixFrom", true, "System.Boolean", "System.Reflection.MethodBase", "System.String");
            if (!detect.Body.Instructions.Any(instruction => IsCallTo(instruction, presence)))
                throw new NotSupportedException("FGN's VCP detector does not expose the scene prefix check.");

            var il = awake.Body.GetILProcessor();
            if (!awake.Body.Instructions.Any(instruction => IsCallTo(instruction, detect)))
                il.InsertBefore(awake.Body.Instructions[0], il.Create(OpCodes.Call, detect));
            var warning = awake.Body.Instructions.Select(instruction => instruction.Operand as MethodReference)
                .FirstOrDefault(method => method != null && method.FullName == "System.Void FiresGhettoNetworkMod.LoggerOptions::LogWarning(System.Object)");
            var skipSimulation = il.Create(OpCodes.Br, summaryStart);
            if (warning == null)
                AddGuard(awake, initializeCall, sceneGuard, skipSimulation);
            else
                AddGuard(awake, initializeCall, sceneGuard,
                    il.Create(OpCodes.Ldstr, "Server-Side Simulation is off because ValheimCommunityPatch controls scene object scheduling."),
                    il.Create(OpCodes.Call, warning), skipSimulation);

            var createIl = create.Body.GetILProcessor();
            AddGuard(create, create.Body.Instructions[0], createGuard, createIl.Create(OpCodes.Ldc_I4_1), createIl.Create(OpCodes.Ret));

            if (!plugin.CustomAttributes.Any(attribute => HasPluginAttribute(attribute, "BepInDependency")))
            {
                var constructor = typeof(BepInDependency).GetConstructor(new[] { typeof(string), typeof(BepInDependency.DependencyFlags) });
                var softDependency = new CustomAttribute(module.ImportReference(constructor));
                softDependency.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, FgnVcpPatcher.VcpId));
                softDependency.ConstructorArguments.Add(new CustomAttributeArgument(softDependency.Constructor.Parameters[1].ParameterType,
                    (int)BepInDependency.DependencyFlags.SoftDependency));
                plugin.CustomAttributes.Add(softDependency);
            }
            plugin.CustomAttributes.Remove(vcpBlock);
        }

        private static bool HasPluginAttribute(CustomAttribute attribute, string name)
        {
            return attribute.AttributeType.FullName == "BepInEx." + name
                && FgnVcpPatcher.VcpId.Equals(attribute.ConstructorArguments[0].Value);
        }

        private static MethodDefinition RequireMethod(TypeDefinition type, string name, bool isStatic, string result, params string[] parameters)
        {
            var method = type == null ? null : type.Methods.SingleOrDefault(candidate => candidate.Name == name && candidate.HasBody
                && candidate.IsStatic == isStatic && !candidate.HasGenericParameters && candidate.ReturnType.FullName == result
                && candidate.Parameters.Select(parameter => parameter.ParameterType.FullName).SequenceEqual(parameters));
            if (method == null) throw new NotSupportedException("FGN compatibility method unavailable: " + name + ".");
            return method;
        }

        private static Instruction FindCall(MethodDefinition method, MethodDefinition target)
        {
            var calls = method.Body.Instructions.Where(instruction => IsCallTo(instruction, target)).ToArray();
            if (calls.Length != 1) throw new NotSupportedException("FGN startup call unavailable or ambiguous: " + target.Name + ".");
            return calls[0];
        }

        private static bool IsCallTo(Instruction instruction, MethodDefinition target)
        {
            var reference = instruction.Operand as MethodReference;
            return instruction.OpCode == OpCodes.Call && reference != null && reference.FullName == target.FullName;
        }

        private static bool IsInsideExceptionRegion(MethodDefinition method, Instruction instruction)
        {
            return method.Body.ExceptionHandlers.Any(handler => IsInRange(instruction, handler.TryStart, handler.TryEnd)
                || IsInRange(instruction, handler.HandlerStart, handler.HandlerEnd)
                || IsInRange(instruction, handler.FilterStart, handler.HandlerStart));
        }

        private static bool IsInRange(Instruction instruction, Instruction start, Instruction end)
        {
            return start != null && instruction.Offset >= start.Offset && (end == null || instruction.Offset < end.Offset);
        }

        private static void AddGuard(MethodDefinition method, Instruction anchor, MethodDefinition predicate, params Instruction[] onConflict)
        {
            method.Body.SimplifyMacros();
            var il = method.Body.GetILProcessor();
            var check = il.Create(OpCodes.Call, predicate);
            foreach (var instruction in method.Body.Instructions)
                if (ReferenceEquals(instruction.Operand, anchor)) instruction.Operand = check;
            il.InsertBefore(anchor, check);
            il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, anchor));
            foreach (var instruction in onConflict) il.InsertBefore(anchor, instruction);
            method.Body.OptimizeMacros();
        }

        private static TypeDefinition CopyCompatibilityType(TypeDefinition source, ModuleDefinition module)
        {
            var target = new TypeDefinition(source.Namespace, source.Name, source.Attributes, module.TypeSystem.Object);
            module.Types.Add(target);
            var fields = new Dictionary<string, FieldDefinition>();
            foreach (FieldDefinition field in source.Fields)
            {
                var copy = new FieldDefinition(field.Name, field.Attributes, module.ImportReference(field.FieldType));
                if (field.HasConstant) copy.Constant = field.Constant;
                target.Fields.Add(copy);
                fields.Add(field.FullName, copy);
            }
            var methods = new Dictionary<string, MethodDefinition>();
            foreach (MethodDefinition method in source.Methods)
            {
                var copy = new MethodDefinition(method.Name, method.Attributes, module.ImportReference(method.ReturnType));
                foreach (ParameterDefinition parameter in method.Parameters)
                    copy.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, module.ImportReference(parameter.ParameterType)));
                target.Methods.Add(copy);
                methods.Add(method.FullName, copy);
            }
            foreach (MethodDefinition method in source.Methods)
            {
                var copy = methods[method.FullName];
                if (method.Body.HasExceptionHandlers) throw new InvalidOperationException("Unexpected exception handlers in " + method.Name);
                copy.Body.InitLocals = method.Body.InitLocals;
                foreach (VariableDefinition variable in method.Body.Variables)
                    copy.Body.Variables.Add(new VariableDefinition(module.ImportReference(variable.VariableType)));
                var instructions = new Dictionary<Instruction, Instruction>();
                foreach (var instruction in method.Body.Instructions)
                {
                    var clone = Instruction.Create(OpCodes.Nop);
                    clone.OpCode = instruction.OpCode;
                    copy.Body.Instructions.Add(clone);
                    instructions.Add(instruction, clone);
                }
                foreach (var entry in instructions)
                {
                    object operand = entry.Key.Operand;
                    var field = operand as FieldReference;
                    var call = operand as MethodReference;
                    var type = operand as TypeReference;
                    var branch = operand as Instruction;
                    var variable = operand as VariableDefinition;
                    var parameter = operand as ParameterDefinition;
                    if (field != null) operand = fields.ContainsKey(field.FullName) ? fields[field.FullName] : module.ImportReference(field);
                    else if (call != null) operand = methods.ContainsKey(call.FullName) ? methods[call.FullName] : module.ImportReference(call);
                    else if (type != null) operand = module.ImportReference(type);
                    else if (branch != null) operand = instructions[branch];
                    else if (variable != null) operand = copy.Body.Variables[variable.Index];
                    else if (parameter != null) operand = copy.Parameters[parameter.Index];
                    else if (operand is Instruction[]) throw new InvalidOperationException("Unexpected switch in " + method.Name);
                    entry.Value.Operand = operand;
                }
            }
            foreach (PropertyDefinition property in source.Properties)
            {
                var copy = new PropertyDefinition(property.Name, property.Attributes, module.ImportReference(property.PropertyType));
                copy.GetMethod = methods[property.GetMethod.FullName];
                if (property.SetMethod != null) copy.SetMethod = methods[property.SetMethod.FullName];
                target.Properties.Add(copy);
            }
            return target;
        }
    }
}
