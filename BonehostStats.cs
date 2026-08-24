using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;

using CsTimer = CounterStrikeSharp.API.Modules.Timers.Timer;

namespace BonehostStats
{
    // Live match/scoreboard tracker for BoneHost servers.
    //
    // Derived from CompStats, minus the MatchLibrarian match-JSON archive and
    // the idle-spectator kicker. What remains: in-memory per-player stat
    // tracking (kills/deaths/assists/damage/utility/flashes/headshots), the
    // no-humans match reset, css_players — plus a LIVE scoreboard snapshot
    // written every few seconds as JSON for the panel scoreboard and the
    // per-server public stats page.
    //
    // The snapshot lands in $BONEHOST_STATS_DIR (the container's web root,
    // set by the BoneHost entrypoint). Without that env var it falls back to
    // the plugin's config dir, so the plugin still works on vanilla installs.
    [MinimumApiVersion(80)]
    public class BonehostStats : BasePlugin
    {
        public class PlayerMatchData
        {
            public ulong SteamID { get; set; }
            public string Name { get; set; } = "Unknown";
            public bool IsBot { get; set; }

            public int CurrentTeam { get; set; }
            public int CurrentKills { get; set; }
            public int CurrentRoundKills { get; set; }
            public int CurrentDeaths { get; set; }
            public int CurrentAssists { get; set; }
            public int CurrentMVPs { get; set; }
            public int CurrentScore { get; set; }
            public int CurrentHeadshotKills { get; set; }
            public int CurrentDamage { get; set; }
            public int CurrentUtilityDamage { get; set; }
            public int CurrentEnemiesFlashed { get; set; }
            public long JoinedAt { get; set; }
        }

        public class KillFeedEntry
        {
            [JsonPropertyName("round")] public int Round { get; set; }
            [JsonPropertyName("attacker")] public string Attacker { get; set; } = "";
            [JsonPropertyName("attackerTeam")] public int AttackerTeam { get; set; }
            [JsonPropertyName("victim")] public string Victim { get; set; } = "";
            [JsonPropertyName("victimTeam")] public int VictimTeam { get; set; }
            [JsonPropertyName("weapon")] public string Weapon { get; set; } = "";
            [JsonPropertyName("headshot")] public bool Headshot { get; set; }
            [JsonPropertyName("ts")] public long Ts { get; set; }
        }

        // Wire format for the live snapshot. SteamIDs travel as STRINGS —
        // a ulong overflows JavaScript's Number precision.
        public class LivePlayer
        {
            [JsonPropertyName("steamId")] public string SteamId { get; set; } = "";
            // Targeting handles for the panel's player actions: the engine
            // userid (#<userid> in admin commands) and the controller slot.
            [JsonPropertyName("userId")] public int UserId { get; set; } = -1;
            [JsonPropertyName("slot")] public int Slot { get; set; } = -1;
            // Seconds since this player was first seen this match.
            [JsonPropertyName("connectedFor")] public long ConnectedFor { get; set; }
            [JsonPropertyName("name")] public string Name { get; set; } = "";
            [JsonPropertyName("bot")] public bool Bot { get; set; }
            [JsonPropertyName("team")] public int Team { get; set; }
            [JsonPropertyName("alive")] public bool Alive { get; set; }
            [JsonPropertyName("health")] public int Health { get; set; }
            [JsonPropertyName("kills")] public int Kills { get; set; }
            [JsonPropertyName("deaths")] public int Deaths { get; set; }
            [JsonPropertyName("assists")] public int Assists { get; set; }
            [JsonPropertyName("mvps")] public int Mvps { get; set; }
            [JsonPropertyName("score")] public int Score { get; set; }
            [JsonPropertyName("ping")] public int Ping { get; set; }
            [JsonPropertyName("money")] public int Money { get; set; }
            [JsonPropertyName("damage")] public int Damage { get; set; }
            [JsonPropertyName("utilityDamage")] public int UtilityDamage { get; set; }
            [JsonPropertyName("enemiesFlashed")] public int EnemiesFlashed { get; set; }
            [JsonPropertyName("headshotKills")] public int HeadshotKills { get; set; }
            [JsonPropertyName("adr")] public double Adr { get; set; }
            [JsonPropertyName("hsPercent")] public double HsPercent { get; set; }
        }

