using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.addons.mega_text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    internal static string RunIdentity(long start, string character, string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{start}|{character}|{seed}")));

    private const string HistoryPanel = "SpireReviewPanel";

    [HarmonyPatch(typeof(NRunHistory), "RefreshAndSelectRun")]
    private static class RemovePreviousReview
    {
        static void Prefix(NRunHistory __instance)
        {
            if (__instance.GetNodeOrNull<Control>(HistoryPanel) is { } old)
            {
                old.GetParent().RemoveChild(old);
                old.QueueFree();
            }
        }
    }

    [HarmonyPatch(typeof(NRunHistory), "DisplayRun")]
    private static class HistoryEntry
    {
        static void Postfix(NRunHistory __instance, RunHistory history)
        {
            if (history.Players.Count != 1 || __instance.GetNodeOrNull<Control>("ShareButton") is not { } share) return;
            var button = GD.Load<PackedScene>("res://scenes/ui/share_button.tscn").Instantiate<NShareButton>();
            button.Name = HistoryPanel;
            __instance.AddChild(button);
            button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
            button.OffsetRight = share.OffsetLeft - 12;
            button.OffsetLeft = button.OffsetRight - Math.Max(share.Size.X, 180);
            button.OffsetTop = share.OffsetTop;
            button.OffsetBottom = share.OffsetBottom;
            button.GetNode<Control>("LabelContainer/HBoxContainer/Icon").Hide();
            button.GetNode<MegaLabel>("%Label").SetTextAutoSize("赛后复盘");
            button.GetNode<Control>("LabelContainer").Modulate = Colors.White;
            button.GetNode<Control>("ButtonImage").Modulate = Colors.White;
            button.Enable();
            var character = history.Players[0].Character.Entry;
            var folder = Path.Combine(ProjectSettings.GlobalizePath(UserDataPathProvider.GetProfileScopedBasePath(
                SaveManager.Instance.CurrentProfileId)), "spire-review");
            string id = RunIdentity(history.StartTime, character, history.Seed);
            var reader = new HistoryReader(button, Path.Combine(folder, $"{history.StartTime}-{id}.review.jsonl"), id, character,
                history.MapPointHistory.Sum(act => act.Count), history.WasAbandoned ? "放弃" : history.Win ? "胜利" : "落败");
            button.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => reader.Open()));
        }
    }
}

internal sealed class HistoryReader(NButton button, string journal, string id, string character, int finalFloor, string outcome)
{
    private readonly VBoxContainer content = new();
    private readonly Label message = new() { AutowrapMode = TextServer.AutowrapMode.WordSmart };
    private AcceptDialog? dialog;
    private bool loaded;
    private bool loading;
    // Accessed on the Godot main thread. Reopening the history screen can reuse an active job.
    private static readonly Dictionary<string, Task<JsonElement>> active = new();

    internal async void Open()
    {
        if (dialog == null)
        {
            dialog = new AcceptDialog { Title = "赛后复盘", Exclusive = true, MinSize = new Vector2I(760, 410) };
            dialog.GetOkButton().Text = "关闭";
            button.AddChild(dialog);
            var margins = new MarginContainer();
            foreach (var side in new[] { "left", "right", "top", "bottom" })
                margins.AddThemeConstantOverride("margin_" + side, 18);
            dialog.AddChild(margins);
            var box = new VBoxContainer();
            box.AddThemeConstantOverride("separation", 14);
            margins.AddChild(box);
            box.AddChild(message);
            box.AddChild(content);
        }
        dialog.PopupCentered();
        if (loaded || loading) return;
        if (!File.Exists(journal)) { message.Text = "本局没有找到逐步记录。"; return; }
        message.Text = "正在查找本局的模型报告，首次分析可能需要几分钟。";
        loading = true;
        if (!active.TryGetValue(journal, out var job))
            active[journal] = job = Task.Run(ResolveReport);
        try
        {
            var report = await job;
            if (!GodotObject.IsInstanceValid(button) || !button.IsInsideTree()) return;
            ShowSteps(report.GetProperty("steps").EnumerateArray().ToArray());
            message.Text = Get(report, "model", "file").ToString();
            loaded = true;
        }
        catch (Exception e)
        {
            if (GodotObject.IsInstanceValid(message)) message.Text = "复盘未能打开 · " + e.Message;
        }
        finally
        {
            loading = false;
            if (active.TryGetValue(journal, out var pending) && ReferenceEquals(pending, job)) active.Remove(journal);
        }
    }

