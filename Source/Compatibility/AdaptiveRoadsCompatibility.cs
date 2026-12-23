using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using ColossalFramework;
using HarmonyLib;
using MoreNetworkCapacity.Patches;

namespace MoreNetworkCapacity.Compatibility
{
    internal static class AdaptiveRoadsCompatibility
    {
        private const string AssemblyName = "AdaptiveRoads";
        private const string ModName = "AdaptiveRoads";

        private static readonly HashSet<string> PatchedMethods =
            new HashSet<string>();

        private static object _preparedInstance;
        private static bool _createHookInstalled;
        private static bool _deserializeHookInstalled;
        private static bool _deserializeEntryHookInstalled;
        [ThreadStatic]
        private static bool? _deserializeExpansion;
        private static bool _lifeCycleLoadHookInstalled;
        private static bool _asymPavementColorPrefixPatched;
        private static bool _waitingLogged;
        private static readonly CompatibilityRetryGate RetryGate =
            new CompatibilityRetryGate(120);
        private static Assembly _assembly;
        private static Type _managerType;
        private static bool _assemblyLoadSubscribed;
        private static bool _runtimePatchesReady;
        private static bool _runtimePatchPassFailed;

        internal static bool RetryPending { get { return RetryGate.Pending; } }

        internal static void Apply(Harmony harmony)
        {
            TryApply(harmony, true);
        }

        internal static void PrepareForNetworkDeserialize(
            Harmony harmony,
            bool expandedSave)
        {
            TryApply(harmony, expandedSave);
        }

        internal static void Retry(Harmony harmony)
        {
            int generation;
            if (RetryGate.TryBegin(out generation))
                TryApply(harmony, true, generation);

            // AdaptiveRoads may install/rebuild rendering patches after the
            // level-load compatibility pass. This is deliberately one-shot;
            // NetworkColorOffsetPatch owns the guard.
            if (NetworkColorOffsetPatch.LatePassPending)
                NetworkColorOffsetPatch.ReapplyFinalPass(harmony);
        }

        internal static void Reset()
        {
            _preparedInstance = null;
            _createHookInstalled = false;
            _deserializeHookInstalled = false;
            _deserializeEntryHookInstalled = false;
            _deserializeExpansion = null;
            _lifeCycleLoadHookInstalled = false;
            _asymPavementColorPrefixPatched = false;
            _waitingLogged = false;
            _assembly = null;
            _managerType = null;
            _runtimePatchesReady = false;
            _runtimePatchPassFailed = false;
            if (_assemblyLoadSubscribed)
            {
                AppDomain.CurrentDomain.AssemblyLoad -= AssemblyLoaded;
                _assemblyLoadSubscribed = false;
            }
            RetryGate.Reset();
            PatchedMethods.Clear();
        }

        private static void TryApply(
            Harmony harmony,
            bool allowImmediateExpansion)
        {
            RetryGate.Request();
            TryApply(harmony, allowImmediateExpansion, RetryGate.Generation);
        }

        private static void AssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            if (args.LoadedAssembly.FullName.StartsWith(
                    AssemblyName + ",", StringComparison.Ordinal))
                RetryGate.Request();
        }

        private static void TryApply(
            Harmony harmony,
            bool allowImmediateExpansion,
            int generation)
        {
            if (!_assemblyLoadSubscribed)
            {
                AppDomain.CurrentDomain.AssemblyLoad += AssemblyLoaded;
                _assemblyLoadSubscribed = true;
            }
            Assembly assembly = _assembly;
            if (assembly == null)
                assembly = ThirdPartyCapacityCompatibility.FindLoadedAssembly(AssemblyName);
            if (assembly == null)
            {
                if (!_waitingLogged)
                {
                    Logging.Info(
                        "AdaptiveRoads is not loaded yet; compatibility "
                        + "will resume if the assembly is loaded.");
                    _waitingLogged = true;
                }

                RetryGate.Complete(generation);
                return;
            }

            _assembly = assembly;
            Type type = _managerType;
            if (type == null)
                type = ThirdPartyCapacityCompatibility.FindType(
                    assembly, "AdaptiveRoads.Manager.NetworkExtensionManager", ModName);
            if (type == null)
            {
                return;
            }
            _managerType = type;

            EnsureRuntimePatches(harmony, assembly, type);
            EnsureAsymPavementColorPrefix(harmony, assembly);
            EnsureCreateHook(harmony, type);
            EnsureDeserializeHook(harmony, type);
            EnsureLifeCycleLoadHook(harmony, assembly);

            object instance = ArrayCompatibility.GetStaticInstance(
                type,
                "RawInstance",
                "instance_",
                "AdaptiveRoads NetworkExtensionManager");
            if (instance == null)
            {
                if (!_waitingLogged)
                {
                    Logging.Warning(
                        "AdaptiveRoads NetworkExtensionManager is not "
                        + "initialized yet; runtime patches are installed "
                        + "and buffer expansion will run when Create or "
                        + "Awake completes.");
                    _waitingLogged = true;
                }

                return;
            }

            if (allowImmediateExpansion && PrepareInstance(type, instance))
            {
                Logging.Info("AdaptiveRoads compatibility pass completed.");
            }
            if (_runtimePatchesReady && _createHookInstalled
                && _deserializeHookInstalled && _deserializeEntryHookInstalled
                && _lifeCycleLoadHookInstalled
                && _asymPavementColorPrefixPatched
                && ReferenceEquals(_preparedInstance, instance))
            {
                RetryGate.Complete(generation);
                Logging.Info("AdaptiveRoads compatibility ready; simulation polling stopped until a lifecycle request.");
            }
        }

        private static bool PrepareInstance(
            Type managerType,
            object instance)
        {
            if (instance == null)
            {
                return false;
            }

            if (ReferenceEquals(_preparedInstance, instance))
            {
                return false;
            }

