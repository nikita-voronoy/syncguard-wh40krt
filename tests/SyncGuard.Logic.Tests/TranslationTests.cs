using System;

namespace SyncGuard.Logic.Tests
{
    public static class TranslationTests
    {
        public static void TestLocaleFallbackAndFormat()
        {
            var english = Translations.English;
            var russian = Translations.For("ruRU");
            Check.Equal("Fight", english.Get("SpaceBattle.Fight"), "embedded English");
            Check.Equal("Провести бой", russian.Get("SpaceBattle.Fight"), "embedded Russian");
            Check.True(ReferenceEquals(english, Translations.For(null)), "locale not available yet");
            Check.True(ReferenceEquals(english, Translations.For("unknown")), "unsupported game locale");
            Check.Equal("[Unknown.Key]", english.Get("Unknown.Key"), "a missing label stays visible");
            Check.True(russian.Format("Rejoin.Lost", "{Player}", 15).Contains("{Player}"),
                "braces in player names are data, not placeholders");
        }

        public static void TestPartialTranslation()
        {
            var partial = Translations.For("test");
            Check.Equal("Test tab", partial.Get("Menu.Tab.Play"), "test language loaded");
            Check.Equal("Fight", partial.Get("SpaceBattle.Fight"), "missing item uses English");
            Check.Equal(Translations.English.Format("Rejoin.Lost", "R", 7), partial.Format("Rejoin.Lost", "R", 7),
                "a malformed localized template falls back to the English template");
        }
    }
}
