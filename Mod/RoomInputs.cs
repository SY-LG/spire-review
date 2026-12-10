using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireHost.Driver;

namespace SpireReview;

public static partial class Recorder
{
    private sealed record RoomInput(DecisionKind Kind, Verb Verb, object? Source, int? Ordinal)
    {
        public int? Match(Decision decision)
        {
            int? found = null;
            for (int i = 0; i < decision.Actions.Count; i++)
            {
                var row = decision.Actions[i];
                if (row.Verb != Verb || (Source != null && !ReferenceEquals(Source, row.Source.Object))
                    || (Ordinal.HasValue && Ordinal != row.Source.Index)) continue;
                if (found.HasValue) return null;
                found = i;
            }
            return found;
        }
    }

    private static object? RoomView(Decision? d = null)
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        if (run == null) return null;
        var player = run.Players[0];

        Dictionary<string, object>? eventVars = null;
        if (d?.Kind == DecisionKind.Event && run.CurrentRoom is EventRoom evRoom && evRoom.LocalMutableEvent is { } evModel)
        {
            eventVars = new Dictionary<string, object>();
            void CopyVars(IEnumerable<KeyValuePair<string, object>>? src)
            {
                if (src == null) return;
                foreach (var kv in src)
                {
                    if (kv.Value is StringVar sv)
                        eventVars[kv.Key] = sv.StringValue ?? "";
                    else if (kv.Value is DynamicVar dv)
                        eventVars[kv.Key] = dv.BaseValue;
                    else if (kv.Value is string s)
                        eventVars[kv.Key] = s;
                    else if (kv.Value is decimal or int or long or float or double or bool)
                        eventVars[kv.Key] = kv.Value;
                }
            }
            foreach (var kv in evModel.DynamicVars)
            {
                if (kv.Value is StringVar sv)
                    eventVars[kv.Key] = sv.StringValue ?? "";
                else
                    eventVars[kv.Key] = kv.Value.BaseValue;
            }
            CopyVars(evModel.Description?.Variables);
            if (evModel.CurrentOptions != null)
            {
                foreach (var opt in evModel.CurrentOptions)
                    CopyVars(opt.Description?.Variables);
            }
        }

        object[]? rewards = null;
        if (d?.Kind == DecisionKind.Reward && d.Context is RewardContext rc && rc.Set != null)
        {
            var list = new List<object>();
            for (int i = 0; i < rc.Set.Rewards.Count; i++)
            {
                var r = rc.Set.Rewards[i];
                if (r.SuccessfullySelected) continue;
                bool blocked = !RoomDecisions.IsTakeEffective(r, player, run);
                if (r is GoldReward gr)
                    list.Add(new { index = i, type = "Gold", amount = gr.Amount, blocked });
                else if (r is PotionReward pr)
                    list.Add(new { index = i, type = "Potion", item = pr.Potion?.Id.Entry ?? "", blocked });
                else if (r is RelicReward rr)
                    list.Add(new { index = i, type = "Relic", item = rr.Relic?.Id.Entry ?? "", blocked });
                else if (r is CardReward cr)
                    list.Add(new
                    {
                        index = i,
                        type = "Card",
                        cards = cr.Cards.Select(c => new { card = c.Id.Entry, level = c.CurrentUpgradeLevel }).ToArray(),
                        blocked
                    });
                else
                    list.Add(new { index = i, type = r.GetType().Name, blocked });
            }
            rewards = list.ToArray();
        }