        public class LiveSnapshot
        {
            [JsonPropertyName("map")] public string Map { get; set; } = "";
            [JsonPropertyName("warmup")] public bool Warmup { get; set; }
            [JsonPropertyName("round")] public int Round { get; set; }
            [JsonPropertyName("ctScore")] public int CtScore { get; set; }
            [JsonPropertyName("tScore")] public int TScore { get; set; }
            [JsonPropertyName("matchComplete")] public bool MatchComplete { get; set; }
            [JsonPropertyName("updated")] public long Updated { get; set; }
            [JsonPropertyName("players")] public List<LivePlayer> Players { get; set; } = new();
            [JsonPropertyName("killfeed")] public List<KillFeedEntry> Killfeed { get; set; } = new();
        }

        private readonly ConcurrentDictionary<ulong, PlayerMatchData> _playerLookup = new();
        private readonly List<KillFeedEntry> _killFeed = new();
        private const int KillFeedCap = 40;

        private int _currentRound = 1;
        private int _ctWins = 0;
        private int _tWins = 0;
        private bool _matchEndedNormally = false;

        private const int TEAM_CT_MANAGER_ID = 3;
        private const int TEAM_T_MANAGER_ID = 2;

        private readonly Dictionary<int, int> _lastDeathTick = new();

        private CsTimer? _noHumansRestartTimer = null;
        private CsTimer? _snapshotTimer = null;

        // Utilities.GetPlayers() must not be called before the engine's entity
        // system exists. CounterStrikeSharp resolves the entity list through a
        // Lazy<> that CACHES a failed first attempt — one early call (e.g. from
        // Load() at server boot) poisons GetPlayers() for every plugin in the
        // process for the rest of its life ("Entity system yet is not
        // initialized", every tick, forever). So nothing here touches players
        // until the first map has started; a hot load mid-map is already safe.
        private volatile bool _entitiesReady = false;

        public override string ModuleName => "BonehostStats";
        public override string ModuleVersion => "1.2.0";
        public override string ModuleAuthor => "BoneHost";

        public override void Load(bool hotReload)
        {
            RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath, HookMode.Post);
            RegisterEventHandler<EventRoundOfficiallyEnded>(OnRoundEnded, HookMode.Post);
            RegisterEventHandler<EventRoundPrestart>(OnRoundPrestart, HookMode.Post);
            RegisterEventHandler<EventCsWinPanelMatch>(OnMatchEnd, HookMode.Post);
            RegisterEventHandler<EventPlayerDisconnect>(OnPlayerDisconnect, HookMode.Post);
            RegisterEventHandler<EventPlayerHurt>(OnPlayerHurt, HookMode.Post);
            RegisterEventHandler<EventPlayerBlind>(OnPlayerBlind, HookMode.Post);

            AddCommand("css_players", "Print tracked player stats (humans only)", (caller, cmdInfo) =>
            {
                if (caller != null) cmdInfo.ReplyToCommand("Command disabled for players.");
                else PrintPlayerStats(caller, cmdInfo);
            });

            _entitiesReady = hotReload;
            RegisterListener<Listeners.OnMapStart>(_ => { _entitiesReady = true; });

            // Ad-spam chat guard. Spam bots half-connect (never reaching
            // SIGNONSTATE_FULL, so they are invisible on the scoreboard) and
            // send `say` with ad text; the engine logs it as "Console<0>".
            // Fully-joined players on a team are never touched - this only
            // filters domain-bearing messages from senders that are not real,
            // present players, blocks them before they reach anyone's chat,
            // and tells online admins what happened.
            AddCommandListener("say", OnSayGuard, HookMode.Pre);
            AddCommandListener("say_team", OnSayGuard, HookMode.Pre);

