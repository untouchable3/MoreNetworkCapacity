using System.Diagnostics;
using System.Threading;
using HarmonyLib;

namespace MoreNetworkCapacity.Patches
{
    [HarmonyPatch(typeof(SimulationManager), "SimulationStep")]
    internal static class StartupTimingPatch
    {
        private sealed class LoadTiming
        {
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal long CallbacksStartedMs;
            internal long FinalizationStartedMs;
            internal long FinalizationCompletedMs;
            internal volatile bool Ready;
            internal bool StepEntered;
            internal bool StepReturned;
        }

        private struct StepTiming
        {
            internal LoadTiming Load;
            internal uint FrameBefore;
            internal long EnteredMs;
        }

        private static LoadTiming _load;

        private static LoadTiming CurrentLoad
        {
            get { return Interlocked.CompareExchange(ref _load, null, null); }
        }

        internal static void BeginLoad()
        {
            Interlocked.Exchange(ref _load, new LoadTiming());
        }

        internal static void Cancel()
        {
            Interlocked.Exchange(ref _load, null);
        }

        internal static void MarkLevelCallbacks()
        {
            LoadTiming load = CurrentLoad;
            if (load != null)
                load.CallbacksStartedMs = load.Clock.ElapsedMilliseconds;
        }

        internal static void MarkFinalizationStart()
        {
            LoadTiming load = CurrentLoad;
            if (load != null)
                load.FinalizationStartedMs = load.Clock.ElapsedMilliseconds;
        }

        internal static void MarkFinalizationComplete()
        {
            LoadTiming load = CurrentLoad;
            if (load == null) return;

            long completed = load.Clock.ElapsedMilliseconds;
            load.FinalizationCompletedMs = completed;
            Logging.Info("Startup timing: level callbacks at " + load.CallbacksStartedMs
                + " ms from load request; callbacks took "
                + (load.FinalizationStartedMs - load.CallbacksStartedMs)
                + " ms; MNC finalization took "
                + (completed - load.FinalizationStartedMs) + " ms.");
            load.Ready = true;
        }

        private static void Prefix(SimulationManager __instance, out StepTiming __state)
        {
            __state = default(StepTiming);
            LoadTiming load = CurrentLoad;
            if (load == null || !load.Ready)
                return;

            __state.Load = load;
            __state.FrameBefore = __instance.m_currentFrameIndex;
            __state.EnteredMs = load.Clock.ElapsedMilliseconds;
            if (!load.StepEntered)
            {
                load.StepEntered = true;
                Logging.Info("Startup timing: first simulation step entered "
                    + (__state.EnteredMs - load.FinalizationCompletedMs)
                    + " ms after MNC finalization.");
            }
        }

        private static void Postfix(SimulationManager __instance, StepTiming __state)
        {
            LoadTiming load = __state.Load;
            if (load == null || load != CurrentLoad) return;

            bool advanced = __instance.m_currentFrameIndex != __state.FrameBefore;
            if (load.StepReturned && !advanced) return;

            long elapsed = load.Clock.ElapsedMilliseconds;
            if (!load.StepReturned)
            {
                load.StepReturned = true;
                Logging.Info("Startup timing: first simulation step returned in "
                    + (elapsed - __state.EnteredMs) + " ms; frame advanced=" + advanced + ".");
            }

            if (advanced && Interlocked.CompareExchange(ref _load, null, load) == load)
                Logging.Info("Startup timing: first advancing simulation step returned "
                    + (elapsed - load.FinalizationCompletedMs) + " ms after MNC finalization; "
                    + elapsed + " ms after load request.");
        }
    }
}
