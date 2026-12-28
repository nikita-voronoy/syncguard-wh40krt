using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Setup;
using UnityEngine;
using UnityEngine.Networking;

namespace SyncGuard.Net
{
    /// <summary>
    /// One plain GET at start-up. Only manual browsing or an authorized upgrade makes another request.
    /// All Unity calls stay on the game thread. Downloads are asynchronous, bounded and disposable.
    /// </summary>
    internal static class GitHubUpdates
    {
        private static readonly RsaPublicKey Key = RsaPublicKey.FromBase64(UpdateKey.Modulus, UpdateKey.Exponent);
        private static UnityWebRequest? _request;
        private static Action<byte[]>? _complete;
        private static Work? _work;
        private static bool _automatic;
        private static bool _downloading;
        private static bool _started;
        private static bool _checked;
        private static float _earliestCheck;

        public static GitHubRelease? Latest { get; private set; }
        public static List<GitHubRelease>? Releases { get; private set; }
        public static int Page { get; private set; }
        public static bool More { get; private set; }
        public static string? Previous { get; private set; }
        public static string? Status { get; private set; }
        public static UpdatePlan? Pending { get; private set; }
        public static string PendingMessage => Pending != null && !Pending.Pin && HotReload.Enabled
            ? UpdatesText.PendingReload : UpdatesText.Pending;
        public static bool Busy => _request != null || _work != null;
        public static bool CanRestore => _started && !Busy && Pending == null;
        public static bool CanRequest => CanRestore && Time.realtimeSinceStartup >= _earliestCheck;
        public static bool AllowPeers => !Main.Settings.LockVersion && Pending == null && !_downloading;

        private static bool AutomaticEnabled => Main.Settings.CheckGitHub && Main.Settings.InstallGitHub;

        public static void Start()
        {
            _started = true;
            Application.quitting += OnQuit;
            try
            {
                string? previous = UpdateBackup.VersionAt(Main.ModPath);
                Previous = previous != Main.Version && Version.TryParse(previous, out _) ? previous : null;
            }
            catch (Exception e)
            {
                Log.Warn("[Update] Cannot read previous version: " + e.Message);
            }
        }

        public static void Stop()
        {
            _started = false;
            Application.quitting -= OnQuit;
            Cancel();
        }

        public static void Cancel()
        {
            Pending = null;
            Status = null;
            _automatic = false;
            _downloading = false;
            _complete = null;
            _work = null; // A worker only writes to its own object. Its result is now unreachable.
            var request = _request;
            _request = null;
            request?.Dispose();
        }

        /// <summary>True after a reload attempt. The caller must stop running the old mod immediately.</summary>
        public static bool Poll()
        {
            if (!_started)
            {
                return false;
            }

            if (_automatic && (!Main.Settings.CheckGitHub
                || ((_downloading || Pending != null) && (!AutomaticEnabled || Main.Settings.LockVersion))))
            {
                Cancel();
            }

            if (Pending != null)
            {
                return TryHotReload();
            }

            PollRequests();
            return false;
        }

        private static bool TryHotReload()
        {
            // Only a verified upgrade can go live. Downgrades and local restores also
            // replace settings and must wait for normal exit, even with reload enabled.
            UpdatePlan? plan = Pending;
            if (plan == null || plan.Pin || SettingsMenu.SaveFailed || !HotReload.Enabled || !HotReload.Ready)
            {
                return false;
            }

            // Consume once before UMM can invoke Stop or a later quit callback.
            Pending = null;
            try
            {
                if (!plan.Apply(Main.ModPath, AutomaticEnabled, Main.Settings.LockVersion))
                {
                    Log.Info("[Update] Skipped GitHub update because the installed version or update preferences changed.");
                    Status = UpdatesText.Skipped;
                    return false;
                }
            }
            catch (Exception e)
            {
                Log.Error("[Update] Could not install the downloaded update", e);
                Status = UpdatesText.InstallFailed;
                HotReload.Notice(L10n.Current.Get(Status));
                return false;
            }

            return HotReload.ReloadInstalled(plan.Version);
        }

        private static void PollRequests()
        {
            if (_work != null)
            {
                Action? finish = _work.Finish;
                if (finish != null)
                {
                    _work = null;
                    _downloading = false;
                    Status = null;
                    finish();
                }
                return;
            }

            if (_request == null)
            {
                if (!_checked && Main.Settings.CheckGitHub && CanRequest && Time.realtimeSinceStartup >= 8f
                    && !GameApi.InRoom && !Rejoin.Reconnecting)
                {
                    Check(automatic: true);
                }
                return;
            }

            if (!_request.isDone)
            {
                return;
            }

            UnityWebRequest request = _request;
            _request = null;
            Action<byte[]> done = _complete!;
            _complete = null;
            try
            {
                if (request.result != UnityWebRequest.Result.Success || request.responseCode != 200)
                {
                    bool limited = request.responseCode == 403 || request.responseCode == 429;
                    int wait = limited ? 60 : 3;
                    if (int.TryParse(request.GetResponseHeader("Retry-After"), out int seconds))
                    {
                        wait = Math.Max(wait, seconds);
                    }
                    _earliestCheck = Time.realtimeSinceStartup + wait;
                    Status = limited ? UpdatesText.Limited : UpdatesText.Failed;
                    Log.Warn("[Update] GitHub request failed (HTTP " + request.responseCode + ").");
                    return;
                }

                done(((BoundedDownload)request.downloadHandler).Bytes());
            }
            catch (Exception e)
            {
                Status = _downloading ? UpdatesText.Invalid : UpdatesText.Failed;
                Log.Warn("[Update] Refused GitHub response: " + e.Message);
            }
            finally
            {
                if (_work == null)
                {
                    _downloading = false;
                }
                request.Dispose();
            }
        }

