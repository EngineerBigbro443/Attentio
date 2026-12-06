// Calls the Gemini API to classify the dominant facial expression of every
// face tile in one composite grid image, in a single request. There is no
// official Rust SDK for Gemini, so this talks to the REST API directly
// (generativelanguage.googleapis.com).
//
// Ported from the team's working Python prototype
// (C:\Users\acer\Downloads\Test\app.py): same label taxonomy, same
// retry-with-backoff + fallback-across-models behavior. The one real
// difference is scope - the prototype classified one face per request;
// here we classify every tile in one composite image in a single request,
// since we already know the exact grid geometry we built it with (see
// vision::grid_dims / PipelineResult's grid_cols/grid_rows/tile_w/tile_h)
// and can describe it exactly instead of asking Gemini to guess it.

use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::Path;
use std::time::{Duration, Instant};

const LABELS: [(u32, &str); 7] = [
    (1, "focus"),
    (2, "neutral"),
    (3, "confused"),
    (4, "bored"),
    (5, "sleepy"),
    (6, "yawning"),
    (7, "unclear"),
];

const DEFAULT_MODEL: &str = "gemini-3.5-flash-lite";
const DEFAULT_FALLBACKS: &[&str] = &["gemini-2.0-flash-lite"];
const MAX_RETRIES_PER_MODEL: u32 = 2;
const BASE_DELAY_SECS: u64 = 2;
const REQUEST_TIMEOUT_SECS: u64 = 60;

#[derive(Serialize)]
pub struct TileClassification {
    pub tile_index: usize,
    pub label_id: u32,
    pub label_name: String,
    pub confidence: f32,
}

#[derive(Serialize)]
pub struct GeminiResult {
    pub classifications: Vec<TileClassification>,
    pub class_counts: BTreeMap<String, u32>,
    // Line-by-line activity log (encoding, which model, retries, timing,
    // per-tile results) - the C# side dumps this straight into its
    // terminal-style panel so the teacher/dev can see what happened,
    // mirroring the Python prototype's on-screen log.
    pub log: Vec<String>,
}

#[derive(Deserialize)]
struct RawClassification {
    label_id: u32,
    label_name: String,
    confidence: f32,
}

pub fn classify_composite(
    image_path: &Path,
    num_tiles: usize,
    cols: u32,
    rows: u32,
    tile_w: u32,
    tile_h: u32,
    api_key: &str,
    model_override: Option<&str>,
) -> Result<GeminiResult, String> {
    if num_tiles == 0 {
        return Err("No face tiles to classify.".to_string());
    }
    if api_key.trim().is_empty() {
        return Err("GEMINI_API_KEY is empty.".to_string());
    }

    let image_bytes =
        std::fs::read(image_path).map_err(|e| format!("Couldn't read composite image: {e}"))?;
    let b64 = base64::Engine::encode(&base64::engine::general_purpose::STANDARD, &image_bytes);
    let prompt = build_prompt(num_tiles, cols, rows, tile_w, tile_h);

    let mut models: Vec<String> = vec![model_override.unwrap_or(DEFAULT_MODEL).to_string()];
    models.extend(DEFAULT_FALLBACKS.iter().map(|s| s.to_string()));

    let mut log: Vec<String> = Vec::new();
    log.push(format!(
        "Encoded {} bytes. {} tile(s) in a {}x{} grid ({}x{}px each).",
        image_bytes.len(),
        num_tiles,
        rows,
        cols,
        tile_w,
        tile_h
    ));

    let client = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(REQUEST_TIMEOUT_SECS))
        .build()
        .map_err(|e| format!("Couldn't build HTTP client: {e}"))?;

    let mut last_err: Option<String> = None;

    for model in &models {
        for attempt in 1..=MAX_RETRIES_PER_MODEL {
            log.push(format!(
                "Sending to {model} (attempt {attempt}/{MAX_RETRIES_PER_MODEL})..."
            ));
            let t0 = Instant::now();
            match call_gemini(&client, model, api_key, &b64, &prompt, num_tiles) {
                Ok(raw) => {
                    let elapsed = t0.elapsed().as_secs_f32();
                    log.push(format!("Reply in {elapsed:.2}s from {model}."));
                    if raw.len() != num_tiles {
                        log.push(format!(
                            "WARNING: expected {num_tiles} classification(s), got {}.",
                            raw.len()
                        ));
                    }

                    let mut class_counts: BTreeMap<String, u32> = BTreeMap::new();
                    let classifications: Vec<TileClassification> = raw
                        .into_iter()
                        .enumerate()
                        .map(|(i, r)| {
                            *class_counts.entry(r.label_name.clone()).or_insert(0) += 1;
                            log.push(format!(
                                "  tile {} -> {} (label {}), confidence {:.2}",
                                i + 1,
                                r.label_name,
                                r.label_id,
                                r.confidence
                            ));
                            TileClassification {
                                tile_index: i + 1,
                                label_id: r.label_id,
                                label_name: r.label_name,
                                confidence: r.confidence,
                            }
                        })
                        .collect();

                    return Ok(GeminiResult {
                        classifications,
                        class_counts,
                        log,
                    });
                }
                Err(e) => {
                    let retryable = is_retryable(&e);
                    log.push(format!("{model} failed: {e}"));
                    last_err = Some(e);
                    if retryable && attempt < MAX_RETRIES_PER_MODEL {
                        let delay = BASE_DELAY_SECS * (1u64 << (attempt - 1));
                        log.push(format!("Retrying in {delay}s..."));
                        std::thread::sleep(Duration::from_secs(delay));
                    } else {
                        log.push(format!("Giving up on {model}, trying next model..."));
                        break;
                    }
                }
            }
        }
    }

    log.push("All models failed.".to_string());
    Err(format!(
        "{}\n---log---\n{}",
        last_err.unwrap_or_else(|| "unknown error".to_string()),
        log.join("\n")
    ))
}

