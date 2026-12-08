"""Post-turn combat state comparison used by the unified replay daemon."""


def _card_sig(c: dict) -> tuple:
    return (c.get("card", ""), int(c.get("level", 0)), int(c.get("cost", 0)),
            c.get("enchant", ""), int(c.get("enchantAmount", 0)))


def _card_multiset(cards: list[dict]) -> list[tuple]:
    return sorted(_card_sig(c) for c in cards)


def diff_post_turn_states(player_snap: dict, model_snap: dict) -> tuple[bool, list[str]]:
    """Compare two post-turn snapshots across all gameplay-relevant dimensions."""
    reasons: list[str] = []
    p_end = bool(player_snap.get("combatEnded"))
    m_end = bool(model_snap.get("combatEnded"))
    if p_end != m_end:
        reasons.append("combat_ended_diff")
    elif p_end and bool(player_snap.get("victory")) != bool(model_snap.get("victory")):
        reasons.append("victory_diff")

    ps = player_snap.get("state") or {}
    ms = model_snap.get("state") or {}

    if ps.get("hp") != ms.get("hp"):
        reasons.append(f"hp({ps.get('hp')}->{ms.get('hp')})")
    if ps.get("maxHp") != ms.get("maxHp"):
        reasons.append(f"maxHp({ps.get('maxHp')}->{ms.get('maxHp')})")
    if ps.get("gold") != ms.get("gold"):
        reasons.append(f"gold({ps.get('gold')}->{ms.get('gold')})")
    if not (p_end and m_end):
        if ps.get("block") != ms.get("block"):
            reasons.append(f"block({ps.get('block')}->{ms.get('block')})")
        if ps.get("energy") != ms.get("energy"):
            reasons.append(f"energy({ps.get('energy')}->{ms.get('energy')})")
        if ps.get("stars") != ms.get("stars"):
            reasons.append("stars")
        if ps.get("orbCapacity") != ms.get("orbCapacity") or ps.get("orbs") != ms.get("orbs"):
            reasons.append("orbs")
        if ps.get("powers") != ms.get("powers"):
            reasons.append("player_powers")
        if ps.get("allies") != ms.get("allies"):
            reasons.append("allies")
        if ps.get("enemies") != ms.get("enemies"):
            reasons.append("enemies")

    if ps.get("potions") != ms.get("potions"):
        reasons.append("potions")
    if ps.get("relics") != ms.get("relics"):
        reasons.append("relics")
    if ps.get("deck") != ms.get("deck"):
        reasons.append("deck")

    if not (p_end and m_end):
        p_draw = [_card_sig(c) for c in (ps.get("drawPile") or [])]
        m_draw = [_card_sig(c) for c in (ms.get("drawPile") or [])]
        if p_draw != m_draw:
            if sorted(p_draw) == sorted(m_draw):
                reasons.append("drawPile_order")
            else:
                reasons.append("drawPile")
        p_hand = [_card_sig(c) for c in (ps.get("hand") or [])]
        m_hand = [_card_sig(c) for c in (ms.get("hand") or [])]
        if p_hand != m_hand:
            reasons.append("hand")
        p_disc = _card_multiset(ps.get("discardPile") or [])
        m_disc = _card_multiset(ms.get("discardPile") or [])
        if p_disc != m_disc:
            reasons.append("discardPile")
        if _card_multiset(ps.get("exhaustPile") or []) != _card_multiset(ms.get("exhaustPile") or []):
            reasons.append("exhaustPile")

    return (len(reasons) > 0, reasons)
