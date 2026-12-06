"""Offline transitions for v114 shops whose effects are determined by public state."""

import copy
from functools import lru_cache
import json
from pathlib import Path
import struct

import numpy as np

from spire.proto import card_content_key, check_frame, fnv1a32, parse_frame
from spire.schema import (
    ActionCol as A,
    CardCol as C,
    DATA_OFFSET,
    DIR_OFFSET,
    GLOBAL_OFFSET,
    G,
    H,
    ItemZone,
    OptionCol as O,
    OptionFlag as F,
    PotionCol as P,
    RelicCol as R,
    SeatCol as S,
    Table as T,
    Verb,
)


class Unsupported(ValueError):
    pass


# Verified v114 shop relics whose pickup requires true RNG (potions / card rewards / random upgrades).
PICKUP_SPECIAL_RELICS = {
    "CAULDRON",
    "ORRERY",
    "WAR_PAINT",
    "WHETSTONE",
}
# Verified v114 Egg relics: buying one in a shop upgrades matching cards bought later in the same shop.
EGG_CARD_TYPES = {
    "MOLTEN_EGG": "Attack",
    "TOXIC_EGG": "Skill",
    "FROZEN_EGG": "Power",
}
# Verified v114 deck-enchantment shop relics: (enchant_name, amount, max_cards, allowed_card_types)
ENCHANT_RELICS = {
    "GNARLED_HAMMER": ("SHARP", 3, 3, {"Attack"}),
    "KIFUDA": ("ADROIT", 3, 3, {"Attack", "Skill", "Power"}),
    "PUNCH_DAGGER": ("MOMENTUM", 5, 1, {"Attack"}),
    "ROYAL_STAMP": ("ROYALLY_APPROVED", 1, 1, {"Attack", "Skill"}),
}


@lru_cache(maxsize=1)
def _card_catalog():
    path = Path(__file__).resolve().parents[1] / "vendor" / "spire-advisor" / "vocab" / "catalog.json"
    return json.loads(path.read_text(encoding="utf-8"))["categories"]["card"]


def card_meta(card_id: int):
    entries = _card_catalog().get(str(int(card_id)))
    if not entries:
        return None, 0
    base = entries[0]
    return base.get("type"), int(base.get("max_upgrade_level", 0))
# Verified v114 relics whose only pickup effect is deterministic CreatureCmd.GainMaxHp(val).
MAX_HP_RELICS = {
    "STRAWBERRY": 7,
    "PEAR": 10,
    "MANGO": 14,
    "FAKE_MANGO": 3,
}
# Verified v114 PotionUsage.AnyTime potions (all other potions have no out-of-combat use action).
OUT_OF_COMBAT_POTIONS = {
    "AMBERGRIS",
    "BLOOD_POTION",
    "ENTROPIC_BREW",
    "FOUL_POTION",
    "FRUIT_JUICE",
}


def pack(frame, tables, *, globals_update=None, extensions=None, step_offset=1):
    prefix = bytearray(frame.payload[:DATA_OFFSET])
    for col, value in (globals_update or {}).items():
        struct.pack_into("<i", prefix, GLOBAL_OFFSET + int(col) * 4, int(value))
    payload = bytearray()
    for i, table in enumerate(tables):
        raw = table.astype("<i4", copy=False).tobytes()
        struct.pack_into(
            "<iiiiI",
            prefix,
            DIR_OFFSET + i * 20,
            i,
            len(table),
            table.shape[1],
            DATA_OFFSET + len(payload),
            fnv1a32(raw),
        )
        payload.extend(raw)
    # Retain untouched extension data and rebuild absolute directory offsets.
    cursor = 4 * (frame.offsets[-1] + frame.rows[-1] * frame.actions.shape[1])
    while cursor < len(frame.payload):
        tid, rows, cols, offset, hash32 = struct.unpack_from("<iiiiI", frame.payload, cursor)
        if offset != cursor + 20:
            raise Unsupported("扩展观察格式不兼容")
        cursor = offset + rows * cols * 4
        data = frame.payload[offset:cursor]
        if extensions and tid in extensions:
            data = np.asarray(extensions[tid], dtype="<i4").reshape(-1, cols).tobytes()
            rows, hash32 = len(data) // (cols * 4), fnv1a32(data)
        payload.extend(struct.pack("<iiiiI", tid, rows, cols, DATA_OFFSET + len(payload) + 20, hash32))
        payload.extend(data)
    for col, value in (
        (H.STEP_ID, frame.step_id + step_offset),
        (H.N_ACTIONS, len(tables[T.ACTIONS])),
        (H.FRAME_BYTES, DATA_OFFSET + len(payload)),
    ):
        struct.pack_into("<i", prefix, int(col) * 4, value)
    raw = bytes(prefix + payload)
    check_frame(parse_frame(raw, verify_hashes=True))
    return raw