fn build_prompt(num_tiles: usize, cols: u32, rows: u32, tile_w: u32, tile_h: u32) -> String {
    let labels_list = LABELS
        .iter()
        .map(|(id, name)| format!("{id}. {name}"))
        .collect::<Vec<_>>()
        .join("\n");

    format!(
        "You are looking at a composite image made of face crops from a classroom \
         webcam, arranged in a strict grid of {rows} row(s) by {cols} column(s), each \
         tile exactly {tile_w}x{tile_h} pixels, filled in row-major order (left to \
         right, then top to bottom). Only the FIRST {num_tiles} tile(s) in that \
         reading order contain a real face - ignore any remaining tiles after that \
         (they are solid dark-gray padding, not faces).\n\n\
         For each of the first {num_tiles} tiles, in order, classify the dominant \
         facial expression into exactly one of these numbered labels:\n{labels_list}\n\n\
         If a tile's face is not clearly visible, use label 7 (unclear). Return a \
         JSON array of exactly {num_tiles} object(s), one per tile, in the same \
         left-to-right/top-to-bottom order as the tiles."
    )
}

fn is_retryable(msg: &str) -> bool {
    ["UNAVAILABLE", "RESOURCE_EXHAUSTED", "503", "429"]
        .iter()
        .any(|tok| msg.contains(tok))
}

fn call_gemini(
    client: &reqwest::blocking::Client,
    model: &str,
    api_key: &str,
    image_b64: &str,
    prompt: &str,
    num_tiles: usize,
) -> Result<Vec<RawClassification>, String> {
    let url = format!(
        "https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={api_key}"
    );

    let body = serde_json::json!({
        "contents": [{
            "parts": [
                { "inline_data": { "mime_type": "image/png", "data": image_b64 } },
                { "text": prompt }
            ]
        }],
        "generationConfig": {
            "responseMimeType": "application/json",
            "responseSchema": {
                "type": "ARRAY",
                "items": {
                    "type": "OBJECT",
                    "properties": {
                        "label_id": { "type": "INTEGER" },
                        "label_name": { "type": "STRING" },
                        "confidence": { "type": "NUMBER" }
                    },
                    "required": ["label_id", "label_name", "confidence"]
                },
                "minItems": num_tiles,
                "maxItems": num_tiles
            }
        }
    });

    let resp = client
        .post(&url)
        .json(&body)
        .send()
        .map_err(|e| format!("request failed: {e}"))?;

    let status = resp.status();
    let text = resp.text().map_err(|e| format!("couldn't read response body: {e}"))?;

    if !status.is_success() {
        return Err(format!("HTTP {status}: {text}"));
    }

    let envelope: serde_json::Value =
        serde_json::from_str(&text).map_err(|e| format!("couldn't parse response JSON: {e} (body: {text})"))?;

    let inner_text = envelope["candidates"][0]["content"]["parts"][0]["text"]
        .as_str()
        .ok_or_else(|| format!("unexpected response shape: {text}"))?;

    serde_json::from_str::<Vec<RawClassification>>(inner_text)
        .map_err(|e| format!("couldn't parse classification JSON: {e} (text: {inner_text})"))
}
