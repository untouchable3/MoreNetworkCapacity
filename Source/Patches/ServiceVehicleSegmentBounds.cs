using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ColossalFramework;
using HarmonyLib;

namespace MoreNetworkCapacity.Patches
{
    [HarmonyPatch]
    internal static class ServiceVehicleSegmentBounds
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type type in new[] { typeof(MaintenanceTruckAI), typeof(SnowTruckAI), typeof(WaterTruckAI) })
            {
                MethodInfo method = AccessTools.DeclaredMethod(type, "CheckTargetSegment",
                    new[] { typeof(ushort), typeof(Vehicle).MakeByRefType() });
                if (method != null && !method.IsStatic && method.ReturnType == typeof(bool))
                    yield return method;
            }
        }

        private static int ActiveSegmentCapacity()
        {
            NetManager manager = Singleton<NetManager>.instance;
            int length = manager == null || manager.m_segments == null || manager.m_segments.m_buffer == null
                ? 0 : manager.m_segments.m_buffer.Length;
            return PatchState.ExpansionEnabled ? length : Math.Min(length, Capacity.VanillaSegmentCapacity);
        }

        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            List<CodeInstruction> code = new List<CodeInstruction>(instructions);
            FieldInfo target = AccessTools.Field(typeof(Vehicle), "m_targetBuilding");
            int match = -1;
            for (int i = 1; i + 1 < code.Count; ++i)
            {
                if (code[i - 1].opcode != OpCodes.Ldfld || !Equals(code[i - 1].operand, target)
                    || code[i].opcode != OpCodes.Ldc_I4 || !Equals(code[i].operand, Capacity.VanillaSegmentCapacity)
                    || (code[i + 1].opcode != OpCodes.Blt && code[i + 1].opcode != OpCodes.Blt_S))
                    continue;
                if (match >= 0)
                {
                    Logging.Warning("Ambiguous service vehicle segment bound: " + original.DeclaringType.Name);
                    return code;
                }
                match = i;
            }
            if (match < 0)
            {
                Logging.Warning("Missing service vehicle segment bound: " + original.DeclaringType.Name);
                return code;
            }
            code[match].opcode = OpCodes.Call;
            code[match].operand = AccessTools.Method(typeof(ServiceVehicleSegmentBounds), "ActiveSegmentCapacity");
            return code;
        }
    }
}