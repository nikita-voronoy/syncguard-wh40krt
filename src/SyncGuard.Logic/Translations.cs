using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;

namespace SyncGuard.Logic
{
    /// <summary>
    /// Immutable per-language text, safe to pass from the game thread to report workers.
    /// Each assembly embeds its own XML files, including the standalone installer.
    /// </summary>
    public sealed class Translations
    {
        private const string Prefix = "SyncGuard.Localization.";
        private static readonly Dictionary<string, Translations> Catalogs = LoadCatalogs();
        public static Translations English { get; } = Catalogs.TryGetValue("enGB", out var english)
            ? english : new Translations();

        private readonly Dictionary<string, string> _entries = new Dictionary<string, string>(StringComparer.Ordinal);

        private Translations() { }

        public static Translations For(string? locale)
        {
            return locale != null && Catalogs.TryGetValue(locale, out var found) ? found : English;
        }

        public string Get(string key)
        {
            if (_entries.TryGetValue(key, out var text) || English._entries.TryGetValue(key, out text))
            {
                return text;
            }
            return "[" + key + "]";
        }

        public string Format(string key, params object?[] args)
        {
            try
            {
                return string.Format(CultureInfo.CurrentCulture, Get(key), args);
            }
            catch (FormatException)
            {
                // A bad translation must not interrupt a game callback.
                return this == English ? "[" + key + "]" : English.Format(key, args);
            }
        }

        private static Dictionary<string, Translations> LoadCatalogs()
        {
            var catalogs = new Dictionary<string, Translations>(StringComparer.Ordinal);
            var assembly = typeof(Translations).Assembly;
            foreach (string name in assembly.GetManifestResourceNames())
            {
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(".xml", StringComparison.Ordinal))
                {
                    continue;
                }

                string locale = name.Substring(Prefix.Length, name.Length - Prefix.Length - ".xml".Length);
                using (Stream? stream = assembly.GetManifestResourceStream(name))
                {
                    if (stream == null)
                    {
                        continue;
                    }

                    var document = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
                    try
                    {
                        document.Load(stream);
                    }
                    catch (XmlException)
                    {
                        continue; // An unreadable language uses the English fallback.
                    }

                    var catalog = new Translations();
                    foreach (XmlElement node in document.GetElementsByTagName("text"))
                    {
                        string key = node.GetAttribute("key");
                        if (key.Length != 0 && !string.IsNullOrWhiteSpace(node.InnerText))
                        {
                            catalog._entries[key] = node.InnerText;
                        }
                    }
                    catalogs[locale] = catalog;
                }
            }
            return catalogs;
        }
    }
}