            FieldInfo nodeBuffer = ThirdPartyCapacityCompatibility.FindField(
                managerType,
                "NodeBuffer");
            Type nodeElementType = GetElementType(
                nodeBuffer,
                "AdaptiveRoads NodeBuffer");
            ArrayCompatibility.ExpandDirect(
                nodeBuffer,
                instance,
                Capacity.VanillaNodeCapacity,
                Capacity.ExpandedNodeCapacity,
                CreateInitFactory(nodeElementType, "Init", false, false),
                false,
                "AdaptiveRoads NetworkExtensionManager.NodeBuffer");

            FieldInfo segmentBuffer =
                ThirdPartyCapacityCompatibility.FindField(
                    managerType,
                    "SegmentBuffer");
            Type segmentElementType = GetElementType(
                segmentBuffer,
                "AdaptiveRoads SegmentBuffer");
            ArrayCompatibility.ExpandDirect(
                segmentBuffer,
                instance,
                Capacity.VanillaSegmentCapacity,
                Capacity.ExpandedSegmentCapacity,
                CreateInitFactory(segmentElementType, "Init", false, false),
                false,
                "AdaptiveRoads NetworkExtensionManager.SegmentBuffer");

            FieldInfo segmentEndBuffer =
                ThirdPartyCapacityCompatibility.FindField(
                    managerType,
                    "SegmentEndBuffer");
            Type segmentEndElementType = GetElementType(
                segmentEndBuffer,
                "AdaptiveRoads SegmentEndBuffer");
            ArrayCompatibility.ExpandDirect(
                segmentEndBuffer,
                instance,
                Capacity.VanillaSegmentCapacity * 2,
                Capacity.ExpandedSegmentCapacity * 2,
                CreateInitFactory(
                    segmentEndElementType,
                    "Init",
                    true,
                    false),
                false,
                "AdaptiveRoads NetworkExtensionManager.SegmentEndBuffer");

            ArrayCompatibility.ExpandDirect(
                ThirdPartyCapacityCompatibility.FindField(
                    managerType,
                    "m_updatedNodes"),
                instance,
                512,
                1016,
                null,
                false,
                "AdaptiveRoads NetworkExtensionManager.m_updatedNodes");
            ArrayCompatibility.ExpandDirect(
                ThirdPartyCapacityCompatibility.FindField(
                    managerType,
                    "m_updatedSegments"),
                instance,
                576,
                1016,
                null,
                false,
                "AdaptiveRoads NetworkExtensionManager.m_updatedSegments");

            if (!HasExpectedLength(
                    nodeBuffer,
                    instance,
                    Capacity.ExpandedNodeCapacity)
                || !HasExpectedLength(
                    segmentBuffer,
                    instance,
                    Capacity.ExpandedSegmentCapacity)
                || !HasExpectedLength(
                    segmentEndBuffer,
                    instance,
                    Capacity.ExpandedSegmentCapacity * 2)
                || !HasExpectedLength(
                    ThirdPartyCapacityCompatibility.FindField(
                        managerType,
                        "m_updatedNodes"),
                    instance,
                    Capacity.ExpandedNodeCapacity / 64)
                || !HasExpectedLength(
                    ThirdPartyCapacityCompatibility.FindField(
                        managerType,
                        "m_updatedSegments"),
                    instance,
                    Capacity.ExpandedSegmentCapacity / 64))
            {
                Logging.Error(
                    "AdaptiveRoads buffer expansion did not reach the "
                    + "expected lengths; compatibility remains pending.");
                return false;
            }

            _preparedInstance = instance;
            _waitingLogged = false;
            Logging.Info(
                "Expanded AdaptiveRoads runtime buffers: nodes="
                + Capacity.ExpandedNodeCapacity
                + ", segments="
                + Capacity.ExpandedSegmentCapacity
                + ", segmentEnds="
                + (Capacity.ExpandedSegmentCapacity * 2)
                + ".");
            return true;
        }

