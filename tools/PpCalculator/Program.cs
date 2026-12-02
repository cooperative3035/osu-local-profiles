
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.Beatmaps.Legacy;
using osu.Game.IO;
using osu.Game.Online.API;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Catch;
using osu.Game.Rulesets.Mania;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Scoring;
using osu.Game.Rulesets.Taiko;
using osu.Game.Scoring;
using osu.Game.Scoring.Legacy;

namespace OsuLocalProfiles.PpCalculator;

public sealed class Request
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("replayPath")]
    public string ReplayPath { get; set; } = string.Empty;

    [JsonPropertyName("beatmapPath")]
    public string BeatmapPath { get; set; } = string.Empty;

    [JsonPropertyName("stripMods")]
    public string[]? StripMods { get; set; }

    [JsonPropertyName("ruleset")]
    public int Ruleset { get; set; }

    [JsonPropertyName("mods")]
    public ModRequest[]? Mods { get; set; }

    [JsonPropertyName("ignoreLegacyTotalScore")]
    public bool IgnoreLegacyTotalScore { get; set; }

    [JsonPropertyName("legacyMods")]
    public long? LegacyMods { get; set; }
}

/// <summary>One mod as lazer writes it into a replay: an acronym and its changed settings.</summary>
public sealed class ModRequest
{
    [JsonPropertyName("acronym")]
    public string Acronym { get; set; } = string.Empty;

