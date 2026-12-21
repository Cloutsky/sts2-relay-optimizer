using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2RelayOptimizer;

internal static class RelayBlitzShopResync
{
    internal const string Capability = "sts2_relay_optimizer_blitz_shop-1";
    internal const int EntryCategory = 5;

    private sealed class Purchases
    {
        internal int Active;
    }

    private static readonly ConditionalWeakTable<MerchantInventory, Purchases> PendingPurchases = new();
    private static readonly AccessTools.FieldRef<MerchantInventory, bool> LocalPurchaseInFlight =
        AccessTools.FieldRefAccess<MerchantInventory, bool>("_purchaseInFlight");
    private static readonly AccessTools.FieldRef<BlitzMerchantCardEnchantEntry, (EnchantmentModel Model, int Amount)> Enchantment =
        AccessTools.FieldRefAccess<BlitzMerchantCardEnchantEntry, (EnchantmentModel, int)>("_enchantment");

    internal static List<RelayShopEntryResumeState> CaptureEntries(MerchantInventory inventory)
    {
        if (LocalPurchaseInFlight(inventory) ||
            PendingPurchases.TryGetValue(inventory, out Purchases? pending) && Volatile.Read(ref pending.Active) > 0)
        {
            throw new InvalidDataException("Blitz 商店仍有商品正在领取。");
        }
        if (inventory.BlitzEntries.Count != 6)
        {
            throw new InvalidDataException("Blitz 商店库存的槽位数量无效。");
        }
        List<RelayShopEntryResumeState> entries = new(inventory.BlitzEntries.Count);
        foreach (BlitzMerchantEntry entry in inventory.BlitzEntries)
        {
            if (entry.Id != (uint)entries.Count)
            {
                throw new InvalidDataException("Blitz 商店的原版商品编号不连续。");
            }
            ModelId? modelId = entry.GenerateHistoryEntry(wasPicked: false).modelId;
            entries.Add(new RelayShopEntryResumeState
            {
                category = EntryCategory,
                index = entries.Count,
                stocked = entry.Status == BlitzMerchantEntry.BlitzEntryStatus.Available,
                used = entry.Status == BlitzMerchantEntry.BlitzEntryStatus.Used,
                blitzType = entry.MerchantEntryType,
                blitzAmount = entry is BlitzMerchantCardEnchantEntry enchant ? Enchantment(enchant).Amount : 0,
                hasModel = modelId != null,
                modelId = modelId!
            });
        }
        return entries;
    }

    internal static MerchantInventory BuildInventory(Player player, RelayShopPlayerResumeState state)
    {
        if (state.blitzChoicesRemaining < 0 || state.entries is not { Count: 6 } ||
            state.entries.Where((entry, index) => !IsValidEntry(entry, index) ||
                (state.blitzChoicesRemaining == 0 && entry.stocked)).Any())
        {
            throw new InvalidDataException("Blitz 商店的商品状态或剩余次数不一致。");
        }
        List<BlitzMerchantEntry> entries = state.entries.Select(entry =>
        {
            AbstractModel? model = entry.blitzType switch
            {
                BlitzMerchantEntryType.CardEnchant => ModelDb.GetById<EnchantmentModel>(entry.modelId),
                BlitzMerchantEntryType.PrismaticCardReward => ModelDb.GetById<CharacterModel>(entry.modelId),
                _ => null
            };
            return RestoreEntry(player, entry, model);
        }).ToList();
        MerchantInventory inventory = new(player, [], [], [], [], null, entries)
        {
            BlitzChoicesRemaining = state.blitzChoicesRemaining
        };
        RelayStateRestorer.WireMerchantInventory(inventory);
        return inventory;
    }

    private static bool IsValidEntry(RelayShopEntryResumeState entry, int index) =>
        entry.category == EntryCategory && entry.index == index && !(entry.stocked && entry.used) &&
        !entry.hasCard && !entry.onSale && entry.cost == 0 &&
        Enum.IsDefined(entry.blitzType) && (entry.blitzType switch
        {
            BlitzMerchantEntryType.CardEnchant => entry.hasModel && entry.blitzAmount > 0,
            BlitzMerchantEntryType.PrismaticCardReward => entry.hasModel,
            _ => !entry.hasModel
        });

