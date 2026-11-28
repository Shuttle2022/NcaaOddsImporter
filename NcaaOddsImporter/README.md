# NCAA Odds Importer

A .NET 10 console utility that imports NCAAB spreads and totals from The Odds API into the existing DuckDB `game_summary` table.

## Configure

For live requests, the API key is read from the DuckDB `apiKeys` table, from the `apiKey` value whose `apiKeyName` is `ODDSAPI_API_TOKEN`.

The default database is `/Users/jaysonread/ncaa_stats.duckdb`. To use another database, set `NCAA_DUCKDB_PATH`.

## Run

From the workspace root:

```sh
dotnet run
```

By default, the importer makes two requests in sequence: the current UTC date, then tomorrow's UTC date. Each request covers 06:00:00Z on its target date through 05:59:59Z the following day. A failure on the first date does not prevent the second request; the program exits with an error if either request fails. Each request reports the number of events received, events without complete spread and total odds, and game rows updated. An optional `YYYYMMDD` argument requests one date. To request from a date onward without an end bound, pass `--from YYYY-MM-DD`; to request an inclusive date range, pass `--from YYYY-MM-DD --to YYYY-MM-DD`. The range API window starts at 06:00:00Z on the from date and ends at 05:59:59Z the day after the to date. Requests use the `us` region, American odds, and the `spreads,totals` markets.

For example, `dotnet run -- --from 2026-11-02 --to 2026-11-13` requests `2026-11-02T06:00:00Z` through `2026-11-14T05:59:59Z`.

At startup on macOS, the importer checks for processes holding the configured DuckDB file and requests their graceful shutdown with `SIGTERM`. It waits up to five seconds for the file to be released, then aborts without force-killing any process that remains. This can interrupt other applications using that database.

The importer prefers usable odds from FanDuel (`fanudel` or `fanduel`), DraftKings, then BetMGM. If none are available, it uses the first bookmaker with both spread and total outcomes. Spread outcomes are matched to the event's `away_team` and `home_team`; the Over outcome supplies the total. Null values are left unchanged in the database.

Response `away_team` and `home_team` names resolve through `teams.oddsAPITeamName` to `teams.espnID`. When both teams resolve, the existing game row is matched by the unordered team pair and a date within one day of the requested date. If only one team resolves, the importer matches a unique nearest game row containing that team within the same date window; it records that team's spread and sets the other team's spread to its inverse. Spread values are aligned to the matched row's stored away/home IDs. Rows with no resolved teams or ambiguous/no game matches are skipped.

## Offline Replay

To replay a saved API response without an API key, set `NCAA_ODDS_RESPONSE_FILE` to its JSON path. Point `NCAA_DUCKDB_PATH` at a test copy of the database to avoid modifying the live database:

```sh
NCAA_DUCKDB_PATH="/tmp/ncaa_stats_test.duckdb" \
NCAA_ODDS_RESPONSE_FILE="/path/to/response.json" \
dotnet run 20261102
```
