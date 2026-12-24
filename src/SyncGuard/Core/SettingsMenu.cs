using System;
using Kingmaker;
using SyncGuard.Diagnostics;
using SyncGuard.Net;
using UnityEngine;
using UnityModManagerNet;
using Warhammer.SpaceCombat.Blueprints;
using static SyncGuard.Core.L10n;

namespace SyncGuard.Core
{
    /// <summary>Drawn inside UMM's own scroll view. Only edit settings between sessions.</summary>
    internal static class SettingsMenu
    {
        private static readonly string[] English = { "Play", "Co-op", "Reports", "Fixes", "Updates" };
        private static readonly string[] RussianTabs = { "Игра", "Кооператив", "Отчёты", "Исправления", "Обновления" };
        private static int _tab;
        private static bool _changed;
        private static bool _saveFailed;

        public static void Bind(UnityModManager.ModEntry entry)
        {
            entry.OnGUI = Draw;
            // UMM calls this before replacing the DLL. A clean panel must not undo
            // changes made on disk by the installer while the game was running.
            entry.OnSaveGUI = mod =>
            {
                if (_saveFailed)
                {
                    SaveChanges(mod);
                }
            };
        }

        public static void ReadOnly(UnityModManager.ModEntry entry)
        {
            entry.OnSaveGUI = null;
            entry.OnGUI = _ => GUILayout.Label(T("Could not read Settings.xml. Check the file and restart.",
                "Ошибка чтения Settings.xml. Проверьте файл и перезапустите игру."));
        }

        public static void SaveChanges(UnityModManager.ModEntry entry)
        {
            try
            {
                Main.Settings.Save(entry);
                _saveFailed = false;
            }
            catch (Exception e)
            {
                _saveFailed = true;
                Log.Error("Could not save Settings.xml", e);
            }
        }

        private static void Draw(UnityModManager.ModEntry entry)
        {
            Settings s = Main.Settings;
            bool locked = GameApi.InRoom || Rejoin.Reconnecting
                || (Game.HasInstance && Game.Instance?.CurrentlyLoadedArea is BlueprintSpaceCombatArea);
            bool enabled = GUI.enabled;
            _changed = false;
            _tab = GUILayout.SelectionGrid(_tab, Russian ? RussianTabs : English, 3);
            GUILayout.Space(6);
            if (locked)
            {
                GUILayout.Label(T("Leave co-op or finish the space battle to change settings.",
                    "Чтобы изменить настройки, выйдите из кооператива или завершите космический бой."));
            }
            else
            {
                GUILayout.Label(T("Changes are saved automatically.", "Изменения сохраняются автоматически."));
            }

            try
            {
                GUI.enabled = enabled && !locked;
                switch (_tab)
                {
                    case 0:
                        Toggle(ref s.Fixes, "Enable gameplay fixes", "Исправления игровой логики");
                        GUILayout.Space(6);
                        GUILayout.BeginVertical(GUI.skin.box);
                        Toggle(ref s.AskSkipSpaceCombat, "Offer to skip space battles", "Предлагать пропуск космических боёв");
                        var wrap = new GUIStyle(GUI.skin.label) { wordWrap = true };
                        GUILayout.Label(T(
                            "We added this option because we couldn't skip space battles in our campaigns.\n"
                            + "Choose Fight or Auto-Victory at the start of each battle. Auto-Victory defeats enemies, "
                            + "repairs damage taken in this fight and keeps rewards. It changes the balance.",
                            "Мы добавили эту опцию, потому что в наших кампаниях нельзя было пропустить космический бой.\n"
                            + "Перед боем можно выбрать обычный бой или автопобеду. Автопобеда уничтожает врагов, "
                            + "устраняет полученные в бою повреждения корабля и сохраняет награды. Это влияет на баланс."), wrap);
                        GUILayout.Label(T("In co-op everyone must enable this option. Only the host chooses.",
                            "В кооперативе опцию должны включить все игроки. Выбор делает только хост."), wrap);
                        if (!s.Fixes)
                        {
                            GUILayout.Label(T("Requires gameplay fixes.", "Требуется включить исправления игровой логики."));
                        }
                        GUILayout.EndVertical();
                        break;
                    case 1:
                        Toggle(ref s.AutoResync, "Automatically reload the host's state after a serious desync",
                            "Автоматически загружать состояние хоста при серьёзном рассинхроне");
                        Toggle(ref s.Rejoin, "Allow clients to reconnect", "Переподключение игроков");
                        Number(ref s.RejoinWaitSeconds, 0, 60, "Host wait time (seconds)", "Ожидание игрока хостом (сек.)");
                        Toggle(ref s.RememberRoles, "Restore character assignments", "Восстанавливать распределение персонажей");
                        Toggle(ref s.FastSaveTransfer, "Transfer only changed save data when supported",
                            "Передавать только изменения сохранения при поддержке всеми игроками");
                        Toggle(ref s.ShareSaves, "Share manual and quick saves with other players",
                            "Передавать ручные и быстрые сохранения другим игрокам");
                        Toggle(ref s.Preflight, "Compare mods and DLC in the lobby", "Сравнивать моды и DLC в лобби");
                        break;
                    case 2:
                        Toggle(ref s.DesyncReports, "Write local desync reports", "Сохранять отчёты о рассинхронизации");
                        Number(ref s.KeepReports, 1, 100, "Reports to keep", "Количество отчётов");
                        Toggle(ref s.StateDump, "Save full state on serious desyncs (large files)", "Полный снимок при серьёзном сбое (большие файлы)");
                        Toggle(ref s.Trace, "Record simulation events", "Вести журнал игровых событий");
                        Toggle(ref s.TraceStacks, "Record event call stacks", "Записывать стеки вызовов");
                        Toggle(ref s.SessionEndReports, "Keep session-end reports", "Отчёты о завершении сессий");
                        Toggle(ref s.Verbose, "Detailed logging", "Подробное журналирование");
                        GUILayout.Space(6);
                        Toggle(ref s.ShareDigests, "Exchange state summaries", "Обмениваться сводками состояния");
                        Toggle(ref s.SendToHost, "Send reports, events and the end of the game log to the host",
                            "Отправлять хосту отчёты, события и конец игрового лога");
                        GUILayout.Label(T("Logs can include player names and local file paths.",
                            "В логах могут встречаться имена игроков и локальные пути."));
                        Toggle(ref s.CollectOnHost, "Collect reports from clients when hosting", "Собирать отчёты клиентов на хосте");
                        break;
                    case 3:
                        DrawFixes(s);
                        break;
                    case 4:
                        Toggle(ref s.HotReload, "Reload changed mod files when safe", "Перезагружать мод после изменения файлов");
                        Toggle(ref s.HotReloadNotice, "Show update notices", "Показывать уведомления об обновлении");
                        Toggle(ref s.ShareUpdates, "Offer signed updates in the lobby", "Предлагать подписанные обновления в лобби");
                        Toggle(ref s.AcceptUpdates, "Accept signed updates from other players", "Принимать подписанные обновления от игроков");
                        GUILayout.Label(T("Receiving updates requires hot reload.", "Для приёма обновлений нужна перезагрузка мода."));
                        break;
                }
            }
            finally
            {
                GUI.enabled = enabled;
            }

            if (_changed)
            {
                SaveChanges(entry);
                Log.Verbose = s.Verbose;
                if (s.Trace && RecorderHooks.Installed == 0)
                {
                    try { RecorderHooks.Install(); }
                    catch (Exception e) { Log.Error("Could not enable event recording", e); }
                }
            }

            if (_saveFailed)
            {
                GUILayout.Label(T("Settings could not be saved. Check the game log.",
                    "Не удалось сохранить настройки. Проверьте журнал игры."));
            }
        }

