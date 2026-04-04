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
        private static bool _debugLogging = false;
        private static int _resummonDelayMs = 0;
        private static List<Item> _pendingInstantResummonItems = null;
        private static int _pendingInstantResummonTicksRemaining = 0;
        private static bool _pendingInstantWaitingForClear = false;
        private static int _pendingInstantClearWaitedTicks = 0;
        private static int _pendingInstantReplayIndex = 0;
        private static int _pendingInstantRestoredCount = 0;
        private const int PendingInstantMaxClearWaitTicks = 30;
        private static List<Item> _delayedResummonItems = null;
        private static long _delayedOriginalMaxOrder = long.MaxValue;
        private static bool _delayedAwaitingSummon = false;
        private static int _delayedStepTicks = 1;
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
            context.RegisterKeybind("resummon-oldest", "Resummon Oldest Minion", "Unsummon and immediately recast your oldest tracked minion", "OemQuotes", OnResummonOldestPressed);
            context.RegisterKeybind("summon-best-max", "Summon Best Item to Max", "Unsummon and fill minion slots with your highest-damage summon item", "OemSemicolon", OnSummonBestMaxPressed);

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
            _pendingInstantResummonItems = null;
            _pendingInstantResummonTicksRemaining = 0;
            _pendingInstantWaitingForClear = false;
            _pendingInstantClearWaitedTicks = 0;
            _pendingInstantReplayIndex = 0;
            _pendingInstantRestoredCount = 0;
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
            _pendingInstantResummonItems = null;
            _pendingInstantResummonTicksRemaining = 0;
            _pendingInstantWaitingForClear = false;
            _pendingInstantClearWaitedTicks = 0;
            _pendingInstantReplayIndex = 0;
            _pendingInstantRestoredCount = 0;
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
            _debugLogging = _config?.DebugLogging ?? false;
            _resummonDelayMs = _config?.ResummonDelayMs ?? 0;

            SummonPatches.Enabled = _enabled;
            SummonPatches.PreferOldestReplacement = ForcePreferOldestReplacement;
            SummonPatches.DebugLogging = _debugLogging;

            if (_debugLogging)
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

            // Handle instant resummon replay (scheduled one tick after unsummon-all).
            if (_pendingInstantResummonItems != null && _pendingInstantResummonItems.Count > 0)
            {
                _pendingInstantResummonTicksRemaining--;
                if (_pendingInstantResummonTicksRemaining <= 0)
                {
                    if (_pendingInstantWaitingForClear)
                    {
                        int trackedRemaining = SummonTracker.CountTrackedMinions(player);
                        bool fullyCleared = trackedRemaining <= 0 && player.slotsMinions <= 0.01f;
                        if (!fullyCleared && _pendingInstantClearWaitedTicks < PendingInstantMaxClearWaitTicks)
                        {
                            _pendingInstantClearWaitedTicks++;
                            _pendingInstantResummonTicksRemaining = 1;

                            if (_debugLogging)
                            {
                                _log.Debug($"SummonControl: instant replay waiting for clear - tick={_pendingInstantClearWaitedTicks}/{PendingInstantMaxClearWaitTicks}, trackedRemaining={trackedRemaining}, slotsRemaining={player.slotsMinions:0.00}");
                            }

                            return;
                        }

                        if (!fullyCleared)
                        {
                            _log.Warn($"SummonControl: instant replay proceeding before full clear - trackedRemaining={trackedRemaining}, slotsRemaining={player.slotsMinions:0.00}, waitedTicks={_pendingInstantClearWaitedTicks}");
                        }

                        _pendingInstantWaitingForClear = false;
                    }

                    Item itemToCast = _pendingInstantResummonItems[_pendingInstantReplayIndex];
                    if (SummonPatches.TryReplaySummon(player, itemToCast, out string instantFailureReason))
                    {
                        _pendingInstantRestoredCount++;
                    }
                    else
                    {
                        _log.Warn($"SummonControl: instant resummon failed for item {itemToCast.type}: {instantFailureReason}");
                    }

                    _pendingInstantReplayIndex++;

                    if (_pendingInstantReplayIndex >= _pendingInstantResummonItems.Count)
                    {
                        if (_pendingInstantRestoredCount > 0)
                        {
                            ShowMessage($"Resummoned {_pendingInstantRestoredCount} minions.", 120, 220, 120);
                        }
                        else
                        {
                            ShowMessage("Failed to resummon any minions.", 255, 120, 120);
                        }

                        if (_debugLogging)
                        {
                            _log.Debug($"SummonControl: instant replay complete - requested={_pendingInstantResummonItems.Count}, restored={_pendingInstantRestoredCount}");
                        }

                        _pendingInstantResummonItems = null;
                        _pendingInstantResummonTicksRemaining = 0;
                        _pendingInstantWaitingForClear = false;
                        _pendingInstantClearWaitedTicks = 0;
                        _pendingInstantReplayIndex = 0;
                        _pendingInstantRestoredCount = 0;
                    }
                    else
                    {
                        _pendingInstantResummonTicksRemaining = 1;
                    }
                }
            }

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
                        if (_debugLogging)
                        {
                            _log.Debug($"SummonControl: delayed step {step}/{totalSteps} unsummon - idx={removedInfo.ProjectileIndex}, projType={removedInfo.ProjectileType}, order={removedInfo.Order}, killed={killedProjectile}, eligibleBefore={eligibleCount}, tracked={trackedBefore}->{trackedAfterUnsummon}, slots={slotsBefore:0.00}->{slotsAfterUnsummon:0.00}, orderCutoff={_delayedOriginalMaxOrder}");
                        }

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
                            if (_debugLogging)
                            {
                                _log.Debug($"SummonControl: delayed step {step}/{totalSteps} summon success - castItem={item.type}, tracked={trackedBefore}->{trackedAfter}, slots={slotsBefore:0.00}->{slotsAfter:0.00}, orderCutoff={_delayedOriginalMaxOrder}");
                            }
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
                    _delayedResummonTicksRemaining = _delayedStepTicks;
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

            if (_debugLogging)
            {
                _log.Debug($"SummonControl: attempting to resummon {itemsToCast.Count} minions");
            }

            if (_resummonDelayMs <= 0)
            {
                int removed = SummonTracker.UnsummonAll(player);
                _pendingInstantResummonItems = new List<Item>(itemsToCast);
                _pendingInstantResummonTicksRemaining = 1;
                _pendingInstantWaitingForClear = true;
                _pendingInstantClearWaitedTicks = 0;
                _pendingInstantReplayIndex = 0;
                _pendingInstantRestoredCount = 0;

                // Clear any delayed run so instant mode is deterministic.
                _delayedResummonItems = null;
                _delayedOriginalMaxOrder = long.MaxValue;
                _delayedAwaitingSummon = false;
                _delayedResummonIndex = 0;
                _delayedResummonTicksRemaining = 0;

                if (_debugLogging)
                {
                    _log.Debug($"SummonControl: instant pipeline scheduled - removed={removed}, queued={_pendingInstantResummonItems.Count}");
                }

                ShowMessage($"Resummoning {itemsToCast.Count} minions in fast mode...", 120, 220, 120);
            }
            else
            {
                // Clear any pending instant run before starting delayed mode.
                _pendingInstantResummonItems = null;
                _pendingInstantResummonTicksRemaining = 0;
                _pendingInstantWaitingForClear = false;
                _pendingInstantClearWaitedTicks = 0;
                _pendingInstantReplayIndex = 0;
                _pendingInstantRestoredCount = 0;

                int stepTicks = GetResummonStepTicks();
                long originalMaxOrder = snapshot.Max(s => s.Order);
                StartDelayedResummon(player, itemsToCast, originalMaxOrder, stepTicks);
                ShowMessage($"Resummoning {itemsToCast.Count} minions with {_resummonDelayMs}ms delay...", 120, 220, 120);
            }
        }

        private static void OnResummonOldestPressed()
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

            var snapshot = SummonTracker.CreateSnapshot(player);
            SavedSummonInfo oldest = snapshot.FirstOrDefault();
            if (oldest == null)
            {
                ShowMessage("No active minions to resummon.", 180, 180, 180);
                return;
            }

            Item item = FindSummonItem(player, oldest.SourceItemType, oldest.ProjectileType);
            if (item == null)
            {
                ShowMessage("No matching summon item in inventory for oldest minion.", 180, 180, 180);
                return;
            }

            // Stop queued multi-resummon runs so this hotkey action is deterministic.
            _pendingInstantResummonItems = null;
            _pendingInstantResummonTicksRemaining = 0;
            _pendingInstantWaitingForClear = false;
            _pendingInstantClearWaitedTicks = 0;
            _pendingInstantReplayIndex = 0;
            _pendingInstantRestoredCount = 0;
            _delayedResummonItems = null;
            _delayedOriginalMaxOrder = long.MaxValue;
            _delayedAwaitingSummon = false;
            _delayedResummonIndex = 0;
            _delayedResummonTicksRemaining = 0;

            if (!SummonTracker.UnsummonOldestUpToOrder(
                player,
                long.MaxValue,
                out ActiveSummonInfo removedInfo,
                out bool killedProjectile,
                out int _))
            {
                ShowMessage("Failed to find oldest minion to resummon.", 255, 120, 120);
                return;
            }

            if (!SummonPatches.TryReplaySummon(player, item, out string failureReason))
            {
                _log.Warn($"SummonControl: oldest resummon failed for item {item.type}: {failureReason}");
                ShowMessage($"Failed to resummon oldest minion: {failureReason}.", 255, 120, 120);
                return;
            }

            if (_debugLogging)
            {
                _log.Debug($"SummonControl: oldest resummon complete - removedProjType={removedInfo.ProjectileType}, removedOrder={removedInfo.Order}, killed={killedProjectile}, castItem={item.type}");
            }

            ShowMessage("Resummoned oldest minion.", 120, 220, 120);
        }

        private static void OnSummonBestMaxPressed()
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

            Item bestItem = FindBestInventoryMinionSummonItem(player);
            if (bestItem == null)
            {
                ShowMessage("No summon minion items in inventory.", 180, 180, 180);
                return;
            }

            // Stop queued multi-resummon runs so this hotkey action is deterministic.
            _pendingInstantResummonItems = null;
            _pendingInstantResummonTicksRemaining = 0;
            _pendingInstantWaitingForClear = false;
            _pendingInstantClearWaitedTicks = 0;
            _pendingInstantReplayIndex = 0;
            _pendingInstantRestoredCount = 0;
            _delayedResummonItems = null;
            _delayedOriginalMaxOrder = long.MaxValue;
            _delayedAwaitingSummon = false;
            _delayedResummonIndex = 0;
            _delayedResummonTicksRemaining = 0;

            SummonTracker.UnsummonAll(player);

            float requiredSlots = GetRequiredMinionSlots(bestItem);
            int maxCasts = Math.Max(1, (int)Math.Floor((player.maxMinions / requiredSlots) + 0.0001f));
            int successfulCasts = 0;
            int manaFailures = 0;
            int failedCasts = 0;

            for (int i = 0; i < maxCasts; i++)
            {
                if (!SummonPatches.TryReplaySummon(player, bestItem, out string failureReason))
                {
                    if (string.Equals(failureReason, "not enough mana", StringComparison.OrdinalIgnoreCase))
                    {
                        manaFailures = maxCasts - i;
                        break;
                    }

                    failedCasts++;
                    _log.Warn($"SummonControl: summon-best-max failed for item {bestItem.type}: {failureReason}");
                    continue;
                }

                successfulCasts++;
            }

            if (successfulCasts <= 0)
            {
                ShowMessage("Failed to summon with best minion item.", 255, 120, 120);
                return;
            }

            string message = $"Summoned {successfulCasts}/{maxCasts} minions using {bestItem.Name}";
            if (manaFailures > 0)
            {
                message += $", mana failures: {manaFailures}";
            }
            if (failedCasts > 0)
            {
                message += $", other failures: {failedCasts}";
            }

            ShowMessage(message + ".", 120, 220, 120);
        }

        private static int GetResummonStepTicks()
        {
            if (_resummonDelayMs <= 0)
            {
                return 1;
            }

            int ticks = (int)(_resummonDelayMs / (1000f / 60f));
            return ticks > 0 ? ticks : 1;
        }

        private static void StartDelayedResummon(Player player, List<Item> itemsToCast, long originalMaxOrder, int stepTicks)
        {
            _delayedResummonItems = new List<Item>(itemsToCast);
            _delayedOriginalMaxOrder = originalMaxOrder;
            _delayedAwaitingSummon = false;
            _delayedStepTicks = stepTicks > 0 ? stepTicks : 1;
            _delayedResummonIndex = 0;
            _delayedResummonTicksRemaining = _delayedStepTicks;

            if (_debugLogging)
            {
                _log.Debug($"SummonControl: delayed pipeline started - items={_delayedResummonItems.Count}, stepTicks={_delayedStepTicks}, orderCutoff={_delayedOriginalMaxOrder}, configuredDelayMs={_resummonDelayMs}");
            }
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

        private static Item FindBestInventoryMinionSummonItem(Player player)
        {
            Item best = null;
            int bestDamage = int.MinValue;
            float bestRequiredSlots = float.MaxValue;

            for (int i = 0; i < player.inventory.Length; i++)
            {
                Item item = player.inventory[i];
                if (item == null || item.type <= 0 || item.stack <= 0 || !item.summon || item.shoot <= 0)
                {
                    continue;
                }

                if (item.shoot >= ProjectileID.Count || !ProjectileID.Sets.MinionSacrificable[item.shoot])
                {
                    continue;
                }

                float requiredSlots = GetRequiredMinionSlots(item);
                if (item.damage > bestDamage || (item.damage == bestDamage && requiredSlots < bestRequiredSlots))
                {
                    best = item;
                    bestDamage = item.damage;
                    bestRequiredSlots = requiredSlots;
                }
            }

            return best;
        }

        private static float GetRequiredMinionSlots(Item item)
        {
            if (item == null || item.type <= 0)
            {
                return 1f;
            }

            float requiredSlots = ItemID.Sets.StaffMinionSlotsRequired[item.type];
            return requiredSlots > 0f ? requiredSlots : 1f;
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