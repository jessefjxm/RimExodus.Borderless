using System.Collections.Generic;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// Borderless-side replacement for the rejected stable-global-origin API that was removed from
    /// upstream RimExodus (PR #28). Upstream now places maps dynamically (seam-midpoint alignment),
    /// so inter-map offsets must always come from <see cref="SeamlessViewProjection.TryProject"/>
    /// or the live neighbor table. This helper only keeps Borderless's debug-only deterministic
    /// world-generation options and map probes on a deterministic per-map coordinate; it is NOT a
    /// rendering/placement contract and must not be used for seam projection.
    /// </summary>
    internal static class BorderlessDebugOrigin
    {
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighborScratch =
            new List<SeamlessTileGraph.NeighborInfo>(8);

        /// <summary>Deterministic coordinate anchor for debug-only world generation probes.</summary>
        internal static bool TryGetDebugOrigin(Map map, out Vector2 origin)
        {
            origin = Vector2.zero;
            if (map == null || map.Disposed) return false;
            int id = map.Tile.Valid ? map.Tile.tileId : map.uniqueID;
            float span = Mathf.Max(map.Size.x, 1) * 16f;
            origin = new Vector2((id % 1024) * span, (id / 1024) * span);
            return true;
        }

        /// <summary>
        /// Offset such that neighborLocal + offset = myLocal. Uses the live display contract first
        /// and falls back to the neighbor link's logical offset when the map is not currently active.
        /// </summary>
        internal static IntVec3 NeighborOffset(Map neighbor, Map my)
        {
            if (neighbor == null || my == null || neighbor == my) return IntVec3.Zero;
            if (SeamlessViewProjection.TryProject(neighbor, IntVec3.Zero, my, out var projected))
                return projected;
            try
            {
                neighborScratch.Clear();
                SeamlessTileGraph.PopulateNeighbors(my, neighborScratch);
                for (int i = 0; i < neighborScratch.Count; i++)
                    if (neighborScratch[i].map == neighbor) return neighborScratch[i].offset;
            }
            catch
            {
            }
            return IntVec3.Zero;
        }
    }
}
