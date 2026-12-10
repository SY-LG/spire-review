using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace SpireReview;

/// <summary>
/// Isolated practice-branch launcher: loads an archived floor save or combat .mcr into the live game
/// without touching current_run.save, RunHistory, or profile progress, and supports fast-forwarding
/// to any combat turn T and step K before handing control to the player.
/// </summary>
internal static class PracticeBranch
{
    internal static bool IsActive { get; private set; }
    internal static bool IsFastForwarding { get; private set; }

    private const string PracticeSaveFileName = "spire_review_practice.save";
    private static bool exitingToMenu;
    private static CanvasLayer? hudBanner;
    private static CanvasLayer? ffOverlay;
    private static bool savedBusMuted;
    private static bool audioMutedByUs;

    internal sealed record RoomPrefixStep(
        string Kind, // "DiscardPotion", "ShopBuy", "ShopRemoval", "EventChoose", "RewardClaim", "OpenCardReward"
        string Label = "",
        int Index = -1,
        string SubLabel = "",
        int SubUpgrade = 0);

    internal static async void StartFromFloorSave(string savePath, int floor, string label, Action? closeReviewOverlay = null,
        IReadOnlyList<RoomPrefixStep>? prefixSteps = null, bool openShopInventory = false)
    {
        if (IsFastForwarding || !File.Exists(savePath)) return;
        try
        {
            var save = JsonSerializer.Deserialize(File.ReadAllBytes(savePath), JsonSerializationUtility.GetTypeInfo<SerializableRun>())
                ?? throw new InvalidDataException("Invalid SerializableRun snapshot");
            closeReviewOverlay?.Invoke();
            bool hasPrefix = prefixSteps != null && prefixSteps.Count > 0;
            if (hasPrefix)
                BeginFastForwardUi(ReviewI18n.T(
                    $"正在复现第 {floor} 层前序 {prefixSteps!.Count} 步操作...",
                    $"Replaying {prefixSteps!.Count} prior step(s) on Floor {floor}..."));

            await LaunchSandboxRun(save, floor, label);

            if (hasPrefix)
                await FastForwardRoomPrefix(prefixSteps!);
            if (openShopInventory && IsActive && NRun.Instance?.MerchantRoom is { } mr && GodotObject.IsInstanceValid(mr))
                mr.OpenInventory();
        }
        catch (Exception ex)
        {
            Log.Error("SpireReview PracticeBranch floor launch failed: " + ex);
            EndFastForwardUi();
            Exit();
        }
        finally
        {
            EndFastForwardUi();
        }
    }