        public static void Check(bool automatic = false)
        {
            _checked = true;
            Request(GitHubRelease.LatestUrl, GitHubRelease.MaxJsonBytes, automatic, false, GitHubRelease.Latest, latest =>
            {
                Latest = latest;
                if (!SettingsMenu.SaveFailed && Latest.CanAutoInstall(Main.Version, AutomaticEnabled, Main.Settings.LockVersion))
                {
                    Download(Latest, automatic: true);
                }
                else if (UpdatePackage.IsNewer(Latest.Version, Main.Version) && !Main.Settings.LockVersion)
                {
                    HotReload.Notice(L10n.Current.Format(UpdatesText.Available, Latest.Version));
                }
            });
        }

        public static void Browse(int page)
        {
            Request(GitHubRelease.HistoryUrl(page), GitHubRelease.MaxJsonBytes, false, false, data =>
            {
                var list = GitHubRelease.History(data, out bool more);
                return new { List = list, More = more };
            }, history =>
            {
                Releases = history.List;
                More = history.More;
                Page = page;
            });
        }

        public static void Download(GitHubRelease release, bool automatic = false)
        {
            string current = Main.Version;
            Request(release.PackageUrl, release.Size, automatic, true,
                data => UpdatePlan.Download(current, release, data, Key, automatic), plan =>
            {
                Pending = plan;
                HotReload.Notice(L10n.Current.Format(PendingMessage, plan.Version));
            });
        }

        public static void Restore()
        {
            try
            {
                _automatic = false;
                Pending = UpdatePlan.Previous(Main.ModPath, Main.Version);
                Status = null;
            }
            catch (Exception e)
            {
                Status = UpdatesText.BadBackup;
                Log.Warn("[Update] Backup unavailable: " + e.Message);
            }
        }

        private static void Request<T>(string url, int limit, bool automatic, bool package,
            Func<byte[], T> parse, Action<T> publish)
        {
            if (!CanRequest)
            {
                return;
            }

            try
            {
                _automatic = automatic;
                _downloading = package;
                _complete = bytes =>
                {
                    // Deserializing a release history or verifying a signature must not stall a game frame.
                    var work = new Work();
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            T result = parse(bytes);
                            work.Finish = () => publish(result);
                        }
                        catch (Exception e)
                        {
                            work.Finish = () =>
                            {
                                Status = package ? UpdatesText.Invalid : UpdatesText.Failed;
                                Log.Warn("[Update] Refused GitHub response: " + e.Message);
                            };
                        }
                    });
                    _work = work;
                };
                Status = package ? UpdatesText.Downloading : UpdatesText.Checking;
                _request = new UnityWebRequest(url, "GET", new BoundedDownload(limit), null)
                {
                    timeout = 30,
                    redirectLimit = 4
                };
                // Unity supplies the required User-Agent on desktop.
                _request.SendWebRequest();
            }
            catch (Exception e)
            {
                Cancel();
                Status = UpdatesText.Failed;
                Log.Warn("[Update] Could not start a GitHub request: " + e.Message);
            }
        }

        private static void OnQuit()
        {
            try
            {
                // Unity only raises quitting once exit can no longer be cancelled. Never wait for a download.
                if (Pending != null && !SettingsMenu.SaveFailed
                    && Pending.Apply(Main.ModPath, AutomaticEnabled, Main.Settings.LockVersion))
                {
                    Log.Info("[Update] Installed SyncGuard " + Pending.Version + " for next launch.");
                }
            }
            catch (Exception e)
            {
                Log.Error("[Update] Installation failed on exit", e);
            }
            finally
            {
                Stop();
            }
        }

        private sealed class Work
        {
            public volatile Action? Finish;
        }

        // Abort oversized responses even if there is no Content-Length header.
        private sealed class BoundedDownload : DownloadHandlerScript
        {
            private readonly int _limit;
            private readonly MemoryStream _body = new MemoryStream();

            public BoundedDownload(int limit) : base(new byte[64 * 1024])
            {
                _limit = limit;
            }

            protected override bool ReceiveData(byte[] data, int length)
            {
                if (data == null || length < 0 || length > data.Length || length > _limit - _body.Length)
                {
                    return false;
                }

                _body.Write(data, 0, length);
                return true;
            }

            public byte[] Bytes() => _body.ToArray();
        }
    }
}
