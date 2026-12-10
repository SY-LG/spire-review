"""Offline combat review for committed v114 recorder journals."""
import argparse
import base64
from collections import defaultdict
from functools import lru_cache
import hashlib
import json
import os
from pathlib import Path
import sys
import tempfile

from timeline import resolve

ROOT = Path(__file__).resolve().parents[1]
VENDOR = ROOT / "vendor" / "spire-advisor"
sys.path.insert(0, str(VENDOR / "server"))
BASELINE = "7dbeca68faed29c100c9895422b6f6b3d2c0b118"
# Both pinned revisions use the same observation schema and layout.
SUPPORTED_ENCODERS = {BASELINE, "7987115759ca4101ef9a0427f32696be8fe89615"}
from version_compat import MOD_VERSION

VERSION = MOD_VERSION
SUPPORTED_CHARACTERS = {"IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL"}
ROOM_VERBS = {"DiscardPotion": 5, "Travel": 6, "ChooseOption": 11, "PickOfferCard": 12, "Proceed": 13, "OpenChest": 14, "Skip": 10}
ENDINGS = {"combat_ended", "combat_won", "combat_victory_saved", "run_ended"}


def digest(path):
    h = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(block)
    return h.hexdigest()


def index_events(events):
    closed, actions, choices = set(), defaultdict(list), defaultdict(list)
    for pos, event in enumerate(events):
        segment, action = event.get("segment"), event.get("action")
        kind = event["kind"]
        if kind in ENDINGS:
            closed.add((segment, event.get("combat")))
        if action is not None:
            actions[segment, action].append((pos, event))
        if kind == "choice_result":
            choices[segment, event["data"]["choice"]].append((pos, event))
    return closed, actions, choices


def actual(event, actions, choices):
    d = event["data"]
    segment, ticket = event["segment"], event.get("action")
    if d["kind"] == "CardSelect":
        if d.get("candidates") is None:
            return {"status": "legacy_selection"}, None
        results = choices.get((segment, d.get("choice")), [])
        if d.get("choice") is None or len(results) != 1:
            return {"status": "missing_or_ambiguous_result"}, None
        pos, result = results[0]
        data = result["data"]
        ids = d.get("selectionIds") or "combatCards"
        if ids not in ("combatCards", "deckCards", "indexes"):
            return {"status": "unknown_selection_id"}, None
        if ids == "deckCards" and data.get("stableDeck") is False:
            return {"status": "deck_changed_during_selection"}, None
        cards = data.get(ids)
        if d.get("status") != "awaiting_result" or not data.get("reserved") or result.get("action") != ticket or cards is None:
            return {"status": "unlinked_result"}, None
        if d.get("singleOffer") and d.get("skipAllowed") and cards == [-1]:
            skip = [r["index"] for r in d["rows"] if r["verb"] == 10]
            if len(skip) == 1:
                return {"status": "confirmed_selection", "instances": [], "rows": skip}, pos
        candidates = {c["instance"]: c.get("row") for c in d["candidates"]}
        indices = [candidates.get(card) for card in cards]
        if len(set(cards)) != len(cards) or len(candidates) != len(d["candidates"]) or any(
            type(i) is not int or not 0 <= i < len(d["rows"]) or d["rows"][i]["verb"] != 7 for i in indices
        ):
            return {"status": "unmatched_selection", "instances": cards}, None
        return {"status": "confirmed_selection", "instances": cards, "rows": indices}, pos
    trace = actions.get((segment, ticket), [])
    if any(e["kind"] in ("input_rejected", "cancelled", "execution_faulted") for _, e in trace):
        return {"status": "rejected_cancelled_or_faulted"}, None
    i = d.get("inputIndex")
    if d.get("status") != "matched_input" or type(i) is not int or not 0 <= i < len(d["rows"]):
        return {"status": "unmatched_input"}, None
    row = d["rows"][i]
    if d.get("roomInput"):
        submitted = [e["data"] for _, e in trace if e["kind"] == "room_submitted"]
        outcomes = [(pos, e["kind"]) for pos, e in trace if e["kind"] in ("room_confirmed", "room_declined", "room_faulted")]
        if len(submitted) != 1 or submitted[0]["kind"] != d["kind"] or submitted[0]["verb"] != d["input"]:
            return {"status": "unlinked_submission"}, None
        ordinal = submitted[0].get("ordinal")
        if row["verb"] != ROOM_VERBS.get(d["input"]) or (ordinal is not None and row["source"] != ordinal):
            return {"status": "action_mismatch"}, None
        if len(outcomes) != 1:
            return {"status": "unconfirmed_execution"}, None
        pos, outcome = outcomes[0]
        if outcome != "room_confirmed":
            return {"status": outcome}, None
        return {"status": "confirmed", "rows": [i], "label": row.get("label")}, pos
    if d["input"] == "UsePotion":
        submitted = [e["data"] for _, e in trace if e["kind"] == "submitted"]
        uses = [(pos, e["data"]) for pos, e in trace if e["kind"] == "potion_committed"]
        phases = [e["kind"] for _, e in trace if e["kind"] in
                  ("submitted", "accepted", "execution_started", "potion_committed", "execution_returned")]
        if len(submitted) != 1 or len(uses) != 1 or phases != [
                "submitted", "accepted", "execution_started", "potion_committed", "execution_returned"]:
            return {"status": "unconfirmed_execution"}, None
        pos, used = uses[0]
        key = (row["source"], row["targetId"], row.get("label"))
        if row["verb"] != 4 or submitted[0]["type"] != "UsePotionAction" or not key[2] or any(
                (item.get("slot"), item.get("target"), item.get("potion")) != key for item in (submitted[0], used)):
            return {"status": "potion_or_target_mismatch"}, None
        return {"status": "confirmed", "rows": [i], "potion": used["potion"]}, pos
    play = d["input"] == "PlayCard"
    if d["input"] not in ("PlayCard", "EndTurn") or row["verb"] != (3 if play else 1):
        return {"status": "action_mismatch"}, None
    submitted = [e["data"] for _, e in trace if e["kind"] == "submitted"]
    if len(submitted) != 1 or submitted[0]["type"] != ("PlayCardAction" if play else "EndPlayerTurnAction"):
        return {"status": "unlinked_submission"}, None
    if play and (row["instance"] != submitted[0]["instance"] or row["targetId"] != submitted[0]["target"]
                 or row["instance"] != d["instance"] or row["targetId"] != d["target"]):
        return {"status": "card_or_target_mismatch"}, None
    commits = [pos for pos, e in trace if e["kind"] == ("play_committed" if play else "player_ended_turn")]
    if len(commits) != 1:
        return {"status": "unconfirmed_execution"}, None
    if d.get("capturePoint") == "before_payment":
        phases = [e["kind"] for _, e in trace if e["kind"] in
                  ("submitted", "accepted", "execution_started", "play_committed", "execution_returned")
                  or (e["kind"] == "decision_frame" and e["data"].get("capturePoint") == "before_payment")]
        if phases != ["submitted", "accepted", "execution_started", "decision_frame", "play_committed", "execution_returned"]:
            return {"status": "unconfirmed_execution"}, None
    return {"status": "confirmed", "rows": [i], "card": submitted[0].get("card")}, commits[0]