            // Live snapshot cadence. Cheap: a few KB of JSON, written atomically.
            // Not written synchronously here: see _entitiesReady.
            _snapshotTimer = AddTimer(3.0f, WriteLiveSnapshot, TimerFlags.REPEAT);

            Console.WriteLine($"[BonehostStats] Loaded. Live snapshot -> {SnapshotPath}");
        }

        public override void Unload(bool hotReload)
        {
            if (_noHumansRestartTimer != null) { _noHumansRestartTimer.Kill(); _noHumansRestartTimer = null; }
            if (_snapshotTimer != null) { _snapshotTimer.Kill(); _snapshotTimer = null; }

            DeregisterEventHandler<EventPlayerDeath>(OnPlayerDeath, HookMode.Post);
            DeregisterEventHandler<EventRoundOfficiallyEnded>(OnRoundEnded, HookMode.Post);
            DeregisterEventHandler<EventRoundPrestart>(OnRoundPrestart, HookMode.Post);
            DeregisterEventHandler<EventCsWinPanelMatch>(OnMatchEnd, HookMode.Post);
            DeregisterEventHandler<EventPlayerDisconnect>(OnPlayerDisconnect, HookMode.Post);
            DeregisterEventHandler<EventPlayerHurt>(OnPlayerHurt, HookMode.Post);
            DeregisterEventHandler<EventPlayerBlind>(OnPlayerBlind, HookMode.Post);
        }

        // -- ad-spam chat guard ------------------------------------------

        private static readonly Regex AdDomainRx = new(
            @"[a-z0-9][a-z0-9-]*\.(com|net|org|xyz|gg|io|ru|shop|store|top|club|site|online|link|fun)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly string[] AllowedDomains =
        {
            "steamcommunity.com", "bonehost.org", "cssharp.dev",
            "discord.gg/35bnbp5jny", "buymeacoffee.com",
        };

        private HookResult OnSayGuard(CCSPlayerController? caller, CommandInfo info)
        {
            try
            {
                // A real, fully-joined player on a team owns their chat.
                if (caller != null && caller.IsValid && !caller.IsBot
                    && caller.Connected == PlayerConnectedState.PlayerConnected
                    && caller.TeamNum >= 1)
                    return HookResult.Continue;

                var msg = info.ArgString ?? "";
                if (!AdDomainRx.IsMatch(msg)) return HookResult.Continue;
                var lower = msg.ToLowerInvariant();
                foreach (var ok in AllowedDomains)
                    if (lower.Contains(ok)) return HookResult.Continue;

                var who = (caller != null && caller.IsValid)
                    ? $"{caller.PlayerName} [{caller.SteamID}]"
                    : "half-connected client (console-spoofed)";
                var shortMsg = msg.Length > 90 ? msg.Substring(0, 90) + "..." : msg;
                Console.WriteLine($"[BonehostStats] AdGuard blocked chat from {who}: {shortMsg}");

                if (_entitiesReady)
                {
                    foreach (var p in Utilities.GetPlayers())
                    {
                        if (p == null || !p.IsValid || p.IsBot) continue;
                        if (!AdminManager.PlayerHasPermissions(p, "@css/generic")) continue;
                        p.PrintToChat($" [BoneHost] Blocked ad spam from {who}: {shortMsg}");
                    }
                }
                return HookResult.Handled;
            }
            catch
            {
                return HookResult.Continue;
            }
        }

        // ── live snapshot ────────────────────────────────────────────────

        private string SnapshotDir
        {
            get
            {
                var env = Environment.GetEnvironmentVariable("BONEHOST_STATS_DIR");
                if (!string.IsNullOrEmpty(env)) return env;
                return Path.Combine(Server.GameDirectory, "csgo", "addons", "counterstrikesharp",
                    "configs", "plugins", "BonehostStats", "live");
            }
        }
        private string SnapshotPath => Path.Combine(SnapshotDir, "scoreboard.json");

        private void WriteLiveSnapshot()
        {
            try
            {
                var snap = BuildSnapshot();
                var json = JsonSerializer.Serialize(snap);
                Directory.CreateDirectory(SnapshotDir);
                var tmp = SnapshotPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, SnapshotPath, true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BonehostStats] snapshot write failed: {ex.Message}");
            }
        }