    [JsonPropertyName("settings")]
    public Dictionary<string, JsonElement>? Settings { get; set; }
}

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string OsuVersion =
        typeof(Beatmap).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Beatmap).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    public static string ReadyLine() =>
        JsonSerializer.Serialize(new { ready = true, version = OsuVersion }, JsonOptions);

    /// <summary>
    /// One request line answered with one response line.
    /// The rework callback receives the beatmap path, score fields and complete lazer mods JSON.
    /// </summary>
    public static string Respond(
        string line,
        Func<string, long[], string, double[]>? rework = null)
    {
        try
        {
            var request = JsonSerializer.Deserialize<Request>(line, JsonOptions)
                          ?? throw new InvalidOperationException("empty request");

            object result = request.Type switch
            {
                null => Calculate(request, rework),
                "ranked" => Ranked(request),
                "judgements" => Judgements(request),
                "difficulty" => Difficulty(request, rework),
                _ => throw new ArgumentException($"unknown request type {request.Type}"),
            };

            return JsonSerializer.Serialize(result, JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(
                new { ok = false, error = ex.Message },
                JsonOptions
            );
        }
    }

    public static int Main()
    {
        Console.Out.WriteLine(ReadyLine());
        Console.Out.Flush();

        string? line;

        while ((line = Console.In.ReadLine()) != null)
        {
            if (line.Length == 0)
                continue;

            Console.Out.WriteLine(Respond(line));
            Console.Out.Flush();
        }

        return 0;
    }

    /// <summary>
    /// Converts the mods to the legacy bitmask used by historical rosu-pp reworks.
    /// Modern reworks receive the complete mods separately through ReworkModsJson.
    /// </summary>
    private static long ReworkModBits(Ruleset ruleset, Mod[] mods)
    {
        var bits = ruleset.ConvertToLegacyMods(mods);

        return (long)bits;
    }

    /// <summary>
    /// Serializes osu!'s actual mod objects, including non-default settings,
    /// into the JSON representation expected by rosu-mods.
    ///
    /// Examples:
    /// DT with speed_change = 1.25
    /// DA with custom approach_rate, overall_difficulty, circle_size and drain_rate
    /// </summary>
    private static string ReworkModsJson(IEnumerable<Mod> mods)
    {
        var apiMods = mods
            .Select(mod => new APIMod(mod))
            .ToArray();

        return Newtonsoft.Json.JsonConvert.SerializeObject(apiMods);
    }

    private static object Calculate(
        Request request,
        Func<string, long[], string, double[]>? rework)
    {
        var working = new ProcessorWorkingBeatmap(request.BeatmapPath);

        Score score;

        using (var stream = File.OpenRead(request.ReplayPath))
            score = new HelperScoreDecoder(working).Parse(stream);

        var scoreInfo = score.ScoreInfo;
        var ruleset = RulesetFor(scoreInfo.Ruleset.OnlineID);

        if (request.Mods != null)
        {
            var classic = scoreInfo.Mods.OfType<ModClassic>();

            scoreInfo.Mods = BuildMods(ruleset, request.Mods)
                .Concat(classic)
                .ToArray();
        }

        var stripped = false;

        if (request.StripMods is { Length: > 0 })
        {
            var strip = new HashSet<string>(
                request.StripMods,
                StringComparer.OrdinalIgnoreCase
            );

            var kept = scoreInfo.Mods
                .Where(m => !strip.Contains(m.Acronym))
                .ToArray();

            stripped = kept.Length != scoreInfo.Mods.Length;

            if (stripped)
                scoreInfo.Mods = kept;
        }

        var difficulty = ruleset
            .CreateDifficultyCalculator(working)
            .Calculate(scoreInfo.Mods);

        var legacyTotalScore = scoreInfo.LegacyTotalScore;

        if (request.IgnoreLegacyTotalScore)
            scoreInfo.LegacyTotalScore = null;

        // A rosu-pp rework, for osu!standard alone.
        double[]? reworked = null;

        if (rework is not null && scoreInfo.Ruleset.OnlineID == 0)
        {
            long Hits(HitResult hit) =>
                scoreInfo.Statistics.GetValueOrDefault(hit);

            var modsJson = ReworkModsJson(scoreInfo.Mods);

            reworked = rework(
                request.BeatmapPath,
                [
                    ReworkModBits(ruleset, scoreInfo.Mods),
                    scoreInfo.MaxCombo,
                    Hits(HitResult.Great),
                    Hits(HitResult.Ok),
                    Hits(HitResult.Meh),
                    Hits(HitResult.Miss),
                    scoreInfo.IsLegacyScore ? 0 : 1,
                    Hits(HitResult.SliderTailHit),
                    Hits(HitResult.LargeTickHit),
                    Hits(HitResult.SmallTickHit),
                    scoreInfo.LegacyTotalScore ?? 0,
                    scoreInfo.Mods.Any(m => m is ModClassic) ? 1 : 0,
                ],
                modsJson
            );
        }

        var performance = reworked is null
            ? ruleset.CreatePerformanceCalculator()?.Calculate(scoreInfo, difficulty)
            : null;

        scoreInfo.LegacyTotalScore = legacyTotalScore;

        return new
        {
            ok = true,
            stripped,

            stars = reworked?[1] ?? difficulty.StarRating,

            maxCombo = difficulty.MaxCombo,

            accuracy = scoreInfo.Accuracy,
            combo = scoreInfo.MaxCombo,
            rank = scoreInfo.Rank.ToString(),

            standardisedScore = scoreInfo.GetDisplayScore(ScoringMode.Standardised),
            classicScore = scoreInfo.GetDisplayScore(ScoringMode.Classic),

            legacyTotalScore = scoreInfo.LegacyTotalScore,
            isLegacy = scoreInfo.IsLegacyScore,

            mods = scoreInfo.Mods
                .Select(m => m.Acronym)
                .ToArray(),

            pp = reworked?[0] ?? performance?.Total,

            breakdown = reworked is not null
                ? new[] { "Aim", "Speed", "Accuracy", "Flashlight", "Reading" }
                    .Select((name, i) => new
                    {
                        key = name,
                        name,
                        pp = reworked[i + 2]
                    })
                    .Where(part => part.pp != 0)
                    .ToArray()
                : performance?.GetAttributesForDisplay()
                    .Where(a => a.PropertyName != nameof(performance.Total))
                    .Select(a => new
                    {
                        key = a.PropertyName,
                        name = a.DisplayName,
                        pp = a.Value
                    })
                    .ToArray(),

            rework = reworked is not null,
            version = OsuVersion,
        };
    }

    /// <summary>
    /// Whether osu! ranks a mod combination.
    /// </summary>
    private static object Ranked(Request request)
    {
        var ruleset = RulesetFor(request.Ruleset);

        Mod[] mods = request.LegacyMods is long bits
            ? ruleset.ConvertFromLegacyMods((LegacyMods)bits).ToArray()
            : BuildMods(ruleset, request.Mods ?? Array.Empty<ModRequest>());

        var unranked = mods
            .Where(m => !m.Ranked)
            .Select(m => m.Acronym)
            .ToArray();

        return new
        {
            ok = true,
            ranked = unranked.Length == 0,
            unranked,
            version = OsuVersion,
        };
    }

    /// <summary>
    /// A beatmap as osu!'s song select describes it for a ruleset and mods.
    /// </summary>
    private static object Difficulty(
        Request request,
        Func<string, long[], string, double[]>? rework)
    {
        var ruleset = RulesetFor(request.Ruleset);
        var working = new ProcessorWorkingBeatmap(request.BeatmapPath);

        var mods = BuildMods(
            ruleset,
            request.Mods ?? Array.Empty<ModRequest>()
        );

        var attributes = ruleset
            .CreateDifficultyCalculator(working)
            .Calculate(mods);

        var playable = working.GetPlayableBeatmap(
            ruleset.RulesetInfo,
            mods
        );

        double rate = osu.Game.Utils.ModUtils.CalculateRateWithMods(mods);

        var info = working.BeatmapInfo;
        var source = working.Beatmap;

        info.TotalObjectCount = source.HitObjects.Count;

        info.EndTimeObjectCount = source.HitObjects.Count(
            h => h is osu.Game.Rulesets.Objects.Types.IHasDuration
        );

        var types = source.HitObjects
            .OfType<osu.Game.Rulesets.Objects.Legacy.IHasLegacyHitObjectType>()
            .Select(h => h.LegacyType)
            .ToList();

        // A rework's own star rating, for osu!standard.
        var stars = attributes.StarRating;

        if (rework is not null && request.Ruleset == 0)
        {
            stars = rework(
                request.BeatmapPath,
                [
                    ReworkModBits(ruleset, mods),
                    attributes.MaxCombo,
                    source.HitObjects.Count,
                    0, 0, 0, 1,
                    types.Count(t => t.HasFlag(LegacyHitObjectType.Slider)),
                    0, 0, 0,
                    mods.Any(m => m is ModClassic) ? 1 : 0,
                ],
                ReworkModsJson(mods)
            )[1];
        }

        return new
        {
            ok = true,
            stars,

            maxCombo = attributes.MaxCombo,

            lengthMs = BeatmapExtensions.CalculatePlayableBounds(playable.HitObjects).end / rate,

            bpm = 60000 / playable.GetMostCommonBeatLength() * rate,

            circles = types.Count(
                t => t.HasFlag(LegacyHitObjectType.Circle)
            ),

            sliders = types.Count(
                t => (t & (LegacyHitObjectType.Slider | LegacyHitObjectType.Hold)) != 0
            ),

#if !OSU_SOURCE_LACKS_DISPLAY_ATTRIBUTES
            settings = ruleset.GetBeatmapAttributesForDisplay(info, mods)
                .Select(a => new
                {
                    acronym = a.Acronym,
                    original = a.OriginalValue,
                    adjusted = a.AdjustedValue,
                    max = a.MaxValue
                })
                .ToList(),
#else
            settings = SongSelectSettings(request.Ruleset, ruleset, info, mods, playable, rate),
#endif
            version = OsuVersion,
        };
    }

#if OSU_SOURCE_LACKS_DISPLAY_ATTRIBUTES
    private static List<object> SongSelectSettings(
        int legacyId,
        Ruleset ruleset,
        BeatmapInfo info,
        Mod[] mods,
        IBeatmap playable,
        double rate)
    {
#if !OSU_SOURCE_LACKS_RATE_ADJUSTED_DIFFICULTY
        var original = info.Difficulty;
        var withMods = new BeatmapDifficulty(original);

        foreach (var mod in mods.OfType<IApplicableToDifficulty>())
            mod.ApplyToDifficulty(withMods);

        var shown = ruleset.GetRateAdjustedDisplayDifficulty(
            withMods,
            rate
        );

        object Row(
            string acronym,
            double before,
            double after,
            double max = 10) =>
            new
            {
                acronym,
                original = before,
                adjusted = after,
                max
            };

        var cs = Row("CS", original.CircleSize, shown.CircleSize);
        var ar = Row("AR", original.ApproachRate, shown.ApproachRate);
        var od = Row("OD", original.OverallDifficulty, shown.OverallDifficulty);
        var hp = Row("HP", original.DrainRate, shown.DrainRate);

        switch (legacyId)
        {
            case 1:
                return [od, hp];

            case 2:
                return [cs, ar, hp];

            case 3:
                int keys = ((ILegacyRuleset)ruleset).GetKeyCount(info);

                int columns = playable is osu.Game.Rulesets.Mania.Beatmaps.ManiaBeatmap mania
                    ? mania.TotalColumns
                    : keys;

                return [Row("KC", keys, columns, 18), od, hp];

            default:
                return [cs, ar, od, hp];
        }
#else
        return [];
#endif
    }
#endif

    /// <summary>
    /// The judgements of a perfect play, counted as osu!stable's results screen counts them.
    /// </summary>
    private static object Judgements(Request request)
    {
        var ruleset = RulesetFor(request.Ruleset);
        var working = new ProcessorWorkingBeatmap(request.BeatmapPath);

        var mods = BuildMods(
            ruleset,
            request.Mods ?? Array.Empty<ModRequest>()
        );

        var playable = working.GetPlayableBeatmap(
            ruleset.RulesetInfo,
            mods
        );

        int great = 0;
        int largeTicks = 0;
        int smallTicks = 0;
        int sliderTails = 0;
        int lazerPerfect = 0;

        if (request.Ruleset is 3)
        {
            great = playable.HitObjects.Count;

            lazerPerfect = playable.HitObjects
                .SelectMany(Flatten)
                .Count(h => h.CreateJudgement().MaxResult == HitResult.Perfect);
        }
        else
        {
            foreach (var hitObject in playable.HitObjects.SelectMany(Flatten))
            {
                switch (hitObject.CreateJudgement().MaxResult)
                {
                    case HitResult.Great:
                        great++;
                        break;

                    case HitResult.LargeTickHit:
                        largeTicks++;
                        break;

                    case HitResult.SmallTickHit:
                        smallTicks++;
                        break;

                    case HitResult.SliderTailHit:
                        sliderTails++;
                        break;
                }
            }

            if (request.Ruleset is 0)
                great = playable.HitObjects.Count;
        }

        return new
        {
            ok = true,

            counts = request.Ruleset switch
            {
                2 => new Dictionary<string, int>
                {
                    ["c300"] = great,
                    ["c100"] = largeTicks,
                    ["c50"] = smallTicks
                },

                3 => new Dictionary<string, int>
                {
                    ["geki"] = great
                },

                _ => new Dictionary<string, int>
                {
                    ["c300"] = great
                },
            },

            lazer = request.Ruleset switch
            {
                0 => new Dictionary<string, int>
                {
                    ["slider_tail_hit"] = sliderTails,
                    ["large_tick_hit"] = largeTicks
                },

                3 => new Dictionary<string, int>
                {
                    ["perfect"] = lazerPerfect
                },

                _ => null,
            },

            version = OsuVersion,
        };
    }

    private static IEnumerable<osu.Game.Rulesets.Objects.HitObject> Flatten(
        osu.Game.Rulesets.Objects.HitObject hitObject) =>
        hitObject.NestedHitObjects
            .SelectMany(Flatten)
            .Prepend(hitObject);

    /// <summary>
    /// osu!'s own mod objects, built the way osu! builds them from a lazer replay.
    /// </summary>
    private static Mod[] BuildMods(
        Ruleset ruleset,
        IEnumerable<ModRequest> mods) =>
        mods.Select(m => new APIMod
            {
                Acronym = m.Acronym,
                Settings = SettingValues(m.Settings)
            }
            .ToMod(ruleset))
            .ToArray();

    /// <summary>JSON setting values as the plain values osu!'s bindables parse.</summary>
    private static Dictionary<string, object> SettingValues(
        Dictionary<string, JsonElement>? settings)
    {
        var values = new Dictionary<string, object>();

        if (settings == null)
            return values;

        foreach (var (name, value) in settings)
        {
            values[name] = value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,

                JsonValueKind.Number =>
                    value.TryGetInt64(out long whole)
                        ? whole
                        : value.GetDouble(),

                JsonValueKind.String => value.GetString()!,

                _ => throw new ArgumentException(
                    $"setting {name} has an unsupported value"
                ),
            };
        }

        return values;
    }

    private static Ruleset RulesetFor(int legacyId) => legacyId switch
    {
        0 => new OsuRuleset(),
        1 => new TaikoRuleset(),
        2 => new CatchRuleset(),
        3 => new ManiaRuleset(),
        _ => throw new ArgumentException($"unsupported ruleset id {legacyId}"),
    };
}

