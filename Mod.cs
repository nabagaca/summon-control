using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Terraria;
using Terraria.ID;
using TerrariaModder.Core;
using TerrariaModder.Core.Events;
using TerrariaModder.Core.Logging;

namespace SummonControl
{
    public class Mod : IMod, IModLifecycle
    {
        public string Id => "summon-control";
        public string Name => "Summon Control";
        public string Version => "0.1.0";

        private static ILogger _log;
        private static ModContext _context;
        private static SummonControlConfig _config;
        private static Harmony _harmony;
        private static Timer _patchTimer;

        private static bool _enabled = true;
        private static bool _showMessages = true;
        private const bool ForcePreferOldestReplacement = false;

        public void Initialize(ModContext context)
        {
            _context = context;
            _log = context.Logger;
            _config = context.GetConfig<SummonControlConfig>();
            LoadConfig();

            context.RegisterKeybind("unsummon-all", "Unsummon All Minions", "Store and unsummon all active minions", "OemOpenBrackets", OnUnsummonAllPressed);
            context.RegisterKeybind("restore-minions", "Restore Minions", "Restore the last saved minion lineup", "OemCloseBrackets", OnRestorePressed);

            if (context.IsServer)
            {
                _log.Info("SummonControl: dedicated server detected, skipping client initialization");
                return;
            }

            _harmony = new Harmony("com.terrariamodder.summoncontrol");
            _patchTimer = new Timer(ApplyPatches, null, 5000, Timeout.Infinite);

            FrameEvents.OnPostUpdate += OnPostUpdate;
            _log.Info("Summon Control initialized");
        }

        public void OnContentReady(ModContext context)
        {
        }

        public void OnWorldLoad()
        {
            SummonTracker.Reset();
        }

        public void OnWorldUnload()
        {
            SummonTracker.Reset();
        }

        public void OnConfigChanged()
        {
            LoadConfig();
            _log.Info($"Summon Control config reloaded - Enabled: {_enabled}");
        }

        public void Unload()
        {
            FrameEvents.OnPostUpdate -= OnPostUpdate;
            _patchTimer?.Dispose();
            _harmony?.UnpatchAll("com.terrariamodder.summoncontrol");
            SummonTracker.Reset();
            _patchTimer = null;
            _log?.Info("Summon Control unloaded");
        }

        private static void ApplyPatches(object state)
        {
            try
            {
                if (!SummonPatches.Initialize(_log))
                {
                    _log.Error("SummonControl: reflection initialization failed, patches skipped");
                    return;
                }

                int patchCount = SummonPatches.ApplyPatches(_harmony);
                _log.Info($"SummonControl: applied {patchCount} patches");
            }
            catch (Exception ex)
            {
                _log.Error($"SummonControl patch error: {ex}");
            }
        }

        private static void LoadConfig()
        {
            _enabled = _config?.Enabled ?? true;
            _showMessages = _config?.ShowMessages ?? true;

            SummonPatches.Enabled = _enabled;
            SummonPatches.PreferOldestReplacement = ForcePreferOldestReplacement;
            SummonPatches.DebugLogging = _config?.DebugLogging ?? false;

            if (_config?.DebugLogging == true)
            {
                _log.MinLevel = LogLevel.Debug;
            }
        }

        private static void OnPostUpdate()
        {
            if (!_enabled || Main.gameMenu || Main.myPlayer < 0 || Main.myPlayer >= Main.maxPlayers)
            {
                return;
            }

            Player player = Main.player[Main.myPlayer];
            if (player == null || !player.active)
            {
                return;
            }

            SummonTracker.AdvanceFrame();
            SummonTracker.ScanPlayer(player);
        }

        private static void OnUnsummonAllPressed()
        {
            if (!_enabled)
            {
                return;
            }

            Player player = GetLocalPlayer();
            if (player == null)
            {
                return;
            }

            int removed = SummonTracker.UnsummonAll(player);
            if (removed <= 0)
            {
                ShowMessage("No minions to unsummon.", 180, 180, 180);
                return;
            }

            _log.Info($"SummonControl: saved and unsummoned {removed} minions");
            ShowMessage($"Unsummoned {removed} minions.", 255, 200, 120);
        }

