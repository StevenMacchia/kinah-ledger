namespace KinahLedger.Session;

/// <summary>Game events the tracker counts, as read from the chat lines on screen.</summary>
public abstract record GameEvent(DateTime Time)
{
    /// <summary>
    /// How the pickup was read, for the recent pickups strip and the "from loot list" tag: "chat", "chat · recovered" (a
    /// line read again or counted from a read that didn't line up), "loot list" (the list beside the character, which the
    /// chat never confirmed), or with " · guessed" when the name was partly hidden and taken as its closest item.
    /// </summary>
    public string Via { get; init; } = "";
    /// <summary>True when the chat never confirmed this pickup as read: from the loot list, or a guessed name, unless a second read of a rare drop confirmed it (RareGate).</summary>
    public bool Unconfirmed => !Via.Contains("confirmed") && (Via.Contains("loot list") || Via.Contains("guessed"));
}

public sealed record ItemAcquired(DateTime Time, long ItemId, int Count, bool Bound) : GameEvent(Time);
public sealed record KinahChanged(DateTime Time, long Delta, bool Bound) : GameEvent(Time)
{
    /// <summary>Bound Kina of a kill's size with a kill of the player's beside it: that kill's Kina, counted as farming Kinah anywhere (TrackerSession.KillPaid).</summary>
    public bool KillPay { get; init; }
}
public sealed record MobKilled(DateTime Time, long MobId) : GameEvent(Time)
{
    /// <summary>
    /// The game's own data counted this kill of the player's (FightCounted, a moment before the line): the line is only its
    /// witness, never a kill of its own (TrackerSession.KillLine).
    /// </summary>
    public bool GameCounted { get; init; }
}
/// <summary>
/// A kill or death of the player's as the game's own messages tell it (Packets/FightTally.cs): a kill of a player
/// (<paramref name="Player"/>) or of a monster, or the player's death (<paramref name="Death"/>; Player then means a
/// player killed them). <paramref name="Name"/> is the other player's, when the game named one.
/// </summary>
/// <summary>Rank Points the player lost (a death in the Abyss costs some), as the game's own messages tell it.</summary>
public sealed record RankPointsLost(DateTime Time, long Amount) : GameEvent(Time);
public sealed record FightCounted(DateTime Time, bool Player, bool Death, string Name) : GameEvent(Time)
{
    /// <summary>A player's death at someone else's hand that the player hit in the 30 s before: a PvP kill, counted as an assist too.</summary>
    public bool Assist { get; init; }
}
/// <summary>Points-type pickups (Soul Points, Abyss Points). Guaranteed per kill, so they mark kills and never count as drops.</summary>
/// <param name="Enemy">For Soul Points: the kind of enemy the line names, as read ("Obtained 1 Drakan Probe Soul Points."). One line per kill, so it says which enemy died.</param>
public sealed record CurrencyGained(DateTime Time, string Name, long Amount, string Enemy = "") : GameEvent(Time);
/// <summary>A pet Soul Crystal ("Obtained 1 Natura Soul Crystals."). Tracked by zone for pet farming; never a drop, never a kill.</summary>
/// <summary>A "Soul: Drakan Probe (Bound)" row in the loot list beside the character: the soul every enemy drops, so one kill of that kind.</summary>
public sealed record EnemySoul(DateTime Time, string Kind) : GameEvent(Time);
public sealed record PetCrystal(DateTime Time, string Name, int Count) : GameEvent(Time);
/// <summary>A gather attempt that yielded nothing ("Essence Extraction failed"). Counts as a node attempt.</summary>
public sealed record GatherFailed(DateTime Time, string Skill) : GameEvent(Time);
/// <summary>A quest, title or box reward ("Acquired Artisan's Refining Stone (Bound) x3."). Logged, never counted as farming.</summary>
public sealed record RewardReceived(DateTime Time, string Name, int Count) : GameEvent(Time);
/// <summary>An experience gain line. Counted as a kill when the chat tab doesn't show kill lines themselves.</summary>
public sealed record XpGained(DateTime Time, long Amount) : GameEvent(Time);

/// <summary>One of the player's own Market listings sold: what, how many, for how much in total. Never who bought it (the game doesn't say).</summary>
/// <param name="World">The line named the World Market (open from 2026-11-25: every server of the faction and region, 20% sales tax), so the sale is not this server's price.</param>
public sealed record MarketSold(DateTime Time, string Item, int Qty, long Total, bool World = false) : GameEvent(Time);
/// <summary>The player listed something on the Market: kept on this PC only, so a later sale can say how long it took.</summary>
public sealed record MarketListed(DateTime Time, string Item, int Qty, long Price, bool World = false) : GameEvent(Time);
/// <summary>One of the player's own listings expired unsold.</summary>
public sealed record MarketExpired(DateTime Time, string Item, int Qty, bool World = false) : GameEvent(Time);
/// <summary>A craft finished: the item and whether it worked. Materials and cost aren't shown in chat, so they aren't counted.</summary>
/// <param name="Combo">The combo roll after a craft (the crafting panel turns blue): whether that craft's item was upgraded, not another craft.</param>
public sealed record CraftResult(DateTime Time, string Item, bool Ok, bool Combo = false) : GameEvent(Time)
{
    /// <summary>What one success of this recipe makes, from the panel's recipe level (RecipeBook.YieldFor); null when it isn't known.</summary>
    public int? Makes { get; init; }
    /// <summary>The crafting panel's queue the race ran in (TrackerSession counts them from 1; 0 for none), so a queue's crafts filed under a guess can move to the recipe read later.</summary>
    public int Queue { get; init; }
    /// <summary>Crafts of the queue that ran before this one without their race being seen (the queue's count jumped past them): they happened, their outcome isn't known, and they are counted as nothing.</summary>
    public int Unseen { get; init; }
    /// <summary>For a combo: the count the pop-up beside the character showed for the craft before it (CraftLedger.PopupSays), when that is what says the combo was won; null for a race read off the panel.</summary>
    public int? Popup { get; init; }
}
/// <summary>An enchant attempt: the item, the step (+From to +To, -1 when the line didn't show it) and whether it worked.</summary>
public sealed record EnchantResult(DateTime Time, string Item, int From, int To, bool Ok) : GameEvent(Time);
