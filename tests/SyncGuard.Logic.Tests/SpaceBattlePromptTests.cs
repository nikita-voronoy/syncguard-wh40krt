namespace SyncGuard.Logic.Tests
{
    public static class SpaceBattlePromptTests
    {
        public static void TestDialogQueuesTheFirstAnswerOnlyOnce()
        {
            var area = new object();
            var prompt = new SpaceBattlePrompt(area);
            Check.True(prompt.IsOpen && !prompt.HasAnswer, "no choice while open");

            prompt.Close(area, SpaceBattleChoice.Fight);
            prompt.Close(area, SpaceBattleChoice.AutoWin);
            Check.True(!prompt.IsOpen && prompt.HasAnswer, "wait for a frame outside command execution");
            Check.Equal(SpaceBattleChoice.Fight, prompt.TakeAnswer(area), "the first click wins");
            Check.True(!prompt.HasAnswer && prompt.TakeAnswer(area) == null, "dispatch at most once");
        }

        public static void TestLoadingTheSameMapDoesNotReuseItsAnswer()
        {
            object before = new string('x', 3);
            object after = new string('x', 3);
            var prompt = new SpaceBattlePrompt(before);
            prompt.Close(before, SpaceBattleChoice.AutoWin);
            Check.True(!prompt.IsFor(after), "equal values can be distinct loaded areas");
            Check.True(prompt.TakeAnswer(after) == null, "do not send into the new battle");
            Check.True(prompt.TakeAnswer(before) == null, "discard the stale answer");
        }

        public static void TestDisposedDialogCannotAnswerItsReplacement()
        {
            var area = new object();
            var old = new SpaceBattlePrompt(area);
            var replacement = new SpaceBattlePrompt(area);
            old.Close(area, SpaceBattleChoice.Fight);
            Check.True(replacement.IsOpen && !replacement.HasAnswer, "a late callback belongs to the old dialog");

            replacement.Close(area, SpaceBattleChoice.AutoWin);
            Check.Equal(SpaceBattleChoice.AutoWin, replacement.TakeAnswer(area), "new window can send its own answer");
        }

        public static void TestClosingAfterAnAreaChangeDropsTheChoice()
        {
            var prompt = new SpaceBattlePrompt(new object());
            prompt.Close(new object(), SpaceBattleChoice.AutoWin);
            Check.True(!prompt.IsOpen && !prompt.HasAnswer, "changed area while open");

            var unloaded = new SpaceBattlePrompt(new object());
            unloaded.Close(null, SpaceBattleChoice.AutoWin);
            Check.True(!unloaded.HasAnswer, "the game has already unloaded");
        }
    }
}
