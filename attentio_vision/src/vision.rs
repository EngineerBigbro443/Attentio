// The actual vision pipeline: load each captured gallery-page screenshot,
// run the YOLO face/expression model on it, crop out each detected face
// (with margin, so the Zoom on-screen name label stays in the crop),
// exclude the model's own "fake face" class, and composite every accepted
// crop into one grid image for Gemini to classify later.
//
// Model classes (confirmed from the .pt file's own names dict):
//   0 Boredom  1 Confusion  2 Engaged  3 Frustration  4 Sleepy  5 Yawning
//   6 face     7 fake face
// We treat any class except "fake face" as "a real face was detected here" -
// the model sometimes labels a box directly with an expression instead of
// the generic "face" tag, and we don't want to throw those away. The actual
// expression classification used in the final report comes from Gemini
// (see gemini.rs), not from these YOLO class labels - YOLO here is only
// detect + crop + exclude.

use image::{DynamicImage, GenericImageView, ImageBuffer, Rgba, RgbaImage};
use serde::Serialize;
use std::path::{Path, PathBuf};
use tract_onnx::prelude::*;

const MODEL_INPUT_SIZE: u32 = 640;
const NUM_CLASSES: usize = 8;
const FAKE_FACE_CLASS: usize = 7;
const CONF_THRESHOLD: f32 = 0.35;
const IOU_THRESHOLD: f32 = 0.45;
const CROP_MARGIN_FRACTION: f32 = 0.20; // expand each side by 20% to keep the name label
pub const TILE_W: u32 = 280;
pub const TILE_H: u32 = 210;

const CLASS_NAMES: [&str; NUM_CLASSES] = [
    "Boredom", "Confusion", "Engaged", "Frustration", "Sleepy", "Yawning", "face", "fake face",
];

#[derive(Serialize)]
pub struct PipelineResult {
    pub images_processed: usize,
    pub faces_accepted: usize,
    pub faces_excluded_fake: usize,
    pub crop_paths: Vec<String>,
    pub composite_path: Option<String>,
    pub class_counts: std::collections::BTreeMap<String, u32>,
    // Grid geometry of composite_path, so a later Gemini call can describe
    // the exact layout in its prompt without having to recompute or guess
    // it from the image itself. None when composite_path is None.
    pub grid_cols: Option<u32>,
    pub grid_rows: Option<u32>,
    pub tile_w: Option<u32>,
    pub tile_h: Option<u32>,
}

#[derive(Clone, Copy, Debug)]
struct Detection {
    x1: f32,
    y1: f32,
    x2: f32,
    y2: f32,
    score: f32,
    class: usize,
}

pub fn run_pipeline(
    captures_dir: &Path,
    model_path: &Path,
    output_dir: &Path,
) -> Result<PipelineResult, String> {
    if !model_path.exists() {
        return Err(format!("Model file not found: {}", model_path.display()));
    }
    if !captures_dir.exists() {
        return Err(format!(
            "Captures directory not found: {}",
            captures_dir.display()
        ));
    }

    let crops_dir = output_dir.join("crops");
    std::fs::create_dir_all(&crops_dir)
        .map_err(|e| format!("Couldn't create crops dir: {e}"))?;

    let model = load_model(model_path)?;

    // Each file is one pinned-and-screenshotted student, named
    // student_{userid}_{name}.png by MainForm.cs's CapturePerStudent().
    // Order doesn't carry meaning here (unlike the old gallery-page
    // approach) since each image is an independent capture.
    let mut student_files: Vec<PathBuf> = std::fs::read_dir(captures_dir)
        .map_err(|e| format!("Couldn't read captures dir: {e}"))?
        .filter_map(|e| e.ok())
        .map(|e| e.path())
        .filter(|p| {
            p.extension().and_then(|s| s.to_str()) == Some("png")
                && p.file_stem()
                    .and_then(|s| s.to_str())
                    .map(|s| s.starts_with("student_"))
                    .unwrap_or(false)
        })
        .collect();
    student_files.sort();

    if student_files.is_empty() {
        return Err("No student_*.png screenshots found - run Capture first.".to_string());
    }

    let mut all_crops: Vec<RgbaImage> = Vec::new();
    let mut crop_paths: Vec<String> = Vec::new();
    let mut class_counts: std::collections::BTreeMap<String, u32> =
        std::collections::BTreeMap::new();
    let mut excluded_fake = 0usize;
    let mut images_processed = 0usize;

    for student_path in student_files.iter() {
        let img = image::open(student_path)
            .map_err(|e| format!("Couldn't open {}: {e}", student_path.display()))?;
        images_processed += 1;

        let stem = student_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("student")
            .to_string();

        let detections = detect_faces(&model, &img)?;

        for (face_idx, det) in detections.iter().enumerate() {
            if det.class == FAKE_FACE_CLASS {
                excluded_fake += 1;
                continue;
            }
            *class_counts
                .entry(CLASS_NAMES[det.class].to_string())
                .or_insert(0) += 1;

            let crop = crop_with_margin(&img, *det);
            // Normally exactly one face per pinned screenshot - face_idx
            // only matters on the rare case Zoom shows more than one (e.g.
            // a lingering self-view PiP).
            let crop_path = crops_dir.join(format!("{}_face{}.png", stem, face_idx + 1));
            crop.save(&crop_path)
                .map_err(|e| format!("Couldn't save crop: {e}"))?;
            crop_paths.push(crop_path.to_string_lossy().to_string());
            all_crops.push(crop);
        }
    }

    let (composite_path, grid_cols, grid_rows) = if all_crops.is_empty() {
        (None, None, None)
    } else {
        let (cols, rows) = grid_dims(all_crops.len());
        let grid = composite_grid(&all_crops, cols, rows);
        let path = output_dir.join("composite_grid.png");
        grid.save(&path)
            .map_err(|e| format!("Couldn't save composite grid: {e}"))?;
        (Some(path.to_string_lossy().to_string()), Some(cols), Some(rows))
    };

    Ok(PipelineResult {
        images_processed,
        faces_accepted: all_crops.len(),
        faces_excluded_fake: excluded_fake,
        crop_paths,
        composite_path,
        class_counts,
        grid_cols,
        grid_rows,
        tile_w: if grid_cols.is_some() { Some(TILE_W) } else { None },
        tile_h: if grid_cols.is_some() { Some(TILE_H) } else { None },
    })
}

