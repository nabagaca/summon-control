using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
namespace SummonControl
{
    internal static class SummonTracker
    {
        private static readonly Dictionary<int, ActiveSummonInfo>[] ActiveSummons = new Dictionary<int, ActiveSummonInfo>[255];
        private static readonly List<SavedSummonInfo>[] SavedLoadouts = new List<SavedSummonInfo>[255];
        private static readonly PendingSummonCast[] PendingSummons = new PendingSummonCast[255];

        private static long _currentFrame;
        private static long _nextOrder = 1;

        internal static void AdvanceFrame()
        {
            _currentFrame++;
        }

        internal static void Reset()
        {
            for (int i = 0; i < ActiveSummons.Length; i++)
            {
                ActiveSummons[i] = null;
                SavedLoadouts[i] = null;
                PendingSummons[i] = null;
            }
        }

        internal static void ResetPlayer(int playerIndex)
        {
            if (playerIndex < 0 || playerIndex >= ActiveSummons.Length)
            {
                return;
            }

            ActiveSummons[playerIndex] = null;
            PendingSummons[playerIndex] = null;
        }

        internal static void MarkPendingSummonItem(int playerIndex, int itemType)
        {
            if (playerIndex < 0 || playerIndex >= PendingSummons.Length || itemType <= 0)
            {
                return;
            }

            PendingSummons[playerIndex] = new PendingSummonCast
            {
                ItemType = itemType,
                ExpiresAtFrame = _currentFrame + 2
            };
        }

        internal static void ScanPlayer(Player player)
        {
            if (player == null)
            {
                return;
            }

            int playerIndex = player.whoAmI;
            Dictionary<int, ActiveSummonInfo> tracked = GetOrCreate(playerIndex);
            HashSet<int> seen = new HashSet<int>();

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile projectile = Main.projectile[i];
                if (!IsTrackedMinion(playerIndex, projectile))
                {
                    continue;
                }

                seen.Add(i);
                if (!tracked.TryGetValue(i, out ActiveSummonInfo info))
                {
                    tracked[i] = CreateInfo(player, projectile, i);
                    continue;
                }

                info.ProjectileType = projectile.type;
                info.MinionSlots = projectile.minionSlots;
                if (info.SourceItemType <= 0)
                {
                    info.SourceItemType = ResolveSourceItemType(player, projectile.type, fallbackToPending: true);
                }
            }

            List<int> toRemove = null;
            foreach (int projectileIndex in tracked.Keys)
            {
                if (!seen.Contains(projectileIndex))
                {
                    if (toRemove == null)
                    {
                        toRemove = new List<int>();
                    }

                    toRemove.Add(projectileIndex);
                }
            }

            if (toRemove != null)
            {
                foreach (int projectileIndex in toRemove)
                {
                    tracked.Remove(projectileIndex);
                }
            }

            PendingSummonCast pending = PendingSummons[playerIndex];
            if (pending != null && pending.ExpiresAtFrame < _currentFrame)
            {
                PendingSummons[playerIndex] = null;
            }
        }

        internal static List<SavedSummonInfo> CreateSnapshot(Player player)
        {
            if (player == null)
            {
                return new List<SavedSummonInfo>();
            }

            int playerIndex = player.whoAmI;
            Dictionary<int, ActiveSummonInfo> tracked = GetOrCreate(playerIndex);
            
            List<SavedSummonInfo> snapshot = tracked.Values
                .OrderBy(info => info.Order)
                .Select(info => new SavedSummonInfo
                {
                    ProjectileType = info.ProjectileType,
                    SourceItemType = info.SourceItemType > 0 ? info.SourceItemType : ResolveSourceItemType(player, info.ProjectileType, fallbackToPending: false),
                    MinionSlots = info.MinionSlots,
                    Order = info.Order
                })
                .ToList();

            // Multipart minions (notably Stardust Dragon) can consume slots beyond tracked projectile heads.
            float trackedSlots = 0f;
            for (int i = 0; i < snapshot.Count; i++)
            {
                trackedSlots += snapshot[i].MinionSlots;
            }

            float actualSlots = player.slotsMinions;
            float extraSlots = actualSlots - trackedSlots;
            if (extraSlots > 0.01f)
            {
                SavedSummonInfo dragonHead = snapshot.FirstOrDefault(info => info.ProjectileType == 625);
                if (dragonHead != null)
                {
                    dragonHead.MinionSlots += extraSlots;
                }
            }

            return snapshot;
        }

        internal static int UnsummonAll(Player player)
        {
            if (player == null)
            {
                return 0;
            }

            int playerIndex = player.whoAmI;
            Dictionary<int, ActiveSummonInfo> tracked = GetOrCreate(playerIndex);
            if (tracked.Count == 0)
            {
                SavedLoadouts[playerIndex] = new List<SavedSummonInfo>();
                return 0;
            }

            SavedLoadouts[playerIndex] = CreateSnapshot(player);

            int removed = 0;
            foreach (ActiveSummonInfo info in tracked.Values.OrderByDescending(info => info.ProjectileIndex).ToArray())
            {
                if (info.ProjectileIndex < 0 || info.ProjectileIndex >= Main.maxProjectiles)
                {
                    continue;
                }

                Projectile projectile = Main.projectile[info.ProjectileIndex];
                if (!IsTrackedMinion(playerIndex, projectile))
                {
                    continue;
                }

                projectile.Kill();
                removed++;
            }

            tracked.Clear();
            return removed;
        }