    private async Task<JsonElement> ResolveReport()
    {
        var configPath = Path.Combine(Path.GetDirectoryName(typeof(Recorder).Assembly.Location)!, "history-local.json");
        using var config = JsonDocument.Parse(File.ReadAllText(configPath));
        string Setting(string key) => config.RootElement.GetProperty(key).GetString()!;
        var info = new ProcessStartInfo(Setting("python")) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        info.Environment["PYTHONUTF8"] = "1";
        info.ArgumentList.Add(Setting("resolver"));
        info.ArgumentList.Add(journal);
        info.ArgumentList.Add(Setting("models"));
        using var process = Process.Start(info) ?? throw new IOException("无法启动本地分析器");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidDataException((await errors).Trim().Split('\n').TakeLast(3).Aggregate("", (s,l)=>s+l+" "));
        return ReadReport((await output).Trim(), id, character);
    }

    internal static JsonElement ReadReport(string file, string id, string character)
    {
        using var stream = File.OpenRead(file);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (Get(root, "runId").ToString() != id || Get(root, "character").ToString() != character)
            throw new InvalidDataException("这份报告与当前战绩不匹配。");
        if (Get(root, "mode").ToString() != "inference" || Get(root, "steps").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("请选择已完成模型分析的 JSON 报告。");
        return root.Clone();
    }

    internal static JsonElement Get(JsonElement value, params string[] keys)
    {
        foreach (string key in keys)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return default;
        return value;
    }

    private static JsonElement[] Items(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];

    private static string Kind(JsonElement s) => Get(s, "kind").ToString() switch
    {
        "Combat" => "战斗", "Rest" => "火堆", "CardSelect" => "选牌", "Map" => "路线", "Event" => "事件",
        "Treasure" => "宝箱房", "Shop" => "商店", "Reward" => "奖励", "CardReward" => "选卡奖励", _ => "记录缺口"
    };

    private static string Loc(string table, string key, string fallback) =>
        LocString.GetIfExists(table, key)?.GetRawText() ?? fallback;

    private static string ActionText(JsonElement s, JsonElement index)
    {
        var rows = Items(Get(s, "rows"));
        if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var n) || (uint)n >= rows.Length) return "缺少对照";
        var row = rows[n];
        string verb = Get(row, "verb").ToString() switch
        {
            "1"=>"结束回合", "3"=>"出牌", "4"=>"使用药水", "5"=>"丢弃药水", "6"=>"前往", "7"=>"选牌",
            "10"=>"跳过", "11"=>"选择", "12"=>"领取", "13"=>"继续", "14"=>"开箱", _=>"操作"
        };
        string name = Get(row,"label").ToString();
        if (Get(row,"kind").ToString()=="PotionSlot" && Get(s,"shopSnapshot","belt",Get(row,"source").ToString()) is { ValueKind:JsonValueKind.String } potionName)
            name = potionName.ToString();
        if (Get(row,"verb").ToString()=="13" && Get(s,"kind").ToString()=="Shop") return "离开商店";
        if (name=="MerchantCardRemovalEntry") name="删牌";
        var hand = Items(Get(s,"publicView","hand"));
        int slot = Array.FindIndex(hand, c => Get(row,"instance").ValueKind == JsonValueKind.Number &&
            Get(row,"instance").ToString() == Get(c,"instance").ToString());
        if (slot >= 0) name = Card(hand[slot]) + $"（手牌 {slot+1}）";
        else
        {
            if (name.Length == 0) name = Get(Items(Get(s,"candidates")).FirstOrDefault(c => Get(c,"row").ToString() == n.ToString()),"card").ToString();
            if (name.Length == 0 && Get(row,"kind").ToString() == "PotionSlot" && Get(row,"source").TryGetInt32(out int potion)) name = $"药水槽 {potion+1}";
            else if (name.Length > 0)
                foreach (var table in new[]{"cards","relics","potions","events"}) {
                    if (LocString.GetIfExists(table,name+".title") is { } loc) { name = loc.GetRawText(); break; }
                }
        }
        if (Get(s,"kind").ToString()=="Shop" && Get(row,"price").ValueKind==JsonValueKind.Number)
            return $"购买 {name}（{Get(row,"price")} 金）";
        string target = Get(row,"targetId").ToString();
        if (target.Length > 0) {
            var enemy = Items(Get(s,"publicView","enemies")).FirstOrDefault(e=>Get(e,"target").ToString()==target);
            var model = Get(enemy,"model").ToString();
            target = " → " + Loc("monsters", model+".name", model) + " #" + target;
        }
        return (verb + " " + name).TrimEnd() + target;
    }

    private static string Card(JsonElement card)
    {
        var key = Get(card,"card").ToString();
        var level = Get(card,"level").ToString();
        return Loc("cards", key+".title",key) + (level.Length > 0 && level != "0" ? "+" + level : "");
    }

    private void ShowShop(JsonElement[] steps)
    {
        var first = steps.FirstOrDefault(s=>Get(s,"kind").ToString()=="Shop");
        var lines = new List<string>();
        var shelf = Get(first,"shopOpening");
        bool atEntry = shelf.ValueKind == JsonValueKind.Object;
        if (!atEntry) shelf = Get(first,"shopSnapshot");
        if (shelf.ValueKind == JsonValueKind.Object)
        {
            lines.Add($"{(atEntry ? "开店时的货架" : "首次记录的货架")}　·　{Get(shelf,"gold")} 金币");
            foreach (var group in Items(Get(shelf,"entries")).GroupBy(e=>Get(e,"section").ToString()))
            {
                string table = group.Key switch { "POTION"=>"potions", "RELIC"=>"relics", _=>"cards" };
                string category = group.Key switch { "POTION"=>"药水", "RELIC"=>"遗物", "CHARACTER_CARD"=>"职业牌",
                    "COLORLESS_CARD"=>"无色牌", "CARD_REMOVAL"=>"服务", _=>"其他" };
                lines.Add(category+"　"+string.Join("　",group.Select(e=>{
                    string id=Get(e,"item").ToString();
                    string name=group.Key=="CARD_REMOVAL" ? "删牌" : Loc(table,id+".title",id);
                    if (Get(e,"stocked").ValueKind==JsonValueKind.False) return "售罄";
                    return name + (Get(e,"upgrade").ToString() is "" or "0" ? "" : "+") + " " + Get(e,"price");
                })));
            }
            var belt = Get(shelf,"belt").EnumerateObject().Select(b=> $"槽 {int.Parse(b.Name)+1} " + Loc("potions",b.Value+".title",b.Value.ToString()));
            lines.Add($"药水栏（{Get(shelf,"capacity")} 格）　"+(belt.Any()?string.Join("　",belt):"空"));
        }
        else lines.Add("旧报告缺少货架快照");
        lines.Add("\n实际购物顺序　／　模型在当时局面的首选");
        foreach (var s in steps)
        {
            var a = Items(Get(s,"actual","rows"));
            string mine = Get(s,"actual","status").ToString() is "confirmed" or "confirmed_selection"
                ? string.Join("、",a.Select(row=>ActionText(s,row))) : "未确认";
            lines.Add($"{Get(s,"publicView","gold")} 金　{mine}　／　{ActionText(s,Get(s,"recommendedRow"))}");
        }
        var bought = new List<string>();
        foreach (var s in steps)
        {
            var actual = Items(Get(s,"actual","rows"));
            if (Get(s,"actual","status").ToString()!="confirmed" || actual.Length!=1 ||
                !actual[0].TryGetInt32(out int index)) continue;
            var rows = Items(Get(s,"rows"));
            if ((uint)index < rows.Length && Get(rows[index],"kind").ToString()=="ShopEntry")
                bought.Add(ActionText(s,actual[0]));
        }
        lines.Add("\n已确认购买　"+(bought.Count>0 ? string.Join(" → ",bought) : "无"));
        var branch = Get(first,"shopBranch");
        lines.Add("\n模型独立购物顺序");
        if (branch.ValueKind != JsonValueKind.Object)
            lines.Add("这份报告没有独立推演结果。");
        else
        {
            string ItemName(string id)
            {
                if (id == "MerchantCardRemovalEntry") return "删牌";
                foreach (string table in new[] {"cards","relics","potions"})
                    if (LocString.GetIfExists(table,id+".title") is { } loc) return loc.GetRawText();
                return id;
            }
            string Describe(JsonElement row)
            {
                if (Get(row,"verb").ToString()=="13") return "离开商店";
                string name = ItemName(Get(row,"item").ToString());
                if (Get(row,"verb").ToString()=="5") return $"丢弃 {name}（槽 {Get(row,"slot").GetInt32()+1}）";
                if (Get(row,"cancelled").ValueKind==JsonValueKind.True) return "取消删牌";
                if (Get(row,"removed").ValueKind==JsonValueKind.String)
                    name = "移除 "+ItemName(Get(row,"removed").ToString())+(Get(row,"upgrade").ToString()=="0" ? "" : "+");
                return $"{name}（{Get(row,"price")} 金）";
            }
            var simulated = Items(Get(branch,"steps"));
            foreach (var row in simulated)
                lines.Add($"{Get(row,"gold")} 金　{Describe(row)}");
            if (Get(branch,"status").ToString()=="complete" && simulated.Length > 0)
            {
                var leave = steps.LastOrDefault(s => Get(s,"actual","status").ToString()=="confirmed" &&
                    Items(Get(s,"actual","rows")).Any(i => i.TryGetInt32(out int n) && n>=0 && n<Items(Get(s,"rows")).Length &&
                        Get(Items(Get(s,"rows"))[n],"verb").ToString()=="13"));
                string remaining = Get(leave,"publicView","gold").ToString();
                lines.Add($"离店金币　我 {((remaining.Length>0) ? remaining : "未确认")}　／　模型 {Get(simulated[^1],"gold")}");
            }
            else
            {
                var pending = Get(branch,"pending");
                if (pending.ValueKind==JsonValueKind.Object) lines.Add("待结算　"+Describe(pending));
                lines.Add("推演中止　"+Get(branch,"reason"));
            }
        }
        var popup = new AcceptDialog { Title="商店复盘", Transient=true, Exclusive=true };
        dialog!.AddChild(popup);
        var scroll = new ScrollContainer();
        popup.AddChild(scroll);
        scroll.AddChild(new Label { Text=string.Join("\n",lines), AutowrapMode=TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal=Control.SizeFlags.ExpandFill });
        popup.GetOkButton().Text="返回复盘";
        popup.VisibilityChanged += () => { if (!popup.Visible) popup.QueueFree(); };
        popup.PopupCenteredClamped(new Vector2I(840,520),0.92f);
    }

    internal static string[] Phases(JsonElement[] steps)
    {
        var phases = new string[steps.Length];
        for (int i=0; i<steps.Length; i++)
        {
            var s = steps[i];
            string room = Get(s,"publicView","room").ToString();
            string prior = i > 0 && Get(steps[i-1],"floor").ToString() == Get(s,"floor").ToString() &&
                Get(steps[i-1],"segment").ToString() == Get(s,"segment").ToString() ? phases[i-1] : "";
            phases[i] = Get(s,"kind").ToString() switch {
                "Map" => "路线选择", "Shop" => "商店", "Combat" => "战斗过程",
                "Reward" or "CardReward" => room is "Monster" or "Elite" or "Boss" || prior is "战斗过程" or "战后奖励" ? "战后奖励" : "房间奖励",
                "CardSelect" when prior is "战斗过程" or "战后奖励" or "商店" or "事件" or "火堆" or "房间奖励" => prior,
                "CardSelect" => room switch { "Shop" => "商店", "Event" => "事件", "RestSite" => "火堆", _ => "选牌" },
                _ => Kind(s)
            };
        }
        return phases;
    }

    private void ShowSteps(JsonElement[] steps)
    {
        if (steps.Length == 0) { content.AddChild(new Label { Text = "没有可浏览的步骤。" }); return; }
        Action<int>? focusFloor = null;
        var trend = new VBoxContainer();
        content.AddChild(trend);
        var nav = new HBoxContainer();
        var floors = new OptionButton(); var picker = new OptionButton();
        var phase = new OptionButton(); var phases = Phases(steps);
        var previous = new Button { Text = "上一步" }; var next = new Button { Text = "下一步" };
        var mapButton = new Button { Text = "查看当时地图" };
        foreach (var control in new Control[] {floors,phase,picker,previous,next,mapButton}) nav.AddChild(control);
        var shopButton = new Button { Text = "商店复盘" };
        nav.AddChild(shopButton);
        content.AddChild(nav);
        var detail = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        content.AddChild(detail);
        var floorKeys = steps.Select(s=>Get(s,"floor").ToString()).Distinct().ToList();
        foreach (var key in floorKeys) floors.AddItem(key.Length == 0 ? "楼层未知" : $"第 {key} 层");
        int current = -1;
        shopButton.Pressed += () => ShowShop(steps.Where((s,i) => phases[i] == "商店" && Get(s,"floor").ToString() == Get(steps[current],"floor").ToString() && Get(s,"segment").ToString() == Get(steps[current],"segment").ToString()).ToArray());
        mapButton.Pressed += () => {
            var step = steps[current];
            var actual = Items(Get(step,"actual","rows"));
            HistoryMap.Open(dialog!, step, actual.Length == 1 ? ActionText(step,actual[0]) : "未确认", ActionText(step,Get(step,"recommendedRow")));
        };
        void Select(int i)
        {
            var s = steps[i];
            var floor = Get(s,"floor").ToString();
            if (current < 0 || Get(steps[current],"floor").ToString() != floor)
            {
                floors.Select(floorKeys.IndexOf(floor)); phase.Clear();
                var seen = new HashSet<string>();
                for (int j=0;j<steps.Length;j++)
                    if (Get(steps[j],"floor").ToString()==floor && seen.Add(phases[j])) phase.AddItem(phases[j],j);
            }
            if (current < 0 || Get(steps[current],"floor").ToString() != floor || phases[current] != phases[i])
            {
                phase.Select(Array.FindIndex(Enumerable.Range(0,phase.ItemCount).Select(k=>phase.GetItemText(k)).ToArray(),x=>x==phases[i]));
                picker.Clear();
                for (int j=0;j<steps.Length;j++) {
                    var e = steps[j];
                    if (Get(e,"floor").ToString()!=floor || phases[j]!=phases[i]) continue;
                    var turn = Get(e,"turn").ToString();
                    var battle = Get(e,"combat").ToString();
                    string location = phases[j] == "战斗过程" && turn.Length > 0 ? $" · 战斗 {battle} · 回合 {turn}" : "";
                    picker.AddItem($"{j+1} · {Kind(e)}" + location, j);
                }
            }
            focusFloor?.Invoke(int.TryParse(floor, out int n) ? n : -1);
            shopButton.Visible = phases[i] == "商店";
            mapButton.Visible = Get(s,"kind").ToString() == "Map";
            var nodes = Get(s,"mapSnapshot","nodes");
            mapButton.Disabled = nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() == 0;
            mapButton.Text = mapButton.Disabled ? "无地图快照" : "查看当时地图";
            current=i; picker.Select(picker.GetItemIndex(i)); previous.Disabled=i==0; next.Disabled=i+1==steps.Length;
            var actual = Get(s,"actual");
            var chosen = Items(Get(actual,"rows")).Select(row=>ActionText(s,row)).ToArray();
            var text = new List<string>();
            if (Get(s,"observationSource").ToString() == "verified_combat_replay") text.Add("局面来源　战斗录像还原");
            var view=Get(s,"publicView");
            foreach(var (key,label) in new[]{("energy","能量"),("hp","生命"),("block","格挡"),("gold","金币")})
                if(Get(view,key).ValueKind==JsonValueKind.Number) text.Add(label+" "+Get(view,key));
            var candidates = Items(Get(s,"candidates"));
            if (candidates.Length > 0)
                text.Add("候选牌　" + string.Join("、", candidates.Select(c => Loc("cards", Get(c,"card") + ".title", Get(c,"card").ToString()))));
            var hand=Items(Get(view,"hand"));
            if(hand.Length>0) text.Add("手牌　"+string.Join("、",hand.Select(Card)));
            if(Get(s,"step").ValueKind==JsonValueKind.Number)
            {
                text.Add("我的操作　"+(chosen.Length>0 ? string.Join("、",chosen) : Get(actual,"status").ToString()=="confirmed_selection"?"空选":"未确认"));
                var best = Get(s,"recommendedRow");
                string preference = "";
                if (best.ValueKind == JsonValueKind.Number)
                {
                    var ranked = Items(Get(s,"ranking")).FirstOrDefault(r=>Get(r,"row").ToString()==best.ToString());
                    var probability = Get(ranked,"probability");
                    if (probability.ValueKind == JsonValueKind.Number) preference = $"　（模型偏好 {probability.GetDouble():P1}）";
                }
                text.Add("模型首选　"+ActionText(s,best)+preference);
                if (Get(s,"status").ToString()=="unavailable") text.Add("分析不可用　"+Get(s,"reason"));
            }
            else text.Add("记录缺口　"+Get(s,"data","reason")+Get(s,"reason"));
            detail.Text=string.Join("\n",text);
        }
        focusFloor = FloorTrend.Add(trend, FloorTrend.Read(steps, finalFloor), outcome, Select);
        floors.ItemSelected += f => Select(Array.FindIndex(steps,s=>Get(s,"floor").ToString()==floorKeys[(int)f]));
        phase.ItemSelected += i => Select(phase.GetItemId((int)i));
        picker.ItemSelected += i => Select(picker.GetItemId((int)i));
        previous.Pressed += ()=>Select(current-1); next.Pressed += ()=>Select(current+1);
        Select(0);
    }
}
