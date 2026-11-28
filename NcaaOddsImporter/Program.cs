using System.Globalization;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DuckDB.NET.Data;

DateOnly fromDate;
DateOnly? toDate;
var runCurrentAndTomorrow = args.Length == 0;
if (args.Length == 0)
{
	fromDate = DateOnly.FromDateTime(DateTime.UtcNow);
	toDate = fromDate;
}
else if (args.Length == 1 && DateOnly.TryParseExact(
		args[0],
		"yyyyMMdd",
		CultureInfo.InvariantCulture,
		DateTimeStyles.None,
		out fromDate))
{
	toDate = fromDate;
}
else if (args.Length == 2 && args[0] == "--from" && DateOnly.TryParseExact(
		args[1],
		"yyyy-MM-dd",
		CultureInfo.InvariantCulture,
		DateTimeStyles.None,
		out fromDate))
{
	toDate = null;
}
else if (args.Length == 4 && args[0] == "--from" && args[2] == "--to"
	&& DateOnly.TryParseExact(
		args[1],
		"yyyy-MM-dd",
		CultureInfo.InvariantCulture,
		DateTimeStyles.None,
		out var parsedFromDate)
	&& DateOnly.TryParseExact(
		args[3],
		"yyyy-MM-dd",
		CultureInfo.InvariantCulture,
		DateTimeStyles.None,
		out var parsedToDate)
	&& parsedFromDate <= parsedToDate)
{
	fromDate = parsedFromDate;
	toDate = parsedToDate;
}
else
{
	Console.Error.WriteLine(
		"Usage: NcaaOddsImporter [YYYYMMDD] | --from YYYY-MM-DD [--to YYYY-MM-DD] (from must not be after to)");
	return 2;
}

var responseFile = Environment.GetEnvironmentVariable("NCAA_ODDS_RESPONSE_FILE");

var databasePath = Environment.GetEnvironmentVariable("NCAA_DUCKDB_PATH")
	?? "/Users/jaysonread/ncaa_stats.duckdb";
if (!File.Exists(databasePath))
{
	Console.Error.WriteLine($"DuckDB database not found: {databasePath}");
	return 2;
}

try
{
	await CloseDatabaseConnectionsAsync(databasePath);
	using var httpClient = new HttpClient();
	var apiKey = string.IsNullOrWhiteSpace(responseFile) ? ReadApiKey(databasePath) : null;
	if (!string.IsNullOrWhiteSpace(responseFile))
	{
		var events = await ReadOddsFileAsync(responseFile);
		var summary = UpdateDatabase(databasePath, events, fromDate);
		ReportImport(fromDate, toDate, events.Count, summary);
		return 0;
	}

	if (runCurrentAndTomorrow)
	{
		var allRequestsSucceeded = true;
		foreach (var requestDate in new[] { fromDate, fromDate.AddDays(1) })
		{
			try
			{
				var events = await FetchOddsAsync(httpClient, apiKey!, requestDate, null);
				var summary = UpdateDatabase(databasePath, events, requestDate);
				ReportImport(requestDate, requestDate, events.Count, summary);
			}
			catch (Exception exception)
			{
				Console.Error.WriteLine(
					$"Failed to import odds for {requestDate:yyyy-MM-dd}: {exception.Message}");
				allRequestsSucceeded = false;
			}
		}

		return allRequestsSucceeded ? 0 : 1;
	}

	var requestedEvents = await FetchOddsAsync(httpClient, apiKey!, fromDate, toDate);
	var importSummary = UpdateDatabase(databasePath, requestedEvents, fromDate);
	ReportImport(fromDate, toDate, requestedEvents.Count, importSummary);

	return 0;
}
catch (Exception exception)
{
	Console.Error.WriteLine(exception.Message);
	return 1;
}

