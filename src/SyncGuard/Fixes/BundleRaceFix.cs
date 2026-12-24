using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Kingmaker.BundlesLoading;
using SyncGuard.Core;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// The game loads an asset bundle either in the background (RequestBundleAsync, used for
    /// scenes and everything they depend on) or at once (RequestBundle, used when a unit is
    /// spawned). BundlesLoadService does not expect the two to meet. In game 1.6.1.514:
    ///
    ///   - RequestBundleAsync registers the bundle as "requested, not there yet" and waits;
    ///   - a RequestBundle for the same bundle in the meantime sees "not there", throws the
    ///     registration away and loads the file a second time. Unity refuses ("can't be
    ///     loaded because another AssetBundle with the same files is already loaded") and
    ///     the request returns nothing;
    ///   - a second RequestBundleAsync in the meantime does the same in the background;
    ///   - the bundle the first request did load ends up registered nowhere, so every later
    ///     request for it fails the same way until the game is restarted.
    ///
    /// When the bundle holds a unit's model, the unit is then not spawned at all
    /// (EntitySpawnController: "Trying to spawn unit without prefab"). Whether the two
    /// requests meet depends on disk and CPU speed, so one player gets the unit and the
    /// other does not: a desync right after a level load, repeated on every visit.
    ///
    /// This fix makes the requests wait for each other:
    ///
    ///   1. RequestBundle for a bundle that is loading in the background finishes that load
    ///      on the spot and uses its result;
    ///   2. RequestBundleAsync for a bundle that is loading in the background waits for it;
    ///   3. if RequestBundle still returns nothing although Unity holds the bundle, the
    ///      loaded bundle is taken into the service's books and returned.
    ///
    /// It only turns a failed load into a successful one, on the machine where the failure
    /// would have happened, so it needs no agreement between players.
    /// </summary>
    internal static class BundleRaceFix
    {
        public const string Id = "load.bundle-race/1";

        private static readonly Dictionary<string, AssetBundleCreateRequest> Loading =
            new Dictionary<string, AssetBundleCreateRequest>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Task<AssetBundle>> LoadingTasks =
            new Dictionary<string, Task<AssetBundle>>(StringComparer.Ordinal);
        private static readonly HashSet<string> SyncFinished =
            new HashSet<string>(StringComparer.Ordinal);

        private static bool _active;
        private static string? _backgroundName;
        private static FieldInfo? _bundlesField;
        private static FieldInfo? _entryBundleField;
        private static FieldInfo? _entryCountField;
        private static MethodInfo? _loadDependencies;

        public static bool Install()
        {
            // private readonly Dictionary<string, BundleData> m_Bundles;  private void LoadDependencies(string bundleName)
            _bundlesField = AccessTools.Field(typeof(BundlesLoadService), "m_Bundles");
            _loadDependencies = AccessTools.Method(typeof(BundlesLoadService), "LoadDependencies", new[] { typeof(string) });
            if (_bundlesField == null || _loadDependencies == null || !typeof(IDictionary).IsAssignableFrom(_bundlesField.FieldType))
            {
                Log.Warn("[" + Id + "] the bundle service looks different in this game version; the fix stays off.");
                return false;
            }

            // private static Task<AssetBundle> WaitForBundleLoadOp(AssetBundleCreateRequest request)
            bool tracked = SafePatcher.Prefix(
                Id,
                AccessTools.Method(typeof(BundlesLoadService), "WaitForBundleLoadOp", new[] { typeof(AssetBundleCreateRequest) }),
                AccessTools.Method(typeof(BundleRaceFix), nameof(BeforeWaitForLoad)));

            // private Task LoadDependenciesAsync(string bundleName)
            bool asyncDeps = tracked && SafePatcher.Prefix(
                Id,
                AccessTools.Method(typeof(BundlesLoadService), "LoadDependenciesAsync", new[] { typeof(string) }),
                AccessTools.Method(typeof(BundleRaceFix), nameof(BeforeLoadDependenciesAsync)));

            // public Task<AssetBundle> RequestBundleAsync(string bundleName)
            bool background = asyncDeps && SafePatcher.PrefixAndPostfix(
                Id,
                AccessTools.Method(typeof(BundlesLoadService), nameof(BundlesLoadService.RequestBundleAsync), new[] { typeof(string) }),
                AccessTools.Method(typeof(BundleRaceFix), nameof(BeforeRequestBundleAsync)),
                AccessTools.Method(typeof(BundleRaceFix), nameof(AfterRequestBundleAsync)));

            // public AssetBundle RequestBundle(string bundleName)
            return background && SafePatcher.PrefixAndPostfix(
                Id,
                AccessTools.Method(typeof(BundlesLoadService), nameof(BundlesLoadService.RequestBundle), new[] { typeof(string) }),
                AccessTools.Method(typeof(BundleRaceFix), nameof(BeforeRequestBundle)),
                AccessTools.Method(typeof(BundleRaceFix), nameof(AfterRequestBundle)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        public static void Reset()
        {
            _active = false;
            _backgroundName = null;
            Loading.Clear();
            LoadingTasks.Clear();
            SyncFinished.Clear();
        }

        // Which bundle the next background load operation belongs to. Kept up to date even while
        // the fix is off, so that a load already under way is known the moment the fix goes on.
        private static bool BeforeRequestBundleAsync(BundlesLoadService __instance, string __0, ref Task<AssetBundle> __result)
        {
            _backgroundName = null;
            if (__0 == null)
            {
                return true;
            }

            if (_active && Loading.TryGetValue(__0, out AssetBundleCreateRequest? first) && first != null)
            {
                LoadingTasks.TryGetValue(__0, out Task<AssetBundle>? firstTask);
                __result = Join(__instance, __0, first, firstTask);
                return false;
            }

            _backgroundName = __0;
            return true;
        }

        private static void AfterRequestBundleAsync(string __0, Task<AssetBundle> __result)
        {
            _backgroundName = null;
            if (__0 != null && __result != null && Loading.ContainsKey(__0) && !LoadingTasks.ContainsKey(__0))
            {
                LoadingTasks[__0] = __result;
            }
        }

        // Called by RequestBundleAsync right after it has started the load, in the same call.
        private static void BeforeWaitForLoad(AssetBundleCreateRequest __0)
        {
            string? name = _backgroundName;
            _backgroundName = null;
            if (name == null || __0 == null)
            {
                return;
            }

            AssetBundleCreateRequest request = __0;
            Loading[name] = request;
            request.completed += _ => OnBackgroundLoadDone(name, request);
        }

        // Runs before the game's own reaction to the finished load (this handler was added first).
        private static void OnBackgroundLoadDone(string name, AssetBundleCreateRequest request)
        {
            try
            {
                if (Loading.TryGetValue(name, out AssetBundleCreateRequest? current) && ReferenceEquals(current, request))
                {
                    Loading.Remove(name);
                }
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not record the finished load of '" + name + "'", e);
            }
        }

        private static async Task<AssetBundle> Join(BundlesLoadService service, string name, AssetBundleCreateRequest first, Task<AssetBundle>? firstTask)
        {
            try
            {
                if (firstTask != null)
                {
                    await firstTask;
                }
                else
                {
                    if (!first.isDone)
                    {
                        var done = new TaskCompletionSource<bool>();
                        first.completed += _ => done.TrySetResult(true);
                        await done.Task;
                    }

                    Adopt(service, name, first.assetBundle, reserveCount: 0);
                }

                Log.Info("[" + Id + "] a second background request for '" + name + "' waited for the first instead of loading the file twice.");
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] waiting for the background load of '" + name + "' failed", e);
            }

            // Forget the finished load before asking again, or the question would come straight back here.
            if (Loading.TryGetValue(name, out AssetBundleCreateRequest? current) && ReferenceEquals(current, first))
            {
                Loading.Remove(name);
            }

            LoadingTasks.Remove(name);

            // Ask again the game's way: it now finds the bundle loaded (with its dependencies) and counts this request.
            return await service.RequestBundleAsync(name);
        }

        private static void BeforeRequestBundle(BundlesLoadService __instance, string __0)
        {
            if (!_active || __0 == null || !Loading.TryGetValue(__0, out AssetBundleCreateRequest? request) || request == null)
            {
                return;
            }

            try
            {
                // Reading the result of a load that is still running makes Unity finish it right here.
                AssetBundle bundle = request.assetBundle;
                Loading.Remove(__0);
                LoadingTasks.Remove(__0);

                // Reserve +1 count for the in-flight RequestBundleAsync so a same-frame UnloadBundle from the
                // synchronous caller cannot drop RequestCount to 0 and destroy the bundle before async resumes.
                if (Adopt(__instance, __0, bundle, reserveCount: 1))
                {
                    SyncFinished.Add(__0);
                    _loadDependencies!.Invoke(__instance, new object[] { __0 });
                    Log.Info("[" + Id + "] '" + __0 + "' was loading in the background when it was needed at once; finished that load instead of loading the file twice.");
                }
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not finish the background load of '" + __0 + "'", e);
            }
        }

        // When RequestBundle already loaded the dependencies and reserved +1 count, skip the duplicate async pass
        // and release the temporary reservation (RequestBundleAsync just did its own RequestCount++).
        private static bool BeforeLoadDependenciesAsync(BundlesLoadService __instance, string __0, ref Task __result)
        {
            if (__0 == null || !SyncFinished.Remove(__0))
            {
                return true;
            }

            try
            {
                object? entry = (_bundlesField!.GetValue(__instance) as IDictionary)?[__0];
                if (entry != null)
                {
                    _entryCountField ??= entry.GetType().GetField("RequestCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (_entryCountField != null && _entryCountField.GetValue(entry) is int count && count > 0)
                    {
                        _entryCountField.SetValue(entry, count - 1);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("[" + Id + "] could not balance count for '" + __0 + "': " + e.Message);
            }

            __result = Task.CompletedTask;
            return false;
        }

        private static void AfterRequestBundle(BundlesLoadService __instance, string __0, ref AssetBundle __result)
        {
            if (!_active || __0 == null || __result != null)
            {
                return;
            }

            // Reached only when the game failed to load a bundle (a dozen times an hour, seen live). Going
            // through everything that is loaded is not free, so it is timed and shows up in the mod's cost.
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (loaded != null && string.Equals(loaded.name, __0, StringComparison.OrdinalIgnoreCase))
                    {
                        Adopt(__instance, __0, loaded, reserveCount: 0);
                        __result = loaded;
                        Log.Info("[" + Id + "] '" + __0 + "' could not be loaded because it already was; handed out the loaded bundle.");
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not look for the loaded bundle '" + __0 + "'", e);
            }
            finally
            {
                Perf.BundleSearch(System.Diagnostics.Stopwatch.GetTimestamp() - started);
            }
        }

        // Writes the bundle into the service's entry for that name, if the entry exists and is empty.
        private static bool Adopt(BundlesLoadService? service, string name, AssetBundle? bundle, int reserveCount)
        {
            if (service == null || bundle == null)
            {
                return false;
            }

            object? entry = (_bundlesField!.GetValue(service) as IDictionary)?[name];
            if (entry == null)
            {
                return false;
            }

            // private class BundleData { public AssetBundle Bundle; public int RequestCount; }
            _entryBundleField ??= entry.GetType().GetField("Bundle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _entryCountField ??= entry.GetType().GetField("RequestCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_entryBundleField == null || !(_entryBundleField.GetValue(entry) as AssetBundle == null))
            {
                return false;
            }

            _entryBundleField.SetValue(entry, bundle);
            if (reserveCount > 0 && _entryCountField != null && _entryCountField.GetValue(entry) is int current)
            {
                _entryCountField.SetValue(entry, current + reserveCount);
            }

            return true;
        }
    }
}