        private static void EnsureRuntimePatches(
            Harmony harmony,
            Assembly assembly,
            Type managerType)
        {
            if (_runtimePatchesReady) return;
            _runtimePatchPassFailed = false;
            if (harmony == null)
            {
                Logging.Warning(
                    "Harmony is unavailable; AdaptiveRoads runtime "
                    + "limit compatibility is inactive.");
                return;
            }

            int previousCount = PatchedMethods.Count;
            PatchMethod(
                harmony,
                managerType,
                "UpdateAllNetworkFlags",
                Type.EmptyTypes,
                "AllNetworkLimitsTranspiler");
            PatchMethod(
                harmony,
                managerType,
                "get_SerializationCapacity",
                Type.EmptyTypes,
                "SerializationCapacityTranspiler");

            PatchMethod(
                harmony,
                ThirdPartyCapacityCompatibility.FindType(
                    assembly,
                    "AdaptiveRoads.Manager.NetInfoExtionsion+Net",
                    ModName),
                "RemoveSegmentUserValue",
                new Type[] { typeof(int) },
                "SegmentLimitTranspiler");
            PatchMethod(
                harmony,
                ThirdPartyCapacityCompatibility.FindType(
                    assembly,
                    "AdaptiveRoads.Manager.NetInfoExtionsion+Net",
                    ModName),
                "AllocateUserData",
                Type.EmptyTypes,
                "SegmentLimitTranspiler");
            PatchMethod(
                harmony,
                ThirdPartyCapacityCompatibility.FindType(
                    assembly,
                    "AdaptiveRoads.Util.RoadUtils",
                    ModName),
                "SetDirectionImpl",
                new Type[] { typeof(bool) },
                "SegmentLimitTranspiler");
            PatchMethod(
                harmony,
                ThirdPartyCapacityCompatibility.FindType(
                    assembly,
                    "AdaptiveRoads.Util.RoadEditorUtils",
                    ModName),
                "RefreshAllNetworks",
                Type.EmptyTypes,
                "NodeLimitTranspiler");
            PatchMethod(
                harmony,
                ThirdPartyCapacityCompatibility.FindType(
                    assembly,
                    "AdaptiveRoads.UI.RoadEditor.Overlay",
                    ModName),
                "RenderOverlay",
                new Type[] { typeof(RenderManager.CameraInfo) },
                "SegmentLimitTranspiler");

            Type trackManager = ThirdPartyCapacityCompatibility.FindType(
                assembly,
                "AdaptiveRoads.Manager.TrackManager",
                ModName);
            PatchMethod(
                harmony,
                trackManager,
                "EndRendering",
                1,
                "AllNetworkLimitsTranspiler");
            PatchMethod(
                harmony,
                trackManager,
                "CalculateGroupData",
                7,
                "AllNetworkLimitsTranspiler");
            PatchMethod(
                harmony,
                trackManager,
                "PopulateGroupData",
                12,
                "AllNetworkLimitsTranspiler");

            Type netUtil = ThirdPartyCapacityCompatibility.FindType(
                assembly,
                "KianCommons.NetUtil",
                ModName);
            PatchMethod(
                harmony,
                netUtil,
                "IsSegmentValid",
                new Type[] { typeof(ushort) },
                "SegmentLimitTranspiler");
            PatchMethod(
                harmony,
                netUtil,
                "AssertSegmentValid",
                new Type[] { typeof(ushort) },
                "SegmentLimitTranspiler");
            PatchMethod(
                harmony,
                netUtil,
                "IsNodeValid",
                new Type[] { typeof(ushort) },
                "NodeLimitTranspiler");
            PatchSimilarLaneIterators(harmony, assembly);
            PatchMethod(harmony, ThirdPartyCapacityCompatibility.FindType(
                assembly, "AdaptiveRoads.Manager.NetLaneExt", ModName),
                "GenerateRenderData", 2, "TrackNodeColorsTranspiler");
            PatchMethod(harmony, ThirdPartyCapacityCompatibility.FindType(
                assembly, "AdaptiveRoads.Data.NetworkExtensions.LaneTransition", ModName),
                "GenerateRenderData", 2, "TrackNodeColorsTranspiler");
            PatchOptionalDebugTools(harmony, assembly);

            if (PatchedMethods.Count == 0)
            {
                Logging.Warning(
                    "No known AdaptiveRoads runtime capacity loops were "
                    + "patched.");
                return;
            }

            if (PatchedMethods.Count != previousCount)
            {
                Logging.Info(
                    "Patched "
                    + PatchedMethods.Count
                    + " AdaptiveRoads runtime capacity methods.");
            }
            _runtimePatchesReady = !_runtimePatchPassFailed && PatchedMethods.Count != 0;
        }

        private static void PatchOptionalDebugTools(Harmony harmony, Assembly assembly)
        {
            foreach (string name in new[] { "PWSelector", "PWModifier" })
            {
                Type debugType = assembly.GetType("AdaptiveRoads.UI.Debug." + name, false);
                if (debugType != null)
                    PatchMethod(harmony, debugType, "Refresh", Type.EmptyTypes,
                        "RefreshSegmentsTranspiler");
            }
        }

        private static void EnsureAsymPavementColorPrefix(
            Harmony harmony,
            Assembly assembly)
        {
            if (harmony == null || _asymPavementColorPrefixPatched)
            {
                return;
            }

            try
            {
                Type patchType = ThirdPartyCapacityCompatibility.FindType(
                    assembly,
                    "AdaptiveRoads.Patches.AsymPavements."
                    + "RefreshJunctionDataPatch",
                    ModName);
                if (patchType == null)
                {
                    return;
                }

                MethodInfo target = patchType.GetMethod(
                    "Prefix",
                    BindingFlags.Static
                    | BindingFlags.Public
                    | BindingFlags.NonPublic);
                MethodInfo transpiler = typeof(AdaptiveRoadsCompatibility)
                    .GetMethod(
                        "AdaptiveRoadsColorPrefixTranspiler",
                        BindingFlags.Static
                        | BindingFlags.Public
                        | BindingFlags.NonPublic);
                if (target == null || transpiler == null)
                {
                    Logging.Warning(
                        "Could not resolve AdaptiveRoads AsymPavements "
                        + "RefreshJunctionData Prefix for color compatibility.");
                    return;
                }

                harmony.Patch(
                    target,
                    null,
                    null,
                    new HarmonyMethod(transpiler),
                    null);
                _asymPavementColorPrefixPatched = true;
                Logging.Info(
                    "Patched AdaptiveRoads AsymPavements "
                    + "RefreshJunctionData Prefix to use the expanded "
                    + "node-color base.");
            }
            catch (Exception exception)
            {
                Logging.Warning(
                    "Failed to patch AdaptiveRoads AsymPavements color "
                    + "Prefix: "
                    + exception.GetType().Name
                    + ".");
            }
        }

        public static IEnumerable<CodeInstruction>
            AdaptiveRoadsColorPrefixTranspiler(
                IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list =
                new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(
                typeof(Capacity),
                "GetNodeColorIndexBase",
                null,
                null);
            if (helper == null)
            {
                return list;
            }

            int replacements = 0;
            for (int i = 0; i < list.Count; ++i)
            {
                if (!IsInt32Constant(
                        list[i],
                        Capacity.VanillaNodeColorIndexBase))
                {
                    continue;
                }

                list[i].opcode = OpCodes.Call;
                list[i].operand = helper;
                ++replacements;
            }

            Logging.Info(
                "AdaptiveRoads AsymPavements color Prefix node-base "
                + "replacements: "
                + replacements
                + ".");
            return list;
        }

