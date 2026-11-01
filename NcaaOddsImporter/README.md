# NCAA Odds Importer

A .NET 10 console utility that imports NCAAB spreads and totals from SportsDataIO into the existing DuckDB `game_summary` table.

## Configure

For live requests, the API key is read from the DuckDB `apiKeys` table, from the `apiKey` value whose `apiKeyName` is `SPORTS_DATA_IO_API_KEY`.

The default database is `/Users/jaysonread/ncaa_stats.duckdb`. To use another database, set `NCAA_DUCKDB_PATH`.

## Run

From the workspace root:

```sh
dotnet run --project ./NcaaOddsImporter -- 2026-11-02
```

The required argument is a calendar date in `YYYY-MM-DD` form. The importer requests `GameOddsByDate/{date}` from SportsDataIO, passing the database API key as the `key` query parameter.

At startup on macOS, the importer checks for processes holding the configured DuckDB file and requests their graceful shutdown with `SIGTERM`. It waits up to five seconds for the file to be released, then aborts without force-killing any process that remains. This can interrupt other applications using that database.

The importer reads `AwayPointSpread`, `HomePointSpread`, and `OverUnder` from each game's `PregameOdds` array, preferring the non-empty `Consensus` record and otherwise using the first non-empty record. Null values are left unchanged in the database.

Response `AwayTeamID` and `HomeTeamID` values resolve through `teams.sportsDataIOID` to `teams.espnID`. The existing game row is matched by the unordered team pair and a date within one day of the requested date. The nearest unique row is updated. Spread values are aligned to the matched row's stored away/home IDs; ties, missing teams, and missing game rows are skipped.

## Offline Replay

To replay a saved API response without an API key, set `NCAA_ODDS_RESPONSE_FILE` to its JSON path. Point `NCAA_DUCKDB_PATH` at a test copy of the database to avoid modifying the live database:

```sh
NCAA_DUCKDB_PATH="/tmp/ncaa_stats_test.duckdb" \
NCAA_ODDS_RESPONSE_FILE="/path/to/response.json" \
dotnet run --project ./NcaaOddsImporter -- 2026-11-02
```
