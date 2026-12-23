using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MoreNetworkCapacity.Compatibility;

namespace MoreNetworkCapacity
{
    internal static class Logging
    {
        internal static void Info(string text) { }
        internal static void Warning(string text) { }
        internal static void Error(string text) { }
    }
    internal static class Metadata
    {
        internal static bool Expanded;
        internal static bool IsExpandedSave() { return Expanded; }
    }
    internal static class HarmonyBootstrap { internal static HarmonyLib.Harmony HarmonyInstance { get { return null; } } }
    internal static class Capacity
    {
        internal const int ExpandedNodeCapacity = 65024, ExpandedSegmentCapacity = 65024;
        internal const int VanillaNodeCapacity = 32768, VanillaSegmentCapacity = 36864;
        internal const int VanillaNodeColorIndexBase = 86016;
        internal static int NodeLoopLimit = 32768, SegmentLoopLimit = 36864;
        internal static int GetNodeColorIndexBase() { return 49152 + SegmentLoopLimit; }
        internal static int NodeBufferLength = 32768, SegmentBufferLength = 36864;
        internal static int GetNodeBufferLength() { return NodeBufferLength; }
        internal static int GetSegmentBufferLength() { return SegmentBufferLength; }
        internal static int GetAdaptiveRoadsSerializationCapacity() { return 4194304; }
    }
    internal static class NetManagerCustomizer
    {
        internal static bool LoopLimitActivationPending;
        internal static int Activations;
        internal static void ActivateDeferredLoopLimits() { ++Activations; LoopLimitActivationPending = false; }
    }
}
namespace MoreNetworkCapacity.Patches
{
    internal static class NetworkColorOffsetPatch
    {
        internal static bool LatePassPending = true;
        internal static int LatePasses, LifecyclePasses;
        internal static void ReapplyFinalPass(HarmonyLib.Harmony harmony) { ++LatePasses; LatePassPending = false; }
        internal static void ApplyAfterAdaptiveRoadsLoad(HarmonyLib.Harmony harmony) { ++LifecyclePasses; }
    }
}
namespace MoreNetworkCapacity.Compatibility
{
    internal delegate object IndexedElementFactory(int index);
    internal static class ThirdPartyCapacityCompatibility
    {
        internal static Assembly Assembly;
        internal static int AssemblyReads;
        internal static Assembly FindLoadedAssembly(string name) { ++AssemblyReads; return Assembly; }
        internal static Type FindType(Assembly assembly, string name, string label) { return typeof(FakeManager); }
        internal static FieldInfo FindField(Type type, string name) { return type.GetField(name); }
        internal static void RetryAdaptiveRoads(HarmonyLib.Harmony harmony) { AdaptiveRoadsCompatibility.Retry(harmony); }
    }
    internal static class ArrayCompatibility
    {
        internal static FakeManager Instance;
        internal static int InstanceReads, Expansions;
        internal static object GetStaticInstance(Type type, string property, string field, string label)
        { ++InstanceReads; return Instance; }
        internal static void ExpandDirect(FieldInfo field, object target, int oldSize, int size,
            IndexedElementFactory factory, bool create, string label) { ++Expansions; }
    }
    public struct FakeElement { public void Init(ushort id) { } }
    public sealed class FakeManager
    {
        public FakeElement[] NodeBuffer = new FakeElement[65024];
        public FakeElement[] SegmentBuffer = new FakeElement[65024];
        public FakeElement[] SegmentEndBuffer = new FakeElement[130048];
        public ulong[] m_updatedNodes = new ulong[1016];
        public ulong[] m_updatedSegments = new ulong[1016];
        internal static int ExpansionsAtRead;
        internal static bool ThrowOnRead;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static FakeManager Create() { return new FakeManager(); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Deserialize(SimulationRetryTests.Serializer serializer)
        {
            FakeManager manager = Create();
            if (serializer != null) manager.DeserializeImp(serializer);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void DeserializeImp(SimulationRetryTests.Serializer serializer)
        {
            ExpansionsAtRead = ArrayCompatibility.Expansions;
            if (ThrowOnRead) throw new InvalidOperationException("test read failure");
        }
    }
}
public static class SimulationRetryTests
{
    private static readonly BindingFlags Statics = BindingFlags.NonPublic | BindingFlags.Static;
    private static void Check(bool ok, string text) { if (!ok) throw new Exception(text); }
    private static void Set(string field, object value)
    { typeof(AdaptiveRoadsCompatibility).GetField(field, Statics).SetValue(null, value); }
    private static void Call(string method, params object[] args)
    { typeof(AdaptiveRoadsCompatibility).GetMethod(method, Statics).Invoke(null, args); }
    private static void Ready()
    {
        foreach (string field in new[] { "_runtimePatchesReady", "_createHookInstalled",
            "_deserializeHookInstalled", "_deserializeEntryHookInstalled", "_lifeCycleLoadHookInstalled", "_asymPavementColorPrefixPatched" }) Set(field, true);
    }

