"""Генерация иконок PWA без внешних зависимостей: три наклонные полосы на тёмном фоне."""
import struct, zlib, math, os

OUT = os.path.join(os.path.dirname(__file__), "..", "Triada.Server", "wwwroot", "icons")
os.makedirs(OUT, exist_ok=True)

BG = (10, 10, 13)
COLORS = [(255, 75, 43), (255, 196, 75), (200, 107, 255)]
ANGLE = math.radians(-24)
COS, SIN = math.cos(ANGLE), math.sin(ANGLE)


def inside_round_rect(x, y, w, h, r):
    if x < 0 or y < 0 or x > w or y > h:
        return False
    cx = min(max(x, r), w - r)
    cy = min(max(y, r), h - r)
    return (x - cx) ** 2 + (y - cy) ** 2 <= r * r


def logo_color(X, Y, s):
    dx, dy = X - s / 2, Y - s / 2
    rx = dx * COS - dy * SIN
    ry = dx * SIN + dy * COS
    for i, col in enumerate(COLORS):
        if abs(rx - (i - 1) * 0.185 * s) <= 0.052 * s and abs(ry) <= 0.31 * s:
            return col
    return None


def render(size, scale=4):
    s = size * scale
    raw = bytearray()
    for y in range(size):
        raw.append(0)
        for x in range(size):
            r = g = b = a = 0
            for sy in range(scale):
                for sx in range(scale):
                    X, Y = x * scale + sx + .5, y * scale + sy + .5
                    if not inside_round_rect(X, Y, s, s, s * 0.22):
                        continue
                    col = logo_color(X, Y, s)
                    if col is None:
                        col = BG
                    r += col[0]; g += col[1]; b += col[2]; a += 255
            n = scale * scale
            raw += bytes((0, 0, 0, 0)) if a == 0 else bytes((r // n, g // n, b // n, a // n))
    return bytes(raw)


def write_png(path, size):
    raw = render(size)
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xffffffff)
    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)
    print("wrote", path, size)


if __name__ == "__main__":
    write_png(os.path.join(OUT, "icon-192.png"), 192)
    write_png(os.path.join(OUT, "icon-512.png"), 512)
    write_png(os.path.join(OUT, "icon-maskable-512.png"), 512)
    write_png(os.path.join(OUT, "apple-touch-icon.png"), 180)