def transition(frame, index, vocab, costs, *, remove=None, new_eggs=None):
    tables = [t.copy() for t in frame.tables]
    seat, options = tables[T.SEATS][0], tables[T.OPTIONS]
    verb, _, src, target, *_ = frame.actions[index]
    owned = {vocab.name("relic", int(x[R.RELIC_ID])) for x in tables[T.RELICS] if x[R.ZONE] == ItemZone.OWNED}
    if "THE_COURIER" in owned and verb == Verb.CHOOSE_OPTION and options[target, O.REF_TABLE] >= 0:
        raise Unsupported("送货员补货需要独立的商店随机状态")
    if (
        frame.sr_rows > 0
        or any((frame.pub_rows or ())[1:])
        or any(frame.c5_rows or ())
        or any(frame.c6_rows or ())
        or len(tables[T.REFS])
        or frame.n_seats != 1
    ):
        raise Unsupported("本店的附加观察尚未支持独立结算")
    if any(a[A.VERB] not in (5, 11, 13) for a in frame.actions):
        raise Unsupported("本店含额外操作")
    available = set(
        np.flatnonzero(
            (options[:, O.FLAGS] & int(F.STOCKED | F.AFFORDABLE | F.LOCKED)) == int(F.STOCKED | F.AFFORDABLE)
        )
    )
    observed = {int(a[A.SRC_ROW]) for a in frame.actions if a[A.VERB] == Verb.CHOOSE_OPTION}
    if available != observed:
        raise Unsupported("本店有额外的购买限制")
    ids = {
        T.CARDS: (C.VAR_OFF, C.VAR_CNT),
        T.RELICS: (R.VAR_OFF, R.VAR_CNT),
        T.POTIONS: (P.VAR_OFF, P.VAR_CNT),
    }
    # Keep the item's vars with it when moving an offer into the deck or belt.
    old_vars = tables[T.VARS]
    if any(int(v[0]) not in ids for v in old_vars):
        raise Unsupported("存在额外的动态属性")
    groups = {}
    for table, (off, cnt) in ids.items():
        groups[table] = [
            (j, row, old_vars[row[off] : row[off] + row[cnt]].copy()) for j, row in enumerate(tables[table])
        ]
    potions = groups[T.POTIONS]
    owned_slots = {r[P.SLOT] for _, r, _ in potions if r[P.ZONE] == ItemZone.OWNED}
    if verb == Verb.DISCARD_POTION and src == T.POTIONS:
        potions[:] = [item for item in potions if item[0] != target]
    elif verb == Verb.CHOOSE_OPTION and src == T.OPTIONS:
        offer = options[target]
        table, j = int(offer[O.REF_TABLE]), int(offer[O.REF_ROW])
        if remove is not None:
            _, card, _ = groups[T.CARDS][remove]
            if card[C.ZONE] != 6:
                raise Unsupported("待删牌位置无效")
            card[C.COUNT] -= 1
            if card[C.COUNT] == 0:
                groups[T.CARDS].pop(remove)
            seat[S.DECK_COUNT] -= 1
        elif table not in ids:
            raise Unsupported("删牌或额外选项需要独立选牌结算")
        row = groups[table][j][1] if table in ids else None
        if table == T.POTIONS:
            if vocab.name("potion", int(row[P.POTION_ID])) in OUT_OF_COMBAT_POTIONS:
                raise Unsupported("该药水可在局外使用，暂不支持独立结算")
            free = sorted(set(range(seat[S.POTION_SLOTS])) - owned_slots)
            if not free:
                raise Unsupported("药水栏已满")
            row[P.ZONE], row[P.SLOT], row[P.FLAGS] = ItemZone.OWNED, free[0], 2
        elif table == T.RELICS:
            relic_name = vocab.name("relic", int(row[R.RELIC_ID]))
            if relic_name in MAX_HP_RELICS:
                gain = MAX_HP_RELICS[relic_name]
                seat[S.MAX_HP] += gain
                seat[S.HP] += gain
            elif relic_name == "LEES_WAFFLE":
                seat[S.MAX_HP] += 7
                seat[S.HP] = seat[S.MAX_HP]
            elif relic_name == "POTION_BELT":
                seat[S.POTION_SLOTS] += 2
            elif relic_name == "MEMBERSHIP_CARD":
                for idx_opt, opt in enumerate(options):
                    if idx_opt != target and (int(opt[O.FLAGS]) & int(F.STOCKED)) and opt[O.PRICE] > 0:
                        discounted = int(opt[O.PRICE]) // 2
                        opt[O.PRICE] = discounted
                        costs[idx_opt] = discounted
            elif relic_name in PICKUP_SPECIAL_RELICS:
                raise Unsupported("该遗物的获得效果需要随机状态或选牌弹窗结算")
            row[R.ZONE], row[R.POS] = ItemZone.OWNED, len(owned)
        elif table == T.CARDS:
            if new_eggs:
                ctype, max_upg = card_meta(int(row[C.CARD_ID]))
                if ctype in new_eggs and int(row[C.UPGRADE_LEVEL]) == 0 and max_upg >= 1:
                    row[C.UPGRADE_LEVEL] = 1
            row[C.ZONE], row[C.POS] = 6, -1
            seat[S.DECK_COUNT] += 1
            if "LUCKY_FYSH" in owned:
                seat[S.GOLD] += 15
                if "DRAGON_FRUIT" in owned:
                    seat[S.MAX_HP] += 1
                    seat[S.HP] += 1
        seat[S.GOLD] -= offer[O.PRICE]
        offer[O.FLAGS] &= ~int(F.STOCKED | F.LOCKED)
        offer[O.PRICE] = offer[O.REF_TABLE] = offer[O.REF_ROW] = -1
    else:
        raise Unsupported("需要独立结算此操作")
    groups[T.POTIONS].sort(key=lambda x: (x[1][P.ZONE], x[1][P.SLOT]))
    groups[T.RELICS].sort(key=lambda x: (x[1][R.ZONE], x[1][R.POS]))

    def card_key(item):
        _, r, v = item
        return (int(r[C.ZONE]), card_content_key(r, v) if r[C.ZONE] == 6 else (int(r[C.POS]),))

    groups[T.CARDS].sort(key=card_key)
    unique = []
    for item in groups[T.CARDS]:
        if unique and item[1][C.ZONE] == 6 and card_key(unique[-1]) == card_key(item):
            unique[-1][1][C.COUNT] += item[1][C.COUNT]
        else:
            unique.append(item)
    groups[T.CARDS] = unique
    # VARS is canonical by owner table and row.
    variables, batches = [], []
    for table, items in groups.items():
        off, cnt = ids[table]
        lookup = {}
        for new, (old, r, v) in enumerate(items):
            lookup[old] = new
            batches.append((table, new, r, off, v))
        for option in options:
            if option[O.REF_TABLE] == table:
                option[O.REF_ROW] = lookup[option[O.REF_ROW]]
    for _, new, row, off, v in batches:
        row[off] = len(variables) if len(v) else -1
        v[:, 1] = new
        variables.extend(v)
    for table, items in groups.items():
        tables[table] = np.asarray([r for _, r, _ in items], dtype="<i4").reshape(-1, tables[table].shape[1])
    tables[T.VARS] = np.asarray(variables, dtype="<i4").reshape(-1, old_vars.shape[1])
    belt = [(j, r) for j, r in enumerate(tables[T.POTIONS]) if r[P.ZONE] == ItemZone.OWNED]
    actions = [[5, 0, T.POTIONS, j, -1, 0, 0] for j, r in belt if r[P.FLAGS] & 2]
    for j, r in enumerate(options):
        enough = costs[j] <= seat[S.GOLD]
        if enough:
            r[O.FLAGS] |= int(F.AFFORDABLE)
        else:
            r[O.FLAGS] &= ~int(F.AFFORDABLE)
        stocked = bool(r[O.FLAGS] & int(F.STOCKED))
        full = r[O.REF_TABLE] == T.POTIONS and len(belt) >= seat[S.POTION_SLOTS]
        if full:
            r[O.FLAGS] |= int(F.LOCKED)
        else:
            r[O.FLAGS] &= ~int(F.LOCKED)
        if stocked and enough and not full:
            actions.append([11, 0, T.OPTIONS, j, -1, 0, 0])
    actions.append([13, 0, -1, -1, -1, 0, 0])
    tables[T.ACTIONS] = np.asarray(actions, dtype="<i4")
    if remove is not None:
        public = frame.pub_run.copy()
        public[0, 0] += 1
        public[0, 1] += 50 if frame.glob[G.ASCENSION] >= 6 else 25
        return pack(frame, tables, step_offset=2, extensions={21: public})
    return pack(frame, tables)