    public sealed class Serializer
    {
        public readonly MemoryStream Stream;
        public readonly Version Version;
        public Serializer(MemoryStream stream, Version version)
        {
            Stream = stream;
            Version = version;
        }
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static Serializer BuildBlob(bool expanded, Version version, int lanes, bool customValues)
    {
        int nodes = expanded ? 65024 : 32768;
        int segments = expanded ? 65024 : 36864;
        int endBytes = version >= new Version(3, 10, 0) ? 8 : 4;
        MemoryStream stream = new MemoryStream();
        stream.SetLength(16 + nodes * 4 + segments * (4 + 2 * endBytes));
        stream.Position = stream.Length;
        WriteUInt32(stream, (uint)lanes);
        for (int i = 0; i < lanes; ++i)
        {
            WriteUInt32(stream, (uint)i);
            WriteUInt32(stream, 1);
        }
        if (version >= new Version(3, 8))
        {
            for (int i = 0; i < segments * 2; ++i)
            {
                if (customValues && i == 0)
                {
                    WriteUInt32(stream, 2);
                    WriteUInt32(stream, 7);
                    WriteUInt32(stream, 13);
                }
                else WriteUInt32(stream, uint.MaxValue);
            }
        }
        stream.Position = 16;
        return new Serializer(stream, version);
    }

    private static void CheckLayout(Serializer serializer, bool expected, bool expanded)
    {
        object[] args = { serializer, false };
        bool result = (bool)typeof(AdaptiveRoadsCompatibility).GetMethod(
            "TryDetectSerializedLayout", Statics).Invoke(null, args);
        Check(result == expected && (!expected || (bool)args[1] == expanded), "serialized layout detection failed");
        Check(serializer.Stream.Position == 16, "layout probe consumed serializer data");
    }

    private static void TestSerializedLayouts()
    {
        Version current = new Version(4, 0, 6, 18);
        Serializer vanilla = BuildBlob(false, current, 0, false);
        Check(vanilla.Stream.Length == 1163284, "reporter size fixture mismatch");
        CheckLayout(vanilla, true, false);
        Serializer longVanilla = BuildBlob(false, current, 120000, true);
        Check(longVanilla.Stream.Length > 2080788, "vanilla threshold counterexample too short");
        CheckLayout(longVanilla, true, false);
        Serializer expanded = BuildBlob(true, current, 0, false);
        Check(expanded.Stream.Length == 2080788, "expanded minimum fixture mismatch");
        CheckLayout(expanded, true, true);
        CheckLayout(BuildBlob(true, current, 100000, true), true, true);
        foreach (Version version in new[] { new Version(3, 7), new Version(3, 9) })
        {
            CheckLayout(BuildBlob(false, version, 0, true), true, false);
            CheckLayout(BuildBlob(true, version, 100, true), true, true);
        }
        Serializer truncated = BuildBlob(false, current, 0, false);
        truncated.Stream.SetLength(truncated.Stream.Length - 1);
        CheckLayout(truncated, false, false);

        MoreNetworkCapacity.Metadata.Expanded = true;
        object[] state = { vanilla, null };
        Call("DeserializePrefix", state);
        int count = ArrayCompatibility.Expansions;
        FakeManager manager = new FakeManager();
        Call("CreatePostfix", manager);
        Check(ArrayCompatibility.Expansions == count, "expanded metadata incorrectly expanded vanilla blob before read");
        Call("DeserializeImpPostfix", manager);
        Check(ArrayCompatibility.Expansions == count + 5, "vanilla blob did not expand after read");
        Call("DeserializeFinalizer", state[1]);

        state = new object[] { expanded, null };
        Call("DeserializePrefix", state);
        manager = new FakeManager();
        Call("CreatePostfix", manager);
        Check(ArrayCompatibility.Expansions == count + 10, "expanded blob did not expand before read");
        Call("DeserializeImpPostfix", manager);
        Check(ArrayCompatibility.Expansions == count + 10, "expanded blob was re-expanded");
        Call("DeserializeFinalizer", state[1]);
        Call("CreatePostfix", new FakeManager());
        Check(ArrayCompatibility.Expansions == count + 15, "deserialize state leaked into normal creation");
        MoreNetworkCapacity.Metadata.Expanded = false;
        Console.WriteLine("PASS: modern and older AR layouts, long vanilla blob, truncation, non-consuming probe and expansion order.");
    }