        private LiveSnapshot BuildSnapshot()
        {
            UpdateTeamScores();
            var snap = new LiveSnapshot
            {
                Map = Server.MapName ?? "",
                Warmup = IsWarmup(),
                Round = _currentRound,
                CtScore = _ctWins,
                TScore = _tWins,
                MatchComplete = _matchEndedNormally,
                Updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };

            List<CCSPlayerController> players;
            if (!_entitiesReady) return snap;
            try
            {
                players = Utilities.GetPlayers()
                    .Where(p => p != null && p.IsValid && !p.IsHLTV
                        && p.Connected == PlayerConnectedState.PlayerConnected)
                    .ToList();
            }
            catch { players = new List<CCSPlayerController>(); }

            int roundsPlayed = Math.Max(_ctWins + _tWins, 1);
            foreach (var p in players)
            {
                try
                {
                    var data = GetOrAddPlayer(p);
                    data.Name = p.PlayerName ?? data.Name;
                    data.CurrentTeam = p.TeamNum;
                    data.CurrentScore = GetPlayerScore(p);
                    data.CurrentMVPs = GetPlayerMVP(p);

                    bool alive = false;
                    int health = 0;
                    try
                    {
                        var pawnHandle = p.PlayerPawn;
                        if (pawnHandle != null && pawnHandle.IsValid)
                        {
                            var pawn = pawnHandle.Value;
                            if (pawn != null && pawn.IsValid && pawn.LifeState == (byte)LifeState_t.LIFE_ALIVE)
                            {
                                alive = true;
                                health = Math.Max(pawn.Health, 0);
                            }
                        }
                    }
                    catch { /* pawn freed mid-read */ }

                    int userId = -1;
                    try { userId = p.UserId.HasValue ? (int)p.UserId.Value : -1; } catch { }
                    snap.Players.Add(new LivePlayer
                    {
                        SteamId = p.IsBot ? "" : data.SteamID.ToString(),
                        UserId = userId,
                        Slot = p.Slot,
                        ConnectedFor = data.JoinedAt > 0 ? Math.Max(0, snap.Updated - data.JoinedAt) : 0,
                        Name = data.Name,
                        Bot = p.IsBot,
                        Team = p.TeamNum,
                        Alive = alive,
                        Health = health,
                        Kills = data.CurrentKills,
                        Deaths = data.CurrentDeaths,
                        Assists = data.CurrentAssists,
                        Mvps = data.CurrentMVPs,
                        Score = data.CurrentScore,
                        Ping = p.IsBot ? 0 : (int)p.Ping,
                        Money = GetPlayerMoney(p),
                        Damage = data.CurrentDamage,
                        UtilityDamage = data.CurrentUtilityDamage,
                        EnemiesFlashed = data.CurrentEnemiesFlashed,
                        HeadshotKills = data.CurrentHeadshotKills,
                        Adr = Math.Round(data.CurrentDamage / (double)roundsPlayed, 1),
                        HsPercent = data.CurrentKills > 0
                            ? Math.Round(data.CurrentHeadshotKills * 100.0 / data.CurrentKills, 1) : 0,
                    });
                }
                catch { /* player freed mid-snapshot */ }
            }

            lock (_killFeed)
            {
                snap.Killfeed = _killFeed.ToList();
            }
            return snap;
        }

