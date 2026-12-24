using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using SyncGuard.Logic;

namespace SyncGuard.Setup
{
    /// <summary>
    /// Installer for Windows: a single executable with the mod inside. It copies the mod into
    /// the game's mod folder of the current user and does nothing else: no administrator
    /// rights, no registry, no network, nothing started afterwards.
    ///
    ///   SyncGuard-Setup.exe                install or update (asks before replacing or removing)
    ///   SyncGuard-Setup.exe /restore       restore the last backup without loading the game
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

        // The standalone installer runs before the game and uses the Windows UI language.
        private static readonly Translations Text = Translations.For(
            string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ru", StringComparison.OrdinalIgnoreCase)
                ? "ruRU" : "enGB");

        private static bool _quiet;

        // What the command line said about taking newer versions from other players; null: it said nothing.
        private static bool? _acceptUpdates;

        [STAThread]
        private static int Main(string[] args)
        {
            bool uninstall = false;
            bool restore = false;
            bool help = false;
            string? unknown = null;
            string? gameData = null;
            foreach (string arg in args)
            {
                if (IsSwitch(arg, "quiet"))
                {
                    _quiet = true;
                }
                else if (IsSwitch(arg, "restore"))
                {
                    restore = true;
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

            try
            {
                if (!_quiet)
                {
                    Application.EnableVisualStyles();
                }

                // A mistyped option must not turn "remove" into "install".
                if (unknown != null)
                {
                    Say(Text.Format("Setup.UnknownOption", unknown, Text.Get("Setup.Usage")), MessageBoxIcon.Warning);
                    return Failed;
                }

                if (help)
                {
                    Say(Text.Get("Setup.Usage"), MessageBoxIcon.Information);
                    return Done;
                }

                if (restore && (uninstall || _acceptUpdates != null))
                {
                    Say(Text.Get("Setup.Usage"), MessageBoxIcon.Warning);
                    return Failed;
                }

                return Run(gameData, uninstall, restore);
            }
            catch (Exception e)
            {
                Say(Text.Format("Setup.Failed", e.Message), MessageBoxIcon.Error);
                return Failed;
            }
        }

        private static int Run(string? customGameData, bool uninstall, bool restore)
        {
            string gameData = customGameData == null || customGameData.Length == 0
                ? InstallerCore.GameDataDir(LocalLow())
                : customGameData;
            if (!Directory.Exists(gameData))
            {
                Say(Text.Format("Setup.GameDataMissing", gameData), MessageBoxIcon.Warning);
                return Failed;
            }

            string target = InstallerCore.TargetDir(gameData);
            if (restore)
            {
                string? previous = UpdateBackup.VersionAt(target);
                if (previous == null)
                {
                    Say(Text.Get("Setup.NoBackup"), MessageBoxIcon.Warning);
                    return Failed;
                }

                if ((!_quiet && MessageBox.Show(Text.Format("Setup.Restore", previous), Title, MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) || !WaitForGameToClose())
                {
                    return Cancelled;
                }

                InstallerCore.Install(target, UpdateBackup.Read(target));
                Say(Text.Format("Setup.Restored", previous), MessageBoxIcon.Information);
                return Done;
            }

            string? installed = InstallerCore.InstalledVersion(target);
            string version = InstallerCore.ReadVersion(Encoding.UTF8.GetString(ReadPayload("Info.json"))) ?? "?";

            if (uninstall && installed == null)
            {
                Say(Text.Get("Setup.NothingToRemove"), MessageBoxIcon.Information);
                return Done;
            }

            if (!uninstall && installed != null && !_quiet)
            {
                DialogResult choice = MessageBox.Show(
                    Text.Format("Setup.ExistingInstallation", installed, version),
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
                string removed = Text.Get("Setup.Removed");
                if (leftover.Count > 0)
                {
                    removed = Text.Format("Setup.FolderKept", removed, target);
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
                    Text.Get("Setup.AllowPeerUpdates"),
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

            if (installed != null && installed != version
                && File.Exists(Path.Combine(target, "SyncGuard.dll")))
            {
                UpdateBackup.Install(target, installed, files, pin: false);
            }
            else
            {
                InstallerCore.Install(target, files);
            }

            if (accept != null && !whileRunning)
            {
                InstallerCore.SetAcceptUpdates(target, accept.Value);
            }

            string headline;
            if (installed == null)
            {
                headline = Text.Format("Setup.Installed", version);
            }
            else if (installed == version)
            {
                headline = Text.Format("Setup.Reinstalled", version);
            }
            else
            {
                headline = Text.Format("Setup.Updated", installed, version);
            }

            string when = whileRunning
                ? Text.Get("Setup.ReloadWhileRunning")
                : Text.Get("Setup.NextLaunch");
            Say(Text.Format("Setup.InstallationSummary", headline, target, when), MessageBoxIcon.Information);
            return Done;
        }

        // Mods are loaded once, when the game starts, and the game keeps the mod's files open.
        private static bool WaitForGameToClose()
        {
            while (IsGameRunning())
            {
                if (_quiet)
                {
                    throw new InvalidOperationException(Text.Get("Setup.GameRunning"));
                }

                DialogResult choice = MessageBox.Show(
                    Text.Get("Setup.CloseGameAndRetry"),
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
                throw new InvalidOperationException(Text.Format("Setup.MissingPayload", name));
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
    }
}
