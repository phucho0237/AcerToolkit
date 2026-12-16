//! A picture's format, size and colour depth, read from its header, and what Acer's software accepts as a boot logo
//! (C#'s `BootLogoImage` and `BootLogoRules`).

use acertoolkit_contract::boot::{BootLogoFormat, MAX_BYTES, PixelSize};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct BootLogoImage {
    pub format: BootLogoFormat,
    pub width: i32,
    pub height: i32,
    pub bits_per_pixel: i32,
    /// The firmware's decoder takes it (AN515-57 V1.17, Insyde's decoder). Its JPEG decoder knows only baseline JPEGs
    /// (SOF0) of 8 bits with 1 or 3 components, each sampled 1, 2 or 4 times per block and 10 at most in all, 8-bit
    /// quantization tables and Huffman tables 0 and 1, and a single scan of all components with ids 0-3. It reads
    /// markers to the end of the file and keeps the last frame, tables and scan it finds, so nothing may follow the
    /// scan. GIFs are always fine.
    pub baseline: bool,
}

/// The name the firmware looks for in `\EFI\OEM`.
pub fn file_name_for(format: BootLogoFormat) -> &'static str {
    match format {
        BootLogoFormat::Gif => "AcerLogo.gif",
        BootLogoFormat::Jpeg => "AcerLogo.jpg",
    }
}

fn u16_le(data: &[u8], at: usize) -> i32 {
    i32::from(u16::from_le_bytes([data[at], data[at + 1]]))
}

fn u16_be(data: &[u8], at: usize) -> usize {
    usize::from(u16::from_be_bytes([data[at], data[at + 1]]))
}

impl BootLogoImage {
    pub fn file_name(&self) -> &'static str {
        file_name_for(self.format)
    }

    /// `None` unless `data` starts like a GIF or a JPEG with a frame header.
    pub fn read(data: &[u8]) -> Option<BootLogoImage> {
        read_gif(data).or_else(|| read_jpeg(data))
    }

    fn undecodable(image: Option<BootLogoImage>) -> Option<BootLogoImage> {
        image.map(|i| BootLogoImage { baseline: false, ..i })
    }
}

fn read_gif(data: &[u8]) -> Option<BootLogoImage> {
    if data.len() < 13 || !(data.starts_with(b"GIF87a") || data.starts_with(b"GIF89a")) {
        return None;
    }
    let (width, height) = (u16_le(data, 6), u16_le(data, 8));
    // Every pixel is an index into a palette of at most 256 colours.
    (width > 0 && height > 0).then_some(BootLogoImage {
        format: BootLogoFormat::Gif,
        width,
        height,
        bits_per_pixel: 8,
        baseline: true,
    })
}

/// The frame header's size and depth, and whether the firmware decodes it; `None` without a frame header before the
/// image data. A JPEG whose structure breaks after its frame header counts as one the firmware can't decode.
fn read_jpeg(data: &[u8]) -> Option<BootLogoImage> {
    if data.len() < 4 || data[0] != 0xFF || data[1] != 0xD8 {
        return None;
    }
    let mut image: Option<BootLogoImage> = None;
    let mut components = 0usize;
    let mut decodable = true;
    let mut i = 2;
    while i + 4 <= data.len() {
        if data[i] != 0xFF {
            return BootLogoImage::undecodable(image);
        }
        let marker = data[i + 1];
        if marker == 0xFF {
            i += 1; // fill byte
            continue;
        }
        if marker == 0x01 || (0xD0..=0xD7).contains(&marker) {
            i += 2; // markers without a length
            continue;
        }
        if marker == 0xD9 {
            return BootLogoImage::undecodable(image); // the image ends before its data
        }
        let length = u16_be(data, i + 2);
        if length < 2 || i + 2 + length > data.len() {
            return BootLogoImage::undecodable(image);
        }
        let segment = &data[i + 4..i + 2 + length];
        if marker == 0xDA {
            let image = image?;
            return Some(BootLogoImage {
                baseline: decodable && scan_fits(segment, components) && only_coded_data(&data[i + 2 + length..]),
                ..image
            });
        }
        if is_frame_header(marker) {
            if image.is_some() {
                decodable = false; // a second frame header: the firmware would take that one
            } else {
                if length < 8 {
                    return None;
                }
                let precision = segment[0];
                let height = u16_be(segment, 1) as i32;
                let width = u16_be(segment, 3) as i32;
                components = usize::from(segment[5]);
                if width == 0 || height == 0 || components == 0 {
                    return None;
                }
                image = Some(BootLogoImage {
                    format: BootLogoFormat::Jpeg,
                    width,
                    height,
                    bits_per_pixel: i32::from(precision) * components as i32,
                    baseline: true,
                });
                decodable &= marker == 0xC0
                    && precision == 8
                    && matches!(components, 1 | 3)
                    && segment.len() - 6 >= 3 * components
                    && sampling_fits(&segment[6..6 + 3 * components]);
            }
        } else if marker == 0xDB {
            decodable &= quantization_fits(segment);
        } else if marker == 0xC4 {
            decodable &= huffman_fits(segment);
        }
        i += 2 + length;
    }
    BootLogoImage::undecodable(image) // no image data
}

