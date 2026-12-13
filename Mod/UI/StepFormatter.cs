using System.Text.Json;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using static SpireReview.ReviewI18n;

namespace SpireReview;

internal static class StepFormatter
{
    private static readonly Regex MarkupRegex = new(@"\[/?[a-zA-Z0-9_=#]+\]", RegexOptions.Compiled);
    private static readonly Regex ImgTagRegex = new(@"\[img[^\]]*\](.*?)\[/img\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ResPathRegex = new(@"res://[^\s，。、；！？,\.]+\.png", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static JsonElement Get(JsonElement value, params string[] keys)
    {
        foreach (string key in keys)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return default;
        return value;
    }

    internal static JsonElement[] Items(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];

    private static string ReplaceIconPath(string path)
    {
        if (path.Contains("energy_icon", StringComparison.OrdinalIgnoreCase)) return T("[能量]", "[E]");
        if (path.Contains("star_icon", StringComparison.OrdinalIgnoreCase)) return "★";
        return "";
    }

    internal static string StripMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = ImgTagRegex.Replace(text, m => ReplaceIconPath(m.Groups[1].Value));
        text = ResPathRegex.Replace(text, m => ReplaceIconPath(m.Value));
        return MarkupRegex.Replace(text, "").Trim();
    }

    internal static string Loc(string table, string key, string fallback)
    {
        var loc = LocString.GetIfExists(table, key);
        if (loc == null) return fallback;
        try { return StripMarkup(loc.GetFormattedText()); }
        catch { return StripMarkup(loc.GetRawText()); }
    }