def decode(data, fmt, model, encoded):
    from spire.proto import parse_frame
    from spire.schema import H, Kind
    if not fmt or fmt.get("encoder") not in SUPPORTED_ENCODERS or fmt.get("schema") != 1:
        raise ValueError("unknown or missing encoder format")
    raw = base64.b64decode(encoded, validate=True)
    frame = parse_frame(raw, verify_hashes=True)
    if not frame.is_obs or frame.elided or frame.hdraw is not None:
        raise ValueError("expected a complete public observation")
    if frame.step_id != data["step"] or frame.kind != {"Combat": Kind.COMBAT, "CardSelect": Kind.CARD_SELECT, "Event": Kind.EVENT, "Map": Kind.MAP,
                                                      "Rest": Kind.REST, "Shop": Kind.SHOP, "Reward": Kind.REWARD, "CardReward": Kind.CARD_REWARD, "Treasure": Kind.TREASURE}[data["kind"]]:
        raise ValueError("decision identity mismatch")
    rows = data["rows"]
    if len(rows) != frame.n_actions or any(r["index"] != i or r["verb"] != int(a[0]) or r["seat"] != int(a[1])
                                           for i, (r, a) in enumerate(zip(rows, frame.actions))):
        raise ValueError("action table mismatch")
    if fmt["vocabHash"] != frame.vocab_hash & 0xffffffff or fmt["catalogHash"] != frame.catalog_hash & 0xffffffff:
        raise ValueError("recorded vocab/catalog hash mismatch")
    if model is not None:
        if fmt["resetFlags"] != model.reset_flags or int(frame.header[H.N_TABLES]) not in model.allowed_n_tables:
            raise ValueError(
                f"incompatible model observation format: journal resetFlags={fmt['resetFlags']}, "
                f"tables={int(frame.header[H.N_TABLES])}; model resetFlags={model.reset_flags}, "
                f"accepted tables={list(model.allowed_n_tables)}"
            )
        if frame.vocab_hash not in model.accepted_vocab_hashes or model.catalog is None or fmt["catalogHash"] != model.catalog.hash & 0xffffffff:
            raise ValueError("incompatible model vocabulary/catalog")
    return raw, frame


def observation(data, fmt, model, step):
    if not fmt:
        raise ValueError("missing observation format")
    if "profiles" not in fmt:
        raw, _ = decode(data, fmt, model, data["bytes"])
        step["observationResetFlags"] = fmt["resetFlags"]
        return raw

    from spire.schema import H, ResetFlag, n_tables_for
    profiles = fmt["profiles"]
    variants = data["observations"]
    by_flags = {v["resetFlags"]: v for v in variants}
    if len(profiles) != len(set(profiles)) or len(by_flags) != len(variants) or set(by_flags) != set(profiles):
        raise ValueError("missing or duplicate observation profile")
    requested = profiles if model is None else [model.reset_flags]
    if model is not None and model.reset_flags not in by_flags:
        raise ValueError(f"incompatible model resetFlags={model.reset_flags}; recorded={profiles}")
    selected = actions = episode = None
    for flags in requested:
        variant = by_flags[flags]
        if variant.get("error"):
            raise ValueError(f"profile {flags}: {variant['error']}")
        raw, frame = decode(data, {**fmt, "resetFlags": flags}, model, variant["bytes"])
        expected_tables = n_tables_for(
            bool(flags & ResetFlag.FORECAST), calc=bool(flags & ResetFlag.CALC),
            structured_obs=bool(flags & ResetFlag.STRUCTURED_REFS),
            public_inputs_v2=bool(flags & ResetFlag.PUBLIC_INPUTS_V2),
            calc5_inputs=bool(flags & ResetFlag.CALC5_TRUTH), calc6_inputs=bool(flags & ResetFlag.CALC6_TRUTH),
        )
        if frame.header[H.N_TABLES] != expected_tables:
            raise ValueError(f"profile {flags}: expected {expected_tables} observation tables")
        if episode is not None and episode != frame.header[H.EPISODE_ID]:
            raise ValueError("profile episode mismatch")
        if actions is not None and (actions.shape != frame.actions.shape or not (frame.actions == actions).all()):
            raise ValueError("profile action table mismatch")
        if selected is None:
            selected, actions, episode = raw, frame.actions, frame.header[H.EPISODE_ID]
    if selected is None:
        raise ValueError("empty observation profiles")
    if model is None:
        step["validatedProfiles"] = list(profiles)
    else:
        step["observationResetFlags"] = model.reset_flags
    return selected


def map_destination(frame, row, ordinal):
    from spire.schema import ActionCol, MapNodeCol, Table
    action = frame.actions[row]
    index = action[ActionCol.SRC_ROW]
    nodes = frame.tables[Table.MAP_NODES]
    if action[ActionCol.SRC_TABLE] != Table.MAP_NODES or not 0 <= index < len(nodes):
        return None
    point = nodes[index]
    r, c = int(point[MapNodeCol.ROW]), int(point[MapNodeCol.COL])
    return (r, c) if 0 <= c < 64 and r >= 0 and r * 64 + c == ordinal else None


