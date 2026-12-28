using System;
using System.IO;
using System.Text;
using System.Xml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace SyncGuard.Generator
{
    [Generator]
    public sealed class CatalogGenerator : IIncrementalGenerator
    {
        private static readonly DiagnosticDescriptor InvalidCatalog = new DiagnosticDescriptor(
            "SG001", "Invalid catalog", "{0}", "SyncGuard", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            Register(context, "FixCatalog.xml", "FixCatalog.g.cs", FixCatalogSource.Render);
            Register(context, "enGB.xml", "TextKeys.g.cs", TextKeysSource.Render);
        }

        private static void Register(
            IncrementalGeneratorInitializationContext context, string input, string output, Func<string, string> render)
        {
            var files = context.AdditionalTextsProvider.Where(file => Path.GetFileName(file.Path) == input);
            context.RegisterSourceOutput(files, (source, file) =>
            {
                try
                {
                    string xml = file.GetText(source.CancellationToken)?.ToString()
                        ?? throw new InvalidDataException($"Could not read {input}.");
                    var text = SourceText.From(render(xml), new UTF8Encoding(false), SourceHashAlgorithm.Sha256);
                    source.AddSource(output, text);
                }
                catch (Exception e) when (e is InvalidDataException or XmlException)
                {
                    var location = Location.Create(file.Path, default, default);
                    source.ReportDiagnostic(Diagnostic.Create(InvalidCatalog, location, e.Message));
                }
            });
        }
    }
}