def deck_select_prompt(frame, *, prompt_key=7, sel_min=1, sel_max=1, sel_flags=6,
                       allowed_types=None, require_unenchanted=False, enchant_id=0, enchant_amount=0):
    tables = [t.copy() for t in frame.tables]
    source_vars = tables[T.VARS]
    variables = []
    cards = [r.copy() for r in tables[T.CARDS] if r[C.ZONE] == 6]
    choices = []
    for i, card in enumerate(cards):
        if allowed_types is not None:
            ctype, _ = card_meta(int(card[C.CARD_ID]))
            if ctype not in allowed_types:
                continue
        if require_unenchanted and int(card[C.ENCHANT_ID]) > 1:
            continue
        option = card.copy()
        option[C.ZONE], option[C.LINK_ROW], option[C.AUX] = 7, i, 8
        choices.append(option)
    if not choices:
        return None
    cards.extend(choices)
    actions = [[7, 0, T.CARDS, i, -1, 0, 0] for i, r in enumerate(cards) if r[C.ZONE] == 7]
    if sel_min == 0 or prompt_key == 7:
        actions.append([9, 0, -1, -1, -1, 0, 0])
    menu = []
    for option in tables[T.OPTIONS]:
        flags = int(option[O.FLAGS])
        if not flags & F.STOCKED:
            continue
        t, j = int(option[O.REF_TABLE]), int(option[O.REF_ROW])
        cat, model, amount, kind = 0, 0, -1, 8
        if t == T.CARDS:
            cat, kind = 1, 5
            model, amount = tables[t][j, [C.CARD_ID, C.UPGRADE_LEVEL]]
        elif t == T.RELICS:
            cat, kind, model = 2, 6, tables[t][j, R.RELIC_ID]
        elif t == T.POTIONS:
            cat, kind, model = 3, 7, tables[t][j, P.POTION_ID]
        bits = (
            8
            | (1 if flags & F.AFFORDABLE else 0)
            | (2 if flags & F.ON_SALE else 0)
            | (0 if flags & F.LOCKED else 4)
        )
        menu.append([7, kind, cat, model, option[O.PRICE], amount, bits, option[O.POS]])
    for t, items, off in [
        (T.CARDS, cards, C.VAR_OFF),
        (T.RELICS, [r for r in tables[T.RELICS] if r[R.ZONE] == 1], R.VAR_OFF),
        (T.POTIONS, [r for r in tables[T.POTIONS] if r[P.ZONE] == 1], P.VAR_OFF),
    ]:
        for i, r in enumerate(items):
            v = source_vars[r[off] : r[off] + r[off + 1]].copy()
            v[:, 1] = i
            r[off] = len(variables) if len(v) else -1
            variables.extend(v)
        tables[t] = np.asarray(items, dtype="<i4").reshape(-1, tables[t].shape[1])
    tables[T.VARS] = np.asarray(variables, dtype="<i4").reshape(-1, source_vars.shape[1])
    tables[T.OPTIONS] = tables[T.OPTIONS][:0]
    tables[T.ACTIONS] = np.asarray(actions, dtype="<i4")
    return pack(
        frame,
        tables,
        globals_update={
            G.KIND: 3,
            G.KIND_SUB: 10,
            G.PROMPT_KEY: prompt_key,
            G.SEL_MIN: min(sel_min, len(choices)),
            G.SEL_MAX: min(sel_max, len(choices)),
            G.SEL_FLAGS: sel_flags,
            G.SEL_ENCHANT_ID: enchant_id,
            G.SEL_ENCHANT_AMOUNT: enchant_amount,
        },
        extensions={26: menu},
    )