def public_location(frame):
    from spire.schema import G
    return tuple(frame.gvals[i] for i in (G.ACT_INDEX, G.TOTAL_FLOOR, G.CUR_ROW, G.CUR_COL))


@lru_cache(maxsize=1)
def display_vocab():
    from spire.vocab import Vocab
    return Vocab.load(VENDOR / "vocab" / "vocab.json")


def map_snapshot(frame, rows):
    """Project only the act map visible at this decision. Edges reference node indices."""
    from spire.schema import G, MapNodeCol as C, MapNodeState, Table
    vocab = display_vocab()
    if frame.vocab_hash != vocab.hash:
        return None
    nodes = []
    for point in frame.tables[Table.MAP_NODES]:
        state = MapNodeState(int(point[C.STATE]))
        node = dict(row=int(point[C.ROW]), col=int(point[C.COL]),
                    type=vocab.name("enum:MapPointType", int(point[C.POINT_TYPE])),
                    state=state.name.lower(), flags=int(point[C.FLAGS]))
        if state in (MapNodeState.CURRENT, MapNodeState.VISITED) and point[C.RESOLVED_ROOM] > 1:
            node["resolvedRoom"] = vocab.name("enum:RoomType", int(point[C.RESOLVED_ROOM]))
        nodes.append(node)
    edges = frame.tables[Table.MAP_EDGES].tolist()
    if not nodes or any(not 0 <= endpoint < len(nodes) for edge in edges for endpoint in edge):
        return None
    from spire.schema import ActionCol
    targets = [int(frame.actions[i][ActionCol.SRC_ROW])
               if map_destination(frame, i, row.get("source")) is not None else None
               for i, row in enumerate(rows)]
    boss_vid = int(frame.gvals[G.BOSS_ENCOUNTER])
    boss_id = vocab.name("encounter", boss_vid) if boss_vid > 1 else None
    return dict(actIndex=int(frame.gvals[G.ACT_INDEX]), bossId=boss_id, nodes=nodes, edges=edges, targets=targets)


def shop_snapshot(raw):
    from spire.proto import parse_frame
    from spire.schema import (CardCol, ItemZone, OptionCol as O, OptionFlag, OptionKind,
                              PotionCol as P, RelicCol, SeatCol, Table)
    frame = parse_frame(raw)
    vocab = display_vocab()
    if frame.vocab_hash != vocab.hash:
        return None
    refs = {Table.CARDS: ("card", CardCol.CARD_ID), Table.POTIONS: ("potion", P.POTION_ID),
            Table.RELICS: ("relic", RelicCol.RELIC_ID)}
    entries = []
    for row in frame.tables[Table.OPTIONS]:
        if row[O.KIND] != OptionKind.SHOP_ENTRY:
            continue
        table, index = int(row[O.REF_TABLE]), int(row[O.REF_ROW])
        flags = OptionFlag(int(row[O.FLAGS]))
        entry = dict(slot=int(row[O.POS]), section=vocab.name("shop_section", int(row[O.KEY_ID])),
                     stocked=bool(flags & OptionFlag.STOCKED), price=int(row[O.PRICE]),
                     onSale=bool(flags & OptionFlag.ON_SALE), affordable=bool(flags & OptionFlag.AFFORDABLE))
        if entry["stocked"] and table in refs and 0 <= index < len(frame.tables[table]):
            name, col = refs[table]
            item = frame.tables[table][index]
            entry["item"] = vocab.name(name, int(item[col]))
            if table == Table.CARDS:
                entry["upgrade"] = int(item[CardCol.UPGRADE_LEVEL])
        entries.append(entry)
    belt = {str(int(p[P.SLOT])): vocab.name("potion", int(p[P.POTION_ID]))
            for p in frame.tables[Table.POTIONS] if p[P.ZONE] == ItemZone.OWNED and p[P.SEAT] == 0}
    seat = frame.tables[Table.SEATS][0]
    return dict(entries=entries, belt=belt, capacity=int(seat[SeatCol.POTION_SLOTS]), gold=int(seat[SeatCol.GOLD]))


def frame_context(raw):
    """Extract owned relics (with counter/status), potions, deck, and combat piles from a public observation frame."""
    from spire.proto import parse_frame
    from spire.schema import (CardCol as CC, G, ItemZone, PotionCol as PC,
                              RelicCol as RC, RelicFlag, Table, Zone)
    frame = parse_frame(raw)
    vocab = display_vocab()
    if frame.vocab_hash != vocab.hash:
        return {}
    out = {}

    relics = []
    for r in frame.tables[Table.RELICS]:
        if int(r[RC.SEAT]) != 0 or r[RC.ZONE] != ItemZone.OWNED:
            continue
        rid = vocab.name("relic", int(r[RC.RELIC_ID]))
        item = {"id": rid}
        counter = int(r[RC.COUNTER])
        if counter >= 0:
            item["counter"] = counter
        status = vocab.name("enum:RelicStatus", int(r[RC.STATUS]))
        if status and status != "Normal":
            item["status"] = status
        flags = RelicFlag(int(r[RC.FLAGS]))
        if flags & RelicFlag.TRIGGER_ARMED:
            item["armed"] = True
        if flags & RelicFlag.USED_UP:
            item["usedUp"] = True
        relics.append(item)
    if relics:
        out["relics"] = relics

    potions = [vocab.name("potion", int(p[PC.POTION_ID]))
               for p in frame.tables[Table.POTIONS]
               if int(p[PC.SEAT]) == 0 and p[PC.ZONE] == ItemZone.OWNED]
    if potions:
        out["potions"] = potions

    def collect_pile(target_zone):
        counts = {}
        order = []
        for c in frame.tables[Table.CARDS]:
            if int(c[CC.SEAT]) != 0 or c[CC.ZONE] != target_zone:
                continue
            cid = vocab.name("card", int(c[CC.CARD_ID]))
            lvl = int(c[CC.UPGRADE_LEVEL])
            eid = int(c[CC.ENCHANT_ID])
            enchant = vocab.name("enchantment", eid) if eid > 1 else ""
            enchant_amt = int(c[CC.ENCHANT_AMOUNT]) if enchant else 0
            cnt = max(1, int(c[CC.COUNT]))
            key = (cid, lvl, enchant, enchant_amt)
            if key not in counts:
                counts[key] = 0
                order.append(key)
            counts[key] += cnt
        res = []
        for cid, lvl, enchant, enchant_amt in order:
            entry = {"card": cid, "level": lvl, "count": counts[(cid, lvl, enchant, enchant_amt)]}
            if enchant:
                entry["enchant"] = enchant
                if enchant_amt:
                    entry["enchantAmount"] = enchant_amt
            res.append(entry)
        return res

    in_combat = bool(frame.gvals[G.IN_COMBAT])
    if in_combat:
        draw = collect_pile(Zone.DRAW)
        discard = collect_pile(Zone.DISCARD)
        exhaust = collect_pile(Zone.EXHAUST)
        out["drawPile"] = draw
        out["discardPile"] = discard
        if exhaust:
            out["exhaustPile"] = exhaust
    deck = collect_pile(Zone.DECK)
    if deck:
        out["deck"] = deck
    return out


