using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace SyncGuard.Setup
{
    /// <summary>
    /// Installer for Windows: a single executable with the mod inside. It copies the mod into
    /// the game's mod folder of the current user and does nothing else: no administrator
    /// rights, no registry, no network, nothing started afterwards.
    ///
    ///   SyncGuard-Setup.exe                install or update (asks before replacing or removing)
    ///   SyncGuard-Setup.exe /uninstall     remove the mod
    ///   SyncGuard-Setup.exe /quiet         no windows; messages go to the standard streams
    ///   SyncGuard-Setup.exe /dir=PATH      use PATH as the game's data folder instead of the default
    ///   SyncGuard-Setup.exe /autoupdate    let the mod take newer versions from other players (/noautoupdate: do not)
    ///
    /// Exit code: 0 done, 1 failed, 2 cancelled by the user.
    /// </summary>
    internal static class Program
    {
        private const string Title = "SyncGuard";
        private const string PayloadPrefix = "payload/";
        private const string GameProcess = "WH40KRT";

        private const int Done = 0;
        private const int Failed = 1;
        private const int Cancelled = 2;

        private static bool _quiet;
        private static bool _russian;

        // What the command line said about taking newer versions from other players; null: it said nothing.
        private static bool? _acceptUpdates;

        [STAThread]
        private static int Main(string[] args)
        {
            bool uninstall = false;
            bool help = false;
            string? unknown = null;
            string? gameData = null;
            foreach (string arg in args)
            {
                if (IsSwitch(arg, "quiet"))
                {
                    _quiet = true;
                }
                else if (IsSwitch(arg, "uninstall"))
                {
                    uninstall = true;
                }
                else if (IsSwitch(arg, "autoupdate"))
                {
                    _acceptUpdates = true;
                }
                else if (IsSwitch(arg, "noautoupdate"))
                {
                    _acceptUpdates = false;
                }
                else if (IsSwitch(arg, "?") || IsSwitch(arg, "help"))
                {
                    help = true;
                }
                else if (arg.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase)
                    || arg.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
                {
                    gameData = arg.Substring(arg.IndexOf('=') + 1).Trim();
                }
                else
                {
                    unknown = arg;
                }
            }

            _russian = string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ru", StringComparison.OrdinalIgnoreCase);
            try
            {
                if (!_quiet)
                {
                    Application.EnableVisualStyles();
                }

                // A mistyped option must not turn "remove" into "install".
                if (unknown != null)
                {
                    Say(T("Unknown option: ", "Неизвестный параметр: ") + unknown + "\n\n" + Usage(), MessageBoxIcon.Warning);
                    return Failed;
                }

                if (help)
                {
                    Say(Usage(), MessageBoxIcon.Information);
                    return Done;
                }

                return Run(gameData, uninstall);
            }
            catch (Exception e)
            {
                Say(T("It did not work:\n\n", "Не получилось:\n\n") + e.Message, MessageBoxIcon.Error);
                return Failed;
            }
        }

        private static int Run(string? customGameData, bool uninstall)
        {
            string gameData = customGameData == null || customGameData.Length == 0
                ? InstallerCore.GameDataDir(LocalLow())
                : customGameData;
            if (!Directory.Exists(gameData))
            {
                Say(
                    T(
                        "The game's data folder was not found:\n\n" + gameData
                            + "\n\nStart Warhammer 40,000: Rogue Trader on this computer once, close it and run this installer again.",
                        "Не найдена папка с данными игры:\n\n" + gameData
                            + "\n\nЗапустите Warhammer 40,000: Rogue Trader на этом компьютере хотя бы один раз, закройте игру и снова запустите установщик."),
                    MessageBoxIcon.Warning);
                return Failed;
            }

            string target = InstallerCore.TargetDir(gameData);
            string? installed = InstallerCore.InstalledVersion(target);
            string version = InstallerCore.ReadVersion(Encoding.UTF8.GetString(ReadPayload("Info.json"))) ?? "?";

            if (uninstall && installed == null)
            {
                Say(T("SyncGuard is not installed, there is nothing to remove.", "SyncGuard не установлен, удалять нечего."), MessageBoxIcon.Information);
                return Done;
            }

            if (!uninstall && installed != null && !_quiet)
            {
                DialogResult choice = MessageBox.Show(
                    T(
                        "SyncGuard " + installed + " is already installed.\n\nYes: install version " + version
                            + " over it\nNo: remove SyncGuard\nCancel: change nothing",
                        "SyncGuard " + installed + " уже установлен.\n\nДа: поставить поверх версию " + version
                            + "\nНет: удалить SyncGuard\nОтмена: ничего не менять"),
                    Title,
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question);
                if (choice == DialogResult.Cancel)
                {
                    return Cancelled;
                }

                uninstall = choice == DialogResult.No;
            }

            // A mod that reloads itself can be replaced while the game runs. Removing the mod, or replacing
            // an older version that does not reload itself, needs the game closed.
            bool whileRunning = !uninstall && IsGameRunning() && InstallerCore.ReloadsItself(installed);
            if (!whileRunning && !WaitForGameToClose())
            {
                return Cancelled;
            }

            if (uninstall)
            {
                List<string> leftover = InstallerCore.Uninstall(target);
                string removed = T("SyncGuard has been removed.", "SyncGuard удалён.");
                if (leftover.Count > 0)
                {
                    removed += T(
                        "\n\nThe folder still holds files that are not part of the mod, so it was kept:\n\n",
                        "\n\nВ папке остались файлы, которые к моду не относятся, поэтому она не удалена:\n\n") + target;
                }

                Say(removed, MessageBoxIcon.Information);
                return Done;
            }

            // Asked, and written, before the files: a mod that is running picks the new files up within
            // seconds and reads its settings as it does.
            bool? accept = _acceptUpdates;
            if (accept == null && !_quiet && InstallerCore.AcceptsUpdates(target) != true)
            {
                accept = MessageBox.Show(
                    T(
                        "Let SyncGuard update itself from the player you play with?\n\n"
                            + "When that player has a newer version, their copy of the mod sends it to yours in the lobby, and yours installs it. "
                            + "A version is accepted only if it is signed with the mod author's key and is newer than the one installed.\n\n"
                            + "Yes: update automatically\nNo: update by hand, as now",
                        "Разрешить SyncGuard обновляться от игрока, с которым вы играете?\n\n"
                            + "Когда у него версия новее, его копия мода в лобби передаёт её вашей, и ваша её ставит. "
                            + "Версия принимается, только если она подписана ключом автора мода и новее установленной.\n\n"
                            + "Да: обновляться автоматически\nНет: обновлять вручную, как сейчас"),
                    Title,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            }

            var files = new List<KeyValuePair<string, byte[]>>();
            foreach (string name in InstallerCore.PayloadFiles)
            {
                files.Add(new KeyValuePair<string, byte[]>(name, ReadPayload(name)));
            }

            foreach (string name in InstallerCore.OptionalPayloadFiles)
            {
                byte[]? optional = TryReadPayload(name);
                if (optional != null)
                {
                    files.Add(new KeyValuePair<string, byte[]>(name, optional));
                }
            }

            // When updating a running mod, write Settings.xml before swapping SyncGuard.dll so the reload sees it.
            // On a fresh install (game closed), install the files first so a failure never leaves an orphan Settings.xml.
            if (accept != null && whileRunning)
            {
                InstallerCore.SetAcceptUpdates(target, accept.Value);
            }

            InstallerCore.Install(target, files);

            if (accept != null && !whileRunning)
            {
                InstallerCore.SetAcceptUpdates(target, accept.Value);
            }

            string headline;
            if (installed == null)
            {
                headline = T("SyncGuard " + version + " is installed.", "SyncGuard " + version + " установлен.");
            }
            else if (installed == version)
            {
                headline = T("SyncGuard " + version + " is installed again.", "SyncGuard " + version + " установлен заново.");
            }
            else
            {
                headline = T(
                    "SyncGuard is updated from version " + installed + " to " + version + ".",
                    "SyncGuard обновлён с версии " + installed + " до " + version + ".");
            }

            string when = whileRunning
                ? T(
                    "With hot reload enabled, the mod can update in the lobby. During co-op play it waits until the session ends. If hot reload is off, restart the game.",
                    "Если горячая перезагрузка включена, мод может обновиться в лобби. Во время кооперативной игры он дождётся окончания партии. Если горячая перезагрузка выключена, перезапустите игру.")
                : T(
                    "The mod switches itself on the next time the game starts.",
                    "Мод включится сам при следующем запуске игры.");
            Say(
                headline + T(
                    "\n\nMod folder:\n" + target + "\n\n" + when
                        + "\n\nInstall SyncGuard for every co-op player. Before hosting or joining, open Unity Mod Manager (default Ctrl+F10) and select the gear next to SyncGuard."
                        + "\n\nSpace battles play as usual by default. If you enable the optional prompt, you can choose Auto-Victory. This changes game balance by granting full rewards and repairing damage your ship took in that battle."
                        + " In co-op, everyone must enable the prompt and the host chooses for the group.",
                    "\n\nПапка мода:\n" + target + "\n\n" + when
                        + "\n\nУстановите SyncGuard всем участникам кооператива. До создания комнаты или подключения откройте Unity Mod Manager (по умолчанию Ctrl+F10) и нажмите на шестерёнку рядом с SyncGuard."
                        + "\n\nПо умолчанию космические бои проходят как обычно. По желанию можно включить предложение пропустить бой. Автопобеда даёт полную награду и устраняет полученные в этом бою повреждения корабля. Это меняет баланс игры."
                        + " В кооперативе опцию должны включить все участники, а решение принимает хост."),
                MessageBoxIcon.Information);
            return Done;
        }

        // Mods are loaded once, when the game starts, and the game keeps the mod's files open.
        private static bool WaitForGameToClose()
        {
            while (IsGameRunning())
            {
                if (_quiet)
                {
                    throw new InvalidOperationException(T("The game is running. Close it first.", "Игра запущена. Сначала закройте её."));
                }

                DialogResult choice = MessageBox.Show(
                    T("The game is running. Close it, then press Retry.", "Игра запущена. Закройте её и нажмите «Повтор»."),
                    Title,
                    MessageBoxButtons.RetryCancel,
                    MessageBoxIcon.Warning);
                if (choice != DialogResult.Retry)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsGameRunning()
        {
            try
            {
                return Process.GetProcessesByName(GameProcess).Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // AppData\LocalLow has no entry in Environment.SpecialFolder; it sits next to AppData\Local.
        private static string LocalLow()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(Path.GetDirectoryName(local) ?? local, "LocalLow");
        }

        private static byte[] ReadPayload(string name)
        {
            byte[]? content = TryReadPayload(name);
            if (content == null)
            {
                throw new InvalidOperationException("The installer is incomplete: " + name + " is missing.");
            }

            return content;
        }

        private static byte[]? TryReadPayload(string name)
        {
            using (Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadPrefix + name))
            {
                if (stream == null)
                {
                    return null;
                }

                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    return memory.ToArray();
                }
            }
        }

        private static string Usage()
        {
            return T(
                "SyncGuard-Setup.exe [/uninstall] [/quiet] [/autoupdate | /noautoupdate] [/dir=<game data folder>]\n\n"
                    + "Without options: installs or updates the mod.\n"
                    + "/uninstall: removes it.\n"
                    + "/quiet: shows no windows.\n"
                    + "/autoupdate, /noautoupdate: whether the mod may take newer versions from other players (without either, /quiet leaves that as it is).\n"
                    + "/dir: the folder \"Warhammer 40000 Rogue Trader\" under AppData\\LocalLow\\Owlcat Games, if it is somewhere else.",
                "SyncGuard-Setup.exe [/uninstall] [/quiet] [/autoupdate | /noautoupdate] [/dir=<папка данных игры>]\n\n"
                    + "Без параметров: ставит или обновляет мод.\n"
                    + "/uninstall: удаляет его.\n"
                    + "/quiet: не показывает окон.\n"
                    + "/autoupdate, /noautoupdate: можно ли моду принимать новые версии от других игроков (без них /quiet это не меняет).\n"
                    + "/dir: папка «Warhammer 40000 Rogue Trader» из AppData\\LocalLow\\Owlcat Games, если она лежит в другом месте.");
        }

        private static bool IsSwitch(string arg, string name)
        {
            return string.Equals(arg, "/" + name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "-" + name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--" + name, StringComparison.OrdinalIgnoreCase);
        }

        private static void Say(string message, MessageBoxIcon icon)
        {
            if (!_quiet)
            {
                MessageBox.Show(message, Title, MessageBoxButtons.OK, icon);
                return;
            }

            TextWriter stream = icon == MessageBoxIcon.Information ? Console.Out : Console.Error;
            stream.WriteLine(message);
        }

        private static string T(string english, string russian)
        {
            return _russian ? russian : english;
        }
    }
}
