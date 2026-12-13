using KinahLedger.Data;
using KinahLedger.Ocr;
using KinahLedger.Packets;

namespace KinahLedger.Session;

/// <summary>
/// The enemy each kill was, from the game's data rather than the screen (2026-12-13, Steven: the game's own data first
/// wherever it can be, the screen's reading only as its backup). Each of the player's kills comes with the monster's
/// number, which Data/EnemyIds.cs names; the kill's Kinah, drops and soul line go to that enemy (SessionEngine.GameKill).
/// The target bar used to say it: a guess with several enemies on the player, English names only, and a read of about
/// 90 ms a second in fights; the nameplates a capture of the whole game a second.
///
/// While the game's data names the enemies here (<see cref="GameNamesEnemies"/>: the reader on and reading kills, the last
/// kills in this zone all named, none unnamed lately), the target bar is read only for the reward, shop and crafting
/// windows' titles (its name-colour read is left out) and the nameplates aren't read at all. A kill whose number isn't
/// known turns the screen's reading back on at once: its pickups go to the target bar's enemy as before, and the target
/// bar's name at the next kills of that number teaches the pair (EnemyIds.Vote), so it is named from then on.
/// </summary>
public sealed partial class TrackerSession
{
    /// <summary>The player's monster kills the game named / didn't, since the start (the audit, replays).</summary>
    public int GameNamedKills { get; private set; }
    public int GameUnnamedKills { get; private set; }
    int _auditNamed, _auditUnnamed;

    /// <summary>The zone the last named kills were in, how many in a row there, and when the last named and unnamed kills came.</summary>
    string? _gameZone;
    int _gameNamedRun;
    DateTime _gameNamedAt = DateTime.MinValue, _gameUnnamedAt = DateTime.MinValue;
    /// <summary>The enemies the game named lately, newest last: the "enemies being fought" while the screen doesn't read them.</summary>
    readonly List<(string Name, DateTime At)> _gameEnemies = new();
    bool _gameNamedWas;

    /// <summary>How many named kills in a row in a zone before the screen's enemy reading stops there.</summary>
    public const int GameNamedRun = 3;
    /// <summary>How long after a kill the game couldn't name the screen keeps reading the enemies (time to learn its number).</summary>
    public const double GameUnnamedSeconds = 120;
    /// <summary>How long after the last named kill the game is still taken to name the enemies here.</summary>
    public const double GameNamedSeconds = 600;
    /// <summary>How far from its kill the target bar's last name can be read and still be that kill's (a read a second).</summary>
    const double VoteBefore = 2.5, VoteAfter = 0.5;

    /// <summary>A raw fight event from the game's data, as it comes: a monster kill of the player's names its enemy.</summary>
    void GameKillSeen(FightEvent f)
    {
        if (f.Kind != FightKind.Kill || !f.Flags.HasFlag(FightFlags.Mine) || f.Flags.HasFlag(FightFlags.VictimMe)
            || !f.Flags.HasFlag(FightFlags.VictimMonster) || f.MonsterId == 0) return;
        if (Update.RemoteConfig.Current.Off("game_enemies")) return;
        var name = EnemyIds.Name(f.MonsterId);
        if (name == null)
        {
            GameUnnamedKills++;
            _gameUnnamedAt = f.At; _gameNamedRun = 0;
            // the target bar's enemy at the kill: one vote for this number's name
            if (Target.Name is { } tn && (f.At - Target.NameAt).TotalSeconds is >= -VoteAfter and <= VoteBefore) name = EnemyIds.Vote(f.MonsterId, tn);
            if (name == null)
            {
                CrashLog.NoteBurst($"enemies: a kill of monster {f.MonsterId}, not known yet: its pickups go to the target bar's enemy ({Target.Name ?? "none"})");
                foreach (var e in FarmEngines()) e.GameKill(null, f.At);
                return;
            }
        }
        else
        {
            GameNamedKills++;
            if (_gameZone != Zone) { _gameZone = Zone; _gameNamedRun = 0; }
            _gameNamedRun++;
            _gameNamedAt = f.At;
        }
        foreach (var e in FarmEngines()) e.GameKill(name, f.At);
        _gameEnemies.RemoveAll(x => x.Name == name);
        _gameEnemies.Add((name, f.At));
        if (_gameEnemies.Count > 4) _gameEnemies.RemoveAt(0);
        if (f.At > _farmAt) _farmAt = f.At;
    }

