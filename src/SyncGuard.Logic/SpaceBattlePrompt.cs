namespace SyncGuard.Logic
{
    internal enum SpaceBattleChoice
    {
        Fight,
        AutoWin,
    }

    /// <summary>
    /// One host dialog. The callback captures this object so it cannot answer a newer dialog.
    /// A loaded battle has a distinct area state even when the map is the same.
    /// </summary>
    internal sealed class SpaceBattlePrompt
    {
        private readonly object _areaState;
        private SpaceBattleChoice? _answer;

        public SpaceBattlePrompt(object areaState)
        {
            _areaState = areaState;
        }

        public bool IsOpen { get; private set; } = true;
        public bool HasAnswer => _answer.HasValue;
        public bool IsFor(object? areaState) => ReferenceEquals(_areaState, areaState);

        public void Close(object? currentArea, SpaceBattleChoice choice)
        {
            if (!IsOpen)
            {
                return;
            }

            IsOpen = false;
            if (IsFor(currentArea))
            {
                _answer = choice;
            }
        }

        // The area may have changed between the button click and the next safe frame.
        public SpaceBattleChoice? TakeAnswer(object currentArea)
        {
            SpaceBattleChoice? answer = _answer;
            _answer = null;
            return IsFor(currentArea) ? answer : null;
        }
    }
}
