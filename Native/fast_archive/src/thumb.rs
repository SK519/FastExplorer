use image::ImageDecoder;
use std::fs::File;
use std::io::BufReader;
use std::path::Path;

pub struct DecodedThumb {
    pub pixels: Vec<u8>,
    pub width: u32,
    pub height: u32,
    pub orig_width: u32,
    pub orig_height: u32,
}

/// Decode an image file, apply EXIF orientation, resize preserving aspect ratio
/// if larger than `max_size`, and output premultiplied BGRA8 pixels suitable for
/// WinUI 3 `WriteableBitmap` / `SoftwareBitmap`.
pub fn decode_thumbnail_bgra8(path: &Path, max_size: u32) -> Result<DecodedThumb, String> {
    let file = File::open(path).map_err(|e| e.to_string())?;
    let reader = BufReader::new(file);

    let img_reader = image::ImageReader::new(reader)
        .with_guessed_format()
        .map_err(|e| e.to_string())?;
    let mut decoder = img_reader.into_decoder().map_err(|e| e.to_string())?;

    let (raw_w, raw_h) = decoder.dimensions();
    if raw_w == 0 || raw_h == 0 || raw_w > 32768 || raw_h > 32768 {
        return Err(format!("Invalid image dimensions: {raw_w}x{raw_h}"));
    }

    let orientation = decoder
        .orientation()
        .unwrap_or(image::metadata::Orientation::NoTransforms);

    let mut img = image::DynamicImage::from_decoder(decoder).map_err(|e| e.to_string())?;
    img.apply_orientation(orientation);

    let orig_width = img.width();
    let orig_height = img.height();

    let max_dim = max_size.clamp(16, 2048);
    if orig_width > max_dim || orig_height > max_dim {
        img = img.thumbnail(max_dim, max_dim);
    }

    let rgba8 = img.into_rgba8();
    let (width, height) = rgba8.dimensions();
    let mut pixels = rgba8.into_raw();

    // Convert RGBA8 -> Premultiplied BGRA8 in place
    for px in pixels.chunks_exact_mut(4) {
        let r = px[0];
        let g = px[1];
        let b = px[2];
        let a = px[3];
        if a == 255 {
            px[0] = b;
            px[2] = r;
        } else if a == 0 {
            px[0] = 0;
            px[1] = 0;
            px[2] = 0;
        } else {
            let a16 = a as u16;
            px[0] = (((b as u16) * a16 + 127) / 255) as u8;
            px[1] = (((g as u16) * a16 + 127) / 255) as u8;
            px[2] = (((r as u16) * a16 + 127) / 255) as u8;
        }
    }

    Ok(DecodedThumb {
        pixels,
        width,
        height,
        orig_width,
        orig_height,
    })
}