/// <summary>
/// A LegacyScoreDecoder pinned to one already-loaded beatmap.
/// </summary>
public sealed class HelperScoreDecoder : LegacyScoreDecoder
{
    private readonly WorkingBeatmap beatmap;

    public HelperScoreDecoder(WorkingBeatmap beatmap)
    {
        this.beatmap = beatmap;
    }

    protected override Ruleset GetRuleset(int rulesetId) => rulesetId switch
    {
        0 => new OsuRuleset(),
        1 => new TaikoRuleset(),
        2 => new CatchRuleset(),
        3 => new ManiaRuleset(),
        _ => throw new ArgumentException($"unsupported ruleset id {rulesetId}"),
    };

    protected override WorkingBeatmap GetBeatmap(string md5Hash) => beatmap;
}

/// <summary>A WorkingBeatmap backed by a .osu file on disk.</summary>
public sealed class ProcessorWorkingBeatmap : WorkingBeatmap
{
    private readonly Beatmap beatmap;

    public ProcessorWorkingBeatmap(string file)
        : this(ReadFromFile(file))
    {
    }

    private ProcessorWorkingBeatmap(Beatmap beatmap)
        : base(beatmap.BeatmapInfo, null)
    {
        this.beatmap = beatmap;
    }

    private static Beatmap ReadFromFile(string filename)
    {
        using var stream = File.OpenRead(filename);
        using var reader = new LineBufferedReader(stream);

        return Decoder.GetDecoder<Beatmap>(reader).Decode(reader);
    }

    protected override osu.Game.Skinning.ISkin GetSkin() => null!;

    public override Stream GetStream(string storagePath) => null!;

    protected override IBeatmap GetBeatmap() => beatmap;

    public override osu.Framework.Graphics.Textures.Texture GetBackground() => null!;

    protected override osu.Framework.Audio.Track.Track GetBeatmapTrack() => null!;
}