type LoadedModel = TypedRunnableModel<TypedModel>;

fn load_model(model_path: &Path) -> Result<LoadedModel, String> {
    let model_path_str = model_path
        .to_str()
        .ok_or("Model path is not valid UTF-8")?;
    tract_onnx::onnx()
        .model_for_path(model_path_str)
        .map_err(|e| format!("Couldn't load ONNX model: {e}"))?
        .with_input_fact(0, f32::fact(&[1, 3, MODEL_INPUT_SIZE as i64, MODEL_INPUT_SIZE as i64]).into())
        .map_err(|e| format!("Couldn't set model input shape: {e}"))?
        .into_optimized()
        .map_err(|e| format!("Couldn't optimize model: {e}"))?
        .into_runnable()
        .map_err(|e| format!("Couldn't make model runnable: {e}"))
}

struct Letterbox {
    scale: f32,
    pad_left: f32,
    pad_top: f32,
}

fn letterbox_to_tensor(img: &DynamicImage) -> Result<(Tensor, Letterbox), String> {
    let (w, h) = img.dimensions();
    let scale = (MODEL_INPUT_SIZE as f32 / w as f32).min(MODEL_INPUT_SIZE as f32 / h as f32);
    let new_w = (w as f32 * scale).round() as u32;
    let new_h = (h as f32 * scale).round() as u32;
    let pad_left = ((MODEL_INPUT_SIZE - new_w) / 2) as f32;
    let pad_top = ((MODEL_INPUT_SIZE - new_h) / 2) as f32;

    let resized = img.resize_exact(new_w, new_h, image::imageops::FilterType::Triangle);
    let mut canvas: RgbaImage = ImageBuffer::from_pixel(
        MODEL_INPUT_SIZE,
        MODEL_INPUT_SIZE,
        Rgba([114, 114, 114, 255]),
    );
    image::imageops::overlay(&mut canvas, &resized.to_rgba8(), pad_left as i64, pad_top as i64);

    // CHW, normalized 0..1, RGB order - standard YOLOv8 preprocessing.
    let mut data = vec![0f32; (3 * MODEL_INPUT_SIZE * MODEL_INPUT_SIZE) as usize];
    let plane = (MODEL_INPUT_SIZE * MODEL_INPUT_SIZE) as usize;
    for (x, y, px) in canvas.enumerate_pixels() {
        let idx = (y * MODEL_INPUT_SIZE + x) as usize;
        data[idx] = px[0] as f32 / 255.0;
        data[plane + idx] = px[1] as f32 / 255.0;
        data[2 * plane + idx] = px[2] as f32 / 255.0;
    }

    let tensor = Tensor::from_shape(
        &[1, 3, MODEL_INPUT_SIZE as usize, MODEL_INPUT_SIZE as usize],
        &data,
    )
    .map_err(|e| format!("Couldn't build input tensor: {e}"))?;

    Ok((tensor, Letterbox { scale, pad_left, pad_top }))
}

