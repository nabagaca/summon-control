using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Terraria;
using Terraria.ID;
using TerrariaModder.Core.Logging;

namespace SummonControl
{
    internal static class SummonPatches
    {
        private static ILogger _log;
        private static MethodInfo _itemCheckShootMethod;
        private static MethodInfo _freeUpPetsAndMinionsMethod;
        private static MethodInfo _applyPetBuffsMethod;

        internal static bool Enabled = true;
        internal static bool PreferOldestReplacement = false;
        internal static bool DebugLogging = false;

        internal static bool Initialize(ILogger log)
        {
            _log = log;

            _itemCheckShootMethod = typeof(Player).GetMethod(
                "ItemCheck_Shoot",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(int), typeof(Item), typeof(int), typeof(bool) },
                null);

            _freeUpPetsAndMinionsMethod = typeof(Player).GetMethod(
                "FreeUpPetsAndMinions",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(Item) },
                null);

            _applyPetBuffsMethod = typeof(Player).GetMethod(
                "ItemCheck_ApplyPetBuffs",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(Item) },
                null);

            if (_itemCheckShootMethod == null)
            {
                _log?.Error("SummonControl: Player.ItemCheck_Shoot not found");
                return false;
            }

            if (_freeUpPetsAndMinionsMethod == null)
            {
                _log?.Error("SummonControl: Player.FreeUpPetsAndMinions not found");
                return false;
            }

            if (_applyPetBuffsMethod == null)
            {
                _log?.Error("SummonControl: Player.ItemCheck_ApplyPetBuffs not found");
                return false;
            }

            return true;
        }

        internal static int ApplyPatches(Harmony harmony)
        {
            int count = 0;
            count += Patch(harmony, _itemCheckShootMethod, nameof(ItemCheckShoot_Prefix));
            count += Patch(harmony, _freeUpPetsAndMinionsMethod, nameof(FreeUpPetsAndMinions_Prefix));
            return count;
        }

        internal static bool TryReplaySummon(Player player, Item item, out string failureReason)
        {
            failureReason = null;

            if (player == null || item == null || item.type <= 0 || item.stack <= 0)
            {
                failureReason = "missing item";
                return false;
            }

            if (!item.summon || item.shoot <= 0)
            {
                failureReason = "not a summon item";
                return false;
            }

            if (item.mana > 0 && !player.CheckMana(item.mana, pay: true))
            {
                failureReason = "not enough mana";
                return false;
            }

            try
            {
                _applyPetBuffsMethod.Invoke(player, new object[] { item });
                _freeUpPetsAndMinionsMethod.Invoke(player, new object[] { item });
                player.SilentlyShootItem(item);
                return true;
            }
            catch (Exception ex)
            {
                failureReason = ex.InnerException?.Message ?? ex.Message;
                return false;
            }
        }

        public static void ItemCheckShoot_Prefix(Player __instance, int i, Item sItem, int weaponDamage, bool withAudioVisualFeedback)
        {
            if (!Enabled || __instance == null || sItem == null)
            {
                return;
            }

            if (i != Main.myPlayer || __instance.whoAmI != Main.myPlayer)
            {
                return;
            }

            if (!sItem.summon || sItem.shoot <= 0)
            {
                return;
            }

            SummonTracker.MarkPendingSummonItem(i, sItem.type);
        }

        public static bool FreeUpPetsAndMinions_Prefix(Player __instance, Item sItem)
        {
            if (!Enabled || !PreferOldestReplacement || __instance == null || sItem == null)
            {
                return true;
            }

            if (__instance.whoAmI != Main.myPlayer)
            {
                return true;
            }

            if (sItem.shoot <= 0 || sItem.shoot >= ProjectileID.Count || !ProjectileID.Sets.MinionSacrificable[sItem.shoot])
            {
                return true;
            }

            try
            {
                ApplyOldestFirstReplacement(__instance, sItem);
                return false;
            }
            catch (Exception ex)
            {
                _log?.Warn($"SummonControl: oldest-first replacement failed, using vanilla behavior: {ex.Message}");
                return true;
            }
        }

        private static void ApplyOldestFirstReplacement(Player player, Item item)
        {
            List<int> ordered = new List<int>();
            float activeSlots = 0f;

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile projectile = Main.projectile[i];
                if (!projectile.active || projectile.owner != player.whoAmI || !projectile.minion)
                {
                    continue;
                }

                ordered.Add(i);
                activeSlots += projectile.minionSlots;
            }

            ordered.Sort((left, right) =>
            {
                long leftOrder = SummonTracker.GetOrderOrDefault(player.whoAmI, left);
                long rightOrder = SummonTracker.GetOrderOrDefault(player.whoAmI, right);
                int compare = leftOrder.CompareTo(rightOrder);
                if (compare != 0)
                {
                    return compare;
                }

                compare = Main.projectile[left].minionSlots.CompareTo(Main.projectile[right].minionSlots);
                if (compare != 0)
                {
                    return compare;
                }

                return left.CompareTo(right);
            });

            float requiredSlots = ItemID.Sets.StaffMinionSlotsRequired[item.type];
            float removedSlots = 0f;
            int toggleType = 388;
            int preservedDragonIndex = -1;

            for (int i = 0; i < ordered.Count; i++)
            {
                int projectileIndex = ordered[i];
                int type = Main.projectile[projectileIndex].type;
                if (type == 626)
                {
                    ordered.RemoveAt(i);
                    i--;
                    continue;
                }

                if (type == 627)
                {
                    int linkedIndex = (int)Main.projectile[projectileIndex].localAI[1];
                    if (linkedIndex >= 0 && linkedIndex < Main.maxProjectiles && Main.projectile[linkedIndex].type == 628)
                    {
                        preservedDragonIndex = projectileIndex;
                    }

                    ordered.RemoveAt(i);
                    i--;
                }
            }

            if (preservedDragonIndex != -1)
            {
                ordered.Add(preservedDragonIndex);
                int tailIndex = Projectile.GetByUUID(Main.projectile[preservedDragonIndex].owner, Main.projectile[preservedDragonIndex].ai[0]);
                if (tailIndex >= 0 && tailIndex < Main.maxProjectiles)
                {
                    ordered.Add(tailIndex);
                }
            }

            for (int i = 0; i < ordered.Count; i++)
            {
                if (!(activeSlots - removedSlots > player.maxMinions - requiredSlots))
                {
                    break;
                }

                int projectileIndex = ordered[i];
                if (projectileIndex < 0 || projectileIndex >= Main.maxProjectiles)
                {
                    continue;
                }

                Projectile projectile = Main.projectile[projectileIndex];
                int type = projectile.type;
                if (type == toggleType || type == 625 || type == 628 || type == 623)
                {
                    continue;
                }

                if (type == 388 && toggleType == 387)
                {
                    toggleType = 388;
                }
                if (type == 387 && toggleType == 388)
                {
                    toggleType = 387;
                }

                removedSlots += projectile.minionSlots;
                if (type == 626 || type == 627)
                {
                    int byUuid = Projectile.GetByUUID(projectile.owner, projectile.ai[0]);
                    if (byUuid >= 0 && byUuid < Main.maxProjectiles)
                    {
                        Projectile linkedProjectile = Main.projectile[byUuid];
                        if (linkedProjectile.type != 625)
                        {
                            linkedProjectile.localAI[1] = projectile.localAI[1];
                        }

                        int localIndex = (int)projectile.localAI[1];
                        if (localIndex >= 0 && localIndex < Main.maxProjectiles)
                        {
                            linkedProjectile = Main.projectile[localIndex];
                            linkedProjectile.ai[0] = projectile.ai[0];
                            linkedProjectile.ai[1] = 1f;
                            linkedProjectile.netUpdate = true;
                        }
                    }
                }

                if (DebugLogging)
                {
                    _log?.Debug($"SummonControl: sacrificing projectile {projectileIndex} (type {type}) as oldest summon");
                }

                projectile.Kill();
            }
        }

        private static int Patch(Harmony harmony, MethodInfo original, string prefixName)
        {
            MethodInfo prefix = typeof(SummonPatches).GetMethod(prefixName, BindingFlags.Public | BindingFlags.Static);
            if (original == null || prefix == null)
            {
                return 0;
            }

            harmony.Patch(original, prefix: new HarmonyMethod(prefix));
            return 1;
        }
    }
}