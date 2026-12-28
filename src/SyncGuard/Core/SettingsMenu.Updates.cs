using SyncGuard.Logic;
using SyncGuard.Net;
using UnityEngine;

namespace SyncGuard.Core
{
    internal static partial class SettingsMenu
    {
        private static bool _history;
        private static GitHubRelease? _choice;
        private static bool _restore;

        private static void DrawUpdates(Settings settings, Translations strings)
        {
            bool enabled = GUI.enabled;
            DrawUpdatePreferences(settings, strings);
            if (GitHubUpdates.Pending is UpdatePlan pending)
            {
                GUILayout.Label(strings.Format(GitHubUpdates.PendingMessage, pending.Version));
                if (pending.Pin)
                {
                    GUILayout.Label(strings.Get(UpdatesText.PinNotice));
                }

                DrawCancelUpdate(strings);
                return;
            }

            if (GitHubUpdates.Status != null)
            {
                GUILayout.Label(strings.Get(GitHubUpdates.Status));
            }

            if (GitHubUpdates.Busy)
            {
                DrawCancelUpdate(strings);
                return;
            }

            GUI.enabled = enabled && !SaveFailed && (_restore ? GitHubUpdates.CanRestore : GitHubUpdates.CanRequest);
            if (_choice != null || _restore)
            {
                DrawConfirmation(strings);
            }
            else
            {
                DrawReleaseBrowser(strings);
                GUI.enabled = enabled && !SaveFailed && GitHubUpdates.CanRestore;
                if (GitHubUpdates.Previous != null && GUILayout.Button(strings.Format(UpdatesText.Restore, GitHubUpdates.Previous)))
                {
                    _restore = true;
                }
            }

            GUI.enabled = enabled;
        }

        private static void DrawUpdatePreferences(Settings settings, Translations strings)
        {
            GUILayout.Label(strings.Format(UpdatesText.Current, Main.Version));
            Toggle(ref settings.CheckGitHub, strings.Get(UpdatesText.AutoCheck));
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && settings.CheckGitHub;
            Toggle(ref settings.InstallGitHub, strings.Get(UpdatesText.AutoInstall));
            GUI.enabled = enabled;
            Toggle(ref settings.LockVersion, strings.Get(UpdatesText.Lock));
            GUILayout.Space(6);
        }

        private static void DrawCancelUpdate(Translations strings)
        {
            if (GUILayout.Button(strings.Get(UpdatesText.Cancel)))
            {
                GitHubUpdates.Cancel();
            }
        }

        private static void DrawConfirmation(Translations strings)
        {
            string? version = _restore ? GitHubUpdates.Previous : _choice?.Version;
            bool rollback = _restore || UpdatePackage.IsNewer(Main.Version, version);
            string prompt = _restore ? UpdatesText.ConfirmRestore
                : !rollback && HotReload.Enabled ? UpdatesText.ConfirmReload : UpdatesText.Confirm;
            GUILayout.Label(strings.Format(prompt, version));
            if (rollback)
            {
                GUILayout.Label(strings.Get(UpdatesText.PinNotice));
            }

            GUILayout.BeginHorizontal();
            bool apply = GUILayout.Button(strings.Get(UpdatesText.Apply));
            bool cancel = GUILayout.Button(strings.Get(UpdatesText.Cancel));
            GUILayout.EndHorizontal();

            if (apply)
            {
                if (_restore)
                {
                    GitHubUpdates.Restore();
                }
                else if (_choice != null)
                {
                    GitHubUpdates.Download(_choice);
                }
            }

            if (apply || cancel)
            {
                _restore = false;
                _choice = null;
            }
        }

        private static void DrawReleaseBrowser(Translations strings)
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(strings.Get(UpdatesText.Check)))
            {
                GitHubUpdates.Check();
            }

            if (GUILayout.Button(strings.Get(_history ? UpdatesText.Hide : UpdatesText.Choose)))
            {
                _history = !_history;
                if (_history && GitHubUpdates.Releases == null)
                {
                    GitHubUpdates.Browse(1);
                }
            }

            GUILayout.EndHorizontal();
            if (_history && GitHubUpdates.Releases != null)
            {
                foreach (GitHubRelease release in GitHubUpdates.Releases)
                {
                    DrawRelease(release, strings);
                }

                DrawPageButtons(strings);
                return;
            }

            GitHubRelease? latest = GitHubUpdates.Latest;
            if (latest != null)
            {
                GUILayout.Label(strings.Format(UpdatesText.Latest, latest.Version));
                if (UpdatePackage.IsNewer(latest.Version, Main.Version))
                {
                    DrawRelease(latest, strings);
                }
            }
        }

        private static void DrawPageButtons(Translations strings)
        {
            GUILayout.BeginHorizontal();
            if (GitHubUpdates.Page > 1 && GUILayout.Button(strings.Get(UpdatesText.Newer)))
            {
                GitHubUpdates.Browse(GitHubUpdates.Page - 1);
            }

            if (GitHubUpdates.More && GUILayout.Button(strings.Get(UpdatesText.Older)))
            {
                GitHubUpdates.Browse(GitHubUpdates.Page + 1);
            }
            GUILayout.EndHorizontal();
        }

        private static void DrawRelease(GitHubRelease release, Translations strings)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(release.Version);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(strings.Get(UpdatesText.Notes)))
            {
                Application.OpenURL(release.PageUrl);
            }
            if (release.Version == Main.Version)
            {
                GUILayout.Label(strings.Get(UpdatesText.Installed));
            }
            else if (!release.CanInstall(Main.Version))
            {
                GUILayout.Label(strings.Get(UpdatesText.Manual));
            }
            else if (GUILayout.Button(strings.Get(UpdatePackage.IsNewer(Main.Version, release.Version)
                ? UpdatesText.Rollback : UpdatesText.Install)))
            {
                _choice = release;
            }
            GUILayout.EndHorizontal();
        }
    }
}
