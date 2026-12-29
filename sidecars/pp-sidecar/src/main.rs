//! TomYum reference pp sidecar.
//!
//! Implements the TomYum `HttpPerformanceCalculator` contract (see ADR-0010): `POST /pp` with a
//! score, returns `{ "pp": <f64>, "starRating": <f64> }`. pp is computed with **akatsuki-pp-rs**,
//! a fork of rosu-pp with relax/autopilot-tuned algorithms, so relax/autopilot scores get proper
//! pp instead of the vanilla formula.
//!
//! The `mode` field is the vanilla ruleset (0=osu,1=taiko,2=catch,3=mania); Relax/Autopilot are
//! read from the `mods` legacy bitmask. As akatsuki-pp-py (what Akatsuki itself runs) does it, osu!
//! Relax goes to Akatsuki's own relax algorithm (`osu_2019`), and everything else (Autopilot
//! included) to the main calculator. `lazer` says whether the play was made on lazer (stable when
//! missing). `clockRate` is a lazer rate mod's own speed (DT at 1.2x, HT at 0.6x); without it a rate
//! mod runs at its usual speed. `GET /version` names the akatsuki-pp-rs build, for the admin panel.

use std::collections::HashMap;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;

use akatsuki_pp::osu_2019::OsuPP;
use akatsuki_pp::{Beatmap, Difficulty, GameMods, Performance};
use akatsuki_pp::model::mode::GameMode;
use axum::http::StatusCode;
use axum::{extract::State, routing::post, Json, Router};
use rosu_mods::{
    generated_mods::{
        DifficultyAdjustCatch, DifficultyAdjustMania, DifficultyAdjustOsu, DifficultyAdjustTaiko,
    },
    GameMod, GameMode as ModsMode, GameModsIntermode,
};
use serde::{Deserialize, Serialize};
use tokio::sync::Mutex;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PpRequest {
    beatmap_id: i32,
    mode: u8, // vanilla ruleset 0-3
    mods: u32,
    n300: u32,
    n100: u32,
    n50: u32,
    #[serde(rename = "nGeki")]
    n_geki: u32,
    #[serde(rename = "nKatu")]
    n_katu: u32,
    #[serde(rename = "nMiss")]
    n_miss: u32,
    max_combo: u32,
    #[allow(dead_code)]
    passed: bool,
    #[serde(default)]
    lazer: bool,
    // A lazer play without Classic: slider ticks/repeats hit and slider ends hit (none: all of them).
    #[serde(default)]
    large_tick_hits: Option<u32>,
    #[serde(default)]
    slider_end_hits: Option<u32>,
    // A lazer rate mod's own speed (DT/NC at 1.01x-2x, HT/DC at 0.5x-0.99x); none: the mod's usual.
    #[serde(default)]
    clock_rate: Option<f64>,
    // Lazer Difficulty Adjust (DA) overrides; none: map's own stats (with HR/EZ if set).
    #[serde(default)]
    cs: Option<f32>,
    #[serde(default)]
    ar: Option<f32>,
    #[serde(default)]
    od: Option<f32>,
    #[serde(default)]
    hp: Option<f32>,
}

