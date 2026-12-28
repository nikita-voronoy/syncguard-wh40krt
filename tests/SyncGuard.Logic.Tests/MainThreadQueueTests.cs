using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SyncGuard.Logic.Tests
{
    public static class MainThreadQueueTests
    {
        public static void TestWorkPostedDuringDrainWaitsForTheNextPoll()
        {
            var queue = new MainThreadQueue();
            var seen = new List<int>();
            queue.Post(() =>
            {
                seen.Add(1);
                Task worker = Task.Run(() => queue.Post(() => seen.Add(3)));
                Check.True(worker.Wait(TimeSpan.FromSeconds(5)), "worker can post while the main thread is busy");
            });
            queue.Post(() => seen.Add(2));

            queue.Drain(error => throw error);
            Check.Equal("1,2", string.Join(",", seen), "the poll processes its original batch in order");
            queue.Drain(error => throw error);
            Check.Equal("1,2,3", string.Join(",", seen), "work from the callback runs once on the next poll");
        }

        public static void TestResetDropsOldWorkAndOneFailureCannotBlockTheRest()
        {
            var queue = new MainThreadQueue();
            var seen = new List<string>();
            queue.Post(() => seen.Add("old session"));
            queue.Clear();
            queue.Post(() => throw new InvalidOperationException("failed"));
            queue.Post(() => seen.Add("delivered"));
            queue.Drain(error => seen.Add(error.Message));

            Check.Equal("failed,delivered", string.Join(",", seen), "only the new session's actions run");
        }
    }
}
