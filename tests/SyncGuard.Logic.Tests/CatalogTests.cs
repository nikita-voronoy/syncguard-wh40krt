using System;
using System.IO;
using SyncGuard.Generator;

namespace SyncGuard.Logic.Tests
{
    public static class CatalogTests
    {
        private const string Shared = """<shared type="Alpha" setting="EnableAlpha">one</shared>""";
        private const string Local = """<local type="Beta" setting="EnableBeta">two</local>""";

        public static void TestFixCatalogBindsTheDeclaredOrderAndScope()
        {
            string source = FixCatalogSource.Render("<fixes>" + Local + Shared + "</fixes>");
            int beta = source.IndexOf("Beta.Id", StringComparison.Ordinal);
            int alpha = source.IndexOf("Alpha.Id", StringComparison.Ordinal);
            Check.True(beta >= 0 && beta < alpha, "respect patch installation order");
            Check.True(source.Contains("Main.Settings.EnableBeta, Beta.SetActive, local: true"), "local switch");
            Check.True(source.Contains("Main.Settings.EnableAlpha, Alpha.SetActive, local: false"), "shared switch");
            Check.True(!source.Contains('\r'), "PDB input uses LF on every platform");
        }

        public static void TestAmbiguousFixCatalogsFailAtBuildTime()
        {
            Reject(() => FixCatalogSource.Render("<fixes/>"));
            Reject(() => FixCatalogSource.Render("<fixes>" + Shared + Local.Replace("type=\"Beta\"", "type=\"Alpha\"") + "</fixes>"));
            Reject(() => FixCatalogSource.Render("<fixes>" + Shared + Local.Replace("EnableBeta", "EnableAlpha") + "</fixes>"));
            Reject(() => FixCatalogSource.Render("<fixes>" + Shared.Replace("shared", "unknown") + "</fixes>"));
            Reject(() => FixCatalogSource.Render("<fixes>" + Shared.Replace("EnableAlpha", "invalid.name") + "</fixes>"));
        }

        public static void TestTextKeysUseTheOriginalResourceNames()
        {
            Check.Equal("Menu.Tab.Play", MenuText.TabPlay, "nested key");
            Check.Equal("Rejoin.Lost", RejoinText.Lost, "formatted key");
            Check.Equal("Провести бой", Translations.For("ruRU").Get(SpaceBattleText.Fight), "runtime translation");
        }

        public static void TestAmbiguousOrInvalidTextKeyNamesAreRejected()
        {
            Reject(() => TextKeysSource.Render("""
                <strings>
                  <text key="Menu.Tab.Play">one</text>
                  <text key="Menu.TabPlay">two</text>
                </strings>
                """));
            Reject(() => TextKeysSource.Render("""<strings><text key="Menu..Play">one</text></strings>"""));
        }

        private static void Reject(Action generate)
        {
            try
            {
                generate();
            }
            catch (InvalidDataException)
            {
                return;
            }

            throw new InvalidOperationException("Invalid catalog was accepted.");
        }
    }
}
