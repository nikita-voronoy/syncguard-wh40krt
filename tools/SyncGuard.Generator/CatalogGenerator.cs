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
            "SG001", "Invalid fix catalog", "{0}", "SyncGuard", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var files = context.AdditionalTextsProvider.Where(file => Path.GetFileName(file.Path) == "FixCatalog.xml");
            context.RegisterSourceOutput(files, (output, file) =>
            {
                try
                {
                    string xml = file.GetText(output.CancellationToken)?.ToString()
                        ?? throw new InvalidDataException("Could not read FixCatalog.xml");
                    string source = FixCatalogSource.Render(xml);
                    output.AddSource("FixCatalog.g.cs", SourceText.From(source, new UTF8Encoding(false), SourceHashAlgorithm.Sha256));
                }
                catch (Exception e) when (e is InvalidDataException or XmlException)
                {
                    output.ReportDiagnostic(Diagnostic.Create(InvalidCatalog, Location.None, e.Message));
                }
            });
        }
    }
}
