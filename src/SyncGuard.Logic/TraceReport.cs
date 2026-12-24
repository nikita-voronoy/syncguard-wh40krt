using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>Turns a comparison of two journals into a text a person can act on.</summary>
    public static partial class TraceReport
    {
        private const double SecondsPerTick = 0.05;
        private const int MaxTickLines = 60;
        private const int MaxFrames = 12;
        private const string LikelyCauseEnglish = "LIKELY CAUSE";
        private const string LikelyCauseRussian = "ВЕРОЯТНАЯ ПРИЧИНА";

        // Namespaces of the game, its engine and the runtime. A frame from anywhere else is another mod's code.
        private static readonly string[] OwnPrefixes =
        {
            "Kingmaker.", "Owlcat.", "Code.", "Core.", "Warhammer.", "RogueTrader.", "Pathfinding.", "StateHasher.",
            "UnityEngine.", "Unity.", "System.", "Mono.", "UniRx.", "MemoryPack.", "Photon.", "ExitGames.", "TMPro.",
            "DG.", "Rewired.", "Newtonsoft.", "HarmonyLib.", "MonoMod.", "SyncGuard.", "(",

            // A patched game method runs as a generated copy with this name. It says that some mod
            // patched the method, not which one; the mod's own code shows up as a frame of its own.
            "DMD<",
        };

        /// <summary>The first frame of a call stack that belongs neither to the game nor to its runtime.</summary>
        public static string? ForeignFrame(string? stack)
        {
            if (string.IsNullOrEmpty(stack))
            {
                return null;
            }

            foreach (string frame in stack!.Split(new[] { " <- " }, StringSplitOptions.RemoveEmptyEntries))
            {
                bool own = false;
                for (int i = 0; i < OwnPrefixes.Length; i++)
                {
                    if (frame.StartsWith(OwnPrefixes[i], StringComparison.Ordinal))
                    {
                        own = true;
                        break;
                    }
                }

                if (!own)
                {
                    return frame;
                }
            }

            return null;
        }

        /// <summary>One or two lines for the game log.</summary>
        /// <param name="sessionEnd">The journals were kept because the session broke off, not because the game saw a desync.</param>
        public static string Headline(TraceVerdict verdict, string hostName, string clientName, int desyncTick, bool russian, bool sessionEnd = false)
        {
            if (!verdict.Comparable)
            {
                return T(russian, "the journals could not be compared: ", "журналы не удалось сравнить: ") + verdict.Problem;
            }

            if (verdict.FirstTick < 0)
            {
                return T(
                    russian,
                    "the recorded simulation events are identical on both machines up to tick " + verdict.ToTick
                        + "; shared state changed outside the simulation on one machine only: " + verdict.HostSuspects.Count + " time(s) on "
                        + hostName + ", " + verdict.ClientSuspects.Count + " time(s) on " + clientName + ".",
                    "записанные события симуляции совпадают на обеих машинах до тика " + verdict.ToTick
                        + "; общее состояние менялось вне симуляции только на одной машине: " + hostName + " — " + verdict.HostSuspects.Count + ", "
                        + clientName + " — " + verdict.ClientSuspects.Count + ".");
            }

            TickDifference first = verdict.Differences[0];
            var text = new StringBuilder();
            text.Append(T(russian, "first difference at tick ", "первое расхождение на тике ")).Append(first.Tick)
                .Append(T(russian, ", ", ", за ")).Append(Lead(desyncTick - first.Tick, russian))
                .Append(sessionEnd ? T(russian, " before the session ended. ", " до конца сессии. ")
                    : T(russian, " before the game noticed. ", " до того, как игра заметила. "));
            // The log gets what happened and, if there is one, the likely cause; cause.txt has the rest.
            List<string> lines = Conclude(first, verdict, host: null, client: null, hostName, clientName, russian);
            for (int i = 0; i < lines.Count; i++)
            {
                if (i < 2 || lines[i].StartsWith(LikelyCauseEnglish, StringComparison.Ordinal) || lines[i].StartsWith(LikelyCauseRussian, StringComparison.Ordinal))
                {
                    text.Append(i > 0 ? " | " : string.Empty).Append(lines[i]);
                }
            }

            return text.ToString();
        }

        public static string Render(
            TraceVerdict verdict, TraceJournal host, TraceJournal client, string hostName, string clientName, int desyncTick, bool russian,
            bool sessionEnd = false)
        {
            var text = new StringBuilder();
            if (sessionEnd)
            {
                text.Append(T(russian, "EVENT JOURNALS UP TO THE END OF THE SESSION", "ЖУРНАЛЫ СОБЫТИЙ ДО КОНЦА СЕССИИ")).Append('\n');
                text.Append(T(russian, "The session ended around tick ", "Сессия закончилась около тика ")).Append(desyncTick).Append(".\n");
            }
            else
            {
                text.Append(T(russian, "CAUSE OF THE DESYNC", "ПРИЧИНА ДЕСИНКА")).Append('\n');
                text.Append(T(russian, "The game noticed the desync at tick ", "Игра заметила десинк на тике ")).Append(desyncTick).Append(".\n");
            }
            text.Append(T(russian, "Host: ", "Хост: ")).Append(hostName).Append(T(russian, ", events recorded: ", ", записано событий: "))
                .Append(host.Events.Count).Append(". ").Append(host.Note).Append('\n');
            text.Append(T(russian, "Client: ", "Клиент: ")).Append(clientName).Append(T(russian, ", events recorded: ", ", записано событий: "))
                .Append(client.Events.Count).Append(". ").Append(client.Note).Append('\n');
            AppendErrors(text, host, hostName, russian);
            AppendErrors(text, client, clientName, russian);
            if (host.Version != client.Version)
            {
                text.Append(T(
                    russian,
                    "WARNING: the two machines run different versions of the mod (" + host.Version + " and " + client.Version
                        + "). The versions may record events differently, so differences below may come from that.\n",
                    "ВНИМАНИЕ: на машинах разные версии мода (" + host.Version + " и " + client.Version
                        + "). Версии могут записывать события по-разному, так что расхождения ниже могут быть из-за этого.\n"));
            }

            if (!verdict.Comparable)
            {
                text.Append('\n').Append(T(russian, "The journals could not be compared: ", "Журналы не удалось сравнить: "))
                    .Append(verdict.Problem).Append('\n');
                return text.ToString();
            }

            text.Append(T(russian, "Compared: ticks ", "Сравнены тики ")).Append(verdict.FromTick).Append("..").Append(verdict.ToTick)
                .Append(T(russian, " (events inside the game's own update, in order).\n", " (события внутри обновления самой игры, по порядку).\n"));

            if (verdict.FirstTick < 0)
            {
                text.Append('\n').Append(T(
                    russian,
                    "1. NO DIFFERENCE IN THE SIMULATION\n   Every recorded roll, id, buff, stat modifier, spawn and command is the same on both machines.\n   The divergence is in something the recorder does not see, or it came from outside the simulation: see section 3.\n",
                    "1. В ХОДЕ СИМУЛЯЦИИ РАСХОЖДЕНИЙ НЕТ\n   Все записанные броски, идентификаторы, баффы, модификаторы характеристик, появления объектов и команды на обеих машинах одинаковы.\n   Расхождение в том, чего журнал не видит, либо пришло извне симуляции: см. раздел 3.\n"));
            }
            else
            {
                TickDifference first = verdict.Differences[0];
                text.Append('\n').Append(T(russian, "1. FIRST DIFFERENCE IN THE SIMULATION: tick ", "1. ПЕРВОЕ РАСХОЖДЕНИЕ В ХОДЕ СИМУЛЯЦИИ: тик "))
                    .Append(first.Tick).Append(T(russian, ", ", ", за ")).Append(Lead(desyncTick - first.Tick, russian))
                    .Append(sessionEnd ? T(russian, " before the session ended\n", " до конца сессии\n")
                        : T(russian, " before the game noticed\n", " до того, как игра заметила\n"));
                if (first.Loading)
                {
                    text.Append(T(russian, "   (this tick was a load; its events are matched without regard to order)\n",
                        "   (на этом тике шла загрузка; события сопоставлены без учёта порядка)\n"));
                }

                text.Append('\n');
                foreach (string line in Conclude(first, verdict, host, client, hostName, clientName, russian))
                {
                    text.Append("   ").Append(line).Append('\n');
                }

                AppendOnly(text, first.OnlyHost, host, hostName, russian);
                AppendOnly(text, first.OnlyClient, client, clientName, russian);
                AppendTick(text, first.HostTick, first.OnlyHost, first.ClientTick, hostName, first.Tick, russian);
                AppendTick(text, first.ClientTick, first.OnlyClient, first.HostTick, clientName, first.Tick, russian);

                text.Append('\n').Append(T(russian, "2. THE LAST THINGS BOTH MACHINES AGREED ON\n", "2. ПОСЛЕДНЕЕ, ЧТО СОВПАДАЛО НА ОБЕИХ МАШИНАХ\n"));
                if (verdict.Before.Count == 0)
                {
                    text.Append(T(russian, "   (nothing recorded before that tick)\n", "   (до этого тика ничего не записано)\n"));
                }

                foreach (TraceEvent item in verdict.Before)
                {
                    text.Append("   ").Append(item.Tick).Append("  [").Append(TraceCodec.Code(item.Kind)).Append("] ").Append(item.Text).Append('\n');
                }
            }

            text.Append('\n').Append(T(
                russian,
                "3. SHARED STATE CHANGED OUTSIDE THE SIMULATION, ON ONE MACHINE ONLY (the minute before)\n   The simulation never does this: it is interface code, per-frame code or another mod. A change that one machine\n   made and the other did not is where a desync usually starts.\n",
                "3. ОБЩЕЕ СОСТОЯНИЕ МЕНЯЛОСЬ ВНЕ СИМУЛЯЦИИ, ТОЛЬКО НА ОДНОЙ МАШИНЕ (за минуту до этого)\n   Сама симуляция так не делает: это код интерфейса, покадровый код или другой мод. Изменение, которое сделала одна\n   машина и не сделала другая, — то место, где десинк чаще всего начинается.\n"));
            AppendSuspects(text, verdict.HostSuspects, host, hostName, russian);
            AppendSuspects(text, verdict.ClientSuspects, client, clientName, russian);
            if (verdict.SuspectsOnBoth > 0)
            {
                text.Append('\n').Append(T(russian, "   Left out: ", "   Не показаны: ")).Append(verdict.SuspectsOnBoth)
                    .Append(T(russian, " such changes that both machines made alike.\n", " таких изменений, которые обе машины сделали одинаково.\n"));
            }

            if (verdict.Differences.Count > 1)
            {
                text.Append('\n').Append(T(russian, "4. WHAT FOLLOWED: ticks that differ in all: ", "4. ЧТО БЫЛО ДАЛЬШЕ: всего расходится тиков: "))
                    .Append(verdict.DifferingTicks).Append(T(russian, "; the next ones:\n", "; следующие:\n"));
                for (int i = 1; i < verdict.Differences.Count; i++)
                {
                    TickDifference next = verdict.Differences[i];
                    text.Append(T(russian, "   tick ", "   тик ")).Append(next.Tick).Append('\n');
                    AppendOnly(text, next.OnlyHost, host, hostName, russian);
                    AppendOnly(text, next.OnlyClient, client, clientName, russian);
                }
            }

            return text.ToString();
        }

        // A journal with holes in it must say so: what it could not record cannot be compared.
        private static void AppendErrors(StringBuilder text, TraceJournal journal, string name, bool russian)
        {
            if (journal.Errors.Count == 0)
            {
                return;
            }

            text.Append(T(russian, "The recorder of ", "Журнал машины ")).Append(name)
                .Append(T(russian, " could not write down some events:\n", " не смог записать часть событий:\n"));
            foreach (string error in journal.Errors)
            {
                text.Append("   ").Append(error).Append('\n');
            }
        }
        private static string Lead(int ticks, bool russian)
        {
            ticks = Math.Max(0, ticks);
            string seconds = (ticks * SecondsPerTick).ToString("0.#", CultureInfo.InvariantCulture);
            return ticks + T(russian, " ticks (", " тиков (") + seconds + T(russian, " s)", " с)");
        }

        private static string T(bool russian, string english, string russianText)
        {
            return russian ? russianText : english;
        }
    }
}