        private static void OnRestorePressed()
        {
            if (!_enabled)
            {
                return;
            }

            Player player = GetLocalPlayer();
            if (player == null)
            {
                return;
            }

            if (!SummonTracker.HasSavedLoadout(player.whoAmI))
            {
                ShowMessage("No saved minion lineup.", 180, 180, 180);
                return;
            }

            RestoreResult result = RestoreSavedLoadout(player);
            _log.Info($"SummonControl: restore requested {result.Requested}, restored {result.Restored}, missing items {result.MissingItems}, mana failures {result.ManaFailures}, failures {result.Failed}");

            if (result.Restored > 0 && result.Failed == 0 && result.MissingItems == 0 && result.ManaFailures == 0)
            {
                ShowMessage($"Restored {result.Restored} minions.", 120, 220, 120);
                return;
            }

            string message = $"Restored {result.Restored}/{result.Requested} minions";
            if (result.MissingItems > 0)
            {
                message += $", missing items: {result.MissingItems}";
            }
            if (result.ManaFailures > 0)
            {
                message += $", mana failures: {result.ManaFailures}";
            }
            if (result.Failed > 0)
            {
                message += $", other failures: {result.Failed}";
            }

            ShowMessage(message + ".", 255, 200, 120);
        }

        private static RestoreResult RestoreSavedLoadout(Player player)
        {
            RestoreResult result = new RestoreResult();
            var saved = SummonTracker.GetSavedLoadout(player.whoAmI);
            int totalRequested = 0;
            for (int i = 0; i < saved.Count; i++)
            {
                totalRequested += GetPlannedCastCount(saved[i]);
            }

            result.Requested = totalRequested;

            for (int i = 0; i < saved.Count; i++)
            {
                SavedSummonInfo summon = saved[i];
                int castsToReplay = GetPlannedCastCount(summon);
                Item item = FindSummonItem(player, summon.SourceItemType, summon.ProjectileType);
                if (item == null)
                {
                    result.MissingItems += castsToReplay;
                    continue;
                }

                for (int cast = 0; cast < castsToReplay; cast++)
                {
                    if (!SummonPatches.TryReplaySummon(player, item, out string failureReason))
                    {
                        if (string.Equals(failureReason, "not enough mana", StringComparison.OrdinalIgnoreCase))
                        {
                            // Mana is spent immediately per cast; once this fails, remaining casts in this stack will fail too.
                            result.ManaFailures += (castsToReplay - cast);
                            if (!string.IsNullOrWhiteSpace(failureReason))
                            {
                                _log.Warn($"SummonControl: restore failed for summon {summon.ProjectileType} via item {summon.SourceItemType}: {failureReason}");
                            }

                            break;
                        }

                        if (string.Equals(failureReason, "missing item", StringComparison.OrdinalIgnoreCase))
                        {
                            result.MissingItems++;
                        }
                        else
                        {
                            result.Failed++;
                        }

                        if (!string.IsNullOrWhiteSpace(failureReason))
                        {
                            _log.Warn($"SummonControl: restore failed for summon {summon.ProjectileType} via item {summon.SourceItemType}: {failureReason}");
                        }

                        continue;
                    }

                    result.Restored++;
                }
            }

            return result;
        }

        private static int GetPlannedCastCount(SavedSummonInfo summon)
        {
            if (summon == null || summon.SourceItemType <= 0 || summon.MinionSlots <= 0f)
            {
                return 1;
            }

            float requiredSlots = ItemID.Sets.StaffMinionSlotsRequired[summon.SourceItemType];
            if (requiredSlots <= 0f)
            {
                return 1;
            }

            int planned = (int)Math.Round(summon.MinionSlots / requiredSlots, MidpointRounding.AwayFromZero);
            return planned > 1 ? planned : 1;
        }

        private static Item FindSummonItem(Player player, int sourceItemType, int projectileType)
        {
            Item fallback = null;
            for (int i = 0; i < player.inventory.Length; i++)
            {
                Item item = player.inventory[i];
                if (item == null || item.type <= 0 || item.stack <= 0 || !item.summon)
                {
                    continue;
                }

                if (sourceItemType > 0 && item.type == sourceItemType)
                {
                    return item;
                }

                if (fallback == null && item.shoot == projectileType)
                {
                    fallback = item;
                }
            }

            return fallback;
        }

        private static Player GetLocalPlayer()
        {
            if (Main.gameMenu || Main.myPlayer < 0 || Main.myPlayer >= Main.maxPlayers)
            {
                return null;
            }

            Player player = Main.player[Main.myPlayer];
            if (player == null || !player.active || player.dead)
            {
                return null;
            }

            return player;
        }

        private static void ShowMessage(string message, byte r, byte g, byte b)
        {
            if (!_showMessages)
            {
                return;
            }

            try
            {
                Main.NewText($"[SummonControl] {message}", r, g, b);
            }
            catch
            {
            }
        }
    }
}