def apply_deck_mutation(frame, vocab, *, duplicate_link=None, enchant_links=None, enchant_id=0, enchant_amount=0):
    """Apply Dolly's Mirror duplication or relic enchantment onto deck cards in a shop frame."""
    tables = [t.copy() for t in frame.tables]
    seat = tables[T.SEATS][0]
    old_vars = tables[T.VARS]
    ids = {
        T.CARDS: (C.VAR_OFF, C.VAR_CNT),
        T.RELICS: (R.VAR_OFF, R.VAR_CNT),
        T.POTIONS: (P.VAR_OFF, P.VAR_CNT),
    }
    groups = {
        t: [(j, row, old_vars[row[off] : row[off] + row[cnt]].copy()) for j, row in enumerate(tables[t])]
        for t, (off, cnt) in ids.items()
    }
    deck_indices = [idx for idx, (_, r, _) in enumerate(groups[T.CARDS]) if r[C.ZONE] == 6]
    if duplicate_link is not None and 0 <= duplicate_link < len(deck_indices):
        gi = deck_indices[duplicate_link]
        groups[T.CARDS][gi][1][C.COUNT] += 1
        seat[S.DECK_COUNT] += 1
    if enchant_links:
        for link in enchant_links:
            if not (0 <= link < len(deck_indices)):
                continue
            gi = deck_indices[link]
            old_idx, row, v = groups[T.CARDS][gi]
            if row[C.COUNT] > 1:
                row[C.COUNT] -= 1
                cloned = row.copy()
                cloned[C.COUNT] = 1
                cloned[C.ENCHANT_ID] = enchant_id
                cloned[C.ENCHANT_AMOUNT] = enchant_amount
                cloned[C.ENCHANT_STATUS] = 1
                groups[T.CARDS].append((-1, cloned, v.copy()))
            else:
                row[C.ENCHANT_ID] = enchant_id
                row[C.ENCHANT_AMOUNT] = enchant_amount
                row[C.ENCHANT_STATUS] = 1

    def card_key(item):
        _, r, v = item
        return (int(r[C.ZONE]), card_content_key(r, v) if r[C.ZONE] == 6 else (int(r[C.POS]),))

    groups[T.CARDS].sort(key=card_key)
    unique = []
    for item in groups[T.CARDS]:
        if unique and item[1][C.ZONE] == 6 and card_key(unique[-1]) == card_key(item):
            unique[-1][1][C.COUNT] += item[1][C.COUNT]
        else:
            unique.append(item)
    groups[T.CARDS] = unique

    options = tables[T.OPTIONS]
    variables, batches = [], []
    for table, items in groups.items():
        off, cnt = ids[table]
        lookup = {}
        for new, (old, r, v) in enumerate(items):
            if old >= 0:
                lookup[old] = new
            batches.append((table, new, r, off, v))
        for option in options:
            if option[O.REF_TABLE] == table and int(option[O.REF_ROW]) in lookup:
                option[O.REF_ROW] = lookup[int(option[O.REF_ROW])]
    for _, new, row, off, v in batches:
        row[off] = len(variables) if len(v) else -1
        if len(v):
            v[:, 1] = new
            variables.extend(v)
    for table, items in groups.items():
        tables[table] = np.asarray([r for _, r, _ in items], dtype="<i4").reshape(-1, tables[table].shape[1])
    tables[T.VARS] = np.asarray(variables, dtype="<i4").reshape(-1, old_vars.shape[1])
    return pack(frame, tables, step_offset=1)


