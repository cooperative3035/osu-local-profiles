
use rosu_pp::{Beatmap, model::mode::GameMode};
use rosu_pp::model::mods::rosu_mods::{
    serde::GameModsSeed,
    GameMode as ModsGameMode,
    GameMod,
    GameMods,
};
use serde::de::DeserializeSeed;
use rosu_pp_older::*;
use std::error::Error;
use std::io::{BufRead, Write};

const PROTOCOL: &str = "rosu-reworks-3";

fn request_error(message: impl Into<String>) -> Box<dyn Error> {
    std::io::Error::new(
        std::io::ErrorKind::InvalidData,
        message.into(),
    )
    .into()
}

fn next_field<'a, I>(
    args: &mut I,
    name: &str,
) -> Result<&'a str, Box<dyn Error>>
where
    I: Iterator<Item = &'a str>,
{
    args.next()
        .ok_or_else(|| request_error(format!("missing {name}")))
}

fn next_number<'a, I>(
    args: &mut I,
    name: &str,
) -> Result<u32, Box<dyn Error>>
where
    I: Iterator<Item = &'a str>,
{
    Ok(next_field(args, name)?.trim().parse()?)
}

fn next_flag<'a, I>(
    args: &mut I,
    name: &str,
) -> Result<bool, Box<dyn Error>>
where
    I: Iterator<Item = &'a str>,
{
    match next_number(args, name)? {
        0 => Ok(false),
        1 => Ok(true),
        value => Err(request_error(format!(
            "{name} must be 0 or 1, got {value}"
        ))),
    }
}

