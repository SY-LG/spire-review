using System.Text.Json;
using MegaCrit.Sts2.Core.Localization;

namespace SpireReview;

internal static class StepFormatter
{
    internal static JsonElement Get(JsonElement value, params string[] keys)
    {
        foreach (string key in keys)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return default;
        return value;
    }

    internal static JsonElement[] Items(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];

    internal static string Loc(string table, string key, string fallback) =>
        LocString.GetIfExists(table, key)?.GetRawText() ?? fallback;

    internal static string CharacterName(string id) =>
        Loc("characters", id + ".title", id switch
        {
            "IRONCLAD" => "铁甲战士",
            "SILENT" => "静默猎手",
            "DEFECT" => "故障机器人",
            "REGENT" => "储君",
            "NECROBINDER" => "亡灵契师",
            "FOOL" => "愚者",
            _ => id
        });

    internal static string Kind(JsonElement s) => Get(s, "kind").ToString() switch
    {
        "Combat" => "战斗",
        "Rest" => "火堆",
        "CardSelect" => "选牌",
        "Map" => "路线",
        "Event" => "事件",
        "Treasure" => "宝箱房",
        "Shop" => "商店",
        "Reward" => "奖励",
        "CardReward" => "选卡奖励",
        _ => "记录缺口"
    };

    internal static string Card(JsonElement card)
    {
        var key = Get(card, "card").ToString();
        var level = Get(card, "level").ToString();
        return Loc("cards", key + ".title", key) + (level.Length > 0 && level != "0" ? "+" + level : "");
    }

    internal static string ItemName(string id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        string mapped = id switch
        {
            "MerchantCardRemovalEntry" => "删牌",
            "GoldReward" => "金币奖励",
            "CardReward" => "卡牌奖励",
            "PotionReward" => "药水奖励",
            "RelicReward" => "遗物奖励",
            "SpecialCardReward" => "特殊卡牌奖励",
            "HEAL" => "休息回复",
            "SMITH" => "锻造升级",
            "DIG" => "挖掘遗物",
            "LIFT" => "举重",
            "TOKE" => "移除卡牌",
            "RECALL" => "回忆",
            _ => ""
        };
        if (mapped.Length > 0) return mapped;
        foreach (string table in new[] { "cards", "relics", "potions", "events" })
            if (LocString.GetIfExists(table, id + ".title") is { } loc) return loc.GetRawText();
        return id;
    }

    internal static string ActionText(JsonElement s, JsonElement index)
    {
        var rows = Items(Get(s, "rows"));
        if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var n) || (uint)n >= rows.Length)
            return "缺少对照";
        var row = rows[n];
        string verb = Get(row, "verb").ToString() switch
        {
            "1" => "结束回合",
            "3" => "出牌",
            "4" => "使用药水",
            "5" => "丢弃药水",
            "6" => "前往",
            "7" => "选牌",
            "10" => "跳过",
            "11" => "选择",
            "12" => "领取",
            "13" => "继续",
            "14" => "开箱",
            _ => "操作"
        };
        string name = Get(row, "label").ToString();
        if (Get(row, "verb").ToString() == "13")
            return Get(s, "kind").ToString() == "Shop" ? "离开商店" : "继续";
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
            name = Card(hand[slot]) + $"（手牌 {slot + 1}）";
        else
        {
            if (name.Length == 0)
                name = Get(Items(Get(s, "candidates")).FirstOrDefault(c => Get(c, "row").ToString() == n.ToString()), "card").ToString();
            if (name.Length == 0 && Get(row, "kind").ToString() == "PotionSlot" && Get(row, "source").TryGetInt32(out int potion))
                name = $"药水槽 {potion + 1}";
            else if (name.Length > 0)
                name = ItemName(name);
        }

        if (Get(s, "kind").ToString() == "Shop" && Get(row, "price").ValueKind == JsonValueKind.Number)
            return $"购买 {name}（{Get(row, "price")} 金）";

        string target = Get(row, "targetId").ToString();
        if (target.Length > 0)
        {
            var enemy = Items(Get(s, "publicView", "enemies")).FirstOrDefault(e => Get(e, "target").ToString() == target);
            var model = Get(enemy, "model").ToString();
            target = " → " + Loc("monsters", model + ".name", model) + " #" + target;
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
            return h > 1 ? $"攻击 {d}×{h}" : $"攻击 {d}";
        }
        return kind switch
        {
            "Defend" => "格挡",
            "Buff" => "增益",
            "Debuff" => "减益",
            "Status" => "塞入状态牌",
            "Sleep" or "Stun" => "眩晕/休眠",
            "Escape" => "逃跑",
            "Summon" => "召唤",
            "Heal" => "治疗",
            "Unknown" => "未知意图",
            _ => kind.Length > 0 ? kind : "意图"
        };
    }

    internal static bool IsDisagreement(JsonElement s) =>
        Get(s, "status").ToString() == "analyzed" &&
        Get(s, "agreesWithFirst").ValueKind == JsonValueKind.False;

    internal static bool IsAgreement(JsonElement s) =>
        Get(s, "status").ToString() == "analyzed" &&
        Get(s, "agreesWithFirst").ValueKind == JsonValueKind.True;

    internal static string StripMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return System.Text.RegularExpressions.Regex.Replace(text, @"\[/?[a-zA-Z0-9_=#]+\]", "").Trim();
    }

    internal static (string EventTitle, string PageDesc, (int RowIndex, string Title, string Desc)[] Options)? ExtractEventInfo(JsonElement s)
    {
        if (Get(s, "kind").ToString() != "Event") return null;
        var rows = Items(Get(s, "rows"));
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

            string optTitle = StripMarkup(Loc("events", label + ".title", ItemName(label)));
            string optDesc = StripMarkup(Loc("events", label + ".description", ""));
            options.Add((i, optTitle, optDesc));
        }
        if (options.Count == 0) return null;
        string eventTitle = eventId != null ? StripMarkup(Loc("events", eventId + ".title", eventId)) : "事件";
        string pageDesc = pagePrefix != null ? StripMarkup(Loc("events", pagePrefix + ".description", "")) : "";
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
            phases[i] = Get(s, "kind").ToString() switch
            {
                "Map" => "路线选择",
                "Shop" => "商店",
                "Combat" => "战斗过程",
                "Reward" or "CardReward" => room is "Monster" or "Elite" or "Boss" || prior is "战斗过程" or "战后奖励" ? "战后奖励" : "房间奖励",
                "CardSelect" when prior is "战斗过程" or "战后奖励" or "商店" or "事件" or "火堆" or "房间奖励" => prior,
                "CardSelect" => room switch { "Shop" => "商店", "Event" => "事件", "RestSite" => "火堆", _ => "选牌" },
                _ => Kind(s)
            };
        }
        return phases;
    }
}