        private static void EnsureCreateHook(
            Harmony harmony,
            Type managerType)
        {
            if (harmony == null || _createHookInstalled)
            {
                return;
            }

            try
            {
                MethodInfo create = managerType.GetMethod(
                    "Create",
                    BindingFlags.Static
                    | BindingFlags.Public
                    | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null);
                MethodInfo postfix = typeof(AdaptiveRoadsCompatibility)
                    .GetMethod(
                        "CreatePostfix",
                        BindingFlags.Static
                        | BindingFlags.Public
                        | BindingFlags.NonPublic);
                if (create == null || postfix == null)
                {
                    Logging.Warning(
                        "Could not install the AdaptiveRoads Create hook.");
                    return;
                }

                harmony.Patch(
                    create,
                    null,
                    new HarmonyMethod(postfix),
                    null,
                    null);
                _createHookInstalled = true;
                Logging.Info(
                    "Installed AdaptiveRoads Create postfix for immediate "
                    + "expanded-buffer initialization.");
            }
            catch (Exception exception)
            {
                Logging.Error(
                    "Failed to install the AdaptiveRoads Create hook: "
                    + exception);
            }
        }

        private static void CreatePostfix(object __result)
        {
            if (__result == null)
            {
                return;
            }
            RetryGate.Request();

            // The AR blob can have a different layout from the network save.
            if (_deserializeExpansion ?? Metadata.IsExpandedSave())
            {
                PrepareInstance(__result.GetType(), __result);
            }
        }