fn calculate(request: &str) -> Result<String, Box<dyn Error>> {
    let mut args = request.split('\t');

    let version = next_field(&mut args, "rework")?;
    let map_path = next_field(&mut args, "map path")?;

    // Legacy mod bits. Used only by historical reworks.
    let legacy_mods = next_number(&mut args, "legacy mods")?;

    // Full osu!lazer mod data.
    // Format: [{"acronym":"DT","settings":{"speed_change":1.25}}]
    let mods_json = next_field(&mut args, "lazer mods JSON")?;

    // Only modern reworks consume the full lazer mod representation.
    // Historical reworks intentionally ignore it.
    let modern_mods = if matches!(
    version,
    "2022-09" | "2024-10" | "2025-03" | "2025-11" | "2026-07"
) {
        let mut deserializer =
            serde_json::Deserializer::from_str(mods_json);

        let mods = GameModsSeed::Mode {
            mode: ModsGameMode::Osu,
            deny_unknown_fields: true,
        }
        .deserialize(&mut deserializer)?;

        deserializer.end()?;

        Some(mods)
    } else {
        None
    };

    // Score data.
    let combo = next_number(&mut args, "combo")?;
    let great = next_number(&mut args, "300s")?;
    let ok = next_number(&mut args, "100s")?;
    let meh = next_number(&mut args, "50s")?;
    let miss = next_number(&mut args, "misses")?;

    let lazer = next_flag(&mut args, "lazer")?;

    let tails = next_number(&mut args, "slider ends")?;
    let large = next_number(&mut args, "large ticks")?;
    let small = next_number(&mut args, "small ticks")?;

    let legacy_score =
    next_number(&mut args, "legacy total score")?;

let _classic = next_flag(&mut args, "Classic")?;

if args.next().is_some() {
        return Err(request_error("unexpected trailing request fields"));
    }

    let bytes = std::fs::read(map_path)?;
    let map = Beatmap::from_bytes(&bytes)?;

    map.check_suspicion()?;

    if map.mode != GameMode::Osu {
        return Err(request_error(
            "rosu reworks require an osu!standard map"
        ));
    }

    // Shared score configuration.
    macro_rules! score {
        ($builder:expr) => {
            ($builder)
                .combo(combo)
                .n300(great)
                .n100(ok)
                .n50(meh)
                .misses(miss)
        };
    }

    // Modern calculation.
    //
    // IMPORTANT:
    // Pass the complete GameMods object, not legacy mod bits.
    //
    // This preserves individual settings such as:
    // - DifficultyAdjust: AR, OD, CS, HP
    // - DoubleTime: speed_change
    // - HalfTime: speed_change
    // - Nightcore / Daycore and other supported mods
    macro_rules! modern {
        ($builder:expr) => {
            score!($builder)
                .mods(
                    modern_mods.clone().ok_or(
                        "modern lazer mods were not parsed"
                    )?
                )
                .lazer(lazer)
                .slider_end_hits(tails)
                .large_tick_hits(large)
                .small_tick_hits(small)
        };
    }

    macro_rules! output {
        ($attributes:expr, $reading:expr) => {{
            let a = $attributes;

            format!(
                "{} {} {} {} {} {} {}",
                a.pp,
                a.difficulty.stars,
                a.pp_aim,
                a.pp_speed,
                a.pp_acc,
                a.pp_flashlight,
                $reading
            )
        }};
    }

    // Historical reworks continue using legacy bitflags.
    macro_rules! old {
        ($module:ident) => {
            output!(
                score!($module::OsuPP::new(&map))
                    .mods(legacy_mods)
                    .calculate(),
                0
            )
        };
    }
fn apply_da_value(
    target: &mut f32,
    value: Option<f64>,
    name: &str,
) -> Result<(), Box<dyn Error>> {
    if let Some(value) = value {
        if !value.is_finite() || !(0.0..=10.0).contains(&value) {
            return Err(request_error(format!(
                "September 2022 does not support extended DA values for {name}"
            )));
        }

        *target = value as f32;
    }

    Ok(())
}

fn apply_2022_da(
    map: &mut Beatmap,
    mods: &GameMods,
) -> Result<(), Box<dyn Error>> {
    let da = mods.iter().find_map(|m| match m {
        GameMod::DifficultyAdjustOsu(da) => Some(da),
        _ => None,
    });

    if let Some(da) = da {
        apply_da_value(&mut map.ar, da.approach_rate, "AR")?;
        apply_da_value(&mut map.od, da.overall_difficulty, "OD")?;
        apply_da_value(&mut map.cs, da.circle_size, "CS")?;
        apply_da_value(&mut map.hp, da.drain_rate, "HP")?;
    }

    Ok(())
}
    Ok(match version {
        "2014-05" => old!(osu_2014_may),
        "2014-07" => old!(osu_2014_july),
        "2015-02" => old!(osu_2015_february),
        "2015-04" => old!(osu_2015_april),
        "2018-05" => old!(osu_2018),
        "2019-02" => old!(osu_2019),
        "2021-01" => old!(osu_2021_january),
        "2021-07" => old!(osu_2021_july),
        "2021-11" => old!(osu_2021_november),
       "2022-09" => {
    let mods = modern_mods
        .as_ref()
        .ok_or_else(|| request_error("missing lazer mod data"))?;

    let clock_rate = mods
        .clock_rate()
        .ok_or_else(|| request_error(
            "unsupported variable clock rate"
        ))?;

    let mut adjusted_map = map.clone();

    apply_2022_da(&mut adjusted_map, mods)?;

    let builder = score!(
        osu_2022::OsuPP::new(&adjusted_map)
    )
    .mods(legacy_mods)
    .clock_rate(clock_rate);

    output!(builder.calculate(), 0)
}

        "2024-10" => {
            output!(
                modern!(osu_2024::OsuPP::new(&map))
                    .calculate(),
                0
            )
        }

        "2025-03" => {
            output!(
                modern!(osu_2025::OsuPP::new(&map))
                    .calculate()?,
                0
            )
        }

        "2025-11" => {
            let builder = modern!(
                rosu_pp::osu::OsuPerformance::new(&map)
            );

            let builder = if legacy_score > 0 {
                builder.legacy_total_score(legacy_score)
            } else {
                builder
            };

            output!(builder.calculate()?, 0)
        }

        "2026-07" => {
            let july = july_pp::Beatmap::from_bytes(&bytes)?;

            july.check_suspicion()?;

            let builder = modern!(
                july_pp::osu::OsuPerformance::new(&july)
            );

            let builder = if legacy_score > 0 {
                builder.legacy_total_score(legacy_score)
            } else {
                builder
            };

            let result = builder.calculate()?;
            let reading = result.pp_reading;

            output!(result, reading)
        }

        _ => return Err(request_error("unknown rework")),
    })
}

fn main() {
    if std::env::args().nth(1).as_deref() == Some("--check") {
        println!("{PROTOCOL}");
        return;
    }

    let stdout = std::io::stdout();
    let mut out = stdout.lock();

    let _ = writeln!(out, "ready {PROTOCOL}");
    let _ = out.flush();

    for line in std::io::stdin().lock().lines() {
        let Ok(line) = line else {
            break;
        };

        let answer = match calculate(line.trim_end_matches('\r')) {
            Ok(values) => format!("ok {values}"),
            Err(e) => format!(
                "error {}",
                e.to_string().replace(['\r', '\n'], " ")
            ),
        };

        if writeln!(out, "{answer}")
            .and_then(|_| out.flush())
            .is_err()
        {
            break;
        }
    }
}