    internal static BlitzMerchantEntry RestoreEntry(Player player, RelayShopEntryResumeState saved, AbstractModel? model)
    {
        BlitzMerchantEntry entry;
        switch (saved.blitzType)
        {
            case BlitzMerchantEntryType.CardEnchant when model is EnchantmentModel enchantment:
                var enchant = CreateWithoutRoll<BlitzMerchantCardEnchantEntry>(player);
                Enchantment(enchant) = (enchantment, saved.blitzAmount);
                entry = enchant;
                break;
            case BlitzMerchantEntryType.PrismaticCardReward when model is CharacterModel character:
                var prismatic = CreateWithoutRoll<BlitzMerchantPrismaticCardRewardEntry>(player);
                AccessTools.Field(typeof(BlitzMerchantPrismaticCardRewardEntry), "_character").SetValue(prismatic, character);
                entry = prismatic;
                break;
            case BlitzMerchantEntryType.CardEnchant or BlitzMerchantEntryType.PrismaticCardReward:
                throw new InvalidDataException("Blitz 商品缺少原来的附魔或角色。");
            default:
                // In v0.115.0 the other entries only bind the player or reference a fixed model here.
                // Their effects and reward rolls run when the player selects the entry.
                entry = BlitzMerchantEntry.Generate(player, saved.blitzType);
                break;
        }
        if (saved.used)
        {
            entry.SetUsed();
        }
        else if (!saved.stocked)
        {
            entry.SetDisabled();
        }
        return entry;
    }

    private static T CreateWithoutRoll<T>(Player player) where T : BlitzMerchantEntry
    {
        // These two audited constructors roll stock. Their base constructor only assigns the player.
        T entry = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        AccessTools.Field(typeof(MerchantEntry), "_player").SetValue(entry, player);
        return entry;
    }

    private static bool IsRestoringBlitzShop(IRunState? run) =>
        run is { GameMode: GameMode.Blitz } && RelayStateRestorer.IsRestoringBlitzShop();

    private static async Task RestoreRoomAsync(IRunState run)
    {
        MerchantSynchronizer synchronizer = RunManager.Instance.MerchantSynchronizer;
        synchronizer.OnMerchantEntered();
        if (TestMode.IsOn)
        {
            return;
        }
        var background = run.Act.GenerateBackgroundAssets(NCombatRoom.GenerateBackgroundRngForCurrentPoint(run));
        MerchantInventory local = synchronizer.GetLocalInventory();
        await PreloadManager.LoadRoomBlitzMerchantAssets(background, local.BlitzEntries);
        NBlitzMerchantRoom? scene = NBlitzMerchantRoom.Create(run.Players, background);
        NRun.Instance?.SetCurrentRoom(scene);
        if (local.BlitzChoicesRemaining == 0 && scene?.MerchantButton is NBlitzMerchantButton button)
        {
            button.CompleteShop();
        }
    }

    [HarmonyPatch(typeof(RunManager), "EnterRoomInternal")]
    private static class SkipEntryEffectsPatch
    {
        private static void Prefix(RunManager __instance, AbstractRoom room, ref bool isRestoringRoomStackBase)
        {
            if (room is MerchantRoom && IsRestoringBlitzShop(__instance.DebugOnlyGetState()))
            {
                isRestoringRoomStackBase = true;
            }
        }
    }

    [HarmonyPatch(typeof(MerchantRoom), nameof(MerchantRoom.EnterInternal))]
    private static class RestoreRoomPatch
    {
        private static bool Prefix(IRunState? runState, bool isRestoringRoomStackBase, ref Task __result)
        {
            if (!isRestoringRoomStackBase || !IsRestoringBlitzShop(runState))
            {
                return true;
            }
            __result = RestoreRoomAsync(runState!);
            return false;
        }
    }

    [HarmonyPatch(typeof(MerchantEntry), nameof(MerchantEntry.OnTryPurchaseUnsynchronized))]
    private static class TrackPurchasesPatch
    {
        private static void Prefix(MerchantEntry __instance, MerchantInventory? inventory, out Purchases? __state)
        {
            __state = null;
            if (__instance is BlitzMerchantEntry && inventory != null)
            {
                __state = PendingPurchases.GetOrCreateValue(inventory);
                Interlocked.Increment(ref __state.Active);
            }
        }

        private static void Postfix(ref Task<bool> __result, Purchases? __state)
        {
            if (__state != null)
            {
                __result = CompletePurchaseAsync(__result, __state);
            }
        }

        private static async Task<bool> CompletePurchaseAsync(Task<bool> pending, Purchases purchases)
        {
            try
            {
                return await pending;
            }
            finally
            {
                Interlocked.Decrement(ref purchases.Active);
            }
        }
    }
}
