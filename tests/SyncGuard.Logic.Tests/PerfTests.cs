using System;

namespace SyncGuard.Logic.Tests
{
    /// <summary>What the mod does to keep its own cost down and to know it: the allowance for call stacks and the cost probe.</summary>
    public static class PerfTests
    {
        /// <summary>The clock of the game's runtime: ten million ticks a second.</summary>
        private const long Second = 10_000_000;

        private const long Millisecond = Second / 1000;

        // ---------------------------------------------------------------- call stacks of ordinary events

        public static void TestOnlyTheFirstEventOfAKindIsWalkedInAFrame()
        {
            var budget = new StackBudget(Second);
            budget.BeginFrame(0);
            Check.True(budget.Ordinary("Buff_A"), "the first event with a key");
            Check.True(!budget.Ordinary("Buff_A"), "the second with the same key in the same frame");
            Check.True(budget.Ordinary("Buff_B"), "another key");
            Check.True(budget.Ordinary(null), "an event without a key");
            Check.True(budget.Ordinary(null), "and another one: nothing says they are alike");

            budget.BeginFrame(Second / 60);
            Check.True(budget.Ordinary("Buff_A"), "the same key in the next frame");
        }

        public static void TestOrdinaryStacksStopWhenTheAllowanceIsSpentAndComeBackWithTime()
        {
            var budget = new StackBudget(Second);
            budget.BeginFrame(0);
            Check.Equal(6 * Millisecond, budget.OrdinaryLeft, "the allowance starts full: six milliseconds");

            // A burst: walks of 25 microseconds until nothing is left.
            int walked = 0;
            while (budget.Ordinary("key" + walked))
            {
                budget.ChargeOrdinary(250);
                walked++;
            }

            Check.Equal(240, walked, "six milliseconds pay for 240 walks of 25 microseconds");
            Check.True(!budget.Ordinary("one more"), "nothing is walked on an empty allowance");

            // A key refused for want of allowance was not walked, so it is not remembered as walked.
            budget.BeginFrame(Second / 10);
            Check.Equal(Second / 10 / StackBudget.OrdinaryShare, budget.OrdinaryLeft, "a tenth of a second gives back half a percent of itself");
            Check.True(budget.Ordinary("one more"), "walked once there is allowance again");
        }

        public static void TestTheAllowanceNeverGrowsPastItsLimit()
        {
            var budget = new StackBudget(Second);
            budget.BeginFrame(0);
            budget.BeginFrame(3600 * Second);
            Check.Equal(6 * Millisecond, budget.OrdinaryLeft, "ordinary events after an hour of quiet");
            Check.Equal(8 * Millisecond, budget.UrgentLeft, "events that must be explained after an hour of quiet");
        }

        public static void TestOverTimeOrdinaryStacksTakeHalfAPercent()
        {
            // An hour of play at 60 frames a second in which every frame wants more stacks than it can have.
            var budget = new StackBudget(Second);
            long spent = 0;
            long frame = Second / 60;
            for (int i = 0; i < 60 * 3600; i++)
            {
                budget.BeginFrame(i * frame);
                for (int n = 0; n < 50 && budget.Ordinary(null); n++)
                {
                    budget.ChargeOrdinary(250);
                    spent += 250;
                }
            }

            double share = spent / (double)(3600 * Second);
            Check.True(share > 0.0045 && share < 0.0055, "the share of time spent on stacks is about half a percent, was " + share);
        }

        // ---------------------------------------------------------------- events that must be explained

        public static void TestTheFirstEventFromAPlaceInAFrameGetsTheWholeStack()
        {
            var budget = new StackBudget(Second);
            budget.BeginFrame(0);
            Check.True(budget.Urgent, "there is allowance");
            Check.True(budget.Whole(7), "the first event from a place");
            Check.True(!budget.Whole(7), "the second from the same place: its nearest callers say enough");
            Check.True(budget.Whole(8), "the first from another place");
            Check.True(!budget.Whole(0), "no place could be told: there is nothing to tell it apart by");

            budget.BeginFrame(Second / 60);
            Check.True(budget.Whole(7), "the same place in the next frame");
        }

        public static void TestTheGamesAiDrawingManyIdsFromOnePlaceCostsOneWholeStack()
        {
            // Seen live: 23 ids in one tick, all drawn by the AI's behaviour tree.
            var budget = new StackBudget(Second);
            budget.BeginFrame(0);
            int whole = 0;
            for (int i = 0; i < 23; i++)
            {
                Check.True(budget.Urgent, "every one of them gets its nearest callers");
                whole += budget.Whole(1234) ? 1 : 0;
                budget.ChargeUrgent(100);
            }

            Check.Equal(1, whole, "whole stacks for 23 ids from one place");
        }

