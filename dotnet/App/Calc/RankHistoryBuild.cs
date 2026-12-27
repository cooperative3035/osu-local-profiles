using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace OsuLocalProfiles.Calc;

/// <summary>Offline builder for the sampled monthly curves embedded with the app.</summary>
internal static class RankHistoryBuild
{
    private const int FirstYear = 2014;
    private const int LastYear = 2025;
    private const int Samples = 400;
    private const string Source = "https://i.ameo.link/osutrack_updates_full.csv.gz";
    private static readonly string[] Modes = ["osu", "taiko", "catch", "mania"];

    public static int Run(string input, string outputDirectory)
    {
        if (!File.Exists(input)) throw new FileNotFoundException("osu!track update export not found", input);
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"osu-local-profiles-ranks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        try
        {
            using var connection = new SqliteConnection($"Data Source={Path.Combine(tempDirectory, "snapshots.sqlite")};Pooling=False");
            connection.Open();
            using (var setup = connection.CreateCommand())
            {
                setup.CommandText = "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; PRAGMA temp_store=MEMORY;" +
                    "CREATE TABLE snapshots (year INTEGER NOT NULL, month INTEGER NOT NULL, mode INTEGER NOT NULL, player TEXT NOT NULL," +
                    " at TEXT NOT NULL, pp REAL NOT NULL, rank REAL NOT NULL, PRIMARY KEY(year, month, mode, player)) WITHOUT ROWID;";
                setup.ExecuteNonQuery();
            }

            long accepted = 0;
            var lastPeriod = $"{FirstYear}-01";
            using (var transaction = connection.BeginTransaction())
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO snapshots(year, month, mode, player, at, pp, rank) VALUES ($year,$month,$mode,$player,$at,$pp,$rank) " +
                    "ON CONFLICT(year,month,mode,player) DO UPDATE SET at=excluded.at, pp=excluded.pp, rank=excluded.rank " +
                    "WHERE excluded.at > snapshots.at;";
                foreach (var name in new[] { "$year", "$month", "$mode", "$player", "$at", "$pp", "$rank" }) insert.Parameters.AddWithValue(name, DBNull.Value);
                insert.Prepare();
                try
                {
                    using var file = File.OpenRead(input);
                    using var gzip = new GZipStream(file, CompressionMode.Decompress);
                    using var reader = new StreamReader(gzip);
                    var header = reader.ReadLine()?.Split(',') ?? throw new InvalidDataException("the export has no CSV header");
                    var columns = header.Select((name, index) => (name, index)).ToDictionary(x => x.name, x => x.index, StringComparer.Ordinal);
                    foreach (var column in new[] { "timestamp", "mode", "user", "pp_raw", "pp_rank" })
                        if (!columns.ContainsKey(column)) throw new InvalidDataException($"the export has no {column} column");

                    while (reader.ReadLine() is { } line)
                    {
                        var fields = line.Split(',');
                        if (fields.Length != header.Length) continue; // Ignore an incomplete final CSV row.
                        var at = fields[columns["timestamp"]];
                        if (at.Length < 7 || !int.TryParse(at.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
                            || year is < FirstYear or > LastYear) continue;
                        if (!int.TryParse(at.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
                            || month is < 1 or > 12) continue;
                        if (!int.TryParse(fields[columns["mode"]], NumberStyles.None, CultureInfo.InvariantCulture, out var mode)
                            || mode is < 0 or >= 4) continue;
                        var user = fields[columns["user"]];
                        if (user.Length == 0
                            || !double.TryParse(fields[columns["pp_raw"]], NumberStyles.Float, CultureInfo.InvariantCulture, out var pp) || !double.IsFinite(pp) || pp <= 0
                            || !double.TryParse(fields[columns["pp_rank"]], NumberStyles.Float, CultureInfo.InvariantCulture, out var rank) || !double.IsFinite(rank) || rank <= 0) continue;

                        insert.Parameters["$year"].Value = year;
                        insert.Parameters["$month"].Value = month;
                        insert.Parameters["$mode"].Value = mode;
                        insert.Parameters["$player"].Value = user;
                        insert.Parameters["$at"].Value = at;
                        insert.Parameters["$pp"].Value = pp;
                        insert.Parameters["$rank"].Value = rank;
                        insert.ExecuteNonQuery();
                        accepted++;
                        var period = $"{year:D4}-{month:D2}";
                        if (string.CompareOrdinal(period, lastPeriod) > 0) lastPeriod = period;
                    }
                }
                catch (InvalidDataException e)
                {
                    // Keep all complete rows before a truncated export tail.
                    Console.Error.WriteLine($"Stopped reading the export after {lastPeriod}: {e.Message}");
                }
                catch (IOException e)
                {
                    // Keep all complete rows before a truncated export tail.
                    Console.Error.WriteLine($"Stopped reading the export after {lastPeriod}: {e.Message}");
                }
                transaction.Commit();
            }

            Directory.CreateDirectory(outputDirectory);
            var generatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            for (var year = FirstYear; year <= LastYear; year++)
            for (var month = 1; month <= 12; month++)
            for (var mode = 0; mode < Modes.Length; mode++)
            {
                using var summary = connection.CreateCommand();
                summary.CommandText = "SELECT COUNT(*), MAX(rank), MIN(rank) FROM snapshots WHERE year=$year AND month=$month AND mode=$mode;";
                summary.Parameters.AddWithValue("$year", year);
                summary.Parameters.AddWithValue("$month", month);
                summary.Parameters.AddWithValue("$mode", mode);
                using var result = summary.ExecuteReader();
                result.Read();
                var count = result.GetInt64(0);
                if (count < 100)
                {
                    Console.Error.WriteLine($"{year:D4}-{month:D2} {Modes[mode]}: only {count} usable players; skipped");
                    continue;
                }
                var worst = result.GetDouble(1);
                var best = result.GetDouble(2);
                result.Close();
                var points = Curve(connection, year, month, mode, worst, best);
                var period = $"{year:D4}-{month:D2}";
                var table = new RankTable(Modes[mode], period, Source, count, generatedAt, points);
                var file = Path.Combine(outputDirectory, $"history-{period}-{Modes[mode]}.json");
                File.WriteAllText(file, JsonText.Stringify(table) + Environment.NewLine);
                Console.WriteLine($"{period} {Modes[mode]}: {count} players, {points.Length} points");
            }
            // Replace the previous annual outputs, if present, after all monthly tables are built.
            foreach (var file in Directory.GetFiles(outputDirectory, "history-20??-*.json"))
            {
                var parts = Path.GetFileNameWithoutExtension(file).Split('-');
                if (parts.Length == 3 && int.TryParse(parts[1], out var oldYear) && oldYear is >= FirstYear and <= LastYear)
                    File.Delete(file);
            }
            Console.WriteLine($"Processed {accepted} snapshots through {lastPeriod}; 2026 uses current ranking data.");
            connection.Close();
            return 0;
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static double[][] Curve(SqliteConnection connection, int year, int month, int mode, double worstRank, double bestRank)
    {
        var low = Math.Log(worstRank);
        var span = Math.Log(bestRank) - low;
        if (span == 0 || double.IsNaN(span)) span = 1;
        var selected = new Dictionary<int, double[]>();
        double bestSeen = double.PositiveInfinity;
        double? groupPp = null;
        var groupRank = double.PositiveInfinity;
        double? previousPp = null;
        double[]? first = null;
        double[]? last = null;

        void Add(double pp, double rank)
        {
            bestSeen = Math.Min(bestSeen, rank);
            var bucket = (int)Math.Round((low - Math.Log(bestSeen)) / span * (Samples - 1), MidpointRounding.AwayFromZero);
            var point = new[] { pp, bestSeen };
            first ??= point;
            last = point;
            selected[bucket] = point;
        }

        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT pp, rank FROM snapshots WHERE year=$year AND month=$month AND mode=$mode ORDER BY pp ASC, rank DESC;";
            query.Parameters.AddWithValue("$year", year);
            query.Parameters.AddWithValue("$month", month);
            query.Parameters.AddWithValue("$mode", mode);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                var pp = reader.GetDouble(0);
                if (previousPp is not null && pp != previousPp.Value)
                {
                    Add(groupPp!.Value, groupRank);
                    groupRank = double.PositiveInfinity;
                }
                groupPp = pp;
                previousPp = pp;
                groupRank = Math.Min(groupRank, reader.GetDouble(1));
            }
        }
        if (groupPp is not null) Add(groupPp.Value, groupRank);
        if (first is not null) selected[-1] = first;
        if (last is not null) selected[Samples] = last;

        var ordered = selected.Values.OrderBy(p => p[0]).ToList();
        var points = new List<double[]>(ordered.Count);
        foreach (var point in ordered)
        {
            if (points.Count > 0 && points[^1][0] == point[0]) points[^1][1] = Math.Min(points[^1][1], point[1]);
            else points.Add(point);
        }
        return [.. points];
    }
}
