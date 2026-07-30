# BonehostStats

Live match/scoreboard tracker for BoneHost CS2 servers. A CounterStrikeSharp
plugin derived from [CompStats](https://github.com/vindict6/CompStats), with
the MatchLibrarian match-JSON archive and the idle-spectator kicker removed.

What it does:

- Tracks per-player match stats in memory: kills, deaths, assists, headshots,
  damage, utility damage, enemies flashed, MVPs, score.
- Writes a **live scoreboard snapshot** (`scoreboard.json`) every 3 seconds and
  on round end, atomically, to `$BONEHOST_STATS_DIR` (falls back to
  `configs/plugins/BonehostStats/live/` on vanilla installs). The BoneHost
  panel's Scoreboard tab and each server's public stats page read this file.
- Restarts the match (`mp_restartgame 1`) 90 seconds after the last active
  human leaves, so the next visitors get a fresh game.
- `css_players` (server console): prints tracked stats for humans.

Releases are built by GitHub Actions on every push to `main` and consumed by
the BoneHost addon store (`assetMatch: BonehostStats.*\.zip`), which deploys
it as a hidden always-on plugin outside the FTP-visible tree.

SteamIDs in the snapshot are serialized as strings — a SteamID64 overflows
JavaScript number precision.
