namespace SyncGuard.Logic.Tests
{
    public static class DigestReportTests
    {
        public static void TestMatchingObjectsLeaveTheCauseOpen()
        {
            var mine = new LocalDigest(7);
            mine.Add("door", "Door", 1);
            var report = DigestReport.Compare(mine, mine.Table, "Host");

            const string expected = "Compared with Host at tick 7: all 1 pieces match. "
                + "The difference is in state this digest does not break down.";
            Check.Equal(expected, string.Join("\n", report.Summary), "matching digest");
            Check.Equal("== " + expected + " ==", string.Join("\n", report.Full), "file heading");
        }

        public static void TestReportCountsRemoteObjectsButLabelsOnlyLocalOnes()
        {
            var mine = new LocalDigest(8);
            mine.Add("door", "Door", 0);
            mine.Add("lamp", "Lamp", 1);
            var theirs = new DigestTable(8);
            theirs.Set(Fnv.Hash64("door"), 1);
            theirs.Set(Fnv.Hash64("chest"), 1);
            var report = DigestReport.Compare(mine, theirs, "actor 3");

            const string heading = "Compared with actor 3 at tick 8: 1 pieces differ, 1 exist only here, 1 only there.";
            const string details = "\n  differs: Door\n  only here: Lamp";
            Check.Equal(heading + details, string.Join("\n", report.Summary), "summary");
            Check.Equal("== " + heading + " ==" + details, string.Join("\n", report.Full), "file");
        }

        public static void TestOnlyTheSummaryIsSortedAndLimited()
        {
            var mine = new LocalDigest(9);
            var theirs = new DigestTable(9);
            for (int i = 39; i >= 0; i--)
            {
                mine.Add("object" + i, $"Object {i:D2}", 1);
            }

            var atLimit = DigestReport.Compare(mine, theirs, "Host");
            Check.Equal(41, atLimit.Summary.Count, "exactly 40 details need no notice");
            mine.Add("extra", "Object 40", 1);
            mine.Add("other", "Object 41", 1);
            var report = DigestReport.Compare(mine, theirs, "Host");
            Check.Equal(42, report.Summary.Count, "heading, 40 details and notice");
            Check.Equal("  only here: Object 00", report.Summary[1], "first name");
            Check.Equal("  only here: Object 39", report.Summary[40], "last visible name");
            Check.Equal("  ... and 2 more (see the report file)", report.Summary[41], "omitted names");
            Check.Equal(43, report.Full.Count, "heading and all objects");
            int index = 1;
            foreach (var entry in mine.Table.Entries)
            {
                Check.Equal("  only here: " + mine.Label(entry.Key), report.Full[index++], "original key order");
            }
        }
    }
}