    private static string? FormatLoc(string table, string key, EventModel? ev = null, RelicModel? relic = null, JsonElement? eventVars = null)
    {
        var loc = LocString.GetIfExists(table, key);
        if (loc == null) return null;
        try
        {
            loc.Add("IsMultiplayer", false);
            loc.Add("energyPrefix", "colorless");
            ev?.DynamicVars.AddTo(loc);
            relic?.DynamicVars.AddTo(loc);
            if (eventVars is { ValueKind: JsonValueKind.Object } evObj)
            {
                foreach (var prop in evObj.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out decimal dec))
                        loc.Add(new DynamicVar(prop.Name, dec));
                    else if (prop.Value.ValueKind == JsonValueKind.String)
                        loc.Add(prop.Name, prop.Value.GetString() ?? "");
                }
            }
            return StripMarkup(loc.GetFormattedText());
        }
        catch
        {
            return StripMarkup(loc.GetRawText());
        }
    }

    private static EventModel? FindEvent(string eventId)
    {
        try
        {
            return ModelDb.AllEvents.FirstOrDefault(e => e.Id.Entry == eventId)
                ?? ModelDb.AllAncients.FirstOrDefault(e => e.Id.Entry == eventId);
        }
        catch { return null; }
    }

    private static RelicModel? FindRelic(string relicId)
    {
        try { return ModelDb.AllRelics.FirstOrDefault(r => r.Id.Entry == relicId); }
        catch { return null; }
    }

    internal static string PowerName(string powerId)
    {
        if (string.IsNullOrEmpty(powerId)) return "";
        try
        {
            var power = ModelDb.AllPowers.FirstOrDefault(p => p.Id.Entry == powerId);
            if (power != null)
            {
                string title = StripMarkup(power.Title.GetFormattedText());
                if (title.Length > 0) return title;
            }
        }
        catch { }
        return Loc("powers", powerId + ".title", powerId);
    }

    internal static string HandCardLabel(JsonElement card)
    {
        string baseName = Card(card);
        string costStr = "";
        var costEl = Get(card, "cost");
        if (costEl.ValueKind == JsonValueKind.String)
            costStr = $"[{costEl.GetString()}] ";
        else if (costEl.ValueKind == JsonValueKind.Number && costEl.TryGetInt32(out int cost))
            costStr = cost < 0 ? "[-] " : $"[{cost}] ";
        string ench = Get(card, "enchant").ToString();
        string enchMark = ench.Length > 0 ? " ✦" : "";
        return costStr + baseName + enchMark;
    }

    internal static string MonsterName(string modelId)
    {
        if (string.IsNullOrEmpty(modelId)) return "";
        try
        {
            var monster = ModelDb.Monsters.FirstOrDefault(m => m.Id.Entry == modelId);
            if (monster != null)
            {
                string title = StripMarkup(monster.Title.GetFormattedText());
                if (title.Length > 0) return title;
            }
        }
        catch { }
        string locMonster = Loc("monsters", modelId + ".name", "");
        if (locMonster.Length > 0) return locMonster;
        string locChar = CharacterName(modelId);
        if (locChar.Length > 0 && !locChar.Equals(modelId, StringComparison.Ordinal)) return locChar;
        return modelId;
    }

    internal static string CharacterName(string id) =>
        Loc("characters", id + ".title", id switch
        {
            "IRONCLAD" => T("铁甲战士", "Ironclad"),
            "SILENT" => T("静默猎手", "Silent"),
            "DEFECT" => T("故障机器人", "Defect"),
            "REGENT" => T("储君", "Regent"),
            "NECROBINDER" => T("亡灵契师", "Necrobinder"),
            "FOOL" => T("愚者", "Fool"),
            _ => id
        });

    internal static string Kind(JsonElement s) => Get(s, "kind").ToString() switch
    {
        "Combat" => T("战斗", "Combat"),
        "Rest" => T("火堆", "Rest"),
        "CardSelect" => T("选牌", "Card Select"),
        "Map" => T("路线", "Map"),
        "Event" => T("事件", "Event"),
        "Treasure" => T("宝箱房", "Treasure"),
        "Shop" => T("商店", "Shop"),
        "Reward" => T("奖励", "Reward"),
        "CardReward" => T("选卡奖励", "Card Reward"),
        "Bundle" => T("选卡包", "Choose Bundle"),
        _ => T("记录缺口", "Gap")
    };

    internal static string Card(JsonElement card)
    {
        var key = Get(card, "card").ToString();
        var level = Get(card, "level").ToString();
        return Loc("cards", key + ".title", key) + (level.Length > 0 && level != "0" ? "+" + level : "");
    }

    private static (string Title, string Desc) ResolveEventOption(string label, JsonElement? eventVars = null)
    {
        int pageIdx = label.IndexOf(".pages.", StringComparison.Ordinal);
        int optIdx = label.IndexOf(".options.", StringComparison.Ordinal);
        string? eventId = pageIdx > 0 ? label[..pageIdx] : null;
        string? optId = optIdx > 0 ? label[(optIdx + ".options.".Length)..] : null;
        var ev = eventId != null ? FindEvent(eventId) : null;

        // 1. Try events / ancients localization tables directly with EventModel DynamicVars
        foreach (string table in new[] { "events", "ancients" })
        {
            var title = FormatLoc(table, label + ".title", ev, eventVars: eventVars);
            if (!string.IsNullOrEmpty(title))
            {
                var desc = FormatLoc(table, label + ".description", ev, eventVars: eventVars) ?? "";
                return (title, desc);
            }
        }

        // 2. Ancient blessings (e.g. NEOW.pages.INITIAL.options.CURSED_PEARL) often reference a relic/card/potion ID
        if (!string.IsNullOrEmpty(optId))
        {
            var relic = FindRelic(optId);
            if (relic != null)
            {
                var title = FormatLoc("relics", optId + ".title", ev, relic, eventVars) ?? optId;
                string desc = "";
                try { desc = StripMarkup(relic.DynamicDescription.GetFormattedText()); } catch { }
                if (string.IsNullOrEmpty(desc))
                    desc = FormatLoc("relics", optId + ".description", ev, relic, eventVars) ?? "";
                return (title, desc);
            }
            foreach (string table in new[] { "relics", "cards", "potions", "events", "ancients" })
            {
                var title = FormatLoc(table, optId + ".title", ev, eventVars: eventVars);
                if (!string.IsNullOrEmpty(title))
                {
                    var desc = FormatLoc(table, optId + ".description", ev, eventVars: eventVars) ?? "";
                    return (title, desc);
                }
            }
        }

        return (label, "");
    }

    internal static string ItemName(string id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        if (id.Contains(".options.", StringComparison.Ordinal))
            return ResolveEventOption(id).Title;

        string mapped = id switch
        {
            "MerchantCardRemovalEntry" => T("删牌", "Remove Card"),
            "GoldReward" => T("金币奖励", "Gold Reward"),
            "CardReward" => T("卡牌奖励", "Card Reward"),
            "PotionReward" => T("药水奖励", "Potion Reward"),
            "RelicReward" => T("遗物奖励", "Relic Reward"),
            "SpecialCardReward" => T("特殊卡牌奖励", "Special Card Reward"),
            "Skip" or "SKIP" => FormatLoc("card_reward_ui", "OPTION_SKIP.name") ?? T("跳过", "Skip"),
            "Reroll" or "REROLL" => FormatLoc("card_reward_ui", "OPTION_REROLL.name") ?? T("重掷", "Reroll"),
            "Sacrifice" or "SACRIFICE" => FormatLoc("card_reward_ui", "OPTION_SACRIFICE.name") ?? T("献祭", "Sacrifice"),
            "HEAL" or "SMITH" or "DIG" or "LIFT" or "CLONE" or "COOK" or "EVOLVE" or "HATCH" or "KINDLE" or "MEND" or "RESTORE" =>
                FormatLoc("rest_site_ui", $"OPTION_{id}.name") ?? id,
            "TOKE" => T("移除卡牌", "Toke"),
            "RECALL" => T("回忆", "Recall"),
            _ => ""
        };
        if (mapped.Length > 0) return mapped;
        foreach (string table in new[] { "cards", "relics", "potions", "events", "ancients" })
            if (FormatLoc(table, id + ".title") is { Length: > 0 } text) return text;
        return id;
    }

    internal static HashSet<string> DuplicateEnemyModelsFromSteps(IEnumerable<JsonElement> combatSteps)
    {
        var idsByModel = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var st in combatSteps)
        {
            foreach (var e in Items(Get(st, "publicView", "enemies")))
            {
                string model = Get(e, "model").ToString();
                string tid = Get(e, "target").ToString();
                if (string.IsNullOrEmpty(model) || string.IsNullOrEmpty(tid)) continue;
                if (!idsByModel.TryGetValue(model, out var set)) idsByModel[model] = set = new(StringComparer.Ordinal);
                set.Add(tid);
            }
        }
        return idsByModel.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
    }

    internal static string FormatMonsterWithOptionalNum(string model, string targetId, HashSet<string>? duplicateModels = null, JsonElement[]? currentEnemies = null)
    {
        string name = MonsterName(model);
        if (string.IsNullOrEmpty(targetId)) return name;
        bool needNum = duplicateModels != null
            ? duplicateModels.Contains(model)
            : (currentEnemies != null && currentEnemies.Count(e => Get(e, "model").ToString() == model) > 1);
        return needNum ? $"{name} #{targetId}" : name;
    }

    internal static string ActionText(JsonElement s, JsonElement index, HashSet<string>? duplicateModels = null)
    {
        var rows = Items(Get(s, "rows"));
        if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var n) || (uint)n >= rows.Length)
            return T("缺少对照", "N/A");
        var row = rows[n];
        string verb = Get(row, "verb").ToString() switch
        {
            "1" => T("结束回合", "End Turn"),
            "3" => T("出牌", "Play"),
            "4" => T("使用药水", "Use Potion"),
            "5" => T("丢弃药水", "Discard Potion"),
            "6" => T("前往", "Go to"),
            "7" => T("选牌", "Select"),
            "10" => T("跳过", "Skip"),
            "11" => T("选择", "Choose"),
            "12" => T("领取", "Claim"),
            "13" => T("继续", "Proceed"),
            "14" => T("开箱", "Open Chest"),
            _ => T("操作", "Action")
        };
        string name = Get(row, "label").ToString();
        if (Get(row, "verb").ToString() == "13")
            return Get(s, "kind").ToString() == "Shop" ? T("离开商店", "Leave Shop") : T("继续", "Proceed");
        if (Get(row, "kind").ToString() == "PotionSlot")
        {
            if (Get(s, "shopSnapshot", "belt", Get(row, "source").ToString()) is { ValueKind: JsonValueKind.String } potionName)
                name = potionName.ToString();
            else if (name is "" or "Player")
                name = "";
        }

        var hand = Items(Get(s, "publicView", "hand"));
        int slot = Array.FindIndex(hand, c => Get(row, "instance").ValueKind == JsonValueKind.Number &&
            Get(row, "instance").ToString() == Get(c, "instance").ToString());
        if (slot >= 0)
            name = Card(hand[slot]);
        else
        {
            if (name.Length == 0)
                name = Get(Items(Get(s, "candidates")).FirstOrDefault(c => Get(c, "row").ToString() == n.ToString()), "card").ToString();
            if (name.Length == 0 && Get(row, "kind").ToString() == "PotionSlot" && Get(row, "source").TryGetInt32(out int potion))
                name = T($"药水槽 {potion + 1}", $"Potion Slot {potion + 1}");
            else if (Get(row, "kind").ToString() == "Bundle" && name.Length > 0)
            {
                name = string.Join(" + ", name.Split('|').Select(tok =>
                {
                    int plus = tok.IndexOf('+');
                    string cid = plus >= 0 ? tok[..plus] : tok;
                    string suf = plus >= 0 ? tok[plus..] : "";
                    return Loc("cards", cid + ".title", cid) + suf;
                }));
            }
            else if (name.Length > 0)
                name = ItemName(name);
        }

        if (Get(row, "kind").ToString() == "Reward" && Get(row, "source").TryGetInt32(out int rewIdx))
        {
            var rewItem = Items(Get(s, "publicView", "rewards"))
                .FirstOrDefault(r => Get(r, "index").TryGetInt32(out int ri) && ri == rewIdx);
            if (rewItem.ValueKind == JsonValueKind.Object)
            {
                string detail = RewardItemDetail(rewItem);
                if (detail.Length > 0)
                    name = detail;
            }
        }

        if (Get(s, "kind").ToString() == "Shop" && Get(row, "price").ValueKind == JsonValueKind.Number)
            return T($"购买 {name}（{Get(row, "price")} 金）", $"Buy {name} ({Get(row, "price")}g)");

        string target = Get(row, "targetId").ToString();
        if (target.Length > 0)
        {
            var enemies = Items(Get(s, "publicView", "enemies"));
            var enemy = enemies.FirstOrDefault(e => Get(e, "target").ToString() == target);
            var model = Get(enemy, "model").ToString();
            target = " → " + FormatMonsterWithOptionalNum(model, target, duplicateModels, enemies);
        }
        return (verb + " " + name).TrimEnd() + target;
    }

    internal static string IntentText(JsonElement intent)
    {
        string kind = Get(intent, "kind").ToString();
        if (kind == "Attack" || kind == "MultiAttack")
        {
            var dmg = Get(intent, "damage");
            var hits = Get(intent, "hits");
            string d = dmg.ValueKind == JsonValueKind.Number ? dmg.ToString() : "?";
            int h = hits.ValueKind == JsonValueKind.Number && hits.TryGetInt32(out int v) ? v : 1;
            return h > 1 ? T($"攻击 {d}×{h}", $"Attack {d}×{h}") : T($"攻击 {d}", $"Attack {d}");
        }
        return kind switch
        {
            "Defend" => T("格挡", "Block"),
            "Buff" => T("增益", "Buff"),
            "Debuff" => T("减益", "Debuff"),
            "DebuffStrong" => T("强力减益", "Strong Debuff"),
            "Status" or "StatusCard" => T("塞状态牌", "Status Card"),
            "CardDebuff" => T("卡牌减益", "Card Debuff"),
            "DeathBlow" => T("致命一击", "Death Blow"),
            "Sleep" or "Stun" => T("眩晕/休眠", "Stunned"),
            "Escape" => T("逃跑", "Escape"),
            "Summon" => T("召唤", "Summon"),
            "Heal" => T("治疗", "Heal"),
            "Hidden" => T("隐藏意图", "Hidden"),
            "Unknown" => T("未知意图", "Unknown"),
            _ => kind.Length > 0 ? kind : T("意图", "Intent")
        };
    }

    internal static bool IsIdenticalCardChoice(JsonElement s) =>
        Get(s, "equivalentChoice").ToString() == "identical_card";

    internal static int FindPlayedLaterInTurn(JsonElement[] steps, int index)
    {
        var s = steps[index];
        if (Get(s, "playedLaterAtStep") is { ValueKind: JsonValueKind.Number } saved && saved.TryGetInt32(out int stepNum))
            return stepNum;
        if (!IsDisagreement(s) || Get(s, "kind").ToString() != "Combat") return -1;
        var rows = Items(Get(s, "rows"));
        if (!Get(s, "recommendedRow").TryGetInt32(out int rIdx) || (uint)rIdx >= rows.Length) return -1;
        var rRow = rows[rIdx];
        if (Get(rRow, "verb").ToString() != "3") return -1;
        string rInst = Get(rRow, "instance").ToString();
        string rTarget = Get(rRow, "targetId").ToString();
        var rCard = Items(Get(s, "publicView", "hand")).FirstOrDefault(c => Get(c, "instance").ToString() == rInst);

        string seg = Get(s, "segment").ToString();
        string combat = Get(s, "combat").ToString();
        string turn = Get(s, "turn").ToString();
        for (int j = index + 1; j < steps.Length; j++)
        {
            var nj = steps[j];
            if (Get(nj, "segment").ToString() != seg || Get(nj, "combat").ToString() != combat || Get(nj, "turn").ToString() != turn)
                break;
            if (Get(nj, "kind").ToString() != "Combat") continue;
            var na = Get(nj, "actual");
            var naRows = Items(Get(na, "rows"));
            if (Get(na, "status").ToString() != "confirmed" || naRows.Length != 1 || !naRows[0].TryGetInt32(out int ni))
                continue;
            var nrows = Items(Get(nj, "rows"));
            if ((uint)ni >= nrows.Length) continue;
            var nr = nrows[ni];
            if (Get(nr, "verb").ToString() != "3" || Get(nr, "targetId").ToString() != rTarget) continue;
            string nInst = Get(nr, "instance").ToString();
            if (nInst == rInst) return j + 1;
            if (rCard.ValueKind == JsonValueKind.Object)
            {
                var nCard = Items(Get(nj, "publicView", "hand")).FirstOrDefault(c => Get(c, "instance").ToString() == nInst);
                if (nCard.ValueKind == JsonValueKind.Object &&
                    Get(nCard, "card").ToString() == Get(rCard, "card").ToString() &&
                    Get(nCard, "level").ToString() == Get(rCard, "level").ToString())
                    return j + 1;
            }
        }
        return -1;
    }

    internal static bool IsRewardOrderEquivalent(JsonElement[] steps, int index)
    {
        var s = steps[index];
        if (Get(s, "kind").ToString() != "Reward" || Get(s, "status").ToString() != "analyzed" ||
            Get(s, "agreesWithFirst").ValueKind != JsonValueKind.False)
            return false;
        var actual = Get(s, "actual");
        var actualRows = Items(Get(actual, "rows"));
        if (Get(actual, "status").ToString() != "confirmed" || actualRows.Length != 1) return false;
        var rows = Items(Get(s, "rows"));
        if (!actualRows[0].TryGetInt32(out int aIdx) || !Get(s, "recommendedRow").TryGetInt32(out int rIdx)) return false;
        if ((uint)aIdx >= rows.Length || (uint)rIdx >= rows.Length) return false;
        var aRow = rows[aIdx];
        var rRow = rows[rIdx];
        // Both player and model are claiming a reward item (verb 11/12, kind Reward), NOT clicking Proceed (13) or DiscardPotion (5).
        string aVerb = Get(aRow, "verb").ToString();
        string rVerb = Get(rRow, "verb").ToString();
        if (aVerb is not ("11" or "12") || rVerb is not ("11" or "12")) return false;
        if (Get(aRow, "kind").ToString() != "Reward" || Get(rRow, "kind").ToString() != "Reward") return false;

        string recLabel = Get(rRow, "label").ToString();
        if (string.IsNullOrEmpty(recLabel)) return false;

        // Verify the player also claimed the model's preferred reward in a subsequent Reward step on the same floor/segment.
        string seg = Get(s, "segment").ToString();
        string fl = Get(s, "floor").ToString();
        for (int j = index + 1; j < steps.Length; j++)
        {
            var nj = steps[j];
            if (Get(nj, "segment").ToString() != seg || Get(nj, "floor").ToString() != fl)
                break;
            string njKind = Get(nj, "kind").ToString();
            if (njKind == "Map") break;
            if (njKind != "Reward") continue;
            var na = Get(nj, "actual");
            var naRows = Items(Get(na, "rows"));
            if (Get(na, "status").ToString() != "confirmed" || naRows.Length != 1 || !naRows[0].TryGetInt32(out int ni))
                continue;
            var nrows = Items(Get(nj, "rows"));
            if ((uint)ni >= nrows.Length) continue;
            var nr = nrows[ni];
            if (Get(nr, "verb").ToString() is "11" or "12" && Get(nr, "label").ToString() == recLabel)
                return true;
        }
        return false;
    }

    internal static bool IsRedundantCardRewardPreview(JsonElement[] steps, int index)
    {
        var s = steps[index];
        if (Get(s, "kind").ToString() != "Reward" || Get(s, "status").ToString() != "analyzed" ||
            Get(s, "agreesWithFirst").ValueKind != JsonValueKind.False)
            return false;
        var actual = Get(s, "actual");
        var actualRows = Items(Get(actual, "rows"));
        if (Get(actual, "status").ToString() != "confirmed" || actualRows.Length != 1) return false;
        var rows = Items(Get(s, "rows"));
        if (!actualRows[0].TryGetInt32(out int aIdx) || (uint)aIdx >= rows.Length) return false;
        var aRow = rows[aIdx];
        if (Get(aRow, "verb").ToString() is not ("11" or "12")) return false;
        if (Get(aRow, "label").ToString() is not ("CardReward" or "SpecialCardReward")) return false;

        // If the immediately following CardReward step on the same floor/segment was Skipped,
        // opening the reward pack was a pure no-op preview (e.g., double-checking a skipped reward or browsing Orrery packs).
        if (index + 1 >= steps.Length) return false;
        var next = steps[index + 1];
        if (Get(next, "segment").ToString() != Get(s, "segment").ToString() ||
            Get(next, "floor").ToString() != Get(s, "floor").ToString() ||
            Get(next, "kind").ToString() != "CardReward")
            return false;
        var nextActual = Get(next, "actual");
        var nextRows = Items(Get(next, "rows"));
        var nextChosen = Items(Get(nextActual, "rows"));
        if (Get(nextActual, "status").ToString() != "confirmed" || nextChosen.Length != 1 ||
            !nextChosen[0].TryGetInt32(out int ni) || (uint)ni >= nextRows.Length)
            return false;
        string nextLabel = Get(nextRows[ni], "label").ToString();
        return nextLabel is "Skip" or "SKIP";
    }

    internal static string RewardItemDetail(JsonElement reward)
    {
        string type = Get(reward, "type").ToString();
        if (type == "Gold")
            return T($"金币 +{Get(reward, "amount")}", $"Gold +{Get(reward, "amount")}");
        if (type == "Potion")
        {
            string pid = Get(reward, "item").ToString();
            string pname = pid.Length > 0 ? Loc("potions", pid + ".title", pid) : T("药水", "Potion");
            return T($"药水：{pname}", $"Potion: {pname}");
        }
        if (type == "Relic")
        {
            string rid = Get(reward, "item").ToString();
            string rname = rid.Length > 0 ? RelicTitle(rid) : T("遗物", "Relic");
            return T($"遗物：{rname}", $"Relic: {rname}");
        }
        if (type == "Card")
        {
            var cards = Items(Get(reward, "cards"));
            if (cards.Length > 0)
                return T("卡牌奖励：", "Card Reward: ") + string.Join(" / ", cards.Select(Card));
            return T("卡牌奖励", "Card Reward");
        }
        return ItemName(type);
    }

    internal static bool IsProceedAfterSkippedCardReward(JsonElement[] steps, int index)
    {
        var s = steps[index];
        if (!IsDisagreement(s) || Get(s, "kind").ToString() != "Reward") return false;
        var rows = Items(Get(s, "rows"));
        var actualRows = Items(Get(s, "actual", "rows"));
        if (Get(s, "actual", "status").ToString() != "confirmed" || actualRows.Length != 1) return false;
        if (!actualRows[0].TryGetInt32(out int aIdx) || (uint)aIdx >= rows.Length) return false;
        if (!Get(s, "recommendedRow").TryGetInt32(out int rIdx) || (uint)rIdx >= rows.Length) return false;

        // Model wants to re-open a CardReward that was already opened and skipped earlier on this floor
        // (whether player now claims another reward like Potion/Gold/Relic or clicks Proceed).
        string aVerb = Get(rows[aIdx], "verb").ToString();
        string aLabel = Get(rows[aIdx], "label").ToString();
        if (aVerb is not ("11" or "12" or "13")) return false;
        if (aLabel is "CardReward" or "SpecialCardReward") return false;
        if (Get(rows[rIdx], "label").ToString() is not ("CardReward" or "SpecialCardReward")) return false;

        string seg = Get(s, "segment").ToString();
        string fl = Get(s, "floor").ToString();
        for (int i = index - 1; i >= 0; i--)
        {
            var prev = steps[i];
            if (Get(prev, "segment").ToString() != seg || Get(prev, "floor").ToString() != fl) break;
            string pk = Get(prev, "kind").ToString();
            if (pk == "decision_gap") continue;
            if (pk is not ("Reward" or "CardReward")) break;
            if (pk != "CardReward") continue;
            var pRows = Items(Get(prev, "rows"));
            var pChosen = Items(Get(prev, "actual", "rows"));
            if (Get(prev, "actual", "status").ToString() == "confirmed" && pChosen.Length == 1 &&
                pChosen[0].TryGetInt32(out int pi) && (uint)pi < pRows.Length &&
                Get(pRows[pi], "label").ToString() is "Skip" or "SKIP")
            {
                return true;
            }
        }
        return false;
    }

    private static HashSet<(string Segment, int Floor)> equivalentShopFloors = new();
    private static HashSet<(string Segment, int Floor)> equivalentRewardFloors = new();
    private static HashSet<(string Segment, int Floor)> differentRewardFloors = new();

    internal static void SetEquivalentShopFloors(IEnumerable<(string Segment, int Floor)> floors)
    {
        equivalentShopFloors = new HashSet<(string, int)>(floors);
    }

    internal static void SetRewardOutcomeFloors(
        IEnumerable<(string Segment, int Floor)> equivalentFloors,
        IEnumerable<(string Segment, int Floor)> differentFloors)
    {
        equivalentRewardFloors = new HashSet<(string, int)>(equivalentFloors);
        differentRewardFloors = new HashSet<(string, int)>(differentFloors);
    }

    internal static bool IsShopOutcomeEquivalent(JsonElement s)
    {
        if (equivalentShopFloors.Count == 0) return false;
        string kind = Get(s, "kind").ToString();
        if (kind is not ("Shop" or "CardSelect" or "Reward" or "CardReward")) return false;
        if (!int.TryParse(Get(s, "floor").ToString(), out int fl)) return false;
        return equivalentShopFloors.Contains((Get(s, "segment").ToString(), fl));
    }

    internal static bool IsRewardOutcomeEquivalent(JsonElement s)
    {
        if (equivalentRewardFloors.Count == 0) return false;
        string kind = Get(s, "kind").ToString();
        if (kind is not ("Reward" or "CardReward")) return false;
        if (!int.TryParse(Get(s, "floor").ToString(), out int fl)) return false;
        return equivalentRewardFloors.Contains((Get(s, "segment").ToString(), fl));
    }

    internal static bool IsRewardOutcomeDifferentFallback(JsonElement[] steps, int index)
    {
        if (differentRewardFloors.Count == 0) return false;
        var s = steps[index];
        if (Get(s, "kind").ToString() is not ("Reward" or "CardReward")) return false;
        string seg = Get(s, "segment").ToString();
        if (!int.TryParse(Get(s, "floor").ToString(), out int fl) || !differentRewardFloors.Contains((seg, fl)))
            return false;
        // Only flag the representative step (first CardReward, else last Reward on this floor) when no static disagreement exists
        int repIdx = -1;
        for (int i = 0; i < steps.Length; i++)
        {
            if (Get(steps[i], "segment").ToString() != seg) continue;
            if (!int.TryParse(Get(steps[i], "floor").ToString(), out int f2) || f2 != fl) continue;
            string k = Get(steps[i], "kind").ToString();
            if (k is not ("Reward" or "CardReward")) continue;
            if (IsDisagreement(steps[i]) && !IsRewardOrderEquivalent(steps, i) &&
                !IsRedundantCardRewardPreview(steps, i) && !IsProceedAfterSkippedCardReward(steps, i))
                return false;
            if (k == "CardReward" && repIdx < 0) repIdx = i;
            if (k == "Reward" && repIdx < 0) repIdx = i;
        }
        return index == repIdx;
    }

    private static bool? ResolveAgreesWithFirst(JsonElement s)
    {
        var ag = Get(s, "agreesWithFirst");
        if (ag.ValueKind == JsonValueKind.True) return true;
        if (ag.ValueKind == JsonValueKind.False) return false;
        // Fallback for single-card CardSelect steps (e.g. Campfire Smith / Shop Removal) in reports generated before review.py set agreesWithFirst
        if (Get(s, "kind").ToString() == "CardSelect" &&
            Get(s, "actual", "status").ToString() == "confirmed_selection" &&
            Get(s, "minSelect").TryGetInt32(out int minSel) && minSel == 1 &&
            Get(s, "maxSelect").TryGetInt32(out int maxSel) && maxSel == 1 &&
            Get(s, "recommendedRow").TryGetInt32(out int recRow))
        {
            var chosen = Items(Get(s, "actual", "rows"));
            if (chosen.Length == 1 && chosen[0].TryGetInt32(out int actRow))
                return actRow == recRow;
        }
        return null;
    }

    internal static bool IsDisagreement(JsonElement s) =>
        Get(s, "status").ToString() == "analyzed" &&
        ResolveAgreesWithFirst(s) == false &&
        !IsIdenticalCardChoice(s);

    internal static bool IsDisagreement(JsonElement[] steps, int index) =>
        (IsDisagreement(steps[index]) &&
        !IsRewardOrderEquivalent(steps, index) &&
        !IsRedundantCardRewardPreview(steps, index) &&
        !IsProceedAfterSkippedCardReward(steps, index) &&
        !IsShopOutcomeEquivalent(steps[index]) &&
        !IsRewardOutcomeEquivalent(steps[index])) ||
        IsRewardOutcomeDifferentFallback(steps, index);

    internal static bool IsAgreement(JsonElement s) =>
        Get(s, "status").ToString() == "analyzed" &&
        (ResolveAgreesWithFirst(s) == true || IsIdenticalCardChoice(s));

    internal static bool IsAgreement(JsonElement[] steps, int index) =>
        !IsRewardOutcomeDifferentFallback(steps, index) &&
        (IsAgreement(steps[index]) ||
        IsRewardOrderEquivalent(steps, index) ||
        IsRedundantCardRewardPreview(steps, index) ||
        IsShopOutcomeEquivalent(steps[index]) ||
        IsRewardOutcomeEquivalent(steps[index]));

    internal static bool IsCombatStep(JsonElement s, string phase) =>
        Get(s, "kind").ToString() == "Combat" || phase == T("战斗过程", "Combat");

    internal static string RelicTitle(string id) =>
        FormatLoc("relics", id + ".title", relic: FindRelic(id)) ?? Loc("relics", id + ".title", id);

    internal static string RelicDescription(string id) =>
        FormatLoc("relics", id + ".description", relic: FindRelic(id)) ?? "";

    private static bool IsRelicRewardLabel(string label)
    {
        if (string.IsNullOrEmpty(label)) return false;
        if (label == "RelicReward") return true;
        return FindRelic(label) != null;
    }

    internal static bool IsTrivialOutOfCombatStep(JsonElement[] rawSteps, int index, string phase)
    {
        var s = rawSteps[index];
        // Harmless animation-transition gap on forced OpenChest click -> hide as trivial by default
        if (Get(s, "kind").ToString() == "decision_gap" &&
            Get(s, "data", "input").ToString() == "OpenChest" &&
            Get(s, "data", "reason").ToString() == "busy")
            return true;

        // Never hide combat steps, real disagreements, or other recorded gaps
        if (IsCombatStep(s, phase)) return false;
        if (IsDisagreement(rawSteps, index)) return false;
        if (Get(s, "step").ValueKind != JsonValueKind.Number) return false;

        var rows = Items(Get(s, "rows"));
        if (rows.Length == 0) return false;

        var actualRows = Items(Get(s, "actual", "rows"));
        int chosenIdx = actualRows.Length == 1 && actualRows[0].TryGetInt32(out int a) ? a : -1;
        var chosenRow = (uint)chosenIdx < rows.Length ? rows[chosenIdx] : default;
        string chosenVerb = chosenRow.ValueKind == JsonValueKind.Object ? Get(chosenRow, "verb").ToString() : "";
        string chosenLabel = chosenRow.ValueKind == JsonValueKind.Object ? Get(chosenRow, "label").ToString() : "";

        // Single-option forced action (e.g., lone Proceed / Open Chest / single-path Map)
        if (rows.Length == 1)
            return true;

        string kind = Get(s, "kind").ToString();
        if (kind == "Reward")
        {
            // Routine gold claim or opening card-reward screen (actual card pick happens in CardReward step)
            if (chosenVerb is "11" or "12" && chosenLabel is "GoldReward" or "CardReward" or "SpecialCardReward")
                return true;
            // Routine Proceed after rewards when no unclaimed relic remains (keep if a relic was skipped!)
            if (chosenVerb == "13")
            {
                bool hasUnclaimedRelic = rows.Any(r =>
                    Get(r, "verb").ToString() is "11" or "12" &&
                    IsRelicRewardLabel(Get(r, "label").ToString()));
                if (!hasUnclaimedRelic)
                    return true;
            }
        }

        // Routine OpenChest in Treasure room (only kept if there is a disagreement, e.g. skipping chest)
        if (kind == "Treasure" && chosenVerb == "14")
            return true;

        // Routine Proceed at the end of Event / Treasure / Rest when only Proceed and DiscardPotion exist
        if (kind is "Event" or "Treasure" or "Rest" && chosenVerb == "13")
        {
            bool hasOtherDecision = rows.Any(r => Get(r, "verb").ToString() is not ("13" or "5"));
            if (!hasOtherDecision)
                return true;
        }

        return false;
    }

    internal static (string EventTitle, string PageDesc, (int RowIndex, string Title, string Desc)[] Options)? ExtractEventInfo(JsonElement s)
    {
        if (Get(s, "kind").ToString() != "Event") return null;
        var rows = Items(Get(s, "rows"));
        var eventVars = Get(s, "publicView", "eventVars");
        JsonElement? varsArg = eventVars.ValueKind == JsonValueKind.Object ? eventVars : null;
        var options = new List<(int, string, string)>();
        string? eventId = null;
        string? pagePrefix = null;
        for (int i = 0; i < rows.Length; i++)
        {
            if (Get(rows[i], "kind").ToString() != "EventOption") continue;
            string label = Get(rows[i], "label").ToString();
            if (string.IsNullOrEmpty(label)) continue;
            int pageIdx = label.IndexOf(".pages.", StringComparison.Ordinal);
            int optIdx = label.IndexOf(".options.", StringComparison.Ordinal);
            if (pageIdx > 0 && eventId == null)
                eventId = label[..pageIdx];
            if (optIdx > 0 && pagePrefix == null)
                pagePrefix = label[..optIdx];

            var (optTitle, optDesc) = ResolveEventOption(label, varsArg);
            options.Add((i, optTitle, optDesc));
        }
        if (options.Count == 0) return null;

        var ev = eventId != null ? FindEvent(eventId) : null;
        string eventTitle = eventId != null
            ? FormatLoc("events", eventId + ".title", ev, eventVars: varsArg)
                ?? FormatLoc("ancients", eventId + ".title", ev, eventVars: varsArg)
                ?? eventId
            : T("事件", "Event");
        string pageDesc = pagePrefix != null
            ? FormatLoc("events", pagePrefix + ".description", ev, eventVars: varsArg)
                ?? FormatLoc("ancients", pagePrefix + ".description", ev, eventVars: varsArg)
                ?? ""
            : "";
        return (eventTitle, pageDesc, options.ToArray());
    }

    internal static string[] Phases(JsonElement[] steps)
    {
        var phases = new string[steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            var s = steps[i];
            string room = Get(s, "publicView", "room").ToString();
            string prior = i > 0 && Get(steps[i - 1], "floor").ToString() == Get(s, "floor").ToString() &&
                Get(steps[i - 1], "segment").ToString() == Get(s, "segment").ToString() ? phases[i - 1] : "";
            string combatPhase = T("战斗过程", "Combat");
            string postReward = T("战后奖励", "Post-Combat");
            string roomReward = T("房间奖励", "Rewards");
            string shopPhase = T("商店", "Shop");
            string eventPhase = T("事件", "Event");
            string restPhase = T("火堆", "Rest");
            phases[i] = Get(s, "kind").ToString() switch
            {
                "Map" => T("路线选择", "Map"),
                "Shop" => shopPhase,
                "Combat" => combatPhase,
                "Reward" or "CardReward" => room is "Monster" or "Elite" or "Boss" || prior == combatPhase || prior == postReward ? postReward : roomReward,
                "CardSelect" when Get(s, "combat").ValueKind == JsonValueKind.Number && Get(s, "turn").ValueKind == JsonValueKind.Number => combatPhase,
                "CardSelect" when prior == combatPhase || prior == postReward || prior == shopPhase || prior == eventPhase || prior == restPhase || prior == roomReward => prior,
                "CardSelect" => room switch { "Shop" => shopPhase, "Event" => eventPhase, "RestSite" => restPhase, _ => T("选牌", "Card Select") },
                _ => Kind(s)
            };
        }
        return phases;
    }
}