fn is_false(v: &bool) -> bool {
    !*v
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct PpResponse {
    pp: f64,
    star_rating: f64,
    // The speed a rate mod was paid at, when the request's clockRate was applied (so TomYum can tell this
    // sidecar takes clockRate apart from an older one that ignores it).
    #[serde(skip_serializing_if = "Option::is_none")]
    clock_rate: Option<f64>,
    // True when any DA (cs/ar/od/hp) override from the request was applied (so TomYum can reject an older
    // sidecar that would otherwise ignore DA and pay full unadjusted pp).
    #[serde(skip_serializing_if = "is_false")]
    difficulty_adjusted: bool,
}

#[derive(Clone)]
struct AppState {
    http: reqwest::Client,
    // L1: raw .osu bytes by beatmap id, in-memory (process lifetime).
    cache: Arc<Mutex<HashMap<i32, Arc<Vec<u8>>>>>,
    // L2: on-disk cache dir (survives restarts; shareable with the C# official backend).
    cache_dir: PathBuf,
}

// Unique suffix for temp files so concurrent writers of the same id can't corrupt each other.
static TMP_SEQ: AtomicU64 = AtomicU64::new(0);

fn game_mode(vanilla: u8) -> GameMode {
    match vanilla {
        1 => GameMode::Taiko,
        2 => GameMode::Catch,
        3 => GameMode::Mania,
        _ => GameMode::Osu,
    }
}

async fn fetch_osu(state: &AppState, beatmap_id: i32) -> Result<Arc<Vec<u8>>, String> {
    // L1: in-memory.
    if let Some(bytes) = state.cache.lock().await.get(&beatmap_id).cloned() {
        return Ok(bytes);
    }
    // L2: on-disk. A locally-dropped custom map's .osu is served here without hitting osu.ppy.sh.
    let path = state.cache_dir.join(format!("{beatmap_id}.osu"));
    if let Ok(disk) = tokio::fs::read(&path).await {
        if !disk.is_empty() {
            let bytes = Arc::new(disk);
            state.cache.lock().await.insert(beatmap_id, bytes.clone());
            return Ok(bytes);
        }
    }
    // Miss: download, then populate L2 (best-effort) and L1.
    let url = format!("https://osu.ppy.sh/osu/{beatmap_id}");
    let resp = state.http.get(&url).send().await.map_err(|e| e.to_string())?;
    if !resp.status().is_success() {
        return Err(format!("osu download {} returned {}", beatmap_id, resp.status()));
    }
    let bytes = Arc::new(resp.bytes().await.map_err(|e| e.to_string())?.to_vec());
    write_cache_file(&state.cache_dir, beatmap_id, &bytes).await;
    state.cache.lock().await.insert(beatmap_id, bytes.clone());
    Ok(bytes)
}

/// Persist a downloaded .osu to the L2 cache. Best-effort: a cache-write failure must never fail a
/// pp calc. Writes to a unique temp file then atomically renames, so a reader never sees a partial.
async fn write_cache_file(dir: &Path, beatmap_id: i32, bytes: &[u8]) {
    let seq = TMP_SEQ.fetch_add(1, Ordering::Relaxed);
    let tmp = dir.join(format!("{beatmap_id}.{seq}.tmp"));
    let final_path = dir.join(format!("{beatmap_id}.osu"));
    if tokio::fs::write(&tmp, bytes).await.is_ok() {
        if tokio::fs::rename(&tmp, &final_path).await.is_err() {
            let _ = tokio::fs::remove_file(&tmp).await;
        }
    }
}

async fn calc(
    State(state): State<AppState>,
    Json(req): Json<PpRequest>,
) -> Result<Json<PpResponse>, (StatusCode, String)> {
    match compute(&state, &req).await.and_then(finite) {
        Ok(resp) => Ok(Json(resp)),
        // Return 5xx (not 200 + pp:0) so the TomYum client can fall back to another backend
        // instead of silently recording 0 pp for a transient sidecar-side failure.
        Err(e) => {
            tracing::warn!("pp calc failed for beatmap {}: {}", req.beatmap_id, e);
            Err((StatusCode::INTERNAL_SERVER_ERROR, e))
        }
    }
}

/// A NaN/infinite pp or star rating is a failed calc: serde_json would write it as `null`, which the TomYum client
/// can't read. Failing it (5xx) sends the client to its fallback backend and logs the beatmap here.
fn finite(resp: PpResponse) -> Result<PpResponse, String> {
    if resp.pp.is_finite() && resp.star_rating.is_finite() {
        Ok(resp)
    } else {
        Err(format!("not a finite result (pp {}, stars {})", resp.pp, resp.star_rating))
    }
}

const DOUBLE_TIME: u32 = 1 << 6;
const HALF_TIME: u32 = 1 << 8;
const NIGHTCORE: u32 = 1 << 9;

/// The speed a play's rate mod ran at, when it isn't the mod's usual one (DT/NC 1.5x, HT/DC 0.75x).
/// Kept within the range lazer lets a player set, so a made-up speed can't pay more than lazer allows.
fn custom_rate(mods: u32, clock_rate: Option<f64>) -> Option<f64> {
    let rate = clock_rate.filter(|r| r.is_finite())?;
    let (rate, usual) = if mods & (DOUBLE_TIME | NIGHTCORE) != 0 {
        (rate.clamp(1.01, 2.0), 1.5)
    } else if mods & HALF_TIME != 0 {
        (rate.clamp(0.5, 0.99), 0.75)
    } else {
        return None; // no rate mod: nothing to apply a speed to
    };
    ((rate - usual).abs() > 1e-9).then_some(rate)
}

#[derive(Debug, Clone, Copy, Default, PartialEq)]
struct DaSettings {
    cs: Option<f32>,
    ar: Option<f32>,
    od: Option<f32>,
    hp: Option<f32>,
}

impl DaSettings {
    fn from_req(req: &PpRequest) -> Self {
        let clamp = |v: Option<f32>| v.filter(|x| x.is_finite()).map(|x| x.clamp(0.0, 11.0));
        Self {
            cs: clamp(req.cs),
            ar: clamp(req.ar),
            od: clamp(req.od),
            hp: clamp(req.hp),
        }
    }

    fn any(self) -> bool {
        self.cs.is_some() || self.ar.is_some() || self.od.is_some() || self.hp.is_some()
    }
}

fn mods_mode(target: GameMode) -> ModsMode {
    match target {
        GameMode::Osu => ModsMode::Osu,
        GameMode::Taiko => ModsMode::Taiko,
        GameMode::Catch => ModsMode::Catch,
        GameMode::Mania => ModsMode::Mania,
    }
}

/// The legacy mods as lazer mods with optional custom rate and Difficulty Adjust overrides.
fn build_mods(target: GameMode, mods: u32, rate: Option<f64>, da: DaSettings) -> GameMods {
    let mut lazer = GameModsIntermode::from_bits(mods).with_mode(mods_mode(target));
    if let Some(rate) = rate {
        for m in lazer.iter_mut() {
            match m {
                GameMod::DoubleTimeOsu(m) => m.speed_change = Some(rate),
                GameMod::NightcoreOsu(m) => m.speed_change = Some(rate),
                GameMod::HalfTimeOsu(m) => m.speed_change = Some(rate),
                GameMod::DaycoreOsu(m) => m.speed_change = Some(rate),
                GameMod::DoubleTimeTaiko(m) => m.speed_change = Some(rate),
                GameMod::NightcoreTaiko(m) => m.speed_change = Some(rate),
                GameMod::HalfTimeTaiko(m) => m.speed_change = Some(rate),
                GameMod::DaycoreTaiko(m) => m.speed_change = Some(rate),
                GameMod::DoubleTimeCatch(m) => m.speed_change = Some(rate),
                GameMod::NightcoreCatch(m) => m.speed_change = Some(rate),
                GameMod::HalfTimeCatch(m) => m.speed_change = Some(rate),
                GameMod::DaycoreCatch(m) => m.speed_change = Some(rate),
                GameMod::DoubleTimeMania(m) => m.speed_change = Some(rate),
                GameMod::NightcoreMania(m) => m.speed_change = Some(rate),
                GameMod::HalfTimeMania(m) => m.speed_change = Some(rate),
                GameMod::DaycoreMania(m) => m.speed_change = Some(rate),
                _ => {}
            }
        }
    }
    if da.any() {
        let da_mod = match target {
            GameMode::Osu => GameMod::DifficultyAdjustOsu(DifficultyAdjustOsu {
                circle_size: da.cs.map(f64::from),
                approach_rate: da.ar.map(f64::from),
                overall_difficulty: da.od.map(f64::from),
                drain_rate: da.hp.map(f64::from),
                ..DifficultyAdjustOsu::default()
            }),
            GameMode::Taiko => GameMod::DifficultyAdjustTaiko(DifficultyAdjustTaiko {
                overall_difficulty: da.od.map(f64::from),
                drain_rate: da.hp.map(f64::from),
                ..DifficultyAdjustTaiko::default()
            }),
            GameMode::Catch => GameMod::DifficultyAdjustCatch(DifficultyAdjustCatch {
                circle_size: da.cs.map(f64::from),
                approach_rate: da.ar.map(f64::from),
                overall_difficulty: da.od.map(f64::from),
                drain_rate: da.hp.map(f64::from),
                ..DifficultyAdjustCatch::default()
            }),
            GameMode::Mania => GameMod::DifficultyAdjustMania(DifficultyAdjustMania {
                overall_difficulty: da.od.map(f64::from),
                drain_rate: da.hp.map(f64::from),
                ..DifficultyAdjustMania::default()
            }),
        };
        lazer.insert(da_mod);
    }
    lazer.into()
}

async fn compute(state: &AppState, req: &PpRequest) -> Result<PpResponse, String> {
    let bytes = fetch_osu(state, req.beatmap_id).await?;
    let rate = custom_rate(req.mods, req.clock_rate);
    let da = DaSettings::from_req(req);
    let difficulty_adjusted = da.any();

    let mut map = Beatmap::from_bytes(&bytes).map_err(|e| e.to_string())?;
    let target = game_mode(req.mode);
    // Convert the beatmap to the requested ruleset if it differs (e.g. an osu! map played as catch).
    if map.mode != target {
        map.convert_mut(target, &req.mods.into())
            .map_err(|e| format!("convert to {:?} failed: {e:?}", target))?;
    }

    let mods = if rate.is_some() || difficulty_adjusted {
        build_mods(target, req.mods, rate, da)
    } else {
        req.mods.into()
    };

    // osu! Relax: Akatsuki's relax algorithm, with its own star rating.
    const RELAX: u32 = 1 << 7;
    if target == GameMode::Osu && req.mods & RELAX != 0 {
        // Unlike the main calculator, osu_2019 takes the hit counts as given: keep them within the
        // map's objects (taking from the 300s first), and a failed play counts only what it reached.
        let objects = map.hit_objects.len() as u32;
        let (n100, n50) = (req.n100.min(objects), req.n50.min(objects));
        // osu_2019 returns empty difficulty attributes below two objects.
        // Its pp calculation then divides by zero. Keep empty files invalid.
        if objects == 1 {
            return Ok(PpResponse {
                pp: 0.0,
                star_rating: 0.0,
                clock_rate: rate,
                difficulty_adjusted,
            });
        }
        let n_miss = req.n_miss.min(objects);
        let n300 = req.n300.min(objects.saturating_sub(n100 + n50 + n_miss));
        let mut calc = OsuPP::from_map(&map)
            .mods(mods)
            .combo(req.max_combo)
            .n300(n300)
            .n100(n100)
            .n50(n50)
            .misses(n_miss);
        if !req.passed {
            calc = calc.passed_objects((n300 + n100 + n50 + n_miss).min(objects));
        }
        let perf = calc.calculate();
        return Ok(PpResponse {
            pp: perf.pp,
            star_rating: perf.difficulty.stars,
            clock_rate: rate,
            difficulty_adjusted,
        });
    }

    let mut diff = Difficulty::new().mods(mods.clone()).lazer(req.lazer);
    if let Some(rate) = rate {
        diff = diff.clock_rate(rate);
    }
    let diff = diff.calculate(&map);
    let stars = diff.stars();

    let mut perf = Performance::new(diff).lazer(req.lazer);
    if req.lazer {
        if let Performance::Osu(mut osu) = perf {
            if let Some(n) = req.large_tick_hits {
                osu = osu.n_large_ticks(n);
            }
            if let Some(n) = req.slider_end_hits {
                osu = osu.n_slider_ends(n);
            }
            perf = Performance::Osu(osu);
        }
    }
    let perf = perf
        .mods(mods)
        .combo(req.max_combo)
        .n300(req.n300)
        .n100(req.n100)
        .n50(req.n50)
        .n_geki(req.n_geki)
        .n_katu(req.n_katu)
        .misses(req.n_miss)
        .calculate();

    Ok(PpResponse {
        pp: perf.pp(),
        star_rating: stars,
        clock_rate: rate,
        difficulty_adjusted,
    })
}

async fn health() -> &'static str {
    "ok"
}

