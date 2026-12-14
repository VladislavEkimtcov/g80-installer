#!/usr/bin/env python3
"""Generate the G80 Apps application icon (.png, .ico, and macOS .icns) with stdlib only."""

import argparse
import math
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
from typing import Dict, Iterable, List, Tuple
import zlib


def _clamp(val: float, lo: float = 0.0, hi: float = 1.0) -> float:
    return lo if val < lo else (hi if val > hi else val)


def _smoothstep(edge0: float, edge1: float, x: float) -> float:
    t = _clamp((x - edge0) / (edge1 - edge0))
    return t * t * (3.0 - 2.0 * t)


def _sd_rounded_box(px: float, py: float, cx: float, cy: float, hx: float, hy: float, r: float) -> float:
    qx = abs(px - cx) - (hx - r)
    qy = abs(py - cy) - (hy - r)
    outside = math.hypot(max(qx, 0.0), max(qy, 0.0))
    inside = min(max(qx, qy), 0.0)
    return outside + inside - r


def _sd_segment(px: float, py: float, ax: float, ay: float, bx: float, by: float) -> float:
    pax = px - ax
    pay = py - ay
    bax = bx - ax
    bay = by - ay
    denom = bax * bax + bay * bay
    h = _clamp((pax * bax + pay * bay) / denom) if denom > 0.0 else 0.0
    return math.hypot(pax - bax * h, pay - bay * h)


def _sd_capsule(px: float, py: float, ax: float, ay: float, bx: float, by: float, r: float) -> float:
    return _sd_segment(px, py, ax, ay, bx, by) - r


def _sd_g80_glyphs(px: float, py: float) -> float:
    """Signed distance to bold geometric 'G80' lettering in normalized [0, 1]^2."""
    stroke = 0.025

    # 'G' centered around x=0.255, y=0.50: rounded stadium ring with right-mid opening + bar.
    gx, gy = 0.255, 0.50
    g_hx, g_hy, g_r = 0.090, 0.175, 0.082
    g_ring = abs(_sd_rounded_box(px, py, gx, gy, g_hx, g_hy, g_r)) - stroke
    # Carve opening on the right side between top bend and crossbar (y in [0.405, 0.515]).
    g_gap = _sd_rounded_box(px, py, gx + g_hx, 0.455, 0.055, 0.055, 0.005)
    d_g = max(g_ring, -g_gap)
    # Crossbar + short vertical right stem of 'G'.
    d_g = min(
        d_g,
        _sd_capsule(px, py, gx + 0.005, 0.520, gx + g_hx, 0.520, stroke),
        _sd_capsule(px, py, gx + g_hx, 0.520, gx + g_hx, gy + g_hy - g_r + 0.02, stroke),
    )

    # '8' centered around x=0.500: upper and lower overlapping stadium rings.
    d_8_top = abs(_sd_rounded_box(px, py, 0.500, 0.415, 0.076, 0.090, 0.068)) - stroke
    d_8_bot = abs(_sd_rounded_box(px, py, 0.500, 0.580, 0.084, 0.095, 0.074)) - stroke
    d_8 = min(d_8_top, d_8_bot)

    # '0' centered around x=0.745: clean stadium ring.
    d_0 = abs(_sd_rounded_box(px, py, 0.745, 0.500, 0.084, 0.175, 0.080)) - stroke

    return min(d_g, d_8, d_0)