        public static void TestWholeStacksInOneFrameAreLimited()
        {
            var budget = new StackBudget(Second);
            budget.BeginFrame(0);
            int whole = 0;
            for (int place = 1; place <= 100; place++)
            {
                whole += budget.Whole(place) ? 1 : 0;
            }

            Check.Equal(StackBudget.MaxWholePerFrame, whole, "whole stacks for a hundred places in one frame");
            budget.BeginFrame(Second / 60);
            Check.True(budget.Whole(100), "a place that went without is served in the next frame");
        }

        public static void TestEventsThatMustBeExplainedHaveAnAllowanceOfTheirOwn()
        {
            var budget = new StackBudget(Second);
            budget.BeginFrame(0);

            // Ordinary events use up theirs; the others are not affected.
            while (budget.Ordinary(null))
            {
                budget.ChargeOrdinary(250);
            }

            Check.True(budget.Urgent, "ordinary events cannot starve the ones that must be explained");

            // And the other way round. A flood: an id every 10 microseconds' worth of walking.
            int served = 0;
            while (budget.Urgent)
            {
                budget.ChargeUrgent(100);
                served++;
            }

            Check.Equal(800, served, "eight milliseconds pay for the nearest callers of 800 ids");
            budget.BeginFrame(Second);
            Check.Equal(8 * Millisecond, budget.UrgentLeft, "one percent of a second fills it up again, to its limit");
            Check.True(budget.Urgent, "and they are served again");
        }

        // ---------------------------------------------------------------- the cost probe

        public static void TestTheProbeCountsEveryCallAndTimesEvery61st()
        {
            var probe = new CostProbe("test");
            Check.Equal(0L, probe.Calls, "calls before the first");
            int timed = 0;
            for (int i = 1; i <= 200; i++)
            {
                long started = probe.Begin();
                bool isTimed = started != 0;
                Check.Equal(i % CostProbe.Every == 0, isTimed, "whether call " + i + " is timed");
                timed += isTimed ? 1 : 0;
                probe.End(started);
                Check.Equal((long)i, probe.Calls, "calls after call " + i);
            }

            Check.Equal(3, timed, "timed calls among 200");
        }

        public static void TestTheProbeWorksOutTheTotalFromTheTimedCalls()
        {
            // 610 calls of 1000 ticks each; ten of them are timed.
            var probe = new CostProbe("test");
            for (int i = 0; i < 610; i++)
            {
                long started = probe.Begin();
                if (started != 0)
                {
                    probe.End(started, started + 1000);
                }
            }

            Check.Equal(610L, probe.Calls, "calls");

            // Each timed call is taken to include one reading of the clock, which is taken off.
            double expected = (1000 - CostProbe.ClockTicks) * 610;
            Check.True(Math.Abs(probe.Ticks - expected) < 1, "the time of all calls: expected " + expected + " but was " + probe.Ticks);
        }

        public static void TestTheProbeLeavesOutWhatIsTimedOnItsOwn()
        {
            var probe = new CostProbe("test");
            long before = CostProbe.Excluded;
            try
            {
                for (int i = 0; i < 61; i++)
                {
                    long started = probe.Begin();
                    if (started != 0)
                    {
                        // A call stack was taken inside this call and timed by itself: 900 of the 1000 ticks.
                        CostProbe.Excluded += 900;
                        probe.End(started, started + 1000);
                    }
                }

                double expected = Math.Max(0, 100 - CostProbe.ClockTicks) * 61;
                Check.True(Math.Abs(probe.Ticks - expected) < 1, "the time of all calls without the stack: expected " + expected + " but was " + probe.Ticks);
            }
            finally
            {
                CostProbe.Excluded = before;
            }
        }

        public static void TestTheProbeNeverReportsLessThanNothing()
        {
            // Calls shorter than one step of the clock: every reading says zero.
            var probe = new CostProbe("test");
            for (int i = 0; i < 6100; i++)
            {
                long started = probe.Begin();
                if (started != 0)
                {
                    probe.End(started, started);
                }
            }

            Check.Equal(6100L, probe.Calls, "calls");
            Check.Equal(0.0, probe.Ticks, "the time of calls that took no time");
        }

        public static void TestReadingTheClockIsMeasured()
        {
            Check.True(CostProbe.ClockTicks >= 0, "two readings of the clock never go backwards on average");

            // Whatever the machine: reading a clock does not take a hundred microseconds.
            Check.True(CostProbe.ClockTicks * 1e6 / System.Diagnostics.Stopwatch.Frequency < 100, "a reading of the clock takes " + CostProbe.ClockTicks + " ticks");
        }
    }
}
