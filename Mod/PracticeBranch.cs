using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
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

    private static CanvasLayer? hudBanner;
    private static CanvasLayer? ffOverlay;
    private static bool savedBusMuted;
    private static bool audioMutedByUs;

    internal static async void StartFromFloorSave(string savePath, int floor, string label, Action? closeReviewOverlay = null)
    {
        if (IsFastForwarding || !File.Exists(savePath)) return;
        try
        {
            var save = JsonSerializer.Deserialize(File.ReadAllBytes(savePath), JsonSerializationUtility.GetTypeInfo<SerializableRun>())
                ?? throw new InvalidDataException("Invalid SerializableRun snapshot");
            closeReviewOverlay?.Invoke();
            await LaunchSandboxRun(save, floor, label);
        }
        catch (Exception ex)
        {
            Log.Error("SpireReview PracticeBranch floor launch failed: " + ex);
            Exit();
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

        IsActive = true;
        var runState = RunState.FromSerializable(save);
        await run.SetUpSavedSingleplayer(runState, save);
        run.ShouldSave = false;
        var game = NGame.Instance ?? throw new InvalidOperationException("NGame.Instance is null");
        await game.LoadRun(runState, save.PreFinishedRoom);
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
            $"练习分支 · 第 {floor} 层（{label}）· 不存档 / 不支持 SL（退出或 SL 将返回主菜单）",
            $"Practice Branch · Floor {floor} ({label}) · No Save / No SL (Exit returns to Menu)");
        var pill = ReviewTheme.MakePill(text, ReviewTheme.Gold, 13, new Color(0.06f, 0.10f, 0.14f, 0.88f));
        pill.MouseFilter = Control.MouseFilterEnum.Ignore;
        center.AddChild(pill);
        hudBanner = layer;
    }

    internal static void Exit(bool showNotice = false)
    {
        bool wasActive = IsActive;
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
            ReviewI18n.T("练习分支不支持 SL，已安全退出（未影响正式存档与战绩）",
                         "Practice branch does not support SL; exited safely without affecting saves."),
            ReviewTheme.EnergyOrange, 14, new Color(0.06f, 0.10f, 0.14f, 0.94f));
        center.AddChild(pill);
        try
        {
            await Task.Delay(3200);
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

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRun))]
    private static class BlockSaveRun
    {
        static bool Prefix(ref Task __result)
        {
            if (!IsActive) return true;
            __result = Task.CompletedTask;
            return false;
        }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.IncrementNumReloads))]
    private static class BlockIncrementReloads
    {
        static bool Prefix(ref Task __result)
        {
            if (!IsActive) return true;
            __result = Task.CompletedTask;
            return false;
        }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.DeleteCurrentRun))]
    private static class BlockDeleteCurrentRun
    {
        static bool Prefix() => !IsActive;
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

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class ExitOnCleanUp
    {
        static void Postfix()
        {
            if (IsActive) Exit(showNotice: true);
        }
    }
}