def combat_view(raw, view):
    from spire.proto import parse_frame
    from spire.schema import (CardCol as CC, CostFlag, CreatureCol as C, CreatureKind,
                              IntentCol as I, OrbCol as O, PowerCol as PW, SeatCol as S, Table, VarCol as VC, Zone)
    frame = parse_frame(raw)
    vocab = display_vocab()
    enemies = [dict(enemy) for enemy in view.get("enemies") or []]
    hand = [dict(card) for card in view.get("hand") or []]
    if frame.vocab_hash != vocab.hash:
        return view

    powers_by_owner = defaultdict(list)
    for p in frame.tables[Table.POWERS]:
        pid = vocab.name("power", int(p[PW.POWER_ID]))
        if not pid or pid in ("<PAD>", "<UNK>"):
            continue
        ptype = vocab.name("enum:PowerType", int(p[PW.TYPE_NOW]))
        powers_by_owner[int(p[PW.OWNER_ROW])].append((
            int(p[PW.ORDER]),
            dict(id=pid, amount=int(p[PW.AMOUNT]), type=ptype),
        ))

    def owner_powers(owner_idx):
        items = powers_by_owner.get(owner_idx)
        if not items:
            return []
        items.sort(key=lambda x: x[0])
        return [it for _, it in items]

    player_powers = []
    allies = []
    # POS is the index in CombatState.Enemies in both capture paths.
    for owner, creature in enumerate(frame.tables[Table.CREATURES]):
        kind = creature[C.KIND]
        if kind == CreatureKind.PLAYER and int(creature[C.SEAT]) == 0:
            player_powers = owner_powers(owner)
            continue
        if kind == CreatureKind.PET:
            hp = int(creature[C.HP])
            ally = dict(
                model=vocab.name("monster", int(creature[C.MODEL_ID])),
                hp=hp if hp >= 0 else 0,
                maxHp=int(creature[C.MAX_HP]),
                block=int(creature[C.BLOCK]),
                alive=bool(creature[C.ALIVE]),
            )
            ap = owner_powers(owner)
            if ap:
                ally["powers"] = ap
            allies.append(ally)
            continue
        pos = int(creature[C.POS])
        if kind != CreatureKind.ENEMY or not 0 <= pos < len(enemies):
            continue
        enemy = enemies[pos]
        if vocab.name("monster", int(creature[C.MODEL_ID])) != enemy.get("model"):
            continue
        hp = int(creature[C.HP])
        enemy.update(hp=hp if hp >= 0 else None, intents=[])
        for intent in frame.tables[Table.INTENTS]:
            if int(intent[I.OWNER_ROW]) == owner:
                enemy["intents"].append(dict(kind=vocab.name("enum:IntentType", int(intent[I.INTENT_TYPE])),
                                             damage=int(intent[I.DMG_SEAT0]), hits=int(intent[I.HITS])))
        ep = owner_powers(owner)
        if ep:
            enemy["powers"] = ep

    # Enrich hand cards with live energy cost, cost flags, enchantment, and full mechanical signature
    if hand:
        vars_table = frame.tables[Table.VARS]
        for c in frame.tables[Table.CARDS]:
            if int(c[CC.SEAT]) != 0 or c[CC.ZONE] != Zone.HAND:
                continue
            pos = int(c[CC.POS])
            if not 0 <= pos < len(hand):
                continue
            cid = vocab.name("card", int(c[CC.CARD_ID]))
            if hand[pos].get("card") != cid:
                continue
            cflags = CostFlag(int(c[CC.COST_FLAGS]))
            if cflags & CostFlag.COSTS_X:
                hand[pos]["cost"] = "X"
            else:
                hand[pos]["cost"] = int(c[CC.ENERGY_COST])
            eid = int(c[CC.ENCHANT_ID])
            if eid > 1:
                hand[pos]["enchant"] = vocab.name("enchantment", eid)
                hand[pos]["enchantAmount"] = int(c[CC.ENCHANT_AMOUNT])
            var_off, var_cnt = int(c[CC.VAR_OFF]), int(c[CC.VAR_CNT])
            card_vars = [
                [int(v[VC.TARGET_ROW]), int(v[VC.VAR_ID]), int(v[VC.SHOWN]),
                 int(v[VC.BASE]), int(v[VC.ENCHANTED]), int(v[VC.FLAGS])]
                for v in vars_table[var_off:var_off + var_cnt]
            ] if var_cnt > 0 else []
            hand[pos]["cardSig"] = [
                int(c[CC.CARD_ID]), int(c[CC.UPGRADE_LEVEL]),
                int(c[CC.ENERGY_COST]), int(c[CC.COST_FLAGS]), int(c[CC.ENERGY_COST_COLOR]),
                int(c[CC.STAR_COST]), int(c[CC.STAR_COST_COLOR]),
                int(c[CC.KEYWORD_BITS]),
                int(c[CC.ENCHANT_ID]), int(c[CC.ENCHANT_AMOUNT]), int(c[CC.ENCHANT_STATUS]),
                int(c[CC.AFFLICTION_ID]), int(c[CC.AFFLICTION_AMOUNT]),
                int(c[CC.REPLAY_COUNT]), int(c[CC.HAND_FLAGS]), int(c[CC.UNPLAYABLE_REASON]),
                int(c[CC.AUX]),
                card_vars,
            ]

    extra = {}
    if len(frame.tables[Table.SEATS]) > 0:
        seat = frame.tables[Table.SEATS][0]
        stars = int(seat[S.STARS])
        orb_cap = int(seat[S.ORB_CAPACITY])
        if stars > 0:
            extra["stars"] = stars
        if orb_cap > 0:
            extra["orbCapacity"] = orb_cap
    orbs = [dict(orb=vocab.name("orb", int(o[O.ORB_ID])), passive=int(o[O.PASSIVE]), evoke=int(o[O.EVOKE]))
            for o in frame.tables[Table.ORBS] if int(o[O.SEAT]) == 0]
    if orbs:
        extra["orbs"] = orbs
    if player_powers:
        extra["powers"] = player_powers
    if allies:
        extra["allies"] = allies
    if hand:
        extra["hand"] = hand
    return {**view, "enemies": enemies, **extra}


