using System;
using System.Collections.Generic;
using System.Linq;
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
        private static int _resummonDelayMs = 0;
        private static List<Item> _delayedResummonItems = null;
        private static long _delayedOriginalMaxOrder = long.MaxValue;
        private static bool _delayedAwaitingSummon = false;
        private static int _delayedResummonIndex = 0;
        private static int _delayedResummonTicksRemaining = 0;
        private const bool ForcePreferOldestReplacement = false;

        public void Initialize(ModContext context)
        {
            _context = context;
            _log = context.Logger;
            _config = context.GetConfig<SummonControlConfig>();
            LoadConfig();

            context.RegisterKeybind("unsummon-all", "Unsummon All Minions", "Store and unsummon all active minions", "OemOpenBrackets", OnUnsummonAllPressed);
            context.RegisterKeybind("restore-minions", "Restore Minions", "Restore the last saved minion lineup", "OemCloseBrackets", OnRestorePressed);
            context.RegisterKeybind("resummon-all", "Resummon All Minions", "Cast all summon items from inventory", "OemPipe", OnResummonAllPressed);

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
            _delayedResummonItems = null;
            _delayedOriginalMaxOrder = long.MaxValue;
            _delayedAwaitingSummon = false;
            _delayedResummonIndex = 0;
            _delayedResummonTicksRemaining = 0;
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
            _delayedResummonItems = null;
            _delayedOriginalMaxOrder = long.MaxValue;
            _delayedAwaitingSummon = false;
            _delayedResummonIndex = 0;
            _delayedResummonTicksRemaining = 0;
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
            _resummonDelayMs = _config?.ResummonDelayMs ?? 0;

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

            // Handle delayed resummoning
            if (_delayedResummonItems != null && _delayedResummonItems.Count > 0)
            {
                _delayedResummonTicksRemaining--;
                if (_delayedResummonTicksRemaining <= 0)
                {
                    int step = _delayedResummonIndex + 1;
                    int totalSteps = _delayedResummonItems.Count;
                    int trackedBefore = SummonTracker.CountTrackedMinions(player);
                    float slotsBefore = player.slotsMinions;

                    if (!_delayedAwaitingSummon)
                    {
                        // Phase 1: unsummon oldest original minion.
                        if (!SummonTracker.UnsummonOldestUpToOrder(
                            player,
                            _delayedOriginalMaxOrder,
                            out ActiveSummonInfo removedInfo,
                            out bool killedProjectile,
                            out int eligibleCount))
                        {
                            _log.Warn($"SummonControl: delayed step {step}/{totalSteps} unsummon stopped - no eligible original minion (trackedBefore={trackedBefore}, slotsBefore={slotsBefore:0.00}, orderCutoff={_delayedOriginalMaxOrder})");
                            _delayedResummonItems = null;
                            _delayedOriginalMaxOrder = long.MaxValue;
                            _delayedAwaitingSummon = false;
                            _delayedResummonIndex = 0;
                            ShowMessage("Stopped delayed resummon: no original minion to replace.", 255, 200, 120);
                            return;
                        }

                        int trackedAfterUnsummon = SummonTracker.CountTrackedMinions(player);
                        float slotsAfterUnsummon = player.slotsMinions;
                        _log.Info($"SummonControl: delayed step {step}/{totalSteps} unsummon - idx={removedInfo.ProjectileIndex}, projType={removedInfo.ProjectileType}, order={removedInfo.Order}, killed={killedProjectile}, eligibleBefore={eligibleCount}, tracked={trackedBefore}->{trackedAfterUnsummon}, slots={slotsBefore:0.00}->{slotsAfterUnsummon:0.00}, orderCutoff={_delayedOriginalMaxOrder}");

                        _delayedAwaitingSummon = true;
                    }
                    else
                    {
                        // Phase 2: summon queued minion after an unsummon has already happened.
                        Item item = _delayedResummonItems[_delayedResummonIndex];

                        if (SummonPatches.TryReplaySummon(player, item, out string failureReason))
                        {
                            int trackedAfter = SummonTracker.CountTrackedMinions(player);
                            float slotsAfter = player.slotsMinions;
                            _log.Info($"SummonControl: delayed step {step}/{totalSteps} summon success - castItem={item.type}, tracked={trackedBefore}->{trackedAfter}, slots={slotsBefore:0.00}->{slotsAfter:0.00}, orderCutoff={_delayedOriginalMaxOrder}");
                        }
                        else
                        {
                            int trackedAfter = SummonTracker.CountTrackedMinions(player);
                            float slotsAfter = player.slotsMinions;
                            _log.Warn($"SummonControl: delayed step {step}/{totalSteps} summon failed - castItem={item.type}, reason={failureReason}, tracked={trackedBefore}->{trackedAfter}, slots={slotsBefore:0.00}->{slotsAfter:0.00}, orderCutoff={_delayedOriginalMaxOrder}");
                        }

                        _delayedAwaitingSummon = false;
                        _delayedResummonIndex++;

                        if (_delayedResummonIndex >= _delayedResummonItems.Count)
                        {
                            // Finished resummoning
                            _delayedResummonItems = null;
                            _delayedOriginalMaxOrder = long.MaxValue;
                            _delayedAwaitingSummon = false;
                            ShowMessage($"Finished resummoning {_delayedResummonIndex} minions.", 120, 220, 120);
                            return;
                        }
                    }

                    // Reset timer for next phase (unsummon or summon).
                    _delayedResummonTicksRemaining = (int)(_resummonDelayMs / (1000f / 60f));
                }
            }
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

        private static void OnResummonAllPressed()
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

            // Capture the current lineup of minions using the helper
            var snapshot = SummonTracker.CreateSnapshot(player);
            if (snapshot.Count == 0)
            {
                ShowMessage("No active minions to resummon.", 180, 180, 180);
                return;
            }

            List<Item> itemsToCast = new List<Item>();
            foreach (var summon in snapshot)
            {
                int castCount = GetPlannedCastCount(summon);
                Item item = FindSummonItem(player, summon.SourceItemType, summon.ProjectileType);
                if (item != null)
                {
                    for (int i = 0; i < castCount; i++)
                    {
                        itemsToCast.Add(item);
                    }
                }
            }

            if (itemsToCast.Count == 0)
            {
                ShowMessage("No matching summon items in inventory.", 180, 180, 180);
                return;
            }

            _log.Info($"SummonControl: attempting to resummon {itemsToCast.Count} minions");

            if (_resummonDelayMs <= 0)
            {
                // Clear current minions first to ensure the new summons replace them correctly for instant mode
                SummonTracker.UnsummonAll(player);

                // Instant resummon
                int totalRestored = 0;
                foreach (Item item in itemsToCast)
                {
                    if (SummonPatches.TryReplaySummon(player, item, out string failureReason))
                    {
                        totalRestored++;
                    }
                    else
                    {
                        _log.Warn($"SummonControl: resummon failed for item {item.type}: {failureReason}");
                    }
                }

                if (totalRestored > 0)
                {
                    ShowMessage($"Resummoned {totalRestored} minions.", 120, 220, 120);
                }
                else
                {
                    ShowMessage("Failed to resummon any minions.", 255, 120, 120);
                }
            }
            else
            {
                // Delayed resummon - will unsummon incrementally in OnPostUpdate
                long originalMaxOrder = snapshot.Max(s => s.Order);
                StartDelayedResummon(player, itemsToCast, originalMaxOrder);
                ShowMessage($"Resummoning {itemsToCast.Count} minions with {_resummonDelayMs}ms delay...", 120, 220, 120);
            }
        }

        private static void StartDelayedResummon(Player player, List<Item> itemsToCast, long originalMaxOrder)
        {
            _delayedResummonItems = new List<Item>(itemsToCast);
            _delayedOriginalMaxOrder = originalMaxOrder;
            _delayedAwaitingSummon = false;
            _delayedResummonIndex = 0;
            _delayedResummonTicksRemaining = (int)(_resummonDelayMs / (1000f / 60f)); // Convert ms to ticks (60 FPS)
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