/// SOF0-SOF15, except DHT (C4), JPG (C8) and DAC (CC), which share the range.
fn is_frame_header(marker: u8) -> bool {
    (0xC0..=0xCF).contains(&marker) && !matches!(marker, 0xC4 | 0xC8 | 0xCC)
}

/// DQT: tables of 8-bit values (65 bytes each), numbered 0-3.
fn quantization_fits(segment: &[u8]) -> bool {
    !segment.is_empty()
        && segment.len().is_multiple_of(65)
        && segment
            .chunks(65)
            .all(|table| table[0] >> 4 == 0 && table[0] & 0xF <= 3)
}

/// DHT: DC and AC tables numbered 0 or 1, each 16 code counts and at most 256 values.
fn huffman_fits(segment: &[u8]) -> bool {
    let mut t = 0;
    while t < segment.len() {
        if t + 17 > segment.len() || segment[t] >> 4 > 1 || segment[t] & 0xF > 1 {
            return false;
        }
        let values: usize = segment[t + 1..t + 17].iter().map(|c| usize::from(*c)).sum();
        if values > 256 {
            return false;
        }
        t += 17 + values;
    }
    t == segment.len()
}

/// SOS: all the frame's components in one scan (ids 0-3, Huffman tables 0 or 1), over the whole spectrum without
/// successive approximation (Ss 0, Se 63, Ah and Al 0).
fn scan_fits(segment: &[u8], components: usize) -> bool {
    if segment.is_empty() || usize::from(segment[0]) != components || segment.len() != 1 + 2 * components + 3 {
        return false;
    }
    for c in 0..components {
        let tables = segment[2 + 2 * c];
        if segment[1 + 2 * c] > 3 || tables >> 4 > 1 || tables & 0xF > 1 {
            return false;
        }
    }
    let end = segment.len();
    segment[end - 3] == 0 && segment[end - 2] == 63 && segment[end - 1] == 0
}

/// What follows the scan's header holds no marker but restarts and the end (FF only before 00, fill bytes, RSTn or
/// EOI), up to the end of the file.
fn only_coded_data(rest: &[u8]) -> bool {
    rest.windows(2)
        .all(|pair| pair[0] != 0xFF || matches!(pair[1], 0x00 | 0xFF | 0xD9 | 0xD0..=0xD7))
}