def removal_prompt(frame):
    tables = [t.copy() for t in frame.tables]
    source_vars = tables[T.VARS]
    variables = []
    cards = [r.copy() for r in tables[T.CARDS] if r[C.ZONE] == 6]
    choices = []
    for i, card in enumerate(cards):
        # v114 IsRemovable checks the effective Eternal keyword (HookCache bit 6).
        if int(card[C.KEYWORD_BITS]) & (1 << 6):
            continue
        option = card.copy()
        option[C.ZONE], option[C.LINK_ROW], option[C.AUX] = 7, i, 8
        choices.append(option)
    cards.extend(choices)
    actions = [[7, 0, T.CARDS, i, -1, 0, 0] for i, r in enumerate(cards) if r[C.ZONE] == 7]
    actions.append([9, 0, -1, -1, -1, 0, 0])
    menu = []
    for option in tables[T.OPTIONS]:
        flags = int(option[O.FLAGS])
        if not flags & F.STOCKED:
            continue
        t, j = int(option[O.REF_TABLE]), int(option[O.REF_ROW])
        cat, model, amount, kind = 0, 0, -1, 8
        if t == T.CARDS:
            cat, kind = 1, 5
            model, amount = tables[t][j, [C.CARD_ID, C.UPGRADE_LEVEL]]
        elif t == T.RELICS:
            cat, kind, model = 2, 6, tables[t][j, R.RELIC_ID]
        elif t == T.POTIONS:
            cat, kind, model = 3, 7, tables[t][j, P.POTION_ID]
        bits = (
            8
            | (1 if flags & F.AFFORDABLE else 0)
            | (2 if flags & F.ON_SALE else 0)
            | (0 if flags & F.LOCKED else 4)
        )
        menu.append([7, kind, cat, model, option[O.PRICE], amount, bits, option[O.POS]])
    for t, items, off in [
        (T.CARDS, cards, C.VAR_OFF),
        (T.RELICS, [r for r in tables[T.RELICS] if r[R.ZONE] == 1], R.VAR_OFF),
        (T.POTIONS, [r for r in tables[T.POTIONS] if r[P.ZONE] == 1], P.VAR_OFF),
    ]:
        for i, r in enumerate(items):
            v = source_vars[r[off] : r[off] + r[off + 1]].copy()
            v[:, 1] = i
            r[off] = len(variables) if len(v) else -1
            variables.extend(v)
        tables[t] = np.asarray(items, dtype="<i4").reshape(-1, tables[t].shape[1])
    tables[T.VARS] = np.asarray(variables, dtype="<i4").reshape(-1, source_vars.shape[1])
    tables[T.OPTIONS] = tables[T.OPTIONS][:0]
    tables[T.ACTIONS] = np.asarray(actions, dtype="<i4")
    return pack(
        frame,
        tables,
        globals_update={
            G.KIND: 3,
            G.KIND_SUB: 10,
            G.PROMPT_KEY: 7,
            G.SEL_MIN: 1,
            G.SEL_MAX: 1,
            G.SEL_FLAGS: 6,
        },
        extensions={26: menu},
    )


