using HarmonyLib;

namespace MoreNetworkCapacity.Patches
{
    [HarmonyPatch(typeof(CoverageManager), "UpdateCoverage")]
    internal static class CoverageManagerUpdatePatch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Prefix(ref ushort[] ___m_nodes, ref float[] ___m_distances)
        {
            int capacity = Capacity.GetNodeBufferLength();
            int queueLength = ___m_nodes == null ? 0 : ___m_nodes.Length;
            int distanceLength = ___m_distances == null ? 0 : ___m_distances.Length;
            if (queueLength >= capacity && distanceLength >= capacity)
            {
                return;
            }

            // UpdateCoverage resets the queue and initializes the distances
            // before reading either scratch buffer.
            if (queueLength < capacity)
            {
                ___m_nodes = new ushort[capacity];
            }

            if (distanceLength < capacity)
            {
                ___m_distances = new float[capacity];
            }

            Logging.Warning(
                "Coverage scratch buffers repaired before UpdateCoverage: queue="
                + queueLength + ", distances=" + distanceLength
                + ", network nodes=" + capacity + ".");
        }
    }
}
