using System.Globalization;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DuckDB.NET.Data;

if (args.Length != 1 || !DateOnly.TryParseExact(
		args[0],
		"yyyy-MM-dd",
		CultureInfo.InvariantCulture,
		DateTimeStyles.None,
		out var requestedDate))
{
	Console.Error.WriteLine("Usage: NcaaOddsImporter <YYYY-MM-DD>");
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
	var events = string.IsNullOrWhiteSpace(responseFile)
		? await FetchOddsAsync(httpClient, apiKey!, requestedDate)
		: await ReadOddsFileAsync(responseFile);
	_ = UpdateDatabase(databasePath, events, requestedDate);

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
	command.Parameters.Add(new DuckDBParameter { Value = "SPORTS_DATA_IO_API_KEY" });
	using var reader = command.ExecuteReader();
	if (!reader.Read() || reader.IsDBNull(0))
	{
		throw new InvalidOperationException(
			"No SPORTS_DATA_IO_API_KEY value was found in the apiKeys table.");
	}

	var apiKey = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture);
	if (string.IsNullOrWhiteSpace(apiKey) || reader.Read())
	{
		throw new InvalidOperationException(
			"SPORTS_DATA_IO_API_KEY must resolve to exactly one non-empty apiKey value.");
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

static async Task<List<OddsEvent>> FetchOddsAsync(HttpClient httpClient, string apiKey, DateOnly date)
{
	var dateString = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
	using var response = await httpClient.GetAsync(
		$"{SportsDataIOConstants.Endpoint}{dateString}?{SportsDataIOConstants.ApiKeyParameter}={Uri.EscapeDataString(apiKey)}");
	if (!response.IsSuccessStatusCode)
	{
		var responseBody = await response.Content.ReadAsStringAsync();
		throw new InvalidOperationException(
			$"SportsDataIO returned {(int)response.StatusCode} ({response.StatusCode}): {responseBody}");
	}

	await using var responseStream = await response.Content.ReadAsStreamAsync();
	return await JsonSerializer.DeserializeAsync<List<OddsEvent>>(
		responseStream,
		new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
		?? [];
}

static int UpdateDatabase(
	string databasePath,
	IReadOnlyList<OddsEvent> events,
	DateOnly requestedDate)
{
	using var connection = new DuckDBConnection($"DataSource={databasePath}");
	connection.Open();

	var teamIds = new Dictionary<long, long?>();
	var updatedCount = 0;

	foreach (var game in events)
	{
		var awayTeamId = FindTeamId(connection, teamIds, game.AwayTeamId);
		var homeTeamId = FindTeamId(connection, teamIds, game.HomeTeamId);
		if (awayTeamId is null || homeTeamId is null)
		{
			Console.Error.WriteLine(
				$"Skipping SportsDataIO game {game.AwayTeamId} at {game.HomeTeamId}: a team ID did not resolve uniquely.");
			continue;
		}

		var odds = ExtractOdds(game);
		if (odds.IsEmpty)
		{
			continue;
		}

		var match = FindGameSummary(connection, awayTeamId.Value, homeTeamId.Value, requestedDate);
		if (match is null)
		{
			Console.Error.WriteLine(
				$"Skipping SportsDataIO game {game.AwayTeamId} at {game.HomeTeamId}: no unique game_summary row within one day of {requestedDate:yyyy-MM-dd}.");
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

	return updatedCount;
}

static long? FindTeamId(
	DuckDBConnection connection,
	IDictionary<long, long?> cache,
	long sportsDataIOId)
{
	if (cache.TryGetValue(sportsDataIOId, out var cachedId))
	{
		return cachedId;
	}

	using var command = connection.CreateCommand();
	command.CommandText = "SELECT espnID FROM teams WHERE sportsDataIOID = ?";
	command.Parameters.Add(new DuckDBParameter { Value = sportsDataIOId });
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

	cache[sportsDataIOId] = teamId;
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

static void UpdateOdds(DuckDBConnection connection, long eventId, OddsLines odds)
{
	var assignments = new List<string>();
	using var command = connection.CreateCommand();

	if (odds.AwayPointSpread is not null)
	{
		assignments.Add("away_point_spread = ?");
		command.Parameters.Add(new DuckDBParameter { Value = odds.AwayPointSpread });
	}

	if (odds.HomePointSpread is not null)
	{
		assignments.Add("home_point_spread = ?");
		command.Parameters.Add(new DuckDBParameter { Value = odds.HomePointSpread });
	}

	if (odds.OverUnder is not null)
	{
		assignments.Add("over_under = ?");
		command.Parameters.Add(new DuckDBParameter { Value = odds.OverUnder });
	}

	command.Parameters.Add(new DuckDBParameter { Value = eventId });
	command.CommandText = $"UPDATE game_summary SET {string.Join(", ", assignments)} WHERE event_id = ?";
	command.ExecuteNonQuery();
}

static string? FormatPoint(decimal? point) =>
	point?.ToString(CultureInfo.InvariantCulture);

static OddsLines ExtractOdds(OddsEvent game)
{
	var odds = game.PregameOdds ?? [];
	var selectedOdds = odds.FirstOrDefault(gameOdd =>
		string.Equals(gameOdd.Sportsbook, "Consensus", StringComparison.OrdinalIgnoreCase)
		&& !gameOdd.IsEmpty)
		?? odds.FirstOrDefault(gameOdd => !gameOdd.IsEmpty);

	return new OddsLines(
		FormatPoint(selectedOdds?.AwayPointSpread),
		FormatPoint(selectedOdds?.HomePointSpread),
		FormatPoint(selectedOdds?.OverUnder));
}

sealed class OddsEvent
{
	[JsonPropertyName("AwayTeamId")]
	public long AwayTeamId { get; set; }

	[JsonPropertyName("HomeTeamId")]
	public long HomeTeamId { get; set; }

	[JsonPropertyName("PregameOdds")]
	public List<GameOdd>? PregameOdds { get; set; }
}

sealed class GameOdd
{
	[JsonPropertyName("Sportsbook")]
	public string Sportsbook { get; set; } = "";

	[JsonPropertyName("AwayPointSpread")]
	public decimal? AwayPointSpread { get; set; }

	[JsonPropertyName("HomePointSpread")]
	public decimal? HomePointSpread { get; set; }

	[JsonPropertyName("OverUnder")]
	public decimal? OverUnder { get; set; }

	public bool IsEmpty => AwayPointSpread is null && HomePointSpread is null && OverUnder is null;
}

sealed record OddsLines(string? AwayPointSpread, string? HomePointSpread, string? OverUnder)
{
	public bool IsEmpty => AwayPointSpread is null && HomePointSpread is null && OverUnder is null;
}

sealed record GameSummaryMatch(long EventId, DateOnly EventDate, bool SidesReversed);
