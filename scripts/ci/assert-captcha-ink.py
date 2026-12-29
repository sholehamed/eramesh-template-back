"""CI-only PNG ink check: verify CAPTCHA text is rendered, never read/solve it."""
import struct
import sys
import zlib
from pathlib import Path


def paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    return a if pa <= pb and pa <= pc else b if pb <= pc else c


def count_ink(png):
    assert png[:8] == b"\x89PNG\r\n\x1a\n", "Not PNG"
    at = 8
    compressed = bytearray()
    width = height = channels = 0
    while at < len(png):
        size = struct.unpack_from(">I", png, at)[0]
        kind = png[at + 4:at + 8]
        payload = png[at + 8:at + 8 + size]
        if kind == b"IHDR":
            width, height, depth, color, comp, filt, interlace = struct.unpack(">IIBBBBB", payload)
            assert (width, height) == (170, 55), "Unexpected CAPTCHA dimensions"
            assert depth == 8 and color in (2, 6) and (comp, filt, interlace) == (0, 0, 0), "Unexpected PNG layout"
            channels = 3 if color == 2 else 4
        elif kind == b"IDAT":
            compressed.extend(payload)
        elif kind == b"IEND":
            break
        at += size + 12
    assert channels, "Missing IHDR"

    raw = zlib.decompress(compressed)
    stride = width * channels
    assert len(raw) == height * (stride + 1), "Unexpected PNG image size"
    previous = bytearray(stride)
    ink = 0
    for y in range(height):
        offset = y * (stride + 1)
        kind = raw[offset]
        row = bytearray(raw[offset + 1:offset + 1 + stride])
        assert kind <= 4, "Unknown PNG filter"
        for x in range(stride):
            a = row[x - channels] if x >= channels else 0
            b = previous[x]
            c = previous[x - channels] if x >= channels else 0
            predictor = (0, a, b, (a + b) // 2, paeth(a, b, c))[kind]
            row[x] = (row[x] + predictor) & 255
        for x in range(0, stride, channels):
            r, g, b = row[x:x + 3]
            # CAPTCHA text is dark blue; all noise is grayscale.
            if r < 60 and g < 60 and b >= 90 and b - max(r, g) >= 50:
                ink += 1
        previous = row
    return ink


if __name__ == "__main__":
    assert count_ink(Path(sys.argv[1]).read_bytes()) >= 100, "CAPTCHA has no substantial visible text ink"
    print("CAPTCHA PNG contains visible dark-blue text ink")