def _sample_pixel(px: float, py: float, aa: float) -> Tuple[float, float, float, float]:
    """Return premultiplied-ready (r, g, b, a) in [0, 1] at normalized coordinate (px, py)."""
    d_card = _sd_rounded_box(px, py, 0.5, 0.5, 0.435, 0.435, 0.185)
    card_alpha = _smoothstep(aa, -aa, d_card)
    if card_alpha <= 0.0:
        return (0.0, 0.0, 0.0, 0.0)

    # Deep navy/slate background with subtle vertical gradient and crisp inner rim.
    grad = _clamp((py - 0.065) / 0.870)
    bg_r = (26.0 * (1.0 - grad) + 14.0 * grad) / 255.0
    bg_g = (49.0 * (1.0 - grad) + 27.0 * grad) / 255.0
    bg_b = (82.0 * (1.0 - grad) + 48.0 * grad) / 255.0

    rim_d = abs(d_card + 0.010) - 0.008
    rim_mix = _smoothstep(aa, -aa, rim_d) * 0.45
    bg_r = bg_r * (1.0 - rim_mix) + (74.0 / 255.0) * rim_mix
    bg_g = bg_g * (1.0 - rim_mix) + (124.0 / 255.0) * rim_mix
    bg_b = bg_b * (1.0 - rim_mix) + (184.0 / 255.0) * rim_mix

    d_text = _sd_g80_glyphs(px, py)
    text_mix = _smoothstep(aa, -aa, d_text)

    r = bg_r * (1.0 - text_mix) + 0.97 * text_mix
    g = bg_g * (1.0 - text_mix) + 0.98 * text_mix
    b = bg_b * (1.0 - text_mix) + 1.00 * text_mix
    return (r, g, b, card_alpha)


def render_rgba(size: int) -> bytes:
    """Render an RGBA pixel buffer (size x size x 4 bytes, top-to-bottom)."""
    ss = 2 if size <= 64 else 1
    aa = 1.25 / (size * ss)
    out = bytearray(size * size * 4)
    idx = 0
    inv = 1.0 / size
    sub_step = 1.0 / ss
    for y in range(size):
        for x in range(size):
            sr = sg = sb = sa = 0.0
            for sy in range(ss):
                py = (y + (sy + 0.5) * sub_step) * inv
                for sx in range(ss):
                    px = (x + (sx + 0.5) * sub_step) * inv
                    r, g, b, a = _sample_pixel(px, py, aa)
                    sr += r * a
                    sg += g * a
                    sb += b * a
                    sa += a
            norm = 1.0 / (ss * ss)
            sa *= norm
            if sa > 1e-6:
                r = _clamp((sr * norm) / sa)
                g = _clamp((sg * norm) / sa)
                b = _clamp((sb * norm) / sa)
            else:
                r = g = b = 0.0
            out[idx] = int(round(r * 255.0))
            out[idx + 1] = int(round(g * 255.0))
            out[idx + 2] = int(round(b * 255.0))
            out[idx + 3] = int(round(_clamp(sa) * 255.0))
            idx += 4
    return bytes(out)


def encode_png(size: int, rgba: bytes) -> bytes:
    """Encode a square RGBA buffer into a standard PNG byte string."""
    stride = size * 4
    raw_rows = bytearray()
    for y in range(size):
        raw_rows.append(0)  # filter type 0 (None)
        start = y * stride
        raw_rows.extend(rgba[start : start + stride])

    def chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    idat = zlib.compress(bytes(raw_rows), level=9)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", idat)
        + chunk(b"IEND", b"")
    )


def _encode_ico_dib(size: int, rgba: bytes) -> bytes:
    """Encode a 32-bit BGRA DIB entry (BITMAPINFOHEADER + bottom-up BGRA + AND mask)."""
    header = struct.pack(
        "<IiiHHIIiiII",
        40,  # biSize
        size,  # biWidth
        size * 2,  # biHeight (XOR + AND mask)
        1,  # biPlanes
        32,  # biBitCount
        0,  # biCompression (BI_RGB)
        size * size * 4,  # biSizeImage
        0,
        0,
        0,
        0,
    )
    xor_mask = bytearray(size * size * 4)
    dst = 0
    for y in range(size - 1, -1, -1):
        row_off = y * size * 4
        for x in range(size):
            src = row_off + x * 4
            xor_mask[dst] = rgba[src + 2]  # B
            xor_mask[dst + 1] = rgba[src + 1]  # G
            xor_mask[dst + 2] = rgba[src]  # R
            xor_mask[dst + 3] = rgba[src + 3]  # A
            dst += 4
    and_stride = ((size + 31) // 32) * 4
    and_mask = bytes(and_stride * size)
    return header + bytes(xor_mask) + and_mask


def write_ico(out_path: Path, buffers: Dict[int, bytes]) -> None:
    """Write a multi-resolution Windows .ico file (DIB for <=64px, PNG for 256px)."""
    sizes = sorted(buffers.keys())
    images: List[bytes] = []
    for s in sizes:
        if s >= 256:
            images.append(encode_png(s, buffers[s]))
        else:
            images.append(_encode_ico_dib(s, buffers[s]))

    offset = 6 + 16 * len(sizes)
    header = struct.pack("<HHH", 0, 1, len(sizes))
    entries = bytearray()
    for s, img in zip(sizes, images):
        dim = 0 if s >= 256 else s
        entries.extend(
            struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(img), offset)
        )
        offset += len(img)

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(header + bytes(entries) + b"".join(images))