def shop_continuation(events, start, fmt, model, actions, choices):
    """Read the next public state only while the branch follows confirmed shop inputs."""
    cursor = start

    def following(row):
        nonlocal cursor
        current = events[cursor]
        choice, confirmed_at = actual(current, actions, choices)
        if choice.get("status") != "confirmed" or choice.get("rows") != [row]:
            return None
        submitted = None
        for pos in range(cursor + 1, len(events)):
            event = events[pos]
            if event["kind"] == "room_submitted":
                if event["data"].get("kind") != "Shop" or submitted is not None:
                    return None
                submitted = event.get("action")
            if (event.get("segment") != current["segment"] or event.get("floor") != current["floor"]
                    or event["kind"] in ("gap", "decision_gap", "observation_unavailable", "choice_reserved",
                                         "observation_format", "execution_faulted", "cancelled")):
                return None
            if event["kind"] == "decision_frame":
                d = event["data"]
                if (submitted is None or submitted != event.get("action") or not cursor < confirmed_at < pos or d["kind"] != "Shop"
                        or d["step"] != current["data"]["step"] + 1):
                    return None
                cursor = pos
                return observation(d, fmt, model, {})
        return None
    return following


def analyze(events, engine=None, *, shop_branches=False):
    header = events[0]["data"]
    closed, actions, choices = index_events(events)
    formats, steps = {}, []
    group = prev = ready_at = last_step = None
    game = "offline"
    represented_actions = {(e.get("segment"), e.get("action")) for e in events
                           if e["kind"] == "decision_frame" and e["data"]["kind"] == "Combat"}
    represented_choices = {(e.get("segment"), e["data"]["choice"]) for e in events
                           if e["kind"] == "decision_frame" and e["data"].get("choice") is not None}
    # CardReward screens also reserve a PlayerChoiceId internally without carrying data["choice"] on
    # their decision_frame; mark those choice IDs as represented so choice_result does not wipe UXGuard state.
    open_choices = {}
    for e in events:
        ek, eseg = e["kind"], e.get("segment")
        if ek == "choice_reserved" and (e.get("data") or {}).get("choice") is not None:
            open_choices[eseg] = e["data"]["choice"]
        elif ek == "decision_frame" and e["data"].get("kind") == "CardReward" and eseg in open_choices:
            represented_choices.add((eseg, open_choices[eseg]))
        elif ek == "choice_result" and open_choices.get(eseg) == (e.get("data") or {}).get("choice"):
            open_choices.pop(eseg, None)
    windows = {(e.get("segment"), e["data"]["choice"]): e["data"] for e in events
               if e["kind"] == "visible_hand_options" and e["data"].get("choice") is not None}
    last_completed = max((pos for pos, e in enumerate(events) if e["kind"] in ENDINGS), default=-1)
    pending_map = None
    started_shops = set()
    openings = {}
    map_votes = defaultdict(int)
    for e in events:
        if e["kind"] == "room_submitted" and e["data"].get("kind") == "Map":
            map_votes[e["segment"], e["floor"]] += 1
    # Drop intermediate CardReward peek-and-skip cycles when the exact same card offer is re-opened later in the same reward screen.
    skip_frame_positions = set()
    block_card_rewards = defaultdict(list)  # (segment, floor, offer_sig) -> list of (pos, prev_reward_pos, is_skip)
    last_reward_open = None  # (pos, segment, floor)
    for pos, e in enumerate(events):
        if e["kind"] != "decision_frame":
            continue
        dk = e["data"].get("kind")
        eseg, efl = e.get("segment"), e.get("floor")
        if dk in ("Map", "Combat"):
            block_card_rewards.clear()
            last_reward_open = None
            continue
        p_act, _ = actual(e, actions, choices)
        if dk == "Reward":
            rows_e = e["data"].get("rows") or []
            p_rows = p_act.get("rows") or []
            if (p_act.get("status") == "confirmed" and len(p_rows) == 1
                    and 0 <= p_rows[0] < len(rows_e) and rows_e[p_rows[0]].get("label") == "CardReward"):
                last_reward_open = (pos, eseg, efl)
            else:
                last_reward_open = None
        elif dk == "CardReward":
            rows_e = e["data"].get("rows") or []
            offer_sig = tuple(r.get("label") for r in rows_e if r.get("kind") == "Card")
            p_rows = p_act.get("rows") or []
            is_skip = (p_act.get("status") == "confirmed" and len(p_rows) == 1
                       and 0 <= p_rows[0] < len(rows_e) and rows_e[p_rows[0]].get("label") == "Skip")
            prev_r = last_reward_open[0] if (last_reward_open and last_reward_open[1] == eseg and last_reward_open[2] == efl) else None
            last_reward_open = None
            if offer_sig:
                entries = block_card_rewards[(eseg, efl, offer_sig)]
                for old_pos, old_rpos, old_skip in entries:
                    if old_skip:
                        skip_frame_positions.add(old_pos)
                        if old_rpos is not None:
                            skip_frame_positions.add(old_rpos)
                entries.append((pos, prev_r, is_skip))
        else:
            last_reward_open = None

    total_frames = sum(1 for pos, e in enumerate(events) if e["kind"] == "decision_frame" and pos not in skip_frame_positions)
    done_frames = 0
    if engine is not None and total_frames > 0:
        print(f"PROGRESS 0/{total_frames} 0 analyzing", file=sys.stderr, flush=True)
    for pos, event in enumerate(events):
        kind, segment = event["kind"], event.get("segment")
        key = (segment, event.get("combat"))
        if pending_map and kind in ("gap", "decision_gap", "observation_unavailable"):
            pending_map = None
        if kind == "shop_opened":
            openings.setdefault((segment, event.get("floor")), event["data"])
        if kind == "observation_format":
            formats[segment] = event["data"]
        if kind in ("gap", "decision_gap", "observation_unavailable"):
            steps.append({k: v for k, v in event.items() if k != "bytes"})
            group = None
        if ((kind in ("play_committed", "player_ended_turn") and (segment, event.get("action")) not in represented_actions)
                or (kind == "choice_result" and (segment, event["data"]["choice"]) not in represented_choices)):
            group = None
        if kind != "decision_frame":
            continue
        if pos in skip_frame_positions:
            last_step = event["data"]["step"]
            continue
        prior_map, pending_map = pending_map, None
        done_frames += 1
        if engine is not None and total_frames > 0 and (done_frames == 1 or done_frames % 5 == 0 or done_frames == total_frames):
            print(f"PROGRESS {done_frames}/{total_frames} {event.get('floor') or 0} analyzing", file=sys.stderr, flush=True)
        d = event["data"]
        step = {k: event.get(k) for k in ("segment", "seq", "floor", "combat", "turn", "action")}
        step.update(step=d["step"], kind=d["kind"], choice=d.get("choice"))
        steps.append(step)
        shop_key = segment, event["floor"]
        first_shop = d["kind"] == "Shop" and shop_key not in started_shops
        if first_shop:
            started_shops.add(shop_key)
        room = d.get("roomInput", False)
        if room and pos >= last_completed:
            step["status"] = "awaiting_combat_or_run_end"
            continue
        if not room and key not in closed:
            step["status"] = "combat_unfinished"
            continue
        try:
            raw = observation(d, formats.get(segment), engine.model if engine else None, step)
            if d["kind"] == "Shop":
                opening = openings.pop((segment, event.get("floor")), None)
                if opening is not None:
                    step["shopOpening"] = opening
                snapshot = shop_snapshot(raw)
                if snapshot is not None:
                    step["shopSnapshot"] = snapshot
            player, confirmed_at = actual(event, actions, choices)
            if confirmed_at is not None and confirmed_at <= pos:
                player, confirmed_at = {"status": "result_precedes_decision"}, None
            # Old recorders sometimes missed the visit callback. Verify arrival only
            # once this next observation is available, before its own inference.
            arrived = False
            if prior_map or d["kind"] == "Map":
                from spire.proto import parse_frame
                frame = parse_frame(raw)
                if d["kind"] == "Map":
                    snapshot = map_snapshot(frame, d["rows"])
                    if snapshot is not None:
                        step["mapSnapshot"] = snapshot
                act, floor, r, c = public_location(frame)
                if prior_map:
                    prior, prior_act, dest, row = prior_map
                    same_seg = segment == prior["segment"]
                    step_ok = d["step"] == prior["step"] + 1 if same_seg else d["step"] >= 1
                    arrived = (act == prior_act and floor == event["floor"] == prior["floor"] + 1
                               and step_ok and dest == (r, c))
                    if arrived:
                        prior["actual"] = dict(
                            status="confirmed", rows=[row], label=prior["rows"][row].get("label"),
                            evidence="next_public_map_location" if same_seg else "cross_reload_map_location",
                            evidenceSeq=event["seq"],
                        )
                        if "recommendedRow" in prior:
                            prior["agreesWithFirst"] = row == prior["recommendedRow"]
                            if same_seg:
                                prev, ready_at = row, pos
                trace = actions.get((segment, event.get("action")), [])
                if (d["kind"] == "Map" and player["status"] == "unconfirmed_execution" and
                        floor == event["floor"] and map_votes[segment, floor] == 1 and
                        not any(e["kind"] in ("room_confirmed", "room_faulted", "room_declined") for _, e in trace)):
                    row = d["inputIndex"]
                    submitted = next(e["data"] for _, e in trace if e["kind"] == "room_submitted")
                    dest = map_destination(frame, row, submitted.get("ordinal"))
                    if dest is not None:
                        pending_map = step, act, dest, row
            step.update(actual=player, rows=d["rows"])
            if (d["kind"] == "CardSelect" and player.get("status") == "confirmed_selection"
                    and len(player.get("rows") or ()) == 0 and (d.get("minSelect") or 0) >= 1):
                # Player opened a cancelable deck selection (e.g. Campfire Smith / Shop Removal) and cancelled out.
                steps.pop()
                last_step = d["step"]
                continue
            if (d["kind"] == "Reward" and player.get("status") == "unmatched_input"
                    and any(e["kind"] == "room_declined" for _, e in actions.get((segment, event.get("action")), []))):
                # Clicking a blocked reward (e.g., PotionReward when belt is full) is rejected by the game as a no-op.
                steps.pop()
                last_step = d["step"]
                continue
            if room and len(steps) >= 2:
                prev_s = steps[-2]
                cur_sig = (segment, event.get("floor"), d["kind"],
                           tuple((r.get("verb"), r.get("kind"), r.get("label"), r.get("price")) for r in d["rows"]))
                prev_sig = (prev_s.get("segment"), prev_s.get("floor"), prev_s.get("kind"),
                            tuple((r.get("verb"), r.get("kind"), r.get("label"), r.get("price")) for r in (prev_s.get("rows") or ())))
                if prev_sig == cur_sig:
                    prev_act = prev_s.get("actual") or {}
                    prev_rows = prev_act.get("rows") or []
                    prev_is_proceed = (
                        prev_act.get("status") == "confirmed"
                        and len(prev_rows) == 1
                        and 0 <= prev_rows[0] < len(prev_s.get("rows") or ())
                        and (prev_s["rows"][prev_rows[0]].get("verb") == 13)
                    )
                    cur_rows = player.get("rows") or []
                    cur_is_proceed = (
                        player.get("status") == "confirmed"
                        and len(cur_rows) == 1
                        and 0 <= cur_rows[0] < len(d["rows"])
                        and (d["rows"][cur_rows[0]].get("verb") == 13)
                    )
                    if prev_is_proceed and (cur_is_proceed or player.get("status") == "unmatched_input"):
                        # Duplicate frame captured during room-exit transition after Proceed; skip so cycle_ban is not triggered.
                        steps.pop()
                        last_step = d["step"]
                        continue
                    if prev_act.get("status") == "unmatched_input" and player.get("status") == "unmatched_input":
                        steps.pop()
                        last_step = d["step"]
                        continue
                    if prev_act.get("status") == "unmatched_input" and player.get("status") == "confirmed":
                        steps.pop(-2)
            if d.get("roomView"):
                step["publicView"] = d["roomView"]
            trace = actions.get((segment, event.get("action")), [])
            if d["kind"] == "CardSelect" and d.get("choice") is not None:
                trace = [(j, e) for j, e in enumerate(events) if e.get("segment") == segment
                         and e["kind"] in ("choice_reserved", "choice_result", "visible_hand_options")
                         and (e.get("data") or {}).get("choice") == d["choice"]]
            step["process"] = [dict(seq=e.get("seq"), kind=e["kind"],
                                    data={k: v for k, v in (e.get("data") or {}).items() if k not in ("view", "options")})
                               for _, e in trace if e["kind"] not in ("decision_frame", "decision_gap")]
            if d["kind"] == "Combat":
                trace = actions.get((segment, event.get("action")), [])
                if d.get("capturePoint") in ("before_payment", "before_potion_use"):
                    step["capturePoint"] = d["capturePoint"]
                    view = d.get("executionView")
                else:
                    view = next((e["data"]["view"] for _, e in trace if e["kind"] in ("manual_attempt", "submitted")
                                 and e["data"].get("view")), None)
                if view:
                    step["publicView"] = combat_view(raw, view)
            ctx = frame_context(raw)
            if ctx:
                pv = dict(step.get("publicView") or {})
                pv.update(ctx)
                step["publicView"] = pv
            window = windows.get((segment, d.get("choice")), {})
            if d.get("candidates") is not None:
                step["minSelect"], step["maxSelect"] = window.get("min", d.get("minSelect")), window.get("max", d.get("maxSelect"))
                step["candidates"] = d["candidates"]
            if engine is None:
                step["status"] = "validated"
                continue
            history_group = segment if formats[segment].get("roomDecisions") else key
            fresh = group != history_group or prev is None or ready_at is None or (ready_at >= pos and not arrived) or d["step"] != last_step + 1
            if fresh:
                engine.reset_game(game)
            resp = engine.infer(req_id=pos, game=game, frame_bytes=raw, prev_action=-1 if fresh else prev)
            if not resp.get("ok") or resp.get("character_mismatch"):
                raise ValueError(resp.get("error", "model character mismatch"))
            if resp.get("frame_character") != header.get("character"):
                raise ValueError("unknown or incompatible frame character")
            # The final guard choice can override the largest policy probability.
            chosen = engine.games[game].pending_recommended
            ranking = [{"row": a["row"], "probability": a["prob"]} for a in resp["actions"] if not a["banned"]]
            ranking.sort(key=lambda item: item["row"] != chosen)
            step.update(status="analyzed", context="combat_partial_reset" if fresh or resp["trackers_reset"] else "recorded_sequence",
                        recommendedRow=chosen, ranking=ranking, estimatedPwin=resp["pwin"],
                        guardEvent=resp["ux_guard_event"], guardReason=resp["ux_guard_reason"])
            if shop_branches and first_shop:
                from shop_branch import simulate
                following = shop_continuation(events, pos, formats[segment], engine.model, actions, choices)
                step["shopBranch"] = simulate(engine, game, raw, display_vocab(), step.get("shopOpening"), following)
            if player["status"] == "confirmed":
                step["agreesWithFirst"] = player["rows"] == [chosen]
            elif (player["status"] == "confirmed_selection"
                  and d["kind"] == "CardSelect"
                  and step.get("minSelect") == 1 and step.get("maxSelect") == 1
                  and len(player.get("rows") or ()) == 1):
                step["agreesWithFirst"] = player["rows"] == [chosen]
            if d["kind"] == "CardSelect":
                step["candidatePriority"] = [r for r in ranking if d["rows"][r["row"]]["verb"] == 7]
            selected = player.get("rows", [])
            single_action = d["kind"] != "CardSelect" or step.get("minSelect") == step.get("maxSelect") == 1
            prev = selected[0] if single_action and len(selected) == 1 else None
            ready_at, last_step, group = confirmed_at, d["step"], history_group
        except (ValueError, KeyError, TypeError, RuntimeError, AssertionError, IndexError) as exc:
            step.update(status="unavailable", reason=str(exc) or type(exc).__name__)
            group = None
    annotate_combat_equivalence(steps)
    outcome = next(((e.get("data") or {}).get("isVictory") for e in reversed(events) if e["kind"] == "run_ended"), None)
    reloads = max(0, len({e.get("segment") for e in events if e.get("segment")}) - 1)
    gaps = sum(1 for s in steps if s.get("kind") == "gap")
    decision_gaps = sum(1 for s in steps if s.get("kind") in ("decision_gap", "observation_unavailable"))
    return {"modVersion": MOD_VERSION, "outcome": outcome, "modeName": header.get("mode"), "ascension": header.get("ascension"), "analyzer": VERSION, "encoderBaseline": BASELINE, "runId": header.get("runId"), "character": header.get("character"),
            "scope": "recorded_decisions", "decisionCount": sum(s.get("step") is not None for s in steps),
            "reloads": reloads, "gaps": gaps, "decisionGaps": decision_gaps,
            "steps": steps}