def recorded_payment(before, after, action, record, vocab):
    """Older journals may omit a separate discard. Require the expected belt and gold."""

    def belt(frame):
        return {
            int(p[P.SLOT]): vocab.name("potion", int(p[P.POTION_ID]))
            for p in frame.tables[T.POTIONS]
            if p[P.ZONE] == ItemZone.OWNED
        }

    expected = belt(before)
    if record["verb"] == Verb.DISCARD_POTION:
        expected.pop(record["slot"], None)
    elif record["verb"] == Verb.CHOOSE_OPTION:
        offer = before.tables[T.OPTIONS][action[A.SRC_ROW]]
        if offer[O.REF_TABLE] == T.POTIONS:
            free = sorted(set(range(int(before.tables[T.SEATS][0, S.POTION_SLOTS]))) - expected.keys())
            if not free:
                return False
            expected[free[0]] = record["item"]
    return (
        expected == belt(after)
        and record["gold"] - record.get("price", 0) == after.tables[T.SEATS][0, S.GOLD]
    )


def simulate(engine, game, raw, vocab, opening, following=None):
    branch = game + "/shop"
    steps = []
    result = {"status": "partial", "steps": steps}
    try:
        frame = parse_frame(raw)
        if frame.header[H.N_TABLES] != 32 or frame.vocab_hash != vocab.hash:
            raise Unsupported("商店推演尚未验证此编码版本")
        costs = frame.tables[T.OPTIONS][:, O.PRICE].copy()
        if not len(costs) or min(costs) < 0:
            raise Unsupported("缺少完整初始货架")
        if opening:
            from review import shop_snapshot

            snapshot = shop_snapshot(raw)
            if (opening["gold"], opening["belt"], opening["capacity"]) != (
                snapshot["gold"],
                snapshot["belt"],
                snapshot["capacity"],
            ) or any(
                [e.get(k) for k in ("slot", "section", "price", "item")]
                != [s.get(k) for k in ("slot", "section", "price", "item")]
                for e, s in zip(opening["entries"], snapshot["entries"], strict=True)
            ):
                raise Unsupported("开店与首次决策的局面不同")
        # Pending frame/sample are immutable inputs. Fork only the mutable trackers.
        state = copy.copy(engine.games[game])
        if state.history is not None:
            state.history = state.history.fork()
        if state.cycle is not None:
            state.cycle = copy.deepcopy(state.cycle)
        engine.games[branch] = state
        if game in engine.ux_guard._ep:
            engine.ux_guard._ep[branch] = copy.deepcopy(engine.ux_guard._ep[game])
        new_eggs = set()
        for _ in range(40):
            row = state.pending_recommended
            action = frame.actions[row]
            gold = int(frame.tables[T.SEATS][0, S.GOLD])
            verb = int(action[A.VERB])
            record = dict(verb=verb, gold=gold)
            if verb == Verb.PROCEED:
                steps.append(record)
                result["status"] = "complete"
                return result
            if verb == Verb.CHOOSE_OPTION:
                opt = frame.tables[T.OPTIONS][action[A.SRC_ROW]]
                table, j = int(opt[O.REF_TABLE]), int(opt[O.REF_ROW])
                names = {
                    T.CARDS: ("card", C.CARD_ID),
                    T.RELICS: ("relic", R.RELIC_ID),
                    T.POTIONS: ("potion", P.POTION_ID),
                }
                name = "MerchantCardRemovalEntry"
                if table in names:
                    category, col = names[table]
                    name = vocab.name(category, int(frame.tables[table][j, col]))
                record.update(item=name, price=int(opt[O.PRICE]))
            elif verb == Verb.DISCARD_POTION:
                potion = frame.tables[T.POTIONS][action[A.SRC_ROW]]
                record.update(item=vocab.name("potion", int(potion[P.POTION_ID])), slot=int(potion[P.SLOT]))
            result["pending"] = record
            observed = (
                following(int(row))
                if following and record.get("item") != "MerchantCardRemovalEntry"
                else None
            )
            if observed is not None and not recorded_payment(
                frame, parse_frame(observed), action, record, vocab
            ):
                observed = None
            if observed is None:
                following = None  # A diverged branch can never rejoin the recorded trajectory.
            if observed is not None:
                raw = observed
                next_costs = parse_frame(raw).tables[T.OPTIONS][:, O.PRICE]
                if len(costs) != len(next_costs):
                    raise Unsupported("货位结构变化")
                costs = np.where(next_costs >= 0, next_costs, costs)
            elif record.get("item") == "MerchantCardRemovalEntry":
                prompt = removal_prompt(frame)
                response = engine.infer(
                    req_id=frame.step_id + 1, game=branch, frame_bytes=prompt, prev_action=int(row)
                )
                if not response.get("ok") or response.get("trackers_reset"):
                    raise Unsupported("删牌模型上下文不连续")
                selection = parse_frame(prompt)
                selected = int(state.pending_recommended)
                action = selection.actions[selected]
                if action[A.VERB] == 9:
                    record["cancelled"] = True
                    raw = pack(frame, frame.tables, step_offset=2)
                else:
                    card = selection.tables[T.CARDS][action[A.SRC_ROW]]
                    raw = transition(frame, row, vocab, costs, remove=int(card[C.LINK_ROW]))
                    record["removed"] = vocab.name("card", int(card[C.CARD_ID]))
                    record["upgrade"] = int(card[C.UPGRADE_LEVEL])
                row = selected
            else:
                item_name = record.get("item")
                raw = transition(frame, row, vocab, costs, new_eggs=new_eggs)
                if item_name in EGG_CARD_TYPES:
                    new_eggs.add(EGG_CARD_TYPES[item_name])
                elif item_name == "DOLLYS_MIRROR":
                    after_buy = parse_frame(raw)
                    prompt = deck_select_prompt(after_buy, prompt_key=4, sel_min=1, sel_max=1, sel_flags=2)
                    if prompt is not None:
                        response = engine.infer(req_id=after_buy.step_id + 1, game=branch, frame_bytes=prompt, prev_action=int(row))
                        if not response.get("ok") or response.get("trackers_reset"):
                            raise Unsupported("多利之镜选牌模型上下文不连续")
                        selection = parse_frame(prompt)
                        selected = int(state.pending_recommended)
                        sel_act = selection.actions[selected]
                        if sel_act[A.VERB] == 7:
                            card = selection.tables[T.CARDS][sel_act[A.SRC_ROW]]
                            raw = apply_deck_mutation(after_buy, vocab, duplicate_link=int(card[C.LINK_ROW]))
                            record["duplicated"] = vocab.name("card", int(card[C.CARD_ID]))
                            record["upgrade"] = int(card[C.UPGRADE_LEVEL])
                        row = selected
                elif item_name in ENCHANT_RELICS:
                    ench_name, ench_amt, max_cards, allowed_types = ENCHANT_RELICS[item_name]
                    ench_id = vocab.id("enchantment", ench_name)
                    after_buy = parse_frame(raw)
                    prompt = deck_select_prompt(
                        after_buy,
                        prompt_key=9,
                        sel_min=0 if max_cards > 1 else 1,
                        sel_max=max_cards,
                        sel_flags=6 if max_cards > 1 else 2,
                        allowed_types=allowed_types,
                        require_unenchanted=True,
                        enchant_id=ench_id,
                        enchant_amount=ench_amt,
                    )
                    if prompt is not None:
                        response = engine.infer(req_id=after_buy.step_id + 1, game=branch, frame_bytes=prompt, prev_action=int(row))
                        if not response.get("ok") or response.get("trackers_reset"):
                            raise Unsupported("附魔遗物选牌模型上下文不连续")
                        selection = parse_frame(prompt)
                        ranked_actions = sorted(
                            [a for a in response["actions"] if not a["banned"]],
                            key=lambda a: (a["row"] != int(state.pending_recommended), -a["prob"]),
                        )
                        chosen_links, chosen_names = [], []
                        for a_info in ranked_actions:
                            sel_act = selection.actions[int(a_info["row"])]
                            if sel_act[A.VERB] != 7:
                                continue
                            card = selection.tables[T.CARDS][sel_act[A.SRC_ROW]]
                            link = int(card[C.LINK_ROW])
                            if link not in chosen_links:
                                chosen_links.append(link)
                                chosen_names.append(vocab.name("card", int(card[C.CARD_ID])))
                            if len(chosen_links) >= max_cards:
                                break
                        if chosen_links:
                            raw = apply_deck_mutation(
                                after_buy, vocab,
                                enchant_links=chosen_links,
                                enchant_id=ench_id,
                                enchant_amount=ench_amt,
                            )
                            record["enchanted"] = chosen_names
                        row = int(state.pending_recommended)
            steps.append(result.pop("pending"))
            frame = parse_frame(raw)
            response = engine.infer(req_id=frame.step_id, game=branch, frame_bytes=raw, prev_action=int(row))
            if not response.get("ok") or response.get("trackers_reset"):
                raise Unsupported("分支模型上下文不连续")
        raise Unsupported("购物操作达到步数上限")
    except (ValueError, RuntimeError, KeyError, TypeError, IndexError, AssertionError) as exc:
        result["reason"] = str(exc)
        return result
    finally:
        engine.reset_game(branch)
