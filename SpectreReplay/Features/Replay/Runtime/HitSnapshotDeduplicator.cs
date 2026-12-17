using System;
using System.Collections.Generic;

namespace SpectreReplay.Features.Replay;

/// <summary>Applies the existing same-floor, unchanged-judgement-count Hit snapshot deduplication rule.</summary>
internal static class HitSnapshotDeduplicator
{
    internal static bool ShouldDiscardPrevious(List<HitSnapshot> snapshots,
        int[] previousMarginCounts, int[] currentMarginCounts, bool sameFloor)
    {
        if (snapshots == null || snapshots.Count == 0
            || previousMarginCounts == null || currentMarginCounts == null || !sameFloor)
            return false;

        int count = Math.Min(previousMarginCounts.Length, currentMarginCounts.Length);
        for (int i = 0; i < count; i++)
        {
            if (previousMarginCounts[i] != currentMarginCounts[i]) return false;
        }

        return true;
    }
}
