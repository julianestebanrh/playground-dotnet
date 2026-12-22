#!/usr/bin/env python3
"""Draws the Playground .NET logo (the ".N" tile of the header) as icon.ico, icon.icns and icon.png. No dependencies.

Usage: python3 scripts/make-icons.py   (writes into src/Playground.App/Assets)
"""
import struct
import zlib
from pathlib import Path

OUT = Path(__file__).resolve().parent.parent / "src" / "Playground.App" / "Assets"
FROM, TO = (0x8B, 0x6B, 0xFF), (0x4F, 0x9B, 0xFF)  # same gradient as .logo in app.css
RADIUS = 9 / 32                                     # corner radius relative to the tile
N = [(.41, .70), (.41, .31), (.49, .31), (.69, .57), (.69, .31), (.77, .31), (.77, .70), (.69, .70), (.49, .44), (.49, .70)]
DOT_X, DOT_Y, DOT_R = .29, .64, .062
SAMPLES = 4


def in_polygon(x, y, points):
    inside = False
    for (x1, y1), (x2, y2) in zip(points, points[1:] + points[:1]):
        if (y1 > y) != (y2 > y) and x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
            inside = not inside
    return inside


def in_glyph(x, y):
    return (x - DOT_X) ** 2 + (y - DOT_Y) ** 2 <= DOT_R ** 2 or in_polygon(x, y, N)


def render(size, margin):
    """RGBA rows. `margin` is the transparent border as a fraction of the canvas (macOS icons are inset)."""
    tile = size * (1 - 2 * margin)
    half, radius = tile / 2, tile * RADIUS
    rows = []
    for py in range(size):
        row = bytearray()
        for px in range(size):
            # Rounded square: signed distance from the pixel center gives anti-aliased edges.
            qx = abs(px + .5 - size / 2) - (half - radius)
            qy = abs(py + .5 - size / 2) - (half - radius)
            distance = (max(qx, 0) ** 2 + max(qy, 0) ** 2) ** .5 + min(max(qx, qy), 0) - radius
            alpha = min(max(.5 - distance, 0), 1)
            if alpha == 0:
                row += b"\0\0\0\0"
                continue
            u = (px + .5 - size * margin) / tile
            v = (py + .5 - size * margin) / tile
            t = min(max((u + v) / 2, 0), 1)
            color = [a + (b - a) * t for a, b in zip(FROM, TO)]
            if .2 < u < .8 and .28 < v < .73:
                hits = sum(in_glyph(u + ((i + .5) / SAMPLES - .5) / tile, v + ((j + .5) / SAMPLES - .5) / tile)
                           for i in range(SAMPLES) for j in range(SAMPLES))
                white = hits / SAMPLES ** 2
                color = [c + (255 - c) * white for c in color]
            row += bytes([round(c) for c in color] + [round(alpha * 255)])
        rows.append(bytes(row))
    return rows


def png(size, margin):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    raw = b"".join(b"\0" + row for row in render(size, margin))
    header = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")


def ico(sizes):
    images = [png(s, 0.02) for s in sizes]
    offset = 6 + 16 * len(images)
    directory = b""
    for size, data in zip(sizes, images):
        side = 0 if size >= 256 else size
        directory += struct.pack("<BBBBHHII", side, side, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    return struct.pack("<HHH", 0, 1, len(images)) + directory + b"".join(images)


def icns():
    cache = {}
    body = b""
    for kind, size in (("ic07", 128), ("ic08", 256), ("ic09", 512), ("ic10", 1024), ("ic11", 32), ("ic12", 64), ("ic13", 256), ("ic14", 512)):
        data = cache.setdefault(size, png(size, 100 / 1024))  # Apple's grid: 824 pt tile on a 1024 pt canvas
        body += kind.encode() + struct.pack(">I", len(data) + 8) + data
    return b"icns" + struct.pack(">I", len(body) + 8) + body


if __name__ == "__main__":
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "icon.ico").write_bytes(ico([16, 20, 24, 32, 40, 48, 64, 128, 256]))
    (OUT / "icon.icns").write_bytes(icns())
    (OUT / "icon.png").write_bytes(png(256, 0.02))
    print(f"Icons written to {OUT}")