        private static void EnsureDeserializeHook(
            Harmony harmony,
            Type managerType)
        {
            if (harmony == null || (_deserializeHookInstalled && _deserializeEntryHookInstalled))
            {
                return;
            }

            try
            {
                MethodInfo deserialize = null;
                MethodInfo[] methods = managerType.GetMethods(
                    BindingFlags.Instance
                    | BindingFlags.Public
                    | BindingFlags.NonPublic);
                for (int i = 0; i < methods.Length; ++i)
                {
                    if (methods[i].Name != "DeserializeImp"
                        || methods[i].GetParameters().Length != 1)
                    {
                        continue;
                    }

                    if (deserialize != null)
                    {
                        deserialize = null;
                        break;
                    }

                    deserialize = methods[i];
                }

                MethodInfo postfix = typeof(AdaptiveRoadsCompatibility)
                    .GetMethod(
                        "DeserializeImpPostfix",
                        BindingFlags.Static
                        | BindingFlags.Public
                        | BindingFlags.NonPublic);
                if (deserialize == null || postfix == null)
                {
                    Logging.Warning(
                        "Could not install the AdaptiveRoads "
                        + "DeserializeImp hook.");
                    return;
                }

                if (!_deserializeHookInstalled)
                {
                    harmony.Patch(deserialize, null, new HarmonyMethod(postfix), null, null);
                    _deserializeHookInstalled = true;
                }

                MethodInfo entry = managerType.GetMethod("Deserialize",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new Type[] { deserialize.GetParameters()[0].ParameterType }, null);
                if (entry == null)
                {
                    Logging.Warning("Could not install the AdaptiveRoads Deserialize entry hook.");
                    return;
                }
                MethodInfo prefix = typeof(AdaptiveRoadsCompatibility).GetMethod(
                    "DeserializePrefix", BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo finalizer = typeof(AdaptiveRoadsCompatibility).GetMethod(
                    "DeserializeFinalizer", BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(entry, new HarmonyMethod(prefix), null, null,
                    new HarmonyMethod(finalizer));
                _deserializeEntryHookInstalled = true;
                Logging.Info(
                    "Installed AdaptiveRoads deserialization layout and expansion hooks.");
            }
            catch (Exception exception)
            {
                Logging.Error(
                    "Failed to install the AdaptiveRoads DeserializeImp "
                    + "hook: "
                    + exception);
            }
        }

        private static void DeserializePrefix(object __0, out bool? __state)
        {
            __state = _deserializeExpansion;
            _deserializeExpansion = null;
            if (__0 == null)
                return;

            bool expanded;
            if (TryDetectSerializedLayout(__0, out expanded))
            {
                _deserializeExpansion = expanded;
                Logging.Info("AdaptiveRoads serialized layout: " + (expanded ? "expanded." : "vanilla."));
            }
            else
            {
                Logging.Warning("Could not uniquely identify AdaptiveRoads serialized layout; using network save metadata.");
            }
        }

        private static void DeserializeFinalizer(bool? __state)
        {
            _deserializeExpansion = __state;
        }

        private static bool TryDetectSerializedLayout(object serializer, out bool expanded)
        {
            expanded = false;
            Type type = serializer.GetType();
            FieldInfo streamField = type.GetField("Stream");
            FieldInfo versionField = type.GetField("Version");
            if (streamField == null || versionField == null)
                return false;
            MemoryStream stream = streamField.GetValue(serializer) as MemoryStream;
            Version version = versionField.GetValue(serializer) as Version;
            if (stream == null || version == null || !stream.CanSeek)
                return false;

            long start = stream.Position;
            try
            {
                bool vanilla = MatchesSerializedLayout(stream, start, version,
                    Capacity.VanillaNodeCapacity, Capacity.VanillaSegmentCapacity);
                expanded = MatchesSerializedLayout(stream, start, version,
                    Capacity.ExpandedNodeCapacity, Capacity.ExpandedSegmentCapacity);
                return vanilla != expanded;
            }
            finally
            {
                stream.Position = start;
            }
        }

        private static bool MatchesSerializedLayout(MemoryStream stream, long start,
            Version version, int nodes, int segments)
        {
            int segmentEndBytes = version >= new Version(3, 10, 0) ? 8 : 4;
            long laneOffset = start + nodes * 4L + segments * (4L + 2L * segmentEndBytes);
            if (laneOffset > stream.Length - 4)
                return false;
            stream.Position = laneOffset;

            // Lane records are sparse, written in ascending ID order, with
            // an unsigned count followed by (ID, flags) pairs.
            const uint laneCapacity = 262144;
            uint lanes = ReadSerializedUInt32(stream);
            if (lanes >= laneCapacity || lanes > (stream.Length - stream.Position) / 8)
                return false;
            uint previous = 0;
            for (uint i = 0; i < lanes; ++i)
            {
                uint id = ReadSerializedUInt32(stream);
                if (id >= laneCapacity || (i != 0 && id <= previous))
                    return false;
                previous = id;
                stream.Position += 4;
            }

            // Since 3.8 each segment ends with two length-prefixed int arrays.
            if (version >= new Version(3, 8))
            {
                for (int i = 0; i < segments * 2; ++i)
                {
                    if (stream.Length - stream.Position < 4)
                        return false;
                    int count = unchecked((int)ReadSerializedUInt32(stream));
                    if (count < -1 || count > (stream.Length - stream.Position) / 4)
                        return false;
                    if (count > 0)
                        stream.Position += count * 4L;
                }
            }
            return stream.Position == stream.Length;
        }

        private static uint ReadSerializedUInt32(MemoryStream stream)
        {
            return ((uint)stream.ReadByte() << 24) | ((uint)stream.ReadByte() << 16)
                | ((uint)stream.ReadByte() << 8) | (uint)stream.ReadByte();
        }

        private static void EnsureLifeCycleLoadHook(
            Harmony harmony,
            Assembly assembly)
        {
            if (harmony == null || _lifeCycleLoadHookInstalled)
            {
                return;
            }

            try
            {
                Type lifeCycle = ThirdPartyCapacityCompatibility.FindType(
                    assembly,
                    "AdaptiveRoads.LifeCycle.LifeCycle",
                    ModName);
                if (lifeCycle == null)
                {
                    return;
                }

                MethodInfo load = lifeCycle.GetMethod(
                    "Load",
                    BindingFlags.Static
                    | BindingFlags.Public
                    | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null);
                MethodInfo postfix = typeof(AdaptiveRoadsCompatibility)
                    .GetMethod(
                        "LifeCycleLoadPostfix",
                        BindingFlags.Static
                        | BindingFlags.Public
                        | BindingFlags.NonPublic);
                if (load == null || postfix == null)
                {
                    Logging.Warning(
                        "Could not install the AdaptiveRoads LifeCycle.Load "
                        + "color compatibility hook.");
                    return;
                }

                harmony.Patch(
                    load,
                    null,
                    new HarmonyMethod(postfix),
                    null,
                    null);
                _lifeCycleLoadHookInstalled = true;
                Logging.Info(
                    "Installed AdaptiveRoads LifeCycle.Load hook for the "
                    + "post-pipeline network color pass.");
            }
            catch (Exception exception)
            {
                Logging.Warning(
                    "Failed to install the AdaptiveRoads LifeCycle.Load "
                    + "color compatibility hook: "
                    + exception.GetType().Name
                    + ".");
            }
        }

        private static void LifeCycleLoadPostfix()
        {
            RetryGate.Request();
            NetworkColorOffsetPatch.ApplyAfterAdaptiveRoadsLoad(
                HarmonyBootstrap.HarmonyInstance);
        }

        private static void DeserializeImpPostfix(object __instance)
        {
            RetryGate.Request();
            if (__instance == null)
            {
                return;
            }

            PrepareInstance(__instance.GetType(), __instance);
        }

        private static bool HasExpectedLength(
            FieldInfo field,
            object instance,
            int expectedLength)
        {
            if (field == null)
            {
                return false;
            }

            try
            {
                Array array = field.GetValue(instance) as Array;
                return array != null
                    && array.Length == expectedLength;
            }
            catch
            {
                return false;
            }
        }

        private static void PatchSimilarLaneIterators(
            Harmony harmony,
            Assembly assembly)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                types = exception.Types;
            }

            for (int i = 0; i < types.Length; ++i)
            {
                Type type = types[i];
                if (type == null
                    || type.FullName == null
                    || type.FullName.IndexOf(
                        "AdaptiveRoads.Util.LaneHelpers+<GetSimilarLanes>",
                        StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                PatchMethod(
                    harmony,
                    type,
                    "MoveNext",
                    Type.EmptyTypes,
                    "SegmentLimitTranspiler");
            }
        }

        private static void PatchMethod(
            Harmony harmony,
            Type type,
            string methodName,
            Type[] parameterTypes,
            string transpilerName)
        {
            if (type == null)
            {
                _runtimePatchPassFailed = true;
                return;
            }

            MethodInfo target = null;
            try
            {
                target = type.GetMethod(
                    methodName,
                    BindingFlags.Instance
                    | BindingFlags.Static
                    | BindingFlags.Public
                    | BindingFlags.NonPublic,
                    null,
                    parameterTypes,
                    null);
            }
            catch (Exception exception)
            {
                Logging.Error(
                    "Failed to resolve AdaptiveRoads method "
                    + type.FullName
                    + "."
                    + methodName
                    + ": "
                    + exception);
            }

            PatchResolvedMethod(
                harmony,
                type,
                methodName,
                target,
                transpilerName);
        }

        private static void PatchMethod(
            Harmony harmony,
            Type type,
            string methodName,
            int parameterCount,
            string transpilerName)
        {
            if (type == null)
            {
                _runtimePatchPassFailed = true;
                return;
            }

            MethodInfo target = null;
            try
            {
                MethodInfo[] methods = type.GetMethods(
                    BindingFlags.Instance
                    | BindingFlags.Static
                    | BindingFlags.Public
                    | BindingFlags.NonPublic);
                for (int i = 0; i < methods.Length; ++i)
                {
                    if (methods[i].Name != methodName
                        || methods[i].GetParameters().Length
                            != parameterCount)
                    {
                        continue;
                    }

                    if (target != null)
                    {
                        Logging.Warning(
                            "Multiple AdaptiveRoads methods match "
                            + type.FullName
                            + "."
                            + methodName
                            + " with "
                            + parameterCount
                            + " parameters; leaving it unchanged.");
                        target = null;
                        break;
                    }

                    target = methods[i];
                }
            }
            catch (Exception exception)
            {
                Logging.Error(
                    "Failed to resolve AdaptiveRoads method "
                    + type.FullName
                    + "."
                    + methodName
                    + ": "
                    + exception);
            }

            PatchResolvedMethod(
                harmony,
                type,
                methodName,
                target,
                transpilerName);
        }

        private static void PatchResolvedMethod(
            Harmony harmony,
            Type type,
            string methodName,
            MethodInfo target,
            string transpilerName)
        {
            if (type == null)
            {
                _runtimePatchPassFailed = true;
                return;
            }

            string key =
                type.Assembly.FullName
                + "|"
                + type.FullName
                + "|"
                + methodName;
            if (!PatchedMethods.Add(key))
            {
                return;
            }

            if (target == null)
            {
                _runtimePatchPassFailed = true;
                PatchedMethods.Remove(key);
                Logging.Warning(
                    "Could not find AdaptiveRoads method "
                    + type.FullName
                    + "."
                    + methodName
                    + " for capacity patching.");
                return;
            }

            try
            {
                MethodInfo transpiler = typeof(AdaptiveRoadsCompatibility)
                    .GetMethod(
                        transpilerName,
                        BindingFlags.Static
                        | BindingFlags.Public
                        | BindingFlags.NonPublic);
                if (transpiler == null)
                {
                    _runtimePatchPassFailed = true;
                    PatchedMethods.Remove(key);
                    Logging.Error(
                        "Could not find AdaptiveRoads transpiler "
                        + transpilerName
                        + ".");
                    return;
                }

                harmony.Patch(
                    target,
                    null,
                    null,
                    new HarmonyMethod(transpiler),
                    null);
                Logging.Info(
                    "Patched AdaptiveRoads method "
                    + type.FullName
                    + "."
                    + methodName
                    + " for expanded limits.");
            }
            catch (Exception exception)
            {
                PatchedMethods.Remove(key);
                _runtimePatchPassFailed = true;
                Logging.Error(
                    "Failed to patch AdaptiveRoads method "
                    + type.FullName
                    + "."
                    + methodName
                    + ": "
                    + exception);
            }
        }

        public static IEnumerable<CodeInstruction> AllNetworkLimitsTranspiler(
            IEnumerable<CodeInstruction> instructions)
        {
            return ReplaceLimits(instructions, true, true);
        }

        internal static int RefreshSegmentCount()
        {
            int count = Capacity.SegmentLoopLimit;
            if (count != Capacity.VanillaSegmentCapacity && count != Capacity.ExpandedSegmentCapacity)
                throw new InvalidOperationException("Unsupported Adaptive Roads segment refresh capacity: " + count);
            return count;
        }

        public static IEnumerable<CodeInstruction> RefreshSegmentsTranspiler(MethodBase original, IEnumerable<CodeInstruction> instructions)
        {
            if (original == null || original.DeclaringType == null || original.Name != "Refresh"
                || !original.IsStatic || original.GetParameters().Length != 0
                || ((MethodInfo)original).ReturnType != typeof(void)
                || (original.DeclaringType.FullName != "AdaptiveRoads.UI.Debug.PWSelector"
                    && original.DeclaringType.FullName != "AdaptiveRoads.UI.Debug.PWModifier"))
                throw new InvalidOperationException("Unexpected Adaptive Roads segment refresh target.");
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            List<CodeInstruction> code = new List<CodeInstruction>(); List<int> map = new List<int>(); List<Label> pending = new List<Label>();
            for (int i = 0; i < list.Count; ++i)
            {
                if (list[i].opcode == OpCodes.Nop) { pending.AddRange(list[i].labels); continue; }
                CodeInstruction copy = new CodeInstruction(list[i]); copy.labels.AddRange(pending); pending.Clear(); code.Add(copy); map.Add(i);
            }
            // This small UI action has one complete loop: a valid adaptive
            // segment queues UpdateSegment, and all skip branches join its
            // UInt16 increment. Match the entire graph, including zero seed,
            // validity/adaptive tests, update arguments and the bounded exit.
            if (code.Count != 39 || !RefreshLocalsAgree(original, code))
                throw new InvalidOperationException("Adaptive Roads refresh body/local layout changed.");
            int counter = RefreshLocal(code[4], false), valid = RefreshLocal(code[10], false), adaptive = RefreshLocal(code[20], false), condition = RefreshLocal(code[35], false);
            IList<LocalVariableInfo> locals = original.GetMethodBody().LocalVariables;
            Type netUtil = original.DeclaringType.Assembly.GetType("KianCommons.NetUtil", false);
            Type api = original.DeclaringType.Assembly.GetType("AdaptiveRoads.API", false);
            Type log = original.DeclaringType.Assembly.GetType("KianCommons.Log", false);
            Type singletonType = typeof(ColossalFramework.Plugins.PluginManager).Assembly.GetType("ColossalFramework.Singleton`1", true).MakeGenericType(typeof(NetManager));
            MethodInfo singleton = singletonType.GetProperty("instance").GetGetMethod();
            if (counter < 0 || valid < 0 || adaptive < 0 || condition < 0 || netUtil == null || api == null || log == null
                || locals[counter].LocalType != typeof(ushort) || locals[valid].LocalType != typeof(bool)
                || locals[adaptive].LocalType != typeof(bool) || locals[condition].LocalType != typeof(bool)
                || !RefreshConstant(code[0], 0) || code[1].opcode != OpCodes.Newarr || code[1].operand as Type != typeof(object)
                || !RefreshCall(code[2], log, "Called", typeof(void), new[] { typeof(object[]) })
                || !RefreshConstant(code[3], 0) || !RefreshJump(code, 5, 32, OpCodes.Br, OpCodes.Br_S)
                || !RefreshCall(code[7], netUtil, "IsSegmentValid", typeof(bool), new[] { typeof(ushort) })
                || !RefreshConstant(code[8], 0) || code[9].opcode != OpCodes.Ceq || RefreshLocal(code[11], true) != valid
                || !RefreshJump(code, 12, 14, OpCodes.Brfalse, OpCodes.Brfalse_S) || !RefreshJump(code, 13, 27, OpCodes.Br, OpCodes.Br_S)
                || !RefreshCall(code[15], netUtil, "ToSegment", typeof(NetSegment).MakeByRefType(), new[] { typeof(ushort) })
                || !RefreshCall(code[16], typeof(NetSegment), "get_Info", typeof(NetInfo), Type.EmptyTypes)
                || !RefreshCall(code[17], api, "IsAdaptive", typeof(bool), new[] { typeof(NetInfo) })
                || !RefreshConstant(code[18], 0) || code[19].opcode != OpCodes.Ceq || RefreshLocal(code[21], true) != adaptive
                || !RefreshJump(code, 22, 24, OpCodes.Brfalse, OpCodes.Brfalse_S) || !RefreshJump(code, 23, 27, OpCodes.Br, OpCodes.Br_S)
                || code[24].opcode != OpCodes.Call || !singleton.Equals(code[24].operand)
                || code[26].opcode != OpCodes.Callvirt || !typeof(NetManager).GetMethod("UpdateSegment", new[] { typeof(ushort) }).Equals(code[26].operand)
                || !RefreshConstant(code[28], 1) || code[29].opcode != OpCodes.Add || code[30].opcode != OpCodes.Conv_U2
                || RefreshLocal(code[31], false) != counter || !RefreshConstant(code[33], Capacity.VanillaSegmentCapacity)
                || code[34].opcode != OpCodes.Clt || RefreshLocal(code[36], true) != condition
                || !RefreshJump(code, 37, 6, OpCodes.Brtrue, OpCodes.Brtrue_S) || code[38].opcode != OpCodes.Ret)
                throw new InvalidOperationException("Adaptive Roads adaptive-segment refresh graph changed.");
            foreach (int read in new[] { 6, 14, 25, 27, 32 })
                if (RefreshLocal(code[read], true) != counter) throw new InvalidOperationException("Adaptive Roads refresh cursor changed.");
            MethodInfo helper = AccessTools.Method(typeof(AdaptiveRoadsCompatibility), "RefreshSegmentCount", null, null);
            list[map[33]].opcode = OpCodes.Call; list[map[33]].operand = helper;
            return list;
        }

        private static bool RefreshConstant(CodeInstruction instruction, int value)
        {
            if (value == 0 && instruction.opcode == OpCodes.Ldc_I4_0 || value == 1 && instruction.opcode == OpCodes.Ldc_I4_1) return true;
            return IsInt32Constant(instruction, value);
        }
        private static bool RefreshCall(CodeInstruction instruction, Type type, string name, Type result, Type[] parameters)
        {
            MethodInfo method = instruction.operand as MethodInfo;
            if (instruction.opcode != OpCodes.Call || method == null || method.DeclaringType != type || method.IsStatic != (type != typeof(NetSegment)) || method.Name != name || method.ReturnType != result) return false;
            ParameterInfo[] args = method.GetParameters(); if (args.Length != parameters.Length) return false;
            for (int i = 0; i < args.Length; ++i) if (args[i].ParameterType != parameters[i]) return false;
            return true;
        }
        private static bool RefreshJump(List<CodeInstruction> code, int from, int target, OpCode longForm, OpCode shortForm)
        {
            if (code[from].opcode != longForm && code[from].opcode != shortForm || !(code[from].operand is Label)) return false;
            return code[target].labels.Contains((Label)code[from].operand);
        }
        private static int RefreshLocal(CodeInstruction instruction, bool load)
        {
            OpCode op = instruction.opcode;
            if (op == (load ? OpCodes.Ldloc_0 : OpCodes.Stloc_0)) return 0;
            if (op == (load ? OpCodes.Ldloc_1 : OpCodes.Stloc_1)) return 1;
            if (op == (load ? OpCodes.Ldloc_2 : OpCodes.Stloc_2)) return 2;
            if (op == (load ? OpCodes.Ldloc_3 : OpCodes.Stloc_3)) return 3;
            if (op != (load ? OpCodes.Ldloc : OpCodes.Stloc) && op != (load ? OpCodes.Ldloc_S : OpCodes.Stloc_S)) return -1;
            LocalVariableInfo local = instruction.operand as LocalVariableInfo;
            if (local != null) return local.LocalIndex;
            return instruction.operand is int ? (int)instruction.operand : -1;
        }
        private static bool RefreshLocalsAgree(MethodBase original, List<CodeInstruction> code)
        {
            IList<LocalVariableInfo> locals = original.GetMethodBody().LocalVariables;
            foreach (CodeInstruction c in code)
            {
                if (!c.opcode.Name.StartsWith("ldloc") && !c.opcode.Name.StartsWith("stloc")) continue;
                int local = RefreshLocal(c, c.opcode.Name.StartsWith("ldloc"));
                LocalVariableInfo info = c.operand as LocalVariableInfo;
                if (local < 0 || local >= locals.Count || info != null && info.LocalType != locals[local].LocalType) return false;
            }
            return true;
        }

        public static IEnumerable<CodeInstruction> TrackNodeColorsTranspiler(
            MethodBase original, IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            bool lane = original.DeclaringType.FullName == "AdaptiveRoads.Manager.NetLaneExt";
            if (!lane && original.DeclaringType.FullName != "AdaptiveRoads.Data.NetworkExtensions.LaneTransition")
                throw new InvalidOperationException("Unexpected AdaptiveRoads track color target.");
            List<int> matches = new List<int>();
            int constants = 0;
            for (int i = 0; i < list.Count; ++i)
            {
                if (!IsInt32Constant(list[i], Capacity.VanillaNodeColorIndexBase)) continue;
                ++constants;
                if (i + 4 >= list.Count) continue;
                FieldInfo field = list[i + 2].operand as FieldInfo;
                MethodInfo call = list[i + 4].operand as MethodInfo;
                if (field == null || list[i + 2].opcode != OpCodes.Ldfld
                    || (lane ? field.DeclaringType != typeof(NetSegment)
                        || (field.Name != "m_startNode" && field.Name != "m_endNode") : field.Name != "NodeID")
                    || list[i + 3].opcode != OpCodes.Add || list[i + 4].opcode != OpCodes.Call
                    || call == null || call.DeclaringType != typeof(RenderManager)
                    || call.Name != "GetColorLocation" || call.GetParameters().Length != 1) continue;
                matches.Add(i);
            }
            if (matches.Count != (lane ? 2 : 1) || constants != matches.Count)
                throw new InvalidOperationException("AdaptiveRoads track node-color pattern changed: " + original.DeclaringType.FullName);
            MethodInfo helper = AccessTools.Method(typeof(Capacity), "GetNodeColorIndexBase", null, null);
            if (helper == null) throw new InvalidOperationException("Node color-base helper missing.");
            foreach (int index in matches) { list[index].opcode = OpCodes.Call; list[index].operand = helper; }
            Logging.Info("AdaptiveRoads track node colors patched: " + original.DeclaringType.FullName + " (" + matches.Count + ").");
            return list;
        }

        public static IEnumerable<CodeInstruction> NodeLimitTranspiler(
            IEnumerable<CodeInstruction> instructions)
        {
            return ReplaceLimits(instructions, true, false);
        }

        public static IEnumerable<CodeInstruction> SegmentLimitTranspiler(
            IEnumerable<CodeInstruction> instructions)
        {
            return ReplaceLimits(instructions, false, true);
        }

        public static IEnumerable<CodeInstruction> SerializationCapacityTranspiler(
            IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list =
                new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(
                typeof(Capacity),
                "GetAdaptiveRoadsSerializationCapacity",
                null,
                null);
            if (helper == null)
            {
                Logging.Error(
                    "Could not find "
                    + "Capacity.GetAdaptiveRoadsSerializationCapacity(); "
                    + "leaving AdaptiveRoads serialization capacity "
                    + "unchanged.");
                return list;
            }

            int replacements = 0;
            for (int i = 0; i < list.Count; ++i)
            {
                CodeInstruction instruction = list[i];
                if (!IsInt32Constant(instruction, 1916928))
                {
                    continue;
                }

                instruction.opcode = OpCodes.Call;
                instruction.operand = helper;
                ++replacements;
            }

            if (replacements == 0)
            {
                Logging.Warning(
                    "AdaptiveRoads SerializationCapacity constant was not "
                    + "found; save buffer capacity remains vanilla-sized.");
            }

            return list;
        }

        private static IEnumerable<CodeInstruction> ReplaceLimits(
            IEnumerable<CodeInstruction> instructions,
            bool replaceNodes,
            bool replaceSegments)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                if (replaceNodes
                    && IsInt32Constant(
                        instruction,
                        Capacity.VanillaNodeCapacity))
                {
                    instruction.opcode = OpCodes.Ldc_I4;
                    instruction.operand =
                        Capacity.ExpandedNodeCapacity;
                }
                else if (replaceSegments
                    && IsInt32Constant(
                        instruction,
                        Capacity.VanillaSegmentCapacity))
                {
                    instruction.opcode = OpCodes.Ldc_I4;
                    instruction.operand =
                        Capacity.ExpandedSegmentCapacity;
                }

                yield return instruction;
            }
        }