/// The akatsuki-pp-rs build: its crate version and git commit (set at build time from Cargo.lock).
async fn version() -> Json<serde_json::Value> {
    Json(serde_json::json!({
        "library": "akatsuki-pp-rs",
        "version": option_env!("AKATSUKI_PP_VERSION").unwrap_or("unknown"),
        "commit": option_env!("AKATSUKI_PP_COMMIT").unwrap_or("unknown"),
    }))
}

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt::init();

    let cache_dir: PathBuf = std::env::var("OSU_CACHE_DIR")
        .unwrap_or_else(|_| "data/osu-cache".to_string())
        .into();
    if let Err(e) = std::fs::create_dir_all(&cache_dir) {
        tracing::warn!("could not create osu cache dir {}: {}", cache_dir.display(), e);
    }
    tracing::info!(".osu disk cache at {}", cache_dir.display());

    let state = AppState {
        http: reqwest::Client::builder()
            .user_agent("tomyum-pp-sidecar/0.1")
            .build()
            .expect("http client"),
        cache: Arc::new(Mutex::new(HashMap::new())),
        cache_dir,
    };

    let app = Router::new()
        .route("/pp", post(calc))
        .route("/health", axum::routing::get(health))
        .route("/version", axum::routing::get(version))
        .with_state(state);

    let port: u16 = std::env::var("PORT").ok().and_then(|p| p.parse().ok()).unwrap_or(9000);
    let addr = SocketAddr::from(([0, 0, 0, 0], port));
    tracing::info!("tomyum-pp-sidecar listening on {addr}");

    let listener = tokio::net::TcpListener::bind(addr).await.expect("bind");
    axum::serve(listener, app).await.expect("serve");
}

