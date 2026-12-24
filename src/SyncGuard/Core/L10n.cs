using System;
using Kingmaker.Localization;
using Kingmaker.Localization.Enums;

namespace SyncGuard.Core
{
    /// <summary>Two-language text: Russian when the game runs in Russian, English otherwise.</summary>
    internal static class L10n
    {
        private static bool? _russian;

        public static bool Russian
        {
            get
            {
                if (_russian == null)
                {
                    try
                    {
                        if (LocalizationManager.Instance == null)
                        {
                            return false; // too early to tell; do not cache
                        }

                        _russian = LocalizationManager.Instance.CurrentLocale == Locale.ruRU;
                    }
                    catch (Exception)
                    {
                        _russian = false;
                    }
                }

                return _russian.Value;
            }
        }

        public static string T(string english, string russian)
        {
            return Russian ? russian : english;
        }
    }
}