        // ── match lifecycle ──────────────────────────────────────────────

        private void ResetMatch(string reason)
        {
            _playerLookup.Clear();
            _lastDeathTick.Clear();
            lock (_killFeed) { _killFeed.Clear(); }
            _currentRound = 1;
            _matchEndedNormally = false;
            Console.WriteLine($"[BonehostStats] Match reset ({reason})");
        }

        private bool IsWarmup()
        {
            try
            {
                var gameRulesProxy = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
                if (gameRulesProxy == null || !gameRulesProxy.IsValid || gameRulesProxy.GameRules == null) return false;
                return gameRulesProxy.GameRules.WarmupPeriod;
            }
            catch { return false; }
        }

        private HookResult OnRoundPrestart(EventRoundPrestart @event, GameEventInfo info)
        {
            foreach (var kvp in _playerLookup) kvp.Value.CurrentRoundKills = 0;

            UpdateTeamScores();
            // A 0-0 score outside warmup means a fresh match: map change,
            // mp_restartgame, etc. Reset the tracked totals to match.
            if (!IsWarmup() && _ctWins == 0 && _tWins == 0)
            {
                ResetMatch("score reset 0-0");
            }
            return HookResult.Continue;
        }

        private HookResult OnMatchEnd(EventCsWinPanelMatch @event, GameEventInfo info)
        {
            _matchEndedNormally = true;
            if (_noHumansRestartTimer != null) { _noHumansRestartTimer.Kill(); _noHumansRestartTimer = null; }
            WriteLiveSnapshot();
            return HookResult.Continue;
        }

        private HookResult OnRoundEnded(EventRoundOfficiallyEnded @event, GameEventInfo info)
        {
            if (IsWarmup()) return HookResult.Continue;
            _currentRound++;
            WriteLiveSnapshot();
            return HookResult.Continue;
        }

        private HookResult OnPlayerDisconnect(EventPlayerDisconnect @event, GameEventInfo info)
        {
            var player = @event.Userid;

            if (player != null && !player.IsBot && !player.IsHLTV)
            {
                var remainingActiveHumans = Utilities.GetPlayers().Count(p =>
                    !p.IsBot && !p.IsHLTV && p.Slot != player.Slot && (p.TeamNum == 2 || p.TeamNum == 3));

                if (remainingActiveHumans == 0 && _noHumansRestartTimer == null && !_matchEndedNormally)
                {
                    Console.WriteLine("[BonehostStats] No active humans detected. Scheduling restart in 90 seconds.");
                    _noHumansRestartTimer = AddTimer(90.0f, OnNoHumansRestartTimer, TimerFlags.STOP_ON_MAPCHANGE);
                }
            }
            return HookResult.Continue;
        }

