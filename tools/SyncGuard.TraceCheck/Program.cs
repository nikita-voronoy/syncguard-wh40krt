using System;
using System.Globalization;
using System.IO;
using SyncGuard.Logic;

namespace SyncGuard.TraceCheck
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("usage: <trace_host.txt> <from_X_trace.txt> [tick the game noticed]");
                return 2;
            }

            TraceJournal? host = TraceCodec.Parse(File.ReadAllText(args[0]));
            TraceJournal? client = TraceCodec.Parse(File.ReadAllText(args[1]));
            if (host == null || client == null)
            {
                Console.Error.WriteLine("one of the files is not an event journal of this version");
                return 1;
            }

            int tick = args.Length > 2 && int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int given)
                ? given
                : Math.Min(host.CoveredTo, client.CoveredTo) + 1;
            TraceVerdict verdict = TraceCompare.Run(host, client);
            Console.WriteLine(TraceReport.Headline(verdict, host.Machine, client.Machine, tick, Translations.For("ruRU")));
            Console.WriteLine();
            Console.WriteLine(TraceReport.Render(verdict, host, client, host.Machine, client.Machine, tick, Translations.For("ruRU")));
            return 0;
        }
    }
}