    private static async Task FastForwardRoomPrefix(IReadOnlyList<RoomPrefixStep> steps)
    {
        var game = NGame.Instance;
        if (game == null) return;
        var tree = game.GetTree();
        var run = RunManager.Instance;
        var state = run.DebugOnlyGetState();
        if (state == null || state.Players.Count == 0) return;
        var player = state.Players[0];

        // Let room UI settle for a few frames after LoadRun
        for (int f = 0; f < 6; f++)
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

        foreach (var step in steps)
        {
            if (!IsActive) return;
            switch (step.Kind)
            {
                case "DiscardPotion":
                    if (step.Index >= 0 && step.Index < player.PotionSlots.Count &&
                        player.GetPotionAtSlotIndex(step.Index) is { } pot)
                    {
                        await PotionCmd.Discard(pot);
                    }
                    break;

                case "ShopRemoval":
                    if (state.CurrentRoom is MerchantRoom)
                    {
                        var inv = run.MerchantSynchronizer.GetLocalInventory();
                        var remEntry = inv?.AllEntries.OfType<MerchantCardRemovalEntry>().FirstOrDefault(e => e.IsStocked);
                        var deck = PileType.Deck.GetPile(player).Cards;
                        var card = deck.FirstOrDefault(c => c.IsRemovable && c.Id.Entry == step.SubLabel && c.CurrentUpgradeLevel == step.SubUpgrade)
                            ?? deck.FirstOrDefault(c => c.IsRemovable && c.Id.Entry == step.SubLabel);
                        if (remEntry != null && card != null)
                        {
                            int price = remEntry.Cost;
                            await CardPileCmd.RemoveFromDeck(card, showPreview: false);
                            player.ExtraFields.CardShopRemovalsUsed++;
                            await PlayerCmd.LoseGold(price, player, GoldLossType.Spent);
                            remEntry.SetUsed();
                            await Hook.AfterItemPurchased(state, player, remEntry, price);
                        }
                    }
                    break;

                case "ShopBuy":
                    if (state.CurrentRoom is MerchantRoom)
                    {
                        var inv = run.MerchantSynchronizer.GetLocalInventory();
                        var entry = inv?.AllEntries.FirstOrDefault(e => e.IsStocked && e switch
                        {
                            MerchantCardEntry ce => ce.CreationResult?.Card?.Id.Entry == step.Label,
                            MerchantRelicEntry re => re.Model?.Id.Entry == step.Label,
                            MerchantPotionEntry pe => pe.Model?.Id.Entry == step.Label,
                            _ => false
                        });
                        if (entry != null)
                            await entry.OnTryPurchaseUnsynchronized(inv!);
                    }
                    break;

                case "EventChoose":
                    {
                        ulong waitEv = Time.GetTicksMsec();
                        while (IsActive && (state.CurrentRoom is not EventRoom er || er.LocalMutableEvent?.CurrentOptions is not { Count: > 0 }) &&
                               Time.GetTicksMsec() - waitEv < 8000)
                            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

                        if (state.CurrentRoom is EventRoom evRoom && evRoom.LocalMutableEvent is { CurrentOptions: { Count: > 0 } opts })
                        {
                            int idx = -1;
                            for (int i = 0; i < opts.Count; i++)
                                if (opts[i].TextKey == step.Label) { idx = i; break; }
                            if (idx < 0 && step.Index >= 0 && step.Index < opts.Count)
                                idx = step.Index;
                            if (idx >= 0)
                            {
                                var prevFirstKey = opts[0].TextKey;
                                run.EventSynchronizer.ChooseLocalOption(idx);
                                ulong waitNext = Time.GetTicksMsec();
                                while (IsActive && state.CurrentRoom is EventRoom er2 &&
                                       er2.LocalMutableEvent?.CurrentOptions is { Count: > 0 } o2 &&
                                       o2[0].TextKey == prevFirstKey &&
                                       Time.GetTicksMsec() - waitNext < 3000)
                                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                            }
                        }
                    }
                    break;

                case "RewardClaim":
                case "OpenCardReward":
                    {
                        ulong waitRw = Time.GetTicksMsec();
                        while (IsActive && NOverlayStack.Instance?.Peek() is not NRewardsScreen &&
                               Time.GetTicksMsec() - waitRw < 8000)
                            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

                        if (NOverlayStack.Instance?.Peek() is NRewardsScreen rw && rw._rewardsSet is { } rSet)
                        {
                            Reward? target = rSet.Rewards.FirstOrDefault(r => !r.SuccessfullySelected && step.Label switch
                            {
                                "GoldReward" => r is GoldReward,
                                "PotionReward" => r is PotionReward,
                                "RelicReward" => r is RelicReward,
                                "CardReward" or "SpecialCardReward" => r is CardReward,
                                _ => r.GetType().Name == step.Label
                            });
                            if (target != null)
                            {
                                if (step.Kind == "OpenCardReward")
                                {
                                    _ = run.RewardsSetSynchronizer.SelectLocalReward(target);
                                    for (int f = 0; f < 4; f++)
                                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                                }
                                else if (target is CardReward cr && !string.IsNullOrEmpty(step.SubLabel))
                                {
                                    var pickCard = cr.Cards.FirstOrDefault(c => c.Id.Entry == step.SubLabel);
                                    if (pickCard != null)
                                    {
                                        await CardPileCmd.Add(pickCard, PileType.Deck);
                                        rSet.Rewards.Remove(cr);
                                    }
                                }
                                else if (target is not CardReward)
                                {
                                    await run.RewardsSetSynchronizer.SelectLocalReward(target);
                                }
                            }
                        }
                    }
                    break;
            }
            for (int f = 0; f < 3; f++)
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }

    internal static async void StartFromCombatReplay(string mcrPath, int floor, int targetTurn, int targetStepInTurn, string label, Action? closeReviewOverlay = null)
    {
        if (IsFastForwarding || !File.Exists(mcrPath)) return;
        try
        {
            var packetReader = new PacketReader();
            packetReader.Reset(File.ReadAllBytes(mcrPath));
            var replay = new CombatReplay();
            replay.Deserialize(packetReader);
            if (replay.serializableRun == null)
                throw new InvalidDataException("CombatReplay missing serializableRun");

            closeReviewOverlay?.Invoke();
            bool needFastForward = targetTurn > 1 || targetStepInTurn > 0;
            if (needFastForward)
                BeginFastForwardUi(ReviewI18n.T(
                    $"正在快进复现至第 {floor} 层 · 第 {targetTurn} 回合第 {targetStepInTurn + 1} 步...",
                    $"Fast-forwarding to Floor {floor} · Turn {targetTurn} Step {targetStepInTurn + 1}..."));

            await LaunchSandboxRun(replay.serializableRun, floor, label);

            if (needFastForward)
                await FastForwardCombatPrefix(replay, targetTurn, targetStepInTurn);
        }
        catch (Exception ex)
        {
            Log.Error("SpireReview PracticeBranch combat launch failed: " + ex);
            EndFastForwardUi();
            Exit();
        }
        finally
        {
            EndFastForwardUi();
        }
    }

    private static async Task LaunchSandboxRun(SerializableRun save, int floor, string label)
    {
        var run = RunManager.Instance;
        if (run.DebugOnlyGetState() != null)
            run.CleanUp(graceful: false);

        exitingToMenu = false;
        IsActive = true;
        // CombatReplay (.mcr) anonymizes Player.NetId to a random hash; restore singleplayer defaultNetId (1)
        // so LocalContext.GetMe(State) matches NetSingleplayerGameService.NetId during RunManager.Launch.
        if (save.Players.Count == 1 && save.Players[0].NetId != NetSingleplayerGameService.defaultNetId)
        {
            ulong oldNetId = save.Players[0].NetId;
            ulong newNetId = NetSingleplayerGameService.defaultNetId;
            save.Players[0].NetId = newNetId;
            if (save.MapPointHistory != null)
            {
                foreach (var act in save.MapPointHistory)
                {
                    foreach (var entry in act)
                    {
                        if (entry.PlayerStats == null) continue;
                        foreach (var ps in entry.PlayerStats)
                            if (ps.PlayerId == oldNetId) ps.PlayerId = newNetId;
                    }
                }
            }
        }
        var runState = RunState.FromSerializable(save);
        await run.SetUpSavedSingleplayer(runState, save);
        run.ShouldSave = true; // Saves go strictly to spire_review_practice.save via GetRunSavePath redirect
        run.CombatReplayWriter.IsEnabled = false; // Prevent external combat-rewind mods from creating/replaying practice .mcr
        var game = NGame.Instance ?? throw new InvalidOperationException("NGame.Instance is null");
        NAudioManager.Instance?.StopMusic();
        await game.LoadRun(runState, save.PreFinishedRoom);
        try { await SaveManager.Instance.SaveRun(null); } catch { }
        ShowHudBanner(floor, label);
    }

    private static async Task FastForwardCombatPrefix(CombatReplay replay, int targetTurn, int targetStepInTurn)
    {
        var game = NGame.Instance;
        if (game == null) return;
        var tree = game.GetTree();
        var run = RunManager.Instance;
        var state = run.DebugOnlyGetState();
        if (state == null || state.Players.Count == 0) return;
        var player = state.Players[0];

        ulong waitCombat = Time.GetTicksMsec();
        while ((!CombatManager.Instance.IsInProgress || player.PlayerCombatState == null) &&
               Time.GetTicksMsec() - waitCombat < 15000)
        {
            if (!IsActive) return;
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        if (!IsActive || !CombatManager.Instance.IsInProgress || player.PlayerCombatState == null)
            return;

        int expectedTurn = player.PlayerCombatState.TurnNumber;
        int actionsInTargetTurn = 0;

        foreach (var entry in replay.events)
        {
            if (!IsActive || !CombatManager.Instance.IsInProgress) break;

            if (expectedTurn > targetTurn || (expectedTurn == targetTurn && actionsInTargetTurn >= targetStepInTurn))
                break;

            switch (entry.eventType)
            {
                case CombatReplayEventType.GameAction:
                    var action = entry.action!.ToGameAction(player);
                    if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
                    {
                        ulong turnWait = Time.GetTicksMsec();
                        while (IsActive && CombatManager.Instance.IsInProgress &&
                               (player.PlayerCombatState?.TurnNumber != expectedTurn ||
                                run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase) &&
                               Time.GetTicksMsec() - turnWait < 30000)
                            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

                        if (!IsActive || !CombatManager.Instance.IsInProgress) return;

                        if (expectedTurn == targetTurn && actionsInTargetTurn >= targetStepInTurn)
                            goto Handoff;

                        if (expectedTurn == targetTurn && entry.action is not NetEndPlayerTurnAction)
                            actionsInTargetTurn++;
                    }
                    run.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                    if (entry.action is NetEndPlayerTurnAction end)
                        expectedTurn = end.turnNumber + 1;
                    break;

                case CombatReplayEventType.HookAction:
                    run.ActionQueueSet.EnqueueWithoutSynchronizing(run.ActionQueueSynchronizer.GetHookActionForId(
                        entry.hookId!.Value, player.NetId, entry.gameActionType!.Value));
                    break;

                case CombatReplayEventType.ResumeAction:
                    run.ActionQueueSet.ResumeActionWithoutSynchronizing(entry.actionId!.Value);
                    break;

                case CombatReplayEventType.PlayerChoice:
                    run.PlayerChoiceSynchronizer.ReceiveReplayChoice(player, entry.choiceId!.Value, entry.playerChoiceResult!.Value);
                    break;
            }
        }

    Handoff:
        ulong settleStart = Time.GetTicksMsec();
        while (IsActive && CombatManager.Instance.IsInProgress &&
               (player.PlayerCombatState?.TurnNumber < targetTurn ||
                run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                run.ActionExecutor.CurrentlyRunningAction != null ||
                !run.ActionQueueSet.IsEmpty) &&
               Time.GetTicksMsec() - settleStart < 30000)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }

    private static void BeginFastForwardUi(string message)
    {
        IsFastForwarding = true;
        savedBusMuted = AudioServer.IsBusMute(0);
        AudioServer.SetBusMute(0, true);
        audioMutedByUs = true;
        Engine.TimeScale = 16.0;

        RemoveLayer(ref ffOverlay);
        var host = NGame.Instance;
        if (host == null || !GodotObject.IsInstanceValid(host)) return;

        var layer = new CanvasLayer { Layer = 120 };
        host.AddChild(layer);
        var backdrop = new ColorRect { Color = new Color(0.03f, 0.06f, 0.09f, 0.78f), MouseFilter = Control.MouseFilterEnum.Stop };
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(backdrop);

        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(center);

        var card = ReviewTheme.MakeCard(ReviewTheme.PanelBg, ReviewTheme.GoldBorder, 24, 16);
        card.AddChild(ReviewTheme.MakeLabel(message, 18, ReviewTheme.Gold));
        center.AddChild(card);
        ffOverlay = layer;
    }

    private static void EndFastForwardUi()
    {
        if (IsFastForwarding)
        {
            Engine.TimeScale = 1.0;
            IsFastForwarding = false;
        }
        if (audioMutedByUs)
        {
            AudioServer.SetBusMute(0, savedBusMuted);
            audioMutedByUs = false;
        }
        RemoveLayer(ref ffOverlay);
    }

    private static void ShowHudBanner(int floor, string label)
    {
        RemoveLayer(ref hudBanner);
        var host = NGame.Instance;
        if (host == null || !GodotObject.IsInstanceValid(host)) return;

        var layer = new CanvasLayer { Layer = 95 };
        host.AddChild(layer);

        var margin = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        margin.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
        margin.AddThemeConstantOverride("margin_top", 6);
        layer.AddChild(margin);

        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        margin.AddChild(center);

        string text = ReviewI18n.T(
            $"练习分支 · 第 {floor} 层（{label}）· 独立练习存档（不影响正式存档与战绩）",
            $"Practice Branch · Floor {floor} ({label}) · Isolated Practice Save (Safe from Main Saves)");
        var pill = ReviewTheme.MakePill(text, ReviewTheme.Gold, 13, new Color(0.06f, 0.10f, 0.14f, 0.88f));
        pill.MouseFilter = Control.MouseFilterEnum.Ignore;
        center.AddChild(pill);
        hudBanner = layer;
    }

    internal static void Exit(bool showNotice = false)
    {
        bool wasActive = IsActive;
        exitingToMenu = false;
        EndFastForwardUi();
        RemoveLayer(ref hudBanner);
        IsActive = false;
        if (showNotice && wasActive)
            ShowExitToast();
    }

    private static async void ShowExitToast()
    {
        var host = NGame.Instance;
        if (host == null || !GodotObject.IsInstanceValid(host)) return;
        var layer = new CanvasLayer { Layer = 125 };
        host.AddChild(layer);
        var margin = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        margin.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
        margin.AddThemeConstantOverride("margin_top", 44);
        layer.AddChild(margin);
        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        margin.AddChild(center);
        var pill = ReviewTheme.MakePill(
            ReviewI18n.T("已退出练习分支，正式存档与历史战绩未受影响",
                         "Exited practice branch safely; main saves and run history untouched."),
            ReviewTheme.AgreeGreen, 14, new Color(0.06f, 0.10f, 0.14f, 0.94f));
        center.AddChild(pill);
        try
        {
            await Task.Delay(2800);
        }
        catch { }
        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(layer)) layer.QueueFree();
        }).CallDeferred();
    }

    private static void RemoveLayer(ref CanvasLayer? layer)
    {
        if (layer != null && GodotObject.IsInstanceValid(layer))
            layer.QueueFree();
        layer = null;
    }

    // ---- Sandbox isolation Harmony patches ----

    // Redirect all singleplayer run save I/O (SaveRun, LoadRunSave, DeleteCurrentRun, IncrementNumReloads)
    // to an isolated practice save file so none of the 3 real save slots can ever be touched.
    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.GetRunSavePath))]
    private static class RedirectPracticeSavePath
    {
        static void Prefix(ref string fileName)
        {
            if (IsActive && fileName == RunSaveManager.runSaveFileName)
                fileName = PracticeSaveFileName;
        }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRunHistory))]
    private static class BlockSaveRunHistory
    {
        static bool Prefix() => !IsActive;
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveProgressFile))]
    private static class BlockSaveProgress
    {
        static bool Prefix() => !IsActive;
    }

    // Keep CombatReplayWriter disabled even if QuickSL reloads spire_review_practice.save inside practice mode.
    [HarmonyPatch(typeof(RunManager), nameof(RunManager.Launch))]
    private static class KeepPracticeWriterDisabled
    {
        static void Postfix(RunManager __instance)
        {
            if (IsActive)
                __instance.CombatReplayWriter.IsEnabled = false;
        }
    }

    // Only release PracticeBranch isolation when actually returning to the Main Menu (not on mid-practice QuickSL CleanUp).
    [HarmonyPatch(typeof(NGame), nameof(NGame.ReturnToMainMenu))]
    private static class MarkExitToMainMenu
    {
        static void Prefix()
        {
            if (IsActive) exitingToMenu = true;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class ExitOnCleanUp
    {
        static void Postfix()
        {
            if (IsActive && exitingToMenu) Exit(showNotice: true);
        }
    }
}