        private static void Toggle(ref bool value, string en, string ru)
        {
            bool next = GUILayout.Toggle(value, T(en, ru));
            if (GUI.enabled && next != value)
            {
                value = next;
                _changed = true;
            }
        }

        private static void Number(ref int value, int min, int max, string en, string ru)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(T(en, ru));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("−", GUILayout.Width(36)) && value > min)
            {
                value--;
                _changed = true;
            }
            GUILayout.Label(value.ToString(), GUILayout.Width(45));
            if (GUILayout.Button("+", GUILayout.Width(36)) && value < max)
            {
                value++;
                _changed = true;
            }
            GUILayout.EndHorizontal();
        }

        private static void DrawFixes(Settings s)
        {
            GUILayout.Label(T("Shared fixes require support from everyone in the session.",
                "Общие исправления требуют поддержки у всех игроков."));
            Toggle(ref s.FixFrameIsolation, "Frame and UI randomness", "Случайность кадров и интерфейса");
            Toggle(ref s.FixLoadingScreen, "Loading screen randomness", "Случайность экрана загрузки");
            Toggle(ref s.FixVisualStreams, "Visual random streams", "Случайность визуальных эффектов");
            Toggle(ref s.FixMapHighlightHash, "Object highlight state", "Подсветка объектов");
            Toggle(ref s.FixProjectiles, "Starship projectile impacts", "Попадания снарядов по кораблям");
            Toggle(ref s.FixFrustumBounds, "Camera bounds", "Границы камеры");
            Toggle(ref s.FixDeathVisuals, "Death effects", "Эффекты смерти");
            Toggle(ref s.FixAnimationStart, "Animation start", "Начало анимации");
            Toggle(ref s.FixPauseScreen, "Pause during loading", "Пауза при загрузке");
            Toggle(ref s.FixIdleVariants, "Idle animations", "Анимации ожидания");
            Toggle(ref s.FixWeatherFade, "Weather transitions", "Смена погоды");
            Toggle(ref s.FixErrorPath, "Unreachable paths", "Недостижимые точки пути");
            Toggle(ref s.FixVirtualPosition, "Position previews and charge paths", "Предпросмотр позиций и пути рывка");
            Toggle(ref s.FixAreaTransition, "Area transitions and elevators", "Переходы и лифты");
            Toggle(ref s.FixEntityReveal, "Object visibility", "Видимость объектов");
            Toggle(ref s.FixAreaEffectPattern, "Area effects and cover", "Зоны действия и укрытия");
            GUILayout.Space(6);
            GUILayout.Label(T("Local fixes", "Локальные исправления"));
            Toggle(ref s.FixBundleRace, "Model loading", "Загрузка моделей");
            Toggle(ref s.FixRespec, "Character retraining", "Переобучение персонажей");
            Toggle(ref s.FixPreviewLeak, "Preview isolation", "Изоляция предпросмотра");
            Toggle(ref s.FixHitPolicy, "Restore standard hit rolls", "Стандартные броски на попадание");
            Toggle(ref s.FixStatOverride, "Restore standard stat calculation", "Стандартный расчёт характеристик");
            Toggle(ref s.FixShipWeaponSlot, "Switching ship weapons", "Переключение орудий корабля");
            Toggle(ref s.FixPauseRotate, "Rotation while paused", "Повороты на паузе");
            Toggle(ref s.FixConditionOverride, "Restore standard condition checks", "Стандартные проверки условий");
            Toggle(ref s.FixMovementOverride, "Restore standard movement speed", "Стандартная скорость передвижения");
            Toggle(ref s.FixAnimationExit, "Animation interruption", "Прерывание анимаций");
            Toggle(ref s.FixVendorStart, "Starting trade", "Начало торговли");
        }
    }
}