#[cfg(test)]
mod tests {
    use super::*;

    const RX: u32 = 1 << 7;
    const HR: u32 = 1 << 4;

    #[tokio::test]
    async fn single_circle_relax_is_zero_and_normal_maps_still_calculate() {
        let req = |id| serde_json::from_value::<PpRequest>(serde_json::json!({
            "beatmapId":id,"mode":0,"mods":RX | DOUBLE_TIME,"n300":1,
            "n100":0,"n50":0,"nGeki":0,"nKatu":0,"nMiss":0,"maxCombo":1,
            "passed":true,"clockRate":1.29,"ar":9
        })).unwrap();
        let circle = b"osu file format v14
[HitObjects]
256,192,899724,5,0,0:0:0:0:
";
        let normal = [circle.as_slice(), b"64,32,900000,1,0
420,360,900300,1,0
"].concat();
        let state = AppState {
            http: reqwest::Client::new(),
            cache_dir: PathBuf::new(),
            cache: Arc::new(Mutex::new(HashMap::from([
                (1, Arc::new(circle.to_vec())), (2, Arc::new(normal)),
            ]))),
        };
        let r = finite(compute(&state, &req(1)).await.unwrap()).unwrap();
        assert_eq!((r.pp, r.star_rating), (0.0, 0.0));
        assert_eq!(r.clock_rate, Some(1.29));
        assert!(r.difficulty_adjusted);
        let mut full = req(2);
        full.n300 = 3;
        full.max_combo = 3;
        let r = finite(compute(&state, &full).await.unwrap()).unwrap();
        assert!(r.star_rating > 0.0 && r.pp > 0.0);
    }

    #[test]
    fn custom_rate_only_for_a_rate_mod_off_its_usual_speed() {
        assert_eq!(custom_rate(RX | HR | DOUBLE_TIME, Some(1.01)), Some(1.01));
        assert_eq!(custom_rate(RX | DOUBLE_TIME | NIGHTCORE, Some(1.2)), Some(1.2));
        assert_eq!(custom_rate(RX | DOUBLE_TIME, Some(1.5)), None); // usual DT
        assert_eq!(custom_rate(RX | DOUBLE_TIME, None), None);
        assert_eq!(custom_rate(RX | HALF_TIME, Some(0.6)), Some(0.6));
        assert_eq!(custom_rate(RX | HALF_TIME, Some(0.75)), None); // usual HT
        assert_eq!(custom_rate(RX | HR, Some(1.2)), None); // no rate mod
        assert_eq!(custom_rate(RX | DOUBLE_TIME, Some(f64::NAN)), None);
    }

    #[test]
    fn a_nan_or_infinite_result_is_a_failure_not_null() {
        let resp = |pp: f64, star_rating: f64| PpResponse { pp, star_rating, clock_rate: None, difficulty_adjusted: false };
        assert!(finite(resp(123.4, 5.6)).is_ok());
        assert!(finite(resp(0.0, 0.0)).is_ok());
        assert!(finite(resp(f64::NAN, 5.6)).is_err());
        assert!(finite(resp(f64::INFINITY, 5.6)).is_err());
        assert!(finite(resp(123.4, f64::NAN)).is_err());
    }

    #[test]
    fn difficulty_adjust_lowers_osu_relax_stars_for_giant_circles() {
        let osu_file = b"osu file format v14\n\n[Metadata]\nTitle:Test\nArtist:Test\nCreator:Test\nVersion:Test\n\n[Difficulty]\nHPDrainRate:5\nCircleSize:5\nOverallDifficulty:8\nApproachRate:9\nSliderMultiplier:1.4\nSliderTickRate:1\n\n[TimingPoints]\n0,300,4,1,0,100,1,0\n\n[HitObjects]\n64,64,0,1,0,0:0:0:0:\n448,320,150,1,0,0:0:0:0:\n64,320,300,1,0,0:0:0:0:\n448,64,450,1,0,0:0:0:0:\n64,64,600,1,0,0:0:0:0:\n448,320,750,1,0,0:0:0:0:\n";
        let map = Beatmap::from_bytes(osu_file).expect("valid osu");
        let base_mods = build_mods(GameMode::Osu, RX | DOUBLE_TIME, None, DaSettings::default());
        let da_mods = build_mods(GameMode::Osu, RX | DOUBLE_TIME, None, DaSettings { cs: Some(1.8), ar: Some(9.1), od: None, hp: None });
        let base = OsuPP::from_map(&map).mods(base_mods).combo(6).n300(6).calculate();
        let da = OsuPP::from_map(&map).mods(da_mods).combo(6).n300(6).calculate();
        assert!(da.difficulty.stars < base.difficulty.stars, "expected DA CS 1.8 stars ({}) < CS 5 stars ({})", da.difficulty.stars, base.difficulty.stars);
        assert!(da.pp < base.pp, "expected DA CS 1.8 pp ({}) < CS 5 pp ({})", da.pp, base.pp);
    }

    #[test]
    fn custom_rate_stays_within_what_lazer_allows() {
        assert_eq!(custom_rate(DOUBLE_TIME, Some(10.0)), Some(2.0));
        assert_eq!(custom_rate(DOUBLE_TIME, Some(0.5)), Some(1.01));
        assert_eq!(custom_rate(HALF_TIME, Some(0.1)), Some(0.5));
        assert_eq!(custom_rate(HALF_TIME, Some(1.4)), Some(0.99));
    }
}
