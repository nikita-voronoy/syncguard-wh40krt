using System;
using Kingmaker.Localization;
using Kingmaker.Localization.Enums;
using SyncGuard.Logic;

namespace SyncGuard.Core
{
    /// <summary>Read the game locale on the game thread, including after a language change or UMM reload.</summary>
    internal static class L10n
    {
        private static Locale _lastLocale = Locale.enGB;
        private static Translations _current = Translations.English;

        public static Translations Current
        {
            get
            {
                Locale locale;
                try
                {
                    locale = LocalizationManager.Instance?.CurrentLocale ?? Locale.enGB;
                }
                catch (Exception)
                {
                    // The game may still be starting up. Retry on the next lookup.
                    return Translations.English;
                }

                if (locale != _lastLocale)
                {
                    _current = Translations.For(locale.ToString());
                    _lastLocale = locale;
                }
                return _current;
            }
        }
    }
}
