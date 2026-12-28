using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>The short comparison shown to the player and the complete list saved to disk.</summary>
    internal static class DigestReport
    {
        private const int MaxPrintedObjects = 40;

        public static (List<string> Summary, List<string> Full) Compare(LocalDigest mine, DigestTable theirs, string peer)
        {
            DigestDiff diff = DigestTable.Compare(mine.Table, theirs);
            string outcome = diff.IsEmpty
                ? $"all {mine.Table.Count} pieces match. The difference is in state this digest does not break down."
                : $"{diff.Different.Count} pieces differ, {diff.OnlyMine.Count} exist only here, {diff.OnlyTheirs.Count} only there.";
            string heading = $"Compared with {peer} at tick {theirs.Tick}: {outcome}";

            // Only local keys have labels. Preserve digest order in the file before sorting names for display.
            List<string> details = Describe(mine, diff);
            var full = new List<string> { "== " + heading + " ==" };
            full.AddRange(details);

            var summary = new List<string> { heading };
            details.Sort(StringComparer.Ordinal);
            int shown = Math.Min(details.Count, MaxPrintedObjects);
            for (int i = 0; i < shown; i++)
            {
                summary.Add(details[i]);
            }

            if (details.Count > shown)
            {
                summary.Add($"  ... and {details.Count - shown} more (see the report file)");
            }

            return (summary, full);
        }

        private static List<string> Describe(LocalDigest mine, DigestDiff diff)
        {
            var details = new List<string>(diff.Different.Count + diff.OnlyMine.Count);
            foreach (ulong key in diff.Different)
            {
                details.Add("  differs: " + mine.Label(key));
            }

            foreach (ulong key in diff.OnlyMine)
            {
                details.Add("  only here: " + mine.Label(key));
            }

            return details;
        }
    }
}