        private static bool IsInt32Constant(
            CodeInstruction instruction,
            int value)
        {
            return (instruction.opcode == OpCodes.Ldc_I4
                    || instruction.opcode == OpCodes.Ldc_I4_S)
                && instruction.operand is int
                && (int)instruction.operand == value;
        }

        private static Type GetElementType(
            FieldInfo field,
            string label)
        {
            if (field == null)
            {
                return null;
            }

            Type elementType = field.FieldType.GetElementType();
            if (elementType == null)
            {
                Logging.Warning(
                    "Compatibility member is not an array: "
                    + label
                    + ".");
            }

            return elementType;
        }

        private static IndexedElementFactory CreateInitFactory(
            Type elementType,
            string methodName,
            bool segmentEnd,
            bool lane)
        {
            if (elementType == null)
            {
                return null;
            }

            MethodInfo init = elementType.GetMethod(
                methodName,
                BindingFlags.Instance
                | BindingFlags.Public
                | BindingFlags.NonPublic);
            if (init == null)
            {
                Logging.Warning(
                    "Could not find "
                    + elementType.FullName
                    + "."
                    + methodName
                    + " for AdaptiveRoads initialization.");
                return null;
            }

            return delegate(int index)
            {
                object value = Activator.CreateInstance(elementType);
                if (segmentEnd)
                {
                    init.Invoke(
                        value,
                        new object[]
                        {
                            (ushort)(index / 2),
                            (index & 1) == 0
                        });
                }
                else if (lane)
                {
                    init.Invoke(
                        value,
                        new object[] { (uint)index });
                }
                else
                {
                    init.Invoke(
                        value,
                        new object[] { (ushort)index });
                }

                return value;
            };
        }
    }
}
