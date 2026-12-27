using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;

namespace OsuLocalProfiles.Calc;

/// <summary>
/// The global rank curves of past months, for the rank calculator and for a profile whose rank is set to
/// one (<see cref="Ranks.Month"/>). From osu!track's public updates, by scripts/build-osutrack-rank-tables.mjs, which has
/// the file's shape. Read on first use.
/// </summary>
internal static class RankHistory
{
    private sealed record Packed(Dictionary<string, Dictionary<string, JsonElement>> Months);

    private static readonly Lazy<Dictionary<string, Dictionary<string, JsonElement>>> Months = new(() =>
    {
        using var stream = typeof(RankHistory).Assembly.GetManifestResourceStream("rank-history.json.br")
            ?? throw new InvalidOperationException("rank-history.json.br is not embedded");
        using var json = new BrotliStream(stream, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Packed>(json, JsonText.Options)!.Months;
    });

    /// <summary>The months a mode has a curve for, as <c>2014-05</c>, oldest first.</summary>
    public static List<string> MonthsFor(int mode) =>
        [.. Months.Value.Where(m => m.Value.ContainsKey(Ranks.ModeFiles[mode])).Select(m => m.Key).Order(StringComparer.Ordinal)];

    /// <summary>Whether a month has a curve for a mode.</summary>
    public static bool Has(int mode, string month) => Months.Value.TryGetValue(month, out var modes) && modes.ContainsKey(Ranks.ModeFiles[mode]);

    /// <summary>Whether a month has a curve for any mode.</summary>
    public static bool Has(string month) => Months.Value.ContainsKey(month);

    /// <summary>The curves read so far: a rank graph looks up a rank for every day.</summary>
    private static readonly ConcurrentDictionary<(int Mode, string Month), double[][]> Unpacked = new();

    /// <summary>The rank a pp total had in a month, or null when there is no curve for it.</summary>
    public static long? Estimate(double pp, int mode, string month) =>
        Points(mode, month) is { } points ? Ranks.Interpolate(points, pp) : null;

    /// <summary>The largest observed global rank that month, a lower bound on the ranked population.</summary>
    public static double? Players(int mode, string month) => Points(mode, month)?.Max(p => p[1]);

    internal static double[][]? Points(int mode, string month)
    {
        if (Unpacked.TryGetValue((mode, month), out var known)) return known;
        if (!Months.Value.TryGetValue(month, out var modes) || !modes.TryGetValue(Ranks.ModeFiles[mode], out var curve)) return null;
        double tenths = 0, rank = 0;
        return Unpacked[(mode, month)] = [.. curve[1].EnumerateArray().Zip(curve[2].EnumerateArray(), (pp, down) =>
            new[] { (tenths += pp.GetDouble()) / 10, rank -= down.GetDouble() })];
    }
}