/// The frame header's components (id, sampling, table; three bytes each): the firmware wants each one's horizontal ×
/// vertical sampling to be 1, 2 or 4, and 10 at most for all of them.
fn sampling_fits(components: &[u8]) -> bool {
    if components.is_empty() || !components.len().is_multiple_of(3) {
        return false;
    }
    let mut total = 0;
    for component in components.chunks(3) {
        let blocks = (component[1] >> 4) * (component[1] & 0xF);
        if !matches!(blocks, 1 | 2 | 4) {
            return false;
        }
        total += u32::from(blocks);
    }
    total <= 10
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum BootLogoProblem {
    None,
    /// Neither a GIF nor a JPEG.
    NotGifOrJpeg,
    /// More than [`MAX_BYTES`].
    FileTooLarge,
    /// Wider or taller than [`max_size`].
    TooManyPixels,
    /// 32 bits per pixel or more (e.g. a CMYK JPEG).
    ColorDepth,
    /// A JPEG the firmware can't decode, e.g. a progressive one.
    NotBaseline,
}

pub const MAX_BITS_PER_PIXEL: i32 = 31;

/// At most 40 % of the internal screen's width and height.
pub fn max_size(screen: PixelSize) -> PixelSize {
    PixelSize {
        width: screen.width * 2 / 5,
        height: screen.height * 2 / 5,
    }
}

/// `screen` is the internal screen's native resolution; the size isn't checked when it is unknown.
pub fn check(data: &[u8], screen: Option<PixelSize>) -> (BootLogoProblem, Option<BootLogoImage>) {
    let Some(image) = BootLogoImage::read(data) else {
        return (BootLogoProblem::NotGifOrJpeg, None);
    };
    let problem = if data.len() as u64 > MAX_BYTES {
        BootLogoProblem::FileTooLarge
    } else if screen
        .map(max_size)
        .is_some_and(|max| image.width > max.width || image.height > max.height)
    {
        BootLogoProblem::TooManyPixels
    } else if image.bits_per_pixel > MAX_BITS_PER_PIXEL {
        BootLogoProblem::ColorDepth
    } else if !image.baseline {
        BootLogoProblem::NotBaseline
    } else {
        BootLogoProblem::None
    };
    (problem, Some(image))
}

/// The C# `BootLogoRulesTests`, ported whole.
#[cfg(test)]
mod tests {
    use super::*;

    const SCREEN: PixelSize = PixelSize {
        width: 1920,
        height: 1080,
    }; // logos up to 768 × 432

    fn gif(width: u16, height: u16, length: usize) -> Vec<u8> {
        let mut data = vec![0u8; length];
        data[..6].copy_from_slice(b"GIF89a");
        data[6..8].copy_from_slice(&width.to_le_bytes());
        data[8..10].copy_from_slice(&height.to_le_bytes());
        data
    }

    /// A small JPEG as the firmware wants one: baseline, 8-bit, 3 components, one scan.
    fn jpeg(width: u16, height: u16, frame: u8, precision: u8, after: Option<&[u8]>) -> Vec<u8> {
        let mut bytes = vec![0xFF, 0xD8];
        let mut segment = |marker: u8, body: &[u8]| {
            let length = (body.len() + 2) as u16;
            bytes.extend([0xFF, marker]);
            bytes.extend(length.to_be_bytes());
            bytes.extend(body);
        };
        segment(0xDB, &[[0u8].as_slice(), &[1u8; 64]].concat());
        let [h1, h0] = height.to_be_bytes();
        let [w1, w0] = width.to_be_bytes();
        segment(
            frame,
            &[precision, h1, h0, w1, w0, 3, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0],
        );
        segment(0xC4, &[[0x00, 1].as_slice(), &[0u8; 15], &[0x00]].concat());
        segment(0xDA, &[3, 1, 0x00, 2, 0x00, 3, 0x00, 0, 63, 0]);
        bytes.extend([0x12, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD9]);
        if let Some(after) = after {
            bytes.extend(after);
        }
        bytes
    }

    fn baseline(width: u16, height: u16) -> Vec<u8> {
        jpeg(width, height, 0xC0, 8, None)
    }

    #[test]
    fn max_size_is_40_percent_of_the_screen() {
        assert_eq!(
            max_size(SCREEN),
            PixelSize {
                width: 768,
                height: 432
            }
        );
    }

    #[test]
    fn a_gif_that_fits_passes() {
        let (problem, image) = check(&gif(768, 432, 13), Some(SCREEN));
        assert_eq!(problem, BootLogoProblem::None);
        assert_eq!(
            image,
            Some(BootLogoImage {
                format: BootLogoFormat::Gif,
                width: 768,
                height: 432,
                bits_per_pixel: 8,
                baseline: true
            })
        );
    }

    #[test]
    fn a_picture_wider_or_taller_than_the_limit_is_refused() {
        assert_eq!(check(&gif(769, 10, 13), Some(SCREEN)).0, BootLogoProblem::TooManyPixels);
        assert_eq!(check(&gif(10, 433, 13), Some(SCREEN)).0, BootLogoProblem::TooManyPixels);
    }

    #[test]
    fn the_size_is_not_checked_when_the_screen_is_unknown() {
        assert_eq!(check(&gif(4000, 4000, 13), None).0, BootLogoProblem::None);
    }

    #[test]
    fn other_files_are_refused() {
        assert_eq!(
            check(b"\x89PNG\r\n\x1a\n....", Some(SCREEN)),
            (BootLogoProblem::NotGifOrJpeg, None)
        );
        assert_eq!(check(&[], Some(SCREEN)).0, BootLogoProblem::NotGifOrJpeg);
    }

    #[test]
    fn a_file_over_max_bytes_is_refused() {
        let data = gif(100, 100, MAX_BYTES as usize + 1);
        assert_eq!(check(&data, Some(SCREEN)).0, BootLogoProblem::FileTooLarge);
    }

    #[test]
    fn a_baseline_jpeg_passes() {
        let (problem, image) = check(&baseline(640, 360), Some(SCREEN));
        assert_eq!(problem, BootLogoProblem::None);
        let image = image.unwrap();
        assert_eq!(
            (image.format, image.width, image.height, image.bits_per_pixel),
            (BootLogoFormat::Jpeg, 640, 360, 24)
        );
    }

    #[test]
    fn a_progressive_jpeg_is_refused() {
        assert_eq!(
            check(&jpeg(640, 360, 0xC2, 8, None), Some(SCREEN)).0,
            BootLogoProblem::NotBaseline
        );
    }

    #[test]
    fn a_jpeg_with_a_picture_after_its_end_is_refused() {
        let data = jpeg(640, 360, 0xC0, 8, Some(&baseline(32, 32)));
        assert_eq!(check(&data, Some(SCREEN)).0, BootLogoProblem::NotBaseline);
    }

    #[test]
    fn a_12_bit_jpeg_has_too_many_bits_per_pixel() {
        assert_eq!(
            check(&jpeg(640, 360, 0xC0, 12, None), Some(SCREEN)).0,
            BootLogoProblem::ColorDepth
        );
    }
}