    private static void TestMissingDebugTools()
    {
        Set("_runtimePatchPassFailed", false);
        Call("PatchOptionalDebugTools", null, Assembly.GetExecutingAssembly());
        Check(!(bool)typeof(AdaptiveRoadsCompatibility).GetField(
            "_runtimePatchPassFailed", Statics).GetValue(null), "missing DEBUG-only tools failed runtime pass");
        Console.WriteLine("PASS: absence of both DEBUG-only AR types does not fail runtime patch pass.");
    }

    private static void TestHarmonyLifecycle()
    {
        AdaptiveRoadsCompatibility.Reset();
        HarmonyLib.Harmony harmony = new HarmonyLib.Harmony("MNC.AR.Layout.Regression");
        Call("EnsureCreateHook", harmony, typeof(FakeManager));
        Call("EnsureDeserializeHook", harmony, typeof(FakeManager));
        Check((bool)typeof(AdaptiveRoadsCompatibility).GetField("_deserializeEntryHookInstalled", Statics).GetValue(null),
            "deserialize entry patch failed");
        MoreNetworkCapacity.Metadata.Expanded = true;
        Version version = new Version(4, 0, 6, 18);
        int before = ArrayCompatibility.Expansions;
        FakeManager.Deserialize(BuildBlob(false, version, 0, false));
        Check(FakeManager.ExpansionsAtRead == before && ArrayCompatibility.Expansions == before + 5,
            "actual Harmony vanilla read order failed");
        before = ArrayCompatibility.Expansions;
        FakeManager.Deserialize(BuildBlob(true, version, 0, false));
        Check(FakeManager.ExpansionsAtRead == before + 5 && ArrayCompatibility.Expansions == before + 5,
            "actual Harmony expanded read order failed");
        before = ArrayCompatibility.Expansions;
        FakeManager.ThrowOnRead = true;
        try { FakeManager.Deserialize(BuildBlob(false, version, 0, false)); }
        catch (InvalidOperationException) { }
        FakeManager.ThrowOnRead = false;
        FakeManager.Create();
        Check(ArrayCompatibility.Expansions == before + 5, "Harmony finalizer did not restore creation mode");
        MoreNetworkCapacity.Metadata.Expanded = false;
        Console.WriteLine("PASS: actual Harmony Create, Deserialize and DeserializeImp hooks, including exception-state restoration.");
    }

