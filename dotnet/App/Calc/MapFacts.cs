using System.Collections.Concurrent;
using System.Globalization;
using OsuLocalProfiles.Clients;

namespace OsuLocalProfiles.Calc;

/// <summary>
/// What the Hush-Hush medals ask of a beatmap that the database doesn't hold, from its .osu file.
/// </summary>
/// <param name="Bpm">The most common one, as osu!'s beatmap page shows.</param>
/// <param name="Length">The drain time in seconds.</param>
internal sealed record MapFacts(double? Cs, double? Ar, double? Od, double? Hp, double? Bpm, double Length, int Circles, int Sliders, int Spinners)
{
    /// <summary>By beatmap MD5, which is the file's own content, so an entry is never out of date.</summary>
    private static readonly ConcurrentDictionary<string, MapFacts> Known = new();

    /// <summary>Null when the file isn't here. That is not remembered, as it may arrive later.</summary>
    public static MapFacts? For(string? md5, string? path)
    {
        if (string.IsNullOrEmpty(md5)) return null;
        if (Known.TryGetValue(md5, out var known)) return known;
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            return Known[md5] = Read(Js.ReadFileUtf8(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static MapFacts Read(string text)
    {
        var difficulty = Lines(text, "[Difficulty]").Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim()).ToDictionary(g => g.Key, g => Number(g.Last()[1]));
        double? Setting(string key) => difficulty.GetValueOrDefault(key);

        int circles = 0, sliders = 0, spinners = 0;
        double last = 0;
        foreach (var line in Lines(text, "[HitObjects]"))
        {
            var parts = line.Split(',');
            if (parts.Length < 4 || !int.TryParse(parts[3], out var type)) continue;
            if ((type & 1) != 0) circles++;
            if ((type & 2) != 0) sliders++;
            if ((type & 8) != 0) spinners++;
            last = Math.Max(last, Number(parts[2]) ?? 0);
        }

        double breaks = 0;
        foreach (var line in Lines(text, "[Events]"))
        {
            var parts = line.Split(',');
            if (parts.Length >= 3 && parts[0] is "2" or "Break" && Number(parts[1]) is { } start && Number(parts[2]) is { } end && end > start)
                breaks += end - start;
        }

        // A file older than the ApproachRate line plays at its OverallDifficulty.
        var od = Setting("OverallDifficulty");
        return new(Setting("CircleSize"), Setting("ApproachRate") ?? od, od, Setting("HPDrainRate"),
            CommonBpm(text, last), (PlayTime.BeatmapLengthMs(text) - breaks) / 1000.0, circles, sliders, spinners);
    }

    /// <summary>The tempo in force for most of the map: osu!'s <c>GetMostCommonBeatLength</c>.</summary>
    private static double? CommonBpm(string text, double lastObject)
    {
        var beats = Lines(text, "[TimingPoints]").Select(l => l.Split(',')).Where(p => p.Length > 1)
            .Select(p => (At: Number(p[0]), Length: Number(p[1]))).Where(p => p is { At: not null, Length: > 0 })
            .Select(p => (At: p.At!.Value, Length: p.Length!.Value)).OrderBy(p => p.At).ToList();
        if (beats.Count == 0) return null;
        var lasted = new Dictionary<double, double>();
        for (var i = 0; i < beats.Count; i++)
        {
            var from = i == 0 ? 0 : beats[i].At;
            var to = i == beats.Count - 1 ? lastObject : beats[i + 1].At;
            var length = Math.Round(beats[i].Length * 1000) / 1000;
            lasted[length] = lasted.GetValueOrDefault(length) + (beats[i].At > lastObject ? 0 : to - from);
        }
        return 60000 / lasted.MaxBy(p => p.Value).Key;
    }

    private static IEnumerable<string> Lines(string text, string section) =>
        (Beatmaps.OsuSection(text, section) ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    private static double? Number(string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
}
