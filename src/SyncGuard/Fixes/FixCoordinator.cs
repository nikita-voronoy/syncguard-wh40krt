using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Kingmaker;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Networking;
using Kingmaker.Networking.NetGameFsm;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Net;
using UnityModManagerNet;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// In 1.7.2.2549 LoadSave carries no game payload. Its sender may be a client.
    /// UploadSave waits for every receiver's RequestSave. Validate before that request
    /// and apply at LoadGameLocal, after a successful transfer on either path.
    /// </summary>
    internal static class FixCoordinator
    {
        private const string Id = FixSchedule.Capability;

        // UMM can replace the assembly in the same lobby, with the same actor number.
        // Its reload code restores annotated public static fields by name before Poll.
        [SaveOnReload]
        public static int LastSequence;

        private static FixSchedule _schedule = new FixSchedule();

        public static bool Installed { get; private set; }

        public static void Install()
        {
            if (Installed)
            {
                return;
            }

            if (typeof(Game).Module.ModuleVersionId != new Guid("fbec8826-6309-47cd-b032-e97bcf69ae4a"))
            {
                Log.Warn("[Fixes] Unreviewed game module. Shared fixes will stay off.");
                return;
            }

            _schedule = new FixSchedule(LastSequence);
            Installed = SafePatcher.Prefix(Id,
                AccessTools.Method(typeof(MessageNetManager), nameof(MessageNetManager.OnMessage),
                    new[] { typeof(byte), typeof(int), typeof(ReadOnlySpan<byte>) }),
                AccessTools.Method(typeof(FixCoordinator), nameof(BeforeMessage)))
                && SafePatcher.Prefix(Id,
                    AccessTools.Method(typeof(SaveNetManager), nameof(SaveNetManager.DownloadSave),
                        new[] { typeof(PhotonActorNumber), typeof(CancellationToken) }),
                    AccessTools.Method(typeof(FixCoordinator), nameof(BeforeDownload)))
                && SafePatcher.Prefix(Id,
                    AccessTools.Method(typeof(Game), nameof(Game.LoadGameLocal), new[] { typeof(SaveInfo), typeof(Action) }),
                    AccessTools.Method(typeof(FixCoordinator), nameof(BeforeLoad)))
                && SafePatcher.PrefixAndPostfix(Id,
                    AccessTools.Method(typeof(PhotonManager), nameof(PhotonManager.SendMessageToOthers),
                        new[] { typeof(byte), typeof(byte[]), typeof(int), typeof(int) }),
                    AccessTools.Method(typeof(FixCoordinator), nameof(BeforeBroadcast)),
                    AccessTools.Method(typeof(FixCoordinator), nameof(AfterBroadcast)));

            if (!Installed)
            {
                Log.Warn("[Fixes] The save transfer hooks are unavailable. Shared fixes will stay off.");
            }
        }

        public static void Uninstall()
        {
            Installed = false;
            Reset();
        }

        public static void Reset()
        {
            _schedule.Reset();
            FixRegistry.Unlatch();
        }

        public static void Cancel() => _schedule.Cancel();

        private static int[] Participants(List<PeerCaps?>? caps)
        {
            // Use the same Photon roster as CloseRoom, including Rejoin's filtering of
            // inactive slots. A newly connected player may not yet have a PlayerInfo.
            var actors = new List<int>();
            PhotonManager photon = PhotonManager.Instance;
            foreach (var player in photon.GetActorNumbersAtStart() ?? Array.Empty<PhotonActorNumber>())
            {
                if (!player.IsValid)
                {
                    continue; // The game prepends PhotonActorNumber.Invalid.
                }

                int actor = player.ActorNumber;
                actors.Add(actor);
                if (caps != null)
                {
                    caps.Add(actor == photon.LocalClientId ? PeerRegistry.Local : PeerRegistry.ReadCurrent(actor));
                }
            }
            return actors.ToArray();
        }

        private static bool BeforeBroadcast(byte __0, ref byte[]? __1, ref int __2, ref int __3,
            ref bool __result, out bool __state)
        {
            __state = false;
            if (__0 != MessageNetManager.PacketType.LoadSave || !Installed || !PhotonManager.Save.InProcess)
            {
                return true;
            }
            try
            {
                // Never replace data put there by another mod.
                if (__3 != 0)
                {
                    Log.Warn("[Fixes] Another patch has filled LoadSave. Cancelling this conflicting transfer.");
                    _schedule.Cancel();
                    __result = false;
                    return false;
                }

                var caps = new List<PeerCaps?>();
                int[] actors = Participants(caps);
                int local = PhotonManager.Instance.LocalClientId;
                var packet = _schedule.PrepareUpload(local, actors, caps, FixRegistry.Offered());
                LastSequence = _schedule.LastSequence;
                SaveTransfer.PrepareUpload(local, actors, caps);
                __state = true;
                if (packet.Length > 0)
                {
                    __1 = packet;
                    __2 = 0;
                    __3 = packet.Length;
                }
                else
                {
                    Log.Info("[Fixes] No common load protocol. Shared fixes off for this load.");
                }
                return true;
            }
            catch (Exception e)
            {
                _schedule.Cancel();
                Log.Error("[Fixes] Cannot prepare the load decision", e);
                __result = false; // UploadSave raises its normal SendMessageFailException.
                return false;
            }
        }

        private static void AfterBroadcast(bool __result, bool __state)
        {
            if (__state)
            {
                _schedule.Sent(__result);
            }
        }

        private static void BeforeMessage(byte __0, int __1, ReadOnlySpan<byte> __2)
        {
            if (__0 == MessageNetManager.PacketType.LoadSave && Installed)
            {
                _schedule.Observe(__1, __2);
            }
        }

        private static bool BeforeDownload(SaveNetManager __instance, PhotonActorNumber __0,
            ref Task<SaveNetManager.SaveReceiveData> __result)
        {
            if (!Installed || __instance.InProcess)
            {
                return true;
            }

            try
            {
                if (_schedule.BeginDownload(__0.ActorNumber, Participants(null), FixRegistry.Offered()))
                {
                    return true;
                }
            }
            catch (Exception e)
            {
                Log.Error("[Fixes] Could not validate the save sender", e);
            }

            Log.Warn("[Fixes] Missing or incompatible decision from the save sender. Load cancelled.");
            __result = Task.FromException<SaveNetManager.SaveReceiveData>(
                new SendMessageFailException("SyncGuard could not validate the save sender's fix list."));
            return false;
        }

        private static void BeforeLoad()
        {
            if (!Installed || !GameApi.InRoom)
            {
                return;
            }
            NetGame.State state = GameApi.NetState;
            if (state == NetGame.State.UploadSaveAndStartLoading || state == NetGame.State.DownloadSaveAndLoading)
            {
                List<string>? fixes = _schedule.Commit();
                if (fixes == null)
                {
                    throw new SendMessageFailException("SyncGuard has no decision for this save transfer.");
                }
                FixRegistry.Latch(fixes);
            }
        }
    }
}