static async Task CloseDatabaseConnectionsAsync(string databasePath)
{
	if (!OperatingSystem.IsMacOS())
	{
		throw new PlatformNotSupportedException(
			"Startup cleanup of other DuckDB processes is currently supported on macOS only.");
	}

	var processIds = await FindDatabaseProcessIdsAsync(databasePath);
	foreach (var processId in processIds)
	{
		using var terminate = Process.Start(new ProcessStartInfo
		{
			FileName = "/bin/kill",
			ArgumentList = { "-TERM", processId.ToString(CultureInfo.InvariantCulture) },
			UseShellExecute = false,
			RedirectStandardError = true,
			CreateNoWindow = true
		}) ?? throw new InvalidOperationException("Could not start the process termination command.");

		var error = await terminate.StandardError.ReadToEndAsync();
		await terminate.WaitForExitAsync();
		if (terminate.ExitCode != 0)
		{
			throw new InvalidOperationException(
				$"Could not request shutdown of process {processId}: {error.Trim()}");
		}
	}

	var deadline = DateTime.UtcNow.AddSeconds(5);
	while (DateTime.UtcNow < deadline)
	{
		var remainingProcessIds = await FindDatabaseProcessIdsAsync(databasePath);
		if (remainingProcessIds.Count == 0)
		{
			return;
		}

		await Task.Delay(100);
	}

	throw new TimeoutException(
		$"Process(es) still hold the DuckDB database after shutdown was requested: " +
		string.Join(", ", await FindDatabaseProcessIdsAsync(databasePath)));
}

static async Task<List<int>> FindDatabaseProcessIdsAsync(string databasePath)
{
	using var lsof = Process.Start(new ProcessStartInfo
	{
		FileName = "/usr/sbin/lsof",
		ArgumentList = { "-t", "--", Path.GetFullPath(databasePath) },
		UseShellExecute = false,
		RedirectStandardOutput = true,
		RedirectStandardError = true,
		CreateNoWindow = true
	}) ?? throw new InvalidOperationException("Could not start lsof to inspect the DuckDB database.");

	var output = await lsof.StandardOutput.ReadToEndAsync();
	var error = await lsof.StandardError.ReadToEndAsync();
	await lsof.WaitForExitAsync();
	var processIds = output
		.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
		.Select(value => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
			? processId
			: 0)
		.Where(processId => processId > 0 && processId != Environment.ProcessId)
		.Distinct()
		.ToList();

	if (lsof.ExitCode > 1 || (lsof.ExitCode != 0 && error.Length > 0))
	{
		throw new InvalidOperationException($"Could not inspect DuckDB connections: {error.Trim()}");
	}

	return processIds;
}

static string ReadApiKey(string databasePath)
{
	using var connection = new DuckDBConnection($"DataSource={databasePath}");
	connection.Open();
	using var command = connection.CreateCommand();
	command.CommandText = "SELECT apiKey FROM apiKeys WHERE apiKeyName = ?";
	command.Parameters.Add(new DuckDBParameter { Value = "ODDSAPI_API_TOKEN" });
	using var reader = command.ExecuteReader();
	if (!reader.Read() || reader.IsDBNull(0))
	{
		throw new InvalidOperationException(
			"No ODDSAPI_API_TOKEN value was found in the apiKeys table.");
	}

	var apiKey = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture);
	if (string.IsNullOrWhiteSpace(apiKey) || reader.Read())
	{
		throw new InvalidOperationException(
			"ODDSAPI_API_TOKEN must resolve to exactly one non-empty apiKey value.");
	}

	return apiKey;
}