        internal static IReadOnlyList<SavedSummonInfo> GetSavedLoadout(int playerIndex)
        {
            if (playerIndex < 0 || playerIndex >= SavedLoadouts.Length || SavedLoadouts[playerIndex] == null)
            {
                return Array.Empty<SavedSummonInfo>();
            }

            return SavedLoadouts[playerIndex];
        }

        internal static long GetOrderOrDefault(int playerIndex, int projectileIndex)
        {
            if (playerIndex < 0 || playerIndex >= ActiveSummons.Length)
            {
                return long.MaxValue;
            }

            Dictionary<int, ActiveSummonInfo> tracked = ActiveSummons[playerIndex];
            if (tracked != null && tracked.TryGetValue(projectileIndex, out ActiveSummonInfo info))
            {
                return info.Order;
            }

            return long.MaxValue;
        }

        internal static int CountTrackedMinions(Player player)
        {
            if (player == null)
            {
                return 0;
            }

            int playerIndex = player.whoAmI;
            int count = 0;
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                if (IsTrackedMinion(playerIndex, Main.projectile[i]))
                {
                    count++;
                }
            }

            return count;
        }

        internal static bool UnsummonOldestUpToOrder(
            Player player,
            long maxOrderInclusive,
            out ActiveSummonInfo removedInfo,
            out bool killedProjectile,
            out int eligibleCount)
        {
            removedInfo = null;
            killedProjectile = false;
            eligibleCount = 0;

            if (player == null)
            {
                return false;
            }

            int playerIndex = player.whoAmI;
            Dictionary<int, ActiveSummonInfo> tracked = GetOrCreate(playerIndex);
            if (tracked.Count == 0)
            {
                return false;
            }

            List<ActiveSummonInfo> eligible = tracked.Values
                .Where(info => info.Order <= maxOrderInclusive)
                .OrderBy(info => info.Order)
                .ToList();

            eligibleCount = eligible.Count;
            var oldest = eligible.FirstOrDefault();

            if (oldest == null)
            {
                return false;
            }

            removedInfo = new ActiveSummonInfo
            {
                ProjectileIndex = oldest.ProjectileIndex,
                ProjectileType = oldest.ProjectileType,
                SourceItemType = oldest.SourceItemType,
                MinionSlots = oldest.MinionSlots,
                Order = oldest.Order
            };

            if (oldest.ProjectileIndex >= 0 && oldest.ProjectileIndex < Main.maxProjectiles)
            {
                Projectile projectile = Main.projectile[oldest.ProjectileIndex];
                if (IsTrackedMinion(playerIndex, projectile))
                {
                    projectile.Kill();
                    killedProjectile = true;
                }
            }

            tracked.Remove(oldest.ProjectileIndex);
            return true;
        }
        internal static bool HasSavedLoadout(int playerIndex)
        {
            return GetSavedLoadout(playerIndex).Count > 0;
        }

        internal static Dictionary<int, ActiveSummonInfo> GetOrCreate(int playerIndex)
        {
            if (ActiveSummons[playerIndex] == null)
            {
                ActiveSummons[playerIndex] = new Dictionary<int, ActiveSummonInfo>();
            }

            return ActiveSummons[playerIndex];
        }

        private static ActiveSummonInfo CreateInfo(Player player, Projectile projectile, int projectileIndex)
        {
            return new ActiveSummonInfo
            {
                ProjectileIndex = projectileIndex,
                ProjectileType = projectile.type,
                SourceItemType = ResolveSourceItemType(player, projectile.type, fallbackToPending: true),
                MinionSlots = projectile.minionSlots,
                Order = _nextOrder++
            };
        }

        internal static int ResolveSourceItemType(Player player, int projectileType, bool fallbackToPending)
        {
            if (player != null)
            {
                for (int i = 0; i < player.inventory.Length; i++)
                {
                    Item item = player.inventory[i];
                    if (item == null || item.type <= 0 || item.stack <= 0)
                    {
                        continue;
                    }

                    if (item.summon && item.shoot == projectileType)
                    {
                        return item.type;
                    }
                }
            }

            if (!fallbackToPending || player == null)
            {
                return 0;
            }

            PendingSummonCast pending = PendingSummons[player.whoAmI];
            if (pending != null && pending.ExpiresAtFrame >= _currentFrame)
            {
                return pending.ItemType;
            }

            return 0;
        }

        private static bool IsTrackedMinion(int playerIndex, Projectile projectile)
        {
            if (projectile == null)
            {
                return false;
            }

            // Stardust Dragon is multipart; only the head should count as one summon unit.
            if (projectile.type == 626 || projectile.type == 627 || projectile.type == 628)
            {
                return false;
            }

            return projectile.active
                && projectile.owner == playerIndex
                && projectile.minion
                && !projectile.sentry
                && ProjectileID.Sets.MinionSacrificable[projectile.type];
        }
    }
}