"""Offline transitions for v114 shops whose effects are determined by public state."""

import copy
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


# Verified v114 relics without shop, gold, potion or deck-acquisition triggers.
PASSIVE = {
    "BOUND_PHYLACTERY",
    "CURSED_PEARL",
    "CHOSEN_CHEESE",
    "RINGING_TRIANGLE",
    "CENTENNIAL_PUZZLE",
    "FUNERARY_MASK",
    "BURNING_BLOOD",
    "CRACKED_CORE",
    "RING_OF_THE_SNAKE",
}
PASSIVE.update(
    {
        "AMETHYST_AUBERGINE",
        "BAG_OF_MARBLES",
        "BAG_OF_PREPARATION",
        "BLOOD_VIAL",
        "CANDELABRA",
        "FAKE_HAPPY_FLOWER",
        "FAKE_MANGO",
        "FUR_COAT",
        "GOLDEN_PEARL",
        "GOLD_PLATED_CABLES",
        "GORGET",
        "HAPPY_FLOWER",
        "HORN_CLEAT",
        "JUZU_BRACELET",
        "LANTERN",
        "LARGE_CAPSULE",
        "LETTER_OPENER",
        "MEAL_TICKET",
        "MINIATURE_CANNON",
        "NEOWS_BONES",
        "NUTRITIOUS_SOUP",
        "PAELS_CLAW",
        "PANTOGRAPH",
        "PEAR",
        "PEN_NIB",
        "PERMAFROST",
        "PRECISE_SCISSORS",
        "RAINBOW_RING",
        "RAZOR_TOOTH",
        "RED_MASK",
        "REGAL_PILLOW",
        "RIPPLE_BASIN",
        "RUNIC_PYRAMID",
        "SHOVEL",
        "SILKEN_TRESS",
        "STONE_HUMIDIFIER",
        "STRAWBERRY",
        "STRIKE_DUMMY",
        "TEA_OF_DISCOURTESY",
        "TOY_BOX",
        "TUNING_FORK",
        "TWISTED_FUNNEL",
        "VAJRA",
        "VAMBRACE",
        "VENERABLE_TEA_SET",
        "WAR_PAINT",
        "WHETSTONE",
        "YUMMY_COOKIE",
    }
)
ACQUIRE_PASSIVE = {
    "AMETHYST_AUBERGINE",
    "BAG_OF_MARBLES",
    "BAG_OF_PREPARATION",
    "BLOOD_VIAL",
    "CANDELABRA",
    "CENTENNIAL_PUZZLE",
    "FUNERARY_MASK",
    "GOLD_PLATED_CABLES",
    "HORN_CLEAT",
    "JUZU_BRACELET",
    "LANTERN",
    "MINIATURE_CANNON",
    "PANTOGRAPH",
    "RAZOR_TOOTH",
    "RED_MASK",
    "RINGING_TRIANGLE",
    "RUNIC_PYRAMID",
    "SHOVEL",
    "STONE_HUMIDIFIER",
    "STRIKE_DUMMY",
    "TEA_OF_DISCOURTESY",
    "TWISTED_FUNNEL",
    "VAJRA",
}
ORDINARY_CARDS = {
    "ACCELERANT",
    "AFTERLIFE",
    "ALCHEMIZE",
    "ANTICIPATE",
    "AUTOMATION",
    "BACKFLIP",
    "BACKSTAB",
    "BALL_LIGHTNING",
    "BARRAGE",
    "BEAM_CELL",
    "BEAT_DOWN",
    "BLIGHT_STRIKE",
    "BOOST_AWAY",
    "BULK_UP",
    "CALAMITY",
    "CALCIFY",
    "CHARGE_BATTERY",
    "CHILL",
    "COLD_SNAP",
    "COMPACT",
    "COOLHEADED",
    "DANSE_MACABRE",
    "DARK_SHACKLES",
    "DASH",
    "DEADLY_POISON",
    "DEATH_MARCH",
    "DEBILITATE",
    "DEFLECT",
    "DEFY",
    "DIRGE",
    "DODGE_AND_ROLL",
    "DRAMATIC_ENTRANCE",
    "ECHOING_SLASH",
    "ENTROPY",
    "EXPOSE",
    "FASTEN",
    "FEAR",
    "FERAL",
    "FETCH",
    "FINESSE",
    "FLASH_OF_STEEL",
    "FOCUSED_STRIKE",
    "FOOTWORK",
    "GLASSWORK",
    "GOLD_AXE",
    "GO_FOR_THE_EYES",
    "GRAVEBLAST",
    "GRAVE_WARDEN",
    "HAILSTORM",
    "HIDDEN_GEM",
    "HIGH_FIVE",
    "HOLOGRAM",
    "INVOKE",
    "JACKPOT",
    "JACK_OF_ALL_TRADES",
    "LEADING_STRIKE",
    "LEAP",
    "LETHALITY",
    "LIGHTNING_ROD",
    "MAYHEM",
    "MIND_BLAST",
    "NEGATIVE_PULSE",
    "NOSTALGIA",
    "NOXIOUS_FUMES",
    "PAGESTORM",
    "PANIC_BUTTON",
    "PARSE",
    "PIERCING_WAIL",
    "POKE",
    "POUNCE",
    "PRECISE_CUT",
    "PRODUCTION",
    "PROWESS",
    "PULL_AGGRO",
    "PUTREFY",
    "REFRACT",
    "REND",
    "RESTLESSNESS",
    "ROLLING_BOULDER",
    "SALVO",
    "SCAVENGE",
    "SECRET_TECHNIQUE",
    "SECRET_WEAPON",
    "SHOCKWAVE",
    "SIC_EM",
    "SIDESTEP",
    "SLEIGHT_OF_FLESH",
    "SNAP",
    "SOW",
    "SPEEDSTER",
    "SPLASH",
    "SUBROUTINE",
    "SUCKER_PUNCH",
    "TESLA_COIL",
    "THE_BOMB",
    "THE_GAMBIT",
    "TRASH_TO_TREASURE",
    "ULTIMATE_STRIKE",
    "VEILPIERCER",
    "WHITE_NOISE",
    "WISP",
}
# Combat potions without an out-of-combat use action.
COMBAT_POTIONS = {
    "COLORLESS_POTION",
    "POWER_POTION",
    "FYSH_OIL",
    "FIRE_POTION",
    "BLOCK_POTION",
    "ENERGY_POTION",
    "ATTACK_POTION",
    "SKILL_POTION",
    "DEXTERITY_POTION",
    "STRENGTH_POTION",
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


def transition(frame, index, vocab, costs, *, remove=None):
    tables = [t.copy() for t in frame.tables]
    seat, options = tables[T.SEATS][0], tables[T.OPTIONS]
    verb, _, src, target, *_ = frame.actions[index]
    owned = {vocab.name("relic", int(x[R.RELIC_ID])) for x in tables[T.RELICS] if x[R.ZONE] == ItemZone.OWNED}
    if "THE_COURIER" in owned and verb == Verb.CHOOSE_OPTION and options[target, O.REF_TABLE] >= 0:
        raise Unsupported("送货员补货需要独立的商店随机状态")
    if owned - PASSIVE - {"THE_COURIER"}:
        raise Unsupported("尚未验证持有遗物对购物结算的影响")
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
            if vocab.name("potion", int(row[P.POTION_ID])) not in COMBAT_POTIONS:
                raise Unsupported("该药水的局外可用性尚未验证")
            free = sorted(set(range(seat[S.POTION_SLOTS])) - owned_slots)
            if not free:
                raise Unsupported("药水栏已满")
            row[P.ZONE], row[P.SLOT], row[P.FLAGS] = ItemZone.OWNED, free[0], 2
        elif table == T.RELICS:
            if vocab.name("relic", int(row[R.RELIC_ID])) not in ACQUIRE_PASSIVE:
                raise Unsupported("该遗物的获得效果需要原生结算")
            row[R.ZONE], row[R.POS] = ItemZone.OWNED, len(owned)
        elif table == T.CARDS:
            if vocab.name("card", int(row[C.CARD_ID])) not in ORDINARY_CARDS:
                raise Unsupported("该牌的获得效果尚未验证")
            row[C.ZONE], row[C.POS] = 6, -1
            seat[S.DECK_COUNT] += 1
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
                raw = transition(frame, row, vocab, costs)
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