        return new
        {
            room = run.CurrentRoom?.RoomType.ToString(),
            hp = player.Creature.CurrentHp,
            maxHp = player.Creature.MaxHp,
            gold = player.Gold,
            eventVars,
            rewards
        };
    }

    private static string? RoomLabel(LegalAction row) => row.Source.Object switch
    {
        IReadOnlyList<CardModel> bundle => string.Join("|", bundle.Select(c => c.Id.Entry + (c.CurrentUpgradeLevel > 0 ? "+" + c.CurrentUpgradeLevel : ""))),
        RelicModel relic => relic.Id.Entry,
        CardModel c => c.Id.Entry,
        MerchantCardEntry e => e.CreationResult?.Card.Id.Entry,
        MerchantRelicEntry e => e.Model?.Id.Entry,
        MerchantPotionEntry e => e.Model?.Id.Entry,
        EventOption e => e.TextKey,
        RestSiteOption e => e.OptionId,
        CardRewardAlternative e => e.OptionId,
        MapPoint point => $"({point.coord.col}, {point.coord.row})",
        object obj => obj.GetType().Name,
        _ => row.Verb.ToString()
    };

    private static Ticket? StartRoom(DecisionKind kind, Verb verb, object? source = null, int? ordinal = null)
    {
        if (writer == null) return null;
        var ticket = new Ticket(++nextTicket, segment);
        Safe(() =>
        {
            Write("room_submitted", ticket, new { kind = kind.ToString(), verb = verb.ToString(), ordinal });
            CaptureFrame(ticket, verb, room: new RoomInput(kind, verb, source, ordinal));
        });
        return ticket;
    }

    private static void FinishRoom(Ticket? ticket, bool accepted)
    {
        if (ticket != null) Safe(() => Write(accepted ? "room_confirmed" : "room_declined", ticket));
    }

    private static async Task ObserveRoom(Task<bool> task, Ticket? ticket)
    {
        if (ticket == null) return;
        try { FinishRoom(ticket, await task); }
        catch (Exception e) { Safe(() => Write("room_faulted", ticket, new { reason = e.GetType().Name })); }
    }

    private static readonly Dictionary<(ulong, uint), Dictionary<uint, CardModel>> deckWindows = new();
    private static readonly Dictionary<object, Ticket> roomOptions = new(ReferenceEqualityComparer.Instance);
    private static readonly List<(RunState Run, int Act, int Visits, MapCoord Destination, Ticket Ticket)> votes = new();
    private static void ClearRoomInputs() { votes.Clear(); roomOptions.Clear(); deckWindows.Clear(); }

    [HarmonyPatch(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor))]
    private static class Vote
    {
        static void Prefix(MapCoord coord)
        {
            var run = RunManager.Instance.DebugOnlyGetState();
            if (run != null && StartRoom(DecisionKind.Map, Verb.Travel, ordinal: coord.row * 64 + coord.col) is Ticket t)
                votes.Add((run, run.CurrentActIndex, run.VisitedMapCoords.Count, coord, t));
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterMapPointInternal))]
    private static class MapArrival
    {
        static void Prefix(RunManager __instance, bool saveGame)
        {
            if (votes.Count == 1 && saveGame)
            {
                var vote = votes[0];
                var run = __instance.DebugOnlyGetState();
                if (run == vote.Run && run.CurrentActIndex == vote.Act &&
                    run.VisitedMapCoords.Count == vote.Visits + 1 && run.CurrentMapCoord == vote.Destination)
                    FinishRoom(vote.Ticket, true);
            }
            votes.Clear();
        }
    }

    [HarmonyPatch(typeof(NEventRoom), nameof(NEventRoom.OptionButtonClicked))]
    private static class EventClick
    {
        static void Prefix(EventOption option, int index)
        {
            bool proceed = option.IsProceed && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom er && er.LocalMutableEvent.IsFinished;
            if (StartRoom(DecisionKind.Event, proceed ? Verb.Proceed : Verb.ChooseOption,
                    proceed ? null : option, proceed ? null : index) is Ticket t) roomOptions[option] = t;
        }
        static void Finalizer(EventOption option) => roomOptions.Remove(option);
    }

    [HarmonyPatch(typeof(EventOption), nameof(EventOption.Chosen))]
    private static class EventChosen
    {
        static void Prefix(EventOption __instance, out Ticket? __state)
        {
            roomOptions.Remove(__instance, out __state);
            if (__instance.IsLocked || (__instance.DisableOnChosen && __instance.WasChosen))
            {
                FinishRoom(__state, false);
                __state = null;
            }
        }
        static void Postfix(EventOption __instance, Ticket? __state) => FinishRoom(__state, __instance.WasChosen);
    }

    [HarmonyPatch(typeof(NRestSiteButton), "SelectOption")]
    private static class RestClick
    {
        static void Prefix(RestSiteOption option)
        {
            if (StartRoom(DecisionKind.Rest, Verb.ChooseOption, option) is Ticket t) roomOptions[option] = t;
        }
        static void Finalizer(RestSiteOption option) => roomOptions.Remove(option);
    }

    [HarmonyPatch(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption))]
    private static class RestChoice
    {
        static void Prefix(RestSiteSynchronizer __instance, int index, out Ticket? __state)
        {
            __state = null;
            if (writer == null) return;
            var options = __instance.GetLocalOptions();
            if ((uint)index < options.Count) roomOptions.Remove(options[index], out __state);
        }
        static void Postfix(Task<bool> __result, Ticket? __state) => _ = ObserveRoom(__result, __state);
    }

    [HarmonyPatch(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Shops.NMerchantInventory), "Open")]
    private static class OpenShop
    {
        static void Postfix(MegaCrit.Sts2.Core.Nodes.Screens.Shops.NMerchantInventory __instance) => Safe(() => {
            var run = RunManager.Instance.DebugOnlyGetState();
            if (writer == null || run?.CurrentRoom is not MegaCrit.Sts2.Core.Rooms.MerchantRoom ||
                __instance.Inventory is not { } inventory) return;
            var player = run.Players[0];
            var entries = inventory.AllEntries.Select((entry,slot) => new {
                slot, stocked = entry.IsStocked, price = entry.IsStocked ? entry.Cost : -1,
                section = entry switch {
                    MerchantCardEntry card when inventory.ColorlessCardEntries.Contains(card) => "COLORLESS_CARD",
                    MerchantCardEntry => "CHARACTER_CARD", MerchantRelicEntry => "RELIC",
                    MerchantPotionEntry => "POTION", MerchantCardRemovalEntry => "CARD_REMOVAL", _ => "OTHER"
                },
                item = entry switch { MerchantCardEntry c => c.CreationResult?.Card.Id.Entry,
                    MerchantRelicEntry r => r.Model?.Id.Entry, MerchantPotionEntry p => p.Model?.Id.Entry, _ => null },
                upgrade = (entry as MerchantCardEntry)?.CreationResult?.Card.CurrentUpgradeLevel ?? 0,
                onSale = entry is MerchantCardEntry { IsOnSale:true }, affordable = entry.EnoughGold
            }).ToArray();
            var belt = player.PotionSlots.Select((p,i)=>(p,i)).Where(x=>x.p!=null)
                .ToDictionary(x=>x.i.ToString(),x=>x.p!.Id.Entry);
            Write("shop_opened",data:new { entries, belt, capacity=player.PotionSlots.Count, gold=player.Gold });
        });
    }

    private sealed record DiscardAttempt(Ticket Ticket, PotionModel Potion, MegaCrit.Sts2.Core.Entities.Players.Player Player, int Slot);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MegaCrit.Sts2.Core.GameActions.DiscardPotionGameAction, DiscardAttempt> pendingDiscards = new();

    private static void RecordRoomDiscardPotion(MegaCrit.Sts2.Core.GameActions.DiscardPotionGameAction action)
    {
        if (writer == null || action.WasEnqueuedInCombat || MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsInProgress) return;
        var player = action._player;
        uint slotIdx = action._potionSlotIndex;
        if (player == null || slotIdx >= player.PotionSlots.Count) return;
        DecisionKind? kind = player.RunState.CurrentRoom is MegaCrit.Sts2.Core.Rooms.MerchantRoom
            ? DecisionKind.Shop
            : MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Peek() is MegaCrit.Sts2.Core.Nodes.Screens.NRewardsScreen
                ? DecisionKind.Reward
                : null;
        if (kind == null) return;
        int slot = (int)slotIdx;
        if (player.PotionSlots[slot] is { } potion &&
            StartRoom(kind.Value, Verb.DiscardPotion, ordinal: slot) is { } ticket)
            pendingDiscards.AddOrUpdate(action, new DiscardAttempt(ticket, potion, player, slot));
    }

    [HarmonyPatch(typeof(MegaCrit.Sts2.Core.GameActions.DiscardPotionGameAction), "ExecuteAction")]
    private static class DiscardInShop
    {
        static void Postfix(MegaCrit.Sts2.Core.GameActions.DiscardPotionGameAction __instance, Task __result)
        {
            if (pendingDiscards.TryGetValue(__instance, out var attempt))
            {
                pendingDiscards.Remove(__instance);
                _ = Observe(__result, attempt);
            }
        }

        private static async Task Observe(Task result, DiscardAttempt attempt)
        {
            try {
                await result;
                FinishRoom(attempt.Ticket, !attempt.Player.PotionSlots.Contains(attempt.Potion));
            }
            catch (Exception e) { Safe(() => Write("room_faulted", attempt.Ticket, new { reason = e.GetType().Name })); }
        }
    }

    [HarmonyPatch(typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.PurchaseLocalEntry))]
    private static class Purchase
    {
        static void Prefix(MerchantEntry entry, out Ticket? __state) =>
            __state = StartRoom(DecisionKind.Shop, Verb.ChooseOption, entry);
        static void Postfix(Task<bool> __result, Ticket? __state) => _ = ObserveRoom(__result, __state);
    }

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward))]
    private static class RewardClick
    {
        static void Prefix(Reward reward, out Ticket? __state)
        {
            __state = StartRoom(DecisionKind.Reward, Verb.ChooseOption, reward);
            if (__state != null && reward is CardReward cr) roomOptions[cr._cards] = __state;
        }
        static void Postfix(Reward reward, Task<bool> __result, Ticket? __state)
        {
            if (reward is CardReward cr && !roomOptions.Remove(cr._cards)) return;
            _ = ObserveRoom(__result, __state);
        }
    }

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.ShowScreen))]
    private static class RewardOpened
    {
        static void Postfix(object options, NCardRewardSelectionScreen? __result)
        {
            if (__result != null && roomOptions.Remove(options, out var ticket)) FinishRoom(ticket, true);
        }
    }

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SkipLocalRewardsSet))]
    private static class SkipRewards
    {
        static void Prefix(out Ticket? __state) => __state = StartRoom(DecisionKind.Reward, Verb.Proceed);
        static void Postfix(Ticket? __state) => FinishRoom(__state, true);
    }

    private sealed record Offer(Ticket? Ticket, Task<int?> Result, int Index);

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), "SelectCard")]
    private static class RewardCard
    {
        static void Prefix(NCardRewardSelectionScreen __instance, NCardHolder cardHolder, out Offer? __state)
        {
            __state = null;
            if (writer == null || __instance._completionSource?.Task is not { IsCompleted: false } task) return;
            var card = cardHolder.CardModel;
            var index = __instance._options.ToList().FindIndex(o => ReferenceEquals(o.Card, card));
            if (index >= 0) __state = new(StartRoom(DecisionKind.CardReward, Verb.PickOfferCard, card), task, index);
        }
        static void Postfix(Offer? __state) => ConfirmOffer(__state);
    }

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), "OnAlternateRewardSelected")]
    private static class RewardAlternative
    {
        static void Prefix(NCardRewardSelectionScreen __instance, int index, out Offer? __state)
        {
            __state = null;
            if (writer == null || __instance._completionSource?.Task is not { IsCompleted: false } task ||
                (uint)index >= __instance._extraOptions.Count) return;
            __state = new(StartRoom(DecisionKind.CardReward, Verb.ChooseOption, __instance._extraOptions[index]),
                task, __instance._options.Count + index);
        }
        static void Postfix(Offer? __state) => ConfirmOffer(__state);
    }

    [HarmonyPatch(typeof(NChooseABundleSelectionScreen), "ConfirmSelection")]
    private static class BundleConfirm
    {
        static void Prefix(NChooseABundleSelectionScreen __instance, out Ticket? __state)
        {
            __state = null;
            if (writer == null || __instance._selectedBundle?.Bundle is not { } bundle) return;
            __state = StartRoom(DecisionKind.Bundle, Verb.ChooseOption, bundle);
        }
        static void Postfix(NChooseABundleSelectionScreen __instance, Ticket? __state) =>
            FinishRoom(__state, __instance._completionSource.Task.IsCompletedSuccessfully);
    }

    [HarmonyPatch(typeof(NChooseABundleSelectionScreen), "OnSkipButtonReleased")]
    private static class BundleSkip
    {
        static void Prefix(out Ticket? __state) => __state = StartRoom(DecisionKind.Bundle, Verb.Skip);
        static void Postfix(NChooseABundleSelectionScreen __instance, Ticket? __state) =>
            FinishRoom(__state, __instance._completionSource.Task.IsCompletedSuccessfully);
    }

    [HarmonyPatch(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack), "Push")]
    private static class GridOpened
    {
        static void Postfix(MegaCrit.Sts2.Core.Nodes.Screens.Overlays.IOverlayScreen screen) => Safe(() =>
        {
            if (writer == null || screen is not (NCardGridSelectionScreen or NChooseACardSelectionScreen) ||
                MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsInProgress) return;
            var prompt = SpireAdvisor.Game.SelectionCapture.EnteringPrompt;
            if (prompt == null)
            {
                Write("decision_gap", data: new { input = "CardSelect", reason = "missing_grid_prompt" });
                return;
            }
            string? ids = SpireAdvisor.Decisions.SelectionRules.IsDeckKind(prompt.Kind) ? "deckCards" :
                screen is NSimpleCardSelectScreen or NChooseACardSelectionScreen ? "indexes" : null;
            if (ids == null)
            {
                Write("decision_gap", data: new { input = "CardSelect", reason = "unsupported_grid_result" });
                return;
            }
            var cards = screen is NCardGridSelectionScreen grid ? grid._cards : ((NChooseACardSelectionScreen)screen)._cards;
            if (ids == "deckCards" && handChoices.TryGetValue(prompt, out var reservation))
            {
                var identities = new Dictionary<uint, CardModel>();
                foreach (var card in cards)
                    identities[MegaCrit.Sts2.Core.Entities.Multiplayer.NetDeckCard.FromModel(card).DeckIndex] = card;
                deckWindows[(reservation.Player, reservation.Choice)] = identities;
            }
            CaptureFrame(null, Verb.SelectCard, opening: prompt, options: cards.ToArray(), selectionIds: ids);
        });
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.ProceedFromTerminalRewardsScreenAsync))]
    private static class TerminalRewardProceed
    {
        static void Prefix(out Ticket? __state) => __state = treasureExitDepth == 0 ? StartRoom(DecisionKind.Reward, Verb.Proceed) : null;
        static void Postfix(Task __result, Ticket? __state) => _ = Observe(__result, __state);

        private static async Task Observe(Task task, Ticket? ticket)
        {
            if (ticket == null) return;
            try
            {
                await task;
                FinishRoom(ticket, true);
            }
            catch (Exception e) { Safe(() => Write("room_faulted", ticket, new { reason = e.GetType().Name })); }
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.Proceed))]
    private static class RoomProceed
    {
        static void Prefix(RunManager __instance, out Ticket? __state)
        {
            __state = null;
            if (writer == null) return;
            var room = __instance.DebugOnlyGetState()?.CurrentRoom;
            if (room is MegaCrit.Sts2.Core.Rooms.RestSiteRoom) __state = StartRoom(DecisionKind.Rest, Verb.Proceed);
            if (room is MegaCrit.Sts2.Core.Rooms.MerchantRoom) __state = StartRoom(DecisionKind.Shop, Verb.Proceed);
        }
        static void Postfix(Ticket? __state)
        {
            if (__state != null) FinishRoom(__state, MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true });
        }
    }

    private static void ConfirmOffer(Offer? offer)
    {
        if (offer != null) FinishRoom(offer.Ticket, offer.Result.IsCompletedSuccessfully && offer.Result.Result == offer.Index);
    }
}