    /// <summary>A Kina line of the chat, before the game's data takes its count: the crystal line after it is that kill's (SessionEngine.CrystalMob).</summary>
    void ChatKinaSeen(GameEvent ev)
    {
        if (ev is KinahChanged { Delta: > 0 } k && ev.Via != "packets" && !ev.Via.Contains("loot list") && !ev.Via.Contains("balance"))
            foreach (var e in FarmEngines()) e.ChatKinaLine(k.Delta, k.Time);
    }

    /// <summary>An inventory update with a monster soul in it: the soul's kill is whose the update's drops are (SessionEngine.GameSoulItem).</summary>
    void GameSoulSeen(ItemBatch b)
    {
        if (Update.RemoteConfig.Current.Off("game_enemies")) return;
        foreach (var (id, net, unknown) in b.Net())
            if (ItemDictionary.IsMonsterSoul(id) && (unknown || net > 0))
                foreach (var e in FarmEngines()) e.GameSoulItem(id, b.At);
    }

    /// <summary>
    /// True while the game's data names the enemies being fought here: the reader on and reading kills, the last
    /// <see cref="GameNamedRun"/> kills in this zone named, no unnamed kill in the last <see cref="GameUnnamedSeconds"/>, a
    /// named one in the last <see cref="GameNamedSeconds"/>. The target bar's names and the nameplates aren't read then.
    /// </summary>
    internal bool GameNamesEnemies(DateTime now)
    {
        bool on = Packets is { } p && p.Enabled && p.On && p.ReadsFights && !Update.RemoteConfig.Current.Off("game_enemies")
            && _gameZone == Zone && _gameNamedRun >= GameNamedRun
            && (now - _gameUnnamedAt).TotalSeconds > GameUnnamedSeconds && (now - _gameNamedAt).TotalSeconds is >= -5 and <= GameNamedSeconds;
        if (on != _gameNamedWas)
        {
            _gameNamedWas = on;
            CrashLog.Note(on ? $"enemies: named by the game's data in {Zone}: the target bar is read for window titles only, the nameplates not at all"
                : "enemies: the screen reads them again (the target bar's names, the nameplates)");
            // the nameplates' last read stands for nobody now: none of their bars "went" when they come back
            if (on) { Engaged = Array.Empty<string>(); foreach (var e in FarmEngines()) e.ClearEngaged(); }
        }
        return on;
    }

    /// <summary>The enemies the game named in the last minute, while it names them (the context the nameplates gave).</summary>
    IEnumerable<string> GameEnemiesNow(DateTime now) =>
        GameNamesEnemies(now) ? _gameEnemies.Where(x => (now - x.At).TotalSeconds <= RecentTargetSeconds).Select(x => x.Name) : Enumerable.Empty<string>();

    /// <summary>The target bar's enemy to the counts, as each read's events go in; not while the game names the enemies.</summary>
    void ScreenTargetToEngines(DateTime now)
    {
        if (GameNamesEnemies(now)) return;
        Engine.SetTarget(Target.Name, Target.NameAt); Secondary?.SetTarget(Target.Name, Target.NameAt); foreach (var v in Views()) v.SetTarget(Target.Name, Target.NameAt);
    }

    /// <summary>The audit's clause: kills the game named since the last audit.</summary>
    string GameEnemiesAudit()
    {
        int named = GameNamedKills - _auditNamed, unnamed = GameUnnamedKills - _auditUnnamed;
        _auditNamed = GameNamedKills; _auditUnnamed = GameUnnamedKills;
        if (named + unnamed == 0) return "";
        return $" · enemies named by the game's data in {named} of {named + unnamed} kills{(_gameNamedWas ? " (target bar names and nameplates not read)" : "")}";
    }
}