        private void OnNoHumansRestartTimer()
        {
            _noHumansRestartTimer = null;
            try
            {
                var activeHumans = Utilities.GetPlayers().Count(p =>
                    p != null && p.IsValid && !p.IsBot && !p.IsHLTV && (p.TeamNum == 2 || p.TeamNum == 3));

                if (activeHumans > 0)
                {
                    Console.WriteLine("[BonehostStats] No-humans restart aborted. Active players found.");
                    return;
                }

                Console.WriteLine("[BonehostStats] Last active human left. Restarting game to reset match.");
                Server.ExecuteCommand("mp_restartgame 1");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BonehostStats] No-humans restart timer error: {ex.Message}");
            }
        }

        // ── stat tracking ────────────────────────────────────────────────

        private PlayerMatchData GetOrAddPlayer(CCSPlayerController player)
        {
            if (player == null || !player.IsValid) return new PlayerMatchData();

            ulong steamId = player.SteamID;
            if (steamId == 0) steamId = (ulong)player.Handle.ToInt64();

            return _playerLookup.GetOrAdd(steamId, _ => new PlayerMatchData
            {
                SteamID = steamId,
                Name = player.PlayerName ?? "Unknown",
                IsBot = player.IsBot,
                CurrentTeam = player.TeamNum,
                JoinedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
        }

        private HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
        {
            if (IsWarmup()) return HookResult.Continue;

            try
            {
                var victim = @event.Userid;

                // Prevent processing duplicate events for the same death on the same tick
                if (victim != null && victim.IsValid)
                {
                    int tick = Server.TickCount;
                    if (_lastDeathTick.TryGetValue(victim.Slot, out int lastTick) && lastTick == tick)
                        return HookResult.Continue;
                    _lastDeathTick[victim.Slot] = tick;
                }

                var attacker = @event.Attacker;
                var assister = @event.Assister;
                string weaponName = @event.Weapon ?? "unknown";
                bool isHeadshot = @event.Headshot;

                if (victim != null && victim.IsValid)
                {
                    GetOrAddPlayer(victim).CurrentDeaths++;
                }

                if (attacker != null && attacker.IsValid && attacker != victim)
                {
                    var data = GetOrAddPlayer(attacker);
                    data.CurrentKills++;
                    data.CurrentRoundKills++;
                    if (isHeadshot) data.CurrentHeadshotKills++;
                }

                if (assister != null && assister.IsValid && assister != attacker && assister != victim)
                {
                    GetOrAddPlayer(assister).CurrentAssists++;
                }

                lock (_killFeed)
                {
                    _killFeed.Add(new KillFeedEntry
                    {
                        Round = _currentRound,
                        Attacker = (attacker != null && attacker.IsValid) ? (attacker.PlayerName ?? "Unknown") : "World",
                        AttackerTeam = (attacker != null && attacker.IsValid) ? attacker.TeamNum : 0,
                        Victim = (victim != null && victim.IsValid) ? (victim.PlayerName ?? "Unknown") : "Unknown",
                        VictimTeam = (victim != null && victim.IsValid) ? victim.TeamNum : 0,
                        Weapon = weaponName,
                        Headshot = isHeadshot,
                        Ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    });
                    if (_killFeed.Count > KillFeedCap) _killFeed.RemoveRange(0, _killFeed.Count - KillFeedCap);
                }
            }
            catch { }

            return HookResult.Continue;
        }

        private static readonly HashSet<string> UtilityWeapons = new(StringComparer.OrdinalIgnoreCase)
        {
            "hegrenade", "molotov", "incgrenade", "inferno", "decoy"
        };

        private HookResult OnPlayerHurt(EventPlayerHurt @event, GameEventInfo info)
        {
            if (IsWarmup()) return HookResult.Continue;

            try
            {
                var attacker = @event.Attacker;
                var victim = @event.Userid;

                if (attacker != null && attacker.IsValid && victim != null && victim.IsValid && attacker != victim)
                {
                    // Only count damage against enemies (different teams, both on T/CT)
                    if ((attacker.TeamNum == 2 || attacker.TeamNum == 3) &&
                        (victim.TeamNum == 2 || victim.TeamNum == 3) &&
                        attacker.TeamNum != victim.TeamNum)
                    {
                        var data = GetOrAddPlayer(attacker);
                        int damage = @event.DmgHealth;
                        data.CurrentDamage += damage;

                        string weapon = @event.Weapon ?? "";
                        if (UtilityWeapons.Contains(weapon)) data.CurrentUtilityDamage += damage;
                    }
                }
            }
            catch { }

            return HookResult.Continue;
        }

        private HookResult OnPlayerBlind(EventPlayerBlind @event, GameEventInfo info)
        {
            if (IsWarmup()) return HookResult.Continue;

            try
            {
                var attacker = @event.Attacker;
                var victim = @event.Userid;

                if (attacker != null && attacker.IsValid && victim != null && victim.IsValid && attacker != victim)
                {
                    if ((attacker.TeamNum == 2 || attacker.TeamNum == 3) &&
                        (victim.TeamNum == 2 || victim.TeamNum == 3) &&
                        attacker.TeamNum != victim.TeamNum)
                    {
                        GetOrAddPlayer(attacker).CurrentEnemiesFlashed++;
                    }
                }
            }
            catch { }

            return HookResult.Continue;
        }

        // ── console command ──────────────────────────────────────────────

        private string GetTeamName(int teamNum)
        {
            return teamNum switch { 2 => "T", 3 => "CT", 1 => "SPEC", _ => "None" };
        }

        private void PrintPlayerStats(CCSPlayerController? caller, CommandInfo cmd)
        {
            UpdateTeamScores();

            var humans = Utilities.GetPlayers()
                .Where(p => p != null && p.IsValid && p.Connected == PlayerConnectedState.PlayerConnected)
                .Where(p => !p.IsBot && !p.IsHLTV)
                .ToList();

            cmd.ReplyToCommand($"--- Map: {Server.MapName} | Warmup: {(IsWarmup() ? "Yes" : "No")} | Humans: {humans.Count} | T: {_tWins} CT: {_ctWins} ---");

            foreach (var p in humans)
            {
                try
                {
                    if (!p.IsValid) continue;
                    var data = GetOrAddPlayer(p);
                    string hsPercent = data.CurrentKills > 0
                        ? $"{(data.CurrentHeadshotKills * 100.0 / data.CurrentKills):F1}%" : "0.0%";
                    string kdr = data.CurrentDeaths > 0
                        ? $"{(data.CurrentKills / (double)data.CurrentDeaths):F2}" : data.CurrentKills.ToString("F2");
                    int roundsPlayed = Math.Max(_ctWins + _tWins, 1);
                    cmd.ReplyToCommand(
                        $"[{p.Slot}] {data.Name} | Team:{GetTeamName(p.TeamNum)} K:{data.CurrentKills} D:{data.CurrentDeaths} A:{data.CurrentAssists} " +
                        $"HS:{hsPercent} DMG:{data.CurrentDamage} UD:{data.CurrentUtilityDamage} EF:{data.CurrentEnemiesFlashed} " +
                        $"KDR:{kdr} ADR:{(data.CurrentDamage / (double)roundsPlayed):F1} MVP:{GetPlayerMVP(p)} Score:{GetPlayerScore(p)} Ping:{p.Ping}");
                }
                catch { /* player freed during stat print */ }
            }

            cmd.ReplyToCommand("--- End ---");
        }

        // ── engine readers ───────────────────────────────────────────────

        private int GetPlayerMoney(CCSPlayerController player)
        {
            try
            {
                if (player == null || !player.IsValid) return 0;
                var moneyServices = player.InGameMoneyServices;
                return moneyServices == null ? 0 : moneyServices.Account;
            }
            catch { return 0; }
        }

        private int GetPlayerScore(CCSPlayerController player)
        {
            if (player == null || !player.IsValid) return 0;
            try
            {
                var pi = player.GetType().GetProperty("Score", BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
                if (pi != null && pi.GetValue(player) is int vi) return vi;
            }
            catch { }
            return 0;
        }

        private int GetPlayerMVP(CCSPlayerController player)
        {
            if (player == null || !player.IsValid) return 0;
            try
            {
                var pi = player.GetType().GetProperty("MVPs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
                if (pi != null && pi.GetValue(player) is int vi) return vi;
            }
            catch { }
            return 0;
        }

        private void UpdateTeamScores()
        {
            _ctWins = 0;
            _tWins = 0;
            try
            {
                var teams = Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager");
                foreach (var team in teams)
                {
                    if (team == null || !team.IsValid) continue;
                    if (team.TeamNum == TEAM_T_MANAGER_ID) _tWins = team.Score;
                    else if (team.TeamNum == TEAM_CT_MANAGER_ID) _ctWins = team.Score;
                }
            }
            catch { }
        }
    }
}