def write_icns_with_iconutil(out_path: Path, buffers: Dict[int, bytes]) -> bool:
    """Create a macOS .icns file via ``iconutil``. Returns False if unavailable."""
    iconutil = shutil.which("iconutil")
    if iconutil is None:
        return False

    iconset_entries = [
        ("icon_16x16.png", 16),
        ("icon_16x16@2x.png", 32),
        ("icon_32x32.png", 32),
        ("icon_32x32@2x.png", 64),
        ("icon_128x128.png", 128),
        ("icon_128x128@2x.png", 256),
        ("icon_256x256.png", 256),
        ("icon_256x256@2x.png", 512),
        ("icon_512x512.png", 512),
        ("icon_512x512@2x.png", 1024),
    ]
    tmp = Path(tempfile.mkdtemp(prefix="g80iconset_"))
    try:
        iconset_dir = tmp / "g80apps.iconset"
        iconset_dir.mkdir(parents=True, exist_ok=True)
        png_cache: Dict[int, bytes] = {}
        for fname, s in iconset_entries:
            if s not in png_cache:
                png_cache[s] = encode_png(s, buffers[s])
            (iconset_dir / fname).write_bytes(png_cache[s])
        out_path.parent.mkdir(parents=True, exist_ok=True)
        subprocess.run(
            [iconutil, "-c", "icns", str(iconset_dir), "-o", str(out_path)],
            check=True,
        )
        return True
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def generate_icons(out_dir: Path, *, make_icns: bool = True) -> Dict[str, Path]:
    """Generate ``g80apps.png``, ``g80apps.ico``, and (on macOS) ``g80apps.icns``."""
    out_dir.mkdir(parents=True, exist_ok=True)
    needed_sizes: Iterable[int] = (16, 24, 32, 48, 64, 128, 256, 512, 1024)
    buffers = {s: render_rgba(s) for s in needed_sizes}

    outputs: Dict[str, Path] = {}
    png_path = out_dir / "g80apps.png"
    png_path.write_bytes(encode_png(512, buffers[512]))
    outputs["png"] = png_path

    ico_path = out_dir / "g80apps.ico"
    write_ico(ico_path, {s: buffers[s] for s in (16, 24, 32, 48, 64, 256)})
    outputs["ico"] = ico_path

    if make_icns and sys.platform == "darwin":
        icns_path = out_dir / "g80apps.icns"
        if write_icns_with_iconutil(icns_path, buffers):
            outputs["icns"] = icns_path

    return outputs


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate G80 Apps icon assets")
    parser.add_argument(
        "--out-dir",
        default="build/icons",
        help="Output directory for generated icon files (default: build/icons)",
    )
    parser.add_argument(
        "--no-icns",
        action="store_true",
        help="Skip .icns generation even on macOS",
    )
    args = parser.parse_args()
    outputs = generate_icons(Path(args.out_dir), make_icns=not args.no_icns)
    for kind, path in sorted(outputs.items()):
        print(f"{kind}: {path} ({path.stat().st_size} bytes)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
