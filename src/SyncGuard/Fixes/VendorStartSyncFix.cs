using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Code.UI.MVVM.VM.ServiceWindows.CharacterInfo.Sections.FactionsReputation;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.GameCommands;
using Kingmaker.UI.Common;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// <see cref="FactionVendorInformationVM.StartTrade"/> checks <c>CapitalPartyMode</c> (false in
    /// Footfall Atrium and every non-bridge area) and passes it directly as <c>isSynchronized</c> to
    /// <see cref="GameCommandQueueExtensions.StartTrading"/>. When false, <see cref="StartTradingGameCommand"/>
    /// runs only on the clicking player's machine while subsequent <c>AddCargoToSellGameCommand</c>,
    /// <c>DealSellCargoesGameCommand</c> and <c>EndTradingGameCommand</c> commands are synchronized and
    /// throw <see cref="NullReferenceException"/> on peers whose <c>VendorLogic</c> never began trading.
    ///
    /// While this machine is in a co-op room:
    ///   - <see cref="FactionVendorInformationVM.StartTrade"/> sends <c>StartTrading(Vendor, isSynchronized: true)</c>
    ///     when game/area state and command queue are present (falling back to the original method otherwise so
    ///     missing state is never silently dropped);
    ///   - <see cref="StartTradingGameCommand(MechanicEntity, bool)"/> promotes any <c>isSynchronized == false</c>
    ///     to <c>true</c> so no UI path can start local-only vendor trading.
    ///
    /// Because <see cref="StartTradingGameCommand"/> is serialized with MemoryPack (which writes only
    /// <c>m_Vendor</c> and deserializes on peers via <c>AfterDeserialization</c> with <c>m_IsSynchronized = true</c>),
    /// this repair works unilaterally (<see cref="Fix.Local"/> = true).
    /// </summary>
    internal static class VendorStartSyncFix
    {
        public const string Id = "sync.vendor-start/1";

        private const int LoggedLimit = 5;

        private static bool _active;
        private static int _logged;

        public static bool Install()
        {
            MethodInfo? startTrade = AccessTools.DeclaredMethod(
                typeof(FactionVendorInformationVM),
                nameof(FactionVendorInformationVM.StartTrade),
                Type.EmptyTypes);

            ConstructorInfo? ctor = AccessTools.DeclaredConstructor(
                typeof(StartTradingGameCommand),
                new[] { typeof(MechanicEntity), typeof(bool) });

            bool startTradeOk = SafePatcher.Prefix(
                Id,
                startTrade,
                AccessTools.Method(typeof(VendorStartSyncFix), nameof(BeforeStartTrade)));

            bool ctorOk = SafePatcher.Prefix(
                Id,
                ctor,
                AccessTools.Method(typeof(VendorStartSyncFix), nameof(BeforeStartTradingCtor)));

            return startTradeOk && ctorOk;
        }

        public static void SetActive(bool active)
        {
            if (active && !_active)
            {
                _logged = 0;
            }

            _active = active;
        }

        private static bool BeforeStartTrade(FactionVendorInformationVM? __instance)
        {
            if (!_active || __instance == null || !Game.HasInstance)
            {
                return true;
            }

            Game? game = Game.Instance;
            RuntimeAreaSettings? settings = game?.LoadedAreaState?.Settings;
            GameCommandQueue? queue = game?.GameCommandQueue;
            if (settings == null || queue == null)
            {
                return true;
            }

            bool capitalPartyMode = settings.CapitalPartyMode;
            if (!capitalPartyMode || UINetUtility.IsControlMainCharacterWithWarning())
            {
                queue.StartTrading(__instance.Vendor, isSynchronized: true);
            }

            return false;
        }

        private static void BeforeStartTradingCtor(MechanicEntity? vendor, ref bool isSynchronized)
        {
            if (!_active || isSynchronized)
            {
                return;
            }

            isSynchronized = true;
            if (_logged < LoggedLimit)
            {
                _logged++;
                Log.Info("[" + Id + "] promoted unsynchronized StartTradingGameCommand("
                    + (vendor?.UniqueId ?? "null") + ") to synchronized."
                    + (_logged == LoggedLimit ? " (Further cases in this room are not logged.)" : string.Empty));
            }
        }
    }
}