    public static int Main(string[] args)
    {
        try
        {
            Action step = (Action)Delegate.CreateDelegate(typeof(Action),
                typeof(MoreNetworkCapacity.Patches.DeferredLoopLimitActivationPatch).GetMethod("Postfix", Statics));
            AdaptiveRoadsCompatibility.Reset();
            ThirdPartyCapacityCompatibility.Assembly = null;
            MoreNetworkCapacity.NetManagerCustomizer.LoopLimitActivationPending = true;
            for (int i = 0; i < 100000; ++i) step();
            Check(ThirdPartyCapacityCompatibility.AssemblyReads == 1, "absent mod kept scanning assemblies");
            Check(MoreNetworkCapacity.NetManagerCustomizer.Activations == 1, "deferred activation changed");
            Check(MoreNetworkCapacity.Patches.NetworkColorOffsetPatch.LatePasses == 1, "late color pass lost or repeated");

            // Trigger the real assembly-load subscription, without patching a game.
            Ready();
            ArrayCompatibility.Instance = new FakeManager();
            Set("_preparedInstance", ArrayCompatibility.Instance);
            AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("AdaptiveRoads"), AssemblyBuilderAccess.Run);
            ThirdPartyCapacityCompatibility.Assembly = Assembly.GetExecutingAssembly();
            Check(AdaptiveRoadsCompatibility.RetryPending, "late assembly failed to resume compatibility");
            step();
            Check(!AdaptiveRoadsCompatibility.RetryPending, "ready compatibility did not stop polling");
            int reads = ArrayCompatibility.InstanceReads;
            for (int i = 0; i < 100000; ++i) step();
            Check(ArrayCompatibility.InstanceReads == reads, "ready state kept reading instance");

            // A new instance remains vanilla until its DeserializeImp hook.
            ArrayCompatibility.Instance = new FakeManager();
            Call("CreatePostfix", ArrayCompatibility.Instance);
            Check(ArrayCompatibility.Expansions == 0 && AdaptiveRoadsCompatibility.RetryPending,
                "ordinary-save Create expanded too early or failed to request work");
            Call("DeserializeImpPostfix", ArrayCompatibility.Instance);
            Check(ArrayCompatibility.Expansions == 5, "new instance was not prepared after reading");
            step();
            Check(!AdaptiveRoadsCompatibility.RetryPending, "replacement instance did not settle");
            Call("LifeCycleLoadPostfix");
            Check(AdaptiveRoadsCompatibility.RetryPending
                && MoreNetworkCapacity.Patches.NetworkColorOffsetPatch.LifecyclePasses == 1,
                "lifecycle color pass or wakeup lost");
            step();

            // Incomplete initialization must still receive bounded retries.
            ArrayCompatibility.Instance = null;
            AdaptiveRoadsCompatibility.Apply(null);
            int pendingReads = ArrayCompatibility.InstanceReads;
            for (int i = 0; i < 1000; ++i) step();
            Check(AdaptiveRoadsCompatibility.RetryPending && ArrayCompatibility.InstanceReads > pendingReads
                && ArrayCompatibility.InstanceReads - pendingReads <= 9, "pending initialization retry cadence invalid");
            ArrayCompatibility.Instance = new FakeManager();
            Set("_preparedInstance", ArrayCompatibility.Instance);
            Set("_asymPavementColorPrefixPatched", false);
            AdaptiveRoadsCompatibility.Apply(null);
            Check(AdaptiveRoadsCompatibility.RetryPending, "missing required hook treated as ready");

            CompatibilityRetryGate gate = new CompatibilityRetryGate(120);
            int generation;
            Check(gate.TryBegin(out generation), "initial retry missing");
            gate.Request(); gate.Complete(generation);
            Check(gate.Pending, "completion swallowed a newer request");
            Check(gate.TryBegin(out generation), "new request did not wake retry");
            gate.Complete(generation);
            Check(!gate.Pending, "completion failed");
            gate.Reset(); Check(gate.Pending, "reset failed to rearm");
            AdaptiveRoadsCompatibility.Reset();
            TestSerializedLayouts();
            TestMissingDebugTools();
            if (args.Length != 0 && args[0] == "--harmony") TestHarmonyLifecycle();
            Console.WriteLine("PASS: 100,000 absent-mod steps use one assembly scan; 100,000 ready steps use zero instance reads.");
            Console.WriteLine("PASS: late assembly, instance replacement, vanilla read order, lifecycle color pass, pending retry, incomplete hooks, newer-request preservation and reset.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
