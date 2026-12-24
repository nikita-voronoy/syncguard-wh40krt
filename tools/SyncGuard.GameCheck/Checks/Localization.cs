using System;
using System.Reflection;
using Kingmaker.Localization;
using Kingmaker.Localization.Enums;

internal static partial class Program
{
    // Use the real manager and a temporary provider. Never write the player's settings
    // or raise Unity events in this process, which runs without a Unity scene.
    private sealed class OfflineLocale : ILocaleStorageProvider
    {
        private Locale? _locale;
        public Locale Locale
        {
            get => _locale ?? throw new InvalidOperationException("the game is still initializing");
            set => _locale = value;
        }
        public event Action<Locale> Changed { add { } remove { } }
    }

    private static void Localization(Assembly mod)
    {
        Console.WriteLine("localization: game locale changes in one process");
        var manager = LocalizationManager.Instance;
        var provider = new OfflineLocale();
        var current = mod.GetType("SyncGuard.Core.L10n", true).GetProperty("Current");
        var get = current.PropertyType.GetMethod("Get");
        var tabs = mod.GetType("SyncGuard.Core.SettingsMenu", true)
            .GetMethod("TabLabels", BindingFlags.Static | BindingFlags.NonPublic);
        string[] Tabs(object language) => (string[])tabs.Invoke(null, new[] { language });
        string Label(object language, string key) => (string)get.Invoke(language, new object[] { key });
        object Read(Locale locale)
        {
            provider.Locale = locale;
            return current.GetValue(null);
        }

        manager.RegisterLocaleStorageProvider(provider);
        try
        {
            Expect(Tabs(current.GetValue(null))[0] == "Play", "UMM can open before locale initialization");
            object russian = Read(Locale.ruRU);
            Expect(Tabs(russian)[0] == "Игра" && Label(russian, "SpaceBattle.Fight") == "Провести бой",
                "settings and the space battle dialog both follow a switch to Russian");
            object english = Read(Locale.enGB);
            Expect(Tabs(english)[0] == "Play" && ReferenceEquals(Tabs(english), Tabs(english)),
                "UMM refreshes tabs when the locale changes and reuses them between draws");
            Expect(Label(Read(Locale.dev), "SpaceBattle.Fight") == "Fight", "a locale without translations uses English");
            Expect(ReferenceEquals(english, Read(Locale.enGB)) && ReferenceEquals(russian, Read(Locale.ruRU)) && Tabs(russian)[0] == "Игра",
                "switching back reuses each catalog without a restart");
            Expect(Label(english, "Report.Host") == "host" && Label(russian, "Report.Host") == "хост",
                "a worker can finish its report in the language it started with");
        }
        finally
        {
            manager.RegisterLocaleStorageProvider(StaticLocaleStorageProvider.Instance);
        }
    }
}