def _freeze_sig(val):
    return tuple(_freeze_sig(x) for x in val) if isinstance(val, list) else val


def _hand_card_signature(c):
    if c.get("cardSig") is not None:
        return _freeze_sig(c["cardSig"])
    return (
        c.get("card"),
        c.get("level", 0),
        c.get("cost"),
        c.get("enchant") or "",
        c.get("enchantAmount", 0),
    )


def annotate_combat_equivalence(steps):
    """Tag identical-card choices and same-turn reordered plays without altering model rankings."""
    for i, s in enumerate(steps):
        if s.get("kind") != "Combat" or s.get("status") != "analyzed" or s.get("agreesWithFirst") is not False:
            continue
        actual = s.get("actual") or {}
        if actual.get("status") != "confirmed" or len(actual.get("rows", [])) != 1:
            continue
        rows = s.get("rows") or []
        a_idx = actual["rows"][0]
        r_idx = s.get("recommendedRow")
        if r_idx is None or not (0 <= a_idx < len(rows)) or not (0 <= r_idx < len(rows)):
            continue
        a_row, r_row = rows[a_idx], rows[r_idx]
        if a_row.get("verb") != 3 or r_row.get("verb") != 3:
            continue
        hand = {c.get("instance"): _hand_card_signature(c)
                for c in (s.get("publicView") or {}).get("hand", []) if c.get("instance") is not None}
        a_card = hand.get(a_row.get("instance"))
        r_card = hand.get(r_row.get("instance"))
        if a_card is not None and a_card == r_card and a_row.get("targetId") == r_row.get("targetId"):
            s["equivalentChoice"] = "identical_card"
            continue
        for j in range(i + 1, len(steps)):
            nj = steps[j]
            if (nj.get("segment") != s.get("segment") or nj.get("combat") != s.get("combat")
                    or nj.get("turn") != s.get("turn")):
                break
            if nj.get("kind") != "Combat":
                continue
            na = nj.get("actual") or {}
            if na.get("status") != "confirmed" or len(na.get("rows", [])) != 1:
                continue
            nrows = nj.get("rows") or []
            ni = na["rows"][0]
            if not (0 <= ni < len(nrows)):
                continue
            nr = nrows[ni]
            if nr.get("verb") != 3 or nr.get("targetId") != r_row.get("targetId"):
                continue
            nhand = {c.get("instance"): _hand_card_signature(c)
                     for c in (nj.get("publicView") or {}).get("hand", []) if c.get("instance") is not None}
            if (nr.get("instance") == r_row.get("instance")
                    or (r_card is not None and nhand.get(nr.get("instance")) == r_card)):
                s["equivalentChoice"] = "same_turn_reordered"
                s["playedLaterAtStep"] = j + 1
                break