static async Task<List<OddsEvent>> ReadOddsFileAsync(string path)
{
	await using var responseStream = File.OpenRead(path);
	return await JsonSerializer.DeserializeAsync<List<OddsEvent>>(
		responseStream,
		new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
		?? [];
}

static async Task<List<OddsEvent>> FetchOddsAsync(
	HttpClient httpClient,
	string apiKey,
	DateOnly fromDate,
	DateOnly? toDate)
{
	var fromDateString = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
	var parameters = new Dictionary<string, string>
	{
		["regions"] = "us",
		["oddsFormat"] = "american",
		["markets"] = "spreads,totals",
		["commenceTimeFrom"] = $"{fromDateString}T06:00:00Z",
		[OddsApiConstants.ApiKeyParameter] = apiKey
	};
	if (toDate is not null)
	{
		var endDateString = toDate.Value.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		parameters["commenceTimeTo"] = $"{endDateString}T05:59:59Z";
	}

	var query = string.Join("&", parameters.Select(parameter =>
		$"{parameter.Key}={Uri.EscapeDataString(parameter.Value)}"));
	using var response = await httpClient.GetAsync($"{OddsApiConstants.Endpoint}?{query}");
	if (!response.IsSuccessStatusCode)
	{
		var responseBody = await response.Content.ReadAsStringAsync();
		throw new InvalidOperationException(
			$"The Odds API returned {(int)response.StatusCode} ({response.StatusCode}): {responseBody}");
	}

	await using var responseStream = await response.Content.ReadAsStreamAsync();
	return await JsonSerializer.DeserializeAsync<List<OddsEvent>>(
		responseStream,
		new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
		?? [];
}

static ImportSummary UpdateDatabase(
	string databasePath,
	IReadOnlyList<OddsEvent> events,
	DateOnly requestedDate)
{
	using var connection = new DuckDBConnection($"DataSource={databasePath}");
	connection.Open();

	var teamIds = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
	var updatedCount = 0;
	var eventsWithoutUsableOdds = 0;

	foreach (var game in events)
	{
		var eventDate = game.CommenceTime is { } commenceTime
			? DateOnly.FromDateTime(commenceTime.UtcDateTime)
			: requestedDate;
		var awayTeamId = FindTeamId(connection, teamIds, game.AwayTeam);
		var homeTeamId = FindTeamId(connection, teamIds, game.HomeTeam);

		var odds = ExtractOdds(game);
		if (odds.IsEmpty)
		{
			eventsWithoutUsableOdds++;
			continue;
		}

		GameSummaryMatch? match;
		if (awayTeamId is not null && homeTeamId is not null)
		{
			match = FindGameSummary(connection, awayTeamId.Value, homeTeamId.Value, eventDate);
		}
		else
		{
			var knownTeamId = awayTeamId ?? homeTeamId;
			if (knownTeamId is null)
			{
				Console.Error.WriteLine(
					$"Skipping odds API game {game.AwayTeam} at {game.HomeTeam}: neither team name resolved uniquely.");
				continue;
			}

			var knownTeamIsHome = homeTeamId is not null;
			match = FindGameSummaryByTeam(
				connection,
				knownTeamId.Value,
				knownTeamIsHome,
				eventDate);
			odds = odds.WithMissingTeamSpread(knownTeamIsHome);
		}

		if (match is null)
		{
			Console.Error.WriteLine(
			$"Skipping odds API game {game.AwayTeam} at {game.HomeTeam}: no unique matching game_summary row within one day of {eventDate:yyyy-MM-dd}.");
			continue;
		}

		if (match.SidesReversed)
		{
			odds = odds with
			{
				AwayPointSpread = odds.HomePointSpread,
				HomePointSpread = odds.AwayPointSpread
			};
		}

		UpdateOdds(connection, match.EventId, odds);
		updatedCount++;
	}

	return new ImportSummary(updatedCount, eventsWithoutUsableOdds);
}

static void ReportImport(
	DateOnly fromDate,
	DateOnly? toDate,
	int eventCount,
	ImportSummary summary)
{
	var dateDescription = toDate is null
		? $"from {fromDate:yyyy-MM-dd} onward"
		: fromDate == toDate.Value
			? fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
			: $"{fromDate:yyyy-MM-dd} through {toDate:yyyy-MM-dd}";
	Console.WriteLine(
		$"{dateDescription}: received {eventCount} event(s); " +
		$"{summary.EventsWithoutUsableOdds} had no complete spreads/totals; " +
		$"updated {summary.UpdatedCount} game row(s).");
}

static long? FindTeamId(
	DuckDBConnection connection,
	IDictionary<string, long?> cache,
	string teamName)
{
	if (cache.TryGetValue(teamName, out var cachedId))
	{
		return cachedId;
	}

	using var command = connection.CreateCommand();
	command.CommandText = "SELECT espnID FROM teams WHERE lower(trim(oddsAPITeamName)) = lower(trim(?))";
	command.Parameters.Add(new DuckDBParameter { Value = teamName });
	using var reader = command.ExecuteReader();

	long? teamId = null;
	if (reader.Read())
	{
		teamId = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
		if (reader.Read())
		{
			teamId = null;
		}
	}

	cache[teamName] = teamId;
	return teamId;
}

static GameSummaryMatch? FindGameSummary(
	DuckDBConnection connection,
	long awayTeamId,
	long homeTeamId,
	DateOnly eventDate)
{
	using var command = connection.CreateCommand();
	command.CommandText = """
				SELECT event_id, event_date, away_team_id, home_team_id
		FROM game_summary
				WHERE ((away_team_id = ? AND home_team_id = ?)
						OR (away_team_id = ? AND home_team_id = ?))
		  AND event_date BETWEEN ? AND ?
		ORDER BY abs(date_diff('day', event_date, ?)), event_date DESC
		""";
	command.Parameters.Add(new DuckDBParameter { Value = awayTeamId });
	command.Parameters.Add(new DuckDBParameter { Value = homeTeamId });
		command.Parameters.Add(new DuckDBParameter { Value = homeTeamId });
		command.Parameters.Add(new DuckDBParameter { Value = awayTeamId });
	command.Parameters.Add(new DuckDBParameter { Value = eventDate.AddDays(-1).ToDateTime(TimeOnly.MinValue) });
	command.Parameters.Add(new DuckDBParameter { Value = eventDate.AddDays(1).ToDateTime(TimeOnly.MinValue) });
	command.Parameters.Add(new DuckDBParameter { Value = eventDate.ToDateTime(TimeOnly.MinValue) });

	using var reader = command.ExecuteReader();
	if (!reader.Read())
	{
		return null;
	}

	var match = new GameSummaryMatch(
		reader.GetInt64(0),
		DateOnly.FromDateTime(reader.GetDateTime(1)),
		reader.GetInt64(2) == homeTeamId && reader.GetInt64(3) == awayTeamId);
	var bestDistance = Math.Abs(match.EventDate.DayNumber - eventDate.DayNumber);
	if (reader.Read())
	{
		var nextDate = DateOnly.FromDateTime(reader.GetDateTime(1));
		var nextDistance = Math.Abs(nextDate.DayNumber - eventDate.DayNumber);
		if (nextDistance == bestDistance)
		{
			return null;
		}
	}

	return match;
}

static GameSummaryMatch? FindGameSummaryByTeam(
	DuckDBConnection connection,
	long teamId,
	bool knownTeamIsHome,
	DateOnly eventDate)
{
	using var command = connection.CreateCommand();
	command.CommandText = """
		SELECT event_id, event_date, away_team_id, home_team_id
		FROM game_summary
		WHERE (away_team_id = ? OR home_team_id = ?)
		  AND event_date BETWEEN ? AND ?
		ORDER BY abs(date_diff('day', event_date, ?)), event_date DESC
		""";
	command.Parameters.Add(new DuckDBParameter { Value = teamId });
	command.Parameters.Add(new DuckDBParameter { Value = teamId });
	command.Parameters.Add(new DuckDBParameter { Value = eventDate.AddDays(-1).ToDateTime(TimeOnly.MinValue) });
	command.Parameters.Add(new DuckDBParameter { Value = eventDate.AddDays(1).ToDateTime(TimeOnly.MinValue) });
	command.Parameters.Add(new DuckDBParameter { Value = eventDate.ToDateTime(TimeOnly.MinValue) });

	using var reader = command.ExecuteReader();
	if (!reader.Read())
	{
		return null;
	}

	var matchDate = DateOnly.FromDateTime(reader.GetDateTime(1));
	var match = new GameSummaryMatch(
		reader.GetInt64(0),
		matchDate,
		SidesReversed: (reader.GetInt64(3) == teamId) != knownTeamIsHome);
	var bestDistance = Math.Abs(matchDate.DayNumber - eventDate.DayNumber);
	if (reader.Read())
	{
		var nextDate = DateOnly.FromDateTime(reader.GetDateTime(1));
		var nextDistance = Math.Abs(nextDate.DayNumber - eventDate.DayNumber);
		if (nextDistance == bestDistance)
		{
			return null;
		}
	}

	return match;
}

static void UpdateOdds(DuckDBConnection connection, long eventId, OddsLines odds)
{
	var assignments = new List<string>();
	using var command = connection.CreateCommand();

	if (odds.AwayPointSpread is not null)
	{
		assignments.Add("away_point_spread = ?");
		command.Parameters.Add(new DuckDBParameter { Value = FormatPoint(odds.AwayPointSpread) });
	}

	if (odds.HomePointSpread is not null)
	{
		assignments.Add("home_point_spread = ?");
		command.Parameters.Add(new DuckDBParameter { Value = FormatPoint(odds.HomePointSpread) });
	}

	if (odds.OverUnder is not null)
	{
		assignments.Add("over_under = ?");
		command.Parameters.Add(new DuckDBParameter { Value = FormatPoint(odds.OverUnder) });
	}

	command.Parameters.Add(new DuckDBParameter { Value = eventId });
	command.CommandText = $"UPDATE game_summary SET {string.Join(", ", assignments)} WHERE event_id = ?";
	command.ExecuteNonQuery();
}

static string? FormatPoint(decimal? point) =>
	point?.ToString(CultureInfo.InvariantCulture);

static OddsLines ExtractOdds(OddsEvent game)
{
	var bookmakers = game.Bookmakers ?? [];
	foreach (var preferredKey in new[] { "fanudel", "fanduel", "draftkings", "betmgm" })
	{
		var preferredBookmaker = bookmakers.FirstOrDefault(bookmaker =>
			string.Equals(bookmaker.Key, preferredKey, StringComparison.OrdinalIgnoreCase)
			&& TryExtractOdds(game, bookmaker, out _));
		if (preferredBookmaker is not null
			&& TryExtractOdds(game, preferredBookmaker, out var preferredOdds))
		{
			return preferredOdds;
		}
	}

	foreach (var bookmaker in bookmakers)
	{
		if (TryExtractOdds(game, bookmaker, out var odds))
		{
			return odds;
		}
	}

	return new OddsLines(null, null, null);
}

static bool TryExtractOdds(OddsEvent game, Bookmaker bookmaker, out OddsLines odds)
{
	var spreads = bookmaker.Markets?.FirstOrDefault(market =>
		string.Equals(market.Key, "spreads", StringComparison.OrdinalIgnoreCase));
	var totals = bookmaker.Markets?.FirstOrDefault(market =>
		string.Equals(market.Key, "totals", StringComparison.OrdinalIgnoreCase));
	var awaySpread = spreads?.Outcomes?.FirstOrDefault(outcome =>
		string.Equals(outcome.Name, game.AwayTeam, StringComparison.OrdinalIgnoreCase))?.Point;
	var homeSpread = spreads?.Outcomes?.FirstOrDefault(outcome =>
		string.Equals(outcome.Name, game.HomeTeam, StringComparison.OrdinalIgnoreCase))?.Point;
	var overUnder = totals?.Outcomes?.FirstOrDefault(outcome =>
		string.Equals(outcome.Name, "Over", StringComparison.OrdinalIgnoreCase))?.Point;

	if (awaySpread is null || homeSpread is null || overUnder is null)
	{
		odds = new OddsLines(null, null, null);
		return false;
	}

	odds = new OddsLines(awaySpread, homeSpread, overUnder);
	return true;
}

sealed class OddsEvent
{
	[JsonPropertyName("commence_time")]
	public DateTimeOffset? CommenceTime { get; set; }

	[JsonPropertyName("away_team")]
	public string AwayTeam { get; set; } = "";

	[JsonPropertyName("home_team")]
	public string HomeTeam { get; set; } = "";

	[JsonPropertyName("bookmakers")]
	public List<Bookmaker>? Bookmakers { get; set; }
}

sealed class Bookmaker
{
	[JsonPropertyName("key")]
	public string Key { get; set; } = "";

	[JsonPropertyName("markets")]
	public List<OddsMarket>? Markets { get; set; }
}

sealed class OddsMarket
{
	[JsonPropertyName("key")]
	public string Key { get; set; } = "";

	[JsonPropertyName("outcomes")]
	public List<OddsOutcome>? Outcomes { get; set; }
}

sealed class OddsOutcome
{
	[JsonPropertyName("name")]
	public string Name { get; set; } = "";

	[JsonPropertyName("point")]
	public decimal? Point { get; set; }
}

sealed record OddsLines(decimal? AwayPointSpread, decimal? HomePointSpread, decimal? OverUnder)
{
	public bool IsEmpty => AwayPointSpread is null && HomePointSpread is null && OverUnder is null;

	public OddsLines WithMissingTeamSpread(bool knownTeamIsHome)
	{
		var knownTeamSpread = knownTeamIsHome ? HomePointSpread : AwayPointSpread;
		knownTeamSpread ??= -(knownTeamIsHome ? AwayPointSpread : HomePointSpread);
		if (knownTeamSpread is null)
		{
			return this;
		}

		return knownTeamIsHome
			? this with { AwayPointSpread = -knownTeamSpread }
			: this with { HomePointSpread = -knownTeamSpread };
	}
}

sealed record GameSummaryMatch(long EventId, DateOnly EventDate, bool SidesReversed);

sealed record ImportSummary(int UpdatedCount, int EventsWithoutUsableOdds);