fn detect_faces(model: &LoadedModel, img: &DynamicImage) -> Result<Vec<Detection>, String> {
    let (input, lb) = letterbox_to_tensor(img)?;
    let result = model
        .run(tvec!(input.into()))
        .map_err(|e| format!("Inference failed: {e}"))?;

    let output = &result[0];
    let data = output
        .as_slice::<f32>()
        .map_err(|e| format!("Couldn't read model output: {e}"))?;

    // Output layout confirmed via ONNX export: (1, 4+NUM_CLASSES, num_anchors),
    // channel-major - index = channel * num_anchors + anchor.
    let total_len = data.len();
    let num_anchors = total_len / (4 + NUM_CLASSES);

    let (img_w, img_h) = img.dimensions();
    let mut candidates: Vec<Detection> = Vec::new();

    for a in 0..num_anchors {
        let cx = data[a];
        let cy = data[num_anchors + a];
        let w = data[2 * num_anchors + a];
        let h = data[3 * num_anchors + a];

        let mut best_score = 0f32;
        let mut best_class = 0usize;
        for c in 0..NUM_CLASSES {
            let s = data[(4 + c) * num_anchors + a];
            if s > best_score {
                best_score = s;
                best_class = c;
            }
        }
        if best_score < CONF_THRESHOLD {
            continue;
        }

        // Model-space (letterboxed 640x640) box -> original image coords.
        let x1 = ((cx - w / 2.0) - lb.pad_left) / lb.scale;
        let y1 = ((cy - h / 2.0) - lb.pad_top) / lb.scale;
        let x2 = ((cx + w / 2.0) - lb.pad_left) / lb.scale;
        let y2 = ((cy + h / 2.0) - lb.pad_top) / lb.scale;

        candidates.push(Detection {
            x1: x1.clamp(0.0, img_w as f32),
            y1: y1.clamp(0.0, img_h as f32),
            x2: x2.clamp(0.0, img_w as f32),
            y2: y2.clamp(0.0, img_h as f32),
            score: best_score,
            class: best_class,
        });
    }

    Ok(nms(candidates))
}

fn iou(a: &Detection, b: &Detection) -> f32 {
    let ix1 = a.x1.max(b.x1);
    let iy1 = a.y1.max(b.y1);
    let ix2 = a.x2.min(b.x2);
    let iy2 = a.y2.min(b.y2);
    let iw = (ix2 - ix1).max(0.0);
    let ih = (iy2 - iy1).max(0.0);
    let inter = iw * ih;
    let area_a = (a.x2 - a.x1).max(0.0) * (a.y2 - a.y1).max(0.0);
    let area_b = (b.x2 - b.x1).max(0.0) * (b.y2 - b.y1).max(0.0);
    let union = area_a + area_b - inter;
    if union <= 0.0 {
        0.0
    } else {
        inter / union
    }
}

/// Class-agnostic NMS: overlapping boxes almost certainly refer to the same
/// face even if the model assigned them different expression classes, so we
/// deduplicate across all classes rather than per-class.
fn nms(mut candidates: Vec<Detection>) -> Vec<Detection> {
    candidates.sort_by(|a, b| b.score.partial_cmp(&a.score).unwrap());
    let mut kept: Vec<Detection> = Vec::new();
    for cand in candidates {
        if !kept.iter().any(|k| iou(k, &cand) > IOU_THRESHOLD) {
            kept.push(cand);
        }
    }
    kept
}

fn crop_with_margin(img: &DynamicImage, det: Detection) -> RgbaImage {
    let (img_w, img_h) = img.dimensions();
    let w = det.x2 - det.x1;
    let h = det.y2 - det.y1;
    let margin_x = w * CROP_MARGIN_FRACTION;
    let margin_y = h * CROP_MARGIN_FRACTION;

    let x1 = (det.x1 - margin_x).max(0.0) as u32;
    let y1 = (det.y1 - margin_y).max(0.0) as u32;
    let x2 = ((det.x2 + margin_x).min(img_w as f32)) as u32;
    // Extra bottom margin specifically, since Zoom's name label sits below
    // the video tile, not evenly around it.
    let y2 = ((det.y2 + margin_y * 2.0).min(img_h as f32)) as u32;

    let crop_w = x2.saturating_sub(x1).max(1);
    let crop_h = y2.saturating_sub(y1).max(1);
    img.crop_imm(x1, y1, crop_w, crop_h).to_rgba8()
}

/// Same cols/rows formula composite_grid uses internally - split out so
/// run_pipeline can report the exact geometry (for Gemini's prompt) without
/// duplicating composite_grid's layout logic or re-deriving it by guessing
/// from the saved image's pixel dimensions.
pub fn grid_dims(n: usize) -> (u32, u32) {
    let cols = (n as f32).sqrt().ceil() as u32;
    let rows = ((n as u32) + cols - 1) / cols;
    (cols, rows)
}

fn composite_grid(crops: &[RgbaImage], cols: u32, rows: u32) -> RgbaImage {
    let mut canvas: RgbaImage = ImageBuffer::from_pixel(
        cols * TILE_W,
        rows * TILE_H,
        Rgba([20, 20, 20, 255]),
    );

    for (i, crop) in crops.iter().enumerate() {
        let col = (i as u32) % cols;
        let row = (i as u32) / cols;
        let resized = image::imageops::resize(crop, TILE_W, TILE_H, image::imageops::FilterType::Triangle);
        image::imageops::overlay(&mut canvas, &resized, (col * TILE_W) as i64, (row * TILE_H) as i64);
    }

    canvas
}