def supports_model_run(header):
    return (header.get("character") in SUPPORTED_CHARACTERS
            and header.get("mode") == "Standard" and not header.get("modifiers")
            and (not header.get("custom") or header.get("ascension") == 10))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("journal", type=Path)
    parser.add_argument("--model", type=Path, help="Author-provided local checkpoint; omit for capture validation")
    parser.add_argument("--device", default="cpu")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    events = resolve(args.journal)
    if events[0]["kind"] != "run_header":
        parser.error("This analyzer requires a .review.jsonl journal (schema 2).")
    header = events[0]["data"]
    engine = metadata = None
    if args.model:
        if not supports_model_run(header):
            parser.error("Unsupported run for model analysis (see --help and README)")
        if not any(e["kind"] == "decision_frame" for e in events):
            parser.error("No observation frames in the committed journal.")
        print("PROGRESS 0/1 0 loading_model", file=sys.stderr, flush=True)
        from infer import AdvisorEngine, load_model, resolve_device
        model_hash = digest(args.model)
        model = load_model(args.model.resolve(), device=resolve_device(args.device), vocab_dir=VENDOR / "vocab")
        if model.effective_character != header["character"]:
            parser.error(f"Journal character={header['character']}; checkpoint character={model.effective_character}.")
        engine = AdvisorEngine.from_loaded_model(model, ux_guard=True, allow_auto_switch=False)
        metadata = {"sha256": model_hash, "file": args.model.name, "weights": model.weights,
                    "version": model.version, "resetFlags": model.reset_flags, "character": model.effective_character,
                    "uxGuard": "v6", "uxGuardSHA256": digest(VENDOR / "server" / "ux_guard.py")}
    report = analyze(events, engine, shop_branches=engine is not None)
    report["model"] = metadata
    report["mode"] = "inference" if engine else "capture_validation"
    tag = metadata["sha256"][:12] if metadata else "validation"
    output = args.output or (args.journal.parent / "reports" / f"{header['historyStartTime']}-{header['character']}-{tag}.json")
    if output.resolve() in {args.journal.resolve(), args.model.resolve() if args.model else None}:
        parser.error("Output must be separate from the journal and checkpoint.")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=output.parent, delete=False) as temp:
        name = temp.name
    try:
        Path(name).write_text(json.dumps(report, ensure_ascii=False, allow_nan=False, indent=2), encoding="utf-8")
        os.replace(name, output)
    finally:
        Path(name).unlink(missing_ok=True)
    if metadata:
        from history_reports import register
        try:
            register(args.journal, report["runId"], metadata["sha256"], output)
        except OSError as exc:
            print(f"Report saved; history index unavailable: {exc}", file=sys.stderr)
    print(f"{output} ({report['decisionCount']} decision frames)")
    counts = {}
    for step in report["steps"]:
        status = step.get("status", step.get("kind"))
        counts[status] = counts.get(status, 0) + 1
    if counts:
        print(json.dumps(counts, ensure_ascii=False))
    reasons = defaultdict(int)
    for step in report["steps"]:
        if step.get("status") == "unavailable":
            reasons[step["reason"]] += 1
    for reason, count in reasons.items():
        print(f"{count} unavailable: {reason}")
    if not report["decisionCount"]:
        print("No committed observation frames. Older recordings support timeline review only.")


if __name__ == "__main__":
    main